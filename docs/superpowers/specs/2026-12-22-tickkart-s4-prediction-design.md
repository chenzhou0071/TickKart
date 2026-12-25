# TickKart S4「客户端预测与校正」规格

- 日期：2026-12-22
- 状态：待用户审阅（审阅通过后再用 writing-plans 生成 S4 实施计划；沿用 S3 约定，实施计划只写任务拆分、接口、行为约束与验证标准，不预写完整代码）
- 设计依据：`docs/superpowers/specs/2026-12-13-tickkart-server-design.md` §5.2/§5.4/§6.3、`docs/superpowers/plans/2026-12-13-tickkart-s2-s6-roadmap.md` S4 任务与「spec 展开时需敲定」、S1–S3 已验收实现（冗余输入、快照 tick、`last_input_tick`、KCP 事件、道具/受击、hotfix、sim_core 双端同源）
- 适用范围：S4（客户端 tick 时钟对齐、本地预测、服务器校正、平滑校正、网络调试面板、端到端验收），含服务端输入按 tick 消费与 `race_start` 带 tuning 的必要改动

---

## 1. 目标与范围

**目标**：客户端本地运行与服务器同源的 `sim_core`（`sim_step`，n=1）预测本机运动，输入即时生效、本机画面零感知延迟；服务器输入改为按逻辑 tick 精确消费，快照 `last_input_tick` 成为真实“本 tick 消费的输入帧号”；客户端收到快照后回滚到对应帧并重放未确认输入，误差 <0.5 m 视觉偏移平滑吸收、≥0.5 m 瞬移；受击/道具/碰撞/完赛等离散交互以服务器快照为准（受击期间不预测，跟随后恢复）；提供 F1 网络调试面板与每秒日志；在 NetSimulator 注入 100 ms 延迟 / 3% 丢包下各跑 10 分钟，校正位移 >0.5 m 次数/分钟 <5。

**不在 S4**：预测其他车/道具命中/车车碰撞/道具拾取与使用（离散交互不预测，等服务端事件或快照）；输入重发以外的回滚重算服务端；快照回放（S5）；正式美术/UI/音频（S6）；多赛道（S6-7）；移动端/Android 专项适配（协议与脚本保持通用，验收以 Windows 桌面客户端为准）。

### 1.1 已敲定决策（用户确认 + 本 spec 定稿）

| 决策点 | 结论 |
|---|---|
| 输入对齐 | **允许小改服务端**：`room.lua` 增加每槽 64 帧输入环，`on_inputs` 保存冗余包全部帧，每 tick 消费 `tag == 当前 tick` 的输入；缺失沿用上一帧内容并把 `tick` 记为当前 tick（重复补齐）；`last_input_tick` 对活跃车恒等于快照 tick |
| tick 对齐方式 | **本地预测超前 lead 帧**：本地预测帧号 = 预计服务器当前 tick + lead；输入 tag = 预测帧号；快照到达后与本地历史**同号帧**比较并重放至当前预测帧 |
| tuning 来源 | **`race_start` 带 tuning**（正常开赛的 TCP JSON 加 `tuning` 27 字段对象）；观战（含赛中重连/完赛观战，均 `spectator=true`）的 `race_start` 不带；非观战 `race_start` 只来自 `maybe_start` 正常开赛，必带 tuning；客户端缺字段/非法回退内置默认表；比赛中 hotfix `tuning_update` 时 room 广播 `{type:"tuning_update", tuning=...}`，客户端替换 tuning 并从下一帧快照 Resync |
| 预测边界 | **离散交互不预测，以快照为准**：预测只算本机 n=1 的连续运动（加速/转向/漂移/撞墙边界）；拾取/使用道具、被导弹/香蕉命中、车车碰撞、过圈/完赛全部以快照/事件为准 |
| 受击处理 | 快照 `Flags & 0x70`（0x10 失控 / 0x20 减速 / 0x40 晕眩）→ 停止模拟进入 **Follow**：输入继续按 tick 采样/发送（`AdvanceIdle`），本机显示改从快照按“服务器当前时刻”（delay 0）采样，进入瞬间视觉偏移按 `HitSmoothTau=0.15 s` 滑回；标志清零后该帧快照 Resync 基线并用 Follow 期间记录的输入重放到当前预测帧，按 0.5 m 规则接回预测 |
| 完赛/观战 | 收到 finish 消息（`_selfFinished=true`）或快照 `Flags & 0x08`（完赛隐藏）→ 本局停止预测，走既有完赛/滑行流程（Predictor 在下一次本机快照带 0x08 时置 `Mode = Off`）；观战（`spectator=true`）不启用预测器，完全保持 S3 渲染路径 |
| 代码结构 | **方案 A**：新增独立 `NetClock`（时钟/RTT/lead）与 `Predictor`（状态/输入环、回滚重放、视觉偏移），`NetworkRunner` 只做接线；其他车与观战仍走 `SnapshotBuffer` 100 ms 插值 |
| 校正算法 | **方案 A**：回滚重放到快照同号帧 + 重放未确认输入；`|e| = |新状态位置 − 旧状态位置|`；`|e| < CorrectionEpsilon(0.001 m)` 视为无误差；`0.001 m ≤ |e| < 0.5 m` 累加视觉偏移（`SmoothTau=0.08 s` 指数衰减，画面不跳）；`|e| ≥ 0.5 m` 清零偏移瞬移；`Resync` 只在历史缺失/服务端超前/换 tuning/首帧/受击退出时使用 |
| 预测状态存储 | 只预测本机：72 B `KartState` × 64 帧状态环（零 GC）+ 4 B 量化输入 × 64 帧输入环 + live 72 B 状态；**不存两套全量快照、不重复序列化** |
| 输入量化 | 预测与服务端使用完全相同的量化值：`steer = clamp(i8/127, -1, 1)`、`throttle = u8/255`、`brake = u8/255`、`buttons = u8`；客户端只传量化后的 4 字节给 Predictor |
| lead 公式 | `lead = clamp(floor(0.5 × RTT / TickDt + 1e-6) + 2, 2, 8)`；上升立即生效、下降需持续 1 s（防抖）。最低 2 帧（RTT < 66.7 ms 时恒为 2），+2 余量用于覆盖非对称/抖动延迟与 RTT 估计偏差 |
| 协议版本 | `TC_VERSION 3 → 4`（三端同步：`protocol.h`/`Protocol.cs`/bot/smoke/测试断言）；快照与输入**字节格式不变**，变化的是输入 tick 语义（旧端连新服会全部走“重复上一帧”，车不动） |
| 首帧同步 | `race_start` 后不立即预测，收到首帧快照后 `Resync` 建立基线并从该 tick 追赶至 `TargetPredTick`（每渲染帧最多 4 tick） |
| 调试面板 | 新增 `NetStatsPanel`（IMGUI，`OnGUI`），F1 开关，默认隐藏；`NetStatsModel` 纯数据；同时扩展每秒日志与 `[TK_DONE]` 汇总供验收取数 |
| 验收场景 | NetSimulator 100 ms 延迟 与 3% 丢包**各跑 10 分钟**（可选加跑叠加场景作参考）；陪跑 bot 增加 `--rounds N`（0=持续多局）跨局 auto-ready；客户端 `--tk-auto 1 --tk-ready 1 --tk-autopilot 1 --tk-seconds 600 --tk-log <日志路径>` 自动续局 |
| 调试分工 | 沿用 S3：本地编译/单测/EditMode 由实现方执行；skynet Lua 测试、bot/dod 脚本联调、Unity 实机与 10 分钟验收由用户执行（实现方给步骤卡并分析日志）；用户另行授权时再代跑 |

### 1.2 全局约束（沿用设计文档 + S2/S3）

- 固定 tick 30 Hz、`TickDt = 1/30 s`；快照 30 Hz 全量；坐标系 Y-up 左手系、米、弧度；`forward = (sin yaw, cos yaw)`。
- 服务器权威：位置/速度/碰撞/进度/名次/道具/受击仍由服务端计算；客户端预测只影响本机表现与输入 tag，不改变发送的输入内容与服务端规则。
- `sim_core` 双端同源：客户端预测只通过 `SimNative.SimStep` 调 `simcore.dll` 的 `sim_step`（n=1，单线程、同浮点顺序、同 `TickDt`），不改 `simcore` 物理逻辑。
- 所有二进制结构小端、`pack(1)`；C++/Lua/C# 三端字节一致；协议版本号三端一致。
- 文档/脚本/日志禁止写入真实公网 IP、SSH 凭据、主机名、本机用户名/内网 IP（用占位符）；不写死本机绝对路径。
- 提交规范 `feat/fix/test/docs/chore:`；不自动 commit/push，等用户明确指令；未得到用户逐任务确认前不自动连续推进后续任务。
- Windows PowerShell 5.1 用 `;` 分隔；WSL 命令 `wsl -d Ubuntu -- bash -lc "..."`；仓库 Windows 路径 `e:\pro\TickKart`（WSL `/mnt/e/pro/TickKart`）。

---

## 2. 协议与语义（v4）

### 2.1 版本

- `simcore/include/simcore/protocol.h`：`TC_VERSION 3 → 4`；包头 16 B 结构不变；快照/输入/事件字节布局不变。
- `TickKart/Assets/Scripts/Net/Protocol.cs`：`Version = 4`。
- 同步更新：`simcore/tests/test_protocol.cpp`（`ASSERT_EQ(3, TC_VERSION)` → 4）、`TickKart/Assets/Tests/EditMode/ProtocolGoldenTests.cs` 版本断言与黄金样本、`server/test/test_race.lua`/`test_core.lua` 若含版本断言、`tools/bot` 与 `tools/smoke/dod_s2.py`/`dod_s3.py` 包头版本。

