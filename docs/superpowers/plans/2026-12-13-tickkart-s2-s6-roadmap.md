# TickKart S2–S6 路线计划（任务级）

> 本文档是 S2–S6 的持久化备忘与任务清单，防止跨会话遗忘。
> 每个阶段执行前须先完成「spec 展开」（把设计文档 §6 要点写成正式 spec 并存档），再按 writing-plans 生成该阶段实施计划（**自 S3 起计划只写任务拆分、接口、行为约束与验证标准，不预写完整代码**；S2 为最后一份完整代码粒度计划），最后逐任务实施。
> 设计依据：`docs/superpowers/specs/2026-12-13-tickkart-server-design.md`；S1 详细计划：`docs/superpowers/plans/2026-12-13-tickkart-s1-networking.md`。

## 全局约束（各阶段通用，同 S1）

- Lua 5.4（skynet 自带）、C++17、CMake ≥3.20、Unity 6000.3.21f1。
- tick 30Hz、dt=1/30、快照 30Hz（S2 起按需扩展字段，仅增不改）。
- 坐标系与 Unity 一致（Y-up 左手系、米、弧度）；模拟禁 fast-math。
- 所有玩法数值（极速/加速/漂移/道具）集中在 Lua 配置表，可热重载。
- 提交规范 `feat/fix/test/docs/chore:`；不推送，等用户明确指令。
- 服务端权威：位置、道具、名次、完赛均由服务器计算；客户端只做表现与（S4 起）预测。
- 每阶段 DoD 验收必须包含「双人以上真实联机（公网服务器）」一轮。

---

## S2 载具模拟 + 赛道进度 + 名次（核心考点）

**目标**：完整卡丁车手感（加速/刹车/转向/漂移单档涡轮/撞墙撞车减速）+ 赛道归一化进度 + 跨终点/检查点/超车判定 + 3 圈比赛状态机 + 实时名次。

**依赖**：S1 的 room tick、sim_core blob 管线、快照协议。

> **进度（2026-12-15）**：S2 正式 spec 已写入 `docs/superpowers/specs/2026-12-15-tickkart-s2-vehicle-progress-design.md`（待用户审阅）。已敲定：倒车 6 m/s（20% 极速）、漂移蓄力递增手刹减速（4→15 m/s²，按越久越猛）、8 检查点均分、赛道 track01 多弯环道周长约 1001 m（22 顶点圆角，最小半径 22.2 m，3 圈约 1.8–2 分钟）、RACE_TIMEOUT_S=240s、协议 v2、tuning 22 项（88B）热重载；客户端 S2 带迷你 IMGUI 大厅/准备面板与战绩结算弹窗（S6 做完整大厅+历史战绩页），赛中 offline 即 abandoned（其余完赛提前结算），赛中重连保留房间座位并观战（鼠标左键上一人/右键下一人）且完赛时照常弹出结果，赛末仍未回来者自动踢出房间（收不到本局弹窗，结果仅留 S6 战绩页查看）。下一步：writing-plans 生成 S2 详细计划。**（2026-12-16 补充，用户确认）S2 计划 Task11/12 在右上角「剩余时间」面板正下方加入 IMGUI 基础小地图（赛道轮廓 + 本机朝向箭头 + 其他车辆圆点，观战时高亮目标并随左/右键切换；不改协议）；S6-3 再统一优化 HUD/小地图 UI 与美术风格。**（2026-12-16 更新）S2 Task 1 已完成并提交（`a0426a2`：`track01.json` 路宽 12 m、四车单排按路宽四等分均匀发车格）；BlueFlash 卡丁车模型（4 配色 FBX，`TickKart/Assets/Art/Karts/BlueFlash/`，Resources 桥接预置体 `TickKart/Assets/Resources/Karts/Kart_*.prefab`）已交付并接入工程，S2 客户端车辆渲染改用真车模（新增 `KartView`，按 slot 选配色，车轮按 speed/滚动半径绕本地 X 轴旋转；S2 计划 Task10/12 已同步）；**（2026-12-17 更新）四位 BlueFlash 角色（Fika/Mimi/Mochi/Pudding × 4 色共 16 个 FBX，带 `Idle_Stand`/`Kart_Seated` 动画）已导入 `TickKart/Assets/Art/Characters/BlueFlash/` 并生成 `TickKart/Assets/Resources/Characters/<Name>_<Color>.prefab`（Task 12 接入）；** 场景/UI 美术仍留 S6。**（2026-12-17 补充，用户确认）正式 UI 在 S6 拆成「大厅 / 房间 / 游戏」三个独立界面（参考 QQ 飞车），S2 仍用 IMGUI 迷你大厅/房间面板叠在场景上。** **（2026-12-18 更新，S2 完成）S2 详细计划（本地文档，`.gitignore` 忽略）已全部实施完成：当前 track01 为 F1 风格 38 段环道（3447 点 / 1723.61m / 路宽 14m / 8 检查点），`TOTAL_LAPS=2`（2 圈制）、`RACE_TIMEOUT_S=240`、`RESULTS_DURATION_S=5`，漂移手刹减速最终值 `DRIFT_DECEL_START=5`→`DRIFT_DECEL_END=10`（原草案 4→15、S2 末 10→20 均已调整；后升级为街机式侧滑甩尾：方向锁/侧滑角/反打收弧/转向倍率 1.2/满蓄 1.2s 松手 Boost 1.5s，快照 30B 含 `drift_charge`，tuning 27 项 108B，客户端含蓄力条与漂移表现）；DoD §10.2 九条验收通过（4 人完整 2 圈 + 观战/掉线/赛末踢出、名次、圈数、撞墙撞车、漂移/倒车、数值热重载、公网联机、工具脚本、大厅观战踢出），验收报告（本地文档，`.gitignore` 忽略）见 `docs/superpowers/reports/2026-12-15-s2-acceptance.md`；S2 spec/plan/report 均未入库。**

