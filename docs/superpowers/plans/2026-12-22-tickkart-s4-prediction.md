# TickKart S4「客户端预测与校正」实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 在 S2/S3 基础上实现 S4 客户端预测与校正：协议 v4（输入 tick 语义改为服务器 tick 调度键，字节布局不变）；服务端 `room.lua` 每槽 64 帧输入环、按 tick 消费与 `last_input_tick` 语义、`race_start.tuning`、`tuning_update` 广播与 `input_stats` 诊断；客户端 `NetClock`（时钟/RTT/lead/漂移）、`Predictor`（状态/输入环、回滚重放、0.5 m 平滑/瞬移阈值、Follow 受击跟随）、`NetworkRunner` 预测推进与视图/HUD/小地图/相机/autopilot 接线、F1 `NetStatsPanel` 与日志字段；bot/`dod_s2.py`/`dod_s3.py` 的 tick 化输入与 `--rounds` 多局；10 分钟延迟/丢包端到端验收。

**Architecture:** 服务端仍是唯一权威，仅把 `on_inputs` 从「取最后一帧」改为「逐帧写入 64 槽环形缓冲（tag = tick % 64）」、`tick()` 在道具与 `sim_step` 之前消费 `tag == T` 的帧（缺失沿用上一帧内容并置 `tick = T` 记入 `dup`），活跃车快照 `last_input_tick` 恒等于快照 tick；正常 `race_start` 带 27 字段 `tuning`，观战不带，hotfix `tuning_update` 经 room 广播给成员。客户端新增独立纯 C# `NetClock`（由 30 Hz 快照估 server tick offset、RTT lead 防抖与 60 s 漂移窗口）与 `Predictor`（72 B `KartState` × 64 帧状态环 + 4 B 量化输入 × 64 帧输入环，经 `SimNative.SimStep` n=1 预测本机，收到快照后回滚到同号帧并重放未确认输入，`|e|` 三档阈值校正，受击 `Flags & 0x70` 进入 Follow 按 delay-0 快照采样显示并待恢复后重放）。`NetworkRunner` 只做接线：每渲染帧按 `TargetPredTick = EstimatedServerTick + lead` 追赶（每帧最多 4 步、`lag>16` 暂停等 `Resync`），`SelfView` 统一驱动本机渲染/HUD/小地图/相机/autopilot；`NetStatsPanel`（`NetStatsModel` + `OnGUI`）由 F1 开关。

**Tech Stack:** C++17（simcore、googleTest）、Lua 5.4 + skynet（server）、Unity 6 + C# + Input System（客户端）、Python 3（smoke/验收脚本）、CMake/Ninja。

**设计依据（实现细节以 spec 为准）：** `docs/superpowers/specs/2026-12-22-tickkart-s4-prediction-design.md`

## Global Constraints

- 固定 tick 30 Hz、`TickDt = 1/30 s`；快照 30 Hz 全量；坐标系 Y-up 左手系、米、弧度；`forward = (sin yaw, cos yaw)`。
- 服务器权威：位置/速度/碰撞/进度/名次/道具/受击仍由服务端计算；客户端预测只影响本机表现与输入 tick tag，不改变发送的输入内容与服务端规则。
- `sim_core` 双端同源：客户端预测只通过 `SimNative.SimStep` 调 `simcore.dll` 的 `sim_step`（n=1、单线程、同浮点顺序、同 `TickDt`），不改 `simcore` 物理/道具逻辑。
- 所有二进制结构小端、`pack(1)`；C++/Lua/C# 三端字节一致；协议版本号三端一致（`TC_VERSION = 4`）。
- 文档/脚本/日志中禁止写入真实公网 IP、SSH 凭据、主机名、本机用户名/内网 IP（用占位符）；不写死本机绝对路径。
- 提交规范 `feat/fix/test/docs/chore:`；不自动 commit/push，等用户明确指令；未得到用户逐任务确认前不自动连续推进后续任务。S4 的 spec/plan/验收报告**不加入 `.gitignore`**，随任务提交（仅用户明确指示 commit 时）。
- **调试分工**：服务端运行期验证全部**由用户执行**——skynet 测试服务（`test_*.lua`）、`dod_s2.py`/`dod_s3.py`、`tools/bot` 联调、Unity 实机与 10 分钟验收、公网联调均标注「由用户执行」；实现方只做代码实现与编译类检查（`simcore` gtest、`server/luaclib` 构建、Windows `simcore.dll` 重编、Unity EditMode、`python3 -m py_compile`、本地 bot 编译）。
- Windows PowerShell 5.1 不支持 `&&`，用 `;` 分隔；WSL 命令统一 `wsl -d Ubuntu -- bash -lc "..."`；仓库 Windows 路径 `e:\pro\TickKart`（WSL 内 `/mnt/e/pro/TickKart`）。

**计划粒度约定（用户要求）：** 自 S3 起，实施计划**只写任务拆分、文件清单、接口契约、行为约束与验证标准，不预写完整实现代码**。各 Task 的「行为约束」给出实现必须满足的精确规则与不变量；「验证标准」给出失败/通过的可观察证据。完整字段表、格式串、公式、时序见 spec 对应章节。

**标准验证命令（下文引用时用简称）：**

- **GTEST 构建+运行**（WSL，仓库根）：
  `wsl -d Ubuntu -- bash -lc "cd /mnt/e/pro/TickKart && cmake -S simcore -B simcore/build -G Ninja && cmake --build simcore/build && ./simcore/build/tests"`
  （可按用例过滤：`./simcore/build/tests --gtest_filter='Protocol*'`）
- **LUACLIB 构建**（WSL，仓库根）：
  `wsl -d Ubuntu -- bash -lc "cd /mnt/e/pro/TickKart && cmake -S server/luaclib -B server/luaclib/build -G Ninja && cmake --build server/luaclib/build"`
- **WIN-DLL 重编**（PowerShell，仓库根）：`powershell -ExecutionPolicy Bypass -File native_build/build_windows.ps1`
- **BOT 构建**（PowerShell，仓库根）：`cmake -S tools/bot -B tools/bot/build -G Ninja; cmake --build tools/bot/build`
- **PY-COMPILE**（WSL，仓库根）：`wsl -d Ubuntu -- bash -lc "cd /mnt/e/pro/TickKart && python3 -m py_compile tools/smoke/dod_s2.py tools/smoke/dod_s3.py"`
- **LUA 测试（由用户执行）**（标准 test 命令，`<name>` 为测试服务名、`<标记>` 为期望输出）：
  `wsl -d Ubuntu -- bash -lc "cd /mnt/e/pro/TickKart && sed 's/start = \"main\"/start = \"<name>\"/' server/etc/config > /tmp/config.<name> && (cd server && timeout 30 ./skynet/skynet /tmp/config.<name> 2>&1 | tee /tmp/<name>.log); grep -q '<标记>' /tmp/<name>.log"`
- **PY 脚本（由用户执行）**（WSL，仓库根）：`wsl -d Ubuntu -- bash -lc "cd /mnt/e/pro/TickKart && python3 tools/smoke/<script>.py"`
- **UNITY EDITMODE**：通过 Unity MCP `run_tests`（EditMode，可按类/测试过滤）或 Unity CLI `-runTests`；记录通过/总数。

> 说明：实现方只执行构建/gtest/EditMode/编译类检查与本地文件校验；任何需要启动 skynet 服务、运行 Lua 测试服务、bot/dod 联调或实机/10 分钟验收的步骤均为「**由用户执行**」，实现完成后向用户报告待跑命令并等待其反馈结果。

---

## 文件结构总览

```
shared/
└── vectors/golden.json                 # Task 1：header 样本版本字节 03→04（其余不变）
simcore/
├── include/simcore/protocol.h          # Task 1：TC_VERSION 4（仅宏，布局不变）
├── src/protocol.cpp                    # 不变（使用 TC_VERSION 宏）
└── tests/test_protocol.cpp             # Task 1：版本断言 4
server/
├── service/udp_rt.lua                  # Task 1：VER=4（L10）+ 注释 ver(4)（L2）
├── service/room.lua                    # Task 2：输入环/按 tick 消费/input_stats/race_start.tuning/tuning_update 广播/清理
├── test/test_stub_push.lua             # Task 2 新增：捕获 push 并转发给测试 runner 的假成员/助手
├── test/test_room_inputs.lua           # Task 2 新增：输入按 tick 消费、边界、回绕、复位与 tuning 广播测试
├── test/test_room.lua                  # Task 2：race_start.tuning 断言 / 观战不带 tuning
└── test/test_room_items.lua            # Task 2：send_input 适配瞄准未来 5 个 tick 冗余
tools/
├── bot/main.cpp                        # Task 3：est_tick + 5 帧冗余 + --rounds 多局 + 版本 4
├── smoke/dod_s2.py                     # Task 3：est_tick + 5 帧冗余 + VER=4 + keepalive 30Hz 节流
└── smoke/dod_s3.py                     # Task 3：同上
TickKart/Assets/
├── Scripts/Net/Protocol.cs             # Task 1：Version = 4
├── Scripts/Net/UdpRt.cs                # Task 4：新增只读 TxSeq / LastAckedSeq
├── Scripts/Net/NetClock.cs             # Task 5 新增：时钟/RTT/lead/漂移
├── Scripts/Sim/TuningConfig.cs         # Task 4 新增：27 字段默认值/校验/108B 打包
├── Scripts/Sim/Predictor.cs            # Task 6 新增：状态环/输入环/回滚重放/视觉偏移/Follow
├── Scripts/Sim/SimNative.cs            # 不改（复用 SimStep）
├── Scripts/Interp/SnapshotBuffer.cs    # Task 4：新增 SampleServerTime（不改 Sample 行为）
├── Scripts/Game/TrackData.cs           # Task 4：新增 BuildBlob() TKT1
├── Scripts/Game/NetworkRunner.cs       # Task 8/9：预测接线 + 视图/HUD/autopilot/面板/日志
├── Scripts/Dev/NetStatsPanel.cs        # Task 7 新增：NetStatsModel + F1 面板
└── Tests/EditMode/
    ├── ProtocolGoldenTests.cs          # Task 1 版本断言 4；Task 4 追加 race_start tuning JSON 解析用例
    ├── TuningConfigTests.cs            # Task 4 新增
    ├── TrackBlobTests.cs               # Task 4 新增
    ├── SnapshotBufferTests.cs          # Task 4 追加 SampleServerTime 用例
    ├── NetClockTests.cs                # Task 5 新增
    └── PredictorTests.cs               # Task 6 新增
docs/
├── specs/2026-12-22-tickkart-s4-prediction-design.md   # Task 1：§10 补录 udp_rt.lua 与 test_stub_push.lua
├── plans/2026-12-22-tickkart-s4-prediction.md          # 本文件（随任务提交，不 ignore）
└── reports/2026-12-22-s4-acceptance.md                 # Task 10 产出（不 ignore）
```

依赖顺序：Task 1（协议 v4）→ Task 2（服务端）与 Task 3（工具）可并行；Task 4（客户端基础层）依赖 Task 1 的 golden 约定但不依赖 Task 2/3；Task 5（NetClock）可与 Task 2/3/4 并行；Task 6（Predictor）依赖 Task 4（`TuningConfig`/`TrackData.BuildBlob`/`SimNative`）；Task 7（面板）无强依赖；Task 8（NetworkRunner 预测核心）依赖 Task 4/5/6（及 Task 2 的服务端语义）；Task 9（NetworkRunner 视图/统计/日志）依赖 Task 7/8；Task 10（验收与文档）依赖全部。建议按 1→2→3→4→5→6→7→8→9→10 顺序执行。

---

### Task 1: 协议 v4 与全端版本同步

**Files:**
- Modify: `simcore/include/simcore/protocol.h`
- Modify: `simcore/tests/test_protocol.cpp`
- Modify: `shared/vectors/golden.json`
- Modify: `TickKart/Assets/Scripts/Net/Protocol.cs`
- Modify: `TickKart/Assets/Tests/EditMode/ProtocolGoldenTests.cs`
- Modify: `server/service/udp_rt.lua`
- Modify: `docs/superpowers/specs/2026-12-22-tickkart-s4-prediction-design.md`（仅 §10 文件清单补录）

**Interfaces:**
- Consumes: 现有 `TC_MAGIC`/`TC_VERSION`/包头 16 B 编解码（`simcore/src/protocol.cpp` 使用宏，不改）；现有 `Protocol.EncodeHeader/DecodeHeader`；现有 `golden.json` header 样本；现有 `udp_rt.lua` 常量 `MAGIC, VER`。
- Produces（spec §2.1）:
  - `simcore/include/simcore/protocol.h`：`#define TC_VERSION 4`（布局/格式串/结构体尺寸不变）。
  - `TickKart/Assets/Scripts/Net/Protocol.cs`：`public const byte Version = 4;`。
  - `server/service/udp_rt.lua`：L10 `local MAGIC, VER = 0x544B, 4`；L2 注释 `ver(3)` → `ver(4)`。
  - `shared/vectors/golden.json`：`header.hex` 第 3 字节 `03` → `04`：`"4b54 04 00 01000000 00000000 efbeadde"`（其余样本不变）。
  - 测试断言：`simcore/tests/test_protocol.cpp` 版本断言 4；`ProtocolGoldenTests.cs` `Assert.AreEqual(4, Protocol.Version)`。
  - spec §10 文件结构补列：`server/service/udp_rt.lua`（VER=4）、`server/test/test_stub_push.lua`（Task 2 新增）。

**行为约束（spec §2.1）：**
- 只 bump 版本号：包头结构 `<HBBI4I4I4>` 16 B、输入 8 B `<I4bBBB>`、快照 v3 31 B/车与尾部 `box_mask/导弹/香蕉`、事件 12 B 全部布局不变。
- `udp_rt.lua` 收包入口 `ver ~= VER` 直接丢弃：旧 v3 包头（含 bot/smoke 旧版）被服务端丢弃，符合破坏性升级约定；服务端发出的包（hello 响应/snapshot 头）使用 `VER` 打包。
- `tools/bot/main.cpp` 与 `dod_s2.py`/`dod_s3.py` 的版本同步在 Task 3 完成（bot 经 `tc_encode_header` 使用宏自动取 4，无需手改常量）；本 Task 不修改 `server/test/test_race.lua`/`test_core.lua`（经核对无版本断言，无需改）。
- `simcore/src/protocol.cpp` 保持不动；`test_protocol.cpp` 中「旧版本包被拒绝」类用例改为用 `TC_VERSION - 1` 或其它非法版本号构造（不写死 3）。

**Steps:**
- [ ] Step 1: 更新失败测试与黄金样本：`test_protocol.cpp` 版本断言改 4（旧版本拒绝用例用非当前版本号构造）；`ProtocolGoldenTests.cs` `Protocol.Version` 断言改 4；`shared/vectors/golden.json` header 样本第 3 字节改 `04`。
- [ ] Step 2: 确认失败：GTEST `--gtest_filter='Protocol*'` 失败；UNITY EDITMODE `ProtocolGoldenTests` 失败（当前实现版本仍为 3）。
- [ ] Step 3: 实现：`protocol.h` `TC_VERSION 4`；`Protocol.cs` `Version = 4`；`udp_rt.lua` `VER = 4` 与顶部注释 `ver(4)`；spec §10 文件清单补录 `server/service/udp_rt.lua` 与 `server/test/test_stub_push.lua`。
- [ ] Step 4: 验证通过：
  - GTEST 全绿（至少 `Protocol*` 与全量）。
  - UNITY EDITMODE `ProtocolGoldenTests` 全绿且既有 EditMode 用例全绿。
  - 检索确认三端版本一致：`simcore/include/simcore/protocol.h`、`TickKart/Assets/Scripts/Net/Protocol.cs`、`server/service/udp_rt.lua` 均为 4；`shared/vectors/golden.json` header hex 第三字节为 `04`。
- [ ] Step 5: 汇报并等指令（建议提交信息：`feat: bump protocol version to 4 across simcore, client and udp relay`）。

---

### Task 2: 服务端输入环、按 tick 消费、`input_stats`、`race_start.tuning` 与 `tuning_update` 广播

**Files:**
- Modify: `server/service/room.lua`
- Create: `server/test/test_stub_push.lua`
- Create: `server/test/test_room_inputs.lua`
- Modify: `server/test/test_room.lua`
- Modify: `server/test/test_room_items.lua`

**Interfaces:**
- Consumes: `room.lua` 现有状态表（`karts/slot_of/index/slot_input/spectator/offline/abandoned/finished`、`state/tick_count/race_slots/members`）、`broadcast/clear_race_data/maybe_start/on_inputs/tick/on_offline/on_leave/on_ready/on_finish_action`、`skynet.dispatch("lua")` 自定义命令分发；`rules.race.TUNING_FIELDS/validate_tuning/pack_tuning`、`rules.tuning`；`agent.lua` 对 `push` 的 JSON 编码（广播结构须可被 `json.encode` 序列化）；`test_room_items.lua` 的 v3 快照解码与 4 个 stub（`test_stub_hotfix`/`test_stub_udp`/`test_stub_kcp`/`test_stub_room_mgr`）与 `test_bootstrap` 成员模式。
- Produces（spec §2.2-§2.4、§3.1-§3.4）:
  - `room.lua` 每槽状态：`input_buf[s]`（容量 64 的槽表，按 `tk % 64` 索引；每槽 `{tick, steer, throttle, brake, buttons, valid}`，存原始量化值 i8/u8）、`slot_consumed[s]`、`slot_dup[s]`、`slot_buffered[s]`；保留 `slot_input[s]`（浮点生效输入 `{steer, throttle, brake, buttons, tick}`）。
  - `on_inputs(pid, body)` 逐帧写入输入环（规则见下）。
  - `tick()` 新增按 tick 消费阶段（规则见下）。
  - `clear_race_data`/`maybe_start`/`on_offline`/`on_leave` 清理输入环与计数（规则见下）。
  - `maybe_start` 的正常 `race_start` push 增加 `tuning = current_tuning`（27 字段表）；`on_ready` Racing 中观战与 `on_finish_action` 观战两处 `race_start` **不带** `tuning`。
  - `tuning_update` 命令处理：现有更新 `current_tuning`/`tuning_blob` + `ROOM_TUNING_UPDATE` 日志之后，向房内所有成员广播 `{ type = "tuning_update", tuning = current_tuning }`（`broadcast`；无成员时忽略；非比赛期同样广播；不改 `state`）。
  - `input_stats` 命令：`return { slots = { { slot = i-1, consumed = slot_consumed[i], dup = slot_dup[i], buffered = slot_buffered[i] } ... } }`（按槽 `1..n` 顺序，`slot` 0 基）。
  - 新测试 stub `server/test/test_stub_push.lua`：不注册 `skynet.register` 服务名；启动后 `skynet.send(owner, "lua", "stub_ready", "push")`；`skynet.dispatch("lua")` 收到 `cmd == "push"` 时向 owner `skynet.send(owner, "lua", "captured_push", skynet.self(), msg)` 转发，其余 cmd 忽略。
  - 新测试 `server/test/test_room_inputs.lua`（输出 `ROOM_INPUTS_TEST_OK`）。

**行为约束（spec §2.2-§2.4、§3.1-§3.5）：**

*输入环数据结构与语义（spec §3.1）：*
- 每槽 `input_buf[s]` 为 64 槽数组/映射，槽下标 `idx = tk % 64`（`0..63`；Lua 表可用 0 基键或数组，实现须严格按 `tk % 64` 存取，不得用 `1..64` 偏移错位）。
- 槽字段 `{ tick, steer, throttle, brake, buttons, valid }`：`tick` 为 u32 原始 tag；`steer` 为原始 i8（-127..127）、`throttle/brake/buttons` 为原始 u8；`valid = true` 表示该槽已有有效帧；初始 `input_buf[s]` 可为空表（取不到即无效）。
- `slot_consumed[s]`：最近已消费 tick（整数，初始 0；`clear_race_data`/清槽复位 0）。
- `slot_dup[s]`：累计「缺失重复补齐」次数（初始 0）。
- `slot_buffered[s]`：当前环中 `valid` 槽的数量：新写入一个原 `invalid` 槽时 `+1`；对已 `valid` 槽覆盖（同 tick 或不同 tick）不增不减；消费阶段不删除环项、不减计数；只有 `clear_race_data`/`maybe_start`/`on_offline`/`on_leave` 等槽位重置时归 0。
- `slot_input[s]` 仍是生效输入浮点表 `{ steer, throttle, brake, buttons, tick }`，供 `eff_inputs`/`karts[i].last_input_tick` 使用。