### 2.2 输入 tick 语义

- 每帧输入 8 B：`<I4bBBB>`（u32 tick, i8 steer, u8 throttle, u8 brake, u8 buttons），字节格式不变。
- `tick` 字段语义从“客户端本地标记”变为**调度键**：等于客户端预计服务器将消费该帧的服务器逻辑 tick 号（= 客户端预测帧号 = 预计服务器当前 tick + lead）。
- 上行包仍为 `u8 count + count × 8 B`，客户端固定发送最近 5 帧（降序连续 tick，最后一帧最新），`count = min(5, 已采样帧数)`。
- 服务器仅接受 `已消费tick < tk ≤ 已消费tick + 64` 的帧；其余丢弃。

### 2.3 快照 `last_input_tick`

- 语义确定为“该车本 tick 实际消费的输入帧号”。活跃车（见 §3.2）每 tick 写入 `last_input_tick = 当前 tick`（缺失时是重复补齐的帧号），客户端以它作为回滚锚点。
- 快照 31 B 布局、`last_input_tick` 偏移不变。

### 2.4 `race_start` 与 `tuning_update`（TCP JSON）

- 正常开赛（`room.lua` `maybe_start` 倒计时结束的分支）每人一条：

```json
{
  "type": "race_start",
  "track": "track01",
  "slot": 0,
  "timeout_s": 240,
  "tuning": {
    "MAX_SPEED": 30, "ACCEL": 12, "BRAKE": 20, "DRAG": 1.5,
    "REVERSE_MAX_SPEED": 6, "REVERSE_ACCEL": 6, "OVERSPEED_DECEL": 12,
    "TURN_RATE": 2.3, "GRIP_MIN": 0.4, "DRIFT_CHARGE_TIME": 1.2,
    "DRIFT_MIN_SPEED": 5, "DRIFT_MIN_STEER": 0.2,
    "DRIFT_DECEL_START": 5, "DRIFT_DECEL_END": 10, "DRIFT_TURN_GAIN": 1.2,
    "BOOST_TIME": 1.5, "BOOST_MAX_SPEED_FACTOR": 1.3, "BOOST_ACCEL": 15,
    "WALL_LOSS": 0.75, "WALL_COOLDOWN": 0.25, "CAR_RADIUS": 1.2, "CAR_LOSS": 0.85,
    "TURN_SPEED_FACTOR": 0.7333333, "DRIFT_SLIP_MAX": 0.7,
    "DRIFT_SLIP_BUILD": 6, "DRIFT_SLIP_RECOVER": 18, "DRIFT_COUNTER_GAIN": 0.4
  }
}
```

- `tuning` = 当时生效的 `current_tuning`（27 个字段全量、键名与 `TUNING_FIELDS` 一致）。`room.lua` 三处 `race_start` 中只有 `maybe_start` 的正常开赛带 `tuning`；观战（含赛中重连、完赛选观战，均 `spectator=true`）**不带** `tuning`。
- 比赛中 hotfix 推 `tuning_update` 到 room 时，room 更新 `current_tuning`/`tuning_blob` 后向房内所有成员推送 `{ "type": "tuning_update", "tuning": { ...27 字段... } }`（复用现有 `broadcast`/`agent push` 的 JSON 通道；非比赛期同样广播，客户端无预测器时忽略）。房间没有成员时忽略。

---

## 3. 服务端：输入按 tick 消费（S4-3 依赖）

### 3.1 输入环数据结构（`server/service/room.lua`）

- 每槽位（1..n）：

  - `input_buf[s]`：容量 64 的槽数组，索引 `tk % 64`，每槽 `{ tick, steer, throttle, brake, buttons, valid }`（存原始量化值：i8 steer、u8 throttle/brake/buttons）
  - `slot_consumed[s]`：最近已消费 tick（初始 0；`clear_race_data`/清槽复位为 0）
  - `slot_dup[s]`：累计“缺失重复补齐”次数（初始 0）
  - `slot_buffered[s]`：当前环中有效帧数（初始 0，用于诊断/测试）
  - `slot_input[s]`：现有单份生效输入 `{ steer, throttle, brake, buttons, tick }`（steer/throttle/brake 为转换后的 0..1/-1..1 浮点）

### 3.2 `on_inputs(pid, body)`

1. 保留现有守卫：非本局参赛者/离线/观战/已离场/已完赛直接返回。
2. `count = body[1]`；要求 `1 ≤ count ≤ 8` 且 `#body ≥ 1 + count*8`，否则整包忽略（`count > 8` 丢弃，防滥用）。
3. 逐帧解 `<I4bBBB>`：
   - `tk ≤ slot_consumed[s]` 或 `tk > slot_consumed[s] + 64`：丢弃（迟到/过远未来）；
   - `idx = tk % 64`；若槽内已有 `valid` 且 `buf.tick > tk`：丢弃（旧帧不覆盖新帧）；
   - 否则写入/覆盖槽（`tick == tk` 重复到达以最新到达内容为准），必要时 `slot_buffered++`。

### 3.3 `tick()` 消费

- 本 tick 编号 `T = tick_count + 1`（即现有 `ev_tick`），在道具阶段与 `sim_step` 之前执行。
- 对 `active_mask` 内每个槽位 `i`（未 `abandoned` 且未 `finished`）：
  - `idx = T % 64`；若 `input_buf[s][idx].valid` 且 `.tick == T`：
    - `slot_input[s] = { steer = clamp(steer/127, -1, 1), throttle = throttle/255, brake = brake/255, buttons = buttons, tick = T }`；
  - 否则（缺失/迟到）：
    - 保留 `slot_input[s]` 原有 steer/throttle/brake/buttons，仅置 `tick = T`；
    - `slot_dup[s] += 1`；
  - `slot_consumed[s] = T`。
- 非活跃槽（finished/abandoned/观战/离线/离场）：不消费、不改 `slot_input`（沿用现有零输入/滑行逻辑）。
- 现有 `for i = 1, n do karts[i].last_input_tick = slot_input[i].tick end` 保持不变：活跃车自然得到 `last_input_tick = T`；非活跃车保持冻结值（`on_offline`/`on_leave` 清槽后为 0）。
- `coasting` 分支（全员完赛滑行）不消费输入、不改输入环；`eff_inputs` 仍为 `coast_input()`。
- 道具按钮边沿检测继续使用 `eff_inputs`（消费后的输入），逻辑不变。

### 3.4 复位与诊断

- `clear_race_data()` 复位：`input_buf, slot_consumed, slot_dup, slot_buffered = {}, {}, {}, {}`。
- `maybe_start` 开赛初始化每人槽位时：清该槽 `input_buf`、`slot_consumed = 0`、`slot_dup = 0`、`slot_buffered = 0`，`slot_input` 仍初始化为全零 `tick = 0`。
- `on_offline`、`on_leave` 清槽时同步清该槽输入环与计数。
- 新增 room 命令 `input_stats`（供测试/诊断）：返回 `{ slots = { { slot = i-1, consumed = slot_consumed[i], dup = slot_dup[i], buffered = slot_buffered[i] } ... } }`（按 1..n 顺序）。
- 不新增每 tick 服务端日志（保持性能）。

### 3.5 时序说明

```
客户端预计服务器 tick = E
  │ 采样输入 I（本地立即用于预测 tick P = E + lead）
  │ 上行 5 帧冗余 tag = P-4..P
  ▼（单向延迟 ≤ lead × TickDt = 66~266 ms）
服务器 tick = P：on_inputs 早已写入 input_buf[P % 64]，tick() 消费 tag=P → sim_step → 快照 tick=P（last_input_tick=P）
  ▼（下行延迟 k 帧）
客户端收到快照 S：本地历史中同号帧 S 的可观测字段与快照比对 → 回滚重放 S+1..当前预测帧
```

---

## 4. 客户端时钟与推进（S4-1）

### 4.1 `NetClock`（新增 `TickKart/Assets/Scripts/Net/NetClock.cs`，纯 C# 类）

常量：`TickDt = 1/30`、`OffsetEmaAlpha = 0.1f`、`OffsetMaxJumpSec = 1.0`、`LeadMin = 2`、`LeadMax = 8`、`LeadDropHoldSec = 1.0`、`DriftWindowSec = 60`。

状态：`_hasOffset`、`_serverOffset`（localNow − serverNow，秒）、`_rttSec`、`_leadTicks`、`_pendingLowerLead` 计时、偏移采样环（每秒 1 个，60 个）。

接口：

- `void Reset()`：清空全部状态（新局/关房/断线）。
- `void OnSnapshot(uint tick, double localNow, float rttSec)`：
  - `sample = localNow − 0.5 × rttSec − tick × TickDt`；
  - 首次直接 `_serverOffset = sample`；之后若 `|sample − _serverOffset| ≤ 1.0` 则 `_serverOffset += 0.1 × (sample − _serverOffset)`；>1.0 s 本帧不吸收；
  - `_rttSec = max(0, rttSec)`；
  - lead 目标 `target = clamp(floor(0.5 × _rttSec / TickDt + 1e-6) + 2, 2, 8)`（RTT < 66.7 ms 时为最低值 2）：`target > _leadTicks` 立即提升；`target < _leadTicks` 时仅当连续保持低于当前 lead 达 1.0 s 才降到 target。
