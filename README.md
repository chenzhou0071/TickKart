# TickKart

卡丁车联机原型（**S4 客户端预测与校正**）：Unity 6 客户端 + skynet（C + Lua）权威服务端。在 S3（完整卡丁车物理/赛道进度/名次/2 圈比赛状态机/热重载 + 道具系统）基础上新增客户端预测与校正：协议 v4（字节布局不变，输入 tick 语义改为服务器 tick 调度键）；服务端 `room.lua` 每槽 64 帧输入环、按 tick 消费（缺失沿用上一帧并累计 `dup`）、`input_stats` 诊断、正常开赛 `race_start.tuning`（27 字段）与比赛中 hotfix `tuning_update` 广播；客户端新增 `NetClock`（30Hz 快照估计服务器 tick、RTT lead 防抖、60s 漂移窗口）、`Predictor`（64 帧状态环 + 输入环、回滚重放到快照同号帧并重放未确认输入、误差 <0.5m 视觉偏移平滑吸收 / ≥0.5m 瞬移、受击 `Flags & 0x70` 进入 Follow 跟随后恢复重放）、`NetworkRunner` 每渲染帧按 `TargetPredTick = EstServerTick + lead` 追赶（每帧最多 4 步）；本机显示统一走 `SelfView` 驱动渲染/HUD/小地图/相机/autopilot；F1 网络调试面板 `NetStatsPanel`（注入 delay/loss、rtt/upLoss/downGap、lead/drift、重放与校正统计）；每秒日志与 `[TK_DONE]` 追加预测字段；bot 与 `dod_s2.py`/`dod_s3.py` 适配 tick 化 5 帧冗余输入，bot 新增 `--rounds` 多局；10 分钟延迟/丢包端到端验收（12-25 初验完成）；12-26 增补：对手统一时间轴 + 差分运动学外推（`SnapshotBuffer.SampleServerTime(est, ..., PredictionExtrapolateSec=0.4)`）、预测端车车碰撞与碰撞残差混合（`Predictor.ApplyLocalCarCollisions`、`_oppOffX/Z`、`OppBlendTau=0.12s`）、对手渲染平滑 `ApplyOpponentSmooth`（`OppSmoothTauSec=0.09s`、`OppSnapDist=2.5m`）、服务端扫掠圆车车碰撞/墙角滑动/柔和撞墙碰车、连续反打 4 tick 翻转保留蓄力、漂移减速 8→15 m/s²、`ProximityDetector` 保留默认关闭（`ProxFollowEnabled=false`）；gtest 71/71、EditMode 132/132，桌面与公网已同步。

## 架构

```
┌──────────────────────────────────┐    TCP 9001 控制面（JSON）   ┌──────────────────────────────────────┐
│ Unity 客户端（TickKart/）        │◄────────────────────────────►│ skynet 服务端（server/）             │
│  LocalInput / TrackPilot(自动)   │  login/join_room/ready/...   │  tcp_gate → agent / room_mgr         │
│  TcpGate（后台读线程+队列）      │  race_start{tuning}/tuning_update│  room：30Hz tick + 64帧输入环 + v4 快照广播 │
│  UdpRt + KcpChannel + Snapshot   │  事件：lap/finish/rank_change│  hotfix：tuning.lua + items.lua 双通道│
│  NetClock + Predictor + SelfView │  /race_end/room_kicked       │  udp_rt（9002）/ kcp_rt（ch1 事件）   │
│  ItemVisual/Hud/Minimap/NetStats │◄────────────────────────────►│  simcore C++17（物理/赛道/道具/协议） │
│  KartView/LobbyPanel(F1 统计)    │  UDP 9002 实时面（二进制）   │                                      │
└──────────────────────────────────┘  ch0 快照/输入  ch1 KCP 事件 └──────────────────────────────────────┘
        shared/：协议常量、赛道数据   simcore/：双端共享模拟核心（CMake + gtest）
        tools/bot/：无头测试客户端（含赛道自动驾驶/多局）/压测   tools/smoke/：TCP/房间/UDP/赛道/DoD 冒烟验收脚本
```

## 目录说明

