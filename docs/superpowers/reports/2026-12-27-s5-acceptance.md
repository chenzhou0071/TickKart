# TickKart S5 快照回放验收报告

- 日期：2026-12-27（计划/文档）；2026-12-30（`dod_s5.py` 首跑）；2027-01-02（复核：重跑全部自动化、修正格式文档笔误、Windows 打包与桌面同步、公网部署与公网 `dod_s5.py`）；2027-01-02 二次补充（实机反馈：实时比赛/回放光标锁中心隐藏 + 按 `·` 切换显示、完赛自动显示光标、自由视角中心准星、回放提示文案，重新打包同步桌面）；2027-01-02 三次补充（再次实机反馈：回放跟车鼠标改为始终可见、自由视角保持锁中心隐藏 + 准星 + 按 `·` 临时呼出；已完赛车按当前回放时刻隐藏 3D/不可切视角/列表灰显不可点、跟车与自由回原车已完赛自动切名次最靠前未完赛车，重新打包同步桌面）
- 对照：`docs/superpowers/specs/2026-12-27-tickkart-s5-replay-design.md` §7.1（S5 DoD 七条）、`docs/superpowers/plans/2026-12-27-tickkart-s5.md` Task 1–11；报告结构参照 `docs/superpowers/reports/2026-12-22-s4-acceptance.md`
- 结论：**S5 实现完成；本地与运行期自动化验证通过；公网服务端已部署、桌面 `TickKart-win64`（含 zip）已更新；Unity 实机回放验收（DoD 第 5 条）待用户执行**。本地：gtest 76/76（新增 Replay suite 5 例）、`py_compile` 通过、Unity 编译 0 error、EditMode 157/157（新增 3 类 25 例 + 既有 132 例）。运行期自动化（实现方在用户授权下代跑）：标准 Lua 测试 `test_replay` + 5 个回归全部输出 OK 标记；本地 `dod_s5.py` 两次实跑输出 `DOD_S5_OK id=r1798642896_0001 size=367223 frames=3905 events=38`（12-30）与 `DOD_S5_OK id=r1798864254_0001 size=340526 frames=3632 events=35`（01-02 复跑）；公网服务端部署后 `tcp_login.py` → `TCP_LOGIN_OK`、`dod_s5.py` → `DOD_S5_OK id=r1798864380_0001 size=364177 frames=3653 events=35`（公网服务器已存该局回放可供客户端下载）。Unity 实机（大厅两按钮、下载/播放弹窗、回放画面、控制条、车辆列表、切车、自由视角、退出回房、损坏/赛道不匹配拒绝）见 §3.3，实得列当前均为「待用户执行」；待人工补验项见 §5；实施偏差见 §4。
- 原始日志：本地检查、打包、部署与复跑均为 2027-01-02 在 WSL / Windows / Unity MCP 直接执行实得；Lua 测试与本地 `dod_s5.py` 为 2026-12-30 首跑、2027-01-02 复跑（WSL 本地 skynet 服务端），原始日志位于 WSL `/tmp/` 与仓库 `runtime-data/replays/`（如 `r1798642896_0001.tkr`、`r1798864254_0001.tkr`）；公网服务器回放位于远端 `/opt/tickkart/runtime-data/replays/r1798864380_0001.tkr`；`runtime-data/` 不入库。摘要见 §3 / §7。

> **大白话**：这一阶段是「服务器每局自动录像、大厅挑一局下载、离线重看」。现在代码全写完了，机器自动跑的检查全过：C++ 格式编解码测试 76 个全过、服务器 Lua 测试 6 个全过、Unity 编辑模式 157 个测试全过；本地服务器和公网服务器都真实跑过「两人跑完一局 → 自动存录像 → 列表能看到 → 一块块下完校验全对」。公网服务器和桌面的客户端也都换成新版了，公网服务器里已经存了一局回放（`r1798864380_0001`），你在桌面客户端点「下载回放」就能看到并下载。还差你实机点一遍大厅按钮、下载、播放、切车、自由视角看看好不好用（清单在 §3.3）。

## 1. 结论汇总