*`on_inputs(pid, body)`（spec §3.2）：*
1. 保留现有全部前置守卫（顺序不变）：非本局参赛者（`slot_of[pid]` 空）返回；无 `index[pid]`/离线/观战/已离场（`abandoned`）返回；已完赛（`finished`）返回。
2. `local count = body:byte(1)`；`if not count or count < 1 or count > 8 or #body < 1 + count * 8 then return end`（`count == 0`、`count > 8`、截断包均整包忽略，不修改任何槽/计数）。
3. 从偏移 2 开始循环 `count` 次，每次 `string.unpack("<I4bBBB", body, pos)`（u32 tk、i8 steer、u8 throttle、u8 brake、u8 buttons）。逐帧判定（注意使用循环内最新 `slot_consumed[s]`，本函数不推进 `slot_consumed`）：
   - `tk <= slot_consumed[s]` 或 `tk > slot_consumed[s] + 64` → 丢弃该帧（继续下一帧，不影响其它帧）；
   - `idx = tk % 64`；取槽 `buf = input_buf[s][idx]`；若 `buf and buf.valid and buf.tick > tk` → 丢弃（旧帧不得覆盖同槽更新的帧）；
   - 否则写入/覆盖该槽：`{ tick = tk, steer = steer, throttle = throttle, brake = brake, buttons = buttons, valid = true }`；若该槽原不存在或非 valid 则 `slot_buffered[s] += 1`；若原 valid 且 `buf.tick == tk` 或 `buf.tick < tk` 覆盖则不改变 `slot_buffered`。同 tick 多次到达以最新到达内容为准。
- 不得在 `on_inputs` 做浮点换算（浮点换算只在 `tick()` 消费时做）；不得新增每 tick 日志。

*`tick()` 消费阶段（spec §3.3）：*
- 位置：在 `tick()` 的 `T = tick_count + 1`（现有 `ev_tick` 计算）与 `active_mask` 计算之后、现有 `old_rank[i] = karts[i].rank or i` 与 `karts[i].last_input_tick = slot_input[i].tick` 以及 `eff_inputs` 构造**之前**执行。
- 对 `active_mask` 内每个槽位 `s`（`active_mask` 现有口径：未 `abandoned` 且未 `finished`；若现实现是布尔数组/集合按现有表示遍历）：
  - `T` 为该 tick 号（与 `ev_tick` 相同，等于快照 tick）；`idx = T % 64`；取 `buf = input_buf[s][idx]`；
  - 若 `buf and buf.valid and buf.tick == T`：`slot_input[s] = { steer = clamp(buf.steer / 127, -1, 1), throttle = buf.throttle / 255, brake = buf.brake / 255, buttons = buf.buttons, tick = T }`（浮点换算口径与 spec §3.3/§5.4 一致：`clamp(i8/127, -1, 1)`、`u8/255`；Lua 除法产生双精度浮点，`sim_step` 前按现有 `race.pack_inputs`/调用方式转为 f32，与 C# `q.Steer / 127f` 在 30Hz 物理下等价）；
  - 否则（槽无效或 `buf.tick ~= T`，含缺失/迟到）：保留 `slot_input[s]` 原 `steer/throttle/brake/buttons`，仅置 `slot_input[s].tick = T`；`slot_dup[s] = slot_dup[s] + 1`；
  - 无论命中或缺失：`slot_consumed[s] = T`。
- 非 `active_mask` 槽（finished/abandoned/观战/离线/离场）：不消费、不修改 `slot_input`、不改 `slot_consumed/dup/buffered`（沿用现有零输入/滑行逻辑）。
- 既有 `for i = 1, n do karts[i].last_input_tick = slot_input[i].tick end` 保持：活跃车每帧恒等于快照 tick；非活跃车保持冻结值（清槽后为 0）。
- `coasting` 分支（全员完赛滑行）整体不消费、不改输入环/计数（现有 `coast_input` 逻辑不变）。
- 道具按钮边沿检测继续使用 `eff_inputs`（消费后的输入），现逻辑不变。
- 消费不删除环项（`input_buf[s][idx]` 保留原值；后续由新写入覆盖）；`slot_buffered` 不在消费时减少。

*复位（spec §3.4）：*
- `clear_race_data()`：与现有字段一起复位 `input_buf, slot_consumed, slot_dup, slot_buffered = {}, {}, {}, {}`。
- `maybe_start` 每人初始化槽位处（现有 `slot_input = {steer=0,throttle=0,brake=0,buttons=0,tick=0}` 附近）：清该槽 `input_buf[s] = {}`、`slot_consumed[s] = 0`、`slot_dup[s] = 0`、`slot_buffered[s] = 0`。
- `on_offline`、`on_leave` 清该槽 `slot_input` 的位置同步清该槽 `input_buf[s]` 与三项计数为初始值。

*`race_start.tuning` 与 `tuning_update` 广播（spec §2.4）：*
- `maybe_start` 的正常 `race_start` push 消息增加字段 `tuning = current_tuning`（27 个字段全量，键名与 `TUNING_FIELDS` 一致，值类型保持 `current_tuning` 表内数值）；其它字段（`type/track/slot/timeout_s`）不变。
- `on_ready` 中 Racing 内观战 `race_start`、`on_finish_action` 中完赛观战 `race_start`（`spectator=true`）**不加** `tuning` 字段。
- `tuning_update` 命令处理中，在 `if type(t) == "table"` 成功更新 `current_tuning`/`tuning_blob` 并记录 `ROOM_TUNING_UPDATE` 后：`if #members > 0 then broadcast({ type = "tuning_update", tuning = current_tuning }) end`（使用现有 `broadcast`：遍历 `members` 发 `skynet.send(m.pid, "lua", "push", msg)`，含离线成员按现有 `broadcast` 口径；`agent.lua` 层用 JSON 编码，嵌套的 `tuning` 表可序列化）；不修改 `state`；`tuning_update` 载荷非表时仍忽略不广播。
- `input_stats` 命令：在 dispatch 中 `elseif cmd == "input_stats" then skynet.ret(skynet.pack({ slots = ... }))`；对 `i = 1, n`（本局参赛槽位数，现有 `n`/`race_slots` 口径，与 `karts` 槽一致）输出 `{ slot = i - 1, consumed = slot_consumed[i] or 0, dup = slot_dup[i] or 0, buffered = slot_buffered[i] or 0 }`。非 Racing 状态返回全 0 槽表（不报错）。

*新测试 `server/test/test_room_inputs.lua`（spec §8.3 7 项；运行期由用户执行）：*
- 结构仿 `test_room_items.lua`：runner 自身（`me`）为成员（slot0，经 `broadcast` 直接收 `push`）＋ 1 个 `test_stub_push` 成员（slot1，`skynet.newservice("test_stub_push", me)` 启动前传入 owner 参数；注意现有 `test_stub_hotfix` 等用 `skynet.newservice("test_stub_hotfix", me)` 传参，`skynet.start` 内以 `...` 取 owner）。同时启动 `test_stub_hotfix`/`test_stub_udp`/`test_stub_kcp`/`test_stub_room_mgr` 与 `test_stub_push`，等 5 个 `stub_ready`（`"hotfix"`/`"udp_rt"`/`"kcp_rt"`/`"room_mgr"`/`"push"`）。
- runner `dispatch("lua")` 处理：`push`（自身为成员：记录最新 `race_start`/`tuning_update`/`room_state`）；`captured_push`（stub 转发：按来源 pid 记录其收到的 `tuning_update`）；`udp_snapshot`（复用 `test_room_items.lua` 的 v3 `decode_snapshot` 解码，存入 `snaps`；v4 布局不变）；`kcp_send`（可选忽略/记录）；`hotfix_unsub`/`room_empty`/`stub_ready`。
- 进房：`skynet.newservice("room", "room_inputs_test")`；`enter` me（token 3001）、push stub（token 3002）；均 `skynet.send(room,"lua","ready",pid,true)`；`skynet.sleep(330)` 等进 Racing；断言 `info.state == "Racing"`、正常 `race_start` 带 `tuning`。
- 辅助函数：`stats()` 调 `skynet.call(room, "lua", "input_stats")` 返回 `slots`；`stats_of(slot)`；`wait_for.fn(pred, max_cs, what)`（沿用 `wait_fn`）；`latest_snap()` 取 `snaps[#snaps]`；`wait_snap_tick_ge(t)` 用 `wait_fn` 等最新解码快照 `tick >= t`。
- 用例 1（无输入默认）：等首帧快照后连续取若干帧（至少 2 帧间隔）：断言每帧所有活跃车 `karts[id].last_input_tick == snap.tick`；在任一稳定点 `st0 = stats_of(0)` 断言 `consumed >= 最新撞见的 snap.tick`、`consumed` 单调（两次采样 `c2 >= c1`）、未命中前 `dup == consumed`、`buffered == 0`（未发送任何输入）。
- 用例 2（单帧命中与沿用）：记 `c0 = stats_of(0).consumed`（或 `max(consumed, 最新快照tick)`）取 `X = c0 + 3`（确保 `X > consumed` 且 `<= consumed+64`）；发送 slot0（`me` pid）单帧 `body = string.pack("<B", 1) .. string.pack("<I4bBBB", X, 0, 255, 0, 0)`（`throttle=255`）；`wait_snap_tick_ge(X)`：检查解码快照序列中 `tick < X` 的帧（自发送起）slot0 `speed == 0`（若等待已过 X 则改断言「首个 `tick >= X` 帧之前已有帧为 0」或发送前记录 `c0` 并从发送后第一帧起检查 `tick < X → speed==0`）；`tick >= X` 的首帧 `speed > 0`；等 `stats.consumed >= X + 2` 后 `st = stats_of(0)`：`dup == consumed - 1`（X 命中不记 dup），且后续快照（未再发输入）速度持续增加/保持 >0（沿用上一帧内容）；`buffered >= 1`（环项保留）。
- 用例 3（同 tick 重发覆盖）：用 slot1（push stub pid，静止无输入）：`Y = stats_of(1).consumed + 5`；先发 `body` 单帧 `(Y, 0, 255, 0, 0)`，紧接发 `(Y, 0, 0, 0, 0)`（同 tick 覆盖）；`wait_fn` 等 `stats_of(1).consumed >= Y + 2`；断言自发送后 `tick >= Y` 的快照 slot1 `speed == 0`（生效内容为全零），`dup == consumed - 1`（Y 视为命中帧），且 `buffered` 不为负/环项合法。
- 用例 4（边界丢弃）：对 slot1（先记录基线 `b0 = stats_of(1)`，并等静止稳定）：
  - `count = 9`：`body = string.pack("<B", 9) .. 9×string.pack("<I4bBBB", consumed+1+i, 0, 255, 0, 0)`（i=0..8）；发送后等若干 tick，断言 slot1 速度保持 0、`dup == consumed - 1`（仍只有用例 3 的 Y 命中；无新增命中）、`buffered <= 1`（未因整包写入增长）；
  - 截断包：`count=2` 但 body 仅 1 帧（`#body == 1+8`）、`count=0`（`string.pack("<B", 0)`）发送后同上不命中；`count=1` 且体长不足（如 5 字节）也不命中；
  - 旧帧 `tk <= consumed`：发单帧 `(stats_of(1).consumed, 0, 255, 0, 0)`（取发送前 `consumed`，若期间推进可能变为旧帧；更稳：先 `c = stats_of(1).consumed`，发 `tk = c`，立即再查 `stats`，断言 `buffered` 不因此增且不产生命中——若 `consumed` 仍等于 c 则必丢弃；为避免竞态，先 sleep 2cs 让服务端消费几 tick 后再发 `tk = c_early < consumed`）；断言无新增命中、`buffered` 不变；
  - 过远帧 `tk = stats_of(1).consumed + 65`：单帧全油门；发送后立即查 `stats` 断言 `buffered` 不增（被丢弃）；等 2 tick 断言无命中迹象（slot1 speed 仍 0、`dup == consumed - 1`）。
- 用例 5（环回绕）：对 slot1：`c = stats_of(1).consumed`；`Z = c + 64`；发送单帧 `(Z, 0, 255, 0, 0)`；立即查 `stats` 断言 `buffered` 比之前增加 1（环写入成功，且 Z 与 `c` 同 `%64` 槽）；`wait_fn(..., 600, "ring wrap")` 等 `stats_of(1).consumed >= Z + 2`（约 64 ticks ≈ 2.2 s，timeout 需 ≥ 600 cs）；检查等待期间快照：`tick < Z` 的 slot1 `speed == 0`；`tick >= Z` 的 slot1 `speed > 0`；`stats_of(1)`：`dup == consumed - 1`（已知 slot1 共 2 次命中：Y 与 Z；之前均无其它命中，若 Y 位于本轮之前已计入基线则按「相对基线」推导：以用例 5 开始前 `b = stats_of(1)` 记录 `dup0/consumed0`，发送 Z 后到 `consumed >= Z+2` 时断言 `(dup - dup0) == (consumed - consumed0) - 1` 且精确差值；实现时以进入用例 5 的基线做差，避免依赖历史命中数）。
- 用例 6（复位）：对 slot1 先 `skynet.send(room, "lua", "offline", pids_stub)` → `skynet.sleep(2)` → 断言 `stats_of(1)` 的 `consumed == 0 and dup == 0 and buffered == 0`（其余槽不受影响，slot0 的 `consumed > 0`）；再 `skynet.send(room, "lua", "leave", pids_stub)` → `skynet.sleep(2)` → 断言 `stats_of(1)` 三项仍为 0；同时 `on_leave` 后快照 n 减少（只剩 slot0 活跃；slot1 若仍在 karts 数组中则其 `last_input_tick == 0`）。
- 用例 7（`tuning_update` 广播）：复制默认 tuning 表（遍历 `require("rules.race").TUNING_FIELDS`，从 `require("rules.tuning")` 取 27 值），修改 `MAX_SPEED = 25.5`、`BOOST_TIME = 1.25`（保持合法）；`skynet.send(room, "lua", "tuning_update", t)`（dispatch 签名与现有 `local t = ...` 一致）；`wait_fn` 等 runner 自身收到 `tuning_update` 且 push stub 的 `captured_push` 也收到 `tuning_update`（两者都来自 `broadcast`）；断言两成员收到的 `msg.type == "tuning_update"`、`msg.tuning` 为表且 27 个字段逐项 `math.abs(msg.tuning[f] - t[f]) < 1e-6`（值一致）；断言 `skynet.call(room, "lua", "info").state == "Racing"` 不变。
- 结束：`skynet.send(room, "lua", "leave", me)`；`skynet.sleep(3)`；输出 `skynet.error("ROOM_INPUTS_TEST_OK", ...)`；`skynet.exit()`。全过程不得修改 `server/service/rules/tuning.lua` 等文件。

*适配 `server/test/test_room.lua`：*
- 正常 `race_start` 断言处追加：`last_race_start.tuning` 为 table，遍历 `require("rules.race").TUNING_FIELDS` 或 `require("rules.tuning")` 的 27 个字段与 `last_race_start.tuning` 逐项 `==`（同源表，容差 `1e-6` 即可）。
- 观战 `race_start` 断言处追加：`last_race_start.tuning == nil`（不带 tuning）。
- 现有「观战/非成员输入被忽略」发送的 body（`count=1` 单帧）仍有效（守卫直接返回），无需改。

*适配 `server/test/test_room_items.lua`：*
- `send_input(pid, buttons)` 改为瞄准未来 5 个连续 tick 的冗余包：
  - 维护单调不重叠的目标区间：每次调用前取 `base = max(最新解码快照 snap.tick（snaps[#snaps] 若存在，否则 0）, input_floor)`（`input_floor` 初值 0）；`target = base + 1`；发送帧为 `target .. target + 4`（5 帧、旧→新，全部同输入 `steer=0, throttle=0, brake=0, buttons=buttons or 0`）；发送后 `input_floor = target + 4`。
  - 约束原因：两次调用（如 `send_input(pid, 2)` → 等待事件 → `send_input(pid, 0)`）若用同一基准区间会在服务端消费前互相覆盖同 tick 槽导致按钮 2 从未生效；不重叠区间保证按钮 2 帧先被消费形成按下边沿，随后按钮 0 帧复位；`target` 距 `consumed` 不超过 5 帧（远小于 64 窗口），且 `base` 至少为最新快照 tick（`> consumed`）。
  - 打包：`local parts = { string.pack("<B", 5) }`，循环 5 帧 `parts[#parts+1] = string.pack("<I4bBBB", tk, 0, 0, 0, buttons or 0)`；`body = table.concat(parts)`；`skynet.send(room, "lua", "inputs", pid, body)`。
  - 其余断言、等待逻辑、事件计数、快照解码全部保持；`last_input_tick == 快照 tick` 相关断言应继续通过。

**Steps:**
- [ ] Step 1: 先改测试（失败前置）：新建 `test_stub_push.lua`、`test_room_inputs.lua`（覆盖上述 7 项）；更新 `test_room.lua`（tuning 断言/观战不带）与 `test_room_items.lua`（新 `send_input`）。
- [ ] Step 2: 实现 `room.lua` 改动（输入环写入/消费/清理、`maybe_start` tuning、`tuning_update` 广播、`input_stats`）。
- [ ] Step 3: 本地静态检查：`luac -p`（或 `lua5.4 -e 'assert(loadfile(...))'` 经 WSL 若有）确认 Lua 语法通过；核对 `room.lua` 中所有 `slot_input` 清理点（`clear_race_data`/`maybe_start`/`on_offline`/`on_leave`）同步清理了环与计数。
- [ ] Step 4: 运行期验证 **由用户执行**（标准 LUA 测试命令）：
  - `test_room_inputs` → `ROOM_INPUTS_TEST_OK`；
  - `test_room` → `ROOM_TEST_OK`；
  - `test_room_items` → `ROOM_ITEMS_TEST_OK`；
  - 顺带 `test_race` → `RACE_TEST_OK`、`test_core` → `CORE_TEST_OK`（确认无回归）。
- [ ] Step 5: 汇报并等指令（建议提交信息：`feat: server tick-indexed input ring, input_stats and tuning broadcast`）。

---

### Task 3: bot 与 `dod_s2.py`/`dod_s3.py` 的 tick 化输入、5 帧冗余与多局支持

**Files:**
- Modify: `tools/bot/main.cpp`
- Modify: `tools/smoke/dod_s2.py`
- Modify: `tools/smoke/dod_s3.py`