### 任务清单

| # | 任务 | 关键文件/接口 | 验收 |
|---|---|---|---|
| S2-1 | ✅ 已完成 — 赛道数据管线：Unity 编辑器工具（直道/圆弧段序列 + 0.5m 等弧长重采样、弧长表、路宽、起终点、检查点 8 个、重生点、道具箱空表）导出 JSON schema v1；当前 38 段 F1 风格环道（3447 点 / 1723.61m / 路宽 14m / 最小转弯半径 13m） | `TickKart/Assets/Scripts/TrackAuthoring/*`、`shared/tracks/track01.json` | 导出文件通过 schema 校验（弧长单调、闭合误差 <0.1m）；服务端加载后打印总长 |
| S2-2 | ✅ 已完成 — sim：进度投影模块（缓存上帧段索引 + 窗口搜索 + 兜底全局搜索 + 回绕 Δs 判定） | `simcore/src/track.cpp`、`include/simcore/track.h` | gtest：正向跨线、倒车跨线、瞬移回拉、抄近道（检查点未过不计圈）全部通过 |
| S2-3 | ✅ 已完成 — sim：完整载具模型（油门/刹车/阻力/转向随速衰减/漂移状态机 Normal→Charging≥1.2s→Boost 1.5s+30%，漂移蓄力期间手刹减速随蓄力时长递增 5→10 m/s²（最终数值，替代早期 4→15、10→20 方案），只减到 0，满蓄后继续按住持续掉速/撞墙沿墙滑动×0.75/车车圆形碰撞×0.85；倒车：停稳后继续按住 S/↓ 缓慢倒车，倒车极速 6 m/s，松开逐渐回 0，速度下限由 0 改为 −REVERSE_MAX） | `simcore/src/sim.cpp` | gtest：并排撞车双方减速、贴墙滑行不穿墙、漂移蓄力期间降速且满蓄放涡轮、倒车从停稳进入且极速封顶/松键回零、帧率无关（固定 dt） |
| S2-4 | ✅ 已完成 — 协议 v2：快照增量字段（speed、laps_done、rank、drift_state、flags 状态位，现 30B/车 含 drift_charge）；黄金样本更新（C++/C# 双端测试同步） | `simcore/include/simcore/protocol.h`、`shared/vectors/golden.json` | 双端黄金测试全绿 |
| S2-5 | ✅ 已完成 — room 比赛状态机落地 Lua：Ready→Countdown→Racing→Finished(全员完赛或超时 240s)→Results；2 圈制（`TOTAL_LAPS=2`，由早期 3 圈草案调整）；名次稳定排序（完赛者按时间定死）；lap/rank_change/finish/race_end 事件；赛中 offline 即 abandoned（其余完赛提前结算），赛中重连观战，赛末仍 offline 自动踢出房间（不发 race_end） | `server/service/room.lua`、`server/service/rules/race.lua`、`server/service/agent.lua` | Lua 规则单测（skynet test service）：排序、回绕圈数、完赛名次固化、离线提前结算、赛末踢出但保留结果条目 |
| S2-6 | ✅ 已完成 — 数值配置表热重载：`server/service/rules/tuning.lua`（现 27 项）+ `hotfix.lua` 轮询注入 | 同上 | 比赛中改极速 reload，下一 tick 生效且房间不掉线 |
| S2-7 | ✅ 已完成 — 客户端表现：赛道占位渲染（按 JSON 生成路面带/护栏）、车辆使用 BlueFlash 卡丁车模型（4 配色按 slot 选模，车轮按 speed 本地旋转；S6 再补车手与场景模型）、本车第三人称相机与观战切换（鼠标左键上一人/右键下一人）、HUD（左上圈数/名次、开局中央 3-2-1 倒计时、右上角 240s 剩余时间、右上剩余时间下方基础小地图〔赛道轮廓+本机朝向箭头+其他车圆点，观战高亮目标；S6 再优化 UI〕、右下角圆形速度表、战绩结算弹窗）、迷你大厅/准备 IMGUI 面板（S6 替换为完整大厅+战绩页面） | `TickKart/Assets/Scripts/Game/TrackVisual.cs`、`KartView.cs`、`Hud.cs`、`Minimap.cs`、`LobbyPanel.cs` | 2 客户端从面板进房准备、完整跑完 2 圈并在结算面板看到战绩；速度表指针随加速/漂移/Boost/倒车变化；右上剩余时间下方显示基础小地图且本机标记随车移动、观战切换目标时高亮同步；赛中重连观战且可切换视角 |
| S2-8 | ✅ 已完成 — 端到端验收：4 人（2 真人+2 bot）完整比赛；超车名次即时变化；跨终点圈数正确；撞墙撞车减速可感知 | — | 记录到验收报告（`docs/superpowers/reports/2026-12-15-s2-acceptance.md`，本地） |

