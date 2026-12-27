# TickKart 服务端（skynet）

基于 skynet（Lua 5.5 + C 服务）的游戏服务端（S4 客户端预测与校正 / 协议 v4）：TCP 9001 控制面（登录/房间/准备/完赛选择/观战/心跳）+ UDP 9002 实时面（HELLO/INPUT/SNAPSHOT v4、KCP 道具事件通道），逻辑 30Hz，权威模拟由 `luaclib/tickkart_core.so`（链接 `simcore`）完成：完整卡丁车物理（油门/刹车/倒车/转向随速衰减/漂移蓄力与单档 Boost/撞墙撞车减速）、赛道归一化进度 + 8 检查点 + 跨终点计圈、道具层（16 个道具箱拾取/冷却重生、按名次段加权的加速/追踪导弹/香蕉抽取、导弹追踪与命中打转减速）；房间为 2 圈比赛状态机（Ready→Countdown→Racing→Finished→Results），服务端实时排名、完赛结算、数值表（tuning 与 items 双通道）热重载。S4 服务端新增：每槽 64 帧输入环按 tick 消费（缺失沿用上一帧并累计 `dup`）、`input_stats` 诊断命令、正常开赛 `race_start` 附带 27 字段 `tuning`、hotfix 更新后向房内成员广播 `tuning_update{tuning}`。12-26 增补（simcore 物理，随 `luaclib/tickkart_core.so` 生效，协议与 room.lua 无改动）：扫掠圆车车碰撞（最多 16 车，步初→步末相对位移与进入半径 `2*CAR_RADIUS−0.02` 求交；按法线接近速度与参考 15 m/s 比值缩放损失与回弹 `CAR_BOUNCE=0.20`，轻碰仅推开、快撞才掉速弹开；前向冲量改速度、侧向转侧滑且限幅 `CAR_SLIP_DEFLECT_MAX=0.25 rad`）、撞墙软模型（越界仅夹回；按撞击角缩放切向掉速：冷却 0.25s 外首次 `WALL_LOSS=0.75` + 持续擦墙摩擦 `WALL_SCRAPE_LOSS=0.60/s`；法向轻弹 `WALL_BOUNCE=0.15`（30 m/s 正撞约 −4.5 m/s 倒车编码）、车头限速 `WALL_ALIGN_RATE=2.0 rad/s` 向墙切线平滑对齐、墙角沿新切线滑出不卡死）、连续反打 4 tick 自动翻转甩尾方向并保留蓄力、`tuning.lua` 漂移减速 `DRIFT_DECEL_START/END` 调至 8→15 m/s²。

## 目录

