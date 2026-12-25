# TickKart S4 客户端预测与校正验收报告

- 日期：2026-12-25
- 对照：`docs/superpowers/specs/2026-12-22-tickkart-s4-prediction-design.md` §9（S4 DoD 八条）、`docs/superpowers/plans/2026-12-22-tickkart-s4-prediction.md` Task 1–10
- 结论：**代码实现、本地检查与自动化运行期验收全部通过**：标准 Lua 测试 8/8、bot 单局/多局（`--rounds 1/2`）、`dod_s2.py all`（含 `results_show` 时机断言）、`dod_s3.py`（含最后完赛者 `finish_action{continue}` 提前广播断言）、Unity 编译 0 error / EditMode 107/107、Windows64 打包（`build-69e157532b`）、打包客户端 CLI 自动冒烟（`lead=2`、`results_show`/`finish_continue` 流程）、10 分钟场景 A/B（DoD6，见 §3.5）、公网服务端部署与桌面客户端更新（§3.6）；F1 面板观感与实机手感保留为用户人工复验（可选）。另记录一项任务范围外缺口：`tools/bot/loadtest.cpp` 未适配 v4 输入 tick 对齐（见 §4/§6.2）。
- 原始日志：本地检查与运行期自动化验收均为 2026-12-25 在 WSL / Windows / Unity MCP 直接执行实得；原始日志位于 `runtime-data/logs/`（如 `s4_s4B2_client.log`、`s4_A2_client.log`、`s4_smoke3_client.log`、`server_s4_2.log`；`runtime-data/` 不入库），摘要见 §3 / §7。

## 1. 结论汇总

| # | DoD 条目（spec §9） | 状态 | 关键证据 |
|---|---|---|---|
| 1 | S4-1 客户端 tick 时钟对齐 | 通过（本地 + 运行期自动化） | `NetClockTests`（floor 最低 2 帧公式 15 组边界、升立即/降 1s 防抖、60s 漂移窗口）等 EditMode 107/107；`test_room_inputs.lua` 通过（`ROOM_INPUTS_TEST_OK snaps=108`）；10 分钟场景 A `[TK_DONE] drift=-0.54` / B `+0.20`（|drift|<1），race2–4 稳态（t>15s）|drift| 最大 A 0.42 / B 0.98（仅首局前 ~60s 校准瞬态 A 9.76 / B 2.87，与旧版同量级）；`PRED_RESYNC` 仅首局 tick=2/3/4/6（§3.5） |
| 2 | S4-2 本地预测 | 通过（本地 + 运行期自动化；实机手感留人工） | `PredictorTests` 确定性/量化/推进/环回绕/显示插值/偏置平滑通过；`NetworkRunner.UpdateInput` 每渲染帧按 `EstServerTick+_effLead` 最多 4 步 `Predictor.Advance`（Predict）/`AdvanceIdle`（Follow）+ 5 帧发送环；`SelfView` 驱动本机渲染/HUD/小地图/相机/autopilot；`PRED_INIT`/`mode=PRED` 由 CLI 冒烟与 10 分钟场景确认（A `lead=3` 为主 516s、B `lead=2` 537s；`replays` A 15498 / B 15531 帧），手动驾驶手感留人工复验（§3.4） |
| 3 | S4-3 服务器校正 | 通过（本地 + 运行期自动化） | `PredictorTests` 回滚重放/Resync/`SetTuning`/Follow 通过；`test_room_inputs.lua` 通过；`dod_s2.py all`/`dod_s3.py` 通过（§3.3）；10 分钟 A `hardCorr=3`（race3 tick=161 corr=0.685m、race3 tick=1965 corr=0.679m、race4 tick=1030 corr=0.516m）、B `hardCorr=0`；`maxCorr` A 0.69m / B 0.27m、`lastCorr` 均 0.00m（§3.5） |
| 4 | S4-4 平滑校正 | 通过（本地 + 运行期自动化；实机手感留人工） | `PredictorTests` 阈值/偏移衰减/Handoff 断言通过；误差 <0.001m 无校正、<0.5m `VisOff`/`FollowOff` 平滑吸收、≥0.5m 瞬移并计入 `hardCorr`；10 分钟 `hardPerMin<5`：A `[TK_DONE] hardPerMin=0.00`（race3 t=6..12 单次硬校正短时折算 9.99→5.00，t>15s 最大 3.75、≥5 为 0 秒，旧版 A t>15s 最大 6.32、27 秒 ≥5），B 全程 0；`winSelf>1.0m` 各仅 2 秒且均来自 Follow 交接 snap/开局帧（非硬校正）；实机手感留人工复验 |
| 5 | S4-5 网络调试面板 | 通过（本地 + 运行期自动化；F1 观感留人工） | `NetStatsPanel`/`NetStatsModel` + F1 开关接线，位置移至圈数/名次 HUD 下方（y=152）；`LogStatus` 每秒行与 `[TK_DONE]` 字段完整；CLI 冒烟与 10 分钟 A（RTT min/avg/max 114/128.5/136ms，注入 100ms）/B（10/20.0/62ms，注入 0 + loss 3%）实测 rtt 与注入一致，上行 loss 为近似（含 KCP 上行，§4）；F1 观感留人工复验 |
| 6 | S4-6 端到端验收 | 自动化通过；人工手感/F1/公网留复验 | §3.5：场景 A/B 各完成 4 整局（第 5 局被 `--tk-seconds 600` 截断，约 630s 正常退出 exit=0），`[TK_DONE]` drift A -0.54 / B +0.20、hardPerMin 均 0.00、`PRED_RESYNC` 各 4 次仅首局；各局均走 `race_end→results_show→finish_continue`（含 race3 `final_coaster=1`→`results_show final_wait=1`）；提前完赛等待期弹窗为「比赛结束，等待结算…」无按钮（代码 + EditMode/协议断言，观感留人工）；C 未执行 |
| 7 | 工具/脚本 | 通过 | bot `--rounds`/tick 输入/0x50 gate 已实现并构建通过（单局/多局 exit=0，§3.2）；`dod_s2.py`/`dod_s3.py` 已适配 ver 4 + tick 输入 + 30Hz keepalive 节流 + `py_compile` 通过，实跑 `DOD_S2_OK`/`DOD_S3_OK`（§3.3）；`Protocol` 版本 4 三端一致（`protocol.h`/`Protocol.cs`/`udp_rt.lua`/golden header 04）；Unity 编译 0 error、EditMode 107/107 |
| 8 | 构建 | 通过 | gtest 67/67；luaclib 构建通过（`tickkart_core.so` 42376B）；WIN-DLL 重编并复制成功（43008B，两处 SHA256 一致）；bot 构建通过；Unity 编译 0 error / EditMode 107/107；Windows64 打包 `build-69e157532b`（35.65s、180.53MB、errors=0、warnings=1 既有 CS0414），包内 exe 已用于 §3.4/§3.5 冒烟；未改桌面 `TickKart-win64`（`runtime-data` 原无 `client.json`，无需保留文件） |

## 2. 本地检查（实现方，2026-12-25）