| # | DoD 条目（spec §7.1） | 状态 | 关键证据 |
|---|---|---|---|
| 1 | `simcore` CMake 构建通过，`test_replay` 与既有 gtest 全绿 | 通过（本地） | 2027-01-02 WSL 复跑：`76 tests from 12 test suites ran`、`[ PASSED ] 76 tests`（首跑 29 ms / 复核重跑 39 ms）；新增 `Replay` suite 5 例：`Fnv1a64Golden`、`BuildParseRoundTrip`、`ReadFrameAndEvent`、`ParseRejectsMalformed`、`BuildRejectsInvalidInput`（较 S4 的 71 例 +5；§2） |
| 2 | `server/test/test_replay.lua` 通过且既有 Lua 测试保持通过 | 通过（实现方代跑，2027-01-02 复跑） | `test_replay` → `REPLAY_TEST_OK`（日志含 `REPLAY_SAVE`/`REPLAY_PRUNE`/`ROOM_REPLAY_SAVED id=r1798863246_0009 frames=32 events=4 size=4485`）；回归 `test_room` → `ROOM_TEST_OK states=Ready>Countdown>Racing`、`test_room_items` → `ROOM_ITEMS_TEST_OK events=15 snaps=101`、`test_room_inputs` → `ROOM_INPUTS_TEST_OK snaps=108`、`test_race` → `RACE_TEST_OK fields=27 results=4`、`test_core` → `CORE_TEST_OK speed=0.3500 fwd=0.01167 s=0.001878 items=1`（§3.1） |
| 3 | Unity 编译通过，EditMode 新增回放测试 + 既有 132 例全绿 | 通过（本地） | unityMCP `refresh_unity` → `ready_confirmed=true`（4.5s；复核重跑 4.6s；光标改动后 10.2s；回放光标/完赛车改动后 8.5s）、`read_console` errors 0 条；`run_tests`（EditMode，job `d8be3cc68a3841b5ba5a14295ca72920`；复核重跑 job `98e6893629b9483699bc39a71051866d`；光标改动后 job `3a83d5530ba64bce9f5b7110280337d0`；回放光标/完赛车改动后 job `5bb2274a98ba4a6eb37148596a95c500`）→ **157/157 passed**（failed 0、skipped 0、2.2776508s；之前三次均为 156/156）：新增 `ReplayFileTests` 7 + `ReplayPlaybackTests` 9 + `ReplayCameraTests` 9 = 25 例 + 既有 132 例（§2） |
| 4 | `build.sh`/`deploy.sh` 可用，服务启动自动建 `runtime-data/replays/`；真实打一局后 `race_end` 带 `replay_id`，列表可见，`dod_s5.py` 输出 `DOD_S5_OK` | 通过（本地自动化 + 公网部署） | 本地：`replay.lua` init 先 `mkdir -p` 再扫描（`REPLAY_READY dir=../runtime-data/replays count=0`），`dod_s5.py` 两次实得 `DOD_S5_OK id=r1798642896_0001 size=367223 frames=3905 events=38`（12-30，落盘 367223 B、12 块、末块 6775 B）与 `DOD_S5_OK id=r1798864254_0001 size=340526 frames=3632 events=35`（01-02 复跑）；公网：2027-01-02 `build.sh` 打包 4.5M → `deploy.sh` 部署 `[deploy] systemd: active`（9001/TCP、9002/UDP），远端 `/opt/tickkart/runtime-data/replays` 已建（755），启动日志 `REPLAY_READY dir=../runtime-data/replays count=0`、`TICKKART_BOOT_OK`，`replay.lua`/`room.lua`/`agent.lua` 哈希与本地一致；公网 `tcp_login.py` → `TCP_LOGIN_OK`，公网 `dod_s5.py` → `DOD_S5_OK id=r1798864380_0001 size=364177 frames=3653 events=35`，远端已存 `r1798864380_0001.tkr`（364177 B）；Windows64 打包与桌面同步见 §2A |
| 5 | Unity 实机：大厅「下载回放」「播放回放」、下载/播放弹窗、回放画面一致、控制条（播放/暂停/拖动/倍速）、左下车辆列表、切车、WASD 自由视角、鼠标转视角、自由左右键回原车、自由点列表切车、退出回大厅自动回房 | **待用户执行** | 自动化部分（EditMode 纯逻辑 25 例）已通过；桌面 `TickKart-win64` 已更新，公网服务端已存回放 `r1798864380_0001` 可供「下载回放」；实机操作/预期/实得表见 §3.3，实得列待用户回填 |
| 6 | 赛道 hash 不匹配/损坏文件被拒绝并提示；超上限裁剪（单元测试用小上限覆盖）最旧被删、最新保留 | 通过（自动化）；界面提示观感待人工 | 三端格式校验：gtest `ParseRejectsMalformed`/`BuildRejectsInvalidInput` + `ReplayFileTests` 覆盖 magic/版本/截断/越界/坏 Footer/长度不符/n 不符/tick 非连续/首末 tick 不符/hz 错；`ReplayFileTests` 含赛道 hash 黄金向量；Lua `test_replay.lua` 覆盖坏文件 `BAD_REPLAY` 不产文件、小上限多局裁剪（实跑日志多条 `REPLAY_PRUNE`）；`dod_s5.py` 未知 id 断言 `REPLAY_NOT_FOUND`；Unity 提示文案与日志 `[TK] REPLAY_REJECT ... reason=track_hash` 由用户实机确认（§3.3、§5） |
| 7 | 文档：`shared/replay_format.md` 入库；roadmap 与设计文档 15Hz 描述同步为 30Hz；验收报告入 `docs/superpowers/reports/` | 通过（本报告待提交） | `shared/replay_format.md` 已入库（`423ff02`）；`e4414f1` 同步 roadmap/设计文档 15Hz→30Hz；roadmap S5-1..S5-5 已标记 `✅ 已完成 — `；spec L4 状态行与 L83/L117 单帧口径已更新；`shared/replay_format.md` L39 Python 格式串（`QQQ`→`QQ`）已修正（2027-01-02，未提交）；本报告位于 `docs/superpowers/reports/2026-12-27-s5-acceptance.md` |

> **大白话**：七条验收标准里，第 1、2、3、4、6、7 条都已经有实跑通过记录（第 4 条本地和公网服务器都跑通了），第 5 条「Unity 里真点一遍看看」只能你自己来。

## 2. 本地检查（实现方，2027-01-02）

| 项 | 命令 | 结果 |
|---|---|---|
| simcore gtest | WSL：`cmake --build simcore/build && ./simcore/build/tests` | **76 tests from 12 test suites ran. (29 ms total) / [ PASSED ] 76 tests.** 新增 `Replay` suite 5 例（`Fnv1a64Golden`、`BuildParseRoundTrip`、`ReadFrameAndEvent`、`ParseRejectsMalformed`、`BuildRejectsInvalidInput`），较 S4 的 71 例 +5。注：`simcore/build` 为 Unix Makefiles 生成器，复用已有构建目录（勿强行 `-G Ninja`） |
| Python 编译检查 | WSL：`python3 -m py_compile tools/smoke/dod_s5.py` | `PY_COMPILE_OK`（生成的 `tools/smoke/__pycache__` 已清理，无未跟踪残留）；另有 import 冒烟：`HEADER_STRUCT.size=38`、`FOOTER_STRUCT.size=16`、FNV 黄金向量、`build_track_blob` 38508 B |
| Unity 编译/Console | unityMCP `refresh_unity`（compile=request, mode=if_dirty, scope=all, wait_for_ready=true）→ `read_console`（errors） | `ready_confirmed=true`（waited 4.5s）；Console errors 0 条 |
| Unity EditMode | unityMCP `run_tests`（EditMode，assembly `TickKart.EditModeTests`，job `d8be3cc68a3841b5ba5a14295ca72920`） | **156/156 passed**（failed 0、skipped 0、durationSeconds 2.27951、resultState Passed、started_unix_ms 1798863526675 / finished_unix_ms 1798863533408）。新增 3 类 24 例：`ReplayFileTests` 7、`ReplayPlaybackTests` 9、`ReplayCameraTests` 8；加既有 132 例 = 156（源码计数 `[Test]` 141 个 + `NetClockTests` 15 组 `[TestCase]` = 156） |
| 工作区/污染检查 | `git status --short --untracked-files=all`（Windows） | 仅 3 类条目：本任务文档修改 `docs/superpowers/plans/2026-12-13-tickkart-s2-s6-roadmap.md`、`docs/superpowers/specs/2026-12-27-tickkart-s5-replay-design.md`，待建报告 `docs/superpowers/reports/2026-12-27-s5-acceptance.md`，以及既有非本任务改动 `TickKart/ProjectSettings/ProjectSettings.asset`（Unity 编辑器自动回写 `organizationId`，未还原、未纳入本任务）；无 `runtime-data/` 未跟踪项、无临时/日志文件。注：WSL 内 `git status` 因行尾差异会显示大量 "M" 噪声，以 Windows git 为准 |