| 路径 | 说明 |
|---|---|
| `service/main.lua` | 启动入口：`test_bootstrap`、`hotfix`、`room_mgr`、`kcp_rt`、`udp_rt`、`tcp_gate` |
| `service/config.lua` | 全局参数：端口、房间人数、tick、宽限、心跳、圈数/超时/结算时长、数值表与道具表路径、动物白名单 |
| `service/tcp_gate.lua` | TCP 9001 网关：`u32 BE 长度 + JSON` 帧，登录/恢复会话，按 fd 写回与关闭 |
| `service/agent.lua` | 玩家会话：登录/进房/准备/切换动物/完赛选择/重连宽限（60s）/UDP 暂离/TCP 心跳（5s ping，15s 无 pong 断开暂离）/KCP 回环消息 |
| `service/room_mgr.lua` | 按 key 管理/隔离房间，满 4 人拒绝（`ROOM_FULL`） |
| `service/room.lua` | 房间状态机（Ready/Countdown/Racing/Finished/Results）：30Hz tick 调 `tickkart_core`（协议 v4）、v4 快照广播（布局同 v3）、发车格/3s 倒计时、**每槽 64 帧输入环**（`input_buf[s]` 按 `tk % 64` 索引；`on_inputs` 仅接受 `consumed < tk <= consumed+64`、旧帧不覆盖、同 tick 最新覆盖；`tick()` 按 `ev_tick % 64` 消费命中帧、缺失沿用上一帧并 `dup++`、活跃车 `last_input_tick == 快照 tick`；`clear_race_data`/开赛/暂离/离场清理环与计数）、**`input_stats` 命令**（返回各槽 `{slot,consumed,dup,buffered}`，slot 0 基）、正常开赛 `race_start` 附带 `tuning`（27 字段，观战不带）与 hotfix 后 `tuning_update{tuning}` 广播、`lap`/`finish`/`rank_change`/`race_end` 事件、名次稳定排序与完赛名次固化、道具箱拾取与抽取（本 tick 名次）、道具使用（加速/导弹/香蕉）/导弹推进/香蕉触发/命中叠加、12B 道具事件经 `kcp_rt` 下行（seq 1..65535 循环）、超时结算、全员完赛后滑行展示期（`FINISH_COAST_S`，期间继续广播快照；展示期结束或最后完赛者发 `finish_action{action:"continue"}` 时幂等广播 `results_show` 让全员同时出战绩面板，结束后再 Results 5s 回 Ready 并清空道具世界）、`finish_action` 支持 `spectate`（Racing 已完赛转观战）与 `continue`（Results 已完赛立即结束展示期）、赛末仍 offline 自动踢出（`room_kicked`） |
| `service/hotfix.lua` | 数值热重载服务：双通道每 1s 检查 `config.TUNING_PATH` 与 `config.ITEMS_PATH`，解析+校验成功后递增版本并推送 `tuning_update`/`items_update` 给订阅房间（房间接受 tuning 后向房内所有成员广播 `tuning_update{tuning}`，接受 items 后仅更新本地并记日志）；失败打印 `TUNING_RELOAD_FAIL`/`ITEMS_RELOAD_FAIL` 并保留旧值 |
| `service/rules/tuning.lua` | 27 项玩法数值（极速/加速/刹车/倒车/漂移/Boost/撞墙撞车/转向等，唯一数值来源） |
| `service/rules/items.lua` | 16 项道具数值 + `DRAW` 名次权重表（拾取半径/箱重生/导弹速度与转向/命中半径/打转/减速/香蕉上限与放置距离）；`validate`/`pack`(64B)/`pick_segment`/`roll`/`make_boxes_blob` |
| `service/rules/race.lua` | 规则纯函数：数值校验与打包、发车状态、检查点/圈事件与稳定名次、完赛与结果表、v4 快照车体（31B 含 item，布局同 v3）与 12B 事件编码 `pack_event` |
| `service/rules/track.lua` | 赛道数据加载/校验（schema v2，含 16 个道具箱）/TKT1 blob 打包（`shared/tracks/track01.json` → `tickkart_core` 赛道初始化） |
| `service/udp_rt.lua` | UDP 9002 实时网关（包头 ver 4）：HELLO 绑定（并通知 `kcp_rt` ensure 会话）、INPUT 转发（`count(1..8) + count×8B`，长度不足丢弃，原样转给 room `on_inputs`）、SNAPSHOT v4 下发（布局同 v3）、ch=1 包转 `kcp_rt` feed、5s 无包暂离扫描 |
| `service/kcp_rt.lua` | KCP（ch=1）可靠通道会话管理（`lua_kcp.so`）：`ensure`（HELLO 时建/复用会话）、`feed`（收包）、`send`（事件可靠发送，无会话且 token 已注册时懒建会话）、无延迟 ACK/10ms interval/快重传 2/关拥塞窗口 |
| `luaclib/` | C 模块源码与产物：`tickkart_core.c` → `tickkart_core.so`（链接 `simcore`：物理/赛道/道具/协议 v4）；`kcp/` → `lua_kcp.so` |
| `skynet/` | vendor skynet 源码与构建产物（`skynet/skynet`、`luaclib/*.so`、`cservice/*.so`） |
| `etc/config` | skynet 配置：线程数、lua_path/lua_cpath/luaservice 等（路径均相对 `server/`） |
| `deploy/` | `build.sh`（构建+打包）、`deploy.sh`（一键部署）、`tickkart.service`（systemd 单元） |
| `test/` | `test_core.lua`（simcore C 模块自检，含道具绑定）、`test_track.lua`（赛道加载/校验，含 16 箱）、`test_items.lua`（道具配置校验/打包/抽取分布）、`test_race.lua`（数值校验/发车/名次/完赛结算/v4 快照与事件编码）、`test_room.lua`（房间状态机/观战/踢出/正常 `race_start.tuning` 与观战不带）、`test_room_inputs.lua`（输入环：无输入默认每帧 `last_input_tick==tick`/单帧命中与沿用/同 tick 覆盖/边界丢弃/环回绕/暂离与离场复位/`tuning_update` 广播，配 `test_stub_push.lua`）、`test_room_items.lua`（房间道具阶段/KCP 事件/v4 快照/热重载，配 4 个 stub：`test_stub_hotfix.lua`、`test_stub_udp.lua`、`test_stub_kcp.lua`、`test_stub_room_mgr.lua`）、`test_hotfix.lua`（tuning 与 items 双通道热重载成功/失败保留旧值） |

