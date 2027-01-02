# TickKart S5「快照回放」规格

- 日期：2026-12-27
- 状态：已完成（2026-12-27，见 docs/superpowers/reports/2026-12-27-s5-acceptance.md）
- 设计依据：`docs/superpowers/specs/2026-12-13-tickkart-server-design.md` §4.1/§6.4、`docs/superpowers/plans/2026-12-13-tickkart-s2-s6-roadmap.md` S5 任务与「spec 展开时需敲定」、S1–S4 已验收实现（30Hz 全量快照 v4、KCP 12B 道具事件、`race_end`、`tcp_gate` 长度前缀 JSON 通道、`SnapshotBuffer` 插值、`KartView`/`ItemVisual`/`MinimapPanel`/`HudPanel`/`LobbyPanel`、bot/smoke 工具）
- 适用范围：S5（回放文件格式 v1、服务端自动录制与保存/列表/分块下载、客户端大厅下载与本地播放、Unity 回放播放器与自由镜头、测试与端到端验收），含因 30Hz 决策对设计文档/roadmap 中 15Hz 描述的同步修正；不含登录/账号/大厅三界面拆分/历史战绩页面（S6）

---

## 1. 目标与范围

**目标**：每一局正常开赛并产生比赛结果的房间对局，服务端自动以 30Hz 录制快照帧 + 道具事件，在该局结束时保存为单个 `.tkr` 回放文件（含赛道 hash 与玩家名册）；大厅「下载回放」弹出服务端回放列表，挑一局经现有 TCP 通道分块下载到本地 `runtime-data/replays/`；「播放回放」从本地已下载文件挑一局进入回放模式，以与实时一致的插值渲染管线重放整局（未完赛车辆、道具箱/导弹/香蕉、HUD、小地图），支持暂停、进度条拖动、倍速（x1/x2/x4）、左下角车辆列表（名次 + 昵称 + 道具名）点击切车、左键上一辆/右键下一辆、WASD 自由视角（空格升/Shift 降/鼠标直接转视角/左右键均回到进自由视角前那辆车/自由视角下点列表也能切过去）；赛道 hash 与当前客户端赛道不一致或文件损坏时拒绝播放并提示；服务端回放总量 200MB 封顶，超限自动删除最旧的回放。

**不在 S5**：确定性输入回放（仍采用快照回放）；登录/账号/正式三界面拆分/左下角显示自己昵称/历史战绩页面（S6）；回放中的实时联机/观战；录制滑行期（`FINISH_COAST_S`）与倒计时；多赛道（S6-7）；移动端专项；回放上传/分享。

### 1.1 已敲定决策（用户确认 + 本 spec 定稿）

| 决策点 | 结论 |
|---|---|
| 录制频率 | **30Hz**（每 tick 一帧；原设计文档 15Hz 调整为 30Hz，全仓三处旧描述同步修正） |
| 录制时机 | 房间进入 `Racing`（倒计时结束开赛）起，到 `finish_race`（全员完赛/超时）止，逐 tick 录 `send_snapshot()` 的 v4 快照 blob；`Countdown` 不录，滑行期（`state` 已非 `Racing` 的 coast 分支）不录；中途销毁房间（全员离场 `quit_room`）丢弃半截录制不落盘 |
| 落盘与命名 | 每局结束自动保存：`replay` 服务校验后写 `<REPLAY_DIR>/<id>.tkr`（先写 `.tkr.tmp` 再 `os.rename`）；`id = "r"..os.time().."_"..seq`（服务内自增、冲突递增，仅 `[a-z0-9_]`）；`race_end` 附 `replay_id`（保存失败则无该字段并记日志） |
| 服务端保留 | `REPLAY_DIR = "../runtime-data/replays"`（相对 `server/` 运行目录；在 `deploy.sh` 删除重建的 `server/` 之外；本地 WSL 即仓库 `runtime-data/replays/`，不入库）；总量上限 `REPLAY_MAX_BYTES = 200 * 1024 * 1024`（200MB），超限按时间从旧到新删除，永不删最新一局；列表最多返回 `REPLAY_LIST_MAX = 50` 条（时间倒序） |
| 服务端下载接口 | 不新建 `gate.lua`（实际 TCP 通道为 `tcp_gate.lua`），在 `agent.lua` 的 `handle_client_msg` 增加 `replay_list` / `replay_download` 两种 JSON 消息；服务端列表由 `replay` 服务内存索引提供；下载按 `REPLAY_CHUNK_SIZE = 32768` 字节分块、base64 编码，逐块推送 `replay_chunk`（`id/seq/total/size/data/eof`），单帧远低于 `TcpGate` 1MiB 上限 |
| 文件格式 | 新定义回放文件格式 v1：Header（`TKR1`/版本/30Hz/人数/圈数/首帧 tick/赛道 hash(u64 FNV-1a)/随机种子(写 0)/超时/赛道 id/房间 key/名册[动物+昵称]）+ 帧区（`u16 payload_len + v4 快照 payload`）+ 事件区（12B `TcEvent` × N）+ Footer 16B（帧数/事件数/末帧 tick/`TKRE`）；原样复用 v4 快照 blob，不新增编码；`shared/replay_format.md` 定义，C++/Lua/C# 三端按同一黄金向量测试 |
| 客户端本地存储 | 本地回放目录解析仿 `FindRuntimeConfig`：从 `Application.dataPath` 向上 5 层找 `runtime-data/`（或 `runtime-data/client.json` 所在目录）→ 当前工作目录 `runtime-data/` → 回退 `Application.persistentDataPath/replays/`；文件为 `<runtime-data>/replays/<id>.tkr`（沿用服务端 id，便于已下载判定）；`runtime-data/` 不入库 |
| 大厅入口 | 现有大厅/房间面板（`LobbyPanel.DrawInRoom`，默认直接进房）在准备按钮下方新增「下载回放」「播放回放」两个按钮，仅未在比赛/回放中可用。点「下载回放」弹服务端列表弹窗（每行：时间/房间/赛道/玩家/时长/大小 + 状态：未下载/下载中 x%/已下载/失败；点未下载或失败行下载；带「刷新」「关闭」）；点「播放回放」弹本地列表弹窗（扫描本地 `*.tkr` 头尾元数据按时间倒序；点合法行进入回放，损坏/赛道 hash 不匹配的行标注并拒绝） |
| 下载实现 | 客户端发 `replay_list` 取服务端列表；点行发 `replay_download`；按 `id/seq/total` 拼块（`Convert.FromBase64String`），收齐且长度等于 `size` 后 `ReplayFile.Parse` 校验，写 `.tmp` 后覆盖目标文件；失败在行上标失败并记日志；`REPLAY_NOT_FOUND/REPLAY_UNAVAILABLE/REPLAY_READ_FAILED` 错误路由到回放弹窗模型，不污染进房流程 |
| 回放入口与网络 | 回放为离线播放：仅 `!_raceActive` 可进入；若当前在房或正在进房，进入前先 `leave_room` 并暂停自动进房（记 `_autoJoinBeforeReplay`），`OnSession` 的 `SendJoinRoom` 加 `!_inReplay` 守卫；回放期间只保留 `PumpTcp`（保持心跳与断线重连），跳过房间保活/UDP 保活/实时比赛分支；退出回放后恢复自动进房（`_wantRoom = _autoJoinBeforeReplay`，在线时 `SendJoinRoom()`）并恢复光标 |
| 播放渲染 | 复用同一条插值渲染管线：`ReplayPlayback` 维护虚拟播放时间与 `SnapshotBuffer`（`Push` 严格递增帧、`SampleServerTime` 100ms 插值 + 0.1s 外推），每渲染帧采样后与实时相同地驱动 `KartView.Apply`、`ItemVisual.ApplySnapshot/Tick`；**按当前回放时刻判断每车是否已完赛（`flags bit3(0x08)` 或 `LapsDone >= TotalLaps`）**：已完赛车与实时客户端一致不再显示（3D `SetActive(false)`、小地图不画），未完赛车正常显示，拖动进度条/回退到完赛前会重新出现；名册的动物用于 `AttachCharacter` 还原建模，配色仍按 `slot % 4`（Red/Blue/Green/Yellow）；不启用预测器（无本地输入、无网络发包） |
| 播放控制 | 控制条（`ReplayPanel`，屏幕顶部居中）：播放/暂停、进度条 Slider（拖动定位，重建插值缓冲并对齐事件游标、不补发历史提示）、当前/总时长、倍速按钮 x1/x2/x4 循环、退出回放、操作提示；播放到末尾停住，再按播放从头开始 |
| 车辆列表 | 左下角始终显示（跟车与自由视角均显示），每车一行「名次 + 昵称 + 道具名（加速/追踪导弹/香蕉，无道具显示 —）」，按名次升序（并列按 slot），高亮当前聚焦车；取当前采样帧（道具名取该车当前持有道具）与名册昵称；不显示动物/颜色；**当前回放时刻已完赛的车保留行但灰显不可点**（完赛标记留给 S6）；点击未完赛车行切换到该车视角（自由视角下点击也退出自由并跟到点中的车），点击已完赛车行忽略 |
| 切换与自由视角 | 跟车模式：左键上一辆、右键下一辆（循环但跳过当前回放时刻已完赛的车；全部完赛保持原车）；正在跟的车完赛时自动切到名次最靠前的未完赛车；按 WASD 任一键进入自由视角（从当前镜头位置/朝向无缝接管，记住进入前的聚焦车 `ReturnSlot`）；自由视角：W/S 沿相机朝向（仰视时 W 带上飞）、A/D 水平平移、空格世界上升、左 Shift 世界下降、速度 20m/s、Y 下限 0.5；鼠标移动直接转视角（灵敏度 0.12°/px、俯仰 ±85°）；**跟车时鼠标始终可见（`None` + 可见，可直接操作控制条/车辆列表）**；自由视角默认 `CursorLockMode.Locked` 且隐藏（FPS 式锁屏幕中心）并在画面中心显示准星，按 `·`（Backquote）临时显示鼠标（`None` 且可见，显示鼠标时自由视角不转视角）以操作控制条/车辆列表；自由视角下左键和右键**都**回到进入自由视角前的那辆车（`ReturnSlot`），若该车已完赛则改切到名次最靠前的未完赛车；自由视角下点车辆列表正常切到点中的未完赛车；指针位于车辆列表/控制条矩形内时不转视角且那次点击不触发切车/退出自由 |
| 跟车镜头 | 复用实时跟车公式（漂移/Boost FOV +8/+14 指数平滑、距离 10/11.5 指数插值、后方 10m 上方 4.6m 位置平滑、看向车头上方前向 3m、旋转 Slerp）；回放中禁用完赛特写镜头 |
| 协议版本 | `TC_VERSION` 保持 4 不变（快照 v4 原样复用；新增仅是 TCP JSON 消息类型 `replay_list`/`replay_download`/`replay_chunk`/错误码与 `race_end.replay_id` 字段，均为向后兼容的增量） |
| 调试分工 | 沿用 S3/S4：本地编译/单测/EditMode 由实现方执行；skynet Lua 测试、bot/smoke 联调、Unity 实机验收由用户执行（实现方给步骤卡并分析日志）；用户另行授权时再代跑 |
| 鼠标光标（2027-01-02 实机反馈补充） | 实时比赛开赛后光标 `CursorLockMode.Locked` + 隐藏（FPS 式锁屏幕中心）；本机完赛弹窗出现时自动显示鼠标（便于点「观战/继续」），下一局开赛再自动隐藏；比赛中按 `·`（Backquote，Esc 下方 / 1 左侧）切换显示/隐藏鼠标；大厅/倒计时/结算后回 Ready 始终可见。**回放跟车时鼠标始终可见（`None` + 可见）**，直接操作控制条/车辆列表；按 WASD 进入自由视角后自动锁中心 + 隐藏并在中心显示准星，按 `·` 临时呼出鼠标操作 UI（显示鼠标时自由视角不转视角）；退回跟车/退出回放恢复可见 |