> **大白话**：这里每一项都是 2027-01-02 真正跑出来的结果，不是估的：C++ 测 76 个全过、Python 脚本语法检查过、Unity 没编译错误、Unity 编辑模式下 156 个测试全过（其中 24 个是这次回放新加的），工作区也没多出乱七八糟的临时文件。

### 2A. 2027-01-02 复核重跑、桌面打包与公网部署检查

| 项 | 命令 | 结果 |
|---|---|---|
| simcore gtest 重跑 | WSL：`cmake --build simcore/build && ./simcore/build/tests` | **76 tests from 12 test suites ran. (39 ms total) / [ PASSED ] 76 tests.** |
| Python 编译重跑 | WSL：`python3 -m py_compile tools/smoke/dod_s5.py` | `PY_COMPILE_OK`（`__pycache__` 已清理） |
| 标准 Lua 测试重跑 | WSL：6 个测试循环（`test_replay`…`test_core`，逐个 `timeout 45`） | `REPLAY_TEST_OK`、`ROOM_TEST_OK states=Ready>Countdown>Racing`、`ROOM_ITEMS_TEST_OK events=15 snaps=101`、`ROOM_INPUTS_TEST_OK snaps=108`、`RACE_TEST_OK fields=27 results=4`、`CORE_TEST_OK speed=0.3500 fwd=0.01167 s=0.001878 items=1`（与 §3.1 一致） |
| 本地 `dod_s5.py` 复跑 | WSL 本地服务端 `./skynet/skynet etc/config`（日志 `/tmp/server_s5_20270102.log`）+ `SERVER_LOG=... timeout 300 python3 tools/smoke/dod_s5.py` | **`DOD_S5_OK id=r1798864254_0001 size=340526 frames=3632 events=35`**，退出码 0；服务端日志 `REPLAY_READY dir=../runtime-data/replays count=1`、`REPLAY_SAVE id=r1798864254_0001 size=340526 frames=3632 events=35`、`ROOM_REPLAY_SAVED id=r1798864254_0001 frames=3632 events=35 size=340526`、`ROOM_RACE_FINISH reason=all_finished race_time_ms=121067 coast_s=5 results=16:1,18:2`；落盘 `runtime-data/replays/r1798864254_0001.tkr`（340526 B）；跑完已停服务端、清 `__pycache__` |
| Unity 编译/Console 重跑 | unityMCP `refresh_unity`（compile=request, mode=if_dirty, scope=all, wait_for_ready=true）→ `read_console` | `ready_confirmed=true`（4.6s）；errors 0 条；warnings 2 条（既有 `NetworkRunner.cs(124,22): warning CS0414 _hasSnapshotWorld` + 包内 `Hidden/Core/DebugOccluder` shader 隐式截断警告，非本次代码引入） |
| Unity EditMode 重跑 | unityMCP `run_tests`（EditMode，job `98e6893629b9483699bc39a71051866d`） | **156/156 passed**（failed 0、skipped 0、2.2873872s、started_unix_ms 1798863851855 / finished_unix_ms 1798863858592） |
| Windows64 打包 | unityMCP `manage_build`（action=build, target=windows64, output `runtime-data/build/TickKart.exe`，job `build-bde5c44783`） | **Build Succeeded**：started `2027-01-02T04:24:25Z`、duration 29.98s、completed `2027-01-02T04:24:55Z`、total_size 180.58 MB、errors 0、warnings 2（同上既有 CS0414 + 包内 shader 警告） |
| 桌面客户端同步 | 对比构建目录与桌面 `TickKart-win64`（排除 `TickKart_BurstDebugInformation_DoNotShip` 与桌面保留文件），按哈希复制有差异文件，再用 `runtime-data/make_desktop_zip.py` 重新打 `TickKart-win64.zip` | 更新 8 个文件：`TickKart_Data/{boot.config,globalgamemanagers,globalgamemanagers.assets,level0,resources.assets,sharedassets0.assets}`、`TickKart_Data/Managed/{Assembly-CSharp.dll,TickKart.Runtime.dll}`；逐文件 SHA256 比对 mismatch=0；`shared/tracks/track01.json` 与仓库一致；保留 `玩法说明.txt` 与 `runtime-data/client.json`（桌面连接公网服务端）；`TickKart-win64.zip` 181 entries、raw 189,534,622 B、zip 74,423,963 B |
| 服务端构建/打包 | WSL：`bash server/deploy/build.sh` | 通过：`[build] OK /mnt/e/pro/TickKart/runtime-data/deploy/tickkart-server.tar.gz (4.5M)`（重新链接 `tickkart_core.so`） |
| 公网部署 | WSL：`SKIP_BUILD=1 SSH_KEY=<key> bash server/deploy/deploy.sh <user>@<host>` | `[deploy] systemd: active`；`udp 0.0.0.0:9002`、`tcp 0.0.0.0:9001` 由新 `skynet` 进程监听；`[deploy] OK`；远端 `/opt/tickkart/runtime-data/replays` 存在（`drwxr-xr-x`）、`service/replay.lua`、`service/rules/replay.lua`、`test/test_replay.lua` 已更新，`replay.lua`/`room.lua`/`agent.lua` SHA256 前 16 位与本地一致（`1d8cbec098924863`/`ba13b081015de6fb`/`6cfc4d2f9fb65c57`）；启动日志 `TICKKART_BOOT_OK`、`ROOM_MGR_READY`、`REPLAY_READY dir=../runtime-data/replays count=0`、`UDP_RT_LISTEN 9002`、`GATE_LISTEN 9001`；公网 `tcp_login.py` → `TCP_LOGIN_OK`（`session`、`udp_port=9002`） |
| 公网 `dod_s5.py` | WSL：`TCP_HOST=<公网IP> UDP_HOST=<公网IP> timeout 300 python3 tools/smoke/dod_s5.py` | **`DOD_S5_OK id=r1798864380_0001 size=364177 frames=3653 events=35`**，退出码 0；远端日志 `REPLAY_SAVE id=r1798864380_0001 size=364177 frames=3653 events=35`、`ROOM_REPLAY_SAVED id=r1798864380_0001 frames=3653 events=35 size=364177`、`ROOM_RACE_FINISH reason=all_finished race_time_ms=121767 coast_s=5 results=18:1,32:2`；远端 `/opt/tickkart/runtime-data/replays/r1798864380_0001.tkr`（364177 B）已存，可供桌面客户端「下载回放」 |
| Unity 编译/EditMode（光标/准星/提示改动后） | unityMCP `refresh_unity` → `read_console` → `run_tests`（EditMode，job `3a83d5530ba64bce9f5b7110280337d0`） | `ready_confirmed=true`（10.2s）、errors 0；**156/156 passed**（failed 0、skipped 0、2.2816431s、started_unix_ms 1798865278466 / finished_unix_ms 1798865282915） |
| Windows64 打包（二次）与桌面同步 | unityMCP `manage_build`（job `build-1862e809e8`）；按哈希复制差异文件到桌面 `TickKart-win64`；更新 `玩法说明.txt`（鼠标/回放说明）；`runtime-data/make_desktop_zip.py` 重打 zip | **Build Succeeded**：started `2027-01-02T04:48:05Z`、duration 11.70s、completed `2027-01-02T04:48:17Z`、180.58 MB、errors 0、warnings 1；同步 3 个文件（`TickKart_Data/boot.config`、`TickKart_Data/Managed/{Assembly-CSharp.dll,TickKart.Runtime.dll}`），全量比对 mismatch=0；`shared/tracks/track01.json` 一致；`TickKart-win64.zip` 182 entries、raw 189,901,337 B、zip 74,551,629 B |
| Unity 编译/EditMode（回放光标+完赛车改动后） | unityMCP `refresh_unity` → `read_console` → `run_tests`（EditMode，job `5bb2274a98ba4a6eb37148596a95c500`） | `ready_confirmed=true`（8.5s）、errors 0；**157/157 passed**（failed 0、skipped 0、2.2776508s、started_unix_ms 1798867236349 / finished_unix_ms 1798867243127）；新增 `ReplayCameraTests.FinishedAwareFollowHelpersSkipAndAutoSwitch` 1 例 |
| Windows64 打包（三次）与桌面同步 | unityMCP `manage_build`（job `build-9afe51c280`）；按哈希复制差异文件到桌面 `TickKart-win64`；更新 `玩法说明.txt`（回放跟车鼠标可见/完赛车不可切）；`runtime-data/make_desktop_zip.py` 重打 zip | **Build Succeeded**：started `2027-01-02T05:21:12Z`、duration 12.02s、completed `2027-01-02T05:21:24Z`、180.58 MB、errors 0、warnings 1；同步 3 个文件（`TickKart_Data/boot.config`、`TickKart_Data/Managed/{Assembly-CSharp.dll,TickKart.Runtime.dll}`），VS_COUNT=179 mismatch=0；`shared/tracks/track01.json` 一致；`TickKart-win64.zip` 183 entries、raw 190,605,964 B、zip 74,758,583 B（含桌面运行时已下载的回放文件） |