## 构建

在 WSL2 Ubuntu / Linux 中执行（仓库根目录）：

```bash
bash server/deploy/build.sh
```

脚本执行：
1. `make -C server/skynet linux -j` 构建 skynet 二进制、luaclib、cservice；
2. `cmake -S server/luaclib -B server/build` + `cmake --build server/build` 构建 `tickkart_core.so`、`lua_kcp.so`；
3. 打包运行所需文件（skynet 二进制/lualib/service/luaclib/cservice 的 `.so`、`etc/`、`service/`（含 `rules/{tuning,items,track,race}.lua`）、`test/`、`luaclib/*.so`、`shared/tracks/track01.json`）到 `runtime-data/deploy/tickkart-server.tar.gz`（不入库）。

手动构建等价命令：

```bash
make -C server/skynet linux -j
cmake -S server/luaclib -B server/build -DCMAKE_BUILD_TYPE=Release && cmake --build server/build -j
```

## 本地运行（开发/联调）

```bash
cd server
./skynet/skynet etc/config
```

前台运行，日志输出到 stdout/stderr（关键行：`TICKKART_BOOT_OK`、`TEST_BOOTSTRAP_OK`、`TUNING_LOAD version=1 max_speed=30`、`ITEMS_LOAD version=1 missile_speed=55 box_respawn_s=3`、`TRACK_LOAD id=track01 points=3207 length=1603.48 spawns=4`、`GATE_LISTEN 9001`、`ROOM_MGR_READY`、`KCP_RT_READY`、`UDP_RT_LISTEN 9002`、`ROOM_ENTER`、`ROOM_COUNTDOWN`、`ROOM_RACE_START`、`ROOM_EVENT lap|finish|rank_change`、`ROOM_EVENT item_get slot=.. box=.. item=..` / `item_use slot=.. item=.. entity=..` / `hit slot=.. source=.. attacker=.. entity=..`、`ITEMS_RELOAD version=.. missile_speed=.. box_respawn_s=..`、`ROOM_ITEMS_UPDATE <key> missile_speed=.. box_respawn_s=..`、`ROOM_RACE_FINISH`、`ROOM_COAST_START`、`ROOM_COAST_DONE`、`ROOM_RESULTS_SHOW`、`ROOM_RESULTS_DONE`、`ROOM_KICK_OFFLINE`、`AGENT_LOGIN`/`AGENT_OFFLINE`/`AGENT_PONG_TIMEOUT` 等）。

协议要点（v4）：
- TCP 9001：`u32 大端长度 + UTF-8 JSON`。
  - 上行：`login{name?, token?}` → `session{player_id, token, udp_port}`（带旧 token 为断线重连）；`join_room{key, animal?}` → `room_joined`（满员 `ROOM_FULL`、开赛后 `IN_RACE`）；`set_animal{animal}`（仅 `Ready`/`Countdown` 可改，成功广播 `room_state`；未进房 `NOT_IN_ROOM`、非法值 `BAD_ANIMAL`、比赛中 `IN_RACE`）；`ready` → `room_state`/`countdown{seconds:3}`/`race_start{track, slot, timeout_s, spectator?, tuning?}`（正常开赛 `tuning` 为当前生效 27 字段全量表；观战/重连观战/完赛观战 `spectator=true` 的 `race_start` 不带 `tuning`）；`finish_action{action:"spectate"|"continue"}`（`spectate`：仅 `Racing` 且已完赛者，隐藏自身并转为观战未完赛者；`continue`：仅 `Results` 且已完赛者，滑行展示期内立即广播 `results_show` 结束等待，展示期结束后幂等返回 ok；错误码 `NOT_IN_ROOM`/`NOT_RACING`/`NOT_FINISHED`/`BAD_ACTION`）；`pong{t}`。`room_state` 含 `state`（`Ready|Countdown|Racing|Finished|Results`）与 `members[{id,name,ready,offline,animal}]`（`animal` 白名单 `fika/mimi/mochi/pudding`，缺省/非法回退 `fika`，暂离/重连保留）。
  - 下行事件（广播）：`tuning_update{tuning}`（hotfix 成功更新 tuning 后向房内所有成员广播，27 字段全量，不改 `state`，客户端替换本地 tuning 并从下一帧快照 Resync）、`lap{id, laps_done, lap_ms}`、`finish{id, rank, time_ms}`、`rank_change{changes:[{id, from, to}]}`（名次实际变化才发）、`race_end{reason:"all_finished"|"timeout", race_time_ms, coast_s, results:[...]}`（`results` 按开赛名单全部 slot，含离场/被踢/超时未完赛；`coast_s` 为全员完赛后滑行展示期秒数：`all_finished` 时先广播 `race_end` 再继续广播快照 `coast_s` 秒后进入 Results 停留，`timeout` 时 `coast_s=0` 直接出战绩面板）、`results_show{}`（无字段；`coast_s>0` 时滑行展示期结束或收到 `finish_action{action:"continue"}` 时全员广播恰好一次，客户端收到后同时显示战绩面板）；单播：`room_kicked{reason:"race_end_offline"}`（赛末仍 offline 自动踢出，被踢者收不到本局 `race_end`）；心跳 `ping{t}` ↔ `pong{t}`（服务端每 5s 发 ping，15s 无 pong 断开并暂离）。
  - 房间自定义 lua 命令（测试/诊断）：`input_stats` 返回 `{slots:{{slot,consumed,dup,buffered},...}}`（按槽 1..n 顺序、`slot` 0 基；`consumed`=最近已消费 tick、`dup`=缺失沿用上一帧累计次数、`buffered`=当前环中有效槽数；非 Racing 状态全 0）。