### 1.2 全局约束（沿用设计文档 + S2/S3/S4）

- 固定 tick 30Hz；快照 v4 30Hz 全量；坐标系 Y-up 左手系、米、弧度；`forward = (sin yaw, cos yaw)`。
- 所有二进制结构小端、`pack(1)`；C++/Lua/C# 三端字节一致；FNV-1a 64 三端同一黄金向量。
- 服务端仍是唯一权威；回放只读本地文件，不回写服务端，不参与匹配/排行。
- 客户端仅使用 Unity 新 Input System（`Keyboard.current`/`Mouse.current`），禁止旧 `UnityEngine.Input`。
- `runtime-data/`（含 `replays/`）不入库；不写死本机绝对路径；文档/脚本/日志禁止写入真实公网 IP、SSH 凭据、主机名、本机用户名/内网 IP。
- 提交规范 `feat/fix/test/docs/chore:`；不自动 commit/push；未得到用户逐任务确认前不自动连续推进后续任务。
- Windows PowerShell 5.1 用 `;` 分隔；WSL 命令 `wsl -d Ubuntu -- bash -lc "..."`；仓库 Windows 路径 `e:\pro\TickKart`（WSL `/mnt/e/pro/TickKart`）。

> **大白话**：这一阶段就是「把每局比赛录下来，回头能在大厅里挑一局下载、离线重看」。录像存的是服务器每秒 30 次发出的车辆画面快照和道具事件，播放时拿现有实时画面那套插值逻辑重放，所以看起来和当时一样；看的时候能像看录像一样暂停、拖进度条、加速，也能像看比赛转播一样点左下角车名切视角、左右键换车，按 WASD 飞起来自由看，鼠标直接转镜头，左键右键或点列表就回到车上。服务器只留最近 200MB 的录像，超了自动删最旧的。

---

## 2. 回放文件格式 v1（`shared/replay_format.md`、`simcore`、三端一致）

### 2.1 总体布局

文件 = Header（固定 38 B + 变长）→ 帧区（frame_count 帧）→ 事件区（event_count × 12 B）→ Footer（16 B）。全部小端、`pack(1)`。

Header 固定 38 B：

| 偏移 | 类型 | 字段 | 说明 |
|---|---|---|---|
| 0 | char[4] | magic | `"TKR1"` |
| 4 | u16 | version | 1 |
| 6 | u16 | header_size | 整个 Header 字节数（含变长部分），帧区起始偏移 |
| 8 | u8 | tick_hz | 30 |
| 9 | u8 | n_karts | 1..4 |
| 10 | u8 | total_laps | 本局圈数（当前 2） |
| 11 | u8 | reserved | 0 |
| 12 | u32 | start_tick | 首帧快照 tick |
| 16 | u64 | track_hash | 赛道 blob 的 FNV-1a 64（§2.3） |
| 24 | u64 | seed | 信息性字段，当前写 0 |
| 32 | u16 | timeout_s | 本局超时秒数（`RACE_TIMEOUT_S`） |
| 34 | u16 | track_id_len | 赛道 id 字节数 |
| 36 | u16 | room_key_len | 房间 key 字节数 |
| 38 | 变长 | track_id | UTF-8，`track_id_len` 字节 |
| 变长 | 变长 | room_key | UTF-8，`room_key_len` 字节 |
| 变长 | 变长 | roster | n_karts 条，按 slot 0..n-1 顺序；每条 `u8 animal_len + animal(UTF-8) + u16 name_len + name(UTF-8)` |

- 固定 38 B 的 Lua pack 格式：`<c4HHBBBBI4I8I8HHH`（4+2+2+1+1+1+1+4+8+8+2+2+2 = 38）。
- 名册条目：`animal_len` 1..32，`name_len` 0..64（UTF-8）；名册解析完的偏移必须恰好等于 `header_size`（不允许多余字节）。
- 帧区：`frame_count` 帧顺序排列，每帧 `u16 payload_len + payload`（`payload_len` 为该帧 payload 字节数）。
  - payload 为服务端 `room.send_snapshot()` 产出的 v4 快照 blob（`u32 tick + u8 n + n × 31 B SnapshotKart + u16 box_mask + u8 n_missiles + n × 14 B + u8 n_bananas + n × 10 B`），客户端直接用 `Protocol.DecodeSnapshot` 解码。
  - 校验：`n == header.n_karts`；`payload_len` 必须精确等于按内容计算的字节数（最小 `9 + 31n`，4 车 133 B；最大 `201 + 31n`，4 车 325 B；4 车无实体 payload 133 B（含 2B 长度前缀整帧 135 B），最大 payload 325 B（整帧 327 B））；帧 tick 严格递增且连续（`tick[i] == start_tick + i`，录制每 tick 一帧不跳帧）；首帧 tick == `header.start_tick`，末帧 tick == `footer.end_tick`；`last_input_tick` 透传不消费。
- 事件区：`event_count × 12 B`，每条与 `race.pack_event` / KCP 下发字节完全一致：`<BBBBHI4BB>`（type/a/b/c/seq(u16)/tick(u32)/slot/pad），按录制发生时序排列。
- Footer 16 B：`u32 frame_count, u32 event_count, u32 end_tick, char[4] "TKRE"`（小端；Lua pack `<I4I4I4c4`；顺序追加写，结束时封口写入；无正确 Footer 即视为不完整文件拒绝）。
- 文件大小公式：`header_size + Σ(2 + payload_len) + event_count × 12 + 16`。

### 2.2 解析与校验规则

解析入口收到完整字节数组后按顺序校验，任何失败返回错误字符串（不抛异常、不部分接受）：