## 3. 运行期验收证据

> 说明：§3.1 与 §3.2 为 2026-12-30 首跑（Lua）/ 2026-12-30 实跑（`dod_s5.py`）与 2027-01-02 Lua 复跑实得，由实现方在用户授权下（用户回复「你跑吧」「你来运行」）于 WSL 本地 skynet 服务端执行；服务端为仓库 `server/` 下 `./skynet/skynet etc/config`，回放目录解析为仓库 `runtime-data/replays/`。§3.3 Unity 实机由用户执行，当前实得列均为「待用户执行」。

### 3.1 标准 Lua 测试（skynet 测试服务）

实得命令（WSL，仓库根；逐个跑 `sed 's/^start = .*/start = "<test>"/' server/etc/config > /tmp/config.<test>` 后 `cd server && timeout 45 ./skynet/skynet /tmp/config.<test>`，原始日志 `/tmp/s5_<test>.log`；`test_replay` 建议 timeout 60）：

| 测试 | 状态 | 实得输出 |
|---|---|---|
| `test_replay` | 通过 | `REPLAY_TEST_OK`（日志另含 `REPLAY_SAVE id=r1798863241_0008 size=2795 frames=20 events=0 room=k1 track=track01 players=A,B,C,D`、多条 `REPLAY_PRUNE ...`、`REPLAY_SAVE id=r1798863246_0009 size=4485 frames=32 events=4 room=replay_rec_test track=track01 players=A,B,C,小四`、`ROOM_REPLAY_SAVED id=r1798863246_0009 frames=32 events=4 size=4485`；覆盖纯格式往返/损坏拒绝、`replay` 服务存/列/分块/裁剪/启动扫描/坏文件与残余 `.tmp` fixture、`room` 录制集成与 `race_end.replay_id`、中途离场不落盘） |
| `test_room` | 通过 | `ROOM_TEST_OK states=Ready>Countdown>Racing` |
| `test_room_items` | 通过 | `ROOM_ITEMS_TEST_OK events=15 snaps=101` |
| `test_room_inputs` | 通过 | `ROOM_INPUTS_TEST_OK snaps=108` |
| `test_race` | 通过 | `RACE_TEST_OK fields=27 results=4` |
| `test_core` | 通过 | `CORE_TEST_OK speed=0.3500 fwd=0.01167 s=0.001878 items=1` |

注：`test_*` Lua 测试打印 OK marker 后 skynet 不自行退出，`timeout` 返回 rc=124 属既有现象（S1–S4 相同），以 marker 判定通过。

### 3.2 `dod_s5.py` 端到端 smoke（WSL 本地服务端，实现方代跑）