| 路径 | 说明 |
|---|---|
| `TickKart/` | Unity 6000.3.21f1 工程（URP 17.3 + Input System 1.20）：`Assets/Scripts/Net/`（协议 v4/TCP/UDP/KcpChannel/`NetClock`/JSON）、`Sim/`（`SimNative` 绑定，KartState 72B 含 item 字段；`Predictor` 预测/回滚/平滑/Follow/对手车车碰撞与残差混合；`ProximityDetector` 接近威胁检测，默认关闭；`TuningConfig` 27 字段 108B）、`Dev/`（`NetStatsPanel` F1 面板与 `NetStatsModel`）、`Game/`（NetworkRunner/LocalInput/TrackData(TKT1)/TrackVisual/KartView/ItemVisual/ItemSlotPreview/Hud/Minimap/LobbyPanel/TrackPilot/NetSimulator）、`TrackAuthoring/`（赛道导出工具）；`Assets/Art/{Karts,Characters,Props}` 与 `Assets/Resources/{Karts,Characters,Props}`（BlueFlash 车模/角色 + 道具箱/导弹/香蕉/加速 Prefab）；`Assets/Tests/EditMode`（11 个测试类 132 例） |
| `server/` | 服务端：`skynet/`（vendor 源码+构建产物）、`service/`（Lua 服务：tcp_gate/agent/room_mgr/room/udp_rt/kcp_rt/hotfix，以及 `rules/{tuning,items,track,race}.lua`）、`luaclib/`（`tickkart_core.so`、`lua_kcp.so` C 模块）、`etc/config`、`test/`（test_core/track/items/race/hotfix/room_inputs/room_items/room 及 5 个 stub）、`deploy/`（构建/部署脚本与 systemd 单元） |
| `simcore/` | 服务端与客户端共享的 C++17 模拟核心：赛道投影/检查点/回绕、载具物理（漂移/Boost/碰撞/倒车）、道具规则（道具箱/导弹追踪/香蕉/命中叠加）、协议 v4 编解码（布局同 v3），Windows 产 DLL / Linux 产 `.so`，含 gtest 单测（71 例） |
| `shared/` | `tracks/track01.json`（漂移回环赛道 "TickKart Drift Loop"，schema v2，3207 点 / 约 1603.5m / 路宽 14m / 8 检查点 / 16 个道具箱 4 组×4 并排）、`vectors/golden.json`（C++/C# 双端黄金样本，header 版本字节 04，含 31B 车体快照与 12B 道具事件） |
| `tools/bot/` | C++ 无头 bot（含 `--autopilot track` 赛道自动驾驶、自动用道具、KCP 道具事件接收校验 `KCP_EVT_OK/FAIL`、tick 化 5 帧冗余输入、`--rounds` 多局）、弱网/KCP 测试、N 房×M bot 压测（`tickkart_bot.exe` / `tickkart_loadtest.exe`） |
| `tools/smoke/` | Python 冒烟与 DoD 验收脚本（`check_track.py`、`tcp_login.py`、`room_flow.py`、`udp_move.py`、`dod_s1.py`、`dod_s2.py`、`dod_s3.py`） |
| `docs/superpowers/` | 规格（specs）、实现计划（plans）、验收报告（reports） |
| `runtime-data/` | 本地运行产物（打包 exe、日志、部署 tar 等），不入库 |

## 端口与配置

| 端口/协议 | 用途 |
|---|---|
| TCP `9001` | 控制面：u32 大端长度 + UTF-8 JSON。上行 `login`/`join_room{key,animal?}`/`ready`/`set_animal`/`finish_action{action:"spectate"|"continue"}`/`pong`；下行 `session`/`room_joined`/`room_state`/`countdown`/`race_start{track,slot,timeout_s,spectator?,tuning?}`/`tuning_update{tuning}`/`lap`/`finish`/`rank_change`/`race_end`/`results_show`/`room_kicked`/`error`/`ping`（正常开赛 `race_start` 含 27 字段 `tuning`；观战/重连观战/完赛观战 `spectator=true` 的 `race_start` 不带 `tuning`；hotfix 成功更新 tuning 后向房内成员广播 `tuning_update`；`race_end.coast_s>0` 滑行展示期内服务端在展示期结束或收到 `finish_action{action:"continue"}` 时广播 `results_show`，全员同时显示战绩面板） |
| UDP `9002` | 实时面：16B 小端头（magic `0x544B`、ver 4、ch、seq、ack、token_hash）+ ch0 payload（`0=HELLO`、`1=INPUT` 头 1B 帧数 count(1..8，常规 5 帧冗余) + 每帧 8B `<I4bBBB` tick/steer/throttle/brake/buttons：`tick` 语义为「预计服务器将消费的服务器 tick」，服务端每槽 64 帧输入环只接受 `consumed < tick <= consumed+64`、同 tick 最新覆盖、缺帧沿用上一帧并记 `dup`，活跃车快照 `last_input_tick` 恒等于快照 tick；buttons bit1=使用道具 Z、`2=SNAPSHOT` v4（布局同 v3：`u32 tick + u8 n + n×31B 车体`（id/x/y/z/yaw/speed/last_input_tick/laps_done/rank/drift_state/flags/drift_charge/item）+ `u16 box_mask`（第 k 箱 active 置 bit k）+ `u8 n_missiles + n×14B`（id/owner/x/z/yaw）+ `u8 n_bananas + n×10B`（id/owner/x/z）；flags bit4=打转、bit5=减速、bit3=完赛隐藏）；ch=1 为 KCP 包（16B 头后直接是 IKCP 包，承载 12B 道具事件 `<BBBBHIBB>`：type/a/b/c/seq(u16)/tick(u32)/slot/pad；type 1=item_get（a=箱 id，b=道具 1 加速/2 导弹/3 香蕉）、2=item_use（a=道具，b=实体 id，加速为 0）、3=hit（a=道具来源类型，b=发射者 slot，c=实体 id），seq 每房每局从 1 递增、65535 回绕） |