- UDP 9002：16B 小端头（`<HBBIII`: magic `0x544B`、ver `4`、ch、seq、ack、token_hash）+ payload；ch=0 首字节 `0=HELLO`、`1=INPUT`（`u8 count(1..8，常规 5 帧冗余) + count×8B <I4bBBB> tick/steer/throttle/brake/buttons`：`tick` 为「预计服务器将消费的服务器 tick」，服务端输入环只接受 `slot_consumed < tick <= slot_consumed+64`、同槽旧帧不覆盖、同 tick 最新到达覆盖；`tick()` 消费 `ev_tick % 64` 命中帧，缺失/迟到沿用上一帧并 `dup++`，活跃车 `last_input_tick` 恒等于快照 tick；`count=0`/`count>8`/截断包整包忽略；buttons bit1=使用道具 Z；发送端应在快照到达后把 `est_tick` 对齐 `≥ snap_tick + lead`）、`2=SNAPSHOT`（v4：字节布局同 v3：`u32 tick + u8 n + n×31B 车体`（id/x/y/z/yaw/speed/last_input_tick/laps_done/rank/drift_state/flags/drift_charge/item）+ `u16 box_mask`（第 k 箱 active 置 bit k）+ `u8 n_missiles + n×14B`（id/owner/x/z/yaw）+ `u8 n_bananas + n×10B`（id/owner/x/z）；flags bit4=打转、bit5=减速、bit3=完赛隐藏）；ch=1 为 KCP 包（16B 头后直接是 IKCP 包，承载 12B 道具事件 `<BBBBHIBB>`：type/a/b/c/seq(u16)/tick(u32)/slot/pad；type 1=item_get（a=箱 id，b=道具 1 加速/2 导弹/3 香蕉）、2=item_use（a=道具，b=实体 id，加速为 0）、3=hit（a=道具来源类型，b=发射者 slot，c=实体 id），seq 每房每局从 1 递增、65535 回绕）。

参数见 `service/config.lua`：