| 项 | 命令 | 结果 |
|---|---|---|
| simcore gtest | WSL：`cmake --build simcore/build && ./simcore/build/tests` | **67 tests from 11 test suites, 67 PASSED**：Vehicle 17、ItemPhysics 6、Sim 1、Protocol 6、Track 8、ItemsSize 1、ItemsConfig 1、ItemsBoxes 7、ItemsMissile 10、ItemsBanana 5、ItemsHit 5。注：`simcore/build` 为 Unix Makefiles 生成器，直接复用已有构建目录（勿强行 `-G Ninja`） |
| luaclib | WSL：`cmake --build server/build` | 通过；重新链接 `server/luaclib/tickkart_core.so`（42376B，2026-12-25 18:28:39），`lua_kcp.so`（40472B）未变（产物 `*.so` 不入库）。注：实际构建目录为 `server/build`（与 `server/deploy/build.sh` 一致） |
| Windows `simcore.dll` | `powershell -ExecutionPolicy Bypass -File native_build/build_windows.ps1` | CMake + MSBuild 成功，输出 `SIMCORE_DLL_OK -> TickKart/Assets/Plugins/SimCore/simcore.dll`；`native_build/build/Release/simcore.dll` 与 `TickKart/Assets/Plugins/SimCore/simcore.dll` 均 43008B（2026-12-22 13:18:35），SHA256 一致 `8E0D2AF2D33189CF6D9B3920C3615A8B696DB506B1A79ACDFB421CDBD9D8C372` |
| bot 构建 | `cmake -S tools/bot -B tools/bot/build -G Ninja`；`cmake --build tools/bot/build` | configure 成功；本轮 `main.cpp` 注释（lead 公式）更新后重编通过：`[1/2] Building CXX object ... [2/2] Linking CXX executable tickkart_bot.exe`；运行期单局/多局实得见 §3.2 |
| Python 编译检查 | WSL：`python3 -m py_compile tools/smoke/dod_s2.py tools/smoke/dod_s3.py` | `PY_COMPILE_OK`（生成的 `tools/smoke/__pycache__` 已清理，无未跟踪残留） |
| Unity 编译/Console | unityMCP `refresh_unity`（compile=request, mode=force, scope=scripts, wait_for_ready=true）→ `read_console`（errors） | 0 脚本编译错误（console 仅 4 条 UnityConnect/CrashReporter 环境噪声，与工程代码无关） |
| Unity EditMode | unityMCP `run_tests`（EditMode，本轮 job `ec0dab77e1054144a1097c1ed1f9f31f`） | **107/107 passed**（failed 0、skipped 0、1.8349019s、resultState Passed、started_unix_ms 1798203671748 / finished 1798203678057）；11 个测试类：`HudMathTests`/`KartViewTests`/`KcpChannelTests`/`LocalInputTests`/`NetClockTests`（floor 公式 15 组 `TestCase` 边界）/`PredictorTests`（含显示插值/偏置平滑）/`ProtocolGoldenTests`/`SnapshotBufferTests`/`TrackBlobTests`/`TrackDataTests`/`TuningConfigTests` |
| 工作区/污染检查 | `git status --short --untracked-files=all`（Windows，全部验收完成后复核）、`git diff --stat`、`git diff -- server/service/rules/tuning.lua server/service/rules/items.lua shared/tracks/track01.json` | 20 个已修改文件（698 插入 / 151 删除）+ 未跟踪 `docs/superpowers/reports/2026-12-22-s4-acceptance.md`；三份规则/赛道文件无改动；工作区无临时/日志文件（`runtime-data/` 不入库，验收日志均在 `runtime-data/logs/`）。20 个修改中 19 个属本任务（见 §5/§8），另 1 个为既有非本任务改动 `TickKart/ProjectSettings/ProjectSettings.asset`（`organizationId` 被 Unity 编辑器自动清空，5 行，见 §4，未还原）。注：WSL 内 `git status` 因 WSL git 与 Windows `core.autocrlf=true` 的行尾差异会显示大量 "M" 噪声，以 Windows git 为准 |

## 3. 运行期验收证据

> 说明：以下 §3.1–§3.6 为 2026-12-25 实跑的运行期自动化验收实得（服务端为 WSL `./skynet/skynet etc/config` 重启后加载最新 `room.lua`，日志 `runtime-data/logs/server_s4_2.log`；客户端/脚本在 Windows 或 WSL 运行）。F1 面板观感/手动驾驶手感/公网联调不在自动化范围，保留为用户人工复验。

### 3.1 标准 Lua 测试（skynet 测试服务）

实得（逐个 `sed 's/start = "main"/start = "<test>"/' server/etc/config > /tmp/config.<test>` 后 `cd server && timeout 30 ./skynet/skynet /tmp/config.<test>`）：

| 测试 | 状态 | 实得输出 |
|---|---|---|
| `test_core` | 通过 | `CORE_TEST_OK speed=0.3500 fwd=0.01167 s=0.001878 items=1` |
| `test_track` | 通过 | `TRACK_TEST_OK points=3207 length=1603.48 blob=38508 spawn0=(-3.00,-5.25) item_boxes=16` |
| `test_items` | 通过 | `ITEMS_TEST_OK fields=16 boxes=16 DIST lead=0.303/0.301/0.396 mid=0.342/0.356/0.302 trail=0.447/0.452/0.101` |
| `test_race` | 通过 | `RACE_TEST_OK fields=27 results=4` |
| `test_hotfix` | 通过 | `HOTFIX_TEST_OK pushes=2 items_pushes=2 version=4`（另含 3 条 `TUNING_RELOAD_FAIL` + 3 条 `ITEMS_RELOAD_FAIL` 预期失败分支日志） |
| `test_room_inputs` | 通过 | `ROOM_INPUTS_TEST_OK snaps=108` |
| `test_room_items` | 通过 | `ROOM_ITEMS_TEST_OK events=15 snaps=101` |
| `test_room` | 通过 | `ROOM_TEST_OK states=Ready>Countdown>Racing`（含新增 `finish_action{continue}` 的 `NOT_RACING`/`NOT_IN_ROOM` 断言） |

### 3.2 bot（单局 + 多局）

**（a）单局**（2 bot 同房开赛 `s4single3`，`run_s4_bots.ps1 -Rounds 1`；日志 `s4_single3_b1/b2.log`）：

- `b1`（slot 1）：`BOT_RACE_START round=1 slot=1 timeout_s=240 spectator=0 lane=1.50`、`BOT_FINISH id=31 rank=1 time_ms=129033`、`BOT_RACE_END reason=all_finished rank=1 laps=2 finished=1 time_ms=129033 race_time_ms=130067`、`KCP_EVT_OK count=40 last_seq=40`、`BOT_DONE ... laps=2 rank=1 tick=3902 snaps=3902 karts=2 moved=3212.65 maxSpeed=39.00 mono=ok drop_tx=0 drop_rx=0 pings=26 tcp=ok race_end=ok rounds=1`，`exit=0`。
- `b2`（slot 0）：`BOT_FINISH id=32 rank=2 time_ms=130067`、`BOT_FINISH_ACTION action=spectate`、`KCP_EVT_OK count=40 last_seq=40`、`BOT_DONE ... rank=2 ticks=3902 race_end=ok rounds=1`，`exit=0`；无超时、无 stderr。

**（b）多局**（2 bot 同房 `s4r2b_3`，`--rounds 2`；日志 `s4_r2b_3_b1/b2.log`）：