- 服务端启动日志实得：`REPLAY_READY dir=../runtime-data/replays count=0`、`UDP_RT_LISTEN 9002`、`GATE_LISTEN 9001`。
- 脚本执行：`SERVER_LOG=/tmp/server_s5.log timeout 300 python3 tools/smoke/dod_s5.py`（脚本起 2 名 autopilot 同房跑完 1 局 2 圈 → 取 `race_end.replay_id` → `replay_list` 断言字段 → `replay_download` 逐块校验 `seq/eof/base64/块长/无多发` → 重组逐字节校验头/名册/FNV 黄金向量/赛道 hash/Footer/帧区/事件区/列表交叉核对 → 未知 id 断言 `REPLAY_NOT_FOUND` → 核对服务端日志 `ROOM_REPLAY_SAVED id=<rid>`）。
- 实得输出：**`DOD_S5_OK id=r1798642896_0001 size=367223 frames=3905 events=38`**。
- 服务端日志摘要：`REPLAY_SAVE id=r1798642896_0001 size=367223 frames=3905 events=38 room=s5_1798642763 track=track01 players=s5_562_1798642763_0,s5_562_1798642763_1`、`ROOM_REPLAY_SAVED id=r1798642896_0001 frames=3905 events=38 size=367223`、`ROOM_RACE_FINISH reason=all_finished race_time_ms=130167 coast_s=5 results=34:1,32:2`、`ROOM_COAST_START s5_1798642763 coast_s=5 ticks=150`。
- 落盘：`runtime-data/replays/r1798642896_0001.tkr` 367223 B；分块数 `ceil(367223/32768)=12`，末块 6775 B（符合同步校验）。跑完已停服务端、清 `tools/smoke/__pycache__`。
- 说明：计划写「单人 autopilot 跑 2 圈」，实测服务端 `room.lua all_ready()` 要求房内 `#members >= 2`，首次运行超时失败后脚本改为 2 名 autopilot 同房（偏差见 §4 ⑥）；未改服务端规则/格式。
- 2027-01-02 本地复跑：`DOD_S5_OK id=r1798864254_0001 size=340526 frames=3632 events=35`（退出码 0，日志 `/tmp/server_s5_20270102.log`；服务端日志 `REPLAY_READY dir=../runtime-data/replays count=1`、`REPLAY_SAVE`、`ROOM_REPLAY_SAVED id=r1798864254_0001 frames=3632 events=35 size=340526`、`ROOM_RACE_FINISH reason=all_finished race_time_ms=121067 coast_s=5 results=16:1,18:2`；落盘 `runtime-data/replays/r1798864254_0001.tkr` 340526 B）。
- 2027-01-02 公网服务端实跑（部署后）：`DOD_S5_OK id=r1798864380_0001 size=364177 frames=3653 events=35`（退出码 0；远端日志见 §2A；远端落盘 `/opt/tickkart/runtime-data/replays/r1798864380_0001.tkr` 364177 B）。

### 3.3 Unity 实机回放验收表（用户执行，实得待回填）

> 运行 `SampleScene`（默认直接进房，本地或已部署服务端均可）；公网服务端已部署且已存有 `r1798864380_0001`（364177 B），桌面 `TickKart-win64` 的 `runtime-data/client.json` 指向公网服务端，可先在「下载回放」里下载该局，再在「播放回放」里播放；本地仓库 `runtime-data/replays/` 另有 `r1798642896_0001.tkr`、`r1798864254_0001.tkr`。

| # | 操作 | 预期 | 实得 |
|---|---|---|---|
| 1 | 大厅（默认直接进房）看准备按钮下方；比赛中看按钮 | 准备按钮下方有「下载回放」「播放回放」；比赛中（`_raceActive`）两按钮禁用 | 待用户执行 |
| 2 | 点「下载回放」：看服务端列表、点未下载行、看进度、看刷新/关闭、制造失败后重试 | 弹出服务端列表（时间/房间/赛道/玩家/时长/大小）；点未下载行 → 下载中 x% → 「已下载」；「刷新」「关闭」可用；失败行显示原因可重试；错误提示为中文且不影响进房 | 待用户执行 |
| 3 | 点「播放回放」看本地列表；放入损坏 `.tkr` 后刷新 | 列出本地 `*.tkr`（时间倒序，含已下载项）；损坏文件红字不可点；点合法行进入回放 | 待用户执行 |
| 4 | 回放画面观感与实时对比 | 车辆位置、道具箱/导弹/香蕉、HUD（圈数/名次/速度/道具）、小地图与实时一致；按当前回放时刻已完赛的车 3D 不再显示（与实时一致），未完赛车正常显示；拖动进度条回退到完赛前完赛车重新出现 | 待用户执行 |
| 5 | 回放控制条：播放/暂停、拖动 Slider、看时间、点倍速、点退出 | 跟车时鼠标直接可见，可直接点按钮；自由视角隐藏鼠标时按 `·` 临时显示鼠标后可点按钮；可播放/暂停；拖动中时间不被覆盖、松手定位正确；显示 `mm:ss / mm:ss`；倍速 x1/x2/x4 循环；退出回放按钮有效 | 待用户执行 |
| 6 | 看左下角车辆列表 | 每行「名次 昵称 道具名（加速/追踪导弹/香蕉，无道具 —）」；不显示动物/颜色；按名次升序；当前聚焦车高亮；当前回放时刻已完赛的车保留行但灰显不可点 | 待用户执行 |
| 7 | 切车：跟车时直接点列表未完赛车行 / 点已完赛车行；跟车模式左键/右键；观察某车完赛瞬间 | 点未完赛车行切到该车；点已完赛车行无反应；跟车左键上一辆、右键下一辆（循环跳过当前已完赛车；全部完赛保持原车）；正在跟的车完赛时自动切到名次最靠前的未完赛车（日志 `[TK] REPLAY_FOLLOW_AUTO from=.. to=.. reason=finished`）；拖动进度条跨过完赛时刻同步灰显/消失 | 待用户执行 |
| 8 | 自由视角：按 W/A/S/D 进入；W/S/A/D、空格、左 Shift；鼠标移动；看鼠标与准星 | 跟车鼠标可见；按 WASD 进自由后鼠标锁中心并隐藏（FPS 式）、自由视角画面中心出现十字准星；从当前镜头无缝接管；W/S 沿视线（仰视按 W 上飞）、A/D 水平平移、空格上升、左 Shift 下降、Y 不低于 0.5、速度 20m/s；鼠标直接转视角（灵敏度 0.12°/px、俯仰 ±85°）；按 `·` 临时显示鼠标时自由视角暂停转视角；提示行：跟车「左键 上一辆 · 右键 下一辆 · 按 WASD 进入自由视角 · 点击列表切车 · 灰显为已完赛车」、自由「按 W 朝视角方向移动 · S 后退 · A/D 平移 · 空格 上升 · 左 Shift 下降 … · 按 · 显示鼠标」 | 待用户执行 |
| 9 | 自由视角下左键、右键；按 `·` 呼出鼠标后点列表；指针在列表/控制条上移动与点击 | 左键或右键都回到进入自由前那辆车（若该车已完赛则自动切到名次最靠前的未完赛车，`reason=exit_free`）；自由中呼出鼠标点列表切到点中的未完赛车（已完赛车灰显不可点且不退出自由）；指针在列表/控制条上时不转视角且该次点击不触发切车/退出 | 待用户执行 |
| 10 | 按 `·` 呼出鼠标后点「退出回放」 | 回大厅并自动重新进房（鼠标恢复可见）；若房间已开赛/满员按现有错误提示 | 待用户执行 |
| 11 | 放损坏 `.tkr` 或改赛道数据/换赛道后点播 | 提示「回放文件损坏：…」/「赛道不匹配，无法播放」；日志 `[TK] REPLAY_REJECT ... reason=track_hash` | 待用户执行 |
| 12 | 实时比赛：开赛后看鼠标；按 `·`；本机完赛；下一局开赛；大厅/倒计时 | 开赛后鼠标锁屏幕中心并隐藏；按 `·` 切换显示/隐藏（日志 `[TK] cursor toggle show=1/0 mode=race`）；本机完赛弹窗出现自动显示鼠标可点「观战/继续」；下一局开赛自动隐藏；大厅/倒计时鼠标可见 | 待用户执行 |

