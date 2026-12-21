# TickKart S3 道具系统验收报告

- 日期：2026-12-21
- 对照：`docs/superpowers/specs/2026-12-19-tickkart-s3-items-design.md` §8（S3 DoD 九条）、`docs/superpowers/plans/2026-12-19-tickkart-s3-items.md` Task 1–17
- 结论：**代码实现、实现方本地检查（构建/单测/静态检查）、自动化端到端验收（服务端 + bot/脚本）与公网 v3 部署/双 bot 含道具整局联机验收全部通过**；**尚有 1 项运行期验证待用户补验**：Unity 实机 4 人整局带道具表现。标准 Lua 测试 `test_items` 已于 2026-12-21 补验通过（补验中发现并修复其 float32 坐标容差过严问题，见 §4）；同日完成公网 v3 部署（`ITEMS_LOAD version=1 missile_speed=55 box_respawn_s=3`）与公网 2 bot 2 圈整局联调（服务端 `item_get 16/item_use 16/hit 4` 与两端 `KCP_EVT_OK count=36` 一致，见 §3.6），并重新打包 Windows64 S3 客户端替换桌面 `TickKart-win64`。按最终落地参数验收：track01 schema v2（16 个道具箱）、`items.lua` 16 项 + `DRAW` 权重、协议 v3（31B 车体 + 实体尾部 + KCP ch=1 12B 事件）、道具 3D 模型 + 道具槽 3D 预览。
- 原始日志：运行期数值摘自当时用户/联调会话回执（历史日志散落在终端与 WSL `/tmp`，未归档到 `runtime-data/logs/`）；本地检查为 2026-12-21 复跑实得。详见 §7。

## 1. 结论汇总

| # | DoD 条目（spec §8.2） | 状态 | 关键证据 |
|---|---|---|---|
| 1 | S3-1 道具箱 | 通过（本地单测 + 自动化端到端） | gtest `ItemsSize`/`ItemsBoxes` 等（64/64 PASS，含拾取/冷却/重生/结构体尺寸）；`test_track` → `TRACK_TEST_OK ... item_boxes=16`；`check_track.py` → `TRACK_OK ... item_boxes=16`；`dod_s3.py` 实测箱重生 1000ms（`box_respawn_s=1.0` 热重载后）与快照 `box_mask` 变化 |
| 2 | S3-2 权重抽取 | 通过 | `items.lua` 16 项 + `DRAW`（lead 30/30/40、mid 35/35/30、trail 45/45/10）；gtest `ItemsConfig` 通过；标准 skynet `test_items` 通过：`ITEMS_TEST_OK fields=16 boxes=16 DIST lead=0.303/0.301/0.396 mid=0.342/0.356/0.302 trail=0.447/0.452/0.101`（三段分布均在权重 ±2% 内；补验时修复测试对 float32 坐标容差过严后通过，见 §4）；整局 `dod_s3` 30 条 `item_get`、bot 16 条正常生成 |
| 3 | S3-3 加速 | 通过（服务端/自动化）；Unity 实机视觉待补验 | Boost 复用 S2 Boost 通道（1.5s×1.3）；`dod_s3`/bot 整局出现加速拾取与 `item_use`；Unity 尾焰实机表现列入待补验（§6） |
| 4 | S3-4 追踪导弹 | 通过（单测 + 自动化端到端） | gtest `ItemsMissile` 10 例（直线必中/急弯可甩掉且持续追踪/重锁/命中效果 40%×1.5s + 打转 1.0s + 事件字段）；`dod_s3` `hit` 20 条、快照导弹出现与 spin/slow 标志；bot chaos 整局 `hit` 3 条 |
| 5 | S3-5 香蕉 | 通过（单测 + 自动化端到端） | gtest `ItemsBanana` 5 例 + `ItemsHit` 4 例（放置偏移/放置者永久免疫/上限 2 与池 8/命中 30%×1.5s + 打转 1.4s/叠加）；`dod_s3` 快照香蕉出现与命中；Unity 实机模型表现列入待补验（§6） |
| 6 | S3-6 协议 v3 与事件 | 通过 | gtest `Protocol` 6 例 + Unity `ProtocolGoldenTests`；C++/C# 黄金样本更新；bot chaos 整局 `KCP_EVT_OK count=35 last_seq=35`；`dod_s3.py` 4 客户端收到 80 条 12B 事件完全一致（`bad=0`）且与服务端 `ROOM_EVENT` 计数一致；`--kcp-test 100 --loss 0.3 --delay 100` → `KCP_TEST_OK ... recv=100 bad=0` |
| 7 | S3-7 客户端 | **部分通过（本地自动化与打包通过，实机待补验）** | Unity 编译 0 error、EditMode 42/42（含 `KcpChannelTests`/`HudMathTests`/`SnapshotBufferTests`/`TrackDataTests`/`ProtocolGoldenTests`）；Task 15 编辑器渲染自检（道具 3D 资源非空、旋转帧差、Dispose 清空）；已打包 Windows64 S3 客户端（2026-12-21，`build-3c67b249a4`，180.5MB，0 error / 2 warning）并替换桌面 `TickKart-win64`（track01 v2、`simcore.dll` 42496B、玩法说明 S3 版，保留 `runtime-data/client.json`）；**Unity 实机 4 人整局（道具槽/Z/箱/尾焰/「失控！」「减速中」/toast/再开一局无残留）未执行，待用户补验** |
| 8 | S3-8 热重载 + 4 人整局 | **通过（服务端/脚本/公网；Unity 实机待补验）** | `test_hotfix` 双通道通过（`HOTFIX_TEST_OK pushes=2 items_pushes=2 version=4`）；`dod_s3.py` 4 客户端 2 圈整局 + 热重载 3.0→1.0→恢复→写坏拒绝→恢复全链路通过（首次 80 事件、`reload_ms=966.7`；Task 17 补验复跑 82 事件、`reload_ms=766.7`、`box_respawn_ms=1000.0`）；bot 2 人 chaos 整局通过；公网 v3 已部署并跑通 2 bot 2 圈含道具整局（`KCP_EVT_OK count=36`，服务端 `item_get 16 + item_use 16 + hit 4 = 36`，§3.6）；**Unity 4 人实机待用户补验（§6）** |
| 9 | 工具/脚本 | 通过 | `check_track.py` v2、`dod_s3.py` 新增并跑通、`dod_s2.py` 适配 v3（`dod_s2.py all` → `DOD_S2_OK`）、bot/loadtest 适配 v3 与 KCP 事件；`py_compile` 通过 |