**Interfaces:**
- Consumes: `tools/bot/main.cpp` 现有 `Args/parse_args`（`host/udp_host/room/name/autopilot/track_path/tcp_port/throttle/steer/seconds/kcp_test/loss/delay_ms/finish_action`）、`tc_encode_input(out, cap, ticks, steer, throttle, brake, buttons, count)`（已支持多帧数组）、`tc_encode_header`（使用 `TC_VERSION` 宏，自动 v4）、`tcp_send_json/tcp_recv_json/tcp_wait_type/tcp_poll`、`RaceEvents`、`handle_packet`（解码 v3 快照并设置 `snap_tick`）、KCP on_msg 校验状态（`kcp_evt_count/gaps/dups/bad/last_seq`）、`BOT_SESSION`/`BOT_RACE_START`/`BOT_FINISH`/`BOT_RACE_END`/`BOT_DONE` 输出；`dod_s2.py`/`dod_s3.py` 的 `MAGIC, VER`、`UdpEnd`（`seq/tick/hello/input/pump`）、`Driver`、`pump_keepalive`、`drive_until`/`drive_race`。
- Produces（spec §8.1/§8.2）:
  - `tools/bot/main.cpp`:
    - `Args` 新增 `long rounds = 1;`；`parse_args` 识别 `--rounds N`（`N < 0` 报错并 `exit 2`；`0` = 无限直到 `--seconds`）。
    - 输入 tick 状态：`uint32_t est_tick = 0;` + 最近 5 帧输入环 `hist[5]`（字段 `tick, steer, throttle, brake, buttons`，旧→新，长度 `hist_len`）；30 Hz 发送周期：`est_tick++`、写入/追加环（保留最近 5 帧，同 tick 覆盖）、`tc_encode_input(out, cap, ticks, steers, throttles, brakes, buttons, hist_len)` 发送（最后一帧最新）。
    - 快照对齐：`handle_packet` 解析到快照 `snap_tick` 后：`uint32_t lead = clamp(floor(0.5 * rtt_ms / (1000.0/30.0) + 1e-6) + 2, 2, 8)`（无 RTT 估计时 `rtt_ms = 0` → `lead = 2`；本实现可固定用 `lead = 2` 并保留公式注释/常量），`est_tick = max(est_tick, snap_tick + lead)`。
    - `RaceEvents` 新增 `bool room_ready = false;` 与 `bool has_race_start = false;`（或 `race_start_body` 保存/解析 `slot/spectator/timeout_s`）；`tcp_poll` 新增处理：
      - `room_state`：若 body 含 `"state":"Ready"`（`json_str(body, "state") == "Ready"`）→ `ev.room_ready = true`；
      - `race_start`：解析 `slot`（`json_int`）、`spectator`（布尔）、`timeout_s`，保存供多局重开使用（不覆盖原有首局启动流程；首局仍可用 `tcp_wait_type("race_start")` 或统一走 `tcp_poll` 捕获，实现保持行为一致）。
    - 多局状态机（`rounds == 1` 默认行为不变：收到 `race_end` 退出）：
      - `rounds > 1` 或 `rounds == 0`：收到 `race_end` 不立即退出——记录本局 `ev.my_rank/my_laps/my_time_ms` 并检查本局 KCP 校验（若失败置 `kcp_any_fail = true` 并保留失败信息）；打印 `BOT_ROUND_END round=%d rank=%lld`（`round` 从 1 起）；**不重置 UDP 包头 seq/HELLO 绑定**（`udp_rt` 要求上行 seq 不递减，绑定保持）；进入局间等待：循环 `tcp_service` + `tcp_poll` + 继续 30 Hz 发送保持包（零输入，`est_tick++` 正常推进或保持发送；保持 `el` 计时），等 `ev.room_ready == true` → 发送 `{"type":"ready"}` 并 `ev.room_ready = false` → 等 `ev.has_race_start == true` → 重置本局状态 → 清 `ev.has_race_start`，回到主循环继续跑；
      - 每局重置（收到新 `race_start` 后）：`est_tick = 0`（下帧起被 `snap_tick+lead` 对齐）、`hist_len = 0`、`snap_tick = 0`、`last_snap_tick = 0`、`moved = false/have_pos = false/max_speed = 0`、`self_laps = 0/self_rank = 0`、`auto_item_ticks/auto_item_pulse` 清零、`RaceEvents` 本局字段重置（`race_end/finish_rank/...` 清为初始值，保留跨局累加统计如 `snap_rx/nk/pings/tcp` 若为累计——`BOT_DONE` 输出口径保持可读）、KCP 本局校验状态 `kcp_evt_count = 0/gaps = 0/dups = 0/bad = 0/prev_kcp_seq = 0/last_seq = 0`（首条 seq==1 判定重置）；打印 `BOT_RACE_START round=%d slot=%d`；
      - 退出条件：`rounds > 0 && rounds_done >= rounds` 或 `elapsed >= seconds`；`rounds == 0` 至少完成 1 局且全部完成局 KCP 校验通过、所有局 `my_rank > 0` 才视为成功；
      - 汇总输出：每局 KCP 校验通过则累计 `kcp_total_events += kcp_evt_count`；全部完成局通过时打印 `KCP_EVT_OK count=<累计> last_seq=<末局 last_seq>`；任局失败打印 `KCP_EVT_FAIL count=<累计> last_seq=<末局 last_seq> gaps=<累计> dups=<累计> bad=<累计>`；`BOT_DONE` 末尾追加 `rounds=%d`（既有字段顺序/命名不变）；退出码：全部成功 0，KCP 任一失败 3，`race_end` 未正常收到（`got_end` 失败）或超时未完成目标局数 3（单局保持原 `race_end`/`auto_track`/`old_ok` 判定）。
    - 版本/注释：文件内 v3 相关注释更新为 v4（编码仍走 `TC_VERSION` 宏）；核对 `--autopilot track` 自动用道具 gate 已是 `(flags & (0x10|0x40)) == 0`（等价 `(flags & 0x50) == 0`），若不符则改 `0x50`。
  - `tools/smoke/dod_s2.py` 与 `tools/smoke/dod_s3.py`:
    - `MAGIC, VER = 0x544B, 3` → `4`；文档字符串/注释中的 `v3`/`ver(3)`/`VER=3` 更新为 `v4`/`ver(4)`/`VER=4`。
    - `UdpEnd` 新增 `self.est_tick = 0` 与 `self.hist = []`（元素 `(tick, steer_i8, throttle_u8, brake_u8, buttons_u8)`，旧→新，最多 5 个）。
    - `input(steer, throttle, brake, buttons)`：`self.seq += 1`（UDP 包头 seq 保持不变口径）；`self.est_tick += 1`；量化 `st = max(-127, min(127, round(steer*127)))`、`th = max(0,min(255, round(throttle*255)))`（沿用现有量化实现）、`br`、`bt`；将 `(est_tick, st, th, br, bt)` 追加到 `hist`（同 tick 覆盖、仅保留最后 5 帧，旧→新）；payload = `struct.pack("<B", len(hist)) + b"".join(struct.pack("<I4bBBB", *e) for e in hist)`；`HDR_STRUCT.pack(MAGIC, VER, 0, self.seq, 0, self.th) + b"\x01" + payload` 发送（`self.seq` 每包递增；`tick` 字段不再单独自增，改用 `est_tick`）。
    - `pump()`（及 s3 对应解析快照处）：成功解析到快照 `snap_tick` 后 `self.est_tick = max(self.est_tick, snap_tick + 2)`（固定 lead = 2）。
    - `pump_keepalive`（两个脚本各自的循环）：把对 `d.u.input(0, 0, 0, 0)` 的调用按 30 Hz 节流：为每个 `Driver` 记录 `next_ka` 时间戳（`time.monotonic()` 或脚本已有 now 时钟），仅当 `now >= next_ka` 时才调用 `d.u.input(0, 0, 0, 0)` 并置 `next_ka = now + 1.0/30.0`；每次循环仍执行 `pump`/UDP 收包/TCP poll，不改变保活期间其它逻辑。原因：`pump_keepalive` 每 10 ms 调一次 `input()` 会让 `est_tick` 以约 3× 速率增长，快照 `max(est_tick, snap+2)` 无法拉回，输入 tag 超过服务端 `consumed+64` 窗口被全部丢弃。
    - 其它调用点（`drive_until`/`drive_race` 内 30Hz 发送、`hello`）不改语义；保持脚本最终输出 `DOD_S2_OK` / `DOD_S3_OK` 等既有标记不变。

**行为约束（spec §8.1/§8.2）：**
- 输入环发送固定为最近 5 帧（不足 5 帧时 `count = 实际帧数`），帧顺序按 tick 递增、最后一帧最新；tick 使用「预计服务器将消费的 tick」（`est_tick`），不再用本地递增的独立序号。
- 服务端 `udp_rt` 的包头 `seq` 必须跨局单调递增（多局不得重置 `seq`、不得重发 HELLO 覆盖绑定除非 `Open` 逻辑需要；bot 首局已 HELLO 后绑定保持）；`est_tick`/输入环/KCP 校验每局重置，UDP 包头 seq 不重置。
- bot `--rounds 1`（默认）与旧行为完全一致（收到 `race_end` 打印 `BOT_DONE ... race_end=ok` 后退出，退出码口径不变）。
- bot KCP 事件校验口径：每局首条事件 `seq == 1`、后续 `prev % 65535 + 1`、重复 seq 忽略不重复计、gaps/dups/bad 统计同现有实现；多局总计校验所有局均无 gaps/dups/bad。
- dod 脚本 `pump_keepalive` 的保活发送 30Hz 节流后，`est_tick` 增速与服务器 tick 一致；快照对齐 `max(est_tick, snap_tick + 2)` 始终保持在服务端窗口内。
- 不修改 `tools/smoke/check_track.py`。

**Steps:**
- [ ] Step 1: 修改 `tools/bot/main.cpp`（`--rounds`/`est_tick`+5 帧环/快照对齐/`room_state`+`race_start` 捕获/多局状态机与重置/汇总输出与退出码/注释 v4/核对 0x50 gate）。
- [ ] Step 2: 修改 `tools/smoke/dod_s2.py`、`tools/smoke/dod_s3.py`（`VER=4`、注释、`UdpEnd.est_tick/hist/input/pump`、`pump_keepalive` 30Hz 节流）。
- [ ] Step 3: 本地编译检查：BOT 构建通过（`cmake -S tools/bot -B tools/bot/build -G Ninja; cmake --build tools/bot/build`）；PY-COMPILE 通过（`dod_s2.py`/`dod_s3.py`）；确认 bot/smoke 包头版本为 4（bot 经宏、dod 常量 4）；检索无残留 `VER = 3`/`v3 快照` 误用。
- [ ] Step 4: 联调验证 **由用户执行**：
  - 单局 bot：`BOT_DONE ... race_end=ok` + `KCP_EVT_OK ...`，退出码 0；
  - 多局 bot：`--autopilot track --rounds 2`（以及 `--rounds 0 --seconds 60`）自动续局 ≥2 局，每局 `BOT_ROUND_END`，末局 `KCP_EVT_OK` 且 `BOT_DONE ... rounds=` 输出；
  - `dod_s2.py`（如 `all`）→ `DOD_S2_OK`（及既有分项标记）；`dod_s3.py` → `DOD_S3_OK`。
- [ ] Step 5: 汇报并等指令（建议提交信息：`feat: tick-indexed redundant inputs in bot and smoke drivers`）。

---

### Task 4: 客户端基础层（`UdpRt` 统计属性、`TuningConfig`、`TrackData.BuildBlob`、`SnapshotBuffer.SampleServerTime`）

**Files:**
- Modify: `TickKart/Assets/Scripts/Net/UdpRt.cs`
- Create: `TickKart/Assets/Scripts/Sim/TuningConfig.cs`
- Modify: `TickKart/Assets/Scripts/Game/TrackData.cs`
- Modify: `TickKart/Assets/Scripts/Interp/SnapshotBuffer.cs`
- Create: `TickKart/Assets/Tests/EditMode/TuningConfigTests.cs`
- Create: `TickKart/Assets/Tests/EditMode/TrackBlobTests.cs`
- Modify: `TickKart/Assets/Tests/EditMode/SnapshotBufferTests.cs`
- Modify: `TickKart/Assets/Tests/EditMode/ProtocolGoldenTests.cs`（追加 race_start tuning JSON 解析用例）

**Interfaces:**
- Consumes: `UdpRt` 现有 `_seqOut`/`Open`/`Poll` 中 `newestAck != 0` 的 RTT 估计分支、`SendInput` 签名（不变）；`MiniJson`（`Parse/AsObject/Num/Str`，数字一律 `double`）；`SimNative.TuningSize = 108`、`TrackHeaderSize = 24`、`TrackPointSize = 12`；`server/service/rules/race.lua` 的 `TUNING_FIELDS`（27 项顺序）与 `pack_tuning`（`string.pack("<"..string.rep("f",27))`，Lua double→f32 舍入）；`server/service/rules/tuning.lua` 27 默认值；`TrackData` 现有 `Points/Length/RoadWidth/CheckpointCount/Spawns` 与 `TrackSpawn{X,Z,Yaw,S}`；`SnapshotBuffer` 现有 `Sample`/`FillSingle/FillExtrapolated/FillInterpolated`/`MaxExtrapolateSec`/`RenderDelaySec`/`_serverOffset`/`NetworkWarning`/`LastRenderTime`。
- Produces（spec §5.7、§6.6、§7.2）:
  - `UdpRt`：`public uint TxSeq => _seqOut;`；`public uint LastAckedSeq { get; private set; }`（`Open` 中置 0；`Poll` 中在 `newestAck != 0` 分支内 `LastAckedSeq = newestAck`，与 RTT 估计同处）；更新 `SendInput` 上方的过时注释（「服务器按 tick 调度逐帧写入输入环，不按最后一帧直接覆盖」）；`SendInput` 签名/行为不变。
  - `TuningConfig`（新增 `TickKart/Assets/Scripts/Sim/TuningConfig.cs`，`namespace TickKart.Sim`，纯 C# 无 Unity 依赖）：
    - `public static readonly string[] FieldNames`：27 项，顺序与 `race.TUNING_FIELDS` / `sim.h Tuning` 完全一致：`MAX_SPEED, ACCEL, BRAKE, DRAG, REVERSE_MAX_SPEED, REVERSE_ACCEL, OVERSPEED_DECEL, TURN_RATE, GRIP_MIN, DRIFT_CHARGE_TIME, DRIFT_MIN_SPEED, DRIFT_MIN_STEER, DRIFT_DECEL_START, DRIFT_DECEL_END, DRIFT_TURN_GAIN, BOOST_TIME, BOOST_MAX_SPEED_FACTOR, BOOST_ACCEL, WALL_LOSS, WALL_COOLDOWN, CAR_RADIUS, CAR_LOSS, TURN_SPEED_FACTOR, DRIFT_SLIP_MAX, DRIFT_SLIP_BUILD, DRIFT_SLIP_RECOVER, DRIFT_COUNTER_GAIN`。
    - 默认值（同序）：`30, 12, 20, 1.5, 6, 6, 12, 2.3, 0.4, 1.2, 5, 0.2, 5, 10, 1.2, 1.5, 1.3, 15, 0.75, 0.25, 1.2, 0.85, TURN_SPEED_FACTOR, 0.7, 6, 18, 0.4`。**`TURN_SPEED_FACTOR` 默认必须与 Lua `22.0/30.0` 经 `string.pack("<f", ...)` 的字节一致：写 `(float)(22.0 / 30.0)`（由 double 计算后舍入到 float，匹配 Lua double→f32），不得用 `0.7333333f` 字面量；若写成 `22f/30f` 必须以 `TuningConfigTests` 黄金字节核对一致，不一致则改回 `(float)(22.0 / 30.0)`。**
    - `public const int FieldCount = 27;`、`public const int BlobSize = 108;`（可选常量）。
    - `public static bool TryBuildBlob(Dictionary<string, object> tuningJson, out byte[] blob, out string error)`：`tuningJson == null` → false；按 `FieldNames` 逐个取值：必须存在且为 `double`（`object is double`）且有限（`!double.IsNaN && !double.IsInfinity`）；转 `float` 后必须仍有限（防 double 溢出成 Inf）；校验：`DRIFT_MIN_STEER >= 0.0`，其余字段 `> 0.0`，`DRIFT_DECEL_END >= DRIFT_DECEL_START`；任一缺失/非法 → `blob = null`、`error` 给出字段/原因、返回 false；全部通过 → 按序以小端 27×f32 写出 108 B `blob`、`error = null`、返回 true。
    - `public static byte[] DefaultBlob()`：返回内置 27 默认值的小端 108 B 新数组（每次调用返回新副本，避免调用方修改共享内部缓存）。
  - `TrackData.BuildBlob()`（新增于 `TickKart/Assets/Scripts/Game/TrackData.cs`）：`public byte[] BuildBlob()` 生成 TKT1：头 24 B 小端 `<I4 I2 I2 I4 I4 f f>`：magic `0x31544B54`、version 1、reserved 0、`Points.Count`、`CheckpointCount`（现有字段默认 8；与 `rules/track.lua` 固定 8 一致）、`Length`、`RoadWidth`；随后每点 12 B `<f f f>`：`X, Z, S`（点顺序与 `Points` 一致）；总长 `24 + 12 * Points.Count`（`track01.json` 为 `38508` B）。不修改现有 `Parse/Load/TryLoadDefault` 行为。
  - `SnapshotBuffer.SampleServerTime`（新增于 `TickKart/Assets/Scripts/Interp/SnapshotBuffer.cs`）：`public int SampleServerTime(double serverTime, SampledKart[] outKarts)`：
    - 复用现有 `Sample` 中的按帧时刻插值/外推/定格核心（将 `Sample` 中 `renderTime` 计算之后的逻辑抽为私有共用方法，`Sample` 与 `SampleServerTime` 都调用）；
    - 输入为绝对 `serverTime`（秒，服务器时间轴），不是 `localNow - _serverOffset - RenderDelaySec`；`outKarts` 填充语义与 `Sample` 一致（按快照中车序写入、返回采样车数）；
    - **不修改** `NetworkWarning` 与 `LastRenderTime`；空缓冲/无有效帧返回 0（不改任何状态、不置 warning）；
    - 早于最早帧按现有规则定格最早帧；晚于最新帧 ≤ `MaxExtrapolateSec (0.1s)` 按 sin/cos yaw × speed 外推；>0.1 s 定格最新帧（沿用现有 `Fill*` 行为，不做额外 warning 状态写入）。
  - `ProtocolGoldenTests.cs` 追加用例（spec §8.4）：使用 spec §2.4 的 `race_start` JSON（含 `tuning` 27 字段，`TURN_SPEED_FACTOR: 0.7333333` 或 `22/30` 等合法数值）经 `MiniJson.Parse` → `MiniJson.AsObject` 取 `"tuning"` → `TuningConfig.TryBuildBlob` 成功，blob 27 个 f32 与字段期望值一致（容差按 f32 精度）。
  - 新测试：
    - `TuningConfigTests.cs`：① 默认黄金：`DefaultBlob()` 长度 108，与按默认表小端 pack 的期望字节逐字节相等；特别验证 `TURN_SPEED_FACTOR` 偏移 `22*4=88` 处的 4 字节等于 `BitConverter.GetBytes((float)(22.0/30.0))`（并在注释中记录与 Lua `string.pack("<f", 22.0/30.0)` 对拍）；② `FieldNames` 27 项顺序逐项断言；③ JSON 成功解析（int/double 混合、小数如 `MAX_SPEED: 25.5`、`DRIFT_MIN_STEER: 0` 合法）；④ 缺字段、`null` 非对象、字段为字符串/bool、NaN/Inf（`double.NaN`/`double.PositiveInfinity`/超出 float 范围的 double 如 `1e300`）返回 false 且 `error` 非空；⑤ 普通字段 0 或负数拒绝；`DRIFT_MIN_STEER = 0` 合法、`< 0` 拒绝；⑥ `DRIFT_DECEL_END < DRIFT_DECEL_START` 拒绝；⑦ 返回的 `DefaultBlob()` 每次为新数组（修改一个返回数组不影响下次）。
    - `TrackBlobTests.cs`：① 固定小赛道（内联 16 点最小合法 JSON，经 `TrackData.Parse`）`BuildBlob()` 与手工按 TKT1 字节拼装的期望逐字节相等（含头字段 magic/version/reserved/#points/8/length/road_width 与每点 x,z,s）；② 读取真实 `shared/tracks/track01.json`（用 `TrackData.TryLoadDefault`/`FindDefaultPath` 或测试中定位仓库文件，若环境找不到则用 `TrackDataTests` 现有方式；至少一条用例基于真实文件）：`blob.Length == 24 + 12 * Points.Count`（track01 为 38508）、头 magic `0x31544B54`、version 1、reserved 0、point count 与 `Points.Count` 一致。
    - `SnapshotBufferTests.cs` 追加 `SampleServerTime`：① 两帧区间中点插值（位置线性、yaw 最短弧、其余字段插值/取整按现有规则）；② `serverTime` 早于最早帧 → 定格最早帧；③ 晚于最新帧 ≤0.1 s → 按方向×速度外推；>0.1 s → 定格最新帧；④ 空缓冲返回 0、`NetworkWarning`/`LastRenderTime` 值不变（调用前后对比）；⑤ 有数据时调用 `SampleServerTime` 后 `NetworkWarning` 与 `LastRenderTime` 不被修改；⑥ 既有 `Sample` 用例全部保持绿。