- 输出：
  - `bool Synced => _hasOffset`
  - `double OffsetSec`
  - `double EstimatedServerTime(double now) => now − _serverOffset`
  - `uint EstimatedServerTick(double now)`：`floor(EstimatedServerTime(now) / TickDt)`，下限 0
  - `int LeadTicks`
  - `uint TargetPredTick(double now) => EstimatedServerTick(now) + (uint)_leadTicks`
  - `float RttSec`
  - `float DriftTicksPerMin`：最近 60 s 内 `（当前 _serverOffset − 60 s 前 _serverOffset）/ TickDt`；样本不足 60 s 时按 `(offset_now − offset_oldest) / TickDt × 60 / 已运行秒数` 折算；无样本返回 0。
- 到达时刻 `localNow` 使用 UdpRt 对积压快照回推后的 `arrival`（`PendingSnapshot` 路径已经回推），不是主线程 now。

### 4.2 预测推进规则（`NetworkRunner`）

- 每渲染帧（`_raceActive` 且预测器启用且 `_netClock.Synced` 且 `!_predAbandoned`）：
  - `target = _netClock.TargetPredTick(now)`；`lag = (long)target − (long)_predictor.CurTick`；
  - `lag > 16`（异常积压/卡死）：本帧不推进，置 `_predAbandoned = true`，暂停预测直到下一帧本机快照触发 `Resync`（`Resync` 清除该标志）；期间不采样、不发预测输入包；
  - `0 < lag ≤ 16`：最多推进 `MaxCatchUp = 4` 步：每步采样一次当前输入（LocalInput / autopilot）→ 量化 4 字节 → 写 5 帧发送环 → 若 `Mode == Predict` 调 `Predictor.Advance`，若 `Mode == Follow` 调 `Predictor.AdvanceIdle` → 发送冗余输入包（`UdpRt.SendInput`，tag = 预测帧号）→ `steps++`；本帧未追平则下一帧继续；
  - `lag ≤ 0`：不推进、不采样、不发包（同一预测帧不重复发包）。
- 未同步 / 预测器停用（观战、完赛、`Mode == Off`）：保留现有 30 Hz keepalive 零输入发包路径（本地自增 tick、零输入），只维持 UDP 绑定与存活；未同步阶段的活跃车由服务端按零输入/缺失重复补齐消费，首帧快照 `Resync` 后真实输入以预测帧号写入并覆盖同 tick 槽；观战/完赛/离场后服务端按规则忽略或不消费该槽；此路径不写 Predictor/统计。
- `race_start`（正常开赛非观战）时 `_netClock.Reset()`、`_histCount = 0`、`_inputTick = 0`；`race_start` 之后、首帧快照之前的输入只走 keepalive 零输入（不预测）。
- 首帧快照到达：`_predictor.Resync(selfKart, tick)` → `CurTick = tick`；随后按上面规则追赶至 `target`（每步用当帧采样的最新输入，最多 4 步/帧）。
- 观战（含赛中重连/完赛观战 `spectator=true`）：不启用预测器、不做 NetClock 展示同步，沿用原 100 ms 采样渲染与零输入发包。

---

## 5. `Predictor`（S4-2/S4-3/S4-4）

新增 `TickKart/Assets/Scripts/Sim/Predictor.cs`，纯 C# 类（无 MonoBehaviour、可 EditMode 测试），内部 P/Invoke 仅经 `SimNative.SimStep`。

### 5.1 常量与数据

- `Capacity = 64`（2.13 s @30 Hz）、`SmoothThreshold = 0.5f`、`CorrectionEpsilon = 0.001f`、`SmoothTau = 0.08f`、`HitSmoothTau = 0.15f`。
- 固定数组（构造时分配、运行期零分配）：
  - `_state[72]`：live 72 B KartState（sim 原地读写）
  - `_stateRing[64 × 72]` + `_stateTick[64]` + `_stateValid[64]`：预测 tick T 步进后的完整状态
  - `_inputRing[64 × 4]`（i8 steer, u8 throttle, u8 brake, u8 buttons）+ `_inputTick[64]` + `_inputValid[64]`：预测/跟随期间每 tick 记录（Follow 模式也记录；输入环只在 `Init` 清空，`Resync` 保留供 Follow 退出重放）
  - `_scratchInput[13]`：KartInput 布局 `<fffB>`（steer/throttle/brake f32 + buttons u8）
  - `_trackBlob`、`_tuningBlob`（外部传入引用）、`_spawn`（x,z,yaw,s）、`_trackLength`、`_slot`
- 公开状态：`Mode { Off, Predict, Follow }`、`bool Synced`、`uint CurTick`、`int Slot`。
- 公开输出（渲染/HUD 读取，每次 Advance/AdvanceIdle/Resync/OnSnapshotSelf 后刷新）：`float X, Y, Z, Yaw, Speed`、`byte DriftState`、`byte Flags`（`_state.flags`：bit0 漂移键 / bit1 Boost / bit2 倒车 / bit3 完赛隐藏；预测态无受击位）、`byte DriftCharge`（0..255 量化，按服务端 `charge_byte` 同公式：`drift_state == 2` 为 0，否则 `r = clamp(drift_charge/65535 + (drift_state == 1 ? drift_t/charge_time : 0), 0, 1)` 后 `floor(r × 255 + 0.5)`）、`float ChargeRatio`（上述未量化的 r，clamp 0..1）、`float VisOffX, VisOffZ`、`float FollowOffX, FollowOffZ`（Follow 模式过渡偏移）。
- 方法与统计：
  - `void TickVisualOffset(float dt)`：`VisOff *= exp(-dt/SmoothTau)`、`FollowOff *= exp(-dt/HitSmoothTau)`，长度 <0.01 m 归零（`NetworkRunner` 每渲染帧调用一次）。
  - `void OnEnterFollowHandoff(float oldDisplayX, float oldDisplayZ, float newDisplayX, float newDisplayZ)`：`offset = old − new`；`|offset| < 0.5 m` → `FollowOff = offset`，否则 0；`VisOff = 0`。
  - `void OnExitFollowHandoff(float oldDisplayX, float oldDisplayZ)`：`offset = oldDisplay − 当前状态位置`；`|offset| < 0.5 m` → `VisOff = offset`，否则 0；`FollowOff = 0`。
  - 统计：`long ReplayCount`（每次成功回滚重放 +1，含 `|e| < CorrectionEpsilon`）、`long ReplayFramesTotal`、`int LastReplayFrames`、`long SmallCorrections`（`CorrectionEpsilon ≤ |e| < 0.5 m`）、`long HardCorrections`（`|e| ≥ 0.5 m`）、`float LastCorrectionMeters`、`float MaxCorrectionMeters`、`long SimErrors`。

### 5.2 初始基线 / 重建基线（`Init` / `Resync`）

- `Init(trackBlob, tuningBlob, spawn, trackLength, slot)`：保存赛道/tuning/出生点；`Mode = Off`、`Synced = false`、`CurTick = 0`；清空 `_stateValid` 与 `_inputValid`（全量清零）；`_pendingTuningResync = false`。
- `Resync(Protocol.KartState snap, uint snapTick)`：
  1. 以 `make_karts` 同款默认值生成模板：`id = slot`、`x/z/yaw = spawn`、`y = 0`、`speed = 0`、`s = spawn.s / trackLength`（若已有上一份本地状态则沿用其 `s` 与 `next_cp`）、`next_cp = 1`、`rank = slot + 1`、`drift_state = 0`、`flags = 0`、`seg = 0xFFFF`、`drift_charge = 0`、`slip = 0`、`drift_dir = 0`、`item = 0`、`spin_t = 0`、`spin_rate = 0`、`slow_t = 0`、`slow_factor = 1`、`drift_t = 0`、`boost_t = 0`、`wall_cd = 0`、`laps_done = 0`、`last_input_tick = 0`；
  2. 覆盖快照可观测字段（见 §5.3 覆盖表，按“基线重建”分支处理）；
  3. 清空状态环有效位（`_stateValid` 清零）；**不清输入环**（输入环条目以 tick 标签判定，仅供 Follow 退出重放使用，只有新局 `Init` 才清空）；把该状态存入 `snapTick` 槽；`CurTick = snapTick`；`_state = 新基线`；`VisOffX/Z = 0`、`FollowOffX/Z = 0`；`_pendingTuningResync = false`；刷新公开输出；
  4. `Synced = true`；若 `snap.Flags & 0x08` → `Mode = Off`；否则若 `snap.Flags & 0x70` → `Mode = Follow`；否则 `Mode = Predict`。
- `SetTuning(byte[] tuningBlob)`：替换引用并置 `_pendingTuningResync = true`；下一次 `OnSnapshotSelf` 先执行 `Resync` 再返回。
- `MarkOff()`：`Mode = Off`（raceOver/断线/完赛停预测）。

### 5.3 快照可观测字段覆盖表（对账与基线共用）