> 用户跑完后把实得/日志摘要/问题反馈给实现方，回填本表与 §1 DoD 第 5 条；若发现缺陷按 systematic-debugging 定位修复后复验。

## 4. 实施偏差与已知限制

- ① **单帧长度口径（spec §2.1/§2.4）**：payload 精确长度 `9 + 31*n + 14*nm + 10*nb`（4 车无实体 133 B、最大 325 B）；含 2B 长度前缀的整帧为 135 B / 327 B。spec L83/L117 已写清「payload vs 整帧」口径，容量估算（180 s 的 4 车局 5400 帧约 0.71–1.77 MB；240 s 上限局约 0.95–2.34 MB，按整帧字节与 1 MB=10^6 B）保持不变。
- ② **`ReplayFile.TrackHash(byte[])` 与同名字段冲突（CS0102）**：Task 4 实现时改名为 `ComputeTrackHash(byte[])`；C# 与校验脚本使用等价 FNV-1a 64（黄金向量三端一致）。
- ③ **`replay` 服务注册名全局唯一**：同名二次 `skynet.register` 触发断言，`test_replay.lua` 单进程只启动 1 个 `replay` 实例；启动扫描/坏文件/残余 `.tmp` 用起服务前铺好 fixture 覆盖（未按 spec §6.2 字面再起第二实例）。
- ④ **退出回放恢复大厅用 `_roomState = ""`**（与现有离线默认空串一致，等价 spec 文本 `"None"`）。
- ⑤ **FNV-1a 64 黄金向量笔误修正**：spec §2.3 原黄金向量为笔误，已按标准算法（offset basis `0xcbf29ce484222325`、prime `0x100000001b3`）修正为 `"123456789"` → `0x06d5573923c6cdfc`（Task 1 实测；算法与常量未变，spec §2.3/计划/`shared/replay_format.md`/测试已同步）。
- ⑥ **其它实施偏差（据实补充）**：
  - **Task 4 `TickHz` 命名冲突**：计划常量 `TickHz = 30` 与实例字段 `int TickHz` 同名（CS0102）→ 保留实例字段，固定合法值用私有 `ExpectedTickHz`。
  - **Task 6 相机测试欧拉符号笔误**：计划测试文本 `Euler(-30,45,0)*forward` 反解 `FreePitch≈30` 为笔误；Unity 实测 `Euler(pitch,yaw,0)*forward` 的 y 分量 = `-sin(pitch)`，`ReplayCameraTests` 按 `FreePitch≈-30` 且还原夹角 < 0.01° 断言。
  - **Task 8 `File.Move` 三参重载**：计划 `File.Move(tmp, target, true)` 在 Unity 6（.NET Standard 2.1）无三参重载报 CS1501 → 改为 `File.Copy(tmp, target, true); File.Delete(tmp);` 等价覆盖（带注释）。
  - **Task 10 `dod_s5.py` 单人与服务端规则冲突**：计划写「单人 autopilot 跑 2 圈」，服务端 `room.lua all_ready()` 要求 `#members >= 2`（首次运行 `TimeoutError: s5_...: no race_start; pending=['room_state']`，服务端日志显示单人离线后状态回到 Ready）→ 脚本改 2 名 autopilot 同房（名字 `s5_<pid>_<stamp>_0/_1`、lane 按 slot ±1.5 分道），断言适配多人（`n_karts == len(player_names)`、roster 匹配、players 长度/成员），未改服务端规则/格式。
  - **Task 10 `HEADER_STRUCT` 计划格式串笔误**：计划 `<4sHHBBBBIQQQHHH>` 多一个 `Q`（46 B）与断言 `.size == 38` 及字段表（`track_hash`/`seed` 各 8 B，共 38 B）矛盾 → 脚本用 `<4sHHBBBBIQQHHH>`（38 B，`assert HEADER_STRUCT.size == 38` 通过）。`shared/replay_format.md` L39「Python 等价」同笔误已按用户确认修正为 `\<4sHHBBBBIQQHHH\>`（38 B）。
  - **运行期自动化由实现方代跑**：Task 3 Lua 测试（用户「你跑吧」）、Task 10 `dod_s5.py`（用户「你来运行」）均在用户授权下由实现方在 WSL 本地执行，已如实标注于 §3.1/§3.2。
  - **2027-01-02 实机反馈补充（光标/准星/提示）**：用户要求游戏期间隐藏鼠标（FPS 式锁中心）、自由视角中心准星、回放提示更明确，并确认方案：实时比赛开赛后 `Locked` + 隐藏、本机完赛弹窗自动显示、按 `·`（`Keyboard.current.backquoteKey`）切换显示/隐藏；回放跟车与自由视角均默认 `Locked` + 隐藏、自由视角中心显示准星、按 `·` 切换显示鼠标（显示鼠标时自由视角暂停鼠标转视角）。实现：`NetworkRunner` 新增 `_cursorShownInGame/_replayCursorShown` 与 `UpdateGameplayCursor()`（`OnRaceStart`/`ClearRaceState` 复位、`OnFinishMsg` 自动显示；`UpdateReplay` 统一设置光标、`TryEnterReplay`/`ExitReplay` 复位）；`ReplayPanel` 自由视角中心绘制十字准星并更新提示（跟车「按 WASD 进入自由视角…」、自由「按 W 朝视角方向移动 · S 后退 · A/D 平移 · 空格 上升 · 左 Shift 下降 …」）；spec §1.1/§5.1/§9 与 README 同步。
  - **2027-01-02 再次实机反馈补充（回放跟车鼠标/完赛车视角）**：用户经 AskUserQuestion 确认：① 回放跟车改为鼠标始终可见（`None` + 可见，直接操作控制条/车辆列表），自由视角保持默认 `Locked` + 隐藏 + 中心准星、按 `·` 临时呼出鼠标（显示鼠标时不转视角），退回跟车/退出回放恢复可见；② 按当前回放时刻判断完赛车（`flags bit3(0x08)` 或 `LapsDone >= TotalLaps`）：已完赛车与实时一致 3D 不再显示（`SetActive(false)`）、小地图不画，车辆列表保留行但灰显不可点（完赛标记留给 S6），左右键循环与点列表跳过它；正在跟的车完赛时自动切到名次最靠前的未完赛车，自由视角回原车若已完赛同样改切未完赛车；拖动进度条回退到完赛前会重新显示。实现：`ReplayCameraController` 新增 `StepFollowSkipping/TrySelectSlot/EnsureFollowUnfinished`（+EditMode 测试 1 例 → 157/157）；`NetworkRunner` 新增 `_replayFinished/_replayRanks` 每帧填充、`REPLAY_FOLLOW_AUTO` 自动切换日志、渲染/小地图跳过完赛车、跟车光标常显/自由光标逻辑；`UiModels.ReplayCarRow.Finished` + `ReplayPanel` 灰显不可点与提示更新；spec §1.1/§5.1/§9 与 README、桌面 `玩法说明.txt` 同步；三次打包同步桌面（§2A）。