**行为约束（spec §4.1/§5.7/§6.6/§7.2）：**
- `UdpRt` 新增属性只读；`_seqOut` 同时被 `SendInput` 与 `SendKcp` 递增（上行总包计数），`LastAckedSeq` 取快照包头回显的 `newestAck`（服务器最近收到的上行 seq）；`newestAck == 0` 时不更新（保持上次值）；`Open` 重新连接时 `TxSeq/LastAckedSeq` 随 `_seqOut`/新状态归零。
- `TuningConfig` 校验规则必须与 `rules/race.lua validate_tuning` + `simcore/src/sim.cpp tuning_valid` 一致：27 字段齐全、有限数、`DRIFT_MIN_STEER >= 0`、其余 `> 0`、`DRIFT_DECEL_END >= DRIFT_DECEL_START`；JSON 数字类型只有 `double`（`MiniJson`），整数 JSON 也是 double，须接受 `25.0` 这类整数值；校验失败不得抛出异常（调用方回退 Default 并打日志）。
- `TrackData.BuildBlob()` 与 `server/service/rules/track.lua` 的 blob 格式逐字节一致（magic/版本/reserved/点数字段顺序/小端）；不改 `TrackData` 解析逻辑；对 `Points.Count < 16` 等已由 `Parse` 保证，`BuildBlob` 只按现有点表打包。
- `SnapshotBuffer.Sample` 的现有所有行为（含空/无 offset 置 `NetworkWarning=true; LastRenderTime=0; return 0`、`LastRenderTime` 写入、`EstimateServerTime`、`LastRttSec`、`Push/Clear`）不得改变；`SampleServerTime` 不碰这些状态字段，避免影响其他车路径与既有测试。

**Steps:**
- [ ] Step 1: 写失败测试：新建 `TuningConfigTests.cs`、`TrackBlobTests.cs`；在 `SnapshotBufferTests.cs` 追加 `SampleServerTime` 用例；在 `ProtocolGoldenTests.cs` 追加 race_start tuning JSON 解析用例。UNITY EDITMODE 确认新用例失败（编译失败或断言失败）。
- [ ] Step 2: 实现：`UdpRt.cs` 属性与注释；新建 `TuningConfig.cs`；`TrackData.cs` 增 `BuildBlob()`；`SnapshotBuffer.cs` 抽共用核心并增 `SampleServerTime`（不改变 `Sample` 语义）。
- [ ] Step 3: 验证通过：UNITY EDITMODE 全绿（`TuningConfigTests`/`TrackBlobTests`/`SnapshotBufferTests`/`ProtocolGoldenTests` 及既有全部用例）；Unity 编译 0 error。
- [ ] Step 4: 汇报并等指令（建议提交信息：`feat: tuning config blob, track blob, server-time sampling and udp seq stats`）。

---

### Task 5: `NetClock` 时钟/lead/漂移估计

**Files:**
- Create: `TickKart/Assets/Scripts/Net/NetClock.cs`
- Create: `TickKart/Assets/Tests/EditMode/NetClockTests.cs`

**Interfaces:**
- Consumes: `System`（`Math`）；无 Unity 依赖（纯 C# 类，可 EditMode 直接单测）。
- Produces（spec §4.1）：
  - `namespace TickKart.Net`，`public sealed class NetClock`：
    - 常量：`public const double TickDt = 1.0 / 30.0;`（内部计算用高精度；可另提供 `public const float TickDtF = 1f / 30f;` 如调用方需要）、`OffsetEmaAlpha = 0.1f`、`OffsetMaxJumpSec = 1.0`、`LeadMin = 2`、`LeadMax = 8`、`LeadDropHoldSec = 1.0`、`DriftWindowSec = 60`。
    - `public void Reset()`：清全部状态（`_hasOffset=false`、`_serverOffset=0`、`_rttSec=0`、`_leadTicks=LeadMin`、pending 计时清零、采样环清空）。
    - `public void OnSnapshot(uint tick, double localNow, float rttSec)`。
    - `public bool Synced => _hasOffset;`
    - `public double OffsetSec => _serverOffset;`
    - `public double EstimatedServerTime(double now) => now - _serverOffset;`
    - `public uint EstimatedServerTick(double now)`：`floor(EstimatedServerTime(now) / TickDt)`，下限 0（负数结果 clamp 0；使用 double 除法避免 float 误差）。
    - `public int LeadTicks => _leadTicks;`
    - `public uint TargetPredTick(double now) => EstimatedServerTick(now) + (uint)_leadTicks;`
    - `public float RttSec => _rttSec;`
    - `public float DriftTicksPerMin`（属性/方法，无参；按采样环计算）。
    - 内部：`_hasOffset`、`_serverOffset`、`_rttSec`、`_leadTicks`、`_pendingLower`/`_pendingSince`（降 lead 连续计时）、`_hasOffsetSample`、采样环（容量 61，元素 `{ time, offset }`）。

**行为约束（spec §4.1 + 计划统一口径）：**
- `OnSnapshot(tick, localNow, rttSec)`：
  - `double sample = localNow - 0.5 * rttSec - tick * TickDt;`（`tick * TickDt` 用 double 计算）。
  - 若 `!_hasOffset`：`_serverOffset = sample; _hasOffset = true;`（首样本直接吸收，不走 EMA/±1 s 限制）；否则若 `Math.Abs(sample - _serverOffset) <= OffsetMaxJumpSec (1.0)`：`_serverOffset += OffsetEmaAlpha * (sample - _serverOffset)`；否则本帧不吸收（offset 不变）。
  - 无论是否吸收偏移：`_rttSec = Math.Max(0f, rttSec);` 并按新 RTT 更新 lead 目标。
  - lead 目标：`int target = (int)Math.Floor(0.5 * _rttSec / TickDt + 1e-6) + 2;` 再 `clamp(target, LeadMin=2, LeadMax=8)`（即 `clamp(floor(15 * RTT秒 + 1e-6) + 2, 2, 8)`，最低 2；验证点：RTT 0→2、22ms→2、43ms→2、66.6ms→2、66.7ms→3、100ms→3、200ms→5、400ms→8、1s→8）。
    - `target > _leadTicks`：立即 `_leadTicks = target`，清除降 lead pending。
    - `target < _leadTicks`：升/降防抖——若之前未处于 pending（当前 target 连续低于 lead 的起点），记 `_pendingLower = true; _pendingSince = localNow;`；若已在 pending：当 `localNow - _pendingSince >= LeadDropHoldSec (1.0)` 时 `_leadTicks = target; _pendingLower = false;`（若期间 target 又变回 `>= _leadTicks` 或又升高，则清 pending/按上升立即处理；连续低于期间 target 变化时仍以当前 target 在满 1.0 s 时生效）。防抖计时完全基于 `localNow`（不依赖 Unity Time，便于测试）。
  - 采样环（漂移用）：当本次 `_serverOffset` 被更新（首次或吸收 EMA）后，若 `!_hasSample` 或 `localNow - newest.time >= 1.0`：追加样本 `{ time = localNow, offset = _serverOffset }`（容量最多 61，满则丢最旧或按窗口裁剪）；裁剪所有 `time < newest.time - DriftWindowSec (60)` 的样本（保留约 60 s 窗口：初始 + 60 个 1 s 间隔样本可凑满 `dt = 60`）。
- `EstimatedServerTick`：`double t = EstimatedServerTime(now) / TickDt; if (t <= 0) return 0; return (uint)Math.Floor(t);`（或 `Math.Max(0, Math.Floor(...))`；注意 `tick` 为 uint 时 2^32 上限远大于运行时长）。
- `DriftTicksPerMin`：
  - 采样数 `< 2` → 返回 `0f`；
  - `oldest = 环首`、`newest = 环尾`；`double dt = newest.time - oldest.time;` 若 `dt <= 0` 返回 `0f`；
  - `double ticks = (newest.offset - oldest.offset) / TickDt * 60.0 / dt;` 返回 `(float)ticks`（满窗 `dt = 60` 时即 `(newest.offset - oldest.offset) / TickDt`；不足 60 s 按实际 `dt` 折算到每分钟）。
- `Reset()`：`_hasOffset=false`、`_serverOffset=0`、`_rttSec=0`、`_leadTicks=LeadMin`、pending 清零、采样环清空（→ `DriftTicksPerMin == 0`）。
- 线程模型：主线程单线程调用（无需锁）。

**测试 `NetClockTests.cs`（spec §8.4 清单）：**
- 首样本同步：`OnSnapshot(100, 10.0, 0f)` → `Synced == true`；`OffsetSec ≈ 10.0 - 100/30.0`；`EstimatedServerTime(10.0) ≈ 100/30`；`EstimatedServerTick(10.0) == 100`；`LeadTicks == 2`；`TargetPredTick(10.0) == 102`。
- EMA 收敛：首次 sample 偏移 `x0`（如 `OnSnapshot(100, 10.0, 0)`），之后连续输入恒定偏移差 `+0.2 s` 的样本（同一 offset 目标：`localNow` 加 0.2 但 tick 不变或按真实构造）多次调用，断言 `OffsetSec` 每次按 `0.1 × (sample - offset)` 逼近（第 n 次偏差 = `0.8 × 0.9^(n-1)` 量级），最终收敛；构造 `|sample - offset| <= 1.0` 全程。
- >1 s 不吸收：在上例基础上输入一个 `|sample - offset| = 1.5 > 1.0` 的样本 → `OffsetSec` 不变；同时 `RttSec` 仍更新为新值、lead 可按新 RTT 更新。
- 线性推进/漂移：合成 30 Hz 快照序列持续 60 s（每步 `localNow` 增加 `1/30`，`tick` 增加 1；初始 `OnSnapshot` 后每步调 `OnSnapshot`），① 零漂移：60 s 后 `EstimatedServerTick(now)` 误差 <1 tick、`|DriftTicksPerMin| < 1`；② 人为线性漂移：令 `localNow = t0 + k*(1/30) + D * (k/1800)`（60 s 内 offset 线性变化 `D` 秒），满窗后 `DriftTicksPerMin ≈ D / TickDt`（如 `D = 0.01 s/min` → `≈ 0.3 ticks/min`，容差 0.05）；③ 不足 60 s 折算：只喂 30 s 跨度、offset 变化 `0.005 s` → `DriftTicksPerMin ≈ 0.005 / (1/30) * 60 / 30 = 0.3`；仅 1 个样本 → 0。
- lead 边界与防抖：分别以 `rttSec` = `0f`、`0.05f`、`0.1f`、`0.2f`、`0.4f`、`1.0f` 调 `OnSnapshot`，断言 `LeadTicks` 依次为 `2, 2, 3, 5, 8, 8`（floor 公式，RTT<66.7ms 为最低 2；每次用新 `NetClock` 或 `Reset` 避免防抖干扰）；上升立即：RTT 从 0 → 100ms 后同一次调用 `LeadTicks == 3`；下降防抖：先 `rtt=100ms`（lead=3），随后在 `localNow` 推进 0.5 s 时喂 `rtt=0`（target=2）→ `LeadTicks` 仍 3；推进到 1.0 s 内再喂一次 `rtt=0` → 0.9 s 时仍 3，满 1.0 s（如 `localNow + 1.0`）后 `LeadTicks == 2`；期间若 target 回到 `>= 当前 lead` 则重新计时（如 0.5 s 时喂 `rtt=100ms` 清 pending，再 0.6 s 喂 `rtt=0`，满 1.0 s 后才降）。
- `Reset`：`Synced == false`、`OffsetSec == 0`、`RttSec == 0`、`EstimatedServerTime(now)` 等于 `now`（offset 0）、`DriftTicksPerMin == 0`、`LeadTicks == LeadMin`。

**Steps:**
- [ ] Step 1: 新建 `NetClockTests.cs` 覆盖上述用例；UNITY EDITMODE 确认失败（类不存在/编译失败）。
- [ ] Step 2: 实现 `NetClock.cs`（纯 C#，无 UnityEngine 依赖）。
- [ ] Step 3: 验证通过：UNITY EDITMODE `NetClockTests` 全绿 + 既有全绿；Unity 编译 0 error。
- [ ] Step 4: 汇报并等指令（建议提交信息：`feat: add NetClock server tick estimator with RTT-based lead`）。

---

### Task 6: `Predictor` 状态/输入环、回滚重放、平滑校正与 Follow

**Files:**
- Create: `TickKart/Assets/Scripts/Sim/Predictor.cs`
- Create: `TickKart/Assets/Tests/EditMode/PredictorTests.cs`

**Interfaces:**
- Consumes: `SimNative`（`SimStep(byte[] state, byte[] input, int n, byte[] trackBlob, byte[] tuningBlob, float dt = TickDt)`、`TickDt`、`KartStateSize=72`、`KartInputSize=13`、`TuningSize=108`）；`TickKart.Net.Protocol.KartState`（`Id,X,Y,Z,Yaw,Speed,LastInputTick,LapsDone,Rank,DriftState,Flags,DriftCharge,Item`）；`TickKart.Game.TrackData.TrackSpawn`（`{float X,Z,Yaw,S}`）；`TickKart.Sim.TuningConfig.DefaultBlob()` 与 `TrackData.BuildBlob()`（测试数据）；`System`。
- Produces（spec §5.1-§5.6）:
  - `namespace TickKart.Sim`，`public sealed class Predictor`：
    - `public struct PackedInput { public sbyte Steer; public byte Throttle, Brake, Buttons; }`
    - `public enum PredictorMode { Off = 0, Predict = 1, Follow = 2 }`（顶层枚举，与 `Predictor` 同处 `TickKart.Sim` 命名空间；C# 不允许嵌套枚举与同名属性 `Mode` 共存（CS0102），故枚举名用 `PredictorMode`，属性仍为 `Mode`）
    - `public enum SnapshotResult { Ignored, None, SmallCorrection, HardCorrection, EnterFollow, ExitFollow, Finished, Resync }`
    - 常量：`Capacity = 64`、`SmoothThreshold = 0.5f`、`CorrectionEpsilon = 0.001f`、`SmoothTau = 0.08f`、`HitSmoothTau = 0.15f`。
    - 公开状态/输出：`PredictorMode Mode { get; }`、`bool Synced { get; }`、`uint CurTick { get; }`、`int Slot { get; }`、`float X, Y, Z, Yaw, Speed { get; }`、`byte DriftState, Flags, DriftCharge { get; }`、`float ChargeRatio { get; }`、`float VisOffX, VisOffZ, FollowOffX, FollowOffZ { get; }`。
    - 统计（public 属性/字段）：`long ReplayCount`、`long ReplayFramesTotal`、`int LastReplayFrames`、`long SmallCorrections`、`long HardCorrections`、`float LastCorrectionMeters`、`float MaxCorrectionMeters`、`long SimErrors`。
    - 方法：
      - `public void Init(byte[] trackBlob, byte[] tuningBlob, TickKart.Game.TrackData.TrackSpawn spawn, float trackLength, int slot)`
      - `public void Resync(Protocol.KartState snap, uint snapTick)`
      - `public void SetTuning(byte[] tuningBlob)`
      - `public void MarkOff()`
      - `public bool Advance(PackedInput q)`
      - `public bool AdvanceIdle(PackedInput q)`
      - `public SnapshotResult OnSnapshotSelf(Protocol.KartState snap, uint snapTick)`
      - `public void TickVisualOffset(float dt)`
      - `public void OnEnterFollowHandoff(float oldDisplayX, float oldDisplayZ, float newDisplayX, float newDisplayZ)`
      - `public void OnExitFollowHandoff(float oldDisplayX, float oldDisplayZ)`
  - 新测试 `TickKart/Assets/Tests/EditMode/PredictorTests.cs`。

**行为约束（spec §5.1-§5.6）：**

*常量与固定数组（§5.1）：*
- 构造时一次性分配、运行期零分配：`_state[72]`（live KartState）、`_stateRing[64 * 72]`、`_stateTick[64]`（uint）、`_stateValid[64]`（bool）、`_inputRing[64 * 4]`（`[steer i8, throttle u8, brake u8, buttons u8]`）、`_inputTick[64]`、`_inputValid[64]`、`_scratchInput[13]`；保存 `_trackBlob`/`_tuningBlob` 引用、`_spawn`（`X,Z,Yaw,S`）、`_trackLength`、`_slot`。
- KartState 72 B 布局（小端，偏移按 `sim.h`）：`id@0(u8)`、`x@1(f32)`、`y@5`、`z@9`、`yaw@13`、`speed@17`、`last_input_tick@21(u32)`、`s@25(f32)`、`drift_t@29(f32)`、`boost_t@33(f32)`、`wall_cd@37(f32)`、`laps_done@41(u8)`、`next_cp@42(u8)`、`rank@43(u8)`、`drift_state@44(u8)`、`flags@45(u8)`、`seg@46(u16)`、`drift_charge@48(u16)`、`slip@50(f32)`、`drift_dir@54(f32)`、`item@55(u8)`、`spin_t@56(f32)`、`spin_rate@60(f32)`、`slow_t@64(f32)`、`slow_factor@68(f32)`。读写按偏移进行（不依赖 C# struct 布局）。
- 读 tuning：`charge_time = _tuningBlob` 偏移 `9*4=36` 的 f32；`BOOST_TIME =` 偏移 `15*4=60` 的 f32（小端 `BitConverter.ToSingle`）。
- 公开输出刷新（每次 Advance/AdvanceIdle/Resync/OnSnapshotSelf 后）：
  - `X/Y/Z/Yaw/Speed` 从 `_state` 读；
  - `DriftState`/`Flags` 为 `_state.drift_state`/`_state.flags`（预测态不含受击位；bit3 来自 §5.3 写入的 `snap.Flags & 0x08`）；
  - `ChargeRatio`：`drift_state == 2` → `0`；否则 `r = clamp(drift_charge / 65535f + (drift_state == 1 ? drift_t / charge_time : 0f), 0, 1)`（`charge_time` 来自 tuning；若 ≤0 防除零按 1 处理或视为 0 增量）；`DriftCharge = (byte)Math.Floor(r * 255f + 0.5f)`（0..255）；`ChargeRatio = r`。

*`Init`（§5.2）：*
- 保存 `_trackBlob`/`_tuningBlob`/`_spawn`/`_trackLength`/`_slot`；`Mode = Off`、`Synced = false`、`CurTick = 0`；清空 `_stateValid` 与 `_inputValid`；`_pendingTuningResync = false`；`VisOff/FollowOff = 0`；清 `_hasLocalState`（记录是否曾 Resync 过，用于 Resync 保留 `s/next_cp` 判定）如需要。
- **累计统计 `ReplayCount/ReplayFramesTotal/SmallCorrections/HardCorrections/MaxCorrectionMeters/SimErrors` 构造时初始为 0，`Init` 不清零（跨局保留，spec §6.1）；`LastReplayFrames/LastCorrectionMeters` 随对账刷新。**

*`Resync(snap, snapTick)`（§5.2 + §5.3）：*
1. 模板（与 `race.make_karts` 同款默认值）：`id = slot`、`x/z/yaw = spawn.X/Z/Yaw`、`y = 0`、`speed = 0`、`s`：若已有上一份本地状态（`Synced` 为真或曾建立基线）则沿用其 `s` 与 `next_cp`，否则 `s = spawn.S / trackLength`、`next_cp = 1`；`rank = slot + 1`、`drift_state = 0`、`flags = 0`、`seg = 0xFFFF`、`drift_charge = 0`、`slip = 0`、`drift_dir = 0`、`item = 0`、`spin_t = 0`、`spin_rate = 0`、`slow_t = 0`、`slow_factor = 1`、`drift_t = 0`、`boost_t = 0`、`wall_cd = 0`、`laps_done = 0`、`last_input_tick = 0`。
2. 按覆盖表（§5.3）的「基线重建」分支写入快照可观测字段：
   - `x/y/z/yaw/speed` 快照原值（y 恒 0）；`last_input_tick = snap.LastInputTick`；`laps_done/rank/item/drift_state` 快照原值；`flags = snap.Flags & 0x08`（其余位由 sim_step 重算）；
   - `drift_state == 0`：`drift_charge = round(snap.DriftCharge / 255f * 65535f)`、`drift_t = 0`；
   - `drift_state == 2`（Boost）：`drift_charge = 0`、`drift_t = 0`、`boost_t = BOOST_TIME`；
   - `drift_state == 1`：基线重建 → `drift_t = clamp(snap.DriftCharge / 255f, 0, 1) * charge_time`、`drift_charge = 0`、`slip = 0`、`drift_dir = 0`；
   - 非受击路径（§5.3 覆盖表其余）：`boost_t/wall_cd/slip/drift_dir` 置 0（除上述 `drift_state==2 → boost_t = BOOST_TIME`）；`spin_t/spin_rate/slow_t/slow_factor = 0/0/0/1`；`s/next_cp` 保留本地模板值；`seg = 0xFFFF`（覆盖表：`Resync` 时 `seg = 0xFFFF`）。