| 字段 | 来源 / 规则 |
|---|---|
| x, y, z, yaw, speed | 快照原值（y 恒 0） |
| last_input_tick | 快照 `LastInputTick` |
| laps_done, rank, item, drift_state | 快照原值 |
| flags | 只保留快照 bit3（0x08 隐藏）：写入本地状态 `flags = snap.Flags & 0x08`；bit0（漂移键）/bit1（Boost）/bit2（倒车）/bit4-6（受击）由 `sim_step` 每步按本地输入与状态重算 |
| drift_state / drift_charge / drift_t | `drift_state` 取快照原值。`drift_state == 0`：`drift_charge = round(snap.DriftCharge / 255 × 65535)`、`drift_t = 0`。`drift_state == 2`（Boost，服务端 `charge_byte` 恒 0 且进入 Boost 时已清槽）：`drift_charge = 0`、`drift_t = 0`。`drift_state == 1`：回滚路径且回滚点本地 `drift_state == 1` → `storedFrac = clamp(snap.DriftCharge/255 − local.drift_t / charge_time, 0, 1)`、`drift_charge = round(storedFrac × 65535)`、保留本地 `drift_t`/`slip`/`drift_dir`；基线重建或本地状态不一致 → `drift_t = clamp(snap.DriftCharge/255, 0, 1) × charge_time`、`drift_charge = 0`、`slip = 0`、`drift_dir = 0` |
| boost_t, wall_cd, slip, drift_dir | 回滚路径且回滚点本地 `drift_state` 与快照一致：保留回滚点本地值；否则全部置 0，但快照 `drift_state == 2`（Boost）时 `boost_t = BOOST_TIME`（快照不含剩余时长，取满值近似，后续快照纠偏；`wall_cd/slip/drift_dir = 0`） |
| s, next_cp, seg | 不从快照取：回滚/基线保留本地上一份值（无则默认 spawn 值 / 1）；`Resync` 时 `seg = 0xFFFF` |
| spin_t, spin_rate, slow_t, slow_factor | 基线/正常对账路径不使用（快照带受击位时进 Follow，不走覆盖）；非受击快照按 0 / 0 / 0 / 1 写入 |

- 从 `_tuningBlob` 读取：`charge_time` 字段序号 9（0 基，字节偏移 36）、`BOOST_TIME` 字段序号 15（字节偏移 60）。

### 5.4 推进

- `bool Advance(PackedInput q)`（`Mode == Predict`）：
  - `uint T = CurTick + 1`（uint 回绕自然处理，历史按 `T % 64`）；
  - 记录输入 `q` 到输入环 `T`；
  - 写 13 B KartInput：`steer = clamp(q.steer / 127f, -1, 1)`、`throttle = q.throttle / 255f`、`brake = q.brake / 255f`、`buttons = q.buttons`（与服务端 `on_inputs` 浮点转换一致，Lua 双精度转 f32 后与 C# float 一致）；
  - 写 `_state.last_input_tick = T`（KartState 布局 `<BfffffI4…>`，偏移 21，u32 LE）；
  - `SimNative.SimStep(_state, _scratchInput, 1, _trackBlob, _tuningBlob)`；返回非 0：`SimErrors++`，`Mode = Off`，返回 false；
  - 保存 `_state` 到状态环 `T`；`CurTick = T`；刷新公开输出字段。
- `bool AdvanceIdle(PackedInput q)`（`Mode == Follow`）：只记录输入环 `T`、`CurTick = T`，不模拟不写状态环。
- 输入环写入规则与状态环一致：`slot = T % 64`，覆盖旧槽（旧 tick 视为过期）。

### 5.5 快照对账 `OnSnapshotSelf(snap, snapTick)`（`Mode == Predict` / `Follow`）

返回枚举：`SnapshotResult { Ignored, None, SmallCorrection, HardCorrection, EnterFollow, ExitFollow, Finished, Resync }`。`Mode == Off` 返回 `Ignored`。

判定顺序：

1. `_pendingTuningResync` → `Resync(snap, snapTick)`（内部清标志），返回 `Resync`。
2. `snap.Flags & 0x08`（完赛隐藏）→ `Mode = Off`，返回 `Finished`。
3. `snap.Flags & 0x70`（受击）：
   - `Mode == Follow`：返回 `None`（不做事）。
   - `Mode == Predict`：`Mode = Follow`、`VisOffX/Z = 0`、`FollowOffX/Z = 0`，返回 `EnterFollow`；`NetworkRunner` 随即按 §5.6 调 `OnEnterFollowHandoff` 设置交接偏移。
4. 非受击快照：
   - `Mode == Follow`（受击结束恢复）：
     - 记 `oldCurTick = CurTick`；`Resync(snap, snapTick)` 重建基线（清状态环、**保留输入环**；`CurTick = snapTick`、`Mode = Predict`）；
     - 从输入环重放 `T = snapTick+1 .. oldCurTick`：每步取 `T` 的量化输入；若某 tick 输入缺失，重放到最后一个连续可用的 tick 即停（`snapTick ≥ oldCurTick` 时无需重放）；
     - 新 `CurTick` = 重放到的 tick；刷新公开输出；返回 `ExitFollow`；`NetworkRunner` 随即按 §5.6 调 `OnExitFollowHandoff(旧显示X, 旧显示Z)`（Predictor 用当前状态位置换算 `VisOff`、清 `FollowOff`）。
   - `Mode == Predict`：
     - 若 `snapTick > CurTick`（无符号比较，或 `CurTick − snapTick ≥ 64`）或 `_stateValid[snapTick % 64]` 为假或 `_stateTick[snapTick % 64] != snapTick`：`Resync`，返回 `Resync`；
     - 令 `L = snap.LastInputTick`：要求 `L == snapTick`，否则 `Resync` 并返回 `Resync`；
     - 记 `oldPos` = 覆盖前 live `_state`（旧当前 `CurTick` 帧）的 (x, z)；保存回滚点本地状态 `localR`（用于 §5.3 隐藏字段一致性判断）；
     - **回滚点覆盖**：把快照可观测字段按 §5.3 覆盖到 `localR` 生成 `stateR`，写入状态环 `snapTick` 槽，live `_state = stateR`；
     - **重放前校验**：若 `snapTick < CurTick`，先确认 `snapTick+1 .. CurTick` 区间内输入环全部有效（缺失 → `Resync` 并返回 `Resync`）；
     - **重放**：对 `T = snapTick+1 .. CurTick` 依次取输入环量化输入 → 写 `last_input_tick = T` → `SimStep`（返回非 0 → `SimErrors++`、`Mode = Off`、返回 `Resync`）→ 覆盖状态环 `T`；重放结束 live `_state` 为新的当前状态（`CurTick` 不变）；
     - **误差与平滑**：`newPos` = 重放后 live `_state` 的 (x, z)；`e = newPos − oldPos`，`|e|` 为校正位移；
       - `LastReplayFrames = CurTick − snapTick`；`ReplayCount++`；`ReplayFramesTotal += LastReplayFrames`；`LastCorrectionMeters = |e|`；`MaxCorrectionMeters = max(MaxCorrectionMeters, |e|)`；
       - `|e| < CorrectionEpsilon(0.001 m)`：不调整 `VisOff`，不加 Small 计数，返回 `None`；
       - `CorrectionEpsilon ≤ |e| < 0.5 m`：`VisOffX/Z = VisOffX/Z − e`（保持当前显示坐标不跳：旧显示 = oldPos + 旧VisOff；新显示 = newPos + (旧VisOff − e) = 旧显示），`SmallCorrections++`，返回 `SmallCorrection`；
       - `|e| ≥ 0.5 m`：`VisOffX/Z = 0`（直接显示 newPos，瞬移），`HardCorrections++`，返回 `HardCorrection`；
     - 刷新公开输出（X/Y/Z/Yaw/Speed/DriftState/Flags/DriftCharge/ChargeRatio）；重放后如已完赛标志出现不处理（等后续快照/事件）。
- `NetworkRunner` 每渲染帧调用一次 `Predictor.TickVisualOffset(Time.deltaTime)`：`VisOff` 按 `exp(-dt/SmoothTau)` 衰减、`FollowOff` 按 `exp(-dt/HitSmoothTau)` 衰减；幅度 <0.01 m 归零。

### 5.6 显示坐标约定

- `Mode == Predict`：显示坐标 `(X + VisOffX, 0, Z + VisOffZ)`；yaw 直接取预测 yaw 不加偏移。
- `Mode == Follow`：显示坐标 = `SnapshotBuffer.SampleServerTime(EstimatedServerTime(now))` 的本机采样坐标 + `(FollowOffX, FollowOffZ)`，yaw/drift_state/flags 等取该采样；该采样点由 `NetworkRunner` 用单独采样缓冲提供（不覆盖其他车共用的 `_sampled`），采不到本机时保持上一帧显示坐标；Predictor 只存 `FollowOff` 并衰减。
- `NetworkRunner` 每渲染帧记录本机实际显示坐标 `_lastSelfDisplayX/Z`，并用于两种一次性交接：
  - 进入 Follow（`EnterFollow`）：新显示 = `SampleServerTime(EstimatedServerTime(localNow))` 的本机坐标 → `OnEnterFollowHandoff(_lastSelfDisplayX/Z, 新显示)`（`offset = 旧显示 − 新显示`，`|offset| < 0.5 m` 取作 `FollowOff`，否则 0；清 `VisOff`）。
  - 退出 Follow（`ExitFollow`）：旧显示 = `_lastSelfDisplayX/Z` → `OnExitFollowHandoff(旧显示)`（`offset = 旧显示 − 预测器当前状态位置`，`|offset| < 0.5 m` 取作 `VisOff`，否则 0；清 `FollowOff`）。
- 交接偏移与普通 `VisOff` 一样按 §5.5 衰减；`|offset| ≥ 0.5 m` 直接瞬移到新显示位置。

### 5.7 tuning 与赛道 blob 构造