- `b1`：`BOT_ROUND_END round=1 rank=2`、`BOT_ROUND_END round=2 rank=2`（两局 `time_ms` 127400 / 124233）；局间自动 `BOT_RACE_START round=2 slot=0 ...`；`KCP_EVT_OK count=73 last_seq=36`、`BOT_DONE ... race_end=ok rounds=2`，`exit=0`。
- `b2`：`BOT_ROUND_END round=1 rank=1`、`BOT_ROUND_END round=2 rank=1`（124433 / 123567）；`KCP_EVT_OK count=73 last_seq=36`、`BOT_DONE ... race_end=ok rounds=2`，`exit=0`。
- 服务端日志对应房间每局依次出现 `ROOM_FINISH_ACTION ... spectate`、`ROOM_COAST_START/DONE`、`ROOM_RESULTS_SHOW`、`ROOM_RESULTS_DONE`、下一次 `ROOM_RACE_START`。

### 3.3 DoD 脚本（`dod_s2.py` / `dod_s3.py`）

- **`dod_s2.py all`**：通过。实得：
  - `DOD_S2_FULL_OK {'race_time_ms': 127267, 'results': [('full4', 1, 119100), ('full3', 2, 124900), ('full2', 3, 126533), ('full1', 4, 127267)], 'lap_events': 8, 'finish_events': 4, 'rank_changes': 19, 'results_to_ready_s': 9.93, 'results_show_s': {'full1': 4.93, 'full2': 4.93, 'full3': 4.93, 'full4': 4.93}, 'next_slots': [0, 1, 2, 3]}`（4 名玩家均在滑行期结束（coast 5s 的 4.93s 时刻）收到恰好 1 条 `results_show`；coast 结束前 0.5s 内无提前到达，断言通过）
  - `DOD_S2_SPECTATE_OK {'offline_s': 5.7, 'd_resume_s': 2.6, 'results': [('spec1', 1, 130400), ('spec2', 2, 131467), ('spec3', 3, 0), ('spec4', 4, 0)], 'race_time_ms': 131467, 'results_to_ready_s': 10.0, 'spectator_lit': 0, 'c_rejoin_members': 4}`
  - `DOD_S2_OK`
- **`dod_s3.py`**（`SERVER_LOG=runtime-data/logs/server_s4_2.log`）：通过。实得：`DOD_S3_OK {'events': 78, 'item_get': 30, 'item_use': 30, 'hit': 18, 'last_seq': 78, 'box_respawn_ms': 1000.0, 'reload_ms': 700.0, 'snapshots': 17132, 'kcp_clients': 4, 'results_to_ready_s': 9.96, 'results_show_early_s': 0.01, 'next_slots': [0, 1, 2, 3]}`（最后完赛者发 `finish_action{action:"continue"}` 后 0.01s 全员收到 `results_show`，满足 `<=1.5s` 且 `< coast_s-1.0`）；脚本 `finally` 已复原 `items.lua`，`git diff -- server/service/rules/items.lua` 为空。

### 3.4 打包客户端自动冒烟（实得）与人工复验项

自动冒烟（2026-12-25，打包产物 `runtime-data/build/TickKart.exe` + 陪跑 bot，`run_s4_scenario.ps1 -Room s4smk3 -Name A -Delay 0 -Loss 0 -Seconds 180 -BotSeconds 210 -Tag smoke3`；日志 `runtime-data/logs/s4_smoke3_client.log`）：

- `PRED_INIT tick=1`；`mode=PRED predTick=.. lead=2`（RTT 9~31ms 时 `lead=2`；开局 RTT 估计偏高时首秒 `lead=3`，1s 防抖后降为 2）
- `PRED_FOLLOW enter=1 tick=.. snap=..m` / `PRED_FOLLOW exit=1 tick=.. snap=0.0Xm`（本局 4 次成对出现，含交接 snap 距离诊断：enter 0.88~1.09m、exit 0.03~0.04m）
- 完赛与同步：`PRED_FINISH tick=3867` → `self finished rank=2 time_ms=128900 popup=1` → `race_end reason=all_finished race_time_ms=128900 final_coaster=1 coast_s=5 (results deferred)` → `results_show final_wait=1` → `finish_continue how=server -> results`；随后自动续局 `race_start ...` → 新局 `PRED_INIT tick=1`
- `[TK_DONE] snaps=4960 rendered=11581 extrapFrames=0 warnFrames=0 maxStep=1.051m maxYawStep=2.938 simDropped=0 reconnects=0 pings=35 replays=4596 replayFrames=8434 smallCorr=27 hardCorr=0 lastCorr=0.00m maxCorr=0.34m hardPerMin=0.00 raceSeconds=31.5 driftTicksPerMin=0.19`；client `exit=0`、stderr 空
- （此前 40s 冒烟 `s4_smoke_client.log` 已验证 `PRED_INIT`/`mode=PRED`；本轮 `s4_smoke3` 覆盖整局完赛/`results_show`/续局路径）

以下项目保留由用户人工复验（可选）：

| 项目 | 操作 | 预期 |
|---|---|---|
| 手动驾驶 | 加速/转向/漂移/撞墙 | 操作无回弹感；HUD 速度/漂移/Boost/集气、小地图本机点、相机 FOV 正常（`SelfView`） |
| 道具/受击 | 拾取与使用道具、被导弹/香蕉命中 | 进入/退出 Follow 平滑接回（日志 `PRED_FOLLOW`）；完赛 `PRED_FINISH`；提前完赛等待期弹窗显示「比赛结束，等待结算…」且无按钮，冲线后红边/黑边立即消失；成绩面板全员同一时刻出现 |
| F1 面板 | 按 F1 开关 | 默认隐藏；左上（「圈数/名次」HUD 正下方，y=152）三行 `S4 STATS ...`；F1 可反复切换 |
| 注入一致性 | `--tk-delay 100 --tk-loss 3` | 面板 `delay=100ms loss=3%`；实测 `rtt≈100ms`、`upLoss≈3%`（含 KCP 上行时为近似）、`downGap≈0%`；无异常 `PRED_RESYNC` 风暴 |
| 日志 | 每秒状态行与退出 `[TK_DONE]` | 每秒行含 `maxStep/maxYaw/winStep/winSelf/winYaw` 与 `mode=.. predTick=.. lead=.. replays=.. small=.. hard=.. hardPerMin=.. lastCorr=.. maxCorr=.. drift=..`；`[TK_DONE]` 字段完整 |

### 3.5 10 分钟验收（DoD6，实得）

2026-12-25 以打包客户端 `runtime-data/build/TickKart.exe`（`--tk-auto 1 --tk-ready 1 --tk-autopilot 1`）+ 陪跑 `tickkart_bot --rounds 0` 自动化执行（`runtime-data/run_s4_scenario.ps1 -Seconds 600 -BotSeconds 620 -WaitSec 700`，非人工手操）：场景 A（Tag `A2`，Room `s4Asmk3`，`--tk-delay 100 --tk-loss 0`）与场景 B（Tag `s4B2`，Room `s4Bsmk3`，`--tk-delay 0 --tk-loss 3`）各跑满 10 分钟。两场景均完成 4 整局（2 圈/局），第 5 局在 600s 时被 `--tk-seconds` 截断；客户端约 630s 正常退出（`client exit=0 timed_out=False`，stderr 空），bot `exit=0`。日志 `runtime-data/logs/s4_A2_client/bot.log`、`s4_s4B2_client/bot.log`。

实跑命令形式（同 `run_s4_scenario.ps1` 内调用）：