3. 清 `_stateValid` 全清零；**不清 `_inputValid`**（输入环条目按 tick 标签判定，仅供 Follow 退出重放，仅 `Init` 清空）；把新状态存入状态环 `snapTick % 64`（`_stateTick = snapTick`、`_stateValid = true`），live `_state = 新基线`；`CurTick = snapTick`；`VisOffX/Z = 0`、`FollowOffX/Z = 0`；`_pendingTuningResync = false`；刷新公开输出。
4. `Synced = true`；`snap.Flags & 0x08 != 0` → `Mode = Off`；否则 `snap.Flags & 0x70 != 0` → `Mode = Follow`；否则 `Mode = Predict`。

*`SetTuning(blob)` / `MarkOff()`：*
- `SetTuning`：`_tuningBlob = blob`、`_pendingTuningResync = true`；下一次 `OnSnapshotSelf` 首步执行 `Resync` 并返回 `Resync`。
- `MarkOff`：`Mode = Off`。

*`Advance(q)` / `AdvanceIdle(q)`（§5.4）：*
- 预检查：`Mode != Predict` 时 `Advance` 返回 false（不推进/不写环）；`AdvanceIdle` 仅 `Mode == Follow` 有效（否则返回 false）。
- `uint T = CurTick + 1`（uint 回绕自然处理，所有环索引 `T % 64`）；记录输入环：`idx = T % 64`，写 4 字节 `[ (byte)(sbyte)q.Steer, q.Throttle, q.Brake, q.Buttons ]`、`_inputTick[idx] = T`、`_inputValid[idx] = true`。
- `Advance` 额外：写 `_scratchInput` 13 B `<fffB>`：`steer = clamp(q.Steer / 127f, -1f, 1f)`、`throttle = q.Throttle / 255f`、`brake = q.Brake / 255f`、`buttons = q.Buttons`；写 `_state.last_input_tick = T`（偏移 21，u32 小端）；`try { SimNative.SimStep(_state, _scratchInput, 1, _trackBlob, _tuningBlob); }` catch 任意异常（`ArgumentException`/`InvalidOperationException` 等）→ `SimErrors++`、`Mode = Off`、刷新输出（可选）、返回 false；成功 → 复制 `_state` 到状态环 `T % 64`（`_stateTick[idx] = T`、`_stateValid[idx] = true`）、`CurTick = T`、刷新公开输出、返回 true。
- `AdvanceIdle`：只记录输入环、`CurTick = T`、刷新公开输出（状态不变）、返回 true。
- 输入环/状态环写入均覆盖同槽旧 tick（不清理旧 valid 计数，仅有效位与 tick 标签）。

*`OnSnapshotSelf(snap, snapTick)` 判定顺序（§5.5）：*
- `Mode == Off` → 返回 `Ignored`。
- 1) `_pendingTuningResync` → `Resync(snap, snapTick)`（内部清标志），返回 `Resync`。
- 2) `(snap.Flags & 0x08) != 0` → `Mode = Off`，返回 `Finished`。
- 3) `(snap.Flags & 0x70) != 0`（受击）：`Mode == Follow` → 返回 `None`（不做事）；`Mode == Predict` → `Mode = Follow`、`VisOffX/Z = 0`、`FollowOffX/Z = 0`，返回 `EnterFollow`。
- 4) 非受击快照：
  - `Mode == Follow`（恢复）：
    - `oldCurTick = CurTick`；`Resync(snap, snapTick)`（重建基线、清状态环、保留输入环；`CurTick = snapTick`、`Mode = Predict`（非受击））；
    - 从输入环重放 `T = snapTick + 1 .. oldCurTick`（若 `snapTick >= oldCurTick` 无需重放）：每个 T 取 `T % 64` 槽，要求 `_inputValid[idx] && _inputTick[idx] == T`，否则停止（重放到最后连续可用 tick）；每步用该 4 字节量化输入构造 `_scratchInput`（按上量化公式）、写 `last_input_tick = T`、`SimStep`（异常/非 0 → `SimErrors++`、`Mode = Off`、返回 `Resync` 或按失败口径——计划采用与 Predict 一致：`SimErrors++`、`Mode = Off`、刷新输出、返回 `Resync`）、覆盖状态环 `T`、更新 `CurTick = T`；
    - 新 `CurTick` = 重放到的 tick（无输入时 = snapTick）；刷新公开输出；返回 `ExitFollow`。
  - `Mode == Predict`：
    - 前置校验：若 `snapTick > CurTick`（无符号比较）或 `CurTick - snapTick >= 64` 或 `!_stateValid[snapTick % 64]` 或 `_stateTick[snapTick % 64] != snapTick` → `Resync(snap, snapTick)`，返回 `Resync`；
    - 令 `L = snap.LastInputTick`；`L != snapTick` → `Resync(snap, snapTick)`，返回 `Resync`；
    - 保存 `oldPos = (live._state.x, live._state.z)`（当前 `CurTick` 帧）；
    - 保存回滚点本地状态 `localR` = 状态环 `snapTick` 槽的副本（72 B）；判断本地一致性：是否走「回滚路径且回滚点本地 `drift_state` 与快照一致」（用于 §5.3 覆盖表 `drift_state==1` 与 `boost_t/wall_cd/slip/drift_dir` 分支）；
    - 回滚点覆盖：把快照可观测字段按 §5.3 覆盖到 `localR` 生成 `stateR`（规则见下），写入状态环 `snapTick % 64`（`_stateTick=snapTick, _stateValid=true`），live `_state = stateR`；
    - 重放前校验：若 `snapTick < CurTick`，确认区间 `snapTick + 1 .. CurTick`（循环按 tick 递增，最多 63 步）每 tick 输入环有效（`_inputValid[T%64] && _inputTick[T%64] == T`）；任一缺失 → `Resync(snap, snapTick)`，返回 `Resync`（注意顺序：spec 在回滚点覆盖之后做重放前校验；若缺失则 Resync 覆盖一切）；
    - 重放：`T = snapTick + 1 .. CurTick`：取输入环 4 字节 → 写量化 `_scratchInput` → 写 `_state.last_input_tick = T` → `SimStep`（非 0/异常 → `SimErrors++`、`Mode = Off`、刷新输出、返回 `Resync`）→ 覆盖状态环 `T`；结束后 live `_state` 为新的当前状态（`CurTick` 不变，仍为原 `CurTick`）；
    - 误差与平滑：`newPos = (live._state.x, live._state.z)`；`e = newPos - oldPos`；`absE = |e|`（欧氏距离）。
      - `LastReplayFrames = (int)(CurTick - snapTick)`；`ReplayCount++`；`ReplayFramesTotal += LastReplayFrames`；`LastCorrectionMeters = absE`；`MaxCorrectionMeters = Math.Max(MaxCorrectionMeters, absE)`；
      - `absE < CorrectionEpsilon (0.001f)`：不调整 `VisOff`、不加 `SmallCorrections`，返回 `None`；
      - `CorrectionEpsilon <= absE < SmoothThreshold (0.5f)`：`VisOffX -= e.x; VisOffZ -= e.z;`（`Vec = 旧 VisOff - e`；保持旧显示坐标不跳：旧显示 = oldPos + 旧VisOff，新显示 = newPos + (旧VisOff - e) = 旧显示）；`SmallCorrections++`；返回 `SmallCorrection`；
      - `absE >= 0.5f`：`VisOffX = 0; VisOffZ = 0;`（直接显示新位置瞬移）；`HardCorrections++`；返回 `HardCorrection`；
    - 刷新公开输出（X/Y/Z/Yaw/Speed/DriftState/Flags/DriftCharge/ChargeRatio）；返回结果。
- 覆盖表实现细则（§5.3，用于 `Resync`/回滚点覆盖）：
  - `x/y/z/yaw/speed/last_input_tick/laps_done/rank/item/drift_state` ← 快照对应字段；`y` 快照恒 0 仍写入快照值；
  - `flags = snap.Flags & 0x08`（只保留完赛隐藏位；bit0 漂移键/bit1 Boost/bit2 倒车由 sim_step 重算）；
  - `drift_state == 0`：`drift_charge = round(snap.DriftCharge / 255f * 65535f)`、`drift_t = 0`；
  - `drift_state == 2`：`drift_charge = 0`、`drift_t = 0`、`boost_t = BOOST_TIME`（快照无剩余时长，取满值近似）；
  - `drift_state == 1`：若**回滚路径**且回滚点本地 `drift_state == 1`（来自 `localR` 原值）：`storedFrac = clamp(snap.DriftCharge / 255f - localR.drift_t / charge_time, 0, 1)`、`drift_charge = round(storedFrac * 65535f)`、保留本地 `drift_t/slip/drift_dir`；否则（基线重建或本地不一致）：`drift_t = clamp(snap.DriftCharge / 255f, 0, 1) * charge_time`、`drift_charge = 0`、`slip = 0`、`drift_dir = 0`；
  - `boost_t/wall_cd/slip/drift_dir`：回滚路径且回滚点本地 `drift_state == snap.DriftState` → 保留回滚点本地值（`localR` 原值；但 `drift_state==2` 时 `boost_t` 按上条仍由规则处理？按 spec 表：`boost_t, wall_cd, slip, drift_dir` 在「回滚路径且回滚点本地 drift_state 与快照一致」保留回滚点本地值，否则全部置 0 但 `drift_state == 2` 时 `boost_t = BOOST_TIME`；`drift_state==1` 的保留 `drift_t/slip/drift_dir` 与「本地一致」一致；两处同时满足时以保留为准；不一致时 `drift_state==2` 仍给 `boost_t = BOOST_TIME`、其它 0）；
  - `s/next_cp/seg`：不从快照取；回滚/基线保留本地上一份值（无则默认 `s = spawn.S / trackLength`、`next_cp = 1`）；`Resync` 强制 `seg = 0xFFFF`（回滚路径保留状态环中的 `seg`——取自 `localR`）；
  - `spin_t/spin_rate/slow_t/slow_factor`：基线/正常对账路径不用；非受击快照按 `0 / 0 / 0 / 1` 写入（若回滚路径本地保留值？spec 表说「基线/正常对账路径不使用（快照带受击位时进 Follow，不走覆盖）；非受击快照按 0 / 0 / 0 / 1 写入」→ 一律写 `0/0/0/1`，因为正常 Predict 态不会处于受击（spin/slow 清零）；保留这种写法即可）。
- 量化输入转换在重放与 Advance 中共用同一 helper：`steer = clamp(q.Steer / 127f, -1, 1)`、`throttle = q.Throttle / 255f`、`brake = q.Brake / 255f`。

*视觉偏移与交接（§5.1/§5.5/§5.6）：*
- `TickVisualOffset(dt)`：`float kVis = MathF.Exp(-dt / SmoothTau); VisOffX *= kVis; VisOffZ *= kVis; float kHit = MathF.Exp(-dt / HitSmoothTau); FollowOffX *= kHit; FollowOffZ *= kHit;` 每向量幅度（`sqrt(x²+z²)`）`< 0.01f` 时该向量置 0。`dt <= 0` 时可不处理或按 0 处理（不放大）。
- `OnEnterFollowHandoff(oldDisplayX, oldDisplayZ, newDisplayX, newDisplayZ)`：`off = (oldDisplayX - newDisplayX, oldDisplayZ - newDisplayZ)`；若 `|off| < 0.5f` → `FollowOff = off` 否则 `FollowOff = 0`；`VisOff = 0`。
- `OnExitFollowHandoff(oldDisplayX, oldDisplayZ)`：`off = (oldDisplayX - X, oldDisplayZ - Z)`（X/Z 为当前预测状态位置）；若 `|off| < 0.5f` → `VisOff = off` 否则 `VisOff = 0`；`FollowOff = 0`。

**测试 `PredictorTests.cs`（spec §8.4 清单；用真实 `TrackData`（`TryLoadDefault`/track01 blob）或固定小赛道 + `TuningConfig.DefaultBlob()`；辅助构造 `Protocol.KartState` 快照与精确输入序列）：**
- 初始化与基线：`Init` 后 `Mode==Off`、`Synced==false`、`CurTick==0`；`Resync` 后基线字段（`X/Z/Yaw=spawn`、`Speed=0`、`s=spawn.S/trackLength`、`next_cp=1`、`rank=slot+1`、`drift_state=0`、`flags=0`、`seg=0xFFFF`、`slow_factor=1`、`item` 等默认值）与 `Synced==true`；覆盖快照字段（x/z/yaw/speed 等）；状态环清空（仅 snapTick 槽有效）、**输入环保留**（可先 Init→Resync→Advance 写输入环→再 Resync 后验证旧输入 tick 仍可取用：通过 Follow 退出重放间接验证或后续 ExitFollow 用例覆盖）；`VisOff/FollowOff` 归零；`Resync` 按 flags 设 `Mode`（0→Predict、0x70→Follow、0x08→Off）。
- `Advance` 量化与确定性：同一 `Resync` 起点 + 相同 `PackedInput` 序列，多个新 `Predictor` 的 live 状态/输出逐字节一致；与直接用 `SimNative.SimStep`（n=1，同一 13B 输入与同一 tune/track）的 `KartState` 逐字节一致（含 `last_input_tick` 与 `x/z/yaw/speed`）；验证 steer 量化边界（`Steer=127`→1.0、`-127`→-1.0、`Throttle=255`→1.0 等）；`AdvanceIdle` 在 Predict 模式返回 false/不改状态。
- 无误差对账：`Resync` → `Advance` 若干帧 → 用与状态环 `snapTick` 同帧的状态构造快照（一致值，`Flags=0`、`LastInputTick=snapTick`）→ `OnSnapshotSelf` 返回 `None`、`ReplayCount++`、`ReplayFramesTotal += CurTick - snapTick`、`LastReplayFrames == CurTick - snapTick`、`SmallCorrections` 不增、`LastCorrectionMeters < 0.001`；`VisOff` 不变。
- 小误差：构造快照 x 偏移 0.05 m（`|e|` 在 `[0.001, 0.5)`；因重放同输入后 `e ≈ 0.05`）→ 返回 `SmallCorrection`、`SmallCorrections++`、`VisOffX ≈ -e.x`（旧显示坐标 `oldPos + 旧VisOff` 与新显示 `newPos + 新VisOff` 相等，容差 1e-4）；`TickVisualOffset(0.08f)` 后 `VisOff` 衰减约 `e^{-1}`；`TickVisualOffset` 多次后幅度 <0.01 归零。
- 硬校正：构造快照 x 偏移 1.5 m → 返回 `HardCorrection`、`HardCorrections++`、`VisOff == 0`、`LastCorrectionMeters ≈ 1.5`、`MaxCorrectionMeters >= LastCorrectionMeters`；再次小误差时 `MaxCorrectionMeters` 保持较大值。
- 环回绕：连续 `Advance` > 64 帧（如 150 帧），期间插入对账（snapTick 在 64 窗口内）验证状态环/输入环按 `%64` 正确覆盖、重放正确；在 `CurTick - snapTick >= 64` 或 `snapTick > CurTick` 时触发 `Resync`。
- Resync 条件：`L != snapTick`（快照 `LastInputTick` 不等于快照 tick）→ `Resync`；状态环对应槽 invalid 或 `_stateTick != snapTick` → `Resync`；`snapTick > CurTick` → `Resync`；重放区间某 tick 输入环缺失（构造：直接 `Resync` 到某 tick 后不经过 Advance 就造更高 CurTick？或利用 `AdvanceIdle` 只写输入环不写状态环→再 Predict 对账缺状态环；输入缺失构造方式：在某 tick 直接修改/换新 Predictor 或 Init→Resync→... 可通过 `Advance` 后再次 `Resync` 清状态环但输入环保留，然后人为跳到 CurTick？计划建议测试用「`Resync` 到 T0 后调用 `AdvanceIdle` 记录输入 T0+1..T0+3（不写状态环），再 `Resync` 到 T0 后…」视实现可行性构造；至少覆盖 `Resync` 返回且 `CurTick == snapTick`、`VisOff/FollowOff` 归零）。
- `SetTuning`：调用后下一次 `OnSnapshotSelf` 首先执行 `Resync` 并返回 `Resync`（`_pendingTuningResync` 清零，再下一次正常）。
- 覆盖表分支：`drift_state == 1` 回滚一致（本地回滚点 `drift_state==1`、`drift_t` 非 0、快照 `DriftState=1, DriftCharge=某值`）→ 返回结果后重放状态/`ChargeRatio` 符合 `storedFrac` 公式并可继续 `Advance`；不一致（回滚点本地 `drift_state==0` 而快照 `drift_state==1`）或基线 `Resync` → `drift_charge` 按 `DriftCharge/255` 重建、`drift_t = frac * charge_time`、`slip/drift_dir=0`；`drift_state == 2` 基线/不一致 → `boost_t = BOOST_TIME`（偏移 60 读得）且 `drift_charge = 0`、`ChargeRatio == 0`、`DriftCharge == 0`；`drift_state == 0` → `drift_charge = round(charge/255*65535)`。
- Follow/ExitFollow：快照 `Flags=0x10`（或 0x20/0x40）→ `OnSnapshotSelf` 返回 `EnterFollow`、`Mode==Follow`、`VisOff/FollowOff==0`；Follow 中 `AdvanceIdle(q)`：`CurTick++`、输入环记录、不改变状态（`X/Z` 不变、状态环不新增）；再次受击快照 → 返回 `None` 不做事；输入环记录 3 帧后发非受击快照（`snapTick` = 受击前某 tick，`LastInputTick == snapTick`）→ 返回 `ExitFollow`、`Mode==Predict`、`CurTick == oldCurTick`（或重放到最后连续 tick）、状态为从基线重放的结果、`ChargeRatio` 等输出刷新；构造缺失输入的 Exit（Follow 期间仅记录部分 tick，或者 `oldCurTick - snapTick` 超过已记录）→ `CurTick` 停在最后连续 tick；`OnEnterFollowHandoff`/`OnExitFollowHandoff` 的 `<0.5m`（偏移保留）与 `>=0.5m`（偏移 0）两分支；`Resync` 时 `_pendingTuningResync` 清零；`Finished`：快照 `Flags=0x08` → 返回 `Finished`、`Mode==Off`。
- `SimErrors`：调用 `SetTuning` 传入非法长度/内容（如 108 B 全 0 → `sim_step` 校验 tuning 失败返回非 0 抛 `InvalidOperationException`；或用非法 `trackBlob` 长度触发 `ArgumentException`）→ `OnSnapshotSelf` 先 `Resync`（`SetTuning` 置 pending）后 `Advance` 返回 false、`Mode==Off`、`SimErrors == 1`；或直接将非法 `_tuningBlob` 传入 `Init` 后 `Resync`+`Advance` 验证 catch 路径。

**Steps:**
- [ ] Step 1: 新建 `PredictorTests.cs`，先覆盖「Init/Resync 基线、Advance 确定性、无误差/小误差/硬校正、环回绕、Resync 条件」核心用例；UNITY EDITMODE 确认失败（类缺失）。
- [ ] Step 2: 实现 `Predictor.cs` 核心（常量/数组/Init/Resync/Advance/AdvanceIdle/OnSnapshotSelf 主路径/误差平滑/输出刷新）。
- [ ] Step 3: 补齐 Follow/ExitFollow/Handoff/覆盖表分支/SetTuning/SimErrors 用例并实现对应分支；UNITY EDITMODE `PredictorTests` 全绿。
- [ ] Step 4: 验证通过：UNITY EDITMODE 全部测试全绿（含 `PredictorTests` 与既有）；Unity 编译 0 error；核对运行期热路径无数组分配（构造后 `Advance/OnSnapshotSelf` 不 `new` 数组）。
- [ ] Step 5: 汇报并等指令（建议提交信息：`feat: add Predictor with rollback replay, smoothing and follow mode`）。

---

### Task 7: `NetStatsModel` 与 F1 网络调试面板（`NetStatsPanel`）

**Files:**
- Create: `TickKart/Assets/Scripts/Dev/NetStatsPanel.cs`