## 5. 待人工补验项

自动化无法覆盖的体验/观感项，待用户实机确认（操作见 §3.3）：

| 项目 | 操作 | 预期 |
|---|---|---|
| 按钮禁用/悬停观感 | 大厅与比赛中看「下载回放」「播放回放」 | 未在比赛/回放中可用；比赛中置灰禁用；悬停观感正常 |
| 暂停时道具动画是否停滞 | 回放中暂停在道具箱旋转/导弹飞行/香蕉旁 | 车辆与道具画面定格，再按播放继续 |
| 自由视角手感 | 自由视角下 WASD/空格/Shift 移动、鼠标转视角 | 速度 20 m/s、鼠标灵敏度 0.12°/px 不飘不钝；俯仰到 ±85° 限幅自然；Y 不低于 0.5 不钻地；仰视按 W 向上飞符合直觉 |
| 光标锁定/准星手感 | 开赛/进入回放看鼠标隐藏与锁中心；按 `·` 切换；自由视角中心准星与转视角；回放跟车直接点控制条/列表 | 实时比赛开赛后隐藏锁中心、完赛弹窗自动显示；回放跟车鼠标常显可直接点；进自由后鼠标隐藏+中心准星清晰、按 `·` 显示鼠标时不转视角；`·` 切换及时；鼠标不飘不闪 |
| 完赛车切换/灰显观感 | 回放播放到某车完赛瞬间、拖动进度条前后、自由视角回原车已完赛 | 完赛车 3D 消失、列表行灰显不可点、左右键跳过；跟车目标完赛自动切到未完赛车；回退进度条后完赛车重新出现；灰显行易区分 |
| HUD/小地图/列表视觉对齐 | 回放画面左下车辆列表、控制条、HUD、小地图 | 文本不重叠、无遮挡、不同分辨率下位置合理；列表高亮清晰；时间格式 `mm:ss / mm:ss` |
| 拒绝提示/下载失败重试观感 | 损坏 `.tkr`、改赛道、断网/失败重试 | 提示文案中文清晰不遮挡；失败行原因可读、重试可恢复；错误不污染进房流程 |

## 6. 新增/修改文件汇总（S5，`e4414f1^..a49fddb`）

`git diff --stat e4414f1^..a49fddb`：38 files changed, 8077 insertions(+), 24 deletions(-)。

| 范围 | 文件 | 说明 |
|---|---|---|
| 文档/spec | `docs/superpowers/specs/2026-12-27-tickkart-s5-replay-design.md`、`docs/superpowers/plans/2026-12-27-tickkart-s5.md`、`shared/replay_format.md` | S5 设计、计划、回放格式 v1 规范（182 行） |
| C++ 参考实现 | `simcore/include/simcore/replay.h`、`simcore/src/replay.cpp`、`simcore/tests/test_replay.cpp`、`simcore/CMakeLists.txt` | build/parse/赛道 hash/FNV-1a 64 + 5 例测试 |
| 服务端 | `server/service/rules/replay.lua`、`server/service/replay.lua`、`server/service/room.lua`（+66）、`server/service/agent.lua`（+46）、`server/service/config.lua`（+4）、`server/service/main.lua`（+1）、`server/deploy/deploy.sh`（+2）、`server/test/test_replay.lua`（772 行） | 格式模块、回放存储/列表/分块/裁剪服务、room 录制钩子与 `race_end.replay_id`、`replay_list`/`replay_download`、配置与启动、远端目录创建 |
| 客户端回放模块 | `TickKart/Assets/Scripts/Replay/{ReplayFile,ReplayPlayback,ReplayCameraController,ReplayDialog,ReplayPanel}.cs`（+ `.meta`、`Replay.meta`） | 文件解析校验（362）、播放时间轴（163）、跟车/自由相机（147）、回放弹窗（237）、控制条与车辆列表（225） |
| 客户端接线 | `TickKart/Assets/Scripts/Game/{NetworkRunner,LobbyPanel,UiModels}.cs` | 下载流程、进出回放、Update/Sync 守卫、大厅两按钮、UI 模型（NetworkRunner 两任务共 +944/-…） |
| 客户端测试 | `TickKart/Assets/Tests/EditMode/{ReplayFileTests,ReplayPlaybackTests,ReplayCameraTests}.cs`（+ `.meta`） | 7 / 9 / 8 例，共 24 例 |
| 验收脚本/文档 | `tools/smoke/dod_s5.py`（366 行）、`docs/superpowers/plans/2026-12-13-tickkart-s2-s6-roadmap.md`、`docs/superpowers/specs/2026-12-13-tickkart-server-design.md` | 端到端 smoke；roadmap S5 勾选与 30Hz/验收口径同步；设计文档 15Hz→30Hz |

> **大白话**：这次一共动了 38 个文件、加了 8077 行、删了 24 行，主要是：一份回放文件格式说明、C++/Lua/C# 三份「读/写/校验录像文件」的代码、服务器自动录像和下载接口、Unity 里的播放器/镜头/界面、24 个单元测试和一个自动验收脚本。

## 7. 复现命令与日志索引