`server/service/config.lua` 主要参数：`MAX_PLAYERS_PER_ROOM=4`、`TICK_HZ=30`、`SNAPSHOT_HZ=30`、`TOTAL_LAPS=2`、`RACE_TIMEOUT_S=240`、`RESULTS_DURATION_S=5`、`FINISH_COAST_S=5`、`RECONNECT_GRACE_S=60`、`UDP_AWAY_S=5`、`TCP_PING_INTERVAL_S=5`、`TCP_PONG_TIMEOUT_S=15`、`TUNING_PATH="service/rules/tuning.lua"`、`ITEMS_PATH="service/rules/items.lua"`、`ANIMALS={fika,mimi,mochi,pudding}`、`DEFAULT_ANIMAL="fika"`。

玩法数值集中在 `server/service/rules/tuning.lua`（27 项，唯一数值来源，每 tick 打包 27×f32=108B 传给 sim_core）：极速 30 m/s、满抓地转向角速度 2.3 rad/s、街机式漂移甩尾（锁定甩尾方向、转向倍率 1.2、侧滑角稳态约 0.46 rad、反打 0.4 倍收弧；连续反打约 0.1s（4 tick）自动翻转甩尾方向且保留蓄力；漂移有摩擦减速，手刹按本次漂移蓄力 8→15 m/s²（满蓄全油门净减 4.5 m/s²）；漂移蓄力按集气槽累计存储：单次满蓄 1.2s 或约 2~3 次短漂移攒满，未满松手保留已存进度，攒满松手自动 Boost 1.5s 并清空槽、极速 ×1.3；HUD 集气条常驻显示累计进度与百分比）、倒车极速 6 m/s、撞墙柔和模型（越界仅夹回；按撞击角缩放切向掉速：冷却 0.25s 外首次 `WALL_LOSS=0.75`，持续擦墙摩擦 `WALL_SCRAPE_LOSS=0.60/s`；法向轻弹 `WALL_BOUNCE=0.15`（30 m/s 正撞约 −4.5 m/s 倒车编码）、车头限速 `WALL_ALIGN_RATE=2.0 rad/s` 向墙切线平滑对齐、墙角沿新切线滑出不卡死）、车车碰撞扫掠圆模型（最多 16 车，步初→步末相对位移与进入半径 `2*CAR_RADIUS−0.02` 求交；按法线接近速度与参考 15 m/s 比值缩放损失与回弹 `CAR_BOUNCE=0.20`：轻碰仅推开不弹开、快撞才掉速弹开；前向冲量改速度、侧向转成侧滑且限幅 `CAR_SLIP_DEFLECT_MAX=0.25 rad`）、普通态转向限速 22 m/s 等。修改该文件后服务端 ≤1s 自动热重载并推送到所有房间（日志 `TUNING_RELOAD version=<n> max_speed=<v>`；房间同时向房内成员广播 `tuning_update{tuning}`，客户端替换本地 tuning 并从下一帧快照 Resync；非法内容打印 `TUNING_RELOAD_FAIL` 并保留旧值）。