1. 长度 ≥ 38 + 16；
2. `magic == "TKR1"`，`version == 1`；
3. `header_size` 在 `[38, len - 16]` 内，且不小于按变长字段计算出的精确头长度；
4. 变长字段逐个边界检查：`track_id_len ≥ 1`、`track_id_len + room_key_len ≤ header_size - 38`；名册 `n_karts`（1..4）条逐条读 `animal_len`/`name_len` 不越界，名册结束偏移必须恰好等于 `header_size`；
5. 取末尾 16 B 为 Footer，必须 `magic == "TKRE"`；`frame_count ≥ 1`；`end_tick >= start_tick`；`tick_hz == 30`；`total_laps ≥ 1`；
6. `region_end = len - 16 - event_count × 12`，必须 `region_end ≥ header_size`；
7. 从 `header_size` 顺序走 `frame_count` 帧（每帧读 `u16 len` + `len` 字节，全程边界检查），走完后偏移必须恰好等于 `region_end`；
8. 逐帧解码 payload：`Protocol.DecodeSnapshot` 合法（v4 快照头、长度精确、字段范围合法）、快照 `n == n_karts`、帧 tick 连续递增；首帧 tick == `header.start_tick`，末帧 tick == `footer.end_tick`；
9. 全部通过才返回有效 `ReplayFile`。

三端参考实现：

- C++：`simcore/include/simcore/replay.h` + `src/replay.cpp`，内存级 build/parse（复用 `tc_decode_snapshot` / `TcEvent`），`replay_track_hash(blob, len)`；
- Lua：`server/service/rules/replay.lua`（纯格式模块，无 skynet 依赖）：`fnv1a64(s)`、`build(meta, frames, events)`、`parse_meta(bytes)`（完整校验并返回头尾元数据）；
- C#：`TickKart/Assets/Scripts/Replay/ReplayFile.cs`（纯 C#）。

### 2.3 FNV-1a 64（赛道 hash）

- offset basis `0xcbf29ce484222325`（14695981039346656037），prime `0x100000001b3`（1099511628211）。
- 算法：对每个字节 `h ^= byte; h = (h * prime) mod 2^64`。C++ 用 `uint64_t`；C# 用 `ulong` + `unchecked`；Lua 5.4 整数溢出按二补码回绕，`string.pack("<I8", h)` 取低 64 位。
- 赛道 blob 来源：服务端 `rules/track.lua` 加载生成的 `track.blob`（`<I4I2I2I4I4ff>` 头 + 点数据）；客户端 `TrackData.BuildBlob()`。服务端在房间初始化时算一次并缓存。
- 黄金向量：空串 → `0xcbf29ce484222325`；`"123456789"` → `0x06d5573923c6cdfc`。C++/Lua/C# 三端用同一向量做单测。

### 2.4 容量

- 单帧 payload：4 车无实体 133 B，最大 325 B（4 车 + 8 导弹 + 8 香蕉；含 2B 长度前缀整帧 135 B/327 B）。180 s 的 4 车局（5400 帧）约 0.71–1.77 MB，典型 1 MB 量级；240 s 上限局约 0.95–2.34 MB。
- 本阶段不新增 `shared/vectors/` 二进制回放样本（由测试现造）；`shared/replay_format.md` 是唯一格式文档，与三端实现一一对应。

> **大白话**：回放文件就是「一个头 + 一串服务器当时发出的车辆快照 + 一串道具事件 + 一个结尾标记」。头里记着这局是哪个赛道（用赛道数据的哈希值认，换图或改图就会对不上，直接拒绝播放）、有哪几个玩家、圈数、30Hz；结尾标记用来判断文件有没有下完整。C++/服务端/客户端三处各写一份编解码，用同一组测试数据互相核对，保证字节完全一致。

---

## 3. 服务端

### 3.1 配置与服务启动

- `server/service/config.lua` 新增：
  - `REPLAY_DIR = "../runtime-data/replays"`
  - `REPLAY_MAX_BYTES = 200 * 1024 * 1024`
  - `REPLAY_LIST_MAX = 50`
  - `REPLAY_CHUNK_SIZE = 32768`
- `server/service/main.lua`：在 `room_mgr` 之后、`tcp_gate` 之前追加 `skynet.newservice("replay")`。
- `server/deploy/build.sh` 已整体打包 `service/` 与 `shared/tracks/`，无需新增文件项；`server/deploy/deploy.sh` 追加创建远端 `$REMOTE_ROOT/runtime-data/replays`（当前无该目录；位于 `rm -rf $REMOTE_ROOT/server` 影响范围之外），并确保 systemd 运行用户对该目录有写权限。

### 3.2 新增 `server/service/replay.lua`（服务注册名 `replay`）

- 启动参数：`local dir_override, max_override, list_override = ...`（`skynet.newservice("replay", dir, max_bytes, list_max)` 的变参覆盖配置，供测试隔离目录与上限；默认取 `config.REPLAY_DIR / REPLAY_MAX_BYTES / REPLAY_LIST_MAX`）。
- 启动流程：
  1. 解析参数；
  2. 确保目录存在（不存在则创建）；
  3. 清理目录下残余 `*.tmp`；
  4. 扫描 `*.tkr`：用 `rules.replay.parse_meta` 重建索引（`id`、`path`、`size`、`time`、`room`、`track`、`players` 昵称数组、`duration_ms`、`frames`、`events`、`end_tick`）；坏文件跳过并记日志 `REPLAY_SKIP file=<名> err=<...>`；
  5. 按上限裁剪。
- 索引字段：`time` 取 id 中 `r<epoch>_` 的 epoch（解析失败用文件修改时间）；`duration_ms = math.floor((end_tick - start_tick + 1) * 1000 / tick_hz + 0.5)`；`id` 必须匹配 `^[%w_]+$`（防路径穿越）。
- 命令（`skynet.dispatch("lua", ...)`）：
  - `save(bytes)`：先 `rules.replay.parse_meta(bytes)` 校验，失败返回 `{ok=false, code="BAD_REPLAY"}`；生成 `id = "r" .. os.time() .. "_" .. seq`（`seq` 服务内自增，冲突递增，仅 `[a-z0-9_]`）；写 `<dir>/<id>.tkr.tmp`，成功后 `os.rename` 为 `<id>.tkr`（失败清理 tmp 并返回 `{ok=false, code="WRITE_FAILED"}`）；入索引、执行裁剪；记日志 `REPLAY_SAVE id=... size=... frames=... events=... room=... track=... players=...`；返回 `{ok=true, id=id, size=size}`。
  - `list()`：返回 `{items={...}}`，按 `time` 倒序（并列按 id 倒序）最多 `list_max` 条；每项 `{id, time, room, track, players={昵称...}, duration_ms, size, frames, events}`。
  - `stat(id)`：返回 `{ok=true, size=size}` 或 `{ok=false, code="REPLAY_NOT_FOUND"}`。
  - `read_chunk(id, offset, len)`：`id` 必须在索引且匹配 `^[%w_]+$`，`offset` 为整数且 `0 ≤ offset < size`，`len` 为整数且 `1 ≤ len ≤ REPLAY_CHUNK_SIZE`（否则 `BAD_ARGS`）；实际读出 `min(len, size - offset)` 字节（EOF 截断）；返回 `{ok=true, data=<原始字节>, size=size}`；不存在返回 `REPLAY_NOT_FOUND`，文件被删/读失败返回 `READ_FAILED`。
  - 裁剪：索引内所有文件大小之和 `total_bytes > max_bytes` 且条目数 > 1 时，按 `time` 最旧（并列按 id 字典序）逐个 `os.remove`，直到 `total_bytes ≤ max_bytes` 或只剩 1 条（永不删除最新一局）；删除记日志 `REPLAY_PRUNE id=... size=... total=...`，删除失败也移出索引并记 `REPLAY_PRUNE_FAIL`。
- 容错：`save` 中任何文件操作失败都返回 `{ok=false, code=...}` 而不抛异常（`pcall` 包裹）。

### 3.3 `server/service/room.lua` 录制钩子

- 房间局部状态：`rec_active=false, rec_frames={}, rec_events={}, rec_first_tick=nil, rec_last_tick=nil, rec_roster=nil`；房间初始化赛道后算一次 `track_hash = rules.replay.fnv1a64(track_blob)`。
- `maybe_start`（倒计时结束进入 `Racing` 的分支）：在 `clear_race_data()` 之后置 `rec_active=true`，清空帧/事件缓冲与首末 tick，并同步从 `members` 按 slot 0..n-1 捕获 `rec_roster[i] = { animal = m.animal or cfg.DEFAULT_ANIMAL, name = m.name or ("P" .. i) }`（`race_slots` 不存 animal，名册顺序与 `race_start` 下发一致）。
- `send_snapshot()` 末尾：`if rec_active and state == "Racing" then` 将刚组好的快照 blob 追加到 `rec_frames`；首帧记 `rec_first_tick = tick_count`；更新 `rec_last_tick = tick_count`（coast 分支 `state` 已不是 `Racing`，天然不录）。
- `tick()` Racing 分支 `race.pack_event` 生成事件字节处：`if rec_active then rec_events[#rec_events + 1] = bytes end`（与经 KCP 下发字节完全一致，录全部事件）。
- `finish_race(reason, race_time_ms, coast_s)` 开头（在踢 offline 成员与 `if #members == 0 then quit_room(); return end` 之前）：
  - 若 `rec_active` 且 `#rec_frames > 0`：`pcall(rules.replay.build, meta, rec_frames, rec_events)` 构造完整 bytes（meta：`tick_hz=cfg.TICK_HZ, n_karts=#rec_roster, total_laps=cfg.TOTAL_LAPS, start_tick=rec_first_tick, track_hash=track_hash, seed=0, timeout_s=cfg.RACE_TIMEOUT_S, track_id=RACE_TRACK, room_key=key, roster=rec_roster`）；`pcall(skynet.call, "replay", "lua", "save", bytes)` 得 `replay_id`；
  - 成功记 `ROOM_REPLAY_SAVED id=... frames=... events=... size=...`；失败/异常记 `ROOM_REPLAY_SAVE_FAIL code=.../err=...`，`replay_id=nil`；
  - 无论成败清空 `rec_*` 状态（`rec_active=false` 等）。
  - `race_end` 广播表新增 `replay_id = replay_id` 字段（成功时存在；Lua 表 nil 键不进入 json；失败/无录制时无该字段）。