## 2. 本地检查（实现方，2026-12-21）

| 项 | 命令 | 结果 |
|---|---|---|
| simcore gtest | WSL：`cmake --build simcore/build && ./simcore/build/tests` | **64 tests from 11 test suites, 64 PASSED**：Vehicle 17、ItemPhysics 4、Sim 1、Protocol 6、Track 8、ItemsSize 1、ItemsConfig 1、ItemsBoxes 7、ItemsMissile 10、ItemsBanana 5、ItemsHit 4。注：计划命令带 `-G Ninja`，但现有 `simcore/build` 为 Unix Makefiles 生成器，直接复用已有构建目录 |
| luaclib | WSL：`cmake --build server/build` | `LUACLIB_BUILD_OK`（`items.cpp` 重编、`tickkart_core.so` 42320B、`lua_kcp.so` 40472B；产物 `*.so` 不入库）。注：实际构建目录为 `server/build`（与 `server/deploy/build.sh` 一致），不是计划起草时的 `server/luaclib/build` |
| Windows `simcore.dll` | `powershell -ExecutionPolicy Bypass -File native_build/build_windows.ps1` | CMake + MSBuild 成功产出 `native_build/build/Release/simcore.dll`（42496B）。脚本末尾 `Copy-Item` 因 Unity 编辑器占用 `TickKart/Assets/Plugins/SimCore/simcore.dll` 失败；比对两处 SHA256 一致（`20E7E223…AB0F91`，同时间戳 `2026-12-21T12:45:38+08:00`），目标已是最新，无需覆盖（属环境占用，非代码问题） |
| Unity 编译/Console | `refresh_unity` → `read_console`（errors） | 0 error |
| Unity EditMode | `TickKart.EditModeTests`（`run_tests`，job `6f7215a91f334d4b810e87c7bba1878a`） | **42/42 passed**（failed 0、skipped 0，1.30s，resultState Passed）；测试类文件：`HudMathTests`/`KartViewTests`/`KcpChannelTests`/`LocalInputTests`/`ProtocolGoldenTests`/`SnapshotBufferTests`/`TrackDataTests` |
| 赛道校验 | WSL：`python3 tools/smoke/check_track.py shared/tracks/track01.json` | `TRACK_OK points=3207 length=1603.483 closure=0.00000 item_boxes=16` |
| Python 编译检查 | `python3 -m py_compile tools/smoke/check_track.py tools/smoke/dod_s2.py tools/smoke/dod_s3.py` | `PY_COMPILE_OK`（生成 `__pycache__` 已清理，未留下未跟踪文件） |
| 工作区/污染检查 | `git status --short`、`git diff -- server/service/rules/items.lua server/service/rules/tuning.lua shared/tracks/track01.json` | 工作区干净（检查时 HEAD `0ba7cb9` 与 `origin/master` 一致）；三份文件无测试残留改动 |

## 3. 运行期验收证据

> 说明：Task 1–12 的服务端/Lua/bot/dod 验收由用户按约定执行（其中 Task 11、Task 12 联调与 Task 15 期间的 `test_core`/`test_room_items`/`test_hotfix` 重跑由助手按用户「你来做吧/你运行吧/你做测试吧」代跑），以下为当时的实际输出回执。Task 17 补验（2026-12-21，用户授权「你能测试的你测」）：在 WSL 逐个复跑 7 个 Lua 测试全部通过（`test_items` 先修复 float32 容差，见 §4），并复跑 `dod_s3.py` 通过（§3.3）。

### 3.1 标准 Lua 测试（skynet 测试服务）