道具数值与抽取权重集中在 `server/service/rules/items.lua`（16 项字段 + `DRAW` 权重表，热重载时打包 64B=16×f32 传给 sim_core）：拾取半径 2.5m、箱重生 3.0s（单槽：已持道具不再拾取）、导弹速度 55 m/s、转向速率 2.2 rad/s、命中半径 1.8m、打转 1.0s、减速至 40%×1.5s、车头前 1.5m 发射；香蕉每车上限 2、命中半径 1.6m、打转 1.4s、减速至 30%×1.5s、车后 1.5m 放置；被打转/减速期间左右转向失效；`DRAW` 按名次段加权（lead 30/30/40、mid 35/35/30、trail 45/45/10，对应加速/导弹/香蕉；单人房或第一名取 lead，最后一名取 trail，其余 mid）。修改该文件后同样 ≤1s 热重载（日志 `ITEMS_RELOAD version=<n> missile_speed=<v> box_respawn_s=<v>`、房间 `ROOM_ITEMS_UPDATE`；非法内容打印 `ITEMS_RELOAD_FAIL` 并保留旧值）。

## 客户端预测与校正（S4）

- **启用与初始化**：非观战 `race_start` 带 `tuning`（27 字段）；客户端 `TuningConfig.TryBuildBlob` 生成 108B tuning blob（缺字段/非法回退默认表并打印 `[TK] tuning invalid fallback`），`TrackData.BuildBlob()` 生成 TKT1 赛道 blob，`Predictor.Init` 绑定本机发车格；比赛开始后输入/预测走 `NetClock` + `Predictor`（观战/赛中重连观战/完赛观战不启用，完全走 S3 快照渲染路径）。
- **每渲染帧推进**（`UpdateInput`）：`TargetPredTick = EstimatedServerTick(now) + lead`（`lead = clamp(floor(0.5 × RTT / TickDt) + 2, 2, 8)`，RTT < 66.7ms 时保持最低 2；上升立即生效、下降需持续 1s；`NetClock` 由 30Hz 快照 EMA 估计 offset，60s 窗口统计漂移 `DriftTicksPerMin`）。`lag = TargetPredTick - CurTick`：`lag > 16` 暂停并等 `Resync`；`0 < lag ≤ 16` 每帧最多推进 4 步——每步采样输入（键盘 `LocalInput.Poll()` 或 autopilot `TrackPilot`）→ 量化为 4 字节（与 sim_core 完全相同的 i8/u8 口径）→ 写入最近 5 帧发送环（帧号 = 预测 tick）→ `Predictor.Advance`（Predict，含对手外推与预测端车车碰撞）或 `AdvanceIdle`（Follow）经 `SimNative.SimStep`（n=1，`simcore.dll` 同源物理）推进 1 tick → 打包发送 5 帧冗余 INPUT。`lag ≤ 0` 不采样不发包；首帧快照 `PRED_INIT` 建立基线后按上述追赶；未同步/观战/完赛保留 30Hz 零输入 keepalive。
- **快照校正**（`HandleSnapshot` → `Predictor.OnSnapshotSelf`）：以快照 `tick` 为锚点回滚到同号帧、用输入环重放未确认输入到当前预测帧；`|e| < 0.001m` 无校正、`0.001 ≤ |e| < 0.5m` 转入视觉偏移 `VisOff`（`SmoothTau` 衰减，显示坐标不跳，计入 `SmallCorrections`）、`|e| ≥ 0.5m` 立即瞬移并计入 `HardCorrections`（日志 `PRED_HARD`、60s 滑窗 `hardPerMin`）；状态环缺失/间隔 ≥64 帧/tuning 变更等触发 `PRED_RESYNC`。
- **对手外推与预测端车车碰撞（12-26 增补，超出 spec 第 14 行原「不在 S4」范围）**：预测/Follow 路径统一时间轴 `est = NetClock.EstimatedServerTime(now)`；对手快照用 `SnapshotBuffer.SampleServerTime(est, ..., PredictionExtrapolateSec=0.4)` 采样，`Push` 时由相邻两帧差分估计每车世界速度 `Vx/Vz` 与角速度 `YawRate`（间隔 >200ms、隐藏车、速度 >60 m/s 或 NaN 回退「朝向×speed」且 `YawRate=0`，角速度限幅 15 rad/s），晚于最新帧时按 `yaw = Yaw + YawRate×gap` 与半程旋转平均速度方向做圆弧近似外推（最多 0.4s，超上限定格）；`Predictor.SetOpponentSnapshot` 每帧同步最新对手快照与运动学，`Advance`/回滚重放中按 `secEnd = clamp((tick − _oppTick)×dt, ±0.4s)` 直线外推对手并复刻服务端扫掠圆/柔和推挤（双方各推一半），对手那半份位移累计为残差 `_oppOffX/Z[id]`（随状态环回滚点记录于 `_oppOffRingX/Z`，最多 8 车），渲染时仅 Predict 模式经 `GetOpponentBlendOffset` 叠加到对手采样位置并按 `OppBlendTau=0.12s` 指数衰减回权威；`NetworkRunner.ApplyOpponentSmooth` 对对手做前馈 + 指数收敛平滑（`OppSmoothTauSec=0.09s`、首次或偏差 >`OppSnapDist=2.5m` 直接对齐）。方案三 `ProximityDetector`（接近威胁检测）代码与测试保留但 `ProxFollowEnabled=false` 默认关闭。
- **离散交互不预测**：道具拾取/使用、被导弹/香蕉命中、过圈/名次/完赛仍全部以服务端快照/事件为准（车车碰撞自 12-26 起由预测端近似 + 残差混合处理，见上条）。受击快照 `Flags & 0x70`（打转/减速/晕眩）→ 进入 **Follow**（`PRED_FOLLOW enter=1`）：停止模拟、输入继续采样发送（`AdvanceIdle`），本机显示改为按 `EstimatedServerTime(now)`（delay 0，统一时间轴，对手同样 `SampleServerTime(est, ..., 0.4)`）采样快照并叠加 `FollowOff` 平滑；标志清零 → `PRED_FOLLOW exit=1` 用 Follow 期间输入环重放到当前预测帧并按 0.5m 规则接回预测。收到 finish / 快照 `Flags & 0x08` → 本局停止预测（`PRED_FINISH`）。
- **本机统一视图 `SelfView`**：Predict 模式取 `Predictor.SampleDisplayAt(est / TickDt)` 显示插值结果（统一时间轴 P=est，预测前沿仍领先 `est` 约 `lead` 帧，不再用 `lead − 1` 固定偏移；避免 30Hz 离散步进抖动）+ `VisOff`，Follow 模式取 `SampleServerTime(est, ..., 0.4)` 快照采样 + `FollowOff`；驱动本机 `KartView`、HUD 速度/漂移/Boost/集气、小地图本机点、相机 FOV 漂移状态与 autopilot 控车参考位置；其他车在 Predict/Follow 路径同按 `est` 采样（差分运动学外推最多 0.4s + `ApplyOpponentSmooth`），非预测/观战路径仍走 100ms 延迟快照采样插值（外推上限 0.1s）。
- **F1 网络调试面板**（`NetStatsPanel`，默认隐藏，F1 开关）：左上（「圈数/名次」HUD 正下方，y=152，不遮挡 HUD）三行显示 `delay/loss/rtt/upLoss/downGap`、`tick est/pred/lead/snapLag/drift`、`mode/predTick/unconf/replays/avgReplay/small/hard/last/max/visOff`。`UplinkLossPct` 为 1s 窗口 `1 - ΔLastAckedSeq/ΔTxSeq` 的 0.25 EMA（`UdpRt.TxSeq/LastAckedSeq`，含 KCP 上行包属已知近似）；`DownlinkGapPct` 为 1s 窗口被接受快照的缺 tick 占比；`HardPerMin` 按 60s 滑窗 hard 校正次数与 `raceSeconds`（Racing 渲染帧 dt 累计，局内累计，回 Ready/断线经 `ClearRaceState` 清零）折算：`raceSeconds < 60` 时 `count × 60 / max(raceSeconds, 1)`，否则 `count`。
- **日志**：`LogStatus` 每秒行末追加 ` mode=OFF|WAIT|PRED|FOLLOW predTick=.. lead=.. replays=.. replayFrames=.. small=.. hard=.. hardPerMin=.. lastCorr=..m maxCorr=..m drift=../min`（OFF/WAIT 数值 0）；事件日志 `[TK] PRED_INIT tick=`、`PRED_HARD tick=.. corr=..m replay=..`、`PRED_RESYNC tick=`、`PRED_FOLLOW enter=1 tick=` / `exit=1 tick=`、`PRED_FINISH tick=`、`tuning_update applied fields=27`、`tuning invalid fallback`、`tuning_update invalid ignored`；`[TK_DONE]` 末尾追加 `replays replayFrames smallCorr hardCorr lastCorr maxCorr hardPerMin raceSeconds driftTicksPerMin`。