- `TrackData.BuildBlob()`（`TickKart/Assets/Scripts/Game/TrackData.cs` 新增）：按 `server/service/rules/track.lua` 格式生成 TKT1 blob：`<I4I2I2I4I4ff>`（magic `0x31544B54`, version 1, 0, `#points`, `8`, `length`, `road_width`）+ 每点 `<fff>`（x, z, s）。点顺序与 JSON 一致。
- 新增 `TickKart/Assets/Scripts/Sim/TuningConfig.cs`：
  - 字段名数组 27 项，顺序与 `race.lua TUNING_FIELDS` / `sim.h Tuning` 完全一致；
  - `Default` 27 个默认值（与 `server/service/rules/tuning.lua` 同值，见 §2.4 JSON 示例）；
  - `TryBuildBlob(Dictionary<string, object> tuningJson, out byte[] blob, out string error)`：对 27 个字段逐个取有限数字（JSON double），校验：`DRIFT_MIN_STEER ≥ 0`，其余 `> 0`，`DRIFT_DECEL_END ≥ DRIFT_DECEL_START`；任一缺失/非法 → 返回 false（调用方回退 `Default` 并打日志 `[TK] tuning invalid fallback`）；
  - `DefaultBlob()`：27 个 f32 小端（108 B），与 `race.pack_tuning(默认表)` 逐字节一致；
  - `BuildBlob(tuningJson)` 成功后的字节与 `race.pack_tuning` 相同顺序/类型。
- `MiniJson.AsObject(msg["tuning"])` 解析（沿用现有 MiniJson）。

---

## 6. 客户端接线（`NetworkRunner` / 渲染 / HUD / 小地图 / autopilot）

### 6.1 消息处理

- `race_start`（`OnRaceStartMsg` 取 `msg["tuning"]` 传入 `OnRaceStart`）：
  - 正常开赛（`!spectator`）：`msg["tuning"]` → `TuningConfig.TryBuildBlob`；失败/缺失用 `TuningConfig.DefaultBlob()` 并 `Log("[TK] tuning invalid fallback")`；保存 `_tuningBlob`；
  - 预测启用条件：`!spectator && slot >= 0 && _track != null`；启用则：`_netClock.Reset()`；`_predictorEnabled = true`；`_predictor.Init(_track.BuildBlob()（按 TrackData 实例缓存一次）, _tuningBlob, _track.Spawns[slot], _track.Length, slot)`；`_predAbandoned = false`；本局统计（`_raceSeconds` 基准、`_hardCorrTimes` 队列、1 s 速率窗口等）重置，累计计数（Replay/Small/Hard/ReplayFrames/MaxCorr）跨局保留；
  - `spectator=true` 或 `_track == null`：`_predictorEnabled = false`，`_predictor.MarkOff()`；赛中已 `_raceActive` 收到 mid-race `race_start`（完赛选观战等）置 `_spectating=true` 时同样 `_predictor.MarkOff()`。
- 新增 TCP case `"tuning_update"`：解析 `msg["tuning"]` → `TryBuildBlob`：成功且 `_predictorEnabled && !_spectating` → `_tuningBlob = blob`、`_predictor.SetTuning(blob)`（置 pending，下一帧本机快照 Resync）、`Log("[TK] tuning_update applied fields=27")`；解析失败 `Log("[TK] tuning_update invalid ignored")`；未启用预测器时忽略。
- `ClearRaceState` / `race_end` 后回 Ready / 断线：`_netClock.Reset()`、`_predictor.MarkOff()`、`_predictorEnabled=false`、`_predAbandoned=false`、`_histCount=0`。

### 6.2 输入与推进（替换 `UpdateInput` 主体）

- `UpdateInput(now)` 改为每帧调用（预测路径不再用 `_nextInputAt` 30 Hz 定时器）：
  1. 保留 `!_udp.IsOpen` 返回与首帧快照前 HELLO 重试逻辑；
  2. 若 `!_predictorEnabled || _spectating || _raceOver || _selfFinished || _predictor.Mode == Off`：走 keepalive 路径（沿用原 30 Hz 定时器与发送环：`_input.Reset()` 零输入、`_inputTick++` 本地自增、写 `_hist*` 环后 `SendRedundantInput`；观战/完赛/离场服务端按规则忽略或不消费该槽；`_nextInputAt` 仅此路径使用）；
  3. 否则若 `!_netClock.Synced`：同上 keepalive 零输入路径（等待首帧快照；服务端按活跃车消费零输入/缺失补齐，首帧 `Resync` 后真实输入以预测帧号写入并覆盖同 tick 的零输入槽）；
  4. 否则若 `_predAbandoned`：本帧不推进、不采样、不发包（等下一帧本机快照 `Resync` 清标志），结尾调用一次 `_predictor.TickVisualOffset(Time.deltaTime)`；
  5. 否则按 §4.2 推进：`target = _netClock.TargetPredTick(now)`；`lag = (long)target − (long)_predictor.CurTick`；
     - `lag > 16` → `_predAbandoned = true`，本帧不推进；
     - 否则循环最多 4 步（`lag > 0` 且 `steps < 4`）：采样一次当前输入并量化：
       - 本地：`_input.Poll()` 得 `Steer/Throttle/Brake/Buttons`；
       - autopilot：按 §6.5 计算后 `_input.SetDrive(...)`，再读这四个量化字段；
       - 预测帧号 `T = _predictor.CurTick + 1`；写 5 帧发送环（`_histHead` 轮转、`_histTick = T`、`_histCount` 上限 5）；
       - `Mode == Predict` → `_predictor.Advance(q)`；`Mode == Follow` → `_predictor.AdvanceIdle(q)`（`q` = 量化 4 字节 `Steer/Throttle/Brake/Buttons`；`Advance` 返回 false 时已置 `Mode = Off`，跳出循环，下一帧走第 2 步）；
       - `SendRedundantInput(now)`（现有实现，tick 取 `_histTick`，最后一帧最新）；
     - 循环结束后调用一次 `_predictor.TickVisualOffset(Time.deltaTime)`；
     - `lag ≤ 0`：不推进、不采样、不发包（同一预测帧不重复发包）。
- `SendRedundantInput` 的 `new uint[n]` 等小数组分配保持现状（只改 tick 来源）；`UdpRt.SendInput` 不变。

### 6.3 `HandleSnapshot` 顺序

`_buf.Push(tick, karts, localNow, _udp.RttSec)` 返回 true 后按顺序：

1. `_netClock.OnSnapshot(tick, localNow, _udp.RttSec)`（仅 `_predictorEnabled && !_spectating`）；`localNow` 为 UdpRt 积压回推后的到达时刻；
2. 查本机 kart：`karts[i].Id == _slot`；若 `_predictorEnabled && !_spectating && self != null`：
   - 若 `!_predictor.Synced || _predAbandoned`：`_predictor.Resync(self, tick)`；`_predAbandoned = false`；`Log("[TK] PRED_INIT tick=...")`（随后按 §4.2 从该 tick 追赶）；
   - 否则调 `res = _predictor.OnSnapshotSelf(self, tick)`：
     - `HardCorrection`：向 `NetStatsModel` 的 `hardCorr` 时间戳队列（60 s）追加 `now`；`Log("[TK] PRED_HARD tick=... corr=...m replay=...")`；
     - `Resync`：`Log("[TK] PRED_RESYNC tick=...")`；
     - `EnterFollow`：按 §5.6 用 `_lastSelfDisplayX/Z` 与 `SampleServerTime(EstimatedServerTime(localNow))` 的本机坐标调 `_predictor.OnEnterFollowHandoff(...)`；`Log("[TK] PRED_FOLLOW enter=1 tick=...")`；
     - `ExitFollow`：按 §5.6 用 `_lastSelfDisplayX/Z` 调 `_predictor.OnExitFollowHandoff(...)`；`Log("[TK] PRED_FOLLOW exit=1 tick=...")`；
     - `Finished`：`Log("[TK] PRED_FINISH tick=...")`（预测已停，走既有完赛流程）；
     - `SmallCorrection`：只计数不逐条打日志；`None` / `Ignored`：无动作；
3. 保留现有 `_sawSnapshot/_latestTick/_latestKarts/_latestBoxMask/_latestMissiles/_latestBananas/_hasSnapshotWorld`、来袭导弹清除、`_itemVisual.ApplySnapshot` 逻辑不变。

### 6.4 渲染（`UpdateRacers` / `SyncModels`）

- 新增“本机统一视图”结构 `SelfView { bool Valid; float X,Y,Z,Yaw,Speed; byte DriftState, Flags, DriftCharge; bool FromPredict; }`，每帧 `UpdateInput` 之后、`UpdateRacers` 之前统一刷新一次（渲染/HUD/小地图/相机共用同一份）：
  - **Predict 模式**（`_predictorEnabled && !_spectating && !_selfFinished && !_raceOver && _predictor.Synced && _predictor.Mode == Predict`）：`X = Pred.X + VisOffX`、`Z = Pred.Z + VisOffZ`、`Y = 0`、`Yaw = Pred.Yaw`、`Speed = Pred.Speed`、`DriftState = Pred.DriftState`、`Flags = Pred.Flags`（含 §5.3 写入的 bit3）、`DriftCharge = Pred.DriftCharge`；`Valid = true`、`FromPredict = true`；
  - **Follow 模式**（同前置条件且 `Mode == Follow`）：用单独采样缓冲 `_buf.SampleServerTime(_netClock.EstimatedServerTime(now), _followSample)` 取本机（delay 0，不覆盖其他车共用的 `_sampled`）；坐标 = 采样坐标 + `(FollowOffX, FollowOffZ)`，yaw/drift_state/flags/drift_charge 取该采样；采不到本机时沿用上一帧显示坐标；`Valid = true`、`FromPredict = false`；
  - **未同步/停用/观战/完赛**：`Valid = false`（渲染/HUD/小地图/相机回退原 `_sampled` 路径）。
  - 每帧渲染后把本机实际显示坐标记入 `_lastSelfDisplayX/Z`（Predict/Follow 取 `SelfView.X/Z`；回退路径取 `_sampled[slot]` 坐标，供 Follow 交接用）。