**Interfaces:**
- Consumes: `UnityEngine`（`MonoBehaviour`、`GUI`、`GUIStyle`/`GUI.skin`、`Color`、`Rect`）；无 `NetworkRunner` 依赖（Model 为纯数据，由 `NetworkRunner` 填充）。
- Produces（spec §7.1、§7.3）:
  - `namespace TickKart.Dev`（或 `TickKart.Game`，与 `NetworkRunner` 同 using 可见；建议 `TickKart.Dev` 并在 `NetworkRunner` 加 `using TickKart.Dev;`）：
  - `public sealed class NetStatsModel`（纯数据类，字段全 public）：
    - 注入/网络：`public int InjectDelayMs; public float InjectLossPct; public float RttMs; public float UplinkLossPct; public float DownlinkGapPct; public int SnapshotLagTicks;`
    - 时钟：`public bool ClockSynced; public uint EstServerTick; public uint TargetPredTick; public int LeadTicks; public float DriftTicksPerMin;`
    - 预测：`public string Mode = "OFF"; public uint CurPredTick; public int UnconfirmedTicks; public long Replays; public float ReplaysPerSec; public float LastReplayFrames; public float AvgReplayFrames;`
    - 校正：`public long SmallCorr; public long HardCorr; public float LastCorrM; public float MaxCorrM; public float HardPerMin; public float VisOffM;`
    - 面板：`public bool Visible;`（默认 `false`）。
  - `public sealed class NetStatsPanel : MonoBehaviour`：
    - `public NetStatsModel Model;`
    - `private void OnGUI()`：仅当 `Model != null && Model.Visible` 时绘制；半透明底框（`GUI.color` 或 `GUI.DrawTexture`/`GUI.Box`，仿 `Minimap`/`Hud` 风格）+ `GUI.Label` 文本行；固定在屏幕角（左上或右上，固定位置/尺寸，如左上 10,10 宽 ~760 高 ~84，按分辨率可自适应）；只读 `Model`，不修改任何字段、不参与玩法。
    - 显示内容按 spec §7.3 示例行（三行，标题含 `[F1]`）：
      - `S4 STATS [F1] delay=100ms loss=3% rtt=100ms upLoss=3.1% downGap=0.0%`
      - `tick est=1234 pred=1238 lead=4 snap=1232 drift=0.2/min`（含 `ClockSynced` 提示可加 `WAIT`/`OK`；`snap` 用 `EstServerTick - SnapshotLagTicks` 或由 Model 提供 `SnapshotLagTicks`：显示 `lag=..` 与 `snapLag=..`——计划约定第二行：`tick est=%u pred=%u lead=%d snapLag=%d drift=%.1f/min`）
      - `mode=PRED predTick=1238 unconf=6 replays=29.8/s avgReplay=5.2 small=12 hard=1 (0.6/min) last=0.12m max=1.84m visOff=0.03m`
    - 文本可使用 `string.Format` + `CultureInfo.InvariantCulture`；无需 Update；使用 IMGUI 内置纹理以保证打包可用（不依赖 Editor-only API）。

**行为约束（spec §7.3）：**
- 默认隐藏（`Visible=false`）；F1 切换由 `NetworkRunner` 在 Task 9 用 `Keyboard.current.f1Key.wasPressedThisFrame` 完成（禁止旧 `UnityEngine.Input`，项目 `activeInputHandler=1`）。
- 面板只读 `Model`；`OnGUI` 内不修改 `Model`；`Model == null` 或 `!Model.Visible` 时立即返回不绘制。
- 仅 Runtime 代码（无 `#if UNITY_EDITOR` 限制），Windows 打包与编辑器 Play 均生效；不引入玩法逻辑或网络调用。

**Steps:**
- [ ] Step 1: 新建 `TickKart/Assets/Scripts/Dev/NetStatsPanel.cs`（含 `NetStatsModel` 与 `NetStatsPanel`；经 Unity MCP 刷新生成 `.meta`）。
- [ ] Step 2: 验证：Unity 编译 0 error（EditMode 编译通过；面板类可被运行时 `AddComponent` 引用）。
- [ ] Step 3: 运行期显示/开关验证 **由用户执行**（Task 10 验收时统一验证：F1 显示/隐藏、注入值一致、数值随驾驶更新）。
- [ ] Step 4: 汇报并等指令（建议提交信息：`feat: add F1 network stats panel and model`）。

---

### Task 8: `NetworkRunner` 预测核心接线（消息、初始化、推进、快照对账与清理）

**Files:**
- Modify: `TickKart/Assets/Scripts/Game/NetworkRunner.cs`

**Interfaces:**
- Consumes: Task 4 `UdpRt.TxSeq/LastAckedSeq`、`TuningConfig.TryBuildBlob/DefaultBlob`、`TrackData.BuildBlob`、`SnapshotBuffer.SampleServerTime`；Task 5 `NetClock`；Task 6 `Predictor`（`PackedInput`、`Mode`、`SnapshotResult`、统计）；Task 7 `NetStatsModel`（本 Task 只声明 `_netStatsModel` 或留待 Task 9，见下）；现有 `NetworkRunner`：`OnRaceStartMsg`/`OnRaceStart`/`HandleTcpMsg`/`ClearRaceState`/`UpdateInput`/`SendRedundantInput`/`HandleSnapshot`/`Start`/`Update`、`LocalInput`、`TrackPilot`、`_histTick/_histSteer/_histThrottle/_histBrake/_histButtons/_histCount/_histHead`、`_inputTick/_nextInputAt`、`_track`、`_slot`、`_spectating/_raceActive/_raceOver/_selfFinished`、`_udp.RttSec`、`_input.Poll()/SetDrive()/Reset()`、`Log()`。
- Produces（spec §4.2、§6.1-§6.3）:
  - 新增字段（NetworkRunner 内）：
    - `private readonly NetClock _netClock = new NetClock();`
    - `private readonly Predictor _predictor = new Predictor();`
    - `private bool _predictorEnabled;`
    - `private bool _predAbandoned;`
    - `private byte[] _tuningBlob;`
    - `private byte[] _trackBlob;`
    - `private TrackData _trackBlobFor;`（按 TrackData 实例缓存 `BuildBlob()` 结果）
    - `private readonly SnapshotBuffer.SampledKart[] _followSample = new SnapshotBuffer.SampledKart[SnapshotBuffer.MaxKarts];`
    - `private float _lastSelfDisplayX; private float _lastSelfDisplayZ;`（Task 9 每帧刷新；本 Task HandleSnapshot 交接使用）
    - `private readonly List<double> _hardCorrTimes = new List<double>(8);`（Task 9 用于 60 s 队列/HardPerMin；本 Task HardCorrection 时入队）
    - `private NetStatsModel _netStatsModel;`（Task 9 挂载与填充；可在 Task 9 添加字段，若在此处声明也无妨——计划约定由 Task 9 声明该字段及 `_netStatsPanel`）
  - `OnRaceStartMsg`：解析 `msg["tuning"]`（`MiniJson.AsObject` 得到 `Dictionary<string, object>`，可为 null）并传给 `OnRaceStart`（扩展签名，如 `OnRaceStart(Dictionary<string, object> tuningJson, ...)`，保持现有既有参数不变）。
  - `OnRaceStart`（spec §6.1）：
    - 观战分支（`spectator` 或赛中重连观战）：`_predictorEnabled = false; _predictor.MarkOff(); _netClock.Reset();`（现有观战逻辑保留，不启用预测器、不做 NetClock 展示同步；done）。
    - 正常开赛（`!spectator`）：
      - 取 tuning：若 `tuningJson != null && TuningConfig.TryBuildBlob(tuningJson, out blob, out err)` 成功 → `_tuningBlob = blob`；否则 `_tuningBlob = TuningConfig.DefaultBlob(); Log("[TK] tuning invalid fallback");`（缺失/非法都回退并打日志）。
      - 启用条件：`slot >= 0 && _track != null`：`_trackBlob` 按 `_track` 实例缓存（`if (_trackBlob == null || !ReferenceEquals(_trackBlobFor, _track)) { _trackBlob = _track.BuildBlob(); _trackBlobFor = _track; }`）；`_netClock.Reset(); _predictorEnabled = true; _predAbandoned = false; _histCount = 0; _inputTick = 0; _nextInputAt = 0;`；`_predictor.Init(_trackBlob, _tuningBlob, _track.Spawns[slot], _track.Length, slot);`（`Init` 内部清状态/输入环、Off 等；累计统计跨局保留）。本局统计重置（`_raceSeconds`、`_hardCorrTimes` 队列、1 s 窗口状态等由 Task 9 定义字段：本 Task 在 `OnRaceStart` 预留调用/清空——计划约定 Task 8 内将 `_hardCorrTimes.Clear()`，Task 9 再加 `_raceSeconds=0` 与窗口状态重置）。
      - 若 `slot < 0 || _track == null`：`_predictorEnabled = false; _predictor.MarkOff(); _netClock.Reset();`。
    - 已 `_raceActive` 时收到 mid-race `race_start` 并置 `_spectating=true`（完赛选观战等）→ `_predictor.MarkOff(); _predictorEnabled = false; _netClock.Reset();`（按现有 mid-race 分支位置加）。
  - `HandleTcpMsg` 新增 case `"tuning_update"`（spec §6.1）：
    - 取 `msg["tuning"]` → `MiniJson.AsObject` → `TuningConfig.TryBuildBlob`；
    - 成功且 `_predictorEnabled && !_spectating`：`_tuningBlob = blob; _predictor.SetTuning(blob); Log("[TK] tuning_update applied fields=27");`；
    - 解析失败：`Log("[TK] tuning_update invalid ignored");`（不修改当前 blob/predictor）；
    - 未启用预测器或观战时忽略（不更新、不打印 applied）。
  - 清理（spec §6.1）：新增私有 helper（如 `ResetPredictionState()`）或直接在 `ClearRaceState`、race_end 后回 Ready、被踢/断线关闭路径（现有 `OnRoomKicked`/`HandleDisconnect`/`CloseAll` 等相关位置）执行：`_netClock.Reset(); _predictor.MarkOff(); _predictorEnabled = false; _predAbandoned = false; _histCount = 0;`（`_tuningBlob` 可保留至下局覆盖；`_hardCorrTimes` 由本局统计口径处理，可在 ClearRaceState 清空队列或保留——按「本局统计」口径在 `OnRaceStart` 重置、`ClearRaceState` 至少清 `_hardCorrTimes` 也可；计划统一：`OnRaceStart` 清本局队列，`ClearRaceState` 清 `_hardCorrTimes`）。
  - `UpdateInput(now)` 重写为 spec §6.2 五步（签名 `UpdateInput(double now)` 不变，`Update()` 每帧调用，现有 30Hz 定时器仅在 keepalive 路径使用）：
    1. 保留 `if (!_udp.IsOpen) return;` 与首帧快照前 HELLO 重试逻辑（现有）。
    2. 若 `!_predictorEnabled || _spectating || _raceOver || _selfFinished || _predictor.Mode == PredictorMode.Off`：走 keepalive 零输入路径（仅当 `now >= _nextInputAt`；`_input.Reset()` 零输入 → `_inputTick++` → 写 `_hist*` 发送环（tick = `_inputTick`，最多 5 帧）→ `SendRedundantInput(now)` → `_nextInputAt = now + 1.0/30.0`）。此路径不写 Predictor/统计。
    3. 否则若 `!_netClock.Synced`：同上 keepalive 零输入路径（等待首帧快照；首帧 `Resync` 后由步骤 5 追赶）。
    4. 否则若 `_predAbandoned`：本帧不推进、不采样、不发包；结尾调用 `_predictor.TickVisualOffset(Time.deltaTime)`；返回。
    5. 否则（预测路径）：
       - `uint target = _netClock.TargetPredTick(now); long lag = (long)target - (long)_predictor.CurTick;`
       - `lag > 16`：`_predAbandoned = true;` 本帧不推进/不采样/不发包；调用一次 `_predictor.TickVisualOffset(Time.deltaTime)`；返回（等待下一帧本机快照触发 `Resync` 清标志）。
       - 否则循环 `int steps = 0; while (lag > 0 && steps < 4 && _predictor.Mode != PredictorMode.Off)`：每步：
         - 采样一次当前输入并量化 4 字节 `PackedInput q`：本地 `_input.Poll()` 读量化后的 `Steer/Throttle/Brake/Buttons`（`sbyte steer` 等，按 `LocalInput` 现有字段）；autopilot：按 §6.5（0x50 道具 gate + 控车优先 `_selfView` 有效位置或 `TryGetLatestKart`）计算转向/油门/刹车/按钮，`_input.SetDrive(...)` 后读四个量化字段；
         - `uint T = _predictor.CurTick + 1;` 写入发送环（`_histTick[_histHead] = T; _histSteer[...] = q.Steer; ...; _histHead = (_histHead + 1) % UdpRt.RedundantFrames; if (_histCount < UdpRt.RedundantFrames) _histCount++;`，按现有环写/读顺序保证 `SendRedundantInput` 输出旧→新、最后一帧最新）；
         - 若 `Mode == Predict` → `bool ok = _predictor.Advance(q);`（返回 false 时 `Predictor` 已置 `Mode = Off`，跳出循环；下一帧第 2 步走 keepalive）；若 `Mode == Follow` → `_predictor.AdvanceIdle(q);`；
         - `SendRedundantInput(now);`（tick 取 `_histTick`；现有函数不改协议/分配模式）
         - `steps++`；`lag--`（或每步重算 `lag = (long)target - (long)_predictor.CurTick`）；
       - 循环结束后（无论是否追平/`lag <= 0`）调用一次 `_predictor.TickVisualOffset(Time.deltaTime)`；
       - `lag <= 0` 时不做任何推进/采样/发包，仅 `TickVisualOffset`。
    - `_histCount/_histHead` 的写环细节与现有 `SendRedundantInput` 读取顺序保持一致（读取最近 `count` 帧按旧→新）。
  - `HandleSnapshot`（spec §6.3）：`_buf.Push(tick, karts, localNow, _udp.RttSec)` 返回 true 后顺序执行：
    1. 若 `_predictorEnabled && !_spectating`：`_netClock.OnSnapshot(tick, localNow, _udp.RttSec);`（`localNow` 为 UdpRt 回推后的到达时刻）。
    2. 查找本机 kart：`karts[i].Id == _slot`（`karts` 为解码数组；现有查找/循环方式）；若 `_predictorEnabled && !_spectating && self != null`：
       - 若 `!_predictor.Synced || _predAbandoned`：`_predictor.Resync(self, tick); _predAbandoned = false; Log("[TK] PRED_INIT tick=" + tick);`；
       - 否则 `var res = _predictor.OnSnapshotSelf(self, tick);` 按枚举：
         - `HardCorrection`：`_hardCorrTimes.Add(localNow);`；`Log($"[TK] PRED_HARD tick={tick} corr={_predictor.LastCorrectionMeters:F3}m replay={_predictor.LastReplayFrames}")`；
         - `Resync`：`Log($"[TK] PRED_RESYNC tick={tick}")`；
         - `EnterFollow`：用 `_lastSelfDisplayX/_lastSelfDisplayZ` 与新采样坐标：`int fn = _buf.SampleServerTime(_netClock.EstimatedServerTime(localNow), _followSample);` 在 `0..fn-1`（或按现有采样数组索引方式）查 `Id == _slot` 的条目；找到则 `newX/newZ` 取该条目 `X/Z`，否则用 `_lastSelfDisplayX/Z`；调 `_predictor.OnEnterFollowHandoff(_lastSelfDisplayX, _lastSelfDisplayZ, newX, newZ);`；`Log($"[TK] PRED_FOLLOW enter=1 tick={tick}")`；
         - `ExitFollow`：`_predictor.OnExitFollowHandoff(_lastSelfDisplayX, _lastSelfDisplayZ);`；`Log($"[TK] PRED_FOLLOW exit=1 tick={tick}")`；
         - `Finished`：`Log($"[TK] PRED_FINISH tick={tick}")`（预测已停，走既有完赛流程）；
         - `SmallCorrection`：只计数（Predictor 内已计），不逐条打日志；
         - `None` / `Ignored`：无动作。
    3. 保留现有 `_sawSnapshot/_latestTick/_latestKarts/_latestBoxMask/_latestMissiles/_latestBananas/_hasSnapshotWorld`、来袭导弹清除、`_itemVisual.ApplySnapshot` 等逻辑不变（本机 kart 查找与现有逻辑复用，不改世界状态更新顺序）。
  - `Start`/`OnSession` 等：不新增订阅；`_netClock/_predictor` 为普通字段（构造即分配）。`Update()` 中现有 `UpdateInput(now)` 调用位置保持；本 Task 不改视图/HUD/autopilot 的其它分支（除 `UpdateInput` 内采样逻辑必须写 autopilot 采样/道具 gate——见下）。

**行为约束（spec §4.2、§6.1-§6.3）：**
- 推进规则严格按 §4.2：每渲染帧最多 `MaxCatchUp = 4` 步、每步重新采样当前输入并写 5 帧发送环、`lag > 16` 置 `_predAbandoned` 不采样不发包、`lag <= 0` 不推进不采样不发包（同一预测帧不重复发包）；`_predAbandoned` 只由下一次本机快照的 `Resync`（`!_predictor.Synced || _predAbandoned` 分支）清除并打 `[TK] PRED_INIT`。
- `_predAbandoned` 与 `Resync`：进入 abandoned 后所有本机快照都走 `Resync`（因 `|| _predAbandoned`），`Resync` 清标志并重新对齐。
- 首帧同步：`race_start` 后、首帧快照前只走 keepalive 零输入（`_netClock.Synced == false`）；首帧快照 `Resync(self, tick)` 建立基线，之后按 `TargetPredTick` 追赶（每帧最多 4 步）。`race_start` 正常开赛时 `_netClock.Reset()`、`_histCount = 0`、`_inputTick = 0`。
- `tuning_update`：仅在 `_predictorEnabled && !_spectating` 时应用；`SetTuning` 置 pending，下一个本机快照先 `Resync` 并返回 `Resync`（日志 `PRED_RESYNC`）；失败/未启用不修改 `_tuningBlob`。
- 观战（`spectator=true`，含赛中重连/完赛选观战 `_spectating=true`）：不启用预测器、不调 `_netClock.OnSnapshot`、不调 `Predictor`、不做视图预测；完全走 keepalive 零输入与原 100 ms 渲染路径。
- `SendRedundantInput` 的 tick 来源：预测路径用 `_histTick` 中写入的预测帧号（`_predictor.CurTick` 序列）；keepalive 路径用 `_inputTick++` 本地自增；`UdpRt.SendInput` 不改。
- `OnRaceStart` 正常开赛的 `tuning` 解析失败（缺失/非对象/非法字段）必须回退 `TuningConfig.DefaultBlob()` 并打 `[TK] tuning invalid fallback`，不阻断开赛。
- 本 Task 的 autopilot 输入采样（在 `UpdateInput` 预测循环内）必须使用 §6.5 的 `(own.Flags & 0x50) == 0` 与 SelfView 优先控车（Task 9 提供 `_selfView`；本 Task 可先使用现有 `TryGetLatestKart` 与更新后的 0x50 gate，Task 9 接入 SelfView 优先；计划约定：0x50 gate 在 Task 8 的 `UpdateInput` 中改，SelfView 控车优先在 Task 9 补，避免本 Task 引用未定义 `_selfView`）。

**Steps:**
- [ ] Step 1: 按上述约束修改 `NetworkRunner.cs`（字段；`OnRaceStartMsg`/`OnRaceStart`；`HandleTcpMsg` 的 `tuning_update`；`ClearRaceState`/断线/被踢清理；`UpdateInput` 重写；`HandleSnapshot` 对账与日志；`SendRedundantInput` tick 来源确认；autopilot 道具 gate 改 `0x50`）。
- [ ] Step 2: 验证：Unity 编译 0 error；UNITY EDITMODE 全部测试仍全绿（编译未被破坏）。
- [ ] Step 3: 实机/联调验证 **由用户执行**（Task 10 统一验收时先做冒烟：本地服务端 + 1 客户端 + 1 bot，确认 Console 出现 `[TK] PRED_INIT tick=...`、车辆响应输入、无异常刷屏；F1 面板在 Task 9 接入后验证）。
- [ ] Step 4: 汇报并等指令（建议提交信息：`feat: wire NetClock and Predictor into NetworkRunner`）。

---

### Task 9: `NetworkRunner` 本机统一视图、HUD/小地图/相机/autopilot、`NetStats` 填充与日志

**Files:**
- Modify: `TickKart/Assets/Scripts/Game/NetworkRunner.cs`