## 快速开始

环境：Windows + WSL2 Ubuntu（gcc/make/cmake/python3）、Unity 6000.3.21f1、C++17 工具链（MinGW/Ninja 或任意，供 bot 构建）。

```bash
# 1) 服务端构建（WSL，仓库根目录）——构建 skynet + luaclib 并打包到 runtime-data/deploy/
bash server/deploy/build.sh

# 2) 本地启动服务端（WSL，前台运行；开发联调）
cd server && ./skynet/skynet etc/config

# 3) 冒烟与验收（WSL，另开终端；默认连 127.0.0.1，可用 HOST/TCP_HOST/UDP_HOST 指向远端）
python3 tools/smoke/check_track.py shared/tracks/track01.json   # TRACK_OK points=... length=... closure=... item_boxes=16
python3 tools/smoke/tcp_login.py
python3 tools/smoke/room_flow.py
python3 tools/smoke/udp_move.py
python3 tools/smoke/dod_s1.py all        # S1 DoD：房间隔离/重连/心跳
python3 tools/smoke/dod_s2.py all        # S2 DoD：4 人完整 2 圈+事件/名次/结算/Results→Ready/再开一局
                                         #        + 掉线暂离/重连观战/赛末踢出/重新进房（约 5 分钟）
SERVER_LOG=/tmp/server.log python3 tools/smoke/dod_s3.py
                                         # S3 DoD：4 客户端整局带道具/KCP 事件一致性/箱重生/items.lua 热重载（约 3 分钟）

# 4) gtest 与 Lua 规则单测（WSL，仓库根目录）
./simcore/build/tests                                      # 71 例全 PASS
for t in test_core test_track test_items test_race test_hotfix test_room_inputs test_room_items test_room; do
  sed 's/start = "main"/start = "'"$t"'"/' server/etc/config > /tmp/config.$t
  (cd server && timeout 30 ./skynet/skynet /tmp/config.$t 2>&1 | grep -aE '_OK|FAIL')
done

# 5) bot 与压测（构建见 tools/bot/README.md）
cmake -S tools/bot -B tools/bot/build -G Ninja
cmake --build tools/bot/build
tools/bot/build/tickkart_bot.exe --room s4 --name bot1 --autopilot track --track shared/tracks/track01.json --rounds 0 --seconds 600
tools/bot/build/tickkart_loadtest.exe --host <IP> --udp-host <IP> --rooms 10 --bots-per-room 4 --seconds 600

# 6) S4 10 分钟验收（本地服务端 + 桌面客户端 + 1 个陪跑 bot 同房连跑约 4~5 局）
#    桌面客户端（Windows，--tk-log 需带路径值；autoReady 自动续局）：
#    TickKart.exe --tk-tcp-host <IP> --tk-udp-host <IP> --tk-room <key> --tk-name A \
#      --tk-auto 1 --tk-ready 1 --tk-autopilot 1 --tk-delay 100 --tk-loss 0 \
#      --tk-seconds 600 --tk-log <日志路径>
#    陪跑 bot（WSL 或 Windows）：
#    tickkart_bot --room <key> --name bot1 --autopilot track --rounds 0 --seconds 600
#    场景 A：--tk-delay 100 --tk-loss 0；场景 B：--tk-delay 0 --tk-loss 3；可选场景 C：--tk-delay 100 --tk-loss 3
#    核对：hardPerMin < 5、|drift| < 1 tick/min、无 PRED_RESYNC 风暴、bot 各局 KCP_EVT_OK 一致
```