```powershell
# 本地服务端（WSL 前台运行）；桌面客户端（Windows，--tk-log 需带路径值；autoReady 自动续局）：
TickKart.exe --tk-tcp-host <IP> --tk-udp-host <IP> --tk-room <key> --tk-name A `
  --tk-auto 1 --tk-ready 1 --tk-autopilot 1 --tk-delay 100 --tk-loss 0 `
  --tk-seconds 600 --tk-log <日志路径>

# 陪跑 bot（WSL 或 Windows）：
tickkart_bot --room <key> --name bot1 --autopilot track --rounds 0 --seconds 620
```

| 场景 | 注入 | 完成局数 | hardCorr / hardPerMin | maxCorr / lastCorr | drift（tick/分钟） | PRED_RESYNC 次数 | bot KCP_EVT_OK | 结论 |
|---|---|---|---|---|---|---|---|---|
| A（`s4_A2`） | `--tk-delay 100 --tk-loss 0` | 4 局 + 第 5 局截断（630s，exit=0） | `hardCorr=3`（race3 tick=161 corr=0.685m、race3 tick=1965 corr=0.679m、race4 tick=1030 corr=0.516m；末局 0，`[TK_DONE] hardPerMin=0.00`）；race3 t=6..12 折算瞬态 9.99→5.00，t>15s 最大 3.75、≥5 为 0 秒 | `maxCorr=0.69m` / `lastCorr=0.00m` | `[TK_DONE] -0.54`；race2–4 稳态（t>15s）\|drift\| 最大 0.42（均值 0.04~0.07）；首局前 ~60s 校准瞬态最大 9.76 | 4（仅首局 tick=2/3/4/6） | 154（last_seq=40） | 通过 |
| B（`s4_s4B2`） | `--tk-delay 0 --tk-loss 3` | 4 局 + 第 5 局截断（630.2s，exit=0） | `hardCorr=0`，`[TK_DONE] hardPerMin=0.00`（全程 0） | `maxCorr=0.27m` / `lastCorr=0.00m` | `[TK_DONE] +0.20`；race2–4 稳态（t>15s）\|drift\| 最大 0.98（均值 0.04~0.19）；首局前 ~60s 校准瞬态最大 2.87 | 4（仅首局 tick=2/3/4/6） | 158（last_seq=41） | 通过 |
| C（可选） | `--tk-delay 100 --tk-loss 3` | 未执行 | — | — | — | — | — | — |

核对项与口径说明：

- 核对项全部满足：两场景 `[TK_DONE]` `drift` 均 |drift|<1；无 `PRED_RESYNC` 风暴（各 4 次均为首局初始快照 tick=2/3/4/6）；bot 4 局 `BOT_ROUND_END` 名次有效（A/B 均 rank=2/2/1/2，第 5 局 `BOT_RACE_START` 后被截断）、`KCP_EVT_OK` 累计与服务端 `ROOM_EVENT` 一致；无异常/卡死；`[TK_DONE]` 字段完整。
- `hardPerMin < 5` 口径：`HardPerMin = raceSeconds < 60 ? 窗口计数 × 60 / max(raceSeconds,1) : 窗口计数`，单局开局一次硬校正会被短时折算放大。A race3 的 `PRED_HARD tick=161 corr=0.685m replay=5` 紧随自身使用道具 `ITEM_EVENT type=2 seq=4 tick=161 slot=1`（同帧事件触发回滚重放，预测隐藏字段近似，§6.2），race3 t=6..12 读数为 9.99→8.57→7.50→6.67→6.00→5.45→5.00，t>15s 最大 3.75、≥5 为 0 秒，`[TK_DONE] hardPerMin=0.00`；B 全程 0。对照旧版场景 A 日志 `s4_A`：`hardCorr=13`、`maxCorr=0.92m`、t>15s 最大 6.32、27 秒 ≥5（其中 t>15s 6 秒），本轮 A 硬校正减至 3 次、`maxCorr=0.69m`。
- 大 `maxStep`/`winSelf` 尖峰来源：`maxStep`/`winStep`/`winSelf` 为渲染帧位移采样，含 Follow 进入交接 snap（A enter 2.84~4.75m n=16 / exit 0.12~0.17m n=15；B enter 0.83~1.31m n=17 / exit 0.03~0.04m n=17；A `maxStep` 最大 4.75m 即 race4 t=53 Follow enter `snap=4.75m`）与偶发长渲染帧步长，非预测校正抖动。`mode=PRED` 行 `winSelf>1.0m` 两场景各仅 2 秒：A race1 t=6 `winSelf=2.13m`（`extrap=1`、同秒自身使用道具，`hard=0`、`maxCorr=0.047m`）、race3 t=6 `1.02m`（与 `PRED_HARD tick=161 corr=0.685m` 同秒）；B race1 t=5.1 `winSelf=2.38m`（`hard=0`、`maxCorr=0.012m`）、race3 t=9 `1.25m`（3% 丢包 `simDrop=264`）。新旧对照（B）：`winSelf>1.0m` 14 秒→2 秒、最大 5.64m→2.38m、`maxYaw` 15.3°→4.4°、`rtt` 均值 18.3ms→20.0ms。
- `drift` 首局前 ~60s 为 `NetClock` 校准瞬态（offset 首样本直接吸收后按 EMA 收敛，race1 内 `>1.5` 窗口集中在 t=2..41s），旧版对照 A 8.77 / B 4.05，本轮 A 9.76（同量级）/ B 2.87（改善）；race2 起稳态即达标。
- `lead` 实测分布：A（RTT min/avg/max 114/128.5/136ms）`lead=3` 516 秒、`lead=4` 19 秒（RTT 短暂 >133.3ms）、开局首秒 `lead=5`；B（RTT 10/20.0/62ms）`lead=2` 537 秒（首秒 5、偶发 3）。
- 每局流程均走新协议：`self finished` → `race_end all_finished`（提前完赛者 `coast_s=5 (results wait)`；最后完赛者 `final_coaster=1 coast_s=5 (results deferred)`；A/B 均为 race3 由 bot 先冲线）→ `results_show`（`final_wait=0/1`）→ `finish_continue how=server`；服务端对应 `ROOM_COAST_START/DONE`、`ROOM_RESULTS_SHOW/DONE`，race3 各 1 次 `ROOM_FINISH_ACTION ... spectate`。自动化不覆盖 GUI 绘制：等待期弹窗「比赛结束，等待结算…」无按钮、冲线清红/黑边、全员同时出成绩面板由代码 + EditMode/协议断言保障，观感留人工复验（§3.4）。
- `[TK_DONE]` 原样（`raceSeconds` 为第 5 局被截断前部分时长）：
  - A：`snaps=16892 rendered=8986 extrapFrames=3 warnFrames=0 maxStep=3.565m maxYawStep=3.849 simDropped=0 reconnects=0 pings=119 replays=15498 replayFrames=63012 smallCorr=42 hardCorr=3 lastCorr=0.00m maxCorr=0.69m hardPerMin=0.00 raceSeconds=35.8 driftTicksPerMin=-0.54`
  - B：`snaps=16902 rendered=9137 extrapFrames=0 warnFrames=0 maxStep=0.613m maxYawStep=1.662 simDropped=520 reconnects=0 pings=119 replays=15531 replayFrames=30394 smallCorr=30 hardCorr=0 lastCorr=0.00m maxCorr=0.27m hardPerMin=0.00 raceSeconds=29.7 driftTicksPerMin=0.20`（`simDropped=520` 为 3% 注入丢包下客户端模拟丢包，属预期）

### 3.6 Windows 打包与公网脱敏联调