- `UpdateRacers(now)`：
  - 其他车（`id != _slot` 或本机 `SelfView.Valid == false`）完全保持现有 `_buf.Sample(now, _sampled)` + 100 ms 插值 + `KartView.Apply`；
  - 本机若 `SelfView.Valid`：`EnsureRacer` 后 `KartView.Apply(self.X, self.Y, self.Z, self.Yaw, self.Speed, false, self.DriftState, self.Flags, self.DriftCharge)`（预测/跟随模式下自身可见；完赛隐藏由既有流程处理）；
  - 平滑度统计 `_maxStep/_maxYawStepDeg` 用实际渲染坐标（本机含偏移、其他车同旧）；
  - `UpdateCamera` 跟随 `_racers` 不变；相机 FOV 的 `driftState` 改读本机统一视图的 DriftState（`SelfView.Valid` 时），否则 `_sampled[viewSlot]`。
- `SyncModels(now)` HUD：
  - 本机 `SpeedMps/Drifting/Boosting/DriftCharge`：`SelfView.Valid` 时读本机统一视图（预测态即时；跟随态取 delay-0 采样），否则原 `_sampled[viewSlot]`；
  - `LapDisplay/Rank/ItemHeld/Spinning/Slowed/Stunned/HitFlash/IncomingMissile` 保持取 `_sampled[viewSlot]`（离散权威，100 ms 延迟可接受）；观战不变；
  - `NetworkWarning/WaitingForData` 判定不变（只看 `_buf`）。
- 小地图：本机（非观战）若 `SelfView.Valid` 用其 X/Z/Yaw；否则原 `_sampled`；其余车取 `_sampled`。

### 6.5 autopilot 两处修正

- 自动用道具条件：`if (own.Item != 0 && (own.Flags & 0x50) == 0)`（失控 0x10 或晕眩 0x40 均不可用；减速 0x20 可用），`own` 仍取 `TryGetLatestKart`；15 tick 脉冲逻辑不变。
- 自动控车位置：`_pilot.ControlForSlot` 优先使用本机统一视图的 `(X, Z, Yaw)`（预测/跟随态），`SelfView.Valid == false` 时退回 `TryGetLatestKart`（原逻辑，无则零输入）。

### 6.6 `SnapshotBuffer` 扩展

- 新增 `public int SampleServerTime(double serverTime, SampledKart[] outKarts)`：
  - 与 `Sample` 共用同一套按帧时刻 `ServerTime` 插值/最多 `MaxExtrapolateSec=0.1s` 外推/超限定格逻辑；输入为 `serverTime` 而不是 `localNow − _serverOffset − RenderDelaySec`；
  - **不修改** `NetworkWarning` 与 `LastRenderTime`（避免影响其他车路径与现有测试）；
  - 早于最早帧按现有规则定格最早帧，晚于最新帧 ≤0.1 s 按 sin/cos yaw × speed 外推，>0.1 s 定格最新帧。
- 现有 `Sample` 行为、`Push`、`EstimateServerTime`、`LastRttSec`、字段与测试不变。

---

## 7. 网络调试面板与日志（S4-5）

### 7.1 `NetStatsModel`（放在 `TickKart/Assets/Scripts/Dev/NetStatsPanel.cs`，与面板同文件）

字段：

| 分组 | 字段 |
|---|---|
| 注入/网络 | `int InjectDelayMs`、`float InjectLossPct`、`float RttMs`、`float UplinkLossPct`、`float DownlinkGapPct`、`int SnapshotLagTicks` |
| 时钟 | `bool ClockSynced`、`uint EstServerTick`、`uint TargetPredTick`、`int LeadTicks`、`float DriftTicksPerMin` |
| 预测 | `string Mode`（`WAIT/PRED/FOLLOW/OFF`）、`uint CurPredTick`、`int UnconfirmedTicks`（`CurPredTick − LatestSnapTick`）、`long Replays`、`float ReplaysPerSec`、`float LastReplayFrames`、`float AvgReplayFrames` |
| 校正 | `long SmallCorr`、`long HardCorr`、`float LastCorrM`、`float MaxCorrM`、`float HardPerMin`、`float VisOffM` |
| 面板 | `bool Visible` |

### 7.2 计算口径（`NetworkRunner` 每帧填充）

- `InjectDelayMs/_sim.DelayMs`、`InjectLossPct/_sim.LossPct`：直接读 `NetSimulator` 配置。
- `UplinkLossPct`：`UdpRt` 新增只读属性 `TxSeq => _seqOut`（上行包计数）与 `LastAckedSeq`（`Poll` 中取快照包头回显的 `newestAck`，即服务器最近收到的上行 seq；`newestAck != 0` 时更新）；1 s 窗口 `loss = 1 − ΔLastAckedSeq / ΔTxSeq`（`ΔTxSeq > 0`），clamp 0..100，0.25 EMA；窗口内无发送保持上次值；初值 0。
- `DownlinkGapPct`：1 s 窗口内对每个被接受的快照累计 `missing = max(0, tick − prevTick − 1)`（`prevTick` 跨窗口保留），`gap% = missing / (received + missing) × 100`；无快照保持上次值（初值 0）。
- `SnapshotLagTicks = (int)EstimatedServerTick − (int)LatestSnapTick`（`_netClock.Synced && _latestTick > 0` 时，否则 0）。
- `UnconfirmedTicks = CurPredTick − LatestSnapTick`（`SelfView.Valid` 时，否则 0）。
- `ReplaysPerSec`：1 s 窗口内 `ReplayCount` 增量；`AvgReplayFrames = ReplayFramesTotal / ReplayCount`（`ReplayCount > 0` 时，否则 0）。
- `HardPerMin`：维护 `HardCorrection` 的 60 s 墙钟时间戳队列（入队时淘汰 >60 s）；`raceSeconds` = 各局 Racing 状态（`_raceActive && !_raceOver`）的实际渲染帧 `dt` 累计（跨局累计、大厅/结算等待不计）；`raceSeconds < 60` 时 `HardPerMin = 队列计数 × 60 / max(raceSeconds, 1)`，否则 `= 队列计数`。
- `DriftTicksPerMin`：`_netClock.DriftTicksPerMin`。
- `VisOffM = sqrt(VisOffX² + VisOffZ²)`（Follow 模式显示 `FollowOff` 长度）。

### 7.3 面板 UI 与开关

- 新增 `NetStatsPanel : MonoBehaviour`（`Assets/Scripts/Dev/NetStatsPanel.cs`），`OnGUI` 仿 `Minimap`/`Hud` 风格（半透明底 + `GUI.Label` 文本行），左上或右上角固定框，仅在 `Model.Visible` 时绘制；`NetworkRunner` 初始化时 `gameObject.AddComponent<NetStatsPanel>()` 并绑定 `_netStatsModel`。
- `NetworkRunner.Update`：`if (Keyboard.current != null && Keyboard.current.f1Key.wasPressedThisFrame) _netStatsModel.Visible = !_netStatsModel.Visible;`（项目 `activeInputHandler=1` 仅启用新 Input System，禁止使用旧 `UnityEngine.Input`；与 `LocalInput` 同源 `UnityEngine.InputSystem`；桌面包与编辑器 Play 均生效）。
- 文本示例行：`S4 STATS [F1] delay=100ms loss=3% rtt=100ms upLoss=3.1% downGap=0.0%`、`tick est=1234 pred=1238 lead=4 snap=1232 drift=0.2/min`、`mode=PRED replays=29.8/s avgReplay=5.2 small=12 hard=1 (0.6/min) last=0.12m max=1.84m visOff=0.03m`。
- 面板只读 `NetStatsModel`，不参与玩法。

### 7.4 日志

- `LogStatus` 每秒行末尾追加：` mode=PRED predTick=1238 lead=4 replays=126 replayFrames=655 small=12 hard=1 hardPerMin=0.6 lastCorr=0.12m maxCorr=1.84m drift=0.2/min`（观战/未同步时 `mode=OFF/WAIT`，数值 0）。
- 事件日志：`[TK] PRED_INIT tick=..`、`[TK] PRED_HARD tick=.. corr=..m replay=..`、`[TK] PRED_RESYNC tick=..`、`[TK] PRED_FOLLOW enter=1 tick=..`、`[TK] PRED_FOLLOW exit=1 tick=..`、`[TK] PRED_FINISH tick=..`、`[TK] tuning_update applied fields=27`、`[TK] tuning invalid fallback`、`[TK] tuning_update invalid ignored`。
- `[TK_DONE]` 追加：`replays=.. replayFrames=.. smallCorr=.. hardCorr=.. lastCorr=..m maxCorr=..m hardPerMin=.. raceSeconds=.. driftTicksPerMin=..`。

---

## 8. 工具与测试适配

### 8.1 `tools/bot/main.cpp`

- 输入 tick 改为服务器 tick 语义：
  - 维护 `est_tick`；每个输入周期（30 Hz）`est_tick++`；收到快照（解析到 `snap_tick`）后：`est_tick = max(est_tick, snap_tick + lead)`，`lead = clamp(floor(0.5 × rtt_ms / (1000/30) + 1e-6) + 2, 2, 8)`（RTT 用 bot 现有估算值，无则 0 → lead=2）；
  - 保存最近 5 帧输入（tick + 量化 4 字节）环，`tc_encode_input(..., count=5)` 发送；最后一帧最新。