Unity 客户端：用 Unity 6000.3.21f1 打开 `TickKart/` 工程，构建 Windows64 独立包到 `runtime-data/build/`；**打包后需复制赛道数据** `shared/tracks/track01.json` → `runtime-data/build/shared/tracks/track01.json`（`TrackData` 从 exe 同级/向上查找 `shared/tracks/track01.json`，缺失则回退占位场地）。打包产物可用 CLI 参数直连服务端（示例）：

```powershell
# 自动进房+准备+赛道自动驾驶（纯追踪，2 圈；autopilot 持有道具时自动用）
TickKart.exe --tk-tcp-host <IP> --tk-udp-host <IP> --tk-room <key> --tk-name A --tk-auto 1 --tk-ready 1 --tk-autopilot 1 --tk-seconds 240
# 手动迷你大厅（界面内填昵称/room key，点击进入房间/准备/切换动物）
TickKart.exe --tk-tcp-host <IP> --tk-udp-host <IP> --tk-auto 0 --tk-ready 0 --tk-seconds 0
```

CLI 开关：`--tk-tcp-host`/`--tk-tcp-port`/`--tk-udp-host`/`--tk-room`/`--tk-name`/`--tk-auto`/`--tk-ready`/`--tk-autopilot`/`--tk-steer`/`--tk-delay`（NetSimulator 注入延迟 ms）/`--tk-loss`（注入丢包 %）/`--tk-drop-at`（第 N 秒模拟 TCP 断开并自动重连观战）/`--tk-finish spectate|continue`（完赛自动选观战 / 最后完赛者自动查看战绩）/`--tk-seconds`/`--tk-log`（需带路径值，日志同时写入该文件）；也可写 `runtime-data/client.json`。手动操作：方向键/空格驾驶，**Z 键使用道具**，**F1 开关网络调试面板**（`S4 STATS [F1] ...`）；比赛中鼠标锁屏幕中心并隐藏（FPS 式，本机完赛弹窗出现自动显示鼠标便于点「观战/继续」，下一局开赛再自动隐藏），按 `·`（Backquote，Esc 下方 / 1 左侧）切换显示/隐藏鼠标；回放中跟车鼠标直接可见（可点控制条/车辆列表，左右键切车跳过已完赛车），按 WASD 进自由视角后锁中心+隐藏并显示中心准星，按 `·` 临时呼出鼠标操作 UI（显示鼠标时自由视角不转视角）；当前回放时刻已完赛的车 3D 不显示、列表灰显不可切，跟车目标完赛或自由视角回原车已完赛时自动切到名次最靠前的未完赛车；HUD 中下道具槽显示持有道具的 3D 旋转模型与名称（观战不显示 `[Z]`），命中打转显示「失控！」、减速显示「减速中」，拾取/使用/命中弹出约 2s 提示；预测事件日志见上文「客户端预测与校正（S4）」。