- `quit_room()`（中途销毁房间）：丢弃半截录制（清 `rec_active=false` 与缓冲，不落盘）。
- `clear_race_data()`：重置全部 `rec_*` 状态。
- 说明：`#members == 0` 分支仍先保存回放再 `quit_room`（保留这局的录制）；`rec_frames` 为空（如 0 帧异常）跳过保存；录制内存上限约 2.4MB/局，局结束即释放。

### 3.4 `server/service/agent.lua` TCP 回放接口

- 新增 `local crypt = require "skynet.crypt"`（`base64encode` 来自 `skynet/luaclib/skynet.so`，`build.sh` 已打包）。
- `handle_client_msg(msg)` 新增分支：
  - `msg.type == "replay_list"`：`pcall(skynet.call, "replay", "lua", "list")`；成功 `push({type="replay_list", items=res.items})`；失败 `push({type="error", code="REPLAY_UNAVAILABLE"})`。
  - `msg.type == "replay_download"`：`id = msg.id`（字符串校验）；非法或 `stat(id)` 不存在 → `push({type="error", code="REPLAY_NOT_FOUND", id=id})`；`pcall` 失败 → `REPLAY_UNAVAILABLE`；成功则 `size = stat.size`、`total = math.ceil(size / cfg.REPLAY_CHUNK_SIZE)`，`seq = 0..total-1` 循环：`offset = seq * cfg.REPLAY_CHUNK_SIZE`、`want = math.min(cfg.REPLAY_CHUNK_SIZE, size - offset)`，`read_chunk(id, offset, want)`；读失败 → `push({type="error", code="REPLAY_READ_FAILED", id=id})` 并中止；成功 → `push({type="replay_chunk", id=id, seq=seq, total=total, size=size, data=crypt.base64encode(res.data), eof=(seq == total - 1)})`。
  - 两种消息不要求已在房间、不改变 agent 的会话状态。
- `tcp_gate.lua` 不改（通用转发 `client_msg` 与 `send`）。
- 单帧大小：32768 B 原始 → base64 约 43700 B + JSON 外壳（< 1 KiB），远小于客户端 `TcpGate.cs` 单帧上限 `1 << 20`（1 MiB，超限断连）。
- 客户端 `OnServerError` 对 `REPLAY_NOT_FOUND/REPLAY_UNAVAILABLE/REPLAY_READ_FAILED` 单独路由，不进入通用错误提示/进房逻辑。

> **大白话**：服务端在每局开赛进入比赛时开始记：每一帧原本要发给玩家的车辆快照原样抄一份，每个道具事件（谁捡了、谁用了、谁被打中）抄一份；比赛一结束就把这些拼成回放文件存到磁盘的 `runtime-data/replays/`，文件名叫 `r时间_序号.tkr`，并把 id 放进 `race_end` 消息告诉客户端。存盘目录放在部署脚本会清空重建的 `server/` 之外，升级服务不会把录像删掉；磁盘上所有录像加起来超过 200MB 就从最旧的开始删。大厅点下载时，客户端通过现有 TCP 通道先要一份「服务端有哪些录像」的列表，再按每块 32KB 把文件一截截拉下来。

---

## 4. 客户端：下载、存储与大厅界面

### 4.1 本地回放目录与文件

- 目录解析（仿 `NetworkRunner.FindRuntimeConfig`）：从 `Application.dataPath` 向上最多 5 层找 `runtime-data` 目录（存在 `runtime-data/` 或 `runtime-data/client.json` 即命中）→ 用 `<runtime-data>/replays`；否则用 `Path.Combine(Directory.GetCurrentDirectory(), "runtime-data", "replays")`；再不行回退 `Path.Combine(Application.persistentDataPath, "replays")`。首次使用时 `Directory.CreateDirectory` 确保目录存在。
- 文件名 `<id>.tkr`（id 沿用服务端 id，仅 `^[a-z0-9_]+$` 才用于本地路径）。`runtime-data/` 已在 `.gitignore` 忽略，不入库。

### 4.2 模型与回调（`UiModels.cs`、`LobbyPanel.cs`、`ReplayDialog`）

- `LobbyModel` 新增 `CanReplay`（`!_raceActive && !_inReplay`，由 `SyncModels` 填充）。
- `LobbyPanel.DrawInRoom`：在准备按钮下方新增一行两个按钮「下载回放」「播放回放」，`GUI.enabled = Model.CanReplay`；点击分别调 `OnReplayDownload()` / `OnReplayPlay()`；面板高度 `h` 相应加一行（约 34 px，按现有间距对齐）。
- 新增 `ReplayDialogModel`（纯数据）：
  - `Visible`、`Mode`（`None/Download/Play`）、`StatusText`（顶部提示，如「正在获取列表…」「正在下载 x%」「下载完成」「文件损坏」「赛道不匹配，无法播放」）；
  - 服务端行 `ReplayServerRow`：`Id, Time(unix 秒), Room, Track, Players, DurationMs, Size, State(None/Downloading/Downloaded/Failed), Progress(0..1), Error`；
  - 本地行 `ReplayLocalRow`：`Id, Path, Time, Room, Track, Players, DurationMs, Size, Valid, Error`（扫描 `*.tkr`，用 `ReplayFile.ReadMeta` / `Parse` 读头尾与校验；时间取 id 中 `r<epoch>_`，失败用文件修改时间；损坏/不可解析标 `Valid=false` 并给 `Error`）。
- 大厅弹窗（IMGUI，居中约 720×460，带滚动列表，绘制在大厅面板之上并拦截点击穿透）：
  - 下载模式（「下载回放」触发，打开时调 `OnReplayDialogRefresh()` 发 `replay_list`）：每行显示时间（本地 `yyyy-MM-dd HH:mm`）+ 房间 key + 赛道 id + 玩家昵称串 + 时长（`mm:ss`）+ 大小 + 状态/进度条；未下载或失败行可点击 → `OnReplayDownloadPick(id)`；已下载显示「已下载」不可点；下载中显示进度；底部「刷新」「关闭」（`OnReplayDialogRefresh` / `OnReplayDialogClose`）。
  - 播放模式（「播放回放」触发，打开时调 `OnReplayDialogRefresh()` 扫描本地目录）：每行显示时间 + 房间 + 玩家昵称串 + 时长 + 大小；`Valid=false` 红字显示错误、不可点；合法行显示「播放」可点 → `OnReplayPlayPick(path)`；无本地回放时显示「本地还没有下载的回放」；底部「刷新」「关闭」。
- `LobbyPanel` 新增回调：`OnReplayDownload()`、`OnReplayPlay()`、`OnReplayDownloadPick(string id)`、`OnReplayPlayPick(string path)`、`OnReplayDialogRefresh()`、`OnReplayDialogClose()`（弹窗绘制可置于独立的 `ReplayDialog.cs`，由 `NetworkRunner` 挂载并驱动模型）。

### 4.3 下载流程

- 客户端 `NetworkRunner` 发送 `{"type":"replay_list"}` / `{"type":"replay_download","id":"<id>"}`（现有 `TcpGate.SendJson`）。
- 收到 `replay_list` → 填充服务端列表；本地 `<id>.tkr` 存在且可解析的标 `Downloaded`。
- 收到 `replay_chunk`：
  - 校验 `id` 与当前下载中 id 一致、`seq` 在 `0..total-1` 且不重复、`size` 与首块一致；
  - `Convert.FromBase64String(data)` 存入按 `seq` 下标的块数组；累计已收字节数显示进度（`Progress = received / size`）；
  - 收齐（收到 `seq == total - 1` 且全部块存在）后拼接完整字节数组并校验长度 == `size`；`ReplayFile.Parse` 校验通过后先写 `<dir>/<id>.tkr.tmp`，再 `File.Move(tmp, target, overwrite: true)`；标记该行 `Downloaded`，`StatusText` 提示完成，记日志 `[TK] REPLAY_DL_OK id=<id> size=<n> frames=<n> events=<n>`；
  - 任一步失败（base64/长度/解析/写盘/收到对应 error）→ 行标 `Failed` + `Error` 文本，记日志 `[TK] REPLAY_DL_FAIL id=<id> reason=<...>`，清理 `.tmp` 不留半截文件。