- 新增 `--rounds N` 参数：默认 `1`（行为不变，收到 `race_end` 退出）；`N > 1` 或 `0`（无限直到 `--seconds`）时：收到 `race_end` 后不退出 → 处理 `room_state` 回 `Ready` 后自动发 `ready:true` → 等待新 `race_start` → 重置本局状态（est_tick 重新对齐、KCP 事件 `last_seq=0`、本局统计清零）继续跑；达到 N 局或 `--seconds` 到打印汇总并退出。
- `--autopilot track` 用道具 gate 同步为 `(flags & 0x50) == 0`（若 bot 尚用 0x10）；协议版本 4 断言/编码。

### 8.2 `tools/smoke/dod_s2.py` / `dod_s3.py`

- `Driver` 输入 tick：维护 `est_tick`（发送周期 +1）并在收到快照后 `est_tick = max(est_tick, snap_tick + 2)`（本机直连，固定 lead=2 帧）；每次发送 5 帧冗余（最近 5 个 tick/输入环），线格式不变。
- `dod_s3.py` 现有断言适配（快照 tick/版本 4/输入/事件计数不变），保持 `DOD_S3_OK` 输出；`dod_s2.py` 保持 `DOD_S2_OK`。
- `tools/smoke/check_track.py` 不改。

### 8.3 服务端 Lua 测试

- 新增 `server/test/test_room_inputs.lua`（配 `test_stub` 驱动/捕获快照，沿用 `test_room_items.lua` 模式）：
  1. 开赛后不发送输入：活跃车每帧快照 `last_input_tick == 快照 tick`；`input_stats` 的 `dup` 每 tick 递增、`consumed == tick`；
  2. 发送单帧 `throttle=255` 瞄准未来 `tick = X`（`X = 当前快照 tick + 3`）：`X` 之前车辆 speed 仍为 0；`X` 及之后 speed 增加；`dup` 在 `X` 那一 tick 不增加；之后停止发送仍加速（沿用上一帧内容），`dup` 继续增加；
  3. 同 tick 重发覆盖：先发 `X` 帧 `throttle=255`，再发 `X` 帧全零 → 生效内容为全零；
  4. 旧帧 `tk ≤ consumed`、过远帧 `tk > consumed + 64` 被忽略；`count > 8` 的包整包忽略；
  5. 环回绕：瞄准 `consumed + 64` 的帧在 64 个 tick 后仍能命中；
  6. `on_offline`/`on_leave` 后该槽输入环与计数复位；
  7. `tuning_update`：room 收到后向房内每个成员 push `{type="tuning_update", tuning=...}`，27 字段与推送值一致；不影响 Running 状态。
- 适配 `test_room.lua`：断言正常 `race_start.tuning` 存在且 27 字段与当前 tuning 相等；观战 `race_start` 不带 tuning；`send_input` 处适配（若有）。
- 适配 `test_room_items.lua`：`send_input` 改为瞄准最新解码快照 tick 之后 5 个连续 tick 的冗余包（按当前输入内容）；其余断言保持通过（含 `last_input_tick == 快照 tick`）。
- `test_race.lua`/`test_core.lua`：版本相关断言 3→4；其余不变。

### 8.4 其余测试

- `simcore/tests/test_protocol.cpp`：`TC_VERSION == 4`；黄金样本若含版本字节同步更新（`simcore/src/protocol.cpp` 用宏编码，布局不变）。
- Unity EditMode 新增：
  - `NetClockTests`：首样本同步；EMA 收敛；>1 s 偏移不吸收；`EstimatedServerTick` 随时间线性推进 1 分钟漂移 <1 tick（合成 30 Hz 快照序列）；`DriftTicksPerMin` 60 s 满窗与不足 60 s 折算公式；lead 公式 `clamp(floor(15 × RTT秒 + 1e-6) + 2, 2, 8)` 边界（`RTT=0→2`、`22ms→2`、`43ms→2`、`66.6ms→2`、`66.7ms→3`、`100ms→3`、`200ms→5`、`400ms→8`、`1s→8`）、升立即降防抖 1 s；`Reset` 后 `Synced=false`。
  - `PredictorTests`：`Init`/`Resync` 基线字段与默认值（`Resync` 清空状态环但**保留输入环**；`Resync` 后 `VisOff/FollowOff` 归零、`_pendingTuningResync` 清零；`Resync` 按 flags 置 `Off/Follow/Predict`）；`Advance` 量化与确定性（相同初始/输入序列与直接 `SimNative.SimStep` 逐字节一致）；无误差对账：`|e| < CorrectionEpsilon(0.001 m)` → `None` 且不加 `SmallCorrections`、`ReplayCount` 仍 +1；`0.001 ≤ |e| < 0.5` → `SmallCorrection`、`VisOff = 旧VisOff − e`（显示坐标不跳）、`SmallCorrections++`、按 `SmoothTau` 衰减；`|e| ≥ 0.5` → `VisOff=0`、`HardCorrections++`、`MaxCorrectionMeters`；`LastReplayFrames = CurTick − snapTick`；`ReplayFramesTotal` 累计；输入/状态环回绕；`L != snapTick` / 状态环缺失 / `snapTick > CurTick` / 重放区间输入缺失 / `CurTick − snapTick ≥ 64` 触发 `Resync`；`SetTuning` 下次快照先 `Resync` 并返回 `Resync`；`Resync` 覆盖表分支：`drift_state=1` 回滚一致保留 `drift_t/slip/drift_dir`、不一致或基线按 `DriftCharge/255×charge_time` 重建；`drift_state=2`（Boost）基线/不一致 `boost_t = BOOST_TIME` 且 `drift_charge = 0`；Flags 0x70 进 `Follow`（`EnterFollow`）、`AdvanceIdle` 只记录输入/推进 `CurTick` 不写状态环、清标志退出 `ExitFollow` 并用 Follow 期间输入环重放到 `oldCurTick`（输入缺失停在最后连续 tick）、`OnEnterFollowHandoff`/`OnExitFollowHandoff` 的 0.5 m 阈值分支；Flags 0x08 → `Finished` 且 `Mode=Off`；`SimErrors` 路径（非法 tuning 时 `Advance` 返回 false、`Mode=Off`、`SimErrors++`）。
  - `TuningConfigTests`：默认 27 值打包 108 B 与 `test_race`/服务端默认一致（黄金字节）；字段名顺序与 `TUNING_FIELDS` 一致；JSON 解析成功/缺字段/非有限数（NaN/Inf）/非法（0、负、顺序）回退 `Default`；`DRIFT_MIN_STEER = 0` 合法、其余字段 0 非法；`DRIFT_DECEL_END < DRIFT_DECEL_START` 拒绝。
  - `TrackBlobTests`：`TrackData.BuildBlob()` 对固定小赛道逐字节等于手工 TKT1 格式；真实 `track01.json` 能生成且长度 `24 + 12×points`（38508 B，与 `TRACK_TEST_OK blob=38508` 一致）。
  - `SnapshotBufferTests` 追加：`SampleServerTime` 插值/外推/定格正确且不修改 `NetworkWarning/LastRenderTime`；`Sample` 原测试全绿。
  - `ProtocolGoldenTests`：Version=4 断言；`race_start` tuning JSON 解析（MiniJson）测试。
- 既有 EditMode 用例保持全绿（`SnapshotBufferTests`/`TrackDataTests`/`ProtocolGoldenTests` 同步版本号并追加用例）。

---

## 9. 验收标准（DoD）

1. **S4-1 客户端 tick 时钟对齐**：`NetClockTests` 全通过（合成 1 分钟漂移 <1 tick）；验收日志 `drift` 绝对值 <1 tick/分钟；输入帧号 = 预测帧号 = `EstServerTick + lead`（`PRED` 日志 predTick/lead 与快照 tick 关系可核对）。
2. **S4-2 本地预测**：`PredictorTests` 确定性/推进/量化通过；实机或日志确认预测模式生效（`mode=PRED`、`predTick` 30 Hz 推进、输入当帧进入 `Advance`）；本机操作无可感知延迟（用户实机确认项）。
3. **S4-3 服务器校正**：`test_room_inputs.lua` 通过；`test_room.lua`/`test_room_items.lua` 适配后通过；`PredictorTests` 回滚重放/Resync 通过；验收运行 `replays>0` 且位置持续收敛（`maxCorr`/`lastCorr` 与 `hardPerMin` 达标）。
4. **S4-4 平滑校正**：`PredictorTests` 阈值/偏移衰减通过；运行期 `maxStep` 无每帧大跳异常（>0.5 m 校正按瞬移计并计入统计）；无橡皮筋观感（用户实机确认项）。
5. **S4-5 网络调试面板**：F1 开关显示/隐藏；面板 `delay/loss` 与 CLI `--tk-delay/--tk-loss` 注入值一致；`--tk-delay 100 --tk-loss 3` 下实测 `rtt≈100ms`、`upLoss≈3%`、`downGap≈0%`；日志字段完整。
6. **S4-6 端到端验收**：
   - 本地服务端 + 桌面客户端（`--tk-auto 1 --tk-ready 1 --tk-autopilot 1 --tk-seconds 600 --tk-log <日志路径>`，`--tk-log` 需带路径值，autoReady 自动续局）+ 1 个陪跑 bot（`--autopilot track --rounds 0 --seconds 600`）同房连跑约 4~5 局；
   - 场景 A：`--tk-delay 100 --tk-loss 0` 跑 10 分钟；场景 B：`--tk-delay 0 --tk-loss 3` 跑 10 分钟（另可选叠加 `--tk-delay 100 --tk-loss 3` 作参考）；
   - 两场景均满足：`hardPerMin < 5`（按累计比赛时间折算）、`|drift| < 1 tick/分钟`、无 `PRED_RESYNC` 风暴（非首帧/换 tuning 的 Resync 合理）、bot 多局完赛 `KCP_EVT_OK` 一致；
   - 产出 `docs/superpowers/reports/2026-12-22-s4-acceptance.md`（结构参照 S3：DoD 表、本地检查、运行期证据、待人工补验项）；同步更新 roadmap S4-1..S4-6 状态。