### spec 展开时需敲定

- 检查点数量与分布策略（均分 vs 弯道加权）；逆向行驶的处理（仅不计圈 vs 减速惩罚）。
- 倒车（用户已提，S2 补）：按住 S/↓ 时先刹车，停稳后继续按住进入缓慢倒车；spec 敲定倒车极速具体值（建议约为前进极速的 30%，即约 9 m/s，当前前进极速 30 m/s）及倒车时转向/漂移/撞墙规则。
- 漂移惩罚（用户已定：像拉手刹，按越久减速越猛）：spec 定稿 DriftCharging 期间叠加随蓄力进度线性递增的手刹减速 `DRIFT_DECEL_START=4 → DRIFT_DECEL_END=15 m/s²`（低于刹车 20）（满蓄后继续按住保持最大减速直至停住）；蓄满松手 Boost +30% 作为回报；提前松手无 Boost 且已掉的速度不返还；转向增益 ×1.35。
- 漂移充能的可视化档位阈值（单档，GDD 确认即可）。
- 名次事件的节流（每 tick 全量 vs 变化才发）。
- 赛道 JSON schema 定稿（S6 会加视觉材质字段，预留 `visual` 段）。

---

## S3 道具系统（Lua 规则 + 热重载）

**目标**：道具箱、抽取、加速/追踪导弹/香蕉三种道具、命中打转减速（导弹减速强于香蕉）、规则热重载。

**依赖**：S2 的载具状态机、快照 v2、事件通道（S1 Task 11 KCP 已在服务端与 bot 侧验证）。

> **进度（2026-12-21）**：S3 正式 spec 与实施计划已入库（`docs/superpowers/specs/2026-12-19-tickkart-s3-items-design.md`、`docs/superpowers/plans/2026-12-19-tickkart-s3-items.md`），Task 1–17 全部实施完成并分任务提交。最终实现要点：track01 schema v2 含 16 个道具箱（4 组×4 横向并排，组 `s`≈100/500.87/901.74/1302.61）；`server/service/rules/items.lua` 16 项数值 + `DRAW` 权重（lead 30/30/40、mid 35/35/30、trail 45/45/10），hotfix 双通道热重载；导弹车头前 1.5m 以 55 m/s 发射并立即朝锁定目标、打转 1.0s + 减速至 40%×1.5s，香蕉车后 1.5m 放置、每车上限 2、打转 1.4s + 减速至 30%×1.5s（S3-4/S3-5 表中早期草案数值 30%/1.0s/50% 以 spec 为准），受影响期间左右转向失效；协议 v3 包头 ver 3，快照 31B/车（含 `item`）+ `box_mask(u16)` + 导弹 14B/枚 + 香蕉 10B/个，12B 道具事件（`item_get`/`item_use`/`hit`，seq 1..65535）走 KCP ch=1（`kcp_wrap` 编入 `simcore.dll` + Unity `KcpChannel`，未采用早期 kcp2k 方案）；客户端为 3D 道具模型（`Assets/Resources/Props/*`，导弹空中梯形高度为纯视觉）、道具槽 3D 旋转预览 + 名称 + `[Z]`、Boost 尾焰、「失控！」「减速中」与约 2s toast、Z 键/autopilot 15 tick 自动使用。实现方本地检查全绿（gtest 64/64、EditMode 42/42、luaclib 与 WIN-DLL 重编、`check_track.py`、`py_compile`、三份规则/赛道文件未被污染）；运行期已留存实证：标准 Lua 测试 7 个全部通过（`test_track/test_core/test_race/test_hotfix/test_room_items/test_room` 及补验修复 f32 坐标容差后通过的 `test_items`，`ITEMS_TEST_OK fields=16 boxes=16 DIST lead=0.303/0.301/0.396 mid=0.342/0.356/0.302 trail=0.447/0.452/0.101`）、bot `--kcp-test` 回环与 chaos 整局（`KCP_EVT_OK count=35 last_seq=35`）、`dod_s2.py all`、`dod_s3.py`（4 客户端 2 圈事件一致 + 热重载 3.0→1.0→恢复→非法拒绝→恢复；Task 17 补验复跑 `DOD_S3_OK events=82 reload_ms=766.7 box_respawn_ms=1000.0`）。Unity 4 人实机整局待用户补验；验收报告见 `docs/superpowers/reports/2026-12-19-s3-acceptance.md`。**（2026-12-21 补充）公网 v3 已部署（`TICKKART_BOOT_OK`、`ITEMS_LOAD version=1 missile_speed=55 box_respawn_s=3`、`KCP_RT_READY`、TCP 9001/UDP 9002 监听）并通过外网 `tcp_login.py` 冒烟；公网 2 bot autopilot 2 圈含道具整局通过（`finish` 120433/123467ms、两端 `KCP_EVT_OK count=36 last_seq=36`、服务端 `item_get 16 + item_use 16 + hit 4 = 36`，脱敏记录见验收报告 §3.6）；Windows64 S3 客户端已重新打包（`build-3c67b249a4`，180.5MB，0 error / 2 warning）并替换桌面 `TickKart-win64`（track01 v2 + 玩法说明 S3 版，保留 `runtime-data/client.json`）。仅剩 Unity 4 人实机整局带道具表现待用户补验。**