赛道数据：导出工具在 Unity 菜单 `TickKart/Export Track01`（`TrackExporter.cs`：直道/圆弧段序列 → 0.5m 等弧长重采样 → 校验闭合误差/总转角/自交/非相邻最小间距/最小转弯半径 → 写 `shared/tracks/track01.json` schema v2）。当前 track01 为借鉴 QQ 飞车风格的漂移回环赛道 "TickKart Drift Loop"（47 段展开：仅 2 段直线，其余为圆弧/蛇形组合弯，3207 点，总长 1603.483m，路宽 14m，8 检查点，最小转弯半径 12m，含急发卡弯与连续 S 弯；16 个道具箱在 s≈100/500.87/901.74/1302.61 处四等分分 4 组、每组 4 个横向并排）。

## 公网部署（systemd）

```bash
# 在 WSL 中执行：构建 → tar → scp → 安装到 /opt/tickkart/server → systemctl restart tickkart
# 私钥需为 600 权限（WSL 内 ~/.ssh/ 下）；远端用户需可免密 sudo
SSH_KEY=~/.ssh/<key> bash server/deploy/deploy.sh <user>@<host>
```

服务器要求：Linux x86_64（Ubuntu 等，带 systemd）、9001/TCP 与 9002/UDP 在云安全组/防火墙放行。部署后：

```bash
systemctl status tickkart
journalctl -u tickkart -f            # 服务端日志（TICKKART_BOOT_OK / TUNING_LOAD / ITEMS_LOAD / GATE_LISTEN / ROOM_MGR_READY / UDP_RT_LISTEN）
HOST=<公网IP> python3 tools/smoke/tcp_login.py     # 验证外网 TCP 连通
```

详细的服务端说明见 [server/README.md](server/README.md)。

## 已知限制（S4 范围）