| 字段 | 默认 | 说明 |
|---|---|---|
| `TCP_PORT` / `UDP_PORT` | 9001 / 9002 | 监听端口（`tcp_gate`/`udp_rt` 绑定 `0.0.0.0`） |
| `MAX_PLAYERS_PER_ROOM` | 4 | 单房上限，超出返回 `error{code="ROOM_FULL"}` |
| `TICK_HZ` / `TICK_DT` / `SNAPSHOT_HZ` | 30 / 1/30 / 30 | 逻辑 tick、步长与快照频率 |
| `TOTAL_LAPS` | 2 | 每局圈数（跨终点次数达到即完赛） |
| `RACE_TIMEOUT_S` | 240 | 比赛兜底超时（秒），到点按当前状态结算 |
| `RESULTS_DURATION_S` | 5 | 结算 `Results` 停留时长，之后自动回 `Ready` 并清空准备 |
| `FINISH_COAST_S` | 5 | 全员完赛后滑行展示期（秒）：`all_finished` 后继续广播快照 `FINISH_COAST_S` 秒（最后完赛者自然滑行+看成绩弹窗），结束广播 `results_show` 再停留 `RESULTS_DURATION_S` 后回 `Ready`（最后完赛者提前发 `continue` 则立即广播 `results_show`，展示期计时不变）；`timeout` 不滑行 |
| `RECONNECT_GRACE_S` | 60 | TCP 断开后保留座位/可 token 重连的宽限 |
| `UDP_AWAY_S` | 5 | UDP 无包多久标记暂离（2s 告警阈值见规格） |
| `TCP_PING_INTERVAL_S` | 5 | 控制面心跳 ping 间隔 |
| `TCP_PONG_TIMEOUT_S` | 15 | 超过该时长无 pong 断开并暂离 |
| `TUNING_PATH` | `service/rules/tuning.lua` | 数值表路径（相对 `server/` 运行目录，热重载监视此文件） |
| `ITEMS_PATH` | `service/rules/items.lua` | 道具数值/权重表路径（相对 `server/` 运行目录，热重载监视此文件） |
| `ANIMALS` / `DEFAULT_ANIMAL` | `fika/mimi/mochi/pudding` / `fika` | 房间成员动物选择白名单与默认值（全房间可见） |

## 数值热重载（hotfix，双通道）

- `service/hotfix.lua` 启动时读取 `config.TUNING_PATH` 与 `config.ITEMS_PATH`，分别打印 `TUNING_LOAD version=1 max_speed=30` 与 `ITEMS_LOAD version=1 missile_speed=55 box_respawn_s=3`；房间启动时订阅两个通道，并把 tuning 27 项（27×f32=108B）与 items 16 项（16×f32=64B）传入 `tickkart_core`。
- 运行中每 1s 轮询两个文件内容，变化则解析并校验：
  - tuning：27 项字段齐全且为有限数；除 `DRIFT_MIN_STEER >= 0` 外均须 > 0；`DRIFT_DECEL_END >= DRIFT_DECEL_START`；
  - items：16 项字段齐全且为有限数；`MISSILE_SLOW_FACTOR`/`BANANA_SLOW_FACTOR` ∈ (0,1]；`BANANA_MAX_PER_OWNER` 为 [1,8] 整数；`DRAW` 三段（lead/mid/trail）齐备且每段权重和 > 0；其余字段 > 0；
  - 成功：版本 +1，向订阅房间推送 `tuning_update`/`items_update`（下一 tick 生效，不重启/不断线），日志 `TUNING_RELOAD version=<n> max_speed=<v>` / `ITEMS_RELOAD version=<n> missile_speed=<v> box_respawn_s=<v>` 与各房间 `ROOM_TUNING_UPDATE <key> max_speed=<v>` / `ROOM_ITEMS_UPDATE <key> missile_speed=<v> box_respawn_s=<v>`（房间内再校验失败会打印 `ROOM_ITEMS_UPDATE_INVALID`；房间接受 tuning 后向房内所有成员广播 `tuning_update{tuning}`（观战/离线成员也收到，不改状态），客户端据此替换本地 tuning 并从下一帧快照 Resync；items 更新仅服务端生效、不广播）；
  - 失败（语法错误/缺字段/非法值）：保留旧值继续运行，日志 `TUNING_RELOAD_FAIL err=...` / `ITEMS_RELOAD_FAIL err=...`。
- 实际热重载演练步骤（可人工改文件或经 `dod_s3.py` 自动执行）：比赛中把 `BOX_RESPAWN_S` 3.0→1.0（或 `MISSILE_SPEED` 55→20），≤2s 内日志应出现新的 `ITEMS_RELOAD` 与 `ROOM_ITEMS_UPDATE`，箱重生间隔按新值生效且快照不断线；恢复原值再次触发；把任意字段写成非法值（如 `PICKUP_RADIUS = -1`）应出现 `ITEMS_RELOAD_FAIL err=...` 且旧值继续生效；恢复原文件后再次 `ITEMS_RELOAD` 成功。验证后务必恢复 `server/service/rules/items.lua` 原样（`git diff -- server/service/rules/items.lua` 为空）。
- 两个通道互不影响；`test/test_hotfix.lua` 覆盖双通道成功推送与非法内容保留旧值。