7. **工具/脚本**：bot、`dod_s2.py`、`dod_s3.py` 适配后通过（`DOD_S2_OK`/`DOD_S3_OK`）；`Protocol` 版本 4 三端一致；Unity 编译 0 error、EditMode 全绿。
8. **构建**：simcore gtest、luaclib、Windows `simcore.dll`、Unity Windows64 打包（更新桌面 `TickKart-win64` 时保留 `runtime-data/client.json`）；实机联调由用户执行。

### 9.1 构建与运行（验收沿用；**服务端运行/联调/实机由用户执行**）

- `simcore` gtest：WSL 内 `cmake --build simcore/build && ./simcore/build/tests`（实现方可本地执行；构建目录以现有为准）。
- `tickkart_core.so`：WSL 内 `cmake --build server/build`（实现方可本地执行编译）。
- Windows `simcore.dll`：`native_build/build_windows.ps1`（不涉及 simcore 逻辑改动时仍建议重编核对哈希一致）。
- Lua 测试服务（由用户执行）：沿用 `sed 's/start = "main"/start = "<name>"/' server/etc/config > /tmp/config.<name>` 后 `(cd server && timeout 30 ./skynet/skynet /tmp/config.<name>)`，grep `ROOM_INPUTS_TEST_OK` 等标记。
- Unity EditMode：Unity MCP `run_tests` 或 CLI `-runTests`（实现方可执行）；实机 10 分钟验收与面板检查由用户执行。

---

## 10. 文件结构（S4 涉及）

```
simcore/
├── include/simcore/protocol.h         # TC_VERSION 4（仅宏）
├── src/protocol.cpp                   # 不变（使用宏）
└── tests/test_protocol.cpp            # 版本断言 4
server/
├── service/udp_rt.lua                 # VER=4（顶部注释 ver(4)）
├── service/room.lua                   # 输入环/按 tick 消费/input_stats/race_start.tuning/tuning_update 广播/清理
├── test/test_stub_push.lua            # 新增：捕获 push 并转发给测试 runner 的假成员/助手
├── test/test_room_inputs.lua          # 新增：输入按 tick 消费与 tuning 广播测试
├── test/test_room.lua                 # 适配 race_start.tuning / 观战不带
├── test/test_room_items.lua           # 适配 send_input 瞄准未来 tick
├── test/test_race.lua / test_core.lua # 版本断言如涉及
tools/
├── bot/main.cpp                       # 输入 tick 估算 + 5 帧冗余 + --rounds + 0x50 gate + 版本 4
├── smoke/dod_s2.py                    # Driver 输入 tick + 5 帧冗余 + 版本 4
└── smoke/dod_s3.py                    # 同上
TickKart/Assets/
├── Scripts/Net/Protocol.cs            # Version = 4
├── Scripts/Net/UdpRt.cs               # 新增只读 TxSeq / LastAckedSeq（上行丢包与 RTT 统计）
├── Scripts/Net/NetClock.cs            # 新增：时钟/RTT/lead/漂移
├── Scripts/Sim/Predictor.cs           # 新增：状态环/输入环/回滚重放/视觉偏移/Follow
├── Scripts/Sim/TuningConfig.cs        # 新增：27 字段默认值/校验/108B 打包
├── Scripts/Sim/SimNative.cs           # 不改（复用 SimStep）
├── Scripts/Interp/SnapshotBuffer.cs   # 新增 SampleServerTime（不改 Sample 行为）
├── Scripts/Game/TrackData.cs          # 新增 BuildBlob() TKT1
├── Scripts/Game/NetworkRunner.cs      # 接线：race_start tuning/tuning_update/推进/HandleSnapshot/渲染/HUD/autopilot/日志
├── Scripts/Dev/NetStatsPanel.cs       # 新增：NetStatsModel + 面板（F1）
└── Tests/EditMode/
    ├── NetClockTests.cs               # 新增
    ├── PredictorTests.cs              # 新增
    ├── TuningConfigTests.cs           # 新增
    ├── TrackBlobTests.cs              # 新增
    ├── ProtocolGoldenTests.cs         # 版本 4 + tuning JSON 解析
    └── SnapshotBufferTests.cs         # SampleServerTime 用例
docs/
├── specs/2026-12-22-tickkart-s4-prediction-design.md   # 本文件
├── plans/2026-12-22-tickkart-s4-prediction.md          # 实施计划（审阅通过后由 writing-plans 产出）
└── reports/2026-12-22-s4-acceptance.md                 # 验收报告（验收完成后产出）
```

---

## 11. 风险与注意事项

- **协议 v4 破坏性升级**：部署时服务端、桌面客户端、bot、`dod_s2.py`/`dod_s3.py` 必须同步；旧 v3 客户端/UDP 包头 ver=3 会被服务端丢弃（与 S3 相同机制）。`race_start` 新增 `tuning` 为向后兼容 JSON 字段，但输入 tick 语义不兼容，故仍 bump 版本。
- **输入 ring 与多帧冗余**：`on_inputs` 必须逐帧写入且只收 `consumed < tk ≤ consumed+64`；超过 8 帧或不带长度的坏包整包丢弃；避免每 tick 遍历整包造成额外分配。`input_buf` 槽满覆盖旧帧，不保留超过 64 tick 的历史。
- **丢包与重复补齐**：上行丢包时服务器沿用上一帧并记重复帧号 `T`，客户端按 `last_input_tick=T` 回滚重放会用本地新输入重算，因此丢包 tick 产生纠正（正常，靠 0.5 m 平滑吸收）；验收 3% 丢包场景须观察 `hardPerMin` 是否受单帧输入瞬变影响。
- **lead 与延迟**：NetSimulator 只在客户端上行注入延迟，RTT 实测≈注入延迟，`0.5×RTT` 低估真实单向，故 lead 余量 +2 帧（66 ms）；若验收注入延迟过高（>8 帧 lead 上限），输入会系统性迟到并被判重复，需收紧场景参数或调整上限。真实公网对称延迟下 `0.5×RTT` 近似单向。
- **NetClock 偏移估计误差**：tick 偏移误差不影响回滚对账（按 tag 同号比较），只影响输入到达余量与显示时间轴；>1 s 的异常样本不吸收，避免一次卡顿带偏。
- **快照隐藏字段近似**：`boost_t/drift_t/slip/drift_dir/s/next_cp/seg` 不在 31 B 快照内，基线/回滚采用近似规则（§5.3）；`drift_state == 2`（Boost）基线或本地不一致时 `boost_t` 取 `BOOST_TIME` 满值近似（真实剩余时长未知，后续快照持续纠偏）；漂移态不一致时重置漂移隐藏字段；不会在受击态走基线近似（Follow 界面以快照为准）。
- **受击交接**：进入 Follow 时预测显示与 delay-0 快照采样可能存在 lead+下行距离（高速命中可达数米），通过 `HitSmoothTau=0.15 s` 的交接偏移滑回而不是硬拽；退出时按 0.5 m 规则；若用户实机觉得命中过渡仍突兀，可在实施时调 `HitSmoothTau`（常量集中）。Follow 期间输入环持续记录，当前受击/减速/打转最长约 1.5 s（45 帧）< 64 帧环容量；若后续更新把控制时长加长到接近或超过 2 s，需复核输入环容量或改大环（超出部分会因输入缺失停在最后连续 tick）。
- **上行丢包统计近似**：`UdpRt._seqOut` 同时被 `SendInput` 与 `SendKcp` 递增，`UplinkLossPct` 统计的是全部上行包（含 KCP）；验收场景只有输入包时 `upLoss ≈ 注入丢包率`，开启道具/事件 KCP 流量后会略偏高，仅作调试参考。
- **预测只在 n=1 模拟**：无车车碰撞、无道具拾取命中；与别的车相互碰撞/被道具命中时由快照触发 Follow 或校正，属设计预期；不预测其他车。
- **状态环回绕/异常**：所有环索引用 `tick % 64` 且比对 `tick`；回滚/重放找不到锚点或输入缺失必须退 `Resync`，绝不静默用错误状态继续。
- **首帧同步与发车**：`race_start` 到首帧快照之间不预测（最长约 RTT/2+下行，首帧到达前最多晚 1~2 帧补油门）；若首帧快照久候不到（丢包），keepalive 零输入维持绑定，快照恢复后 `Resync`。
- **autopilot 修正**：`(own.Flags & 0x50)` 对齐 S3 规则（晕眩不可用道具）；autopilot 控车改读预测位置仅影响 `--tk-autopilot` 验收模式，不影响手动玩法。
- **工作区清洁**：自动化测试写 `tuning.lua`/`items.lua`/日志后恢复原文件；不自动 commit/push；`runtime-data` 日志不入库。