| 测试 | 状态 | 关键输出 |
|---|---|---|
| `test_track` | 通过 | `TRACK_TEST_OK points=3207 length=1603.48 blob=38508 spawn0=(-3.00,-5.25) item_boxes=16`（含全部非法 v1/v2 样本被拒） |
| `test_items` | 通过（2026-12-21 补验） | `ITEMS_TEST_OK fields=16 boxes=16 DIST lead=0.303/0.301/0.396 mid=0.342/0.356/0.302 trail=0.447/0.452/0.101`（配置校验/64B 打包/抽取分布 ±2%/0 权重不出现/16 箱 blob；补验首次运行失败于 box 8 的 f32 坐标容差，修复 `test_items.lua` 后通过，见 §4） |
| `test_core` | 通过 | `CORE_TEST_OK speed=0.3500 fwd=0.01167 s=0.001878 items=1`（导弹改为车头发射 55 m/s 后于 Task 15 复跑仍通过） |
| `test_race` | 通过 | `RACE_TEST_OK fields=27 results=4`（含 72B 车体、31B 快照、12B 事件布局与 seq 截断） |
| `test_hotfix` | 通过 | `HOTFIX_TEST_OK pushes=2 items_pushes=2 version=4`。日志含 `ITEMS_LOAD`、`ITEMS_RELOAD version=2 missile_speed=20`、`ITEMS_RELOAD_FAIL err=field MISSILE_SPEED must be > 0` / `SPIN_TURNS must be a finite number` / 语法错误、恢复 `ITEMS_RELOAD`（Task 8 与 Task 15 复跑均通过；复跑时 `ITEMS_LOAD` 已显示 `missile_speed=55`） |
| `test_room_items` | 通过 | `ROOM_ITEMS_TEST_OK events=15 snaps=101`。日志：`ROOM_ITEMS_UPDATE_INVALID ... field PICKUP_RADIUS must be > 0`（非法被拒）；两次 `ROOM_ITEMS_UPDATE room_items_test missile_speed=15 box_respawn_s=0.5`；初始 4 条 GET（box1→slot0 导弹2、box2→slot1 加速1、box3→slot2 加速1、box4→slot3 香蕉3）；`item_use slot=0 item=2 entity=3`；`hit slot=1 source=2 attacker=0 entity=3`；15 条事件 GET 8 / USE 4 / HIT 3；101 个 v3 快照全部按 v3 解码无错；离线停收/在线字节一致/离场清理断言通过。日志中 `Unknown request (lua): $push...` 为 stub 假玩家既有噪音，不影响断言 |
| `test_room` | 通过 | `ROOM_TEST_OK states=Ready>Countdown>Racing` |

### 3.2 bot（KCP 回环 + chaos 整局）

**（a）KCP 回环**：`tickkart_bot --kcp-test 100 --udp-host <UDP_HOST> --loss 0.3 --delay 100`：

```
KCP_TEST_OK n=100 recv=100 bad=0 waitsnd=0 drops_tx=5 drops_rx=5 udp_pkts=14 time=0.76s
BOT_KCP_TCP_HEARTBEAT pings=0 tcp=ok
```

退出码 0（30% 丢包 + 100ms 延迟下 100 条全部按序收到，TCP 心跳线程正常）。

**（b）autopilot chaos 整局**（2 bot 同房，`--loss 0.05 --delay 50`，2 圈约 125s）：

```
BOT_RACE_END reason=all_finished rank=1 laps=2 finished=1 time_ms=124600   (bot2 slot=0)
KCP_EVT_OK count=35 last_seq=35
BOT_DONE ... race_end=ok                                                     (退出码 0)
BOT_RACE_END reason=all_finished rank=2 laps=2 finished=1 time_ms=125867   (bot1 slot=1)
KCP_EVT_OK count=35 last_seq=35
BOT_DONE ... race_end=ok                                                     (退出码 0)
```

服务端日志 `ROOM_EVENT`：`item_get` 16 + `item_use` 16 + `hit` 3 = 35 条，与两端 bot `KCP_EVT_OK count=35` 一致；无 FAIL/ERROR。整局中途有车辆被导弹/香蕉命中打转、减速后仍完赛。说明：整局 chaos 用的丢包 5%/延迟 50ms；spec 写的 30% 丢包 + 100ms 延迟用于 KCP 回环（a）与 KCP 可靠性单测（`KcpChannelTests`）。

### 3.3 DoD 脚本（`dod_s2.py` / `dod_s3.py`）

- **`dod_s2.py all`（v3 适配后回归）**：输出 `DOD_S2_FULL_OK`、`DOD_S2_SPECTATE_OK`、`DOD_S2_OK`（4 人完整 2 圈 + 观战/掉线/赛末踢出/再开一局均通过；脚本已适配 v3 包头与 31B 车体/实体尾部）。
- **`dod_s3.py`（`SERVER_LOG` 指向服务端日志）**：