- `OnServerError` 开头识别 `REPLAY_NOT_FOUND` / `REPLAY_UNAVAILABLE` / `REPLAY_READ_FAILED`：路由给回放弹窗模型（当前下载行标 `Failed`，`StatusText` 显示对应中文提示）后直接 `return`，不进原有通用错误分支（不改 `_wantRoom`/`_notice`）。
- 同一时间只允许一个下载任务；下载期间点击其他行忽略并提示「正在下载中」。

### 4.4 进入与退出回放（`NetworkRunner`）

- 进入条件：`!_raceActive` 且 `!_inReplay`；比赛中/回放中按钮禁用。
- 进入步骤：
  1. 读文件并 `ReplayFile.Parse`；失败 → `StatusText = "回放文件损坏：" + error`，不进入；
  2. 赛道校验：当前 `TrackData.BuildBlob()` 计算 `ReplayFile.TrackHash(blob)` 与 `file.TrackHash` 比较，并核对 `file.TrackId == _trackId`（当前赛道 id）；不匹配 → `StatusText = "赛道不匹配，无法播放"`，拒绝并记 `[TK] REPLAY_REJECT id=<id> reason=track_hash`（不改动本地文件）；
  3. 若 `_inRoom || _wantRoom`：发送 `{"type":"leave_room"}`，置 `_wantRoom=false; _joinPending=false; _retryJoinAt=0; _inRoom=false`，清 `_roomMembers/_roomState/_joinedKey` 等房间 UI 状态；
  4. 记 `_autoJoinBeforeReplay = _inRoom || _wantRoom || _autoJoin`（默认 true），置 `_inReplay = true`，保存 `_replayFile`，新建 `_replayPlayback = new ReplayPlayback(file)`、`_replayCamera`（默认聚焦 slot 0）；
  5. `ClearRaceState()`、清预测器/`_latest*`/缓冲、丢弃并重建 `_racers`（全部隐藏，采样时由 `EnsureRacer` 按名册创建）、`ClearItemWorld()`；把名册写入 `_slotNames[slot]=name`、`_slotAnimals[slot]=animal`（`AttachCharacter` 用 `_slotAnimals`，配色按 `SlotColorNames[slot % 4]` = Red/Blue/Green/Yellow、prefab `Characters/<Animal>_<Color>`）；
  6. `_lobbyModel.Visible = false`，关闭回放弹窗，显示 `ReplayPanel`；日志 `[TK] REPLAY_START id=<id> frames=<n> events=<n> hash=<u64 hex>`。
- 回放期间：
  - `Update` 开头分支：`if (_inReplay) { PumpTcp(); UpdateReplay(Time.deltaTime); SyncModels(now); UpdateNetStats(now); return; }`——只跑 TCP 心跳/断线重连与回放更新；不调用 `_udp.Poll`/`_kcp.Update`，不跑 `UpdateLobbyKeepalive`、实时输入/预测/`HandleSnapshot`/`UpdateRacers`/实时 `UpdateCamera`。
  - `OnSession` 末尾改为 `if ((autoJoin || _wantRoom) && !_inReplay) SendJoinRoom();`（重连成功不把回放拉回房间）。
  - `HandleSnapshot` 已有 `!_raceActive` 早退；实时 `HandleKcpMessage`/`OnRaceEnd` 等不触发。
- 退出回放（控制条「退出回放」按钮）：
  1. 停播放、隐藏 `ReplayPanel`、隐藏 `_racers`、`ClearItemWorld()`、释放回放对象，`_inReplay=false`；
  2. 恢复摄像机 `SetOverviewCamera()`；光标 `CursorLockMode.None` 且可见；
  3. 恢复大厅：`_lobbyModel.Visible = true`，`_hudModel.RaceVisible=false`，`_minimapModel.Visible=false`，`_roomState="None"` 等大厅默认态；
  4. `_wantRoom = _autoJoinBeforeReplay`；若 `_phase == Online && _wantRoom && !_inRoom` 则 `SendJoinRoom()`（沿用 `_roomKeyInput` 里的房间 key；若房间已开赛/满员按现有 `OnServerError` 流程提示）；
  5. 日志 `[TK] REPLAY_EXIT id=<id> t=<sec>`。

> **大白话**：现在大厅就在赛道画面左下角，所以直接在准备按钮下面加「下载回放」「播放回放」两个按钮。点「下载回放」弹出服务器上的录像清单，挑一局就一截一截拉下来、校验完整后存到本地 `runtime-data/replays/`；点「播放回放」弹出本地已有的录像清单，挑一局就进回放。看回放等于暂时退出房间、不参与联机，但网络心跳照样保持；看完点「退出回放」会自动重新进房。

---

## 5. 客户端回放模块与渲染

### 5.1 新增目录 `TickKart/Assets/Scripts/Replay/`

- `ReplayFile.cs`（纯 C#，无 UnityEngine 依赖，可 EditMode 测）：
  - 常量：`Magic="TKR1"`、`FormatVersion=1`、`FooterMagic="TKRE"`、`HeaderFixedSize=38`、`FooterSize=16`、`TickHz=30`。
  - 结构：`RosterEntry { byte Slot; string Animal; string Name; }`；`ReplayFile` 保存 `byte[] Raw`、头字段（`Version, TickHz, NKarts, TotalLaps, StartTick, TrackHash(ulong), Seed(ulong), TimeoutS, TrackId, RoomKey, HeaderSize, FrameCount, EventCount, EndTick, Size`）、`Roster[]`、每帧索引（`FrameOffset[i]/FrameLen[i]/FrameTick[i]`，不预先对象化全部帧）、事件数组（`Protocol.TkEvent[]`，由 `Protocol.DecodeEvent` 解码，12B 原始字节也可保留用于日志）。
  - 派生：`DurationSec = (EndTick - StartTick + 1) / (float)TickHz`、`DurationMs`。
  - `static bool Parse(byte[] data, out ReplayFile file, out string error)`：按 §2.2 完整校验（小端读取、全程边界检查、不抛异常，失败返回 error）。
  - `bool TryGetFrame(int index, out uint tick, out Protocol.KartState[] karts, out ushort boxMask, out Protocol.SnapshotMissile[] missiles, out Protocol.SnapshotBanana[] bananas)`：复用 `Protocol.DecodeSnapshot(data, FrameOffset[i], FrameLen[i], ...)`。
  - `static bool ReadMeta(string path, out ReplayMeta meta, out string error)`：读头尾字段 + 校验可播（`Valid`）；供本地列表弹窗打开/刷新时一次性扫描（不在 `OnGUI` 每帧重读）。
  - `static ulong TrackHash(byte[] blob)`：FNV-1a 64（§2.3）。
- `ReplayPlayback.cs`（纯逻辑，可 EditMode 测）：
  - 字段：`File`、`Time`（秒，`0..Duration`）、`Playing`、`Speed`（1/2/4 循环）、事件游标 `_nextEvent`、`SnapshotBuffer _buf`、`MaxExtrapolate = SnapshotBuffer.MaxExtrapolateSec`；`float Duration = (FrameCount - 1) / (float)TickHz`。
  - `Advance(float dt)`：`Playing` 时 `Time = min(Duration, Time + dt * Speed)`；把帧推进到 `floor(Time * TickHz) + 2`（钳制 `FrameCount - 1`）并逐帧 `TryGetFrame` → `_buf.Push(tick, karts, 0, 0)`（只用 `Push` 的严格递增校验与 `ServerTime = tick * TickDt`，不依赖 offset/`Sample`）。
  - `Seek(float sec)`：`Time = clamp(sec, 0, Duration)`；`_buf.Clear()` 后推入目标帧前 1–2 帧到 `floor(Time*TickHz) + 2` 的帧重建插值；事件游标重定位到当前时刻之后第一条事件（不补发历史事件/toast）；保持原播放/暂停状态。
  - `TogglePlay()`：末尾（`Time >= Duration - eps`）再按播放时先 `Seek(0)` 再从 0 开始；否则切换 `Playing`。
  - `Sample(...)`：`virtualServerTime = (File.StartTick + Time * File.TickHz) / (double)File.TickHz`，调 `_buf.SampleServerTime(virtualServerTime, out karts, MaxExtrapolate)`；并给出当前基帧（`floor(Time * TickHz)` 对应的帧）的 `BoxMask/Missiles/Bananas/Karts`，基帧变化时供 `ItemVisual.ApplySnapshot` 调用一次。
  - `UpdateEvents(float dt)`：播放头前进跨过事件时刻（`event.Tick / (double)TickHz`）时消费该事件：写日志 `[TK] REPLAY_EVENT t=<sec> type=<type> slot=<slot> a=<a> b=<b> c=<c>`；按事件类型（拾取/使用/命中）对相关车或聚焦车显示 `ItemToast`（文案规则与实时 `HandleKcpMessage` 一致，2 s 消失；暂停时倒计时不推进）。`Seek`/从头重播不补发已过事件。
  - 采样的离散字段（`Rank/LapsDone/Item/DriftState/Flags/DriftCharge`）取较早帧，是车辆列表与 HUD 的数据来源；`last_input_tick` 透传不消费。