### 任务清单

| # | 任务 | 关键文件/接口 | 验收 |
|---|---|---|---|
| S3-1 | ✅ 已完成 — 道具箱点位进 track JSON（v2：16 箱 = 4 组×4 横向并排，组 `s`≈100/500.87/901.74/1302.61）+ 服务端拾取判定（`PICKUP_RADIUS=2.5`，单槽：已持道具不拾）与 `BOX_RESPAWN_S=3.0` 重生 | `shared/tracks/track01.json`、`simcore/src/items.cpp`（纯函数判定） | gtest：拾取/冷却/重生时序；快照 v3 带 `box_mask` |
| S3-2 | ✅ 已完成 — 抽取权重表（按名次段加权：`DRAW` lead 30/30/40、mid 35/35/30、trail 45/45/10；`pick_segment`：n≤1 或第一名 lead、最后一名 trail、其余 mid） | `server/service/rules/items.lua` | 单测：不同名次的分布统计符合权重（`test_items.lua` 标准测试通过，`ITEMS_TEST_OK fields=16 boxes=16 DIST lead=0.303/0.301/0.396 mid=0.342/0.356/0.302 trail=0.447/0.452/0.101`） |
| S3-3 | ✅ 已完成 — 加速道具（瞬时 Boost 复用 S2 Boost 通道 1.5s×1.3） | 同上 | 服务端权威生效，客户端 Boost 尾焰（3D 资源 BoostItem）+ 道具槽 3D 旋转预览 |
| S3-4 | ✅ 已完成 — 追踪导弹：车头前 1.5m 以 55 m/s 发射并立即朝锁定目标（除自己外进度最靠前的活跃车，每 tick 实时跟踪，无赛道约束）→ 限转向速率 2.2 rad/s → 命中半径 1.8m → 打转 1.0s + 减速至 40%×1.5s（`MISSILE_SLOW_FACTOR=0.4`，路线表早期草案 30% 以 spec 为准；受影响期间左右转向失效） | `simcore/src/items.cpp`（导弹运动纯函数） | gtest：必中直线目标；急弯目标可甩掉；命中效果数值正确；客户端导弹梯形高度（0.8→2.2m 巡航，临近俯冲，被扭开再拉起）为纯视觉 |
| S3-5 | ✅ 已完成 — 香蕉：车后 1.5m 原地放置（每车上限 2、场上池 8）、自身免疫、命中半径 1.6m、命中打转 1.4s + 减速至 30%×1.5s（`BANANA_SLOW_FACTOR=0.3`，路线表早期草案 1.0s/50% 以 spec 为准） | 同上 | gtest（ItemsBanana/ItemsHit）+ 快照香蕉实体与客户端表现 |
| S3-6 | ✅ 已完成 — 协议 v3：包头 ver 3；快照每车 31B（含 `item`）+ `box_mask(u16)` + 导弹 14B/枚 + 香蕉 10B/个；12B 道具事件（`item_get`/`item_use`/`hit`，seq 1..65535）走 KCP ch=1 可靠通道（`kcp_wrap` 编入 `simcore.dll` + Unity `KcpChannel`，替代早期 kcp2k 方案；服务端 `kcp_rt` ensure/懒建） | `protocol.h`、`TickKart/Assets/Scripts/Net/KcpChannel.cs`、`server/service/kcp_rt.lua`、`server/service/udp_rt.lua` | 事件不重不漏（chaos 下）；黄金样本（C++/C#）更新 |
| S3-7 | ✅ 已完成 — 客户端：道具箱/导弹/香蕉 3D 模型（`Assets/Resources/Props/*`）；道具槽 HUD（中下，3D 模型旋转 + 名称 + `[Z]`）；命中打转/减速表现（「失控！」「减速中」）与约 2s toast；Z 键使用（autopilot 15 tick 自动） | `TickKart/Assets/Scripts/Game/ItemVisual.cs`、`ItemSlotPreview.cs`、`Hud.cs`、`NetworkRunner.cs` | 手感与提示正确（Unity EditMode 42 例；Unity 实机整局待补验） |
| S3-8 | ✅ 已完成 — 热重载验收 + 4 人整局带道具验收：`test_hotfix` 双通道通过；`dod_s3.py` 4 客户端 2 圈整局（80 条事件 4 端一致、与服务端 `ROOM_EVENT` 对账）+ `items.lua` 热重载 3.0→1.0→恢复→写非法值拒绝保留旧值→恢复；两条 autopilot bot chaos 整局 `KCP_EVT_OK count=35 last_seq=35` | — | 比赛中 reload `items.lua` 数值生效；公网 v3 部署与 2 bot 含道具整局已验收通过（2026-12-21，脱敏记录见验收报告 §3.6）；Unity 4 人实机待用户补验（详见 `docs/superpowers/reports/2026-12-19-s3-acceptance.md`） |

### spec 展开时需敲定

- 导弹追踪参数（初始速度、最大角速度、射程、能否打多目标）。
- 道具槽是否支持双槽（首版单槽，spec 时确认）。
- 香蕉放置数量上限与碰撞半径。

---

## S4 客户端预测与校正（S1 已按可预测架构预留）