```
DOD_S3_OK {'events': 80, 'item_get': 30, 'item_use': 30, 'hit': 20,
           'last_seq': 80, 'box_respawn_ms': 1000.0, 'reload_ms': 966.7,
           'snapshots': 16984, 'kcp_clients': 4, 'results_to_ready_s': 10.0,
           'next_slots': [0, 1, 2, 3]}
```

  - **4 客户端整局**：4 个纯 Python 客户端同房跑完 2 圈 4 人完赛；Results 约 10.0s 后回 Ready，再 ready 收到新 `race_start`（`next_slots=[0,1,2,3]`）。
  - **KCP 事件一致性**：4 客户端经 ch=1 KCP 收到 80 条 12B 事件（`item_get 30 / item_use 30 / hit 20`，`last_seq=80`），`pad==0`、seq 连续、4 端完全一致（`bad=0`、乱序/非单调 0），与服务端日志 `ROOM_EVENT` 计数一致。
  - **热重载链路（见 §3.4）**：`items.lua` 3.0→1.0 实测箱重生 1000ms；恢复 3.0；写非法 `PICKUP_RADIUS=-1` 待 `ITEMS_RELOAD_FAIL` 且房间未接受；恢复原文件成功；`finally` 复原字节并校验。
  - **快照观测**：导弹/香蕉出现、spin/slow 标志、道具清零、无坏车（`snapshots=16984`）。
  - **收尾**：`git diff -- server/service/rules/items.lua` 为空；WSL skynet 已停。
  - 备注：首次执行失败原因为脚本自身在热重载恢复分支提前写回 3.0（Task 12 内修复脚本后重跑上述结果），服务端代码无改动。
  - **Task 17 补验复跑（2026-12-21，HEAD `0ba7cb9`）**：`DOD_S3_OK {'events': 82, 'item_get': 30, 'item_use': 30, 'hit': 22, 'last_seq': 82, 'box_respawn_ms': 1000.0, 'reload_ms': 766.7, 'snapshots': 17140, 'kcp_clients': 4, 'results_to_ready_s': 9.93, 'next_slots': [0, 1, 2, 3]}`，退出码 0；服务端启动日志 `TICKKART_BOOT_OK`、`ITEMS_LOAD version=1 missile_speed=55 box_respawn_s=3`、`GATE_LISTEN 9001`、`UDP_RT_LISTEN 9002`。复跑后工作区 `items.lua` 行尾变为 CRLF（`git diff --ignore-cr-at-eol` 为空，仅行尾差异），已恢复 LF，`git diff --quiet` 退出 0；WSL skynet 已停。

### 3.4 热重载（`items.lua`）

- 自动单测：`test_hotfix`（§3.1）覆盖 tuning 与 items 两通道成功推送、非法数值/缺字段/语法错误 `ITEMS_RELOAD_FAIL` 保留旧值、通道互不影响，结束恢复原文件。
- 整局自动演练：`dod_s3.py` 在 4 客户端比赛中写 `server/service/rules/items.lua`：`BOX_RESPAWN_S` 3.0→1.0（日志 `ITEMS_RELOAD version=2 ... box_respawn_s=1` → 房间 `ROOM_ITEMS_UPDATE ... box_respawn_s=1`，`reload_ms=966.7` ≤2.5s；快照不断线；实测箱重生间隔 1000ms）→ 恢复 3.0（`version=3`）→ 写非法 `PICKUP_RADIUS=-1`（`ITEMS_RELOAD_FAIL err=field PICKUP_RADIUS must be > 0`，房间未接受，旧值继续生效且仍能产生道具事件）→ 恢复原文件（`version=4` 成功）。
- `MISSILE_SPEED` 55→20 的热重载在 `test_hotfix` 中覆盖（`ITEMS_RELOAD version=2 missile_speed=20` 后恢复）；人工改文件手测未单独执行（与 `dod_s3` 同链路），可在 §6 步骤中复现。
- 验证后 `git diff -- server/service/rules/items.lua` 为空（无污染）。

### 3.5 Unity 客户端（本地自动化）

- 编译零错误、`read_console` errors=0、EditMode **42/42 passed**（含 `ProtocolGoldenTests` v3 快照/事件黄金与往返、`SnapshotBufferTests` `Item` 离散字段、`TrackDataTests` v2 箱解析、`HudMathTests` `ItemDisplayName` 0..3、`KcpChannelTests` 双实例丢包/乱序回环 N 条按序到达）。
- `NetworkRunner` 集成（Task 16）已完成并通过编译 + EditMode：KCP 事件日志 `[TK] ITEM_EVENT type=.. seq=.. tick=.. slot=.. a=.. b=.. c=..`、toast 生成与约 2s 计时、`HandleSnapshot` v3 → `ItemVisual.ApplySnapshot`、`SyncModels` 的 `ItemHeld`/`Spinning`/`Slowed`、autopilot 15 tick 自动 Z、`race_start`/`race_end`/回 Ready/断线清理。
- Task 15 编辑器渲染自检（自制 PNG 目检，道具 3D 资源）：`BoostItem` 非背景像素 8042、`Missile` 55° 斜侧 4040、旋转 1.2s 后 3559 且帧间有差异、`BananaPeel` 3252；`Dispose` 后 `rootExists=False`、`mainMask=-1`（3D 预览 `ItemSlotPreview` 清理正常）。
- Windows64 打包与桌面更新（2026-12-21）：Unity `manage_build`（StandaloneWindows64，job `build-3c67b249a4`，33.85s，180.5MB，errors 0 / warnings 2）产出 `runtime-data/build/TickKart.exe`；`TickKart_Data/Managed/{Assembly-CSharp,TickKart.Runtime}.dll` 与 `Plugins/x86_64/simcore.dll`（42496B）均为新构建；将 `shared/tracks/track01.json` v2（16 箱）复制到 `runtime-data/build/shared/tracks/`；用新构建覆盖桌面 `TickKart-win64`（保留 `runtime-data/client.json`，不复制 `TickKart_BurstDebugInformation_DoNotShip`），`玩法说明.txt` 更新为 S3 版（Z 使用道具，道具箱/道具槽/加速/追踪导弹/香蕉与「失控！」「减速中」/toast 说明）。
- **未执行**：Unity 实机（打包 exe / 编辑器 Play）4 人整局带道具联调（道具槽/Z/箱/导弹梯形/香蕉/尾焰/「失控！」「减速中」/toast/Results→Ready→再开一局无残留/断线清空）。列入 §6 待补验项。