- `ReplayCameraController.cs`（UnityEngine 数学，EditMode 可测）：
  - 状态：`Mode = Follow | Free`、`FollowSlot`、`FreeReturnSlot`、`FreePosition/FreeYaw/FreePitch`、跟车平滑当前距离/FOV；常量 `FreeMoveSpeed = 20f`、`MouseSensitivity = 0.12f`（度/像素）、`PitchLimit = 85f`、`MinY = 0.5f`。
  - `SelectSlot(int slot)`：Follow 直接切 `FollowSlot = slot`；Free 时先退出自由并 `FollowSlot = slot`。
  - `StepFollow(int dir)`：`FollowSlot = ((FollowSlot + dir) % n + n) % n`（左键 dir=-1 上一辆，右键 dir=+1 下一辆）。
  - `StepFollowSkipping(int dir, bool[] finished)` / `TrySelectSlot(int slot, bool[] finished)` / `EnsureFollowUnfinished(bool[] finished, byte[] ranks)`：按当前回放时刻已完赛表跳过完赛车（左右键循环跳过、点列表/点完赛车行忽略、全部完赛保持原车）；跟车目标完赛时自动切到名次最靠前的未完赛车（rank 小优先，0 视为最末；仅 Follow 模式生效）。
  - `EnterFree()`：Follow 下按 WASD 任一键触发；`FreeReturnSlot = FollowSlot`；`FreePosition = 当前相机位置`；由当前相机前向反解 `FreeYaw = atan2(fwd.x, fwd.z) * Rad2Deg`、`FreePitch = -asin(fwd.y) * Rad2Deg`（无缝接管）；`Mode = Free`（进入自由后由 `NetworkRunner` 统一锁中心+隐藏鼠标，自由视角中心绘制准星）。
  - `ExitFreeToReturn()`：自由视角下左键或右键**都**调用 → `FollowSlot = FreeReturnSlot`，`Mode = Follow`；若 `ReturnSlot` 已完赛则 `NetworkRunner` 调 `EnsureFollowUnfinished` 改切未完赛车。
  - 自由移动：`forward = Quaternion.Euler(FreePitch, FreeYaw, 0) * Vector3.forward`（仰视时 forward.y > 0）；W/S 沿 `±forward`，`right = Quaternion.Euler(0, FreeYaw, 0) * Vector3.right`，A/D 沿 `±right`；空格 `FreePosition.y += speed*dt`；左 Shift `FreePosition.y -= speed*dt`；最后 `FreePosition.y = max(FreePosition.y, MinY)`；相机旋转 `Quaternion.Euler(FreePitch, FreeYaw, 0)`。
  - 自由鼠标：指针不在 UI 矩形内时 `FreeYaw += dx * sens`、`FreePitch = clamp(FreePitch - dy * sens, -PitchLimit, PitchLimit)`（`Mouse.current.delta`）；在 UI 矩形内不旋转。
  - 跟车镜头（纯函数 `UpdateFollowPose(dt, pos, forward, driftState, baseFov)`）：`wantFov = baseFov + (driftState == 1 ? 8 : (driftState == 2 ? 14 : 0))`，FOV `Lerp(cur, wantFov, 1 - exp(-5*dt))`；`camDist = Lerp(cur, driftState == 2 ? 11.5 : 10, 1 - exp(-5*dt))`；`desired = pos - forward * camDist + up * 4.6f`，位置 `Lerp(cur, desired, 1 - exp(-6*dt))`；`look = pos + up * 1.1f + forward * 3f`；旋转 `Slerp(cur, LookRotation(look - camPos), 1 - exp(-8*dt))`；禁用完赛特写分支。
- `ReplayPanel.cs`（IMGUI，`OnGUI`）+ `ReplayPanelModel`：
  - 仅 `_inReplay` 显示。控制条（屏幕顶部居中，宽约 760 高约 56）：播放/暂停按钮、`Slider` 进度条（0..`Duration`，拖动时 `Seek`，拖动中不被 `Advance` 覆盖）、`mm:ss / mm:ss` 时间、倍速按钮（x1/x2/x4 循环）、「退出回放」按钮、当前模式操作提示（跟车：「左键 上一辆 · 右键 下一辆 · 按 WASD 进入自由视角 · 点击列表切车 · 灰显为已完赛车」；自由：「按 W 朝视角方向移动 · S 后退 · A/D 平移 · 空格 上升 · 左 Shift 下降 · 鼠标转视角 · 左键/右键 回原车 · 按 · 显示鼠标」）；自由视角中心绘制细十字准星（带深色描边）。
  - 左下角车辆列表（宽约 300，标题「车辆」）：每行「名次 昵称 道具名」，道具名用 `HudMath.ItemDisplayName(item)`（0 显示「—」），按名次升序（并列按 slot），当前聚焦车高亮（`▶` 前缀或底色）；**已完赛车保留行但灰显、不显示高亮箭头、点击不触发**；点击未完赛车行 → `OnSelectSlot(slot)`（自由视角下同样生效，退出自由并跟随该车）。不显示动物/颜色。
  - 列表数据由 `ReplayPanelModel.Cars`（每项 `Slot, Rank, Name, Item, Finished`）提供；`NetworkRunner` 每次采样后按当前采样帧（`Rank`/`Item`/`Finished`）与名册昵称刷新（排序：`Rank` 升序、并列 `Slot` 升序）。
  - `IsPointerOverUi(Vector2 screenPos)`（供相机/点击判定）：把 Input System 鼠标位置（左下原点）换算为 GUI 坐标（`y = Screen.height - screenPos.y`）后，判断是否落在车辆列表/控制条矩形内；为 true 或 `GUIUtility.hotControl != 0` 时：自由视角不转视角，左/右键不触发切车/退出自由（该次点击留给 IMGUI 控件）；在 `Update` 读 `wasPressedThisFrame` 之前先判，避免同帧双重消费。
  - 控制条操作：`OnTogglePlay()`、`OnSeek(sec)`、`OnCycleSpeed()`、`OnExitReplay()`。
- `NetworkRunner` 回放接线：
  - 新字段：`_inReplay, _autoJoinBeforeReplay, _replayFile, _replayPlayback, _replayCamera, _replayPanelModel, _replayPanel, _replayDialogModel`、下载状态（当前下载 id/块数组/已收字节/total/size）。
  - `HudModel`（回放中）：`RaceVisible = true`、`TotalLaps = file.TotalLaps`、`TimeoutSeconds = file.TimeoutS`、`ShowTimer = false`、`WaitingForData = false`、`NetworkWarning = false`、`StatusText = ""`、`CountdownText = ""`、`RaceEnd = null`、`Spectating = false`、`SpectateName = ""`、`LocalPid = -1`、`FinishPopupVisible = false`、`FinishWaitResults = false`、`SpectateWaitResults = false`、`HitFlash = false`、`IncomingMissile = false`；聚焦车字段（`LapDisplay`、`Rank`、`KartCount`、`SpeedMps`、`DriftCharge`、`Drifting`、`Boosting`、`ItemHeld`、`Spinning`、`Slowed`、`Stunned`）由当前采样帧的聚焦车填充（语义同实时 `SyncModels`，`KartCount = file.NKarts`）；`LastSnapshotTick` = 当前基帧 tick；`ItemToast/ItemToastRemaining` 由回放事件驱动。
  - `MinimapModel`（回放中）：`Visible = _track != null`、`Track = _track`、`ViewSlot = _replayCamera.FollowSlot`（已完赛则 -1）、`LocalSlot = -1`、`Spectating = false`、`Karts` = 当前采样帧未完赛车（已完赛车不画，含 X/Z/Yaw）。
  - `LobbyModel.Visible = false`。
  - 每渲染帧 `UpdateReplay(dt)`：`_replayPlayback.Advance(dt)`；采样 `karts` 与基帧实体；按当前采样帧填每槽已完赛表（`flags bit3(0x08)` 或 `LapsDone >= TotalLaps`）与名次；`_replayPlayback.UpdateEvents(dt)`；跟车目标已完赛时自动切到名次最靠前的未完赛车（日志 `[TK] REPLAY_FOLLOW_AUTO from=.. to=.. reason=..`）；对每个未完结 slot 0..n-1：`EnsureRacer(slot)`（按 `_slotNames`/`_slotAnimals` 生成 `KartView` + `AttachCharacter`）并 `r.Apply(x, y, z, yaw, speed, extrapolated, driftState, flags, driftCharge)`，已完赛 slot 隐藏（`SetActive(false)`）；基帧变化时 `_itemVisual.ApplySnapshot(boxMask, missiles, bananas, baseFrameKarts, playbackTimeSec)`；`_itemVisual.Tick(playbackTimeSec, playing ? dt * speed : 0)`（暂停时动画暂停）；输入采样先判 `IsPointerOverUi`：自由模式鼠标转视角，跟车/自由左键右键逻辑（跟车 `StepFollowSkipping`，自由 `ExitFreeToReturn` + 回原车已完赛改切未完赛车，详见 §5.1 相机控制器），WASD 进自由；光标：跟车 `None`+可见（`_replayCursorShown` 复位），自由默认 `Locked`+隐藏，自由中按 `·` 切换 `_replayCursorShown` 临时显示鼠标；`_replayCamera` 更新主相机位置/旋转/FOV（跟车姿态或自由姿态）；刷新 `ReplayPanelModel` 车辆列表（含 `Finished`）/时间/进度/倍速状态。
  - `OnRaceEnd`（实时）：`RaceEndView` 增加 `string ReplayId`（解析 `replay_id`，无则 null），日志输出 `replay_id=<...>`。
  - `OnSession`、`OnServerError`、`Update` 的守卫见 §4.3/§4.4；`UpdateNetStats` 保持可用。