**目标**：100ms 延迟 + 3% 丢包下本机操作无回弹感；提供网络调试面板。

**依赖**：S1 的冗余输入、历史输入缓冲、快照 last_input_tick；sim_core 双端同源。

> **进度（2026-12-25）**：S4 正式 spec 与实施计划已入库（`docs/superpowers/specs/2026-12-22-tickkart-s4-prediction-design.md`、`docs/superpowers/plans/2026-12-22-tickkart-s4-prediction.md`），Task 1–10 全部实施完成并分任务提交：协议 v4（字节布局同 v3，INPUT `tick` 语义改为服务器 tick 调度键）；服务端每槽 64 帧输入环（只接受 `consumed < tick <= consumed+64`、缺失沿用上一帧并 `dup++`、活跃车 `last_input_tick == 快照 tick`）、`input_stats` 诊断、正常开赛 `race_start.tuning`（27 字段）与 hotfix `tuning_update` 广播；客户端 `NetClock`/`Predictor`/`TuningConfig`/`TrackData.BuildBlob`/`SnapshotBuffer.SampleServerTime`/`UdpRt` 统计、`NetworkRunner` 接线与 `SelfView` 统一本机显示、`NetStatsPanel`（F1）与每秒/`[TK_DONE]` 日志字段；bot 与 `dod_s2.py`/`dod_s3.py` tick 化 5 帧冗余输入，bot 新增 `--rounds` 多局。实现方本地检查全绿（gtest 67/67、Unity EditMode 95/95、luaclib 与 WIN-DLL 重编且两处 DLL 哈希一致、bot 构建通过、`py_compile` 通过、`tuning.lua`/`items.lua`/`track01.json` 未被测试污染）；协议 v4 为破坏性升级需客户端与服务端同版本部署；`tools/bot/loadtest.cpp` 尚未适配 v4 输入 tick 对齐（已知缺口，见报告 §4/§6）。运行期验收（标准 Lua 测试 8 个、bot 单局/多局、`dod_s2.py`/`dod_s3.py`、Unity 实机冒烟、10 分钟场景 A/B）待用户补验，详见 `docs/superpowers/reports/2026-12-22-s4-acceptance.md`。**（2026-12-27 更新，S4 完成）** 12-25 运行期验收已全部补录实得：标准 Lua 测试 8/8、bot 单局/多局（`--rounds 1/2`）、`dod_s2.py all`（含 `results_show` 时机断言）、`dod_s3.py`（含最后完赛者 `finish_action{continue}` 提前广播断言）、打包客户端 CLI 自动冒烟、10 分钟场景 A/B（各 4 整局：`[TK_DONE] drift` A -0.54 / B +0.20，`hardPerMin` 均 0.00，无 `PRED_RESYNC` 风暴）、Windows 打包 `build-69e157532b`、公网部署与 `TCP_LOGIN_OK` 冒烟。12-26 按用户实机多轮联机反馈增补并分 4 次提交（`029c611` 扫掠圆车车碰撞 + 对手统一时间轴 + 差分运动学外推 + 平滑交接 → `81dddde` 墙角滑动 + 对手碰撞残差偏移 → `f534671` 连续反打 4 tick 翻转保留蓄力 → `de7cd88` 柔和撞墙/碰车、漂移减速 8→15、撞墙对齐放缓；另 `9dce998` 同步 `ProjectSettings`）：服务端扫掠圆车车碰撞（最多 16 车，进入半径 `2*CAR_RADIUS−0.02`，按接近速度参考 15 m/s 比值缩放损失与回弹 `CAR_BOUNCE=0.20`、侧滑偏转限幅 0.25 rad）、撞墙软模型（`WALL_LOSS=0.75`、`WALL_COOLDOWN=0.25s`、`WALL_SCRAPE_LOSS=0.60/s`、`WALL_BOUNCE=0.15`、`WALL_ALIGN_RATE=2.0 rad/s`、墙角沿新切线滑出）、客户端统一时间轴 `est = NetClock.EstimatedServerTime(now)`（本机 Predict 显示 `Predictor.SampleDisplayAt(est/TickDt)`，对手 `SnapshotBuffer.SampleServerTime(est, ..., PredictionExtrapolateSec=0.4)` 差分 `Vx/Vz/YawRate` 外推）、预测端车车碰撞 `ApplyLocalCarCollisions` + 碰撞残差 `_oppOffX/Z`（`OppBlendTau=0.12s`）、`ApplyOpponentSmooth`（`OppSmoothTauSec=0.09s`、`OppSnapDist=2.5m`）、`ProximityDetector` 代码保留但 `ProxFollowEnabled=false` 默认关闭；12-26 增补超出 spec 第 14 行原「不在 S4」范围。最终验证：gtest **71/71**（12-27 复核，Vehicle 21 例，新增 4 例）、Unity EditMode **132/132**（12-26 实得，12-27 源码计数一致；12-27 Unity 未启动未重跑）、Windows `simcore.dll` 45568B SHA256 `31ED1E7379342363FD6ACF524E45EEC36859F19AF1AACAE884A728D6E32F79FE`（插件/构建/桌面/zip 四处一致）、Linux `tickkart_core.so` 46472B SHA256 `C6DA709F759A5F2F61B6337B9178510298664CD3AC4BB97BA88B02D5F76AD615`（本地与公网部署一致，服务 `active`，公网冒烟 `TCP_LOGIN_OK`）、桌面 `TickKart-win64` 与 `TickKart-win64.zip`（74,411,141B / 202 entries）已同步。遗留/待决定项：可选场景 C（`--tk-delay 100 --tk-loss 3`）未执行；12-26 调参后未重跑 10 分钟 A/B；`tools/bot/loadtest.cpp` 未适配 v4；Follow 进入与硬校正瞬移平滑属改规格待决定；`WALL_BOUNCE=0.15` 正撞约 −4.5 m/s 倒车编码是否调小待实机反馈。**S4 结论：完成（DoD 八条全部通过）**，详见 `docs/superpowers/reports/2026-12-22-s4-acceptance.md`。