### 3.6 公网服务器

- **已部署 S3 v3（2026-12-21，脱敏记录）**：WSL 执行 `bash server/deploy/build.sh` 产出 `runtime-data/deploy/tickkart-server.tar.gz`（4.5M，含 track01 v2、`rules/items.lua`、`tickkart_core.so`、`lua_kcp.so`、`skynet`），`deploy.sh` 部署到公网 Ubuntu 服务器 `/opt/tickkart/server`（systemd 单元 `tickkart.service`）：`[deploy] systemd: active`，TCP 9001 / UDP 9002 监听。
- **启动日志**：`TICKKART_BOOT_OK`、`TUNING_LOAD version=1 max_speed=30`、`ITEMS_LOAD version=1 missile_speed=55 box_respawn_s=3`、`KCP_RT_READY`、`UDP_RT_LISTEN 9002 1`、`GATE_LISTEN 9001`；首次开房时 `TRACK_LOAD id=track01 points=3207 length=1603.48 spawns=4`（新进程无异常；`TUNING_RELOAD_FAIL` 一条来自停机瞬间旧进程，`Connection reset by peer` 两条为 bot 完赛退出断开）。
- **外网 TCP 冒烟**（Windows）：`tcp_login.py` → `TCP_LOGIN_OK {'type': 'session', 'player_id': 15, 'token': <脱敏>, 'udp_port': 9002}`。
- **公网 2 bot 含道具整局**（临时房间 `pubs3a`，`tickkart_bot --autopilot track --track shared/tracks/track01.json --seconds 320`，不占用常用房间；日志存 `runtime-data/pub_bot1.log` / `pub_bot2.log`，不入库）：
  - 房间流程：`ROOM_CREATE` → `ROOM_COUNTDOWN 3` → `ROOM_RACE_START 2` → 2 圈 `lap` → `finish 16 1 120433` / `finish 18 2 123467` → `BOT_RACE_END reason=all_finished`。
  - 两 bot 各自：`KCP_EVT_OK count=36 last_seq=36`、`BOT_DONE ... race_end=ok`、`maxSpeed=39.00`（加速生效）、`pings=25 tcp=ok`。
  - 服务端 `ROOM_EVENT` 计数：`item_get 16 + item_use 16 + hit 4 = 36`，与两端 `KCP_EVT_OK count=36` 完全一致；事件覆盖加速(1)/追踪导弹(2)/香蕉(3)、导弹命中 `hit`（含香蕉放置实体 entity 与命中 source=2）。
  - 结论：公网 v3 服务端与 v3 bot 联机、KCP 事件通道、道具拾取/使用/命中全部通过；实际地址/账号/主机名不写入本报告。

## 4. 发现并修复的缺陷与实施偏差