**Interfaces:**
- Consumes: Task 7 `NetStatsModel/NetStatsPanel`（`using TickKart.Dev;`）；Task 8 字段 `_netClock/_predictor/_predictorEnabled/_predAbandoned/_lastSelfDisplayX/_lastSelfDisplayZ/_hardCorrTimes/_followSample/_tuningBlob`；Task 4 `SnapshotBuffer.SampleServerTime`、`UdpRt.TxSeq/LastAckedSeq`；现有 `UpdateRacers`/`UpdateCamera`/`SyncModels`/`UpdateInput`（autopilot 分支）/小地图绘制数据/`_sampled`/`_sampledCount`/`_latestTick`/`_latestKarts`/`HandleSnapshot`/`Update`/`Start`/`LogStatus`/`FinishAndQuit`/`EnsureRacer`/`KartView.Apply`/`TryGetLatestKart`/`TrackPilot`/`Keyboard.current`。
- Produces（spec §6.4、§6.5、§7.2-§7.4）:
  - `private struct SelfView { public bool Valid; public bool FromPredict; public float X, Y, Z, Yaw, Speed; public byte DriftState, Flags, DriftCharge; }`；字段 `private SelfView _selfView;`。
  - `private NetStatsModel _netStatsModel;`、`private NetStatsPanel _netStatsPanel;`，及窗口/计数辅助字段：`private float _raceSeconds;`、`private float _statWindowSec;`、`private uint _statLastTxSeq; private uint _statLastAckSeq;`、`private long _statLastReplays;`、`private int _dlPrevTick; private int _dlWindowMissing; private int _dlWindowReceived; private float _uplinkLossEma; private float _downlinkGapPct; private float _replaysPerSec;`。
  - 方法：`private void RefreshSelfView(double now)`（或合并进 Update 流程）、`private void UpdateNetStats(double now)`。
  - `Start`：`_netStatsModel = new NetStatsModel(); _netStatsPanel = gameObject.AddComponent<NetStatsPanel>(); _netStatsPanel.Model = _netStatsModel;`（放 `Start` 的初始化处一次）。
  - `OnRaceStart` 正常开赛本局统计重置：`_raceSeconds = 0f; _hardCorrTimes.Clear(); _statWindowSec = 0f; _statLastTxSeq = _udp.TxSeq; _statLastAckSeq = _udp.LastAckedSeq; _statLastReplays = _predictor.ReplayCount; _dlPrevTick = 0; _dlWindowMissing = 0; _dlWindowReceived = 0; _uplinkLossEma = 0f; _downlinkGapPct = 0f; _replaysPerSec = 0f;`（累计预测器统计不清；`_netStatsModel.Visible` 保持用户当前开关状态不清）。

**行为约束（spec §6.4/§6.5/§7.2-§7.4）：**
- `Update()` 流程（现有 `UpdateInput(now)` 之后、`UpdateRacers` 之前）：
  1. `RefreshSelfView(now)`：
     - 前置 `bool predActive = _predictorEnabled && !_spectating && !_selfFinished && !_raceOver;`
     - `predActive && _predictor.Synced && _predictor.Mode == PredictorMode.Predict`：`Valid=true; FromPredict=true; X = _predictor.X + _predictor.VisOffX; Z = _predictor.Z + _predictor.VisOffZ; Y = 0f; Yaw = _predictor.Yaw; Speed = _predictor.Speed; DriftState = _predictor.DriftState; Flags = _predictor.Flags; DriftCharge = _predictor.DriftCharge;`；
     - `predActive && _predictor.Synced && _predictor.Mode == PredictorMode.Follow`：`int n = _buf.SampleServerTime(_netClock.EstimatedServerTime(now), _followSample);` 在采样结果中查 `Id == _slot`（按现有 `_followSample` 输出索引/字段判断）：找到 → `X = k.X + _predictor.FollowOffX; Z = k.Z + _predictor.FollowOffZ; Y = k.Y; Yaw = k.Yaw; Speed = k.Speed; DriftState = k.DriftState; Flags = k.Flags; DriftCharge = k.DriftCharge; Valid=true; FromPredict=false;`；找不到 → 保持上一帧显示：`Valid=true; FromPredict=false;` 且 `X/Y/Z/Yaw/Speed/DriftState/Flags/DriftCharge` 沿用上一帧 `_selfView`（不置 0/不跳）；
     - 否则：`_selfView.Valid = false; _selfView.FromPredict = false;`（其余字段可保留但不被读取）。
  2. 记录本机实际显示坐标：`if (_selfView.Valid) { _lastSelfDisplayX = _selfView.X; _lastSelfDisplayZ = _selfView.Z; }` 否则若当前有本机采样（`_sampled[viewSlot]` 有效，按现有有效性判断）→ `_lastSelfDisplayX = _sampled[viewSlot].X; _lastSelfDisplayZ = _sampled[viewSlot].Z;`（无采样保持上次值）。
  3. `_raceSeconds`：每渲染帧若 `_raceActive && !_raceOver` → `_raceSeconds += Time.deltaTime;`（跨局累计？spec §7.2 写「`raceSeconds` = 各局 Racing 状态实际渲染帧 dt 累计（跨局累计、大厅/结算等待不计）」，但 §6.1 说「本局统计（`_raceSeconds` 基准、`_hardCorrTimes` 队列…）重置」——计划口径统一：`OnRaceStart` 重置本局基准、`_raceSeconds` 在 `_raceActive && !_raceOver` 时累计并在每局 `OnRaceStart` 归 0（按「本局/当前局」计算 HardPerMin；spec §7.2 的「跨局累计」理解为：房内连续多局时不在局间结算清零? 但 §6.1 明确 `_raceSeconds` 基准在开赛重置；为使 `HardPerMin` 在两局之间有连续口径，采用：`_raceSeconds` 跨局累计且不在 `OnRaceStart` 清零、仅在断线/回大厅/ClearRaceState 清零? 存在冲突。按 spec §9 DoD「hardPerMin < 5（按累计比赛时间折算）」与 §7.2「各局 Racing 状态的实际渲染帧 dt 累计（跨局累计、大厅/结算等待不计）」，采用跨局累计：`_raceSeconds` 不在 `OnRaceStart` 归零，只在 `ClearRaceState`/断线/主动离开房间时归零；`_hardCorrTimes` 是 60s 墙钟队列（自然跨局滑动）；不过 §6.1 说「本局统计（`_raceSeconds` 基准、`_hardCorrTimes` 队列、1s 速率窗口等）重置」——以 §6.1 为准在 `OnRaceStart` 重置 `_raceSeconds` 基准与 `_hardCorrTimes`，但 §7.2 又要求跨局累计。计划采取折中并明确写死：**`_raceSeconds` 跨局累计，仅 `ClearRaceState`/断线时归零；`OnRaceStart` 不清 `_raceSeconds`**；`_hardCorrTimes` 每次 `OnRaceStart` 不清历史（60 s 滑窗自然淘汰；若需要本局可保留）。这样 HardPerMin 累计口径稳定且符合 DoD「按累计比赛时间折算」；实施时按此约束执行（并在验收报告中说明）。）——注意：为消除 spec 内部歧义，计划在 Self-Review「遗留风险」中也说明此口径决定。
     - 为简化并保持一致：实现写死 `_raceSeconds` 跨局累计（`ClearRaceState`/断线/离开房间归 0，`OnRaceStart` 不清）；`_hardCorrTimes` 60s 滑窗（不每局清空）；`OnRaceStart` 仅重置 1s 窗口累计（`_statWindowSec=0`、`_statLastTxSeq/_statLastAckSeq`、`_statLastReplays`、`_dlPrevTick=0`、`_dlWindowMissing=0`、`_dlWindowReceived=0`）与 `_uplinkLossEma/_downlinkGapPct/_replaysPerSec`（速率窗口显示归零）；`_netStatsModel.Visible` 不动。Task 8 中 `OnRaceStart` 写的 `_hardCorrTimes.Clear()`/`_raceSeconds=0` 按本 Task 口径修正为上述。
  4. `UpdateNetStats(now)`（每帧调用，内部按窗口结算）：
     - 注入：`InjectDelayMs = _sim != null ? _sim.DelayMs : simDelayMs;`、`InjectLossPct = _sim != null ? _sim.LossPct : simLossPct;`、`RttMs = _udp.RttSec * 1000f;`
     - 1 s 窗口：`double dt = Math.Max(0.0, now - _lastStatsNow)`（本帧 delta，使用与 `now` 一致时间源；或 `Time.deltaTime`；计划用 `now` 差）；`_statWindowSec += dt`；若 `_statWindowSec >= 1.0f`（或跨帧累加满 1s）：
       - `UplinkLossPct`：`uint dTx = unchecked(_udp.TxSeq - _statLastTxSeq); uint dAck = unchecked(_udp.LastAckedSeq - _statLastAckSeq);` 若 `dTx > 0`：`float ratio = Mathf.Clamp((float)dAck / (float)dTx, 0f, 1f); float loss = (1f - ratio) * 100f; _uplinkLossEma += 0.25f * (loss - _uplinkLossEma);` 更新 `_statLastTxSeq/_statLastAckSeq` 为当前值；若 `dTx == 0` 保持 `_uplinkLossEma`（不更新 last 也可，保持到下次有发送；last 保持即可，下一次 dTx 会累计跨窗口增量——为准确应：dTx==0 时不更新 last，保持累积）；窗口无发送保持；
       - `DownlinkGapPct`：若 `_dlWindowReceived > 0`（或 `received + missing > 0`）：`float gap = (float)_dlWindowMissing / (float)(_dlWindowReceived + _dlWindowMissing) * 100f; _downlinkGapPct = gap;`；重置 `_dlWindowMissing = 0; _dlWindowReceived = 0;`（`_dlPrevTick` 跨窗口保留）；无快照保持上次值；
       - `ReplaysPerSec`：`long dRep = _predictor.ReplayCount - _statLastReplays; _replaysPerSec = (float)(dRep / Math.Max(_statWindowSec, 0.001f)); _statLastReplays = _predictor.ReplayCount;`
       - 重置 `_statWindowSec = 0f;`（若一帧 dt 很大，直接归 0 近似即可）。
     - `SnapshotLagTicks = (_netClock.Synced && _latestTick > 0 && _predictorEnabled && !_spectating) ? (int)((long)_netClock.EstimatedServerTick(now) - (long)_latestTick) : 0;`
     - `UnconfirmedTicks = _selfView.Valid ? (int)((long)_predictor.CurTick - (long)_latestTick) : 0;`
     - `AvgReplayFrames = _predictor.ReplayCount > 0 ? (float)((double)_predictor.ReplayFramesTotal / (double)_predictor.ReplayCount) : 0f;`、`LastReplayFrames = _predictor.LastReplayFrames;`
     - `HardPerMin`：`for (int i = _hardCorrTimes.Count - 1; i >= 0; i--) if (now - _hardCorrTimes[i] > 60.0) _hardCorrTimes.RemoveAt(i);` `float hc = _hardCorrTimes.Count; _netStatsModel.HardPerMin = _raceSeconds < 60f ? hc * 60f / Mathf.Max(_raceSeconds, 1f) : hc;`
     - `DriftTicksPerMin = _netClock.DriftTicksPerMin;`、`VisOffM = _predictor.Mode == PredictorMode.Follow ? Mathf.Sqrt(_predictor.FollowOffX * _predictor.FollowOffX + _predictor.FollowOffZ * _predictor.FollowOffZ) : Mathf.Sqrt(_predictor.VisOffX * _predictor.VisOffX + _predictor.VisOffZ * _predictor.VisOffZ);`
     - `ClockSynced = _netClock.Synced; EstServerTick = _netClock.EstimatedServerTick(now); TargetPredTick = _netClock.TargetPredTick(now); LeadTicks = _netClock.LeadTicks;`
     - `Mode`：`if (!_predictorEnabled || _spectating || _selfFinished || _raceOver || _predictor.Mode == PredictorMode.Off) "OFF"; else if (!_netClock.Synced) "WAIT"; else if (_predictor.Mode == PredictorMode.Predict) "PRED"; else "FOLLOW";`
     - `CurPredTick = _predictor.CurTick; Replays = _predictor.ReplayCount; SmallCorr = _predictor.SmallCorrections; HardCorr = _predictor.HardCorrections; LastCorrM = _predictor.LastCorrectionMeters; MaxCorrM = _predictor.MaxCorrectionMeters; RttMs; UplinkLossPct = _uplinkLossEma; DownlinkGapPct = _downlinkGapPct; ReplaysPerSec = _replaysPerSec;`
     - `Visible` 不修改。
  - `HandleSnapshot`（Task 9 追加）：在 `_buf.Push(...) == true` 分支内（`_netClock.OnSnapshot` 附近，且仅在非观战/启用或所有接受快照都统计？spec §7.2 说「对每个被接受的快照累计」——对 `_buf.Push` 返回 true 的所有快照统计，不区分观战）：`if (_dlPrevTick != 0 && tick > (uint)_dlPrevTick + 1) _dlWindowMissing += (int)tick - _dlPrevTick - 1; if (_dlPrevTick != 0) _dlWindowReceived += 1; _dlPrevTick = (int)tick;`（首帧仅设 `_dlPrevTick`，不计 missing/received，避免开局误算；`tick` 转 int 注意正常范围 < 2^31；若后帧 tick 未增（重复/乱序已被 Push 去重接受）按 `missing = max(0,...)` 公式）。
  - `UpdateRacers(now)`：
    - 其他车保持 `_buf.Sample(now, _sampled)` + 插值 + `KartView.Apply` 原路径；
    - 本机（非观战，`id == _slot`）若 `_selfView.Valid`：`EnsureRacer` 后 `KartView.Apply(self.X, self.Y, self.Z, self.Yaw, self.Speed, false, self.DriftState, self.Flags, self.DriftCharge)`（观战时 `_selfView.Valid=false` 走原路径）；
    - 平滑统计 `_maxStep/_maxYawStepDeg` 使用实际渲染坐标（本机为 SelfView 坐标/偏移后，其他车同旧）；
    - `UpdateCamera` 跟随 `_racers` 不变；相机 FOV 的 `driftState`：`int viewSlot = _spectating ? _spectateSlot : _slot;` 用 `_selfView.Valid ? _selfView.DriftState : _sampled[viewSlot].DriftState`（其他不变）。
  - `SyncModels(now)`：
    - 本机 `SpeedMps/Drifting/Boosting/DriftCharge`：`_selfView.Valid` → 读 SelfView（`SpeedMps = _selfView.Speed`；`Drifting` 判定按现有 `DriftState == 1` 或 flags bit0 口径，保持现有 HUD 判定逻辑，输入换 SelfView 的 DriftState/Flags；`Boosting` 按 `DriftState == 2 || (Flags & 2) != 0` 等现有口径；`DriftCharge` 现有 HudModel 字段若为 0..255/0..1 按现有单位直接填 `_selfView.DriftCharge`）；
    - 其余 `LapDisplay/Rank/ItemHeld/Spinning/Slowed/Stunned/HitFlash/IncomingMissile` 保持取 `_sampled[viewSlot]`（观战同样原逻辑）；
    - `NetworkWarning/WaitingForData` 判定不变（只看 `_buf`）。
  - 小地图：绘制数据准备处，本机（非观战）`if (_selfView.Valid) 用 _selfView.X/Z/Yaw`，否则 `_sampled`；其余车 `_sampled`；观战不变。
  - autopilot（§6.5，位于 `UpdateInput` 采样逻辑）：
    - 道具 gate：`if (own.Item != 0 && (own.Flags & 0x50) == 0)`（`own` 仍 `TryGetLatestKart`；0x10 失控或 0x40 晕眩不可用，0x20 减速可用）；15 tick 脉冲逻辑不变（`_autoItemTicks` 达 15 时本次采样 `SetDrive(steer, throttle, brake, 2)` 并清零，其余 0）；
    - 控车位置：`_pilot.ControlForSlot` 之前取位置：`if (_selfView.Valid) 用 (_selfView.X, _selfView.Z, _selfView.Yaw) else TryGetLatestKart(...)`（原有 `TryGetLatestKart` 无则零输入逻辑保留）。
  - `Update()`：F1 开关：`if (Keyboard.current != null && Keyboard.current.f1Key.wasPressedThisFrame) _netStatsModel.Visible = !_netStatsModel.Visible;`（放 Update 内每次执行；不依赖旧 Input）。
  - `LogStatus` 每秒行：在现有行末尾追加 spec §7.4 字段：` mode=%s predTick=%u lead=%d replays=%ld replayFrames=%ld small=%ld hard=%ld hardPerMin=%.2f lastCorr=%.3fm maxCorr=%.3fm drift=%.2f/min`（`mode` 取 `_netStatsModel.Mode`；观战/未同步为 `OFF/WAIT`，数值 0；`replayFrames` 取 `_predictor.ReplayFramesTotal`；格式使用与现有日志一致的字符串格式；建议 `CultureInfo.InvariantCulture` 防地区小数逗号）。
  - `FinishAndQuit`（`[TK_DONE]`）：末尾追加 `replays=%ld replayFrames=%ld smallCorr=%ld hardCorr=%ld lastCorr=%.2fm maxCorr=%.2fm hardPerMin=%.2f raceSeconds=%.1f driftTicksPerMin=%.2f`（来自 `_predictor`/`_netClock`/`_hardCorrTimes`/`_raceSeconds`；在 Finish 时先刷新一次 HardPerMin 口径计算）。
  - 观战/未同步/完赛：`_selfView.Valid=false`，渲染/HUD/小地图/相机完全回退 `_sampled` 原路径，行为与 S3 一致。

**行为约束（spec §6.4/§6.5/§7.2-§7.4）：**
- 所有本机显示（KartView、HUD 即时量、小地图本机、相机 FOV）读同一份 `_selfView`；离散权威状态（圈数/名次/道具持有/受击/来袭导弹/完赛流程）仍取 `_sampled[viewSlot]`；预测不影响玩法判定与服务端规则。
- Follow 模式显示用 delay-0 采样 `SampleServerTime(EstimatedServerTime(now))`，使用独立输出数组 `_followSample`，不覆盖其他车共用的 `_sampled`；采不到本机保持上一帧显示坐标。
- `NetStatsModel` 各字段计算口径严格按 §7.2（Uplink 0.25 EMA、Downlink 窗口 gap、SnapshotLag/Unconfirmed、ReplaysPerSec、AvgReplayFrames、HardPerMin 60s 队列 + raceSeconds 折算、VisOff/FollowOff 长度）；1s 窗口无数据时保持上次值、初值 0。
- F1 仅使用新 Input System（`UnityEngine.InputSystem.Keyboard.current.f1Key.wasPressedThisFrame`）；禁止 `UnityEngine.Input`。
- 日志只追加字段不改既有前缀字段；十进制格式使用 `InvariantCulture` 防止本地化逗号破坏解析。
- `NetStatsPanel` 挂载一次（Start），不重复添加；`Model.Visible` 初值 false。

**Steps:**
- [ ] Step 1: 修改 `NetworkRunner.cs`：`SelfView`/`RefreshSelfView`/显示坐标记录/`_raceSeconds` 与统计窗口字段；`Update` 接入 F1 与 `UpdateNetStats`；`UpdateRacers`/`UpdateCamera`/`SyncModels`/小地图；autopilot 0x50 gate 与 SelfView 控车；`Start` 挂载 `NetStatsPanel` 并绑定 `_netStatsModel`；`HandleSnapshot` 下行 gap 统计；`LogStatus` 与 `FinishAndQuit` 追加字段。
- [ ] Step 2: 验证：Unity 编译 0 error；UNITY EDITMODE 全部测试全绿（既有 + S4 新增）。
- [ ] Step 3: 运行期验证 **由用户执行**（Task 10 统一验收）：F1 面板显示/隐藏与数值合理；HUD/小地图/相机/尾焰正常；手动驾驶/漂移/使用道具/受击进入 Follow 再恢复；Console 每秒日志含新字段、`[TK_DONE]` 含新字段；`--tk-delay 100 --tk-loss 3` 下 `rtt≈100ms`、`upLoss≈3%`、`downGap≈0%`。
- [ ] Step 4: 汇报并等指令（建议提交信息：`feat: self view, stats model, autopilot fixes and net logs`）。

---

### Task 10: 汇总验收与文档（S4-1..S4-6）

**Files:**
- Create: `docs/superpowers/reports/2026-12-22-s4-acceptance.md`
- Modify: `README.md`
- Modify: `server/README.md`
- Modify: `tools/bot/README.md`
- Modify: `docs/superpowers/plans/2026-12-13-tickkart-s2-s6-roadmap.md`（S4-1..S4-6 勾选）