### 任务清单

| # | 任务 | 关键文件/接口 | 验收 |
|---|---|---|---|
| S4-1 | ✅ 已完成 — 客户端 tick 时钟对齐：协议 v4 头条语义 + `NetClock`（30Hz 快照 EMA 估计服务器 tick offset、RTT lead `clamp(floor(0.5*RTT/TickDt+1e-6)+2,2,8)` 最低 2/升立即/降需 1s 防抖、60s 漂移窗口 `DriftTicksPerMin`；输入帧号=预计 tick）；服务端每槽 64 帧输入环按 tick 消费/缺失沿用并 `dup++` | `TickKart/Assets/Scripts/Net/NetClock.cs`、`server/service/room.lua`、`TickKart/Assets/Scripts/Game/NetworkRunner.cs` | tick 漂移 <1 tick/分钟（`NetClockTests` 等 EditMode 132 例全绿；10 分钟场景 A `[TK_DONE] drift=-0.54` / B `+0.20`，稳态 abs(drift)<1，见报告 §3.5） |
| S4-2 | ✅ 已完成 — 本地预测：`Predictor` 64 帧状态环 + 输入环，每渲染帧按 `TargetPredTick=EstServerTick+lead` 追赶（每帧最多 4 步），输入立即经 `simcore.dll` `SimStep` 推进（量化口径与 sim_core 一致），5 帧冗余发送环；`NetworkRunner` 接入 `TuningConfig` 108B/`TrackData` TKT1，`SelfView` 统一驱动本机渲染/HUD/小地图/相机/autopilot | `TickKart/Assets/Scripts/Sim/Predictor.cs`、`TuningConfig.cs`、`TickKart/Assets/Scripts/Game/NetworkRunner.cs` | 本机零感知延迟（`PredictorTests`/`TuningConfigTests`/`TrackBlobTests` 通过；10 分钟场景 A/B 与用户实机多轮试玩通过；12-26 增补对手统一时间轴 + 差分运动学外推、预测端车车碰撞 + 残差混合、连续反打翻转，EditMode 132/132，见报告 §3.5/§3.7） |
| S4-3 | ✅ 已完成 — 服务器校正：快照 `tick` 为锚点回滚到同号帧 + 重放输入环未确认输入（`OnSnapshotSelf`）；误差 ≥0.5m 瞬移并计 `PRED_HARD`/`hardCorr`，状态环缺失/间隔 ≥64 帧/tuning 变更触发 `PRED_RESYNC`；受击 `Flags & 0x70` 进入 Follow（`PRED_FOLLOW enter=1`/`exit=1` 重放接回），完赛 `Flags & 0x08`/finish 停止预测 | 同上（`OnSnapshotSelf`/`Resync`/Follow） | chaos 下位置收敛（`PredictorTests` 回滚重放/Follow/Resync 覆盖；10 分钟场景 A `hardCorr=3`/`maxCorr=0.69m`、B `hardCorr=0`/`maxCorr=0.27m`，`lastCorr` 均 0.00m；12-26 服务端扫掠圆/柔和碰撞通过 gtest 71/71，见报告 §3.5/§3.7） |
| S4-4 | ✅ 已完成 — 平滑校正：误差 <0.001m 无校正、0.001m≤误差<0.5m 转视觉偏移 `VisOff`（`SmoothTau` 衰减、计入 `SmallCorrections`）、≥0.5m 瞬移；`SelfView` 在 Predict 取预测+VisOff、Follow 取 delay-0 快照采样+`FollowOff` | 同上 | 无橡皮筋观感（`PredictorTests` 平滑/阈值断言通过；10 分钟 `hardPerMin` A/B 均 0.00（A 局部瞬态折算 ≤5、t>15s 最大 3.75）；12-26 对手渲染平滑 `OppSmoothTauSec=0.09s`、碰撞残差 `OppBlendTau=0.12s`，用户实机多轮复验通过，见报告 §3.5/§3.7） |
| S4-5 | ✅ 已完成 — 网络调试面板 `NetStatsPanel`/`NetStatsModel`（F1 开关）：注入 delay/loss、rtt/upLoss（1s 窗口 0.25 EMA）/downGap、est/pred/lead/snapLag/drift、mode/predTick/unconf/replays/avgReplay/small/hard/hardPerMin/last/max/visOff；每秒 `LogStatus` 追加预测字段、`[TK_DONE]` 追加汇总字段；`UdpRt.TxSeq/LastAckedSeq` 统计 | `TickKart/Assets/Scripts/Dev/NetStatsPanel.cs`、`TickKart/Assets/Scripts/Game/NetworkRunner.cs`、`TickKart/Assets/Scripts/Net/UdpRt.cs` | 面板数据与 NetSimulator 注入值一致（本地 EditMode 全绿；场景 A `--tk-delay 100` RTT 114/128.5/136ms、场景 B `--tk-loss 3` RTT 10/20.0/62ms，实测与注入一致，上行 loss 为近似；F1 观感与 `--tk-delay 100 --tk-loss 3` 组合未单独留档，见报告 §3.5/§6.2） |
| S4-6 | ✅ 已完成 — 端到端验收与文档：协议 v4 全链路（`protocol.h`/`Protocol.cs`/`udp_rt.lua`/golden header 04）、bot tick 化 5 帧冗余输入 + `--rounds` 多局（`BOT_ROUND_END`/`BOT_DONE rounds=`/跨局 KCP 累计）、`dod_s2.py`/`dod_s3.py` 适配 v4、三处 README 与验收报告；实现方本地检查全绿（gtest 71/71、EditMode 132/132、luaclib 与 WIN-DLL 重编、bot 构建、`py_compile`） | `tools/bot/main.cpp`、`tools/smoke/dod_s2.py`、`tools/smoke/dod_s3.py`、`README.md`、`server/README.md`、`tools/bot/README.md`、`docs/superpowers/reports/2026-12-22-s4-acceptance.md` | 10 分钟场景 A（`--tk-delay 100 --tk-loss 0`）/B（`--tk-delay 0 --tk-loss 3`）均通过（各 4 整局，drift A -0.54 / B +0.20，hardPerMin 0.00，无 `PRED_RESYNC` 风暴）；Windows 打包与桌面/公网 `TCP_LOGIN_OK` 冒烟完成；用户实机多轮联机反馈闭环；验收报告见 `docs/superpowers/reports/2026-12-22-s4-acceptance.md`（2026-12-27 收尾复核） |