- **`dod_s3.py` 热重载恢复分支提前写回 3.0**（脚本自身 bug，Task 12 发现并修复，重跑通过；服务端代码无问题）。
- **导弹发射行为按用户要求调整**（独立提交 `1955c59`）：车头前 1.5m 生成、发射瞬间 `yaw = atan2(target.x - m.x, target.z - m.z)` 直接朝锁定目标（目标在身后时越过自车追向后方）、速度 55 m/s（原 40 m/s）、实时跟踪锁定目标不做赛道约束；「高度梯形」（0.8m→2.2m 巡航，临近 ≤8m 俯冲、被拉开 >12m 再拉起，上升 5 m/s、俯冲 20 m/s）为客户端 `ItemVisual` 纯视觉动画，服务端与协议仍为 2D；spec §7.2 与 plan Task 3/15/16 已同步。
- **路线表早期草案数值与最终 spec 不一致**：S3-4 导弹为打转 1.0s + 减速至 40%×1.5s（非 30%）；S3-5 香蕉为打转 1.4s + 减速至 30%×1.5s（非 1.0s/50%）、放置者永久免疫（无 N 秒计时）；受影响期间左右转向失效。以 spec 为准，roadmap 勾选时已注明。
- **track01 箱位布局调整**：Task 1 中途曾改为 `s=188`，随后 `9b9764f` 改为四等分均布（4 组×4 横向并排，组 `s`≈100 / 500.87 / 901.74 / 1302.61），`test_track`/`check_track.py` 双校验通过。
- **KCP 客户端方案偏差**：路线表写「Unity 接入 kcp2k」，实际采用 `simcore/src/kcp_wrap.cpp` 包装 vendor `ikcp` 并编入 `simcore.dll`（`tc_kcp_*` 11 个 C ABI，默认 MTU 480），Unity `KcpChannel.cs` 调用；服务端 `kcp_rt` 增加 `ensure`（HELLO 时建/复用）与事件早于 HELLO 的懒建兜底（`e0cc148`）。
- **客户端道具表现升级**：从 spec 初稿的「占位模型/色块」升级为用户要求的 3D 模型（`Assets/Art/Props/BlueFlash/*.fbx` → `Assets/Resources/Props/{BoostItem,Missile,BananaPeel,ItemBox}.prefab`）与道具槽 3D 旋转预览（框内模型旋转 + 名称，`ItemSlotPreview.cs`，commit `63c127b`）。
- **Task 11 额外修改 `tools/bot/loadtest.cpp`** 适配 v3 包头（ver 3）与 31B 快照，保持 S1 压测可用。
- **Task 13 `kcp_wrap` 默认 MTU 480**（保证 16B 头 + KCP 包 ≤512 上限）。
- **Task 14 仅改 `SimNative.KartStateSize` 55/60→72 与 `SnapshotBuffer.SampledKart.Item`**（实测为 55→72 注释/常量同步，无其它客户端逻辑改动）。
- **Task 16 计划中的 `NowSec()` 实际使用已有静态属性 `Now()`**（等价）。
- **构建命令适配**：`simcore/build` 既有 Unix Makefiles 生成器无法重新 `-G Ninja`（复用已有构建目录）；luaclib 构建目录实际为 `server/build`；`native_build/build_windows.ps1` 末尾复制被 Unity 占用，按哈希比对确认产物一致。
- **`test_items.lua` 对 float32 箱坐标容差过严（Task 17 补验发现并修复）**：`make_boxes_blob` 以 `<fffBxxx>`（float32）打包 x/z，track01 box 8 的 x=-361.417499 在 float32 下 ulp≈3.05e-5，原断言容差 1e-5 必然失败（`test/test_items.lua:236: track01 box pos 8`）；将 track01 箱位断言容差放宽为 1e-3 并加注释，`items.lua` 打包实现与协议无改动；修复后 `ITEMS_TEST_OK`。
- **Task 17 补验复跑 `dod_s3.py` 后工作区 `items.lua` 行尾变 CRLF**：内容与 HEAD 完全一致（`git diff --ignore-cr-at-eol` 为空，仅行尾差异导致 Windows git 显示 +156/-156）；已将行尾恢复 LF，`git diff --quiet` 退出 0。不影响服务端逻辑与脚本行为。
- **Unity 构建自动改写 `TickKart/ProjectSettings/ProjectSettings.asset`**：打包后 git 显示 `preloadedAssets` 由 `[]` 变为包含 `InputSystem_Actions`（fileID -944628639613478452，guid 052faaac586de48259a63d0c4782560b），为 Unity 6 构建时自动写入的配置，非人工改动；当前保留在工作区，是否提交由用户决定。

## 5. 新增/修改文件汇总（Task 1–17）

| 文件/目录 | 说明 |
|---|---|
| `shared/tracks/track01.json`、`shared/vectors/golden.json` | track schema v2（16 个道具箱，4 组×4 并排）；v3 快照 + 12B 事件黄金样本（C++/C# 双端） |
| `simcore/include/simcore/{sim,items,protocol,kcp_wrap}.h`、`src/{sim,items,protocol,kcp_wrap}.cpp`、`tests/{test_sim,test_items,test_protocol,test_track}.cpp`、`CMakeLists.txt`、`native_build/CMakeLists.txt` | `KartState` 72B（item/spin/slow 字段与转向抑制）；道具纯函数（配置校验/箱/导弹/香蕉/命中叠加）；协议 v3；`kcp_wrap`（仅编入 `simcore.dll`，不进静态库）；gtest 64 例 |
| `server/service/rules/{items,tuning,race,track}.lua`、`service/{room,hotfix,udp_rt,kcp_rt,config}.lua`、`luaclib/tickkart_core.c` | 道具数值/权重表与 `validate/pack/roll/make_boxes_blob`；hotfix 双通道（`ITEMS_PATH`）；room 道具阶段（拾取/使用/推进/命中/事件/快照 v3/清理）；udp_rt ver 3 与 HELLO ensure；kcp_rt ensure/懒建/send；tickkart_core 道具绑定与 `STATE_SIZE=72` |
| `server/test/{test_items,test_room_items}.lua`（新增）、`test_stub_{hotfix,udp,kcp,room_mgr}.lua`（新增）、`test_{core,track,race,hotfix,room}.lua`（更新） | 7 个 Lua 测试 + 4 个测试 stub |
| `TickKart/Assets/Scripts/Net/{Protocol,UdpRt,KcpChannel}.cs`、`Sim/SimNative.cs`、`Interp/SnapshotBuffer.cs`、`Game/{NetworkRunner,ItemVisual,ItemSlotPreview,Hud,HudMath,KartView,TrackData,UiModels}.cs`、`TrackAuthoring/Editor/TrackExporter.cs` | 协议 v3 编解码、KCP 通道、快照缓冲 `Item`、3D 道具箱/导弹（梯形高度）/香蕉与 Boost 尾焰、3D 道具槽预览、HUD 道具槽/「失控！」「减速中」/toast、autopilot 自动用道具、`KCP` 事件日志与清理 |
| `TickKart/Assets/Art/Props/*`、`TickKart/Assets/Resources/Props/*`、`TickKart/Assets/Plugins/SimCore/simcore.dll` | 道具 3D FBX 与 Prefab（ItemBox/BoostItem/Missile/BananaPeel）；重编 DLL（含 items/kcp_wrap/ikcp） |
| `TickKart/Assets/Tests/EditMode/*` | 7 个测试类 42 例（新增 `KcpChannelTests`，更新 `ProtocolGoldenTests`/`SnapshotBufferTests`/`TrackDataTests`/`HudMathTests` 等） |
| `tools/bot/{main.cpp,loadtest.cpp,kcp_client.*,README.md}`、`tools/smoke/{check_track,dod_s2,dod_s3}.py` | bot v3 解码 + KCP 事件接收 `KCP_EVT_OK/FAIL` + autopilot 自动用道具；loadtest v3；`check_track` v2；`dod_s2` v3；新增 `dod_s3.py`（4 客户端整局 + 内置最小 KCP 下行 ACK + 热重载场景 + `finally` 复原） |
| `README.md`、`server/README.md`、`tools/bot/README.md`、`docs/superpowers/plans/2026-12-13-tickkart-s2-s6-roadmap.md` | S3 文档更新、S3-1..S3-8 勾选与完成注记（Task 17） |
| `docs/superpowers/specs/2026-12-19-tickkart-s3-items-design.md`、`docs/superpowers/plans/2026-12-19-tickkart-s3-items.md`、`docs/superpowers/reports/2026-12-19-s3-acceptance.md` | S3 spec/plan 已入库（`c852621`）；本报告随 Task 17 入库，不加入 `.gitignore` |