**Interfaces:**
- Consumes: Task 1-9 全部产出与用户反馈的运行期测试结果/日志。
- Produces: 脱敏验收报告（无真实公网 IP/凭据/主机名/绝对路径；结构参照 S3 报告：DoD 表、本地检查结果、运行期证据、实施偏差与已知限制、待人工补验项）；三处 README 更新（协议 v4 与输入 tick 语义、服务端输入环/`input_stats`/`input_stats` 说明、`race_start.tuning`/`tuning_update` 广播、客户端预测/校正/F1 面板/日志字段、bot `--rounds`/多局、`dod_s2.py`/`dod_s3.py` 适配、10 分钟验收步骤）；roadmap S4-1..S4-6 勾选。

**行为约束（spec §9）：**
- 实现方本地检查（必须全绿后汇报）：
  - GTEST 构建+运行全绿；
  - LUACLIB 构建通过；
  - WIN-DLL 重编通过并记录产物状态；
  - BOT 构建通过；
  - PY-COMPILE（`dod_s2.py`/`dod_s3.py`）通过；
  - UNITY EDITMODE 全部测试类全绿（`NetClockTests`/`PredictorTests`/`TuningConfigTests`/`TrackBlobTests`/`ProtocolGoldenTests`/`SnapshotBufferTests`/`TrackDataTests`/`KcpChannelTests`/`HudMathTests`/`KartViewTests`/`LocalInputTests` 等）；
  - `git status` 确认 `server/service/rules/tuning.lua`、`server/service/rules/items.lua`、`shared/tracks/track01.json` 未被测试污染，工作区无临时/日志文件（`runtime-data` 不入库）。
- 由用户执行的运行期验收清单（逐项记录结果到报告）：
  1. 标准 LUA 测试：`test_room_inputs`→`ROOM_INPUTS_TEST_OK`；`test_room`→`ROOM_TEST_OK`；`test_room_items`→`ROOM_ITEMS_TEST_OK`；`test_race`→`RACE_TEST_OK`；`test_core`→`CORE_TEST_OK`（如涉及 `test_track`/`test_items` 顺带确认无回归）。
  2. bot：单局→`BOT_DONE ... race_end=ok`、`KCP_EVT_OK count>0 last_seq=...`、退出码 0；多局 `--autopilot track --rounds 2` 与 `--rounds 0 --seconds <N>` → 多局 `BOT_ROUND_END`、`BOT_DONE ... rounds=...`、末局/累计 `KCP_EVT_OK`，各局名次有效。
  3. `dod_s2.py`（`all`）→`DOD_S2_OK`（及既有分项标记）；`dod_s3.py`→`DOD_S3_OK`（记录具体标记与关键日志）。
  4. Unity 实机冒烟：本地服务端 + 客户端 1 人（或 + bot 1 人）：`[TK] PRED_INIT tick=...` 出现；手动加速/转向/漂移/道具/受击；受击进入 Follow（`PRED_FOLLOW enter=1`）并恢复（`PRED_FOLLOW exit=1`）；完赛 `PRED_FINISH`/回 Ready 再开新局预测重置；F1 面板开关与显示（`delay/loss/rtt/upLoss/downGap/lead/drift/mode/small/hard` 等）；`--tk-delay 100 --tk-loss 3` 下实测 `rtt≈100ms`、`upLoss≈3%`、`downGap≈0%`。
  5. 10 分钟验收（DoD6）：
     - 场景 A：`--tk-delay 100 --tk-loss 0` 跑 10 分钟；
     - 场景 B：`--tk-delay 0 --tk-loss 3` 跑 10 分钟；
     - （可选参考）场景 C：`--tk-delay 100 --tk-loss 3`；
     - 命令形态：本地服务端 + 桌面客户端 `--tk-auto 1 --tk-ready 1 --tk-autopilot 1 --tk-seconds 600 --tk-log <日志路径>`（`--tk-log` 需带路径值，autoReady 自动续局）+ 陪跑 bot `--autopilot track --rounds 0 --seconds 600` 同房连跑约 4~5 局；
     - 每场景核对：`hardPerMin < 5`（按累计比赛时间折算）、`|drift| < 1 tick/分钟`、无 `PRED_RESYNC` 风暴（非首帧/换 tuning 的 Resync 合理）、bot 多局完赛 `KCP_EVT_OK` 一致、无异常/卡死。
  6. Windows 打包（更新桌面包时）保留 `runtime-data/client.json`；如更新 `TickKart-win64` 记录版本与结果。
  7. 公网/多人脱敏联调（如执行）记录观察结果（不写真实 IP/凭据/主机名）。
- 报告与 spec/plan 不加入 `.gitignore`；不自动 commit/push。

**Steps:**
- [ ] Step 1: 逐项执行实现方本地检查（GTEST、LUACLIB、WIN-DLL、BOT 构建、PY-COMPILE、UNITY EDITMODE 全量）并记录结果；`git status` 检查工作区无意外改动。
- [ ] Step 2: 更新 `README.md`、`server/README.md`、`tools/bot/README.md` 与 roadmap S4-1..S4-6 勾选（协议 v4 与输入 tick 语义、服务端输入环/`input_stats`、`race_start.tuning`/`tuning_update` 广播、客户端预测与 F1 面板/日志、bot `--rounds` 与多局、`dod_s2.py`/`dod_s3.py` 适配、10 分钟验收命令）。
- [ ] Step 3: 汇总用户运行期验收结果，编写脱敏 `docs/superpowers/reports/2026-12-22-s4-acceptance.md`（DoD 表、本地检查、运行期证据、实施偏差与已知限制、待人工补验项）。
- [ ] Step 4: 汇报并等指令（建议提交信息：`docs: S4 prediction acceptance report and docs update`）。

---

## Self-Review

**1. Spec 覆盖核对：**
- §1/§1.1/§1.2 目标、已敲定决策与全局约束 → Global Constraints 与各 Task 行为约束（服务端小改、lead 超前、`race_start.tuning`、离散交互不预测、受击 Follow、完赛/观战停预测、方案 A 独立 NetClock/Predictor、0.5 m 阈值、64 帧环零 GC、量化一致、lead 公式与防抖、协议 v4 语义、首帧 Resync、F1 面板、10 分钟验收）。
- §2.1 版本 → Task 1（`protocol.h`/`Protocol.cs`/`udp_rt.lua`/golden/测试断言）。
- §2.2 输入 tick 语义 / §2.3 快照 `last_input_tick` / §2.4 `race_start` 与 `tuning_update` → Task 2（服务端）、Task 3（bot/dod 5 帧冗余与 est_tick）、Task 4（TuningConfig/JSON）、Task 8（客户端消息处理）。
- §3.1-§3.5 服务端输入环/on_inputs/tick 消费/复位与 `input_stats`/时序 → Task 2（+ `test_room_inputs.lua` 7 项、`test_room.lua`、`test_room_items.lua` 适配）。
- §4.1 `NetClock` → Task 5（+ `NetClockTests`）；§4.2 推进规则 → Task 8（`UpdateInput` 五步、keepalive、首帧、观战）。
- §5.1 常量/数据/输出/方法/统计 → Task 6；§5.2 Init/Resync/SetTuning/MarkOff → Task 6；§5.3 覆盖表 → Task 6；§5.4 Advance/AdvanceIdle → Task 6；§5.5 快照对账判定顺序/重放/误差阈值/Resync → Task 6（+ `PredictorTests`）；§5.6 显示坐标与 Handoff → Task 6（Predictor）+ Task 9（NetworkRunner 采样/交接调用）；§5.7 tuning/赛道 blob → Task 4（`TuningConfig`、`TrackData.BuildBlob`）。
- §6.1 消息处理 → Task 8；§6.2 输入与推进 → Task 8；§6.3 `HandleSnapshot` 顺序 → Task 8；§6.4 渲染/`SelfView`/`UpdateRacers`/相机/`SyncModels`/小地图 → Task 9；§6.5 autopilot 两处修正 → Task 8（0x50 gate）/Task 9（SelfView 控车优先）；§6.6 `SnapshotBuffer.SampleServerTime` → Task 4。
- §7.1 `NetStatsModel` 字段 → Task 7；§7.2 计算口径 → Task 9（含 1s 窗口、0.25 EMA、Downlink gap、SnapshotLag/Unconfirmed、HardPerMin/raceSeconds、VisOff）；§7.3 面板 UI 与 F1 → Task 7 + Task 9；§7.4 日志（`LogStatus` 追加、事件日志、`[TK_DONE]` 追加）→ Task 8（事件日志）+ Task 9（每秒/汇总）。
- §8.1 bot → Task 3；§8.2 dod_s2/dod_s3 → Task 3；§8.3 Lua 测试 → Task 2；§8.4 其余测试（`test_protocol.cpp`、`NetClockTests`、`PredictorTests`、`TuningConfigTests`、`TrackBlobTests`、`SnapshotBufferTests`、`ProtocolGoldenTests`）→ Task 1/4/5/6。
- §9 验收 DoD 1-8 → Task 10 清单与各 Task 验证步骤；§10 文件结构 → 「文件结构总览」+ Task 1 补录 spec §10 缺项；§11 风险 → 行为约束、测试断言与下方遗留风险。

**2. 尺寸/类型/签名一致性：**
- 协议 v4：`TC_VERSION`（`protocol.h`）、`Protocol.Version`（C#）、`udp_rt VER`、`golden.json` header 第 3 字节 `04`、`dod VER=4`、bot 宏编码——Task 1/3 一致。
- 尺寸：`KartState 72 B`（偏移 id 0、x 1、y 5、z 9、yaw 13、speed 17、last_input_tick 21、s 25、drift_t 29、boost_t 33、wall_cd 37、laps_done 41、next_cp 42、rank 43、drift_state 44、flags 45、seg 46、drift_charge 48、slip 50、drift_dir 54、item 55、spin_t 56、spin_rate 60、slow_t 64、slow_factor 68）、`KartInput 13 B`（`<fffB>`）、`Tuning 27×f32 = 108 B`（charge_time 偏移 36、BOOST_TIME 偏移 60）、`TrackBlob TKT1 = 24 + 12×N`（头 `<I4I2I2I4I4ff>`，track01 38508 B）、输入帧 8 B `<I4bBBB>`、输入环 64 槽、快照 31 B/车（v4 不变）、事件 12 B——Task 2/4/6/8 一致。
- Tuning 字段顺序与默认值在 Task 4/6 与 `server/service/rules/race.lua TUNING_FIELDS`、`tuning.lua`、`sim.h` 逐项一致；`TURN_SPEED_FACTOR` 用 `(float)(22.0/30.0)`（double 计算后转 float，匹配 Lua `string.pack("<f", 22.0/30.0)`），禁止 `0.7333333f`；由 `TuningConfigTests` 黄金字节验证。
- API 签名：`NetClock`（`Reset/OnSnapshot/Synced/OffsetSec/EstimatedServerTime/EstimatedServerTick/LeadTicks/TargetPredTick/RttSec/DriftTicksPerMin`）Task 5 定义、Task 8/9 消费；`Predictor`（`Init/Resync/SetTuning/MarkOff/Advance/AdvanceIdle/OnSnapshotSelf/TickVisualOffset/OnEnterFollowHandoff/OnExitFollowHandoff`、`PackedInput`、`Mode`、`SnapshotResult`、输出与统计属性）Task 6 定义、Task 8/9 消费；`TuningConfig.TryBuildBlob/DefaultBlob/FieldNames` Task 4 定义、Task 8 消费；`TrackData.BuildBlob` Task 4 定义、Task 8 消费；`SnapshotBuffer.SampleServerTime(double, SampledKart[])` Task 4 定义、Task 8/9 消费；`UdpRt.TxSeq/LastAckedSeq` Task 4 定义、Task 9 消费；`NetStatsModel` 字段与类型按 spec §7.1 Task 7 定义、Task 9 全部填充；`NetStatsPanel.Model` Task 7 定义、Task 9 绑定。
- 服务端：`input_stats` 返回 `{slots={{slot,consumed,dup,buffered}...}}`（Task 2 定义/测试一致）；`race_start` 仅在 `maybe_start` 带 `tuning=current_tuning`，两处观战不带（Task 2 行为与 `test_room.lua` 断言一致）；`tuning_update` 广播 `{type="tuning_update", tuning=current_tuning}`（Task 2 与 Task 8 `HandleTcpMsg` 一致）；`on_inputs` 接受 `1 ≤ count ≤ 8`、`consumed < tk ≤ consumed+64`、旧帧不覆盖新帧、同 tick 最新到达覆盖；`slot_buffered` 语义（有效槽数、覆盖不增、消费不减、复位归 0）在 Task 2 行为约束与测试中一致。
- 工具：bot `--rounds`（默认 1、0 无限、<0 exit 2）、`est_tick` + 5 帧环、`lead` 公式（无 RTT → 2）、多局不重置 UDP 包头 seq、每局重置 KCP 校验与 est_tick；`dod_s2.py`/`dod_s3.py` 固定 lead=2 + 5 帧环 + `pump_keepalive` 30Hz 节流（Task 3 定义/验证一致）。
- 文件清单：`shared/vectors/golden.json`（Task 1）、`server/service/udp_rt.lua`（Task 1）、`server/test/test_stub_push.lua` 与 `test_room_inputs.lua`（Task 2）、`TuningConfig.cs`/`TrackBlobTests.cs`/`TuningConfigTests.cs`（Task 4）、`NetClock.cs`/`NetClockTests.cs`（Task 5）、`Predictor.cs`/`PredictorTests.cs`（Task 6）、`Dev/NetStatsPanel.cs`（Task 7）、`NetworkRunner.cs`（Task 8/9）、验收报告（Task 10）与「文件结构总览」和 spec §10 一致（spec §10 在 Task 1 补录 `udp_rt.lua` 与 `test_stub_push.lua`）。

**3. 占位符扫描：**
- 已核对本计划无「TBD/TODO/implement later/fill in details」；不预写完整实现代码（只给接口、行为约束、测试与验证标准）；所有服务端/联调/实机/10 分钟验收步骤均标注「由用户执行」；各 Task 以「汇报并等指令（建议提交信息：…）」结束；无真实 IP/凭据/主机名/本机绝对路径（仅使用仓库约定的 `e:\pro\TickKart` 与 WSL `/mnt/e/pro/TickKart`）。
- 注意项：`NetStatsModel` 在 Task 7 定义、Task 8 可先声明 `_netStatsModel` 但实际绑定/填充在 Task 9（Task 8 不引用未定义字段）；`SelfView` 在 Task 9 定义，Task 8 的 autopilot 采样先用 `TryGetLatestKart`+0x50 gate，Task 9 再切 SelfView 优先，避免跨 Task 引用未定义成员；`_lastSelfDisplayX/Z` 与 `_hardCorrTimes` 在 Task 8 声明并初始化（初始 0 / 空表），Task 9 每帧刷新。

**4. 遗留风险提示（实现阶段关注）：**
- **`TURN_SPEED_FACTOR` 默认精度**：必须用 `(float)(22.0 / 30.0)`（或经黄金字节验证的等价写法），不可用 `0.7333333f` 字面量；否则 `DefaultBlob()` 与 Lua `race.pack_tuning` 默认表字节不等，导致客户端预测与服务端物理出现系统性偏差（`TuningConfigTests` 黄金字节应直接捕获）。
- **dod `pump_keepalive` 高频调用 `input()`**：原 `pump_keepalive` 每 10 ms 调一次 `d.u.input(0,0,0,0)`，会让 `est_tick` 以 ~3× 速率增长且快照 `max(est_tick, snap+2)` 无法拉回，最终 `tk > consumed+64` 全部被服务端丢弃；Task 3 必须按 30 Hz 节流保活发送（每次仍 pump）。
- **`test_room_items.lua` `send_input` 适配**：若两次调用（按钮 2 → 按钮 0）使用相同未来基准 tick，第二次包会在服务端消费前覆盖第一次的按钮 2 帧，导致道具从未触发；必须维护单调不重叠的 5 帧目标区间（`target = max(最新快照 tick, input_floor) + 1; input_floor = target + 4`），且 `target + 4` 距 `consumed` 远小于 64 窗口。
- **`test_room_inputs.lua` 时序抖动**：skynet 调度下 `input_stats` 与快照/消费存在 0..1 tick 偏差；断言用 `wait_fn` 等目标 tick 与不变量（`last_input_tick == snap.tick`、`dup == consumed − 已知命中数`、相对基线的增量）而非固定 sleep 后取精确值；环回绕用例约需 64 ticks（~2.2 s），timeout 需 ≥ 600 cs；`on_leave` 后槽位数/快照 n 变化按现有 `room.lua` 行为断言（计数归零）。
- **`test_room_inputs.lua` 两个成员对 `push` 的捕获**：runner 自身收 `push`（`broadcast` 直接发 Lua 表，未经 JSON 编码；值为 Lua number，`tuning` 比对应在 Lua 表内完成）；`test_stub_push` 通过 `captured_push` 转发其收到的 push；`test_stub_push` 不 `skynet.register`，避免服务名冲突。
- **bot 多局 UDP 绑定**：`udp_rt.lua` 收到 `seq < b.seq` 的 INPUT 直接丢弃，多局重开时 **不得重置 UDP 包头 `seq`/重发 HELLO 覆盖绑定**（否则被丢包）；仅重置 `est_tick`、输入环、KCP 事件校验与本局统计。`KCP_EVT_OK` 多局汇总口径：逐局校验全部通过才 `KCP_EVT_OK`（`count` 累计完成局事件总数、`last_seq` 取末局），任局失败打印 `KCP_EVT_FAIL` 且退出码 3。
- **`Predictor` 异常处理**：`SimNative.SimStep` 在非法 tuning/track 参数或原生非 0 返回时抛异常；`Advance`/重放必须 try/catch → `SimErrors++`、`Mode = Off`、返回 false/`Resync`，不得让异常冒泡到 Unity 主循环。
- **`Predictor` 累计统计跨局**：`Init` 不清 `ReplayCount/ReplayFramesTotal/SmallCorrections/HardCorrections/MaxCorrectionMeters/SimErrors`（构造时为 0；跨局保留），但清状态环/输入环/`Mode/Synced/CurTick/offsets/_pendingTuningResync`；`NetworkRunner.OnRaceStart` 不重置这些累计值。
- **`hardPerMin`/`raceSeconds` 口径**：spec §6.1 说本局统计重置、§7.2 说 `raceSeconds` 跨局累计；计划统一为 `_raceSeconds` 跨局累计（仅 `ClearRaceState`/断线/离开房间归零），`_hardCorrTimes` 60 s 滑窗，`OnRaceStart` 仅重置 1 s 窗口速率/丢包统计与显示值；验收报告需注明该口径。
- **`HandleSnapshot` 时间源**：`_netClock.OnSnapshot(tick, localNow, _udp.RttSec)` 与 Follow 交接采样 `SampleServerTime(EstimatedServerTime(localNow))` 均使用 `UdpRt` 回推后的到达时刻 `localNow`（不是主线程 now）；`_hardCorrTimes` 入队使用同一 `localNow`，`UpdateNetStats` 淘汰/`HardPerMin` 使用 `NowSec()` 同一时间轴。
- **`_lastSelfDisplayX/Z` 交接**：首帧预测/受击发生在 `UpdateRacers` 运行前时 `_lastSelfDisplayX/Z` 可能为 0；Handoff 的 0.5 m 规则会把它当大跳变置 0（直接瞬移），功能安全但首帧可能有一次无平滑；必要时用 `_track.Spawns[slot]` 初始化。
- **spec §10 缺项**：已通过 Task 1 补录 `server/service/udp_rt.lua`（VER=4）与 `server/test/test_stub_push.lua`；`TuningConfigTests.cs`/`TrackBlobTests.cs` 在总览与 spec §10 均已列。
- **`NetStatsPanel`/`Dev` 目录 `.meta`**：通过 Unity MCP 刷新/首次打开 Unity 自动生成；面板只用 IMGUI 内置资源与 Runtime API，确保 Windows 打包可用。
- **`UdpRt` 上行丢包统计**：`_seqOut` 同时包含 `SendInput` 与 `SendKcp`，`UplinkLossPct` 统计全部上行包（开启道具/事件后略高于纯注入丢包率，spec §11 已知近似，验收以纯输入场景校准）。
- **`SimNative.SimStep` 编译依赖**：Task 6 的 EditMode 测试使用 `simcore.dll`（P/Invoke）；WIN-DLL 重编应由实现方在 Task 6 验证前确认现有 DLL 可用（本计划 Task 6 未改 simcore，若环境缺少 DLL 需先执行 WIN-DLL）。