- Windows64 打包（2026-12-25，unityMCP `manage_build`）：job `build-69e157532b`，输出 `runtime-data/build/TickKart.exe`，耗时 35.65s，总大小 180.53 MB，`errors=0`、`warnings=1`（既有 `NetworkRunner.cs` CS0414 `_hasSnapshotWorld` 未使用）；包内 exe 已用于 §3.4 自动冒烟。
- 桌面客户端更新（2026-12-25）：已将新包同步到桌面 `TickKart-win64`（更新 9 个变更文件：`TickKart_Data/boot.config`、`globalgamemanagers`、`globalgamemanagers.assets`、`level0`、`resources.assets`、`sharedassets0.assets`、`Managed/Assembly-CSharp.dll`、`Managed/TickKart.Runtime.dll`、`Resources/unity_builtin_extra`；与构建目录逐文件哈希一致，`Assembly-CSharp.dll` SHA256 前 12 位 `E72E974E0720`）；保留桌面既有 `玩法说明.txt` 与 `runtime-data/client.json`，未拷贝 `TickKart_BurstDebugInformation_DoNotShip`。
- 观战等待结算弹窗再打包与桌面同步（2026-12-25）：Unity 编译 0 error；`manage_build` job `build-e85b6a8953`（7.49s、180.53 MB、`errors=0`、`warnings=0`）输出 `runtime-data/build/TickKart.exe`；同步桌面 `TickKart-win64` 更新 3 个文件（`TickKart_Data/boot.config`、`Managed/Assembly-CSharp.dll`、`Managed/TickKart.Runtime.dll`），`Assembly-CSharp.dll` SHA256 前 12 位 `88D4AF5C8BF4`，与构建目录逐文件哈希一致（mismatch=0），保留 `玩法说明.txt` 与 `runtime-data/client.json`；服务端无改动，无需重新部署。
- 公网部署（2026-12-25）：WSL 重建 `runtime-data/deploy/tickkart-server.tar.gz`（4.5MB，含新 `room.lua`/`test_room.lua`）后经 `server/deploy/deploy.sh` 部署并重启 `tickkart.service`；`systemctl is-active` 为 `active`（新 MainPID），`/opt/tickkart/server/service/room.lua` SHA256 与本地一致（`f97844fe3aab…`，含 `results_shown`/`broadcast_results_show`），启动日志 `TICKKART_BOOT_OK`/`ROOM_MGR_READY`/`KCP_RT_READY`/`UDP_RT_LISTEN 9002`/`GATE_LISTEN 9001`，TCP 9001 / UDP 9002 监听正常；公网冒烟 `tools/smoke/tcp_login.py` 返回 `TCP_LOGIN_OK`（`session`，`udp_port=9002`）。公网多人对局联调（多客户端同房、外网延迟）未执行；**报告不写入真实公网 IP、凭据、主机名或本机绝对路径**。

## 4. 发现并修复的缺陷与实施偏差

- **lead 公式修订（用户反馈，最低 2 帧）**：`NetClock.UpdateLeadTarget` 由 `ceil(0.5*RTT/TickDt)+2` 改为 `floor(0.5*_rttSec/TickDt + 1e-6) + 2`（clamp [2,8]）；RTT < 66.7 ms 恒为 2，66.7~133.3ms→3，之后每 +66.7ms 加 1 直至 8；升立即、降仍 1s 防抖。`NetClockTests` 期望同步更新并扩展 15 组边界（如 `66.6ms→2`/`66.7ms→3`/`200ms→5`）；文档（README、server/README、spec/plan/roadmap、bot README 与 main.cpp 注释）已同步。10 分钟场景 A2（`--tk-delay 100`，RTT avg 128.5ms）实测 `lead=3` 为主 516s、RTT 短暂 >133.3ms 时 `lead=4` 19s、首秒 5；场景 B2（RTT avg 20.0ms）`lead=2` 537s（§3.5）。
- **全员成绩面板同步（`results_show` 协议 + `finish_action{continue}` 扩展）**：服务端 `room.lua` 新增幂等 `results_shown` 与 `broadcast_results_show()`（广播 `{type:"results_show"}` + 日志 `ROOM_RESULTS_SHOW`），在滑行期结束（`ROOM_COAST_DONE` 后）调用，或 `on_finish_action(pid,"continue")` 在 `state=="Results"` 且 `coasting` 时调用并返回 `ok`（非 `Results`→`NOT_RACING`、无槽→`NOT_IN_ROOM`、未完赛→`NOT_FINISHED`）；`clear_race_data`/`finish_race` 重置标志。客户端 `NetworkRunner`：`race_end(all_finished, coast_s>0)` 到达时不再立即显示战绩面板，统一暂存 `_finishPendingView`；以 results 中已完赛且名次最大者的 id 判定 `final_coaster`（`_finishFinalWait=true`、`_finishFinalDeadline=Now+coast_s`，`--tk-finish continue` 时立即 `FinishContinue("auto")+SendFinishContinue()`），其余人 `_resultsWaitCoast=true`（兜底 `Now+coast_s+0.5`）；收到 TCP `results_show` → `OnResultsShow()` → `FinishContinue("server")`；最后完赛者点「继续」/倒计时到/spectate 映射均发 `finish_action{action:"continue"}`（日志 `finish_action sent action=continue`）后再 `FinishContinue(...)`。`dod_s2.py` 增加 `results_show` 时机断言（coast 结束前 0.5s 内不得提前到达、全员各收恰好 1 条且落在 `[coast_s-0.8, coast_s+1.2]`）；`dod_s3.py` 由最后完赛者发 `continue` 并断言全员各 1 条且 `<=1.5s` 且 `< coast_s-1.0`；`test_room.lua` 增加 `continue` 的 `NOT_RACING`/`NOT_IN_ROOM` 断言；README/server/README 协议与日志同步。
- **提前完赛者等待期弹窗与冲线清除红/黑边**：`HudModel.FinishWaitResults`（`_resultsWaitCoast`）驱动 `Hud.DrawFinishPopup` 三级提示：最后完赛者「点击继续立即查看战绩（N 秒后自动显示）」+「继续」按钮；等待期显示「比赛结束，等待结算…」且无按钮/无点击响应；否则为观战提示。`OnFinishMsg` 自己完赛清 `_incomingMissileId=-1; _incomingMissileAt=0`，`SyncModels` 的 `localView` 增加 `&& !_selfFinished`，冲线后不再绘制受击红边/导弹黑边。
- **观战者等待结算弹窗（用户反馈）**：`HudModel.SpectateWaitResults = _raceActive && !_raceOver && _resultsWaitCoast && _spectating`，覆盖提前完赛点击观战者与赛中观战者；`Hud.OnGUI` 在 `RaceEnd==null` 时优先于完赛弹窗绘制 `DrawSpectateWaitPopup()`（中央弹窗「等待结算中…」无按钮），`results_show` 触发 `FinishContinue` 清 `_resultsWaitCoast` 后即关闭并切到全员同一时刻出战绩面板；提前完赛未点击观战者仍为原完赛弹窗「比赛结束，等待结算…」。
- **本机预测显示平滑与诊断（f1 系列修复）**：`Predictor` 增加显示采样插值与 `SampleDisplayAt`，`NetworkRunner` 对显示 tick 偏置做平滑（lead 翻转期间不跳变），`OnSnapshotSelf` 对账沿用 `RefreshSelfView`；每秒状态行增加 1s 窗口 `maxStep/maxYaw/winStep/winSelf/winYaw` 统计，`PRED_FOLLOW enter/exit` 增加交接 snap 距离日志；`NetStatsPanel` 位置下移到圈数/名次 HUD 下方（y=152）。`PredictorTests` 增加显示插值/偏置平滑用例；EditMode 107/107。
- **`_raceSeconds` 统计口径（spec §6.1 与 §7.2 表述冲突，实现按 §7.2 与计划 Self-Review 统一；复核后修正为局内累计）**：`raceSeconds` 为当前局 Racing 状态（`_raceActive && !_raceOver`）的渲染帧 `dt` 累计（大厅/结算等待/Countdown 不计），**局内累计**：每局结束回 Ready 时 `OnRoomState("Ready")` 调 `ClearRaceState()` 将 `_raceSeconds` 与 `_hardCorrTimes` 一并清零（断线/被踢同样经 `ClearRaceState` 清零），`OnRaceStart` 本身不清；因此 `[TK_DONE]` 的 `raceSeconds/hardPerMin` 反映最后一局的 Racing 时长/折算值（如场景 A2 实测 `raceSeconds=35.8`、场景 B2 `raceSeconds=29.7`，均为第 5 局被 `--tk-seconds` 截断前的部分时长），单局每秒行的 `hardPerMin` 为当局限时折算（`HardPerMin = raceSeconds < 60 ? 队列计数 × 60 / max(raceSeconds, 1) : 队列计数`，`_hardCorrTimes` 入队时淘汰 >60s；单局开局一次硬校正会短时放大读数，如 A2 race3 t=6..12 的 9.99→5.00，见 §3.5）。`NetStatsModel.Visible` 跨局保持。
- **`_lastSelfDisplayX/Z` 初始化**：`OnRaceStart` 正常开赛分支用 `_track.Spawns[slot].X/Z` 初始化本机显示坐标记录，降低首帧快照 `OnEnterFollowHandoff`/交接误判；不属于预测模拟状态。
- **`TURN_SPEED_FACTOR` 默认精度**：`TuningConfig` 使用 `(float)(22.0 / 30.0)`（double 计算后转 float，匹配 Lua `string.pack("<f", 22.0/30.0)` 默认字节）；`TuningConfigTests` 黄金字节 108B 验证通过。
- **`UdpRt._seqOut` 统计近似**：`SendInput` 与 `SendKcp` 共用 `_seqOut`，`UplinkLossPct` 为全部上行包（含 KCP）的 1s 窗口 `1 - ΔLastAckedSeq/ΔTxSeq` 的 0.25 EMA；仅输入流量为主时 `upLoss ≈ 注入丢包率`，道具事件密集时会略偏高（仅调试参考）。
- **`tools/bot/loadtest.cpp` 未适配 v4 输入 tick 对齐（任务范围外发现，未擅自修改）**：Task 3 仅修改 `tools/bot/main.cpp`、`tools/smoke/dod_s2.py`、`tools/smoke/dod_s3.py`；`loadtest.cpp` 仍从 0 递增 `input_tick`、未基于快照对齐 `est_tick`。包头随 `shared/protocol.h` 为 ver 4，快照布局同 v3 可正常解码；本地低延迟下 `race_start` 后起算的 tick 起点大致贴近服务器 tick（多数可命中），但一旦有 RTT/抖动使输入到达时 `tick <= consumed`，会被服务端输入环丢弃（车辆沿用零输入静止，`moved<=1m` 判 `not_moved`）。按约束不在 Task 10 修改源码，已记入 README 已知限制；是否另开任务修复（按 `tickkart_bot` 加入 `est_tick = max(est_tick, snap_tick + lead)`）由用户决定。
- **构建/环境适配**：`simcore/build` 为 Unix Makefiles（复用已有构建目录）；luaclib 构建目录为 `server/build`；`native_build/build_windows.ps1` 本次复制成功，两处 `simcore.dll` 哈希一致；WSL 内 git 因行尾差异显示大量 "M" 噪声，以 Windows git 为准。
- **`TickKart/ProjectSettings/ProjectSettings.asset` 非本任务改动**：工作区既有差异为 `organizationId` 由原值变为空（Unity 编辑器自动清空行为，非人工/非本任务修改），当前保留在工作区未处理、未还原，是否保留/提交由用户决定。