> **大白话**：播放回放时不需要联网算东西，就是把文件里的快照按 30Hz 一帧帧喂给和实时完全相同的插值器，再驱动现有的车模型、道具箱/导弹/香蕉、HUD 和小地图，看起来就像当时那局。左下角列出每辆车的名次、昵称和当前道具，点一下就切到那辆车；左键/右键是上/下一辆车；按 WASD 就「脱离」车身飞出去自由看，W 朝镜头看的方向飞（抬头就上天），空格再往上、Shift 往下，鼠标往哪动镜头往哪转；自由视角里左键右键都会飞回飞出去前跟着的那辆车，点左下角列表也会直接切到点中的车。

---

## 6. 测试与验收工具

### 6.1 C++（`simcore`）

- 新增 `simcore/include/simcore/replay.h`、`simcore/src/replay.cpp`：内存级 build/parse 参考编解码（复用 `tc_decode_snapshot` / `TcEvent`），`replay_track_hash(blob, len)` FNV-1a 64（`uint64_t`）。
- 新增 `simcore/tests/test_replay.cpp`（接入 `simcore/CMakeLists.txt` 的 tests 列表与 `add_test`）：
  - FNV-1a 64 黄金向量：空串、`"123456789"`、若干随机字节；
  - 构造合法回放（多帧 v4 快照 + 事件）→ build → parse 往返，全字段一致、同输入两次 build 字节相同；
  - 拒绝路径：长度不足、magic 错、version ≠ 1、header_size 越界、名册越界、Footer magic 错、`region_end < header_size`、帧区长度与 frame_count 不符、payload_len 与内容不符、快照 n ≠ n_karts、帧 tick 非递增/不连续、首末帧 tick 与 Header/Footer 不符、tick_hz ≠ 30、事件区截断。
- 现有 gtest（`test_sim/test_protocol/test_track/test_items`）保持全绿。

### 6.2 Lua（`server/test/test_replay.lua`）

- 沿用现有测试方式（`server/test` 已在 `luaservice` 路径；参考 `test_room_items.lua` 的 `skynet.start` + `skynet.exit`）。
- `rules.replay` 纯函数：`fnv1a64` 黄金向量；`build` + `parse_meta` 往返（名册、UTF-8 昵称、事件、Footer、size 一致）；损坏/截断/版本/长度/tick 非连续拒绝。
- `replay` 服务（`skynet.newservice("replay", <临时目录>, <小 max_bytes>, <小 list_max>)` 覆盖目录与上限，测试结束清理临时目录）：
  - `save` 合法文件 → `{ok=true,id,size}`；`list` 倒序/字段完整/`duration_ms` 正确/条数受 `list_max` 限制；
  - `stat` / `read_chunk`：分块重组字节与保存字节完全相同、EOF 截断、越界参数/未知 id/路径穿越 id 返回 `REPLAY_NOT_FOUND` 或 `BAD_ARGS`；
  - `save` 坏字节返回 `BAD_REPLAY` 且不产生 `.tkr`/`.tmp`；
  - 小 `max_bytes` 多局触发裁剪：最旧被删、最新保留、总量 ≤ 上限（单文件超上限时仅保留最新 1 条）；
  - 启动扫描：同一临时目录再起一个 `replay` 服务实例，验证从磁盘重建索引、跳过坏文件、清理残余 `.tmp`。
- `room` 录制集成（仿 `test_room_items.lua`：stub `hotfix/udp_rt/kcp_rt/room_mgr` + `skynet.newservice("room", key)`，临时目录启动 `replay` 服务，4 名假玩家用 `test_bootstrap` pid）：
  - ready 过 3 s 倒计时进入 `Racing`（复用冗余输入下发）；用快速方式触发 `finish_race`（如全员 offline/abandoned 判 `all_finished`，或短局道具事件）写入磁盘；断言：
    - `race_end.replay_id` 存在且对应文件存在；`parse_meta` 合法、`track_hash == rules.replay.fnv1a64(track.blob)`、`track_id/room_key/roster(animal+name)/total_laps/timeout_s/tick_hz=30` 正确；
    - 帧数 = `Racing` 期间 `send_snapshot` 次数（coast 期不录），事件与经 stub kcp 下发的事件字节一一对应（同 tick/同字节）；
    - 首帧 tick = 录制 `start_tick`、末帧 tick = Footer `end_tick`、帧 tick 连续；帧可被参考解码器解出；
    - 中途全员离场 `quit_room` 不落盘。

### 6.3 Unity EditMode（`TickKart/Assets/Tests/EditMode/`）

- 新增 `ReplayFileTests.cs`：`TrackHash` 黄金向量；合成合法回放 → `Parse` 全字段/帧定位/事件/名册（含 UTF-8 昵称）；覆盖 §2.2 各类拒绝（magic/version/截断/越界/坏 Footer/长度不符/n 不符/tick 非连续/首末 tick 不符/hz 错）均返回 error 且不抛异常；`ReadMeta` 字段解析。
- 新增 `ReplayPlaybackTests.cs`：时长公式；`Advance` 推进与倍速 x1/x2/x4；末尾停住、再播从头；`Seek` 重建插值并正确采样（中间/末尾/负数/超界钳制）；只 push 严格递增帧；事件游标只在播放头跨过事件 tick 时消费一次、Seek 后不补发历史事件。
- 新增 `ReplayCameraTests.cs`：Follow/Free 切换状态；进入自由记录 `ReturnSlot`；自由中左键/右键都回 `ReturnSlot`；`SelectSlot` 在 Follow/Free 均生效且 Free 退出自由；`StepFollow` 循环上/下一辆；`StepFollowSkipping`/`TrySelectSlot`/`EnsureFollowUnfinished` 跳过/忽略已完赛车与自动切到名次最靠前的未完赛车；自由移动向量（W 沿相机前向含仰视 Y 上升、S 反向、A/D 水平平移、空格 +Y、Shift −Y、Y 下限 0.5）；鼠标转视角增量与俯仰 ±85° 限幅；指针在 UI 上时不旋转。
- 现有 11 个测试文件、132 例 EditMode 保持全绿。

### 6.4 端到端 smoke（`tools/smoke/dod_s5.py`）

- 参照 `tools/smoke/tcp_login.py` 的 u32 BE + JSON 帧收发：
  1. 登录（配合 bot/第二客户端开赛并跑完一局，复用既有 smoke 的进房 ready 流程）；
  2. 收到 `race_end` 且含 `replay_id`；
  3. 发 `{"type":"replay_list"}` → 返回列表含该 id，字段完整；
  4. 发 `{"type":"replay_download","id":...}` → 收齐 `replay_chunk`（`seq` 连续 `0..total-1`、仅最后一块 `eof=true`、末块截断 < 32768），base64 解码重组字节长度 == `size`；
  5. 校验重组字节：`TKR1` 头、`header_size`、`track_hash` 与服务端/客户端赛道 blob 哈希一致、帧区长度与 Footer `frame_count`/`event_count`/`end_tick` 自洽、`TKRE` 尾；
  6. 发未知 id 的 `replay_download` → 收到 `{"type":"error","code":"REPLAY_NOT_FOUND"}`；
  7. 输出 `DOD_S5_OK id=<id> size=<n> frames=<n> events=<n>`，退出码 0。
- 该脚本在部署后的服务器（或 WSL 本地服务端）上由用户执行；bot 协助方式与现有 smoke 一致。

> **大白话**：每层都有自动化检查：C++ 测编解码和格式校验，Lua 测回放服务存/列/裁旧/分块读和房间录制落盘，Unity 编辑模式单测测文件解析、播放时间轴和自由镜头逻辑，最后有一个端到端脚本真实登录跑一局，确认服务端列表里有这局、能一块块下完整、内容校验正确。

---

## 7. DoD 与验收

### 7.1 完成定义（DoD）