### spec 展开时需敲定

- 输入 tick 估计方案（简单 EMA vs 带 RTT/2 修正）；失同步时的重同步策略。
- 预测中道具/碰撞的处理边界（哪些交互不预测，等服务端事件）。

---

## S5 快照回放

**目标**：任意一局可录制、下载、播放（自由镜头+拖动时间轴），名次与实时一致。

**依赖**：S2 的完整比赛、S3 的快照/事件、S1 的 TCP 通道（`tcp_gate`）。

### 任务清单

| # | 任务 | 关键文件/接口 | 验收 |
|---|---|---|---|
| S5-1 | ✅ 已完成 — 回放文件格式 v1：Header（`TKR1`/版本/30Hz/人数/圈数/首帧 tick/赛道 hash(u64)/种子/超时/赛道 id/房间 key/名册[动物+昵称]）+ 30Hz 快照帧（原样复用 v4 快照 blob）+ 12B 事件表 + Footer（`TKRE`/帧数/事件数/末帧 tick）；C++/Lua/C# 三端同一黄金向量 | `shared/replay_format.md`、`simcore/include/simcore/replay.h`、`simcore/src/replay.cpp`、`server/service/rules/replay.lua`、`TickKart/Assets/Scripts/Replay/ReplayFile.cs` | 编解码往返 gtest + 三端黄金向量与损坏拒绝测试 |
| S5-2 | ✅ 已完成 — room 录制钩子（进入 `Racing` 起逐 tick 录快照与事件，`finish_race` 止，滑行期不录）+ `replay` 服务落盘（`runtime-data/replays/<id>.tkr`，200MB 总量封顶自动删旧，列表 ≤50 条，启动扫描重建索引） | `server/service/room.lua`、`server/service/replay.lua`、`server/service/config.lua`、`server/service/main.lua` | 一局 3 分钟约 1MB，文件完整、超限删旧；Lua 测试通过 |
| S5-3 | ✅ 已完成 — 回放列表与下载接口（`race_end` 带 `replay_id`；`agent.lua` 新增 `replay_list`/`replay_download`，按 32KB 分块 base64 推送 `replay_chunk`；`tcp_gate` 通用转发不改） | `server/service/agent.lua`、`TickKart/Assets/Scripts/Game/NetworkRunner.cs`、`TickKart/Assets/Scripts/Replay/ReplayFile.cs` | 客户端可列出、下载并校验；`dod_s5.py` 通过 |
| S5-4 | ✅ 已完成 — Unity 回放播放器与大厅入口：大厅「下载回放」「播放回放」按钮与弹窗（服务端列表/本地列表）；播放复用 `SnapshotBuffer` 插值管线；进度条拖动/暂停/倍速 x1/x2/x4；左下角车辆列表（名次+昵称+道具名）点击切车、左键上一辆/右键下一辆；WASD 自由视角（W/S/A/D、空格升、Shift 降、鼠标直接转视角）、自由视角左右键都回原车且可点列表切车；赛道 hash 不匹配拒绝 | `TickKart/Assets/Scripts/Replay/*`、`TickKart/Assets/Scripts/Game/{NetworkRunner,LobbyPanel,UiModels}.cs` | 与实时画面一致（名次/位置/道具）；EditMode 测试与实机验收通过 |
| S5-5 | ✅ 已完成 — 验收：名次/位置/道具核对与端到端 smoke（`dod_s5.py`：真实登录→完赛→列表→分块下载→校验）；原 S1 之前 bug 帧复现为可选 | `tools/smoke/dod_s5.py` | 报告 |