- 赛道仍为占位渲染（路面带 + 黄色边界 + 起终点线），正式场景/美术/音频与快照回放留给 S5–S6；当前仅 `track01` 一张图（2 圈制）。
- 预测范围：本机连续运动（加速/转向/漂移/撞墙/车车碰撞近似）与对手统一时间轴差分运动学外推（`SampleServerTime(est, ..., 0.4)`、`OppSmoothTauSec=0.09s`、`OppBlendTau=0.12s`）；道具拾取/使用、被导弹/香蕉命中、过圈/名次/完赛等离散交互仍以服务端快照/事件为准，不做本地预测；对手外推与预测端车车碰撞为 12-26 增补（超出 spec 第 14 行原「不在 S4」范围）；方案三 `ProximityDetector` 默认关闭（`ProxFollowEnabled=false`）；道具箱按 `box_mask` 显隐，导弹/香蕉位置来自快照插值（导弹客户端表现带梯形高度：车头低处发射→2.2m 巡航→命中前俯冲，被扭开飞过后重新上升再俯冲），道具槽/尾焰/命中提示来自最新快照与事件。
- 受击（`Flags & 0x70`）期间本机不预测：进入 Follow 按 `EstimatedServerTime(now)`（统一时间轴 delay-0）快照采样显示（叠加 `FollowOff` 平滑），标志清零后重放并接回预测；观战/赛中重连观战/完赛观战不启用预测器，完全走快照渲染路径；完赛（finish / `Flags & 0x08`）本局停止预测。
- 校正口径：`|e| < 0.001m` 无校正、`< 0.5m` 视觉偏移平滑吸收、`≥ 0.5m` 立即瞬移并计入 `hardCorr`；`hardPerMin` 按 60s 滑窗次数与 `raceSeconds`（Racing 渲染帧 dt 累计，局内累计，回 Ready/断线经 `ClearRaceState` 清零）折算；`UpLoss` 统计全部上行包（含 KCP 上行，属已知近似）；`drift` 为 `NetClock` 60s 窗口的 tick/分钟。
- 协议 v4 为破坏性升级（包头 ver 4）：字节布局与 v3 相同，但 INPUT `tick` 语义改为服务器 tick 调度键（服务端仅接受 `consumed < tick <= consumed+64`，缺失沿用上一帧），旧 v3 客户端连新服会全部走「重复上一帧」，需同版本部署客户端与服务端。
- 道具为单槽，已持道具时不拾取；场上同时最多 8 枚导弹、8 个香蕉（池满时新使用无效）。
- 观战不恢复驾驶：赛中掉线重连或完赛选择观战后输入被服务端忽略；观战者可用鼠标左键/右键切换目标（2 人局循环），完赛弹窗可点「观战」。最后完赛者（`all_finished`）完赛后同样滑行 5s（`race_end.coast_s`）并显示成绩弹窗，按钮为「继续」：点击立刻弹出战绩面板，倒计时结束自动弹出；超时结束（`timeout`）则直接停并弹战绩面板。
- 开赛后新成员不能加入（`IN_RACE`）；赛中 offline 即 abandoned，赛末仍 offline 自动踢出房间（`room_kicked{reason="race_end_offline"}`）。
- 房间不持久化（服务端重启即清空）；token 为 31bit 随机整数。
- Unity 侧仅 EditMode 单测（11 个测试类 132 项，12-26 实得）；实机与 10 分钟端到端验收由打包 exe 的 CLI autopilot + 陪跑 bot 与 `tools/smoke/dod_s2.py`/`dod_s3.py` 执行（运行期验收 12-25 完成、12-26 增补经用户实机多轮反馈复验，见 `docs/superpowers/reports/2026-12-22-s4-acceptance.md`）。
- 12-26 增补遗留：`WALL_BOUNCE=0.15` 使 30 m/s 正撞产生约 −4.5 m/s 倒车编码（负速度），是否去掉或调小待实机反馈；Follow 进入与硬校正瞬移的平滑属改规格待决定；12-26 调参后未重跑 10 分钟场景 A/B（沿用 12-25 基线）；可选场景 C（`--tk-delay 100 --tk-loss 3`）未执行。
- 压测工具 `tools/bot/tickkart_loadtest.exe` 尚未适配 v4 输入 tick 语义（输入 tick 仍从 0 自增、未按快照 tick 对齐；本地低延迟下起点大致贴近服务器 tick，但有 RTT/抖动时输入迟到会被服务端丢弃导致车辆不动），修复前不建议用于延迟/公网环境压测（见验收报告 §4/§6）。

## 文档

- S1 规格/计划/验收报告：`docs/superpowers/specs/2026-12-13-tickkart-server-design.md`、`docs/superpowers/plans/2026-12-13-tickkart-s1-networking.md`、`docs/superpowers/reports/2026-12-13-s1-acceptance.md`
- S2 规格/计划/验收报告（本地文档，`.gitignore` 忽略、未入库）：`docs/superpowers/specs/2026-12-15-tickkart-s2-vehicle-progress-design.md`、`docs/superpowers/plans/2026-12-15-tickkart-s2-vehicle-progress.md`、`docs/superpowers/reports/2026-12-15-s2-acceptance.md`
- S3 规格/计划/验收报告：`docs/superpowers/specs/2026-12-19-tickkart-s3-items-design.md`、`docs/superpowers/plans/2026-12-19-tickkart-s3-items.md`、`docs/superpowers/reports/2026-12-19-s3-acceptance.md`
- S4 规格/计划/验收报告：`docs/superpowers/specs/2026-12-22-tickkart-s4-prediction-design.md`、`docs/superpowers/plans/2026-12-22-tickkart-s4-prediction.md`、`docs/superpowers/reports/2026-12-22-s4-acceptance.md`
- 路线计划：`docs/superpowers/plans/2026-12-13-tickkart-s2-s6-roadmap.md`
- Bot 使用说明：`tools/bot/README.md`