## 6. 已知缺口与待用户补验清单

### 6.1 待补验项（运行期）

| # | 项目 | 命令 / 操作 | 预期 |
|---|---|---|---|
| 1 | Unity 实机 4 人整局带道具 | 打包 Windows64 并复制 `shared/tracks/track01.json`；本地起服务端后 2 个 Unity autopilot 客户端（`--tk-auto 1 --tk-ready 1 --tk-autopilot 1`）+ 2 个 `tickkart_bot --autopilot track` 同房，或 4 bot/4 客户端；同时观察 Console 与画面 | Console 出现 `[TK] ITEM_EVENT ...` 且 seq 连续；16 箱按 `box_mask` 显隐/重生；导弹悬空梯形飞行、香蕉/尾焰正常；HUD 道具槽（3D 旋转+名称+`[Z]`，观战无 `[Z]`）；「失控！」「减速中」与约 2s toast；Z/autopilot 用道具；Results→Ready→再开一局无残留；断线/被踢后 `ItemVisual` 清空 |

### 6.2 已知限制与说明

- **协议 v3 为破坏性升级**（包头 ver 3、快照 31B/车 + 实体尾部、12B 事件走 KCP ch=1）：旧 v2 客户端连不上新服务端，需同版本部署。
- 道具表现只由服务端快照/事件驱动（无本地预测）：道具箱按 `box_mask` 显隐；导弹/香蕉位置来自快照插值；导弹「高度梯形」为客户端纯视觉（协议不含高度/target）；道具槽/尾焰/命中提示来自最新快照与事件。
- 单槽道具（已持道具不拾取、箱不冷却）；场上同时最多 8 枚导弹、8 个香蕉（池满时新使用无效）；香蕉每车最多 2 个、放置者永久免疫。
- 房间不持久化、token 31bit、观战/断线/赛末踢出规则沿用 S2；赛道仍为占位渲染，仅 `track01` 一张图（2 圈制）。
- 热重载只在本地 WSL 验证（公网部署包携带同一 `hotfix.lua`/`rules/items.lua`，但未在公网改文件验证）。
- Unity 侧无 PlayMode 自动化；编辑器渲染自检 PNG 只验证了道具 3D 资源与预览清理，不代表实机整局表现已验收。
- 公网/部署日志中的地址、账号、密钥、主机名不写入本报告与提交文件。

## 7. 复现命令与日志索引