## 5. 新增/修改文件汇总（Task 1–10）

| 文件/目录 | 说明 |
|---|---|
| `docs/superpowers/specs/2026-12-22-tickkart-s4-prediction-design.md`、`docs/superpowers/plans/2026-12-22-tickkart-s4-prediction.md` | S4 规格与实施计划（已入库；`7c78abe` 计划改用顶层 `PredictorMode` 枚举） |
| `simcore/include/simcore/protocol.h`、`simcore/tests/test_protocol.cpp`、`shared/vectors/golden.json` | `TC_VERSION=4`（仅宏，字节布局同 v3）；协议测试版本断言 4；黄金 header 版本字节 `04` |
| `server/service/room.lua`、`server/service/udp_rt.lua` | 每槽 64 帧输入环（`consumed < tk <= consumed+64`、旧帧不覆盖、同 tick 最新覆盖、按 `ev_tick % 64` 消费、缺失沿用上一帧并 `dup++`、开赛/暂离/离场/清局复位）、`input_stats`、正常 `race_start.tuning`（观战不带）、`tuning_update` 广播；`VER=4` |
| `server/test/test_room_inputs.lua`、`server/test/test_stub_push.lua`（新增）、`server/test/test_room.lua`、`server/test/test_room_items.lua`（适配） | 输入环 7 项测试（`ROOM_INPUTS_TEST_OK snaps=..`）；`race_start.tuning` 断言；`send_input` 改为瞄准未来 tick 的冗余包 |
| `TickKart/Assets/Scripts/Net/{Protocol,NetClock,UdpRt}.cs`、`Sim/{Predictor,TuningConfig}.cs`、`Interp/SnapshotBuffer.cs`、`Game/{TrackData,NetworkRunner}.cs`、`Dev/NetStatsPanel.cs`、`Dev.meta` | 协议 v4；`NetClock`（EMA offset / RTT lead 防抖 / 60s 漂移）；`UdpRt.TxSeq/LastAckedSeq`；`Predictor`（64 帧状态/输入环、回滚重放、`VisOff`/`FollowOff`、Follow/Resync/Finished、`SetTuning`）；`TuningConfig` 27 字段 108B；`TrackData.BuildBlob()` TKT1；`SnapshotBuffer.SampleServerTime`；`NetStatsPanel`/`NetStatsModel`（F1）；`NetworkRunner` 输入环/推进/快照校正/`SelfView`/相机/HUD/autopilot/统计/日志/事件日志 |
| `TickKart/Assets/Tests/EditMode/{NetClockTests,PredictorTests,TuningConfigTests,TrackBlobTests}.cs`（新增）、`ProtocolGoldenTests.cs`、`SnapshotBufferTests.cs`、`KartViewTests.cs`（更新） | EditMode 11 个测试类：Task 1–10 时 95 例，本轮扩展 `NetClockTests`/`PredictorTests` 后共 107 例（版本 4/黄金、`SampleServerTime`、`KartView` 适配、lead floor 边界、显示插值/偏置平滑） |
| `tools/bot/main.cpp`、`tools/smoke/dod_s2.py`、`tools/smoke/dod_s3.py` | bot：`est_tick` + 快照对齐 `max(est_tick, snap_tick+2)` + 5 帧输入环、`--rounds` 多局（`BOT_ROUND_END`/`BOT_DONE rounds=`/跨局 KCP 累计/多局退出码）、0x50 gate；脚本：`VER=4`、`est_tick` + 5 帧环、`pump_keepalive` 30Hz 节流 |
| `README.md`、`server/README.md`、`tools/bot/README.md`、`docs/superpowers/plans/2026-12-13-tickkart-s2-s6-roadmap.md` | S4 文档更新、S4-1..S4-6 勾选与进度注记（Task 10） |
| `docs/superpowers/reports/2026-12-22-s4-acceptance.md` | 本报告（Task 10，不加入 `.gitignore`） |
| 本轮修订（2026-12-25）：`NetClock.cs`、`NetClockTests.cs`、`server/service/room.lua`、`server/test/test_room.lua`、`NetworkRunner.cs`、`UiModels.cs`、`Hud.cs`、`Predictor.cs`、`PredictorTests.cs`、`NetStatsPanel.cs`、`dod_s2.py`、`dod_s3.py`、`README.md`、`server/README.md`、`tools/bot/README.md`、`tools/bot/main.cpp`、spec/plan/roadmap | lead 公式 floor 最低 2；全员成绩面板同步 `results_show` 与 `finish_action{continue}` 提前广播；等待期弹窗「比赛结束，等待结算…」；冲线清红/黑边；预测显示插值/偏置平滑/诊断日志；F1 面板位置；文档同步 |