---

## S6 美术 / UX / 演示

**目标**：录一段可放进简历/面试的 2 分钟演示视频所需的全部视觉与交互。

**依赖**：S2–S5 功能完成（美术永远最后，且可裁剪）。

### 任务清单

| # | 任务 | 关键文件/接口 | 验收 |
|---|---|---|---|
| S6-1 | Blender 低模资产：~~卡丁车（盒体+4 圆柱轮+车手，4 配色）~~ **卡丁车模型已提前交付并接入 S2**（BlueFlash_Kart：4 配色 FBX，含 4 轮 `WheelSpin_Loop` 动画，位于 `TickKart/Assets/Art/Karts/BlueFlash/`）；**车手角色已提前交付并导入 S2**（BlueFlash 四角色 Fika/Mimi/Mochi/Pudding × 4 配色，含 `Idle_Stand`/`Kart_Seated` 动画，位于 `TickKart/Assets/Art/Characters/BlueFlash/`，运行时 prefab 在 `TickKart/Assets/Resources/Characters/`）；剩余：道具箱（六面 X）、香蕉、导弹、护栏/路肩模块、树/看台（可选）、角色/车辆正式美术与换装（可选）；每件 ≤1h 预算 + `look` 检查图验收 | `TickKart/Assets/Art/...` | 用户看图验收（按记忆：助手生成占位素材、用户验收） |
| S6-2 | 赛道场景：模块化路面沿样条拼接、起终点门、检查点旗、边界护栏碰撞与 S2 数据对齐 | `TickKart/Assets/Scenes/Race.unity` | 视觉路面与逻辑边界一致（贴着护栏能滑） |
| S6-3 | HUD/UI 定稿与优化（在 S2 基础 HUD 与小地图上统一风格）：**右下速度表**、左上圈数/名次、中下道具槽、顶部/右上剩余时间、样条小地图（将 S2 右上剩余时间下方的基础小地图升级为正式美术/UI，可加赛道纹理与更清晰标记）、倒计时、结算板；整体 UI 视觉统一优化 | `TickKart/Assets/Scripts/UI/*` | 所有信息取自快照/事件，无客户端自算；小地图位置仍在右上剩余时间下方且视觉与正式 HUD 统一 |
| S6-4 | 完整大厅与菜单流（**大厅 / 房间 / 游戏三界面独立拆分，参考 QQ 飞车**）：大厅界面（选动物、昵称+房间 key、创建/加入）→ 房间界面（独立房间页：成员列表/准备/房内切换动物）→ 游戏界面（开赛后进入纯比赛场景+HUD）→ 战绩结算页面→回大厅；三个界面各自独立切换，不再像 S2 那样把迷你大厅/房间面板叠在赛道场景上；**历史战绩页面**（最近对局列表/单局详情，服务端持久化保留）；替换 S2 迷你 IMGUI 大厅与结算面板；设置页按键重绑（↑↓←→/空格/Z 默认，Input System rebinding，持久化） | `TickKart/Assets/Scenes/Menu.unity`、`TickKart/Assets/Scripts/UI/*` | 改键后重启仍生效；大厅/房间/游戏三界面独立切换；完整大厅与历史战绩可查看 |
| S6-5 | 手感打磨：相机（FOV 随速、轻微抖动）、打转/漂移/命中的粒子与音效（可选加分） | — | 录屏观感达标 |
| S6-6 | 演示物料：2 分钟演示视频（双人联机+道具命中+回放）、README 动图/截图、面试可讲的架构图 | `README.md`、`docs/` | 成片与文档入库 |
| S6-7 | 多赛道扩展（不着急，S6 再做）：当前 `track01` 为占位图、缺少标准 U 型弯/180° 发卡弯，S6 新增多张地图（至少包含标准 U 型弯及长直道/连续 S 弯等不同线形）；补多图接入：导出工具支持多赛道、打包全部 `shared/tracks/*.json`、房间选图并下发 `race_start.track`、客户端按 track id 加载渲染、bot/smoke 参数化 track 路径；每张新图配套 S3 道具箱点位与 S6 视觉场景 | `TickKart/Assets/Scripts/TrackAuthoring/*`、`shared/tracks/<id>.json`、`server/service/rules/track.lua`、`server/deploy/build.sh`、`TrackData.cs` | 至少 2 张新图可选并跑通模拟/渲染，含标准 U 型弯；`track01` 保持可用 |

---

## 阶段间固定流程（每阶段开始前执行）

1. 基于设计文档 §6 与本文档的「spec 展开时需敲定」清单，写正式 spec → `docs/superpowers/specs/<date>-<stage>-design.md`，用户审阅。
2. 用 writing-plans 生成该阶段实施计划（**自 S3 起计划只写任务拆分、接口、行为约束与验证标准，不预写完整代码**；S2 为最后一份完整代码粒度计划）→ `docs/superpowers/plans/<date>-<stage>.md`，用户审阅。
3. 逐任务执行：每任务完成后汇报 + 等用户指令；阶段末跑 DoD 验收 → 验收报告入 `docs/superpowers/reports/`。
4. 验收通过后进入下一阶段。