```bash
# 服务端构建与打包（WSL，仓库根目录）
bash server/deploy/build.sh

# 实现方本地检查（WSL）
cmake --build simcore/build && ./simcore/build/tests          # 64/64 PASS
cmake --build server/build                                     # tickkart_core.so / lua_kcp.so
python3 tools/smoke/check_track.py shared/tracks/track01.json # TRACK_OK ... item_boxes=16

# 本地启动服务端（WSL，前台；dod_s3 需 SERVER_LOG）
cd server && ./skynet/skynet etc/config 2>&1 | tee /tmp/server.log

# 冒烟与 DoD（WSL，另开终端，仓库根目录）
python3 tools/smoke/tcp_login.py
python3 tools/smoke/room_flow.py
python3 tools/smoke/udp_move.py
python3 tools/smoke/dod_s1.py all
python3 tools/smoke/dod_s2.py all                              # 约 5 分钟
SERVER_LOG=/tmp/server.log python3 tools/smoke/dod_s3.py       # 约 3 分钟

# Lua 单测（WSL，仓库根目录；逐个跑或循环）
for t in test_core test_track test_items test_race test_hotfix test_room_items test_room; do
  sed 's/start = "main"/start = "'"$t"'"/' server/etc/config > /tmp/config.$t
  (cd server && timeout 30 ./skynet/skynet /tmp/config.$t 2>&1 | grep -aE '_OK|FAIL')
done

# bot 构建与联调（WSL）
cmake -S tools/bot -B /tmp/tickkart_bot_build -DCMAKE_BUILD_TYPE=Release && cmake --build /tmp/tickkart_bot_build -j
tickkart_bot --kcp-test 100 --udp-host <UDP_HOST> --loss 0.3 --delay 100
tickkart_bot --room s3chaos --name cbot1 --autopilot track --track shared/tracks/track01.json --loss 0.05 --delay 50 --seconds 300
tickkart_bot --room s3chaos --name cbot2 --autopilot track --track shared/tracks/track01.json --loss 0.05 --delay 50 --seconds 300

# 热重载人工演练（另开终端，WSL）：比赛中修改 server/service/rules/items.lua
#   BOX_RESPAWN_S 3.0 -> 1.0：≤2s 内日志 ITEMS_RELOAD version=.. box_respawn_s=1 与 ROOM_ITEMS_UPDATE ... box_respawn_s=1
#   恢复 3.0；写 PICKUP_RADIUS = -1：ITEMS_RELOAD_FAIL err=field PICKUP_RADIUS must be > 0（旧值保留）；恢复原文件
git diff -- server/service/rules/items.lua   # 必须为空

# Unity：EditMode 全量 TickKart.EditModeTests（42 例）；打包 Windows64 后复制 shared/tracks/track01.json 到 runtime-data/build/shared/tracks/

# 公网部署（WSL）与外网冒烟（Windows）
SSH_KEY=~/.ssh/<key> bash server/deploy/deploy.sh <user>@<host>
$env:HOST="<公网IP>"; $env:UDP_HOST="<公网IP>"; python tools\smoke\tcp_login.py
```

**日志索引**：`runtime-data/logs/` 目前无 S3 归档日志（Task 1–12 的运行期输出为当时终端/WSL `/tmp` 回执，已在会话中摘录到 §3；WSL 已清理、本地 skynet 已停）。本地检查（§2）、补验（§3.1 七个 Lua 测试、§3.3 `dod_s3.py` 复跑）与 Windows64 打包（§3.5）为 2026-12-21 在 Unity MCP / WSL 直接重跑的实得结果；公网启动与对局日志在服务器 systemd journal（脱敏摘录见 §3.6），公网联调 bot 输出留在 `runtime-data/pub_bot1.log`、`runtime-data/pub_bot2.log`（`runtime-data/` 不入库）。

## 8. 备注

- S3 spec/plan 已入库（`c852621 docs: add S3 item system design spec and implementation plan`），本报告随 Task 17 入库，均不加入 `.gitignore`；S2 文档仍为本地忽略文档（`.gitignore` 保留 S2 三条忽略项）。
- S3 提交链（Task 1–16，HEAD `0ba7cb9`，与 `origin/master` 同步）：`c852621` docs → `7377652` track v2 → `9b9764f` 箱组均分 → `31cbfc3` KartState 72B → `3842e9e` items.cpp → `d69b54e` protocol v3 → `ee86159` items.lua → `a6ce6a3` tickkart_core 绑定 → `248fc7c` race v3 → `e23d381` hotfix items → `e0cc148` kcp ensure → `bac647a` room items → `1955c59` nose-launch 导弹 → `8e8cfa6` bot/dod_s2 v3 → `45cc1db` dod_s3 → `3c88af1` kcp_wrap/KcpChannel/UdpRt ch1 → `3928745` client 72B/item → `63c127b` 道具可视化/尾焰/道具槽 3D 预览 → `0ba7cb9` NetworkRunner 集成。
- Task 17 完成时工作区改动：修改 `README.md`、`server/README.md`、`tools/bot/README.md`、`docs/superpowers/plans/2026-12-13-tickkart-s2-s6-roadmap.md`、`server/test/test_items.lua`（补验修复 f32 坐标容差）；新增 `docs/superpowers/reports/2026-12-19-s3-acceptance.md`（尚未提交，不自动 commit/push）。`server/service/rules/items.lua`、`server/service/rules/tuning.lua`、`shared/tracks/track01.json` 无改动。2026-12-21 公网部署与桌面客户端更新后，工作区另有 Unity 构建自动写入的 `TickKart/ProjectSettings/ProjectSettings.asset`（`preloadedAssets`，见 §4），是否提交待用户决定。
- 建议提交命令（待用户确认后执行；`TickKart/ProjectSettings/ProjectSettings.asset` 可另决定是否纳入）：

```bash
git add server/test/test_items.lua
git commit -m "fix: relax test_items float32 box coordinate tolerance"
git add README.md server/README.md tools/bot/README.md docs/superpowers/plans/2026-12-13-tickkart-s2-s6-roadmap.md docs/superpowers/reports/2026-12-19-s3-acceptance.md
git commit -m "docs: S3 items acceptance report and docs update"
```