## 6. 已知缺口与待用户补验清单

### 6.1 待补验项（运行期）

> 自动化项已全部执行并补录实得：1–4 与 7 的自动化部分见 §3.1–§3.3/§3.6；5 自动冒烟见 §3.4（F1 观感/手动手感留人工）；6 见 §3.5。下表保留原始核对项。

| # | 项目 | 命令 / 操作 | 预期 |
|---|---|---|---|
| 1 | 标准 Lua 测试 | 循环运行 `test_core test_track test_items test_race test_hotfix test_room_inputs test_room_items test_room`（见 §7） | `ROOM_INPUTS_TEST_OK snaps=..`、`ROOM_TEST_OK states=Ready>Countdown>Racing`、`ROOM_ITEMS_TEST_OK events=15 snaps=...`、`RACE_TEST_OK fields=27 results=4`、`CORE_TEST_OK speed=.. fwd=.. s=.. items=1`；`test_track`/`test_items`/`test_hotfix` 无回归 |
| 2 | bot 单局 | `tickkart_bot --room <key> --name bot1 --autopilot track --track shared/tracks/track01.json --seconds 300`（2 人同房开赛） | `BOT_RACE_START round=1 ...`、`BOT_DONE ... race_end=ok rounds=1`、`KCP_EVT_OK count>0 last_seq=..`、退出码 0 |
| 3 | bot 多局 | `--autopilot track --rounds 2 --seconds 600` 与 `--rounds 0 --seconds 600` | 每局 `BOT_ROUND_END round=.. rank=..`（名次有效）、局间自动 ready 续局、`BOT_DONE ... race_end=ok rounds=..`、累计 `KCP_EVT_OK`、退出码 0 |
| 4 | DoD 脚本 | `python3 tools/smoke/dod_s2.py all`；`SERVER_LOG=/tmp/server.log python3 tools/smoke/dod_s3.py` | `DOD_S2_OK`（含分项标记）；`DOD_S3_OK {...}`；脚本 `finally` 复原 `items.lua` 后 `git diff` 为空/行尾一致 |
| 5 | Unity 实机冒烟 | 见 §3.4 | `PRED_INIT`；手动驾驶/道具/受击正常；`PRED_FOLLOW enter=1`/`exit=1`；`PRED_FINISH`；F1 面板开关与显示；`--tk-delay 100 --tk-loss 3` 下 `rtt≈100ms`/`upLoss≈3%`/`downGap≈0%` |
| 6 | 10 分钟验收（DoD6） | 见 §3.5 场景 A/B（可选 C） | `hardPerMin<5`、`abs(drift)<1 tick/分钟`、无 `PRED_RESYNC` 风暴、bot 多局 `KCP_EVT_OK` 一致、无异常/卡死 |
| 7 | Windows 打包 / 公网联调（如执行） | 更新桌面 `TickKart-win64` 保留 `runtime-data/client.json`；公网联调脱敏记录 | 记录版本/大小/error/warning 与联调结果；不写真实地址/凭据/主机名 |

### 6.2 已知限制与说明

- **运行期验收**：标准 Lua 测试、bot 单局/多局、`dod_s2.py`/`dod_s3.py`、打包客户端 CLI 自动冒烟、10 分钟场景 A/B 与 Windows 打包已全部执行并补录实得（§3）；F1 面板观感、手动驾驶手感与公网联调保留为用户人工复验。
- **`loadtest.cpp` v4 对齐缺口**：见 §4；修复前不建议用于延迟/公网环境压测。
- **协议 v4 破坏性升级**：包头 ver 4，INPUT `tick` 语义改为服务器 tick 调度键（64 帧输入环只收 `consumed < tick <= consumed+64`，缺失沿用上一帧并 `dup++`）；旧 v3 客户端连新服全部走「重复上一帧」，需同版本部署客户端/服务端/bot/脚本。
- **预测范围限制**：只预测本机连续运动（加速/转向/漂移/撞墙边界）；离散交互（道具拾取/使用、受击、车车碰撞、过圈/名次/完赛）以服务端快照/事件为准；受击 Follow、观战/完赛停预测；预测为 `n=1` 模拟无车车碰撞。
- **统计口径近似**：`UpLoss` 含 KCP 上行（`UdpRt._seqOut` 共用）；`raceSeconds` 局内累计（回 Ready/断线清零，§4）；`HardPerMin` 按 60s 滑窗 + 当局 `raceSeconds` 折算；`drift` 为 60s 窗口 tick/分钟。
- **预测隐藏字段近似**：快照 31B 不含 `boost_t/drift_t/slip/drift_dir/s/next_cp/seg`；Boost 基线 `boost_t` 取 `BOOST_TIME` 满值近似；漂移态不一致重置隐藏字段（后续快照持续纠偏）。
- **lead 与高延迟**：`lead = clamp(floor(0.5*RTT/TickDt + 1e-6)+2, 2, 8)` 下限 2 帧（RTT < 66.7 ms 恒为 2）、上限 8 帧；NetSimulator 仅注入客户端上行延迟（RTT≈注入延迟，0.5×RTT 低估单向，故 +2 余量）；过高注入延迟会使输入系统性迟到被判重复；验收场景 A/B 为 100ms / 3%。
- **Unity 侧无 PlayMode 自动化**：EditMode 107 例仅覆盖纯逻辑（`NetClock`/`Predictor`/`TuningConfig`/`TrackBlob`/`SnapshotBuffer`/`Protocol` 等）；实机手感与 F1 观感保留人工复验，10 分钟验收由打包 exe + 陪跑 bot 执行（§3.5）。
- 公网/部署日志中的地址、账号、密钥、主机名不写入本报告与提交文件；`runtime-data/` 不入库。

## 7. 复现命令与日志索引