1. `simcore` CMake 构建通过，`test_replay` 与既有 gtest 全绿；
2. `server/test/test_replay.lua` 通过且既有 Lua 测试保持通过；
3. Unity 编译通过，EditMode 新增回放测试 + 既有 132 例全绿；
4. `build.sh`/`deploy.sh` 可用，服务启动自动建 `runtime-data/replays/`；真实打一局后 `race_end` 带 `replay_id`，列表可见，`dod_s5.py` 输出 `DOD_S5_OK`；
5. Unity 实机：大厅（默认直接进房）准备按钮下方有「下载回放」「播放回放」；下载弹窗列服务端回放、能下载并显示已下载；播放弹窗列本地回放、能进入回放；回放画面与实时一致（车辆/道具/名次/位置），控制条可播放/暂停/拖动/倍速，左下角车辆列表显示「名次 + 昵称 + 道具名」，点列表切车、左键上一辆、右键下一辆，WASD 进自由视角（W/S/A/D 移动、空格升、Shift 降、仰视 W 上升、鼠标直接转视角），自由视角左键/右键都回到进自由前那辆车，自由视角点列表正常切到点中的车，退出回放后回大厅并自动重新进房；
6. 赛道 hash 不匹配/损坏文件被拒绝并提示；超上限裁剪（单元测试用小上限覆盖）最旧被删、最新保留；
7. 文档：`shared/replay_format.md` 入库；roadmap 与设计文档 15Hz 描述同步为 30Hz；验收报告入 `docs/superpowers/reports/`。

> **大白话**：验收就是——跑一局、服务端自动存了录像并告诉客户端编号；大厅点「下载回放」能看到并下载；点「播放回放」能看；播放时能暂停、拖进度、加速；左下角每辆车的名次昵称道具清楚，点车切换、左右键换车、按 WASD 飞起来自由看、鼠标转视角、左右键或点列表回到车上；退出后还能继续正常玩；换赛道或文件坏了不会乱播；服务器录像超过 200MB 自动删最旧的。

### 7.2 构建与运行

- `simcore`：沿用现有 CMake 构建与测试命令（`CMakeLists.txt` 新增 `src/replay.cpp`、`tests/test_replay.cpp`）。
- 服务端：`server/deploy/build.sh` 打包 → `deploy.sh` 部署（创建远端 `runtime-data/replays/`）→ systemd 重启；本机 WSL 运行 `skynet/skynet etc/config` 时回放目录解析为仓库 `runtime-data/replays/`（相对 `server/` 的 `../runtime-data/replays`）。
- Lua 测试：沿用现有 WSL 启动方式运行 `test_replay.lua`。
- Unity：打开工程编译，EditMode 测试通过；实机运行 `SampleScene`，默认直接进房，准备按钮下方可见两个回放按钮。

---

## 8. 文件结构（S5 新增/修改）

```
shared/
  replay_format.md                    # 新增：回放文件格式 v1 规范（三端实现共同依据）
simcore/
  include/simcore/replay.h            # 新增：回放编解码与赛道 hash 声明
  src/replay.cpp                      # 新增：参考 build/parse 与 FNV-1a 64
  tests/test_replay.cpp               # 新增：往返 + 黄金向量 + 拒绝路径
  CMakeLists.txt                      # 修改：加入 replay.cpp 与 test_replay
server/service/
  rules/replay.lua                    # 新增：纯格式模块（fnv1a64/build/parse_meta）
  replay.lua                          # 新增：回放存储/列表/分块/裁剪服务（注册 "replay"）
  room.lua                            # 修改：录制钩子、race_end.replay_id、quit_room 丢弃
  agent.lua                           # 修改：replay_list / replay_download 消息与 replay_chunk 推送
  config.lua                          # 修改：REPLAY_DIR / REPLAY_MAX_BYTES / REPLAY_LIST_MAX / REPLAY_CHUNK_SIZE
  main.lua                            # 修改：启动 "replay" 服务
server/test/
  test_replay.lua                     # 新增：纯模块 + replay 服务 + room 录制集成测试
server/deploy/
  deploy.sh                           # 修改：创建远端 runtime-data/replays/
tools/smoke/
  dod_s5.py                           # 新增：登录→列表→分块下载→校验端到端脚本
TickKart/Assets/Scripts/Game/
  UiModels.cs                         # 修改：LobbyModel.CanReplay、RaceEndView.ReplayId、回放弹窗/面板模型
  LobbyPanel.cs                       # 修改：下载/播放按钮与回放弹窗回调
  NetworkRunner.cs                    # 修改：下载流程、进出回放、Replay 接线、OnServerError/OnSession/Update 守卫
TickKart/Assets/Scripts/Replay/
  ReplayFile.cs                       # 新增：回放文件解析/校验/元数据/赛道 hash
  ReplayPlayback.cs                   # 新增：虚拟播放时间、SnapshotBuffer 驱动、Seek/倍速/事件游标
  ReplayCameraController.cs           # 新增：跟车/自由视角状态机与移动/鼠标
  ReplayPanel.cs                      # 新增：控制条 + 车辆列表 + UI 指针判定（IMGUI）
  ReplayDialog.cs                     # 新增：服务端/本地回放列表弹窗（IMGUI）
TickKart/Assets/Tests/EditMode/
  ReplayFileTests.cs                  # 新增
  ReplayPlaybackTests.cs              # 新增
  ReplayCameraTests.cs                # 新增
docs/superpowers/
  plans/2026-12-13-tickkart-s2-s6-roadmap.md      # 修改：S5 任务 30Hz 与实现同步
  specs/2026-12-13-tickkart-server-design.md      # 修改：15Hz → 30Hz、容量与下载表述
  reports/<date>-s5-acceptance.md                 # 新增：验收报告（执行阶段末）
```

---

## 9. 风险与注意事项

- 回放帧与快照 v4 强耦合：未来改快照格式需升级回放 `version` 或保持旧版解析兼容；本阶段 `TC_VERSION` 不变。
- 自由视角点列表与鼠标转视角冲突：指针落在列表/控制条矩形内时禁用转视角与切车/退出点击，且 `GUIUtility.hotControl != 0` 同样拦截；需注意 `Update`（Input System）与 `OnGUI` 的时序，避免同一次点击既点按钮又触发相机逻辑。
- 光标状态（2027-01-02 实机反馈补充）：实时比赛开赛后 `CursorLockMode.Locked` + 隐藏（FPS 式锁屏幕中心），本机完赛弹窗出现自动显示，按 `·`（Backquote）切换显示/隐藏；大厅/倒计时/结算后回 Ready 始终 `None` + 可见。回放跟车鼠标始终 `None` + 可见（直接操作控制条/车辆列表）；自由视角默认 `Locked` + 隐藏（中心有准星），按 `·` 临时显示鼠标（`None` + 可见，自由视角显示鼠标时暂停鼠标转视角）；退回跟车/退出回放恢复 `None` + 可见。
- 完赛隐藏位（flags bit3 0x08，2027-01-02 实机反馈调整）：回放按当前回放时刻判断完赛车（`flags bit3` 或 `LapsDone >= TotalLaps`），已完赛车 3D/小地图不再显示、列表保留行但灰显不可点、左右键与点列表跳过它；跟车目标完赛/自由视角回原车已完赛时自动切到名次最靠前的未完赛车（与实时客户端/观战逻辑一致）；拖动进度条回退到完赛前会重新显示。
- 回放期间网络：只跑 `PumpTcp`，`OnSession` 重连不得触发 `SendJoinRoom`，否则会被拉回房间/收到比赛消息干扰回放；退出回放后恢复自动进房，若房间已开赛/满员按现有错误流程提示。
- `replay` 服务：`save` 为同步调用（写盘在房间 `finish_race` 路径上，单文件 1–2MB 可接受）；`read_chunk` 每块 32KB 低于 `TcpGate` 1MiB 单帧上限；id 必须白名单校验防路径穿越。
- 录制时机与 coast：`send_snapshot` 录制条件必须限定 `rec_active and state == "Racing"`，否则可能录进 coast 滑行帧导致 tick 不连续/首末不符。
- `rec_roster` 需从 `members` 取 animal/name（`race_slots` 不存 animal），默认值 `cfg.DEFAULT_ANIMAL` / 空名兜底，且与 slot 顺序一致。
- 性能：帧索引只存 offset/len/tick，`TryGetFrame` 复用 `Protocol.DecodeSnapshot`，单局约 5400 帧内存开销极小；本地列表扫描只在弹窗打开/刷新时执行一次，不在 `OnGUI` 每帧读盘。
- 部署：`deploy.sh` 的 `rm -rf /opt/tickkart/server` 不影响 `runtime-data/replays`（位于 `server/` 外一层）；需确保目录存在且运行用户可写。
- 脱敏：文档/日志不写真实 IP、SSH 凭据、主机名、本机用户名/绝对路径；玩家昵称按游戏内原样记录。

> **大白话**：需要注意的就几件事：回放格式和现在的快照格式绑在一起，以后改快照要顺带升回放版本；自由视角里鼠标转镜头和点左下角列表会打架，所以鼠标在列表/按钮上时不转也不切车；回放时车辆即使完赛也不能被隐藏掉；看回放期间保持网络心跳但别让自动进房把回放打断；服务端分块每块 32KB 别超过 TCP 单帧上限、文件名 id 要校验防乱读文件；录制只在比赛进行中，别把滑行期录进去。