## 赛道数据

- 赛道 JSON 位于仓库 `shared/tracks/track01.json`（schema v2：漂移回环赛道 "TickKart Drift Loop"，3207 点 / 总长 1603.483m / 路宽 14m / 8 检查点 / 47 段展开仅 2 段直线 / 最小转弯半径 12m / **16 个道具箱**：4 组×4 横向并排，组 `s`≈100 / 500.87 / 901.74 / 1302.61），由 `service/rules/track.lua` 加载校验（version 2、`s` 严格递增、约 0.5m 采样段长、闭合误差 < 0.1m、8 检查点、16 箱 id 连续且间距/离重生点距离合法）并打包为 TKT1 blob 传入 `tickkart_core`；首个房间启动时打印 `TRACK_LOAD id=track01 points=3207 length=1603.48 spawns=4`。
- 赛道修改后在 Unity 中用菜单 `TickKart/Export Track01` 重新导出，再重新打包/部署服务端（`shared/tracks/track01.json` 已包含在部署 tar 中）。

## 冒烟与验收（仓库根目录）

```bash
# 默认连 127.0.0.1；可用 HOST（或 TCP_HOST）与 UDP_HOST 指向远端/公网
python3 tools/smoke/check_track.py shared/tracks/track01.json   # TRACK_OK points=.. length=.. closure=.. item_boxes=16
python3 tools/smoke/tcp_login.py
HOST=<server> python3 tools/smoke/tcp_login.py
python3 tools/smoke/room_flow.py
python3 tools/smoke/udp_move.py        # 需要 UDP 可达
python3 tools/smoke/dod_s1.py all      # S1：房间隔离/重连宽限/心跳；约 80s
python3 tools/smoke/dod_s2.py all      # S2：4 人完整 2 圈 + 观战/掉线/赛末踢出/再开一局（v4 包头/tick 输入）；约 5 分钟
SERVER_LOG=/tmp/server.log python3 tools/smoke/dod_s3.py
                                       # S3：4 客户端整局带道具（v4 快照 + ch1 KCP 事件一致 + 与服务端
                                       #     ROOM_EVENT 对账）+ items.lua 热重载 3.0→1.0→恢复→写坏→恢复；约 3 分钟
```

`dod_s3.py` 需要把服务端日志重定向到文件并通过 `SERVER_LOG` 传入（如前台运行 `./skynet/skynet etc/config 2>&1 | tee /tmp/server.log`）；脚本在 `finally` 中恢复 `items.lua` 原字节，失败会打印 `DOD_S3_RESTORE_FAIL`。两个脚本均已适配协议 v4：包头 ver 4、输入 tick 对齐 `est_tick = max(est_tick, 快照 tick + 2)` 并随 30Hz 发送最近 5 帧冗余环，等待/保活期间 30Hz 节流发零输入（避免 `est_tick` 跑得比服务器 tick 快）。

单测（gtest 71 例 + 8 个 Lua 规则测试）：

```bash
./simcore/build/tests
for t in test_core test_track test_items test_race test_hotfix test_room_inputs test_room_items test_room; do
  sed 's/start = "main"/start = "'"$t"'"/' server/etc/config > /tmp/config.$t
  (cd server && timeout 30 ./skynet/skynet /tmp/config.$t 2>&1 | grep -aE '_OK|FAIL')
done
```

预期标记：`TRACK_TEST_OK ... item_boxes=16`、`ITEMS_TEST_OK ...`、`CORE_TEST_OK ...`、`RACE_TEST_OK fields=27 results=4`、`HOTFIX_TEST_OK pushes=2 items_pushes=2 ...`、`ROOM_INPUTS_TEST_OK snaps=...`、`ROOM_ITEMS_TEST_OK events=15 snaps=...`、`ROOM_TEST_OK states=Ready>Countdown>Racing`。

说明：`test_room_inputs` 由 `test_stub_push` 等 5 个 stub 隔离外部依赖，覆盖输入环 7 项（无输入默认每帧 `last_input_tick==tick` 且 `dup==consumed`/`buffered==0`、单帧命中与沿用、同 tick 最新覆盖、`count>8`/`count=0`/截断/旧帧/过远帧丢弃、环回绕 `consumed+64` 命中、暂离/离场复位、`tuning_update` 广播 27 字段且 `state` 不变）；`test_room` 断言正常 `race_start` 带 27 字段 tuning、观战 `race_start` 不带。