```bash
# 服务端构建与打包（WSL，仓库根目录）
bash server/deploy/build.sh

# 实现方本地检查（WSL）
cmake --build simcore/build && ./simcore/build/tests                  # 67/67 PASS
cmake --build server/build                                             # tickkart_core.so / lua_kcp.so
python3 -m py_compile tools/smoke/dod_s2.py tools/smoke/dod_s3.py      # PY_COMPILE_OK

# Windows 侧
powershell -ExecutionPolicy Bypass -File native_build/build_windows.ps1   # simcore.dll → Plugins/SimCore
cmake -S tools/bot -B tools/bot/build -G Ninja; cmake --build tools/bot/build

# 本地启动服务端（WSL，前台；dod_s3 需 SERVER_LOG）
cd server && ./skynet/skynet etc/config 2>&1 | tee /tmp/server.log

# 冒烟与 DoD（WSL，另开终端，仓库根目录）
python3 tools/smoke/check_track.py shared/tracks/track01.json
python3 tools/smoke/tcp_login.py
python3 tools/smoke/room_flow.py
python3 tools/smoke/udp_move.py
python3 tools/smoke/dod_s1.py all
python3 tools/smoke/dod_s2.py all                              # 约 5 分钟
SERVER_LOG=/tmp/server.log python3 tools/smoke/dod_s3.py       # 约 3 分钟

# Lua 单测（WSL，仓库根目录；逐个跑或循环）
for t in test_core test_track test_items test_race test_hotfix test_room_inputs test_room_items test_room; do
  sed 's/start = "main"/start = "'"$t"'"/' server/etc/config > /tmp/config.$t
  (cd server && timeout 30 ./skynet/skynet /tmp/config.$t 2>&1 | grep -aE '_OK|FAIL')
done

# bot 单局/多局（WSL 或 Windows，2 人同房开赛）
tickkart_bot --room <key> --name bot1 --autopilot track --track shared/tracks/track01.json --seconds 300
tickkart_bot --room <key> --name bot1 --autopilot track --rounds 2 --seconds 600
tickkart_bot --room <key> --name bot2 --autopilot track --rounds 0 --seconds 600

# Windows 桌面客户端 10 分钟验收（场景 A：--tk-delay 100 --tk-loss 0；场景 B：--tk-delay 0 --tk-loss 3）
TickKart.exe --tk-tcp-host <IP> --tk-udp-host <IP> --tk-room <key> --tk-name A ^
  --tk-auto 1 --tk-ready 1 --tk-autopilot 1 --tk-delay 100 --tk-loss 0 ^
  --tk-seconds 600 --tk-log <日志路径>

# Unity：EditMode 全量 TickKart.EditModeTests（107 例）；Windows64 打包（unityMCP manage_build）后复制 shared/tracks/track01.json 到构建目录 shared/tracks/
# 更新桌面 TickKart-win64 时保留 runtime-data/client.json

# 公网部署（WSL）与外网冒烟（Windows，如执行；地址/凭据脱敏）
SSH_KEY=~/.ssh/<key> bash server/deploy/deploy.sh <user>@<host>
$env:HOST="<公网IP>"; $env:UDP_HOST="<公网IP>"; python tools\smoke\tcp_login.py
```

**日志索引**：本轮实得日志位于 `runtime-data/logs/`（不入库）：`server_s4_2.log`（重启后服务端全文，含 `ROOM_RESULTS_SHOW`/`ROOM_FINISH_ACTION`）；`s4_single3_b1/b2.log`（bot 单局）；`s4_r2b_3_b1/b2.log`（bot `--rounds 2`）；`s4_smoke3_client.log`（CLI 自动冒烟）；`s4_s4B2_client.log`/`s4_s4B2_bot.log`（10 分钟场景 B）；`s4_A2_client.log`/`s4_A2_bot.log`（10 分钟场景 A）。本地检查（§2）为 2026-12-25 在 WSL / Windows / Unity MCP 直接复跑的实得结果；`runtime-data/` 不入库。

## 8. 备注

- S4 spec/plan 已入库（`86026c9 docs: S4 prediction design spec and implementation plan`；`7c78abe` 计划改用顶层 `PredictorMode` 枚举），本报告与 S4 文档更新不加入 `.gitignore`；不自动 commit/push。
- S4 提交链（Task 1–9，HEAD `c5afd63`，与 `origin/master` 同步）：`86026c9` docs → `3e3fcd5` protocol v4 → `2371758` server input ring/input_stats/tuning broadcast → `34522ba` bot/dod tick inputs → `b8e19bd` TuningConfig/TrackBlob/SampleServerTime/UdpRt stats → `567db1b` NetClock → `90f8c22` Predictor → `7c78abe` docs plan PredictorMode → `0f1d931` NetStatsPanel → `1cd99f1` NetworkRunner wiring → `c5afd63` self view/stats model/autopilot fixes/net logs。
- 工作区改动（全部验收完成后复核，已按用户确认随本次提交入库）：本任务共 19 个修改 + 1 个新增报告（`TickKart/ProjectSettings/ProjectSettings.asset` 非本任务改动未纳入）：
  - 代码/测试：`TickKart/Assets/Scripts/Game/{Hud,NetworkRunner,UiModels}.cs`、`TickKart/Assets/Scripts/Net/NetClock.cs`、`TickKart/Assets/Scripts/Sim/Predictor.cs`、`TickKart/Assets/Scripts/Dev/NetStatsPanel.cs`、`TickKart/Assets/Tests/EditMode/{NetClockTests,PredictorTests}.cs`
  - 服务端/工具：`server/service/room.lua`、`server/test/test_room.lua`、`tools/bot/main.cpp`、`tools/smoke/{dod_s2,dod_s3}.py`
  - 文档：`README.md`、`server/README.md`、`tools/bot/README.md`、`docs/superpowers/plans/2026-12-13-tickkart-s2-s6-roadmap.md`、`docs/superpowers/plans/2026-12-22-tickkart-s4-prediction.md`、`docs/superpowers/specs/2026-12-22-tickkart-s4-prediction-design.md`
  - 新增（未跟踪）：`docs/superpowers/reports/2026-12-22-s4-acceptance.md`
  - `server/service/rules/tuning.lua`、`server/service/rules/items.lua`、`shared/tracks/track01.json` 无改动。
- 工作区另有既有非本任务改动 `TickKart/ProjectSettings/ProjectSettings.asset`（`organizationId` 被 Unity 编辑器自动清空，5 行，见 §4），未纳入本次提交，是否保留/提交待用户决定。
- 本次提交命令（已由用户确认执行；`TickKart/ProjectSettings/ProjectSettings.asset` 保持未提交）：

```bash
git add README.md server/README.md tools/bot/README.md \
  docs/superpowers/plans/2026-12-13-tickkart-s2-s6-roadmap.md \
  docs/superpowers/plans/2026-12-22-tickkart-s4-prediction.md \
  docs/superpowers/specs/2026-12-22-tickkart-s4-prediction-design.md \
  docs/superpowers/reports/2026-12-22-s4-acceptance.md \
  TickKart/Assets/Scripts/Game/Hud.cs TickKart/Assets/Scripts/Game/NetworkRunner.cs TickKart/Assets/Scripts/Game/UiModels.cs \
  TickKart/Assets/Scripts/Net/NetClock.cs TickKart/Assets/Scripts/Sim/Predictor.cs TickKart/Assets/Scripts/Dev/NetStatsPanel.cs \
  TickKart/Assets/Tests/EditMode/NetClockTests.cs TickKart/Assets/Tests/EditMode/PredictorTests.cs \
  server/service/room.lua server/test/test_room.lua \
  tools/bot/main.cpp tools/smoke/dod_s2.py tools/smoke/dod_s3.py
git commit -m "feat(s4): prediction polish, synced results panel and 10-min acceptance"
```