```bash
# 本地检查（WSL，仓库根）
cmake --build simcore/build && ./simcore/build/tests                  # 76/76 PASS（12 suites；Replay 5 例）
python3 -m py_compile tools/smoke/dod_s5.py                            # PY_COMPILE_OK（跑完清 __pycache__）

# 标准 Lua 测试（WSL，仓库根；test_replay 建议 timeout 60）
for t in test_replay test_room test_room_items test_room_inputs test_race test_core; do
  sed 's/^start = .*/start = "'"$t"'"/' server/etc/config > /tmp/config.$t
  (cd server && timeout 60 ./skynet/skynet /tmp/config.$t 2>&1 | tee /tmp/s5_$t.log | grep -aE '_OK|FAIL')
done
# 期望：REPLAY_TEST_OK / ROOM_TEST_OK ... / ROOM_ITEMS_TEST_OK ... / ROOM_INPUTS_TEST_OK ... / RACE_TEST_OK ... / CORE_TEST_OK ...

# dod_s5.py（WSL；终端 A 起本地服务端，终端 B 跑脚本）
cd server && ./skynet/skynet etc/config 2>&1 | tee /tmp/server_s5.log
SERVER_LOG=/tmp/server_s5.log timeout 300 python3 tools/smoke/dod_s5.py
# 期望：DOD_S5_OK id=r... size=... frames=... events=...；落盘 runtime-data/replays/<id>.tkr

# 服务端打包/部署（WSL；地址/凭据脱敏）
bash server/deploy/build.sh
SKIP_BUILD=1 SSH_KEY=~/.ssh/<key> bash server/deploy/deploy.sh <user>@<host>
# 公网 dod_s5（连已部署服务端）
env TCP_HOST=<公网IP> UDP_HOST=<公网IP> timeout 300 python3 tools/smoke/dod_s5.py

# Unity：EditMode 全量 TickKart.EditModeTests（157 例）；实机运行 SampleScene 按 §3.3 逐项验收
```

**日志索引**：本地检查（§2/§2A）为 2027-01-02 在 WSL / Windows / Unity MCP 直接复跑的实得结果；Lua 测试日志位于 WSL `/tmp/s5_<test>.log`（2027-01-02 复跑；2026-12-30 首跑同结果）；本地 `dod_s5.py` 实跑日志位于 WSL `/tmp/server_s5.log`、`/tmp/server_s5_20270102.log` 与仓库 `runtime-data/replays/{r1798642896_0001,r1798864254_0001}.tkr`（`runtime-data/` 不入库）；公网 `dod_s5.py` 实跑日志位于远端 `journalctl -u tickkart.service` 与 `/opt/tickkart/runtime-data/replays/r1798864380_0001.tkr`；实机验收后建议把日志摘要贴到 §3.3 对应行。

## 8. 备注

- S5 提交链（Task 1–10，HEAD `a49fddb`，与 `origin/master` 同步）：`e4414f1` docs(s5) spec/plan + roadmap/design 15Hz→30Hz → `423ff02` shared/replay_format.md + simcore C++ 参考编解码 → `0bea067` Lua 格式模块 + replay 存储服务 + 配置/deploy → `c3b0449` room 录制钩子 + race_end.replay_id + agent 回放下载 → `69ce02d` ReplayFile.cs + 测试 → `17904a1` ReplayPlayback.cs + 测试 → `1be0744` ReplayCameraController.cs + 测试 → `fb4525f` UI 模型/大厅按钮/ReplayDialog/ReplayPanel → `dabd146` 下载流程与弹窗接线 → `a17def9` 回放播放接线（控制条/车辆列表/自由视角/自动回房）→ `a49fddb` dod_s5.py。
- 本任务（Task 11）尚未提交的文档修改：`docs/superpowers/plans/2026-12-13-tickkart-s2-s6-roadmap.md`（S5-1..S5-5 行首 `✅ 已完成 — `）、`docs/superpowers/specs/2026-12-27-tickkart-s5-replay-design.md`（L4 状态行、L83/L117 单帧长度口径、§1.1/§5.1/§9 光标与完赛车补充）、`shared/replay_format.md`（L39 Python 格式串 `QQQ`→`QQ`，用户确认修正）、`README.md`（手动操作补光标/回放/完赛车说明）、新增 `docs/superpowers/reports/2026-12-27-s5-acceptance.md`（本报告）；2027-01-02 二次/三次补充代码改动 `TickKart/Assets/Scripts/Game/NetworkRunner.cs`（`UpdateGameplayCursor`、`_cursorShownInGame/_replayCursorShown`、回放光标逻辑、`_replayFinished/_replayRanks`、完赛跳过与自动切车、渲染/小地图隐藏完赛车）、`TickKart/Assets/Scripts/Replay/ReplayPanel.cs`（自由视角中心准星、提示文案、完赛车灰显不可点）、`TickKart/Assets/Scripts/Replay/ReplayCameraController.cs`（`StepFollowSkipping/TrySelectSlot/EnsureFollowUnfinished`）、`TickKart/Assets/Scripts/Game/UiModels.cs`（`ReplayCarRow.Finished`）、`TickKart/Assets/Tests/EditMode/ReplayCameraTests.cs`（+1 例）亦尚未提交；已入库的 S5 spec/plan 与本报告不加入 `.gitignore`。
- 2027-01-02：重跑全部自动化（§2A）、Windows64 打包并同步桌面 `TickKart-win64` 与 `TickKart-win64.zip`、`build.sh` + `deploy.sh` 部署公网服务端并实跑公网 `dod_s5.py`（§2A）；同日后因实机反馈追加光标/准星/提示改动，Unity 编译 0 error / EditMode 156/156，二次打包（job `build-1862e809e8`）并同步桌面 3 个文件与 `玩法说明.txt`、重打 zip（§2A）；再次实机反馈追加回放跟车鼠标常显与完赛车不可切/隐藏改动，Unity 编译 0 error / EditMode 157/157，三次打包（job `build-9afe51c280`）并同步桌面 3 个文件与 `玩法说明.txt`、重打 zip（§2A）；服务端无改动无需重新部署；桌面/服务端已换新，等待用户实机验收回填 §3.3。
- 工作区另有既有非本任务改动 `TickKart/ProjectSettings/ProjectSettings.asset`（`organizationId` 被 Unity 编辑器自动回写，1 行，见 §2），未纳入本任务，是否保留/提交由用户决定。
- 建议提交信息：`docs: add s5 replay acceptance report and mark roadmap done`（不自动 commit/push，等用户确认；Unity 实机验收回填后再提交或一并提交由用户决定）。
- 脱敏：本报告不写入真实公网 IP、SSH 凭据、主机名、本机用户名、内网 IP 或本机绝对路径（命令与日志摘要仅使用仓库约定路径、`127.0.0.1`/占位符或 WSL `/tmp/`）。