## 一键部署（WSL → 公网 Linux）

前置：远端 Linux x86_64（systemd）、SSH 登录（用户名具备免密 sudo 或 root）、云安全组/防火墙放行 `9001/TCP` 与 `9002/UDP`。

```bash
# WSL 内，仓库根目录；SSH_KEY 指向权限 600 的私钥
SSH_KEY=~/.ssh/<key> bash server/deploy/deploy.sh <user>@<host>

# 复用上次构建产物（跳过 build.sh）
SKIP_BUILD=1 SSH_KEY=~/.ssh/<key> bash server/deploy/deploy.sh <user>@<host>
```

`deploy.sh` 流程：`build.sh` 构建并打包（含 `service/rules/`、`shared/tracks/track01.json`、`luaclib/*.so`）→ `scp` 上传 `tickkart-server.tar.gz` 与 `tickkart.service` 到 `/tmp` → 远端解压到 `/opt/tickkart/server`（覆盖旧版本）、安装 `/etc/systemd/system/tickkart.service` → `systemctl daemon-reload && enable && restart` → 检查 `systemctl is-active` 与 `9001/9002` 监听。可用环境变量：`SSH_KEY`、`SSH_PORT`（默认 22）、`SKIP_BUILD=1`、`REMOTE_ROOT`（默认 `/opt/tickkart`）、`TICKKART_DEPLOY_OUT`（默认 `runtime-data/deploy`）。

systemd 单元（`deploy/tickkart.service`）：

- `WorkingDirectory=/opt/tickkart/server`
- `ExecStart=/opt/tickkart/server/skynet/skynet etc/config`
- `Restart=always`、`RestartSec=2`

运维命令：

```bash
systemctl status tickkart
sudo systemctl restart tickkart
journalctl -u tickkart -f              # 服务端日志
journalctl -u tickkart -n 100 --no-pager
```

## 排查

- 外网 TCP 连不上：检查云安全组/本机防火墙是否放行 9001/TCP；服务端 `ss -lntup` 应见 `0.0.0.0:9001`。
- 进房后收不到快照/不动：检查 9002/UDP 是否放行，以及客户端 `--tk-udp-host`/`UDP_HOST` 是否指向真实可达地址（WSL NAT 下 localhost TCP 可转发但 UDP 需用 WSL IP）。
- 旧 v3 客户端连新服务端收不到快照/车不动：协议 v4 包头 ver 为 4，且 INPUT `tick` 语义改为服务器 tick 调度键；旧客户端发来的 tick 不满足 `consumed < tick <= consumed+64`（或全部为旧帧），服务端会丢弃导致车辆沿用零输入静止，需客户端与服务端同版本部署。
- 输入丢失/车辆不动诊断：room 的 `input_stats` 命令可查看各槽 `consumed/dup/buffered`——`dup` 持续快速增长说明输入未命中（客户端 `tick` 未对齐服务器 tick 或滞后）；`buffered` 长期为 0 说明帧未进入接受窗口（`consumed < tick <= consumed+64`）或包头版本不符。
- 道具事件缺失/乱序：看服务端 `ROOM_EVENT item_get/item_use/hit` 是否生成、`KCP_SESSION_NEW`/`KCP_CREATE_FAIL` 是否异常；客户端需完成 HELLO 绑定（`kcp_rt` 在 HELLO 时 `ensure`，若事件早于 HELLO 会懒建会话并在重发前缓存）。
- 刚启动即退出：`journalctl -u tickkart -n 50` 查看是否缺 `.so`/Lua 文件或端口被占用；确认 `/opt/tickkart/server` 完整解压（`skynet/skynet` 可执行）。
- 数值表修改未生效：看日志 `TUNING_RELOAD_FAIL err=...` / `ITEMS_RELOAD_FAIL err=...`（字段缺失/非法值/语法错误会保留旧值并继续运行）；修复 `server/service/rules/tuning.lua` 或 `items.lua` 后 ≤1s 自动重载，成功会打印对应的 `*_RELOAD` 与 `ROOM_*_UPDATE`。
- 启动报 `TRACK_LOAD`/`ITEMS_LOAD` 失败：确认 `shared/tracks/track01.json` 为 schema v2 最新导出、`server/service/rules/items.lua` 存在且合法，并确认 `server/` 运行目录相对 `shared/tracks/` 的路径可达。
