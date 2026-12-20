# TickKart S3「道具系统」规格

- 日期：2026-12-19
- 状态：待用户审阅（审阅通过后再用 writing-plans 生成 S3 实施计划；自 S3 起实施计划只写任务拆分、接口、行为约束与验证标准，不预写完整代码）
- 设计依据：`docs/superpowers/specs/2026-12-13-tickkart-server-design.md` §6.2、`docs/superpowers/plans/2026-12-13-tickkart-s2-s6-roadmap.md` S3 任务与「spec 展开时需敲定」、S2 已验收实现（载具状态机、快照 v2、hotfix 热重载、KCP 通道 `kcp_rt`/`udp_rt`）
- 适用范围：S3（道具箱点位与拾取/重生、抽取权重、加速/追踪导弹/香蕉、命中打转减速、协议 v3 与 KCP 事件通道、数值热重载、客户端占位表现与 HUD、4 人整局带道具验收）

---

## 1. 目标与范围

**目标**：在 S2 载具物理与赛道进度基础上加入完整道具玩法：赛道固定道具箱点位（触碰拾取 + 3 s 重生）、按名次段加权的单槽道具抽取、加速/追踪导弹/香蕉三种道具、命中打转与减速（受影响期间左右转向失效）、道具规则热重载；协议升级 v3，快照携带道具槽/箱子/实体状态，道具事件经 KCP 可靠按序下发；Unity 客户端复用 `ikcp.c`（编入 `simcore.dll`，P/Invoke）接入 KCP 并实现道具箱/导弹/香蕉占位渲染、道具槽 HUD、Boost 尾焰占位与命中打转表现；4 人整局带道具端到端验收。

**不在 S3**：双道具槽（首版单槽，留待后续）、新道具类型、客户端预测与校正（S4；S3 客户端仍纯插值渲染，道具效果不做本地预测）、回放（S5）、正式美术/UI/音频（S6；S3 用已导入的 BlueFlash Props 模型 + 占位色块/IMGUI）、多赛道（S6-7）。

### 1.1 已敲定决策（用户确认 + 本 spec 定稿）

| 决策点 | 结论 |
|---|---|
| 道具槽 | **单槽**（首版确认）；持有道具时再触碰箱子不拾取、不消耗箱子；打转中（`spin_t > 0`）不可使用道具 |
| 道具箱点位 | track JSON schema **v2** 新增 `item_boxes`；`track01` 共 **16 个**（4 组 × 4，4 组中心沿环道四等分、组间距均为 `length/4 ≈ 400.87 m`，`s = 100.0 / 500.870692 / 901.741384 / 1302.612076`，每组横向 `-5.25 / -1.75 / +1.75 / +5.25 m`，与现有 4 条发车格横向对齐；id 1..16 按组→横向顺序） |
| 拾取/重生 | 服务端每 tick 在 `sim_step` 之后几何判定：箱中心与车中心 XZ 距离 `≤ PICKUP_RADIUS = 2.5 m`；拾取后 `BOX_RESPAWN_S = 3.0 s` 重生（先扣冷却/重生再拾取，第 90 tick 重生；重生当 tick 可再被拾取）；多车争同一箱取距离最近者（平局 slot 小者）；同一 tick 一车最多拾一箱（按 box 下标升序处理）；仅活跃车（`active_mask`）且空槽车可拾取 |
| 抽取权重 | 按本 tick 最新名次分段：**领跑**（第 1）加速 30 / 导弹 30 / 香蕉 40（领跑加速权重最低，避免一直领先）；**中段**（2..n-1）35 / 35 / 30；**落后**（最后一名）45 / 45 / 10；n=1 按领跑。权重表全部在 `items.lua` 可热重载 |
| 加速道具 | 复用 S2 漂移 Boost 通道：使用即进入 `Boost` 状态 `BOOST_TIME` 秒（默认 1.5 s、极速 ×1.3、附加推力 15 m/s²，共用 `tuning.lua` 的 Boost 三参数）；瞬间生效，不限制方向；保留已存 `drift_charge`（快照集气条按 S2 规则在 Boost 态显示 0） |
| 追踪导弹 | **单目标**（只判定锁定的最前一名其他车，非锁定车穿过不受影响；不炸多目标）；初速 **55 m/s**、最大角速度 **2.2 rad/s**、命中半径 **1.8 m**、**无射程限制**（导弹不因飞行距离消失）；发射点 = 车中心 + forward × 1.5 m（车头）；发射即朝锁定目标（`yaw = atan2(target.x - 发射点x, target.z - 发射点z)`，目标在身后时直接从车头越过自车射向目标；无候选时沿车头朝向直线飞行）；锁定目标 = `active_mask` 内除本车外进度 `(laps_done + s)` 最大的活跃车（即当前第一名；自己第 1 名时锁第 2 名；平局 slot 小者）；无候选（除自己外无活跃车）时 `target=-1` 直线飞行且仍消耗道具；目标失效（完赛/离线/不存在）时下一 tick 重新锁定当时第一名（同规则），无候选才转直线；导弹只在本 tick 命中时失效（无射程/超时失效） |
| 导弹命中效果 | 打转 **1.0 s**（按 `SPIN_TURNS = 2.0` 整圈换算为恒定角速度 `2π×2.0/1.0 = 4π rad/s ≈ 12.57 rad/s`，正向 yaw）+ 减速至 **40%** 持续 **1.5 s**（命中瞬间 `speed ×= 0.4`，期间极速上限 = `MAX_SPEED × 0.4`）；**受影响期间左右转向失效**（打转时按 `spin_rate` 自转；打转结束后的减速期间 `yaw_rate = 0`，期间不可进入漂移）；打断漂移/Boost、清空集气槽与侧滑 |
| 香蕉 | 放置于本车后方 1.5 m 原地静止；碰撞半径 **1.6 m**；**永久不伤自己**（放置者任何时刻压上均不触发，只有其他活跃车触发）；**单车同时最多 2 个**（超出先移除该车主最旧），**全场最多 8 个**（再移除全局最旧）；每枚香蕉只命中一辆车 |
| 香蕉命中效果 | 打转 **1.4 s**（按 `SPIN_TURNS = 2.0` 换算为恒定角速度 `2π×2.0/1.4 ≈ 8.98 rad/s`，正向 yaw，同速率规则）+ 减速至 **30%** 持续 **1.5 s**（命中瞬间 `speed ×= 0.3`，期间极速上限 = `MAX_SPEED × 0.3`）；受影响期间左右转向失效（同导弹） |
| 命中叠加/覆盖 | 每次命中：`spin_t = max(剩余, 新时长)`、旋转速率取本次命中值；`slow_t = max(剩余, 新时长)`、`slow_factor = min(旧倍率（旧 slow_t>0 时否则 1.0）, 新倍率)`；命中都会打断漂移/Boost 并清零 `drift_charge`/`slip`；导弹与香蕉同 tick 命中按「先导弹后香蕉」顺序应用。因此先中香蕉再中导弹 → 30%×1.5 s；先中导弹再中香蕉 → 仍 30%×1.5 s；打转时长取较长者（香蕉 1.4 s 优先于导弹 1.0 s），速率取最后一次命中值 |
| 协议 v3 | **破坏性升级** `TC_VERSION 2 → 3`（包头 ver=3，三端同步）；快照单车 30B → **31B**（追加 `item` 道具槽），尾部追加 `box_mask(u16) + 导弹列表 + 香蕉列表`；新增 **12B** 事件包（`item_get` / `item_use` / `hit`）经 KCP ch1 服务端下行；旧 S2 客户端/脚本不兼容需同步升级 |
| 事件时序 | 同 tick 事件按「使用（sim 前）→ 拾取 → 命中」生成顺序编号：房间内 `seq` 1..65535 循环，`tick` = 当前 tick 编号；事件在 `rank_change` 广播之后、`send_snapshot` 之前逐条经 `kcp_rt` 下发给所有**未离线**成员（含观战者）；离线者不补发，重连后以快照为准 |
| KCP 服务端 | `udp_rt` HELLO 成功通知 `kcp_rt` 建会话（`ensure`）；`kcp_rt.send` 无会话但 token 已注册时懒建会话再发；无 token 仍打 `KCP_SEND_NO_SESSION`；`agent.kcp_msg` 保留 S1 回环逻辑（兼容 `--kcp-test` 回归） |
| 客户端 KCP | Unity 侧**复用仓库内 `server/luaclib/kcp/ikcp.c`**：新增 C ABI 包装 `simcore/include/simcore/kcp_wrap.h` + `simcore/src/kcp_wrap.cpp`，仅在 Windows `native_build/CMakeLists.txt` 编入 `simcore.dll`（不进入 `simcore` 静态库，避免服务端 `tickkart_core.so` 与 `lua_kcp.so` 符号重复）；客户端新增 `Net/KcpChannel.cs` 经 P/Invoke 封装 `tc_kcp_*`；conv = token（= tokenHash）；`nodelay(1,10,2,1)`、`wndsize(256,256)`、默认 MTU 480（保证 ch1 上行包 + 16B 头 ≤ 512） |
| 热重载 | `hotfix` 新增 **items 独立通道**（`service/rules/items.lua` 变化 1 s 内推送；`subscribe_items/unsubscribe_items/reload_items`、`items_update`）；与 tuning 通道互不影响；导弹推进速度用实时配置（热重载即时生效），已施加的 spin/slow 计时/倍率按命中时快照；箱重生计时按配置值扣减 |
| 客户端渲染 | 道具箱/导弹/香蕉模型从 `Art/Props/BlueFlash/*.fbx` 生成 `Resources/Props/*.prefab` 桥接；缺失模型时回退程序化占位体；导弹悬空飞行高度呈梯形曲线（发射后从车头低处 0.8 m 上升至 2.2 m 巡航、高于车顶 ≈0.65 m；将要命中时俯冲降至 0.8 m；被扭开飞过后重新上升、再次接近再俯冲；纯客户端视觉常量与动画，不贴地、不与车辆同高，协议不含 y）；Boost 尾焰为车尾橙色占位色块；HUD 底部中央道具槽（IMGUI）+ 提示文本；命中打转由服务端 yaw 自转经插值自然呈现 |

### 1.2 全局约束（沿用设计文档 + S2）

- 固定 tick 30 Hz、dt = 1/30 s；快照 30 Hz 全量；坐标系与 Unity 一致（Y-up 左手系、米、弧度）；`forward = (sin yaw, cos yaw)`。
- `sim_core` 禁 fast-math、浮点运算顺序固定；纯函数、无 IO、无全局随机（权重抽取在 Lua 规则层，随机源可注入）。
- 所有玩法数值集中在 Lua 配置表：载具参数在 `tuning.lua`，道具参数与抽取权重在 `items.lua`；每 tick 打包传入 `sim_core`。
- 服务端权威：位置、速度、碰撞、进度、名次、道具持有/使用/命中/盒子重生全部由服务端计算；客户端仅渲染与提示。
- 所有二进制结构 `#pragma pack(1)`、小端；C++ / Lua / C# 三端字节一致，并用 static_assert + gtest + C# 黄金三方对拍。
- 文档/脚本禁止写入真实公网 IP、SSH 凭据、主机名、本机用户名/内网 IP（用占位符）；不写死本机绝对路径。
- 提交规范 `feat/fix/test/docs/chore:`；不推送，等用户明确指令；未得到用户逐任务确认前不自动连续推进后续任务。S3 的 spec/plan/验收报告**不加入 `.gitignore`**，随任务提交（仅在用户明确指示 commit 时执行）。
- **调试分工**：服务端的调试（运行 skynet 测试服务 `test_*.lua`、`dod_s2.py`/`dod_s3.py`、`tools/bot` 联调、实机/公网服务器等运行期验证）**由用户执行**；实现方只负责实现与编译类检查（`simcore` gtest、`tickkart_core.so` 构建、`simcore.dll` 重编、Unity EditMode、`check_track.py` 等）。计划中的运行步骤保留测试用例与验证标准，并标注「由用户执行」。
- Windows PowerShell 5.1 不支持 `&&`，用 `;` 分隔；WSL 命令统一 `wsl -d Ubuntu -- bash -lc "..."`，仓库在 Windows 为 `e:\pro\TickKart`（WSL 内 `/mnt/e/pro/TickKart`）。

---

## 2. 赛道数据 schema v2 与道具箱点位（S3-1）

### 2.1 `shared/tracks/track01.json` schema v2

```json
{
  "version": 2,
  "id": "track01",
  "name": "TickKart Drift Loop",
  "length": 1603.482768,
  "road_width": 14.0,
  "checkpoint_count": 8,
  "points": [ {"x": 0.0, "z": 0.0, "s": 0.0} ],
  "checkpoints": [ {"id": 1, "s": 200.4} ],
  "spawns": [ {"x": 0.0, "z": 0.0, "yaw": 0.0, "s": 3.0} ],
  "item_boxes": [
    {"id": 1, "x": 0.0, "z": 0.0, "s": 100.0}
  ],
  "visual": {}
}
```

- 仅 `version` 变为 **2** 并在 `item_boxes` 填入道具箱；`points`/`checkpoints`/`spawns`/`visual` 语义与 S2 完全一致，`length` 应保持 `1603.482768`。
- `item_boxes`：1..16 项；每项 `{"id": 1..N 连续整数, "x", "z", "s"}`；`s` 为该箱在中心线上的投影弧长（米，`0 ≤ s < length`）；`x/z` 按 `s` 处中心点 + 右法线 `(tz, -tx)` 横向偏移计算（横向偏移 = `x = cx + tz·lat`，`z = cz - tx·lat`，右侧为正）。

### 2.2 `track01` 道具箱布置（共 16 个，4 组 × 4 并排）

组中心弧长按环道四等分取点（间距均 `length/4 ≈ 400.87 m`，由现有 `TrackExporter` 的圆角折线几何保证，4 组均位于直道或缓弯）：起步主直道 `s = 100.0`（距发车格 `s = 3` 约 97 m，避免刚起步就吃箱）、左侧缓弯 R≈67.6 m `s = 500.870692`、顶部缓弯 R≈40.1 m `s = 901.741384`、第二直道 `s = 1302.612076`。每组横向偏移依次 `-5.25 / -1.75 / +1.75 / +5.25 m`（与现有 4 条发车格横向位置对齐，每名车各有一箱；最外侧距中心线 5.25 m ≤ 6.0 m 满足校验），id 按「组序 → 横向序」依次 1..16。

| id | 组中心 s (m) | 横向 lat (m) | id | 组中心 s (m) | 横向 lat (m) |
|---|---|---|---|---|---|
| 1 | 100.0 | -5.25 | 9 | 901.741384 | -5.25 |
| 2 | 100.0 | -1.75 | 10 | 901.741384 | -1.75 |
| 3 | 100.0 | +1.75 | 11 | 901.741384 | +1.75 |
| 4 | 100.0 | +5.25 | 12 | 901.741384 | +5.25 |
| 5 | 500.870692 | -5.25 | 13 | 1302.612076 | -5.25 |
| 6 | 500.870692 | -1.75 | 14 | 1302.612076 | -1.75 |
| 7 | 500.870692 | +1.75 | 15 | 1302.612076 | +1.75 |
| 8 | 500.870692 | +5.25 | 16 | 1302.612076 | +5.25 |

### 2.3 校验规则（四处一致）

`TrackExporter`（导出时自检）、`tools/smoke/check_track.py`、`server/service/rules/track.lua`、`TickKart/Assets/Scripts/Game/TrackData.cs` 必须一致：

- `version == 2`（v1 视为非法）。
- `item_boxes` 为数组，项数 `N ∈ [1, 16]`；`id` 为 `1..N` 连续整数且不重复；`x/z/s` 均为有限数；`0 ≤ s < length`。
- 每箱中心到中心线的最近横向距离 `≤ road_width/2 - 1.0`（`track01` 为 6.0 m）；用 `s` 定位的中心点/切线反算横向偏移，或对全部中心线段取最近点（两者结果一致即可）。
- 任意两箱中心距 `≥ 1.5 m`；任一箱到任一发车格中心距 `> 3.0 m`。
- **track blob（`TKT1`）格式不变**（版本仍 1、24B 头 + 12B 点）；道具箱坐标不写入 blob，由房间加载 `item_boxes` 后经 `items.make_boxes_blob` 生成箱状态 blob（§3.4）。

### 2.4 各端改动

- `TickKart/Assets/Scripts/TrackAuthoring/Editor/TrackExporter.cs`：`BuildJson` 输出 `version: 2` 并按 §2.2 用现有按 `s` 采样中心点/切线的方法生成 16 箱写入 `item_boxes`（`visual` 仍 `{}`）；导出日志追加 `item_boxes=16`；导出文件写入 `shared/tracks/track01.json`；通过 Unity MCP 执行导出。
- `tools/smoke/check_track.py`：改 v2 校验（§2.3），成功输出 `TRACK_OK points=N length=... closure=... item_boxes=16`。
- `server/service/rules/track.lua`：`validate` 改 §2.3（补齐 `item_boxes` 校验）；`M.load(id)` 返回值新增 `item_boxes`（1 基数组 `{id,x,z,s}`），其余字段不变。
- `TickKart/Assets/Scripts/Game/TrackData.cs`：`Parse` 仅接受 `version == 2`；新增 `struct TrackItemBox { int Id; float X, Z, S; }` 与 `List<TrackItemBox> ItemBoxes`；校验项数 1..16、id 连续 1..N；解析失败抛 `FormatException`。

---

## 3. sim_core 数据布局与 C ABI（S3-1/S3-4/S3-5 共用）

所有结构 `#pragma pack(1)`、小端；C++、Lua、C# 三端字节一致。新增 `simcore/include/simcore/items.h` 与 `simcore/src/items.cpp`（纯函数，供 gtest 与 `room.lua` 经 Lua 绑定调用）。

### 3.1 KartState（模拟状态，55B → **72B**）

在原 55B 末尾追加（偏移 55 起）：

| 偏移 | 类型 | 字段 | 说明 |
|---|---|---|---|
| 0..54 | — | （同 S2） | 原 55B 字段顺序不变 |
| 55 | u8 | `item` | 道具槽：0 无 / 1 加速 / 2 追踪导弹 / 3 香蕉；**规则层写，sim 只透传** |
| 56 | f32 | `spin_t` | 打转剩余秒；>0 表示打转中 |
| 60 | f32 | `spin_rate` | 打转角速度 rad/s（命中时写入，打转期间恒定） |
| 64 | f32 | `slow_t` | 减速剩余秒 |
| 68 | f32 | `slow_factor` | 减速倍率（0<f≤1；无减速状态时应为 1.0） |

- `sizeof(KartState) == 72`；Lua 打包格式 `<BfffffI4ffffBBBBBHHfbBffff`（原 55B + `Bffff`）；`KartInput` 仍 13B（`buttons` bit0 漂移、bit1 道具 Z）。
- `flags` 位定义：bit0 漂移键按住；bit1 Boost 中；bit2 倒车中；bit3 完赛隐藏（不参与车车碰撞）；**bit4 打转中（`spin_t > 0`）；bit5 减速中（`slow_t > 0`）**；bit6-7 预留。

### 3.2 打转与减速物理（`sim.cpp` `step_one` 修改点）

在 S2 `step_one` 流程（漂移/Boost 状态机 → 纵向 → 转向 → 位置积分 → 投影/边界 → 车车碰撞 → 碰撞后边界夹取 → flags）上加入：

1. **状态机与转向抑制（入口）**：入口 `spinning = spin_t > 0`。定义有效转向输入：`slow_t > 0`（含 `spinning`）时 `steer_eff = 0`（**受影响期间左右移动失效**），否则 `steer_eff = clamp(steer, -1, 1)`。
   - 若 `spinning`：强制 `drift_state = 0`、`drift_t = 0`、`boost_t = 0`、`drift_dir = 0`，**跳过漂移进入/松手喷射判定**（打转期间漂移键无效果、已蓄力被打断）。
   - 若 `slow_t > 0` 且非 `spinning`：**禁止进入漂移蓄力**（`drift_key` + 转向输入不会进入 `DRIFT_CHARGING`；若异常处于 `DRIFT_CHARGING` 则强制回 `DRIFT_NORMAL` 且不触发喷射）；`DRIFT_BOOST` 照常按 S2 计时/推力（受下条 `vmax` 上限约束）；其余同 S2 原逻辑。
   - `spin_t/spin_rate/slow_t/slow_factor` 本身不被状态机改动。未处于打转/减速时原逻辑完全不变。
2. **有效极速 `vmax`**：先按 S2 计算（Normal/DriftCharging = `MAX_SPEED`，Boost = `MAX_SPEED × BOOST_MAX_SPEED_FACTOR`）；普通态转弯降极速项使用 `|steer_eff|`（`slow_t > 0` 时无转弯降速）；再若 `slow_t > 0` 则 `vmax = fmin(vmax, MAX_SPEED × slow_factor)`（减速只压上限，加速公式与 Boost 推力照旧，超速按 `OVERSPEED_DECEL` 回落）。
3. **转向与位置积分**：若 `spinning` 则 `yaw_rate = spin_rate`（忽略 steer 与 grip，打转自转）；否则若 `slow_t > 0` 则 `yaw_rate = 0`（左右移动失效，忽略 steer 与 grip，车头朝向不变）；否则 S2 原转向逻辑（使用 `steer_eff`）。`yaw += yaw_rate*dt`。`slip` 按 S2 原逻辑（非 CHARGING 回正）。位置积分、赛道投影、边界夹取、车车碰撞保持 S2 原顺序与原公式（打转/减速期间仍参与碰撞与撞墙）。
4. **计时递减（步末）**：`spin_t = spin_t - dt`，`≤ 1e-4` 则归 0；`slow_t = slow_t - dt`，`≤ 1e-4` 归 0 且 `slow_factor = 1.0`。
5. **flags 输出**：保留 bit3（HIDDEN）与 S2 的 bit0-2 逻辑；`bit4 = (spin_t > 0)`（步末值）、`bit5 = (slow_t > 0)`（步末值）。快照打包（§5.3）会按车辆当前字段重算 bit4/5 覆盖，保证命中当 tick（道具阶段在 `sim_step` 之后）的快照即时带位。

### 3.3 ItemConfig（道具配置，16×f32 = 64B）

顺序固定（`items.lua` 打包、C++ struct 一致）；默认值在 `server/service/rules/items.lua`：

| # | 字段 | 默认 | 含义 |
|---|---|---|---|
| 1 | `PICKUP_RADIUS` | 2.5 | 箱拾取半径 m（中心距） |
| 2 | `BOX_RESPAWN_S` | 3.0 | 箱重生秒数 |
| 3 | `MISSILE_SPEED` | 55.0 | 导弹飞行速度 m/s |
| 4 | `MISSILE_TURN_RATE` | 2.2 | 导弹最大转向角速度 rad/s |
| 5 | `MISSILE_HIT_RADIUS` | 1.8 | 导弹命中半径 m |
| 6 | `MISSILE_SPIN_S` | 1.0 | 导弹命中打转秒数 |
| 7 | `MISSILE_SLOW_S` | 1.5 | 导弹命中减速秒数 |
| 8 | `MISSILE_SLOW_FACTOR` | 0.4 | 导弹减速倍率（极速与命中瞬时速度 ×0.4） |
| 9 | `MISSILE_LAUNCH_FORWARD_M` | 1.5 | 发射点前向偏移 m |
| 10 | `BANANA_MAX_PER_OWNER` | 2.0 | 单车同时最多香蕉数（必须为整数 1..8，float 存储） |
| 11 | `BANANA_HIT_RADIUS` | 1.6 | 香蕉碰撞半径 m |
| 12 | `BANANA_SPIN_S` | 1.4 | 香蕉命中打转秒数 |
| 13 | `BANANA_SLOW_S` | 1.5 | 香蕉命中减速秒数 |
| 14 | `BANANA_SLOW_FACTOR` | 0.3 | 香蕉减速倍率（×0.3） |
| 15 | `BANANA_DROP_BACK_M` | 1.5 | 放置点后向偏移 m |
| 16 | `SPIN_TURNS` | 2.0 | 每次打转整圈数（`spin_rate = 2π×SPIN_TURNS / spin_s`） |

校验（`tc_items_config_valid` 与 Lua `items.validate` 一致）：16 个字段齐全且为有限数；`MISSILE_SLOW_FACTOR`、`BANANA_SLOW_FACTOR ∈ (0, 1]`；`BANANA_MAX_PER_OWNER` 必须为整数且 `∈ [1, 8]`；其余字段 `> 0`。（香蕉对放置者永久免疫，无需免疫时长配置；导弹无射程配置。）

### 3.4 道具实体与事件结构（items.h，pack(1)）

| 结构 | 大小 | 字段（偏移） | Lua 格式串 |
|---|---|---|---|
| `ItemConfig` | 64 | 16×f32（§3.3 顺序） | `<` + 16×`f` |
| `ItemBox` | 16 | `float x(0), z(4), respawn_t(8); uint8_t active(12), pad[3](13)` | `<fffBxxx` |
| `ItemMissile` | 20 | `uint8_t id(0), owner(1), active(2), pad(3); float x(4), z(8), yaw(12); int8_t target(16); uint8_t pad2[3](17)` | `<BBBBfffbxxx` |
| `ItemBanana` | 16 | `uint8_t id(0), owner(1), active(2), pad(3); float x(4), z(8), age(12)` | `<BBBBfff` |
| `ItemPick` | 2 | `uint8_t kart(0)`（0 基槽下标）, `uint8_t box(1)`（0 基箱下标） | `<BB` |
| `ItemHit` | 4 | `uint8_t source(0)`（2 导弹/3 香蕉）, `uint8_t attacker(1)`（0 基槽）, `uint8_t target(2)`（0 基槽）, `uint8_t entity_id(3)` | `<BBBB` |

常量（`items.h` 与 `tickkart_core.c` 导出）：`TC_ITEM_NONE 0`、`TC_ITEM_BOOST 1`、`TC_ITEM_MISSILE 2`、`TC_ITEM_BANANA 3`；`TC_ITEM_MAX_BOXES 16`、`TC_ITEM_MAX_MISSILES 8`、`TC_ITEM_MAX_BANANAS 8`；`TC_FLAG_SPIN 0x10`、`TC_FLAG_SLOW 0x20`。`ItemMissile` 不存速度、不存累计飞行距离（推进用实时 `cfg->MISSILE_SPEED`，支持热重载；无射程上限）；导弹世界 blob 固定 8×20 = 160B，香蕉世界固定 8×16 = 128B（未用槽 `active=0`）；箱子世界 blob 为 N×16B（`track01` 为 16×16 = 256B）。

### 3.5 items 纯函数 API 与行为约束（`items.h` / `items.cpp`）

```c
int tc_items_config_valid(const ItemConfig* cfg);   /* 1=合法，0=非法 */

int tc_items_boxes_step(ItemBox* boxes, int box_n, const KartState* karts, int kart_n,
                        uint8_t active_mask, const ItemConfig* cfg, float dt,
                        ItemPick* out, int out_cap, int* out_n);
int tc_items_fire_missile(ItemMissile* missiles, int cap, uint8_t id, uint8_t owner,
                          const KartState* karts, int kart_n, uint8_t active_mask,
                          const ItemConfig* cfg);
int tc_items_drop_banana(ItemBanana* bananas, int cap, uint8_t id, uint8_t owner,
                         const KartState* karts, int kart_n, const ItemConfig* cfg);
int tc_items_advance(ItemMissile* missiles, int mcap, ItemBanana* bananas, int bcap,
                     KartState* karts, int kart_n, uint8_t active_mask,
                     const ItemConfig* cfg, float dt,
                     ItemHit* out, int out_cap, int* out_n);
void tc_items_apply_hit(KartState* k, float spin_s, float slow_s, float slow_factor, float spin_rate);
```

行为约束（所有函数先校验指针/范围/配置/`dt>0`，非法返回负值且不修改输入；`boxes_step`/`advance` 返回 0 成功）：

- **`tc_items_boxes_step`**：入口设 `*out_n=0`。第 1 步对所有箱：`active==0` 时 `respawn_t -= dt`，`≤ 0` 则 `active=1, respawn_t=0`。第 2 步按 box 下标升序遍历仍 `active` 的箱：在 `active_mask` 内、`karts[i].item == 0` 且本 tick 未被拾取过的车中找 XZ 距离 `≤ PICKUP_RADIUS` 的最近车（平局小下标）；命中则记入 `out`（`kart=i, box=box_idx`）、`box.active=0`、`box.respawn_t=BOX_RESPAWN_S`；每车每次调用最多拾取一箱；`out_cap` 不足时停止记录（已完成的箱状态修改不回滚）。`karts` 只读。
- **`tc_items_fire_missile`**：找 `missiles[0..cap-1]` 中第一个 `active==0` 槽；无空槽返回 **0**（调用方不消费道具、不分配实体 id、不改 blob）；成功返回 **1**，写入：`id, owner, active=1, x=owner.kart.x + sin(yaw)*MISSILE_LAUNCH_FORWARD_M, z=owner.kart.z + cos(yaw)*MISSILE_LAUNCH_FORWARD_M`（车头前向发射点）；目标：在 `active_mask` 内、排除 owner，取进度 `prog = karts[i].laps_done + karts[i].s` 最大的车（= 当前第一名；自己第 1 名时锁第 2 名，平局小下标），写入 `target`（int8 槽下标）；`yaw`：有目标时直接朝锁定目标 `atan2(karts[target].x - x, karts[target].z - z)`（发射即朝目标飞，目标在身后时从车头越过自车射向身后目标），无候选（除 owner 外无活跃车）则 `target=-1` 且 `yaw=owner.yaw`（直线飞行）。`owner` 越界或 `id==0` 返回负值。
- **`tc_items_drop_banana`**：总会成功（返回 1）。放置槽位：统计该 `owner` 的活跃香蕉数，若 `≥ (int)BANANA_MAX_PER_OWNER` 则移除其中 `age` 最大者（平局小下标）腾出该槽；否则取第一个 `active==0` 槽；仍无则移除全场活跃中 `age` 最大者（平局小下标）。写入：`id, owner, active=1, x=owner.kart.x - sin(yaw)*BANANA_DROP_BACK_M, z=owner.kart.z - cos(yaw)*BANANA_DROP_BACK_M, age=0`。
- **`tc_items_advance`**（入口设 `*out_n=0`，`out_cap` 最多 `mcap+bcap` 条）：
  - **导弹**（按数组下标升序，跳过 `active==0`）：若 `target` 越界或不在 `active_mask` 内 → 按与 `fire_missile` 相同规则重新选择目标（`active_mask` 内排除 owner、进度 `(laps_done + s)` 最大、平局小下标），有候选则写入 `target`，无候选置 `target=-1`；若 `target>=0`：`desired = atan2(kt.x - m.x, kt.z - m.z)`，`diff` 归一到 `(-π, π]`，限幅到 `±MISSILE_TURN_RATE·dt` 后 `yaw += clamp`；然后 `x += sin(yaw)·MISSILE_SPEED·dt`、`z += cos(yaw)·MISSILE_SPEED·dt`；若 `target>=0` 且与目标中心距 `≤ MISSILE_HIT_RADIUS` → 命中：`tc_items_apply_hit(&karts[target], MISSILE_SPIN_S, MISSILE_SLOW_S, MISSILE_SLOW_FACTOR, 2π·SPIN_TURNS/MISSILE_SPIN_S)`，记 `out` `{source=2, attacker=owner, target, entity_id=id}`，`active=0`；**导弹无射程/超时失效**（仅命中时 `active=0`，否则持续存在并继续追踪）。
  - **香蕉**（按数组下标升序，跳过 `active==0`）：先 `age += dt`；再按车下标升序扫描 `active_mask` 内的车：**`kart_idx == owner` 永久跳过（永久不伤自己，无免疫计时）**；其他活跃车距离 `≤ BANANA_HIT_RADIUS` → 命中：`tc_items_apply_hit(&karts[kart_idx], BANANA_SPIN_S, BANANA_SLOW_S, BANANA_SLOW_FACTOR, 2π·SPIN_TURNS/BANANA_SPIN_S)`，记 `out` `{source=3, attacker=owner, target=kart_idx, entity_id=id}`，`active=0`，`break`（单枚只命中一辆）。
  - 顺序固定：先处理全部导弹，再处理全部香蕉（香蕉命中判定使用导弹命中后的 karts 状态）。
- **`tc_items_apply_hit`**：`k->speed *= slow_factor`（命中瞬间掉速）；打断 `drift_state=0, drift_t=0, boost_t=0, drift_dir=0, drift_charge=0, slip=0`；`k->spin_t = fmaxf(k->spin_t, spin_s)`、`k->spin_rate = spin_rate`；`old_factor = (k->slow_t > 0) ? k->slow_factor : 1.0f`；`k->slow_factor = fminf(old_factor, slow_factor)`；`k->slow_t = fmaxf(k->slow_t, slow_s)`。

### 3.6 `tickkart_core.c` Lua 绑定（沿用 luaL_checklstring + 精确长度校验 + luaL_error 风格）

新增导出常量：`ITEM_NONE/ITEM_BOOST/ITEM_MISSILE/ITEM_BANANA`（0/1/2/3）、`ITEM_MAX_BOXES=16`、`ITEM_MAX_MISSILES=8`、`ITEM_MAX_BANANAS=8`、`ITEM_BOX_SIZE=16`、`ITEM_MISSILE_SIZE=20`、`ITEM_BANANA_SIZE=16`、`ITEMS_CONFIG_SIZE=64`、`MISSILE_WORLD_SIZE=160`、`BANANA_WORLD_SIZE=128`。`STATE_SIZE` 变为 72（由 `sizeof` 导出）。

| 函数 | 参数（长度校验） | 返回 |
|---|---|---|
| `core.items_config_valid(cfg_blob)` | cfg 64B | boolean |
| `core.items_boxes_step(boxes_blob, box_n, karts_blob, n, active_mask, cfg_blob, dt)` | boxes = box_n×16（box_n 0..16）；karts = n×72；cfg 64 | 新 `boxes_blob`，`picks_blob` = `<B` count + count×`<BB`（kart 0 基, box 0 基） |
| `core.items_fire_missile(missiles_blob, id, owner, karts_blob, n, active_mask, cfg_blob)` | missiles = cap×20（cap 1..8，由长度推断）；karts = n×72；cfg 64 | 新 `missiles_blob`（失败时原样返回），`ok` boolean |
| `core.items_drop_banana(bananas_blob, id, owner, karts_blob, n, cfg_blob)` | bananas = cap×16（cap 1..8）；karts = n×72；cfg 64 | 新 `bananas_blob` |
| `core.items_advance(missiles_blob, bananas_blob, karts_blob, n, active_mask, cfg_blob, dt)` | missiles = cap×20（1..8）；bananas = cap×16（1..8）；karts = n×72；cfg 64 | 新 `missiles_blob`、新 `bananas_blob`、新 `karts_blob`、`hits_blob` = `<B` count + count×`<BBBB`（source, attacker, target, entity_id） |

错误路径一律 `luaL_error`（信息包含函数名与原因）；所有输出 blob 为新建 Lua string。

### 3.7 构建变更

- `simcore/CMakeLists.txt`：`simcore` 静态库源列表加入 `src/items.cpp`；`tests` 可执行加入 `tests/test_items.cpp`。**不**把 `kcp_wrap.cpp`/`ikcp.c` 加入 `simcore` 静态库（服务端 `tickkart_core.so` 已链接 `simcore`，`lua_kcp.so` 已编入 `ikcp.c`，避免重复 `ikcp_*` 符号）。
- `server/luaclib/CMakeLists.txt` 无需改动（`tickkart_core` 链接 `simcore`）；WSL 重新构建 `simcore/build/tests` 与 `server/luaclib/tickkart_core.so`。
- Windows 侧 `native_build/CMakeLists.txt`：启用 C 语言（`project(... C CXX)`），`simcore` DLL 源列表加入 `../simcore/src/items.cpp`、`../simcore/src/kcp_wrap.cpp`（Task 13 新增）、`../server/luaclib/kcp/ikcp.c`，include 加入 `../server/luaclib/kcp`；`native_build/build_windows.ps1` 重编 `TickKart/Assets/Plugins/SimCore/simcore.dll`（含 `items.cpp` 与 `kcp_wrap`/`ikcp`；客户端运行期不跑预测，`SimNative.cs` 检查常量/签名引用一致）。
- `server/deploy/build.sh` 无需改动（`service/` 已递归打包 `rules/items.lua`）。

---

## 4. 规则层与热重载（S3-2/S3-3/S3-8）

### 4.1 `server/service/rules/items.lua`（新增）

Lua 配置表 + 纯函数模块：顶层直接返回含 16 个数值字段、`DRAW` 权重表与函数键的模块表（`require "rules.items"` 后数值字段可直接访问；`CONFIG_FIELDS` 只列 16 个数值字段）：

```lua
return {
  version = 1,
  PICKUP_RADIUS = 2.5, BOX_RESPAWN_S = 3.0,
  MISSILE_SPEED = 55.0, MISSILE_TURN_RATE = 2.2,
  MISSILE_HIT_RADIUS = 1.8, MISSILE_SPIN_S = 1.0, MISSILE_SLOW_S = 1.5,
  MISSILE_SLOW_FACTOR = 0.4, MISSILE_LAUNCH_FORWARD_M = 1.5,
  BANANA_MAX_PER_OWNER = 2.0, BANANA_HIT_RADIUS = 1.6,
  BANANA_SPIN_S = 1.4, BANANA_SLOW_S = 1.5, BANANA_SLOW_FACTOR = 0.3,
  BANANA_DROP_BACK_M = 1.5, SPIN_TURNS = 2.0,
  DRAW = {
    lead  = { boost = 30, missile = 30, banana = 40 },
    mid   = { boost = 35, missile = 35, banana = 30 },
    trail = { boost = 45, missile = 45, banana = 10 },
  },
}
```

模块函数（挂在同一张表上，热重载后经 `hotfix` 重新加载整表；函数逻辑不随文件热重载）：

- 常量：`M.ITEM_NONE/BOOST/MISSILE/BANANA = 0/1/2/3`。
- `M.CONFIG_FIELDS`：§3.3 的 16 个字段名按序。
- `M.validate(cfg)`：校验 §3.3 全部规则 + `cfg.DRAW` 必须含 `lead/mid/trail` 三张表、每张含有限数 `boost/missile/banana` 且均 `≥ 0`、每张和为 `> 0`；成功返回 `true`，失败返回 `nil, err`（与 `race.validate_tuning` 同风格）。
- `M.pack(cfg)`：按 `CONFIG_FIELDS` 顺序 `string.pack("<" .. string.rep("f", 16), ...)` → 64B（调用方保证已校验）。
- `M.pick_segment(rank, n)`：`n <= 1` 或 `rank <= 1` → `"lead"`；`rank >= n` → `"trail"`；否则 `"mid"`。
- `M.roll(cfg, rank, n, rng)`：`rng` 可选（默认 `math.random`，返回 `[0,1)` 均匀浮点）；取 `pick_segment` 对应权重表；`total = boost + missile + banana`；`r = rng() * total`；按 **boost → missile → banana** 顺序累加区间：`r < boost` → 1，`r < boost+missile` → 2，否则 3（权重为 0 的项不落入）。
- `M.make_boxes_blob(item_boxes)`：1 基 `item_boxes` 数组 → `N × 16B`（`<fffBxxx`：`x, z, respawn_t=0, active=1`）。

### 4.2 `config.lua` 新增常量

`ITEMS_PATH = "service/rules/items.lua"`（相对 `server/` 运行目录，与 `TUNING_PATH` 同款）。

### 4.3 `hotfix.lua` 双通道

保留 tuning 通道全部接口/消息/日志/校验/轮询语义不变；新增同构的 **items 通道**：

| 项 | tuning（不变） | items（新增） |
|---|---|---|
| 路径 | `cfg.TUNING_PATH` | `cfg.ITEMS_PATH` |
| 校验 | `race.validate_tuning` | `items.validate` |
| 订阅命令 | `subscribe` / `unsubscribe` | `subscribe_items` / `unsubscribe_items` |
| 推送消息 | `tuning_update` | `items_update` |
| 立即重读命令 | `reload` → `true, current` 或 `false, err` | `reload_items` → `true, current` 或 `false, err` |
| 启动日志 | `TUNING_LOAD version=1 max_speed=<g>` | `ITEMS_LOAD version=1 missile_speed=<g> box_respawn_s=<g>` |
| 重载成功 | `TUNING_RELOAD version=%d max_speed=%g` | `ITEMS_RELOAD version=%d missile_speed=%g box_respawn_s=%g` |
| 重载失败（保留旧值） | `TUNING_RELOAD_FAIL err=<err>` | `ITEMS_RELOAD_FAIL err=<err>` |
| 启动加载失败 | `error("TUNING_LOAD_FAIL: " .. err)` | `error("ITEMS_LOAD_FAIL: " .. err)` |

- 内容指纹（`last_content`）各自独立；内容未变且非强制时跳过；1 s 轮询同时检查两个文件，任一失败不影响另一通道；推送 `skynet.send(addr, "lua", msg, current)`。
- 订阅登记按通道分开保存订阅者；同一房间地址可同时订阅两个通道；`main.lua` 无需改动（`hotfix` 已启动）。

---

## 5. 服务端房间集成（S3-1/3/4/5/6/8）

### 5.1 状态与生命周期（`room.lua`）

- 启动（`skynet.start`）：`local items = require "rules.items"`；`track` 加载后保存 `track_boxes = tk.item_boxes`（1 基）；`current_items = skynet.call("hotfix", "lua", "subscribe_items")`；`items_blob = items.pack(current_items)`。
- `dispatch` 新增 `items_update`：`local t = ...`；`type(t) == "table"` 时更新 `current_items = t`、`items_blob = items.pack(t)`，打日志 `ROOM_ITEMS_UPDATE key missile_speed=%g box_respawn_s=%g`；下一 tick 生效。
- `quit_room`：追加 `skynet.call("hotfix", "lua", "unsubscribe_items")`（与 tuning 同理）。
- 比赛运行态新增变量（`clear_race_data` 重置）：`boxes_blob`、`missiles_blob`、`bananas_blob`、`prev_item_btn = {}`、`next_entity_id = 1`、`evt_seq = 0`。
- `maybe_start`（进入 Racing 时）：`boxes_blob = items.make_boxes_blob(track_boxes)`（16×16 = 256B）；`missiles_blob = string.rep("\0", 160)`；`bananas_blob = string.rep("\0", 128)`；`prev_item_btn = {}`；`next_entity_id = 1`；`evt_seq = 0`。
- `finish_race`（在构造/广播 `race_end` 之前）：清空道具世界 —— `boxes_blob = string.rep("\0", #boxes_blob)`（256B）、`missiles_blob = string.rep("\0", 160)`、`bananas_blob = string.rep("\0", 128)`；对每辆车 `item=0, spin_t=0, spin_rate=0, slow_t=0, slow_factor=1`；`prev_item_btn = {}`。之后 coasting 分支快照自然为空世界（`box_mask=0`、无实体）。
- 观战/离线/离开/完赛：沿用 S2 `abandoned`/`finished`/`spectator` 逻辑；不发道具事件给 `m.offline == true` 的成员。

### 5.2 tick 流程与道具阶段（Racing 分支，顺序固定）

`ev_tick = tick_count + 1`（本 tick 编号）；`ev_list = {}`；`active_mask`：对每个 slot `i`（1 基）`bit(i-1) = 1` 当且仅当 `not abandoned[i] and not finished[i]`（取 tick 开始时的完赛/放弃状态）。

1. **输入/旧名次**（S2 原逻辑）：记录 `old_rank`；写 `karts[i].last_input_tick = slot_input[i].tick`；构造 `eff_inputs`（finished 槽用 `coast_input()`）。
2. **道具使用阶段（`sim_step` 之前）**：按 slot 升序对每个 `i`：
   - 触发条件全部满足：`active_mask` 位 `i-1` 为 1；`prev_item_btn[i] ~= true`（按下边沿）；`(eff_inputs[i].buttons & 2) ~= 0`；`(karts[i].item or 0) ~= 0`；`(karts[i].spin_t or 0) <= 0`（打转中不可用）。
   - `item == 1`（Boost）：`karts[i].item = 0`；`karts[i].drift_state = 2`；`karts[i].boost_t = current_tuning.BOOST_TIME`；`karts[i].drift_t = 0`；`karts[i].drift_dir = 0`（保留 `drift_charge`）；记事件 `{type=ITEM_USE, slot=i-1, a=1, b=0}`。
   - `item == 2`（Missile）：分配 `eid = next_entity_id`；调 `core.items_fire_missile(missiles_blob, eid, i-1, race.pack_karts(karts,n), n, active_mask, items_blob)`；`ok == true` 时采用新 `missiles_blob`、`karts[i].item = 0`、`next_entity_id = next_entity_id % 255 + 1`、记事件 `{type=ITEM_USE, slot=i-1, a=2, b=eid}`；`ok == false`（导弹槽满 8）保留道具、不产生事件、不消耗 id。
   - `item == 3`（Banana）：分配 `eid = next_entity_id` 并推进；调 `core.items_drop_banana(bananas_blob, eid, i-1, race.pack_karts(karts,n), n, items_blob)`；采用新 `bananas_blob`、`karts[i].item = 0`、记事件 `{type=ITEM_USE, slot=i-1, a=3, b=eid}`。
   - 本阶段末尾对**所有槽**统一更新 `prev_item_btn[i] = (((eff_inputs[i] and eff_inputs[i].buttons) or 0) & 2) ~= 0`（含 inactive/finished 槽，防止松键重放两连发）。
   - 说明：Boost 道具在下一 tick 由 `sim_step` 的 Boost 分支扣减 `boost_t` 并施加推力；本 tick `sim_step` 中 `drift_state==2` 的 Boost 推力与极速立即生效。
3. **物理推进**：`core.sim_step(race.pack_karts(karts,n), race.pack_inputs(eff_inputs,n), n, track_blob, tuning_blob, cfg.TICK_DT)` → `race.unpack_karts`。
4. **tick 计数/时间**（S2 原逻辑）：`tick_count = tick_count + 1`、`ms`、`last_now_ms = ms`。
5. **圈/完赛/名次**（S2 原逻辑）：`lap_events` → `mark_finishes` → finished 槽 `flags |= 8` → `rank_karts` → `rank_changes`。
6. **道具箱阶段（sim 后）**：调 `boxes_blob, picks = core.items_boxes_step(boxes_blob, #track_boxes, race.pack_karts(karts,n), n, active_mask, items_blob, cfg.TICK_DT)`；逐条解析 picks（0 基 kart/box 下标，条内顺序即 C 侧生成顺序）：`rank = karts[ki+1].rank`（本 tick 最新名次，缺省 `ki+1`）；`it = items.roll(current_items, rank, n)`；`karts[ki+1].item = it`；记事件 `{type=ITEM_GET, slot=ki, a=box_idx+1, b=it, c=0}`。
7. **道具推进/命中阶段**：调 `missiles_blob, bananas_blob, kblob, hits = core.items_advance(missiles_blob, bananas_blob, race.pack_karts(karts,n), n, active_mask, items_blob, cfg.TICK_DT)`；`karts = race.unpack_karts(kblob, n)`；逐条解析 hits：记事件 `{type=HIT, slot=target, a=source, b=attacker, c=entity_id}`。
8. **S2 事件广播**（原逻辑）：lap/finish `broadcast`、`rank_changes` 非空时广播 `rank_change`。
9. **道具事件发送**：对 `ev_list` 按生成顺序：`evt_seq = evt_seq % 65535 + 1`；`bytes = race.pack_event(type, evt_seq, ev_tick, slot, a, b, c)`；日志：
   - `ROOM_EVENT item_get slot=%d box=%d item=%d`
   - `ROOM_EVENT item_use slot=%d item=%d entity=%d`
   - `ROOM_EVENT hit slot=%d source=%d attacker=%d entity=%d`
   然后对每个 `not m.offline` 的成员 `skynet.send("kcp_rt", "lua", "send", m.token, bytes)`（`m.token` 即 KCP token/hash）。
10. **快照**：`send_snapshot()`（v3，§5.3）。
11. **完赛/超时判定**（S2 原逻辑）：`all_finished` → `finish_race("all_finished", last_finish_time_ms(), cfg.FINISH_COAST_S)`；`ms >= RACE_TIMEOUT_S*1000` → `finish_race("timeout", ms)`；否则 `next_tick()`。
12. **coasting 分支**：沿用 S2（全零输入 `sim_step`、unpack、finished 槽 `flags|=8`、tick 计数、`send_snapshot()`、倒计时结束回 `clear_race_data`）；此时道具世界已清空，快照为 `box_mask=0`、无实体；不产生道具事件。

### 5.3 快照 v3 组包（`send_snapshot` / `race.pack_snapshot_karts`）

载荷：`u32 tick, u8 n, n × SnapshotKart(31B), u16 box_mask, u8 n_missiles, n_missiles × SnapshotMissile(14B), u8 n_bananas, n_bananas × SnapshotBanana(10B)`，小端。

- `pack_snapshot_karts(karts, n, charge_time)`（`race.lua`）：31B `<BfffffI4BBBBBB`：`id, x, y, z, yaw, speed, last_input_tick, laps_done, rank, drift_state, flags, drift_charge(charge_byte 0..255), item`；写入 `flags` 前重算：`(k.flags & ~0x30) | (spin_t>0 ? 0x10 : 0) | (slow_t>0 ? 0x20 : 0)`（保证命中当 tick 快照立即带位）。
- `box_mask`：遍历 `boxes_blob` 第 `k` 箱（0 基）偏移 `k*16 + 12` 的 `active` 字节，为 1 则置 `bit k`（`N ≤ 16`）；无比赛/空 blob 时为 0。
- 导弹列表：遍历 `missiles_blob` 的 8 个槽（20B），`active != 0` 的按槽序 append `<BBfff`（`id, owner, x, z, yaw`）。香蕉列表：遍历 `bananas_blob` 的 8 个槽（**16B**），`active != 0` 的按槽序 append `<BBff`（`id, owner, x, z`）。
- 最坏载荷 5 + 4×31 + 2 + 1 + 8×14 + 1 + 8×10 = **325B**；加 16B 包头与 ch0 类型字节共 342B < 512（`udp_rt MAX_PKT`）。
- `udp_rt` 包头 `VER` 同步改为 **3**。

### 5.4 `rules/race.lua` 更新

- `make_karts`：每车新增 `item = 0, spin_t = 0, spin_rate = 0, slow_t = 0, slow_factor = 1`。
- `pack_karts / unpack_karts`：改为 72B：`<BfffffI4ffffBBBBBHHfbBffff`（在 S2 末尾追加 `item, spin_t, spin_rate, slow_t, slow_factor`；缺省 `item=0, spin_t=0, spin_rate=0, slow_t=0, slow_factor=1`；unpack 返回表包含新字段）。
- 常量：`M.EVENT_ITEM_GET = 1`、`M.EVENT_ITEM_USE = 2`、`M.EVENT_HIT = 3`。
- `M.pack_event(type, seq, tick, slot, a, b, c)`：12B `<BBBBHI4BB`（`type, a, b, c, seq(u16), tick(u32), slot, pad=0`；`seq` 取 `seq % 65536`）。

### 5.5 KCP 服务端接入

- `udp_rt.lua`：`VER = 3`；ch0 `t == 0`（HELLO）处理成功后 `skynet.send("kcp_rt", "lua", "ensure", th)`；ch1 现有 `feed` 逻辑不变（需 BIND）。
- `kcp_rt.lua`：
  - 新增 `ensure(th)`：`SESS[th]` 不存在且 `TOKENS[th]` 存在时 `new_session(th)` 并写入 `SESS[th]`；创建失败保持现状。
  - `send(th, bytes)`：`SESS[th]` 不存在且 `TOKENS[th]` 存在 → 先 `new_session(th)` 再发送（懒建，兼容事件早于 HELLO 到达；首个数据包可能因 `udp_rt` 尚无 BIND 被丢弃，由 KCP 重传补发）；仍无会话时打 `KCP_SEND_NO_SESSION th` 并返回（仅 token 未注册或会话创建失败）。
- `agent.lua`：`kcp_msg` 保持 S1 回环（`body:reverse()` 经 `kcp_rt.send` 发回）以兼容 `tools/bot --kcp-test` 回归；S3 不用该上行通道承载业务（事件仅服务端下行）。

### 5.6 `rules/items.lua` 热重载生效点

- tick 中 `current_items`/`items_blob` 在下一 tick 生效：导弹推进速度、转向速率、命中半径、打转/减速时长与倍率、香蕉上限/半径/偏移、拾取半径、每 tick 重生扣减量（`BOX_RESPAWN_S` 仅在重生赋值时读取）。
- 已施加到车辆的 `spin_t/spin_rate/slow_t/slow_factor` 不回改；已存在的箱 `respawn_t` 不回改。

---

## 6. 协议 v3（S3-6）

### 6.1 常量与包头（`simcore/include/simcore/protocol.h`、`TickKart/Assets/Scripts/Net/Protocol.cs` 同步）

- `TC_VERSION = 3`；包头 16B 结构不变（`magic u16, version u8, channel u8, seq u32, ack u32, token_hash u32`）。
- 通道：ch0 不可靠（HELLO/INPUT/SNAPSHOT 类型字节 0/1/2 不变）；ch1 KCP（上行 feed、下行服务端事件）。
- `TC_KART_WIRE_SIZE = 31`；`TC_ITEM_MAX_BOXES = 16`；`TC_ITEM_MAX_MISSILES = 8`；`TC_ITEM_MAX_BANANAS = 8`；`TC_MISSILE_WIRE_SIZE = 14`；`TC_BANANA_WIRE_SIZE = 10`；`TC_EVENT_SIZE = 12`。
- 事件类型：`TC_EVT_ITEM_GET = 1`、`TC_EVT_ITEM_USE = 2`、`TC_EVT_HIT = 3`。

### 6.2 快照 v3

- `SnapshotKart`（31B，pack(1)）：S2 的 30B 字段顺序不变，末尾追加 `uint8_t item;`（0..3）。
- `SnapshotMissile`（14B）：`uint8_t id, owner; float x, z, yaw;`（Lua `<BBfff`）。
- `SnapshotBanana`（10B）：`uint8_t id, owner; float x, z;`（Lua `<BBff`）。
- 快照 payload：`u32 tick, u8 n, n×SnapshotKart(31B), u16 box_mask, u8 n_missiles, n_missiles×SnapshotMissile(14B), u8 n_bananas, n_bananas×SnapshotBanana(10B)`。
- 解码容错：`n > 255` 或超调用方容量、`n_missiles > 8`、`n_bananas > 8`、长度不足均返回失败（`-1`）；`len ≥ need` 即可（`need = 5 + n×31 + 2 + 1 + n_missiles×14 + 1 + n_bananas×10`）。

### 6.3 事件（12B）

`TcEvent`（pack(1)，`<BBBBHI4BB`）：`uint8_t type; uint8_t a; uint8_t b; uint8_t c; uint16_t seq; uint32_t tick; uint8_t slot; uint8_t pad;`（`pad=0`）。

| type | 名称 | `slot` | `a` | `b` | `c` |
|---|---|---|---|---|---|
| 1 | `item_get` | 拾取者 slot | 箱 id（1 基） | 获得道具（1/2/3） | 0 |
| 2 | `item_use` | 使用者 slot | 道具（1/2/3） | 实体 id（Boost 为 0） | 0 |
| 3 | `hit` | 被击中者 slot | 命中来源道具（2/3） | 攻击者 slot | 实体 id |

### 6.4 C ABI（`protocol.h`）

```c
int tc_encode_snapshot(uint8_t* out, int cap, uint32_t tick,
                       const SnapshotKart* karts, int n,
                       uint16_t box_mask,
                       const SnapshotMissile* missiles, int n_missiles,
                       const SnapshotBanana* bananas, int n_bananas);
int tc_decode_snapshot(const uint8_t* in, int len, uint32_t* tick,
                       SnapshotKart* karts, int* out_n,      /* *out_n 入口=容量，出口=实际数量 */
                       uint16_t* box_mask,
                       SnapshotMissile* missiles, int* out_missiles, /* 入口=容量(≤8) */
                       SnapshotBanana* bananas, int* out_bananas);   /* 入口=容量(≤8) */
int tc_encode_event(uint8_t* out, int cap, const TcEvent* ev);
int tc_decode_event(const uint8_t* in, int len, TcEvent* out);
```

编码返回写入字节数，缓冲区不足/参数非法/数量越界返回 `-1`；`tc_decode_event` 要求 `len >= 12` 并返回 12。

### 6.5 黄金样本（`shared/vectors/golden.json`）

- `header`、`input` 样本保持不变。
- `snapshot` 更新为 v3 样本：`tick=7`；kart `id=1, x=1.5, y=0, z=-2, yaw=0.5, speed=3, last_input_tick=6, laps_done=1, rank=2, drift_state=1, flags=1, drift_charge=128, item=2`；`box_mask=5`；1 枚导弹 `{id=7, owner=0, x=4.0, z=5.0, yaw=1.25}`；1 根香蕉 `{id=8, owner=1, x=-3.0, z=2.5}`。hex 由实现时脚本按协议布局 `struct.pack` 生成写入（并与 C++ 编码输出对拍）。
- 新增 `event` 样本：`{type=2, a=2, b=7, c=0, seq=9, tick=42, slot=1, pad=0}`，hex `"0202070009002a0000000100"`。
- `simcore/tests/test_protocol.cpp` 与 `TickKart/Assets/Tests/EditMode/ProtocolGoldenTests.cs` 同步更新（快照/事件往返 + 黄金 + static_assert）。

### 6.6 C# `Protocol.cs` 同步

- `Version = 3`、`KartWireSize = 31`、`KartState` 增 `byte Item`；`EncodeSnapshot`/`DecodeSnapshot` 升级为 v3 签名（新增 `box_mask`、`SnapshotMissile[]`、`SnapshotBanana[]` 及共用小端读写）；新增 `EventWireSize = 12`、`EvtItemGet/EvtItemUse/EvtHit` 常量、`struct TkEvent { byte Type, A, B, C; ushort Seq; uint Tick; byte Slot, Pad; }` 与 `DecodeEvent`（长度不足返回 false）。

---

## 7. 客户端（S3-3/4/5/6/7）

### 7.1 KCP 通道（S3-6）

- **复用 `ikcp.c` 编入 `simcore.dll`**：新增 `simcore/include/simcore/kcp_wrap.h` + `simcore/src/kcp_wrap.cpp`（C ABI，经 `WINDOWS_EXPORT_ALL_SYMBOLS` 自动导出），在 `native_build/CMakeLists.txt` 中启用 C 语言并把仓库唯一一份 `server/luaclib/kcp/ikcp.c`（`ikcp.h` 同目录）与 `kcp_wrap.cpp` 编入 `simcore.dll`；**不**编入 `simcore` 静态库（避免服务端 `tickkart_core.so` 与 `lua_kcp.so` 重复 `ikcp_*` 符号）。包装参考 `lua_kcp.c` 的输出队列方式（`ikcp_setoutput` 回调把待发包收集到动态数组），接口：

```c
void* tc_kcp_create(uint32_t conv);                 /* 默认 MTU 480；失败返回 NULL */
void  tc_kcp_destroy(void* h);
void  tc_kcp_nodelay(void* h, int nd, int iv, int rs, int nc);
void  tc_kcp_wndsize(void* h, int snd, int rcv);
void  tc_kcp_setmtu(void* h, int mtu);
int   tc_kcp_send(void* h, const void* data, int len);   /* 0 成功 / <0 失败 */
int   tc_kcp_input(void* h, const void* data, int len);  /* 忽略返回值（不可靠链路常态） */
void  tc_kcp_update(void* h, uint32_t now_ms);
int   tc_kcp_recv(void* h, void* out, int cap);       /* >0 消息长度 / 0 无完整消息 / <0 缓冲不足 */
int   tc_kcp_take_output(void* h, void* out, int cap); /* 按序取出一条待发 KCP 包长度；0=取完 / <0 缓冲不足 */
int   tc_kcp_wait_snd(void* h);
```

- **新 `Net/KcpChannel.cs`**（P/Invoke `simcore.dll`）：
  - `void Open(uint conv, Action<byte[]> sendPacket)`：`conv = token`（= tokenHash）；创建会话并 `nodelay(1, 10, 2, 1)`、`wndsize(256, 256)`、MTU 480（保证 ch1 上行包 + 16B 头 ≤ 512）；接收缓冲 ≥ 2048；保存 `sendPacket` 回调。
  - `void Input(byte[] packet)`：把 UDP 解出的 KCP 负载喂入 `tc_kcp_input`。
  - `void Update(double nowSec)`：每帧以毫秒时间戳（`(uint)(nowSec*1000)`）调 `tc_kcp_update`；循环 `tc_kcp_take_output` 取包回调 `sendPacket(byte[])`；循环 `tc_kcp_recv`（>0 时取前 N 字节触发 `OnMessage`）。
  - `bool Send(byte[] message)`：上层入队一条消息（`tc_kcp_send`；输出包在后续 `Update` 取出）；供回环测试/可选上行使用。
  - `void Close()`：销毁原生会话并清状态（幂等）。
  - `event Action<byte[]> OnMessage`：每收到一条完整可靠消息（服务端一条 12B 事件 = 一条 KCP 消息）触发一次。
- **`Net/UdpRt.cs`**：
  - `Poll`：`h.TokenHash == _tokenHash` 时：`ChUnreliable` 走原快照逻辑；`ChKcp` 且 `n > HeaderSize` → 新回调 `OnKcpPacket`（或等价事件）传出 KCP 负载（不计入 `RxBad`，可加 RxKcp 计数）；其他通道/其他 token 仍 `RxBad++`。
  - 新 `SendKcp(byte[] kcpPacket, double nowSec)`：`包 = EncodeHeader(ChKcp, ++_seqOut, LastServerSeq, _tokenHash) + kcpPacket`，经 `SendRaw(pkt, nowSec, true)`（经过 NetSimulator 的 delay/loss 注入与 Tx 计数）。
  - `UdpRt.Open(...)` 先 `SendHello()`（ch0 HELLO）；服务端收到 HELLO 即建 KCP 会话（§5.5）。
- **`SimNative.cs`**：客户端运行期不调用 `sim_step`；重编 `simcore.dll` 后确认 `SimNative` 常量/签名引用一致（若仅有旧尺寸常量硬编码则同步为 72B 相关）。

### 7.2 数据与渲染（S3-1/4/5）

- **`TrackData.cs`**：v2（§2.4）；`ItemBoxes` 供 `ItemVisual` 使用。
- **`SnapshotBuffer.cs`**：`SampledKart` 新增 `byte Item`（离散字段，与 Rank 等一样取较早帧 `a`）。
- **`Game/ItemVisual.cs`（新增）**：
  - `Init(TrackData track)`：按 `track.ItemBoxes` 为每箱创建实例；模型 `Resources.Load<GameObject>("Props/ItemBox")`，缺失时程序化占位（立方体/球）；位置 `(x, 0, z)`（y 适当抬高）。每箱保存 id 与实例引用。
  - `ApplySnapshot(ushort boxMask, SnapshotMissile[] missiles, SnapshotBanana[] bananas, Protocol.KartState[] karts, float timeSec)`：道具箱 `active[k] = (boxMask & (1<<k)) != 0`，显示/隐藏并做自转 + 上下浮动（纯视觉，客户端本地时间）；导弹按 `id` 复用最多 8 个实例池（位置 `(x, Alt, z)`、朝向 `yaw`；模型前向对齐 +Z，若导入模型轴向不同在此修正；缓存最新 `karts` 中非 owner 车的 `(Id, X, Z)` 供俯冲判定）；香蕉按 `id` 复用最多 8 个实例池（位置 `(x,0,z)`）；快照未出现的实体隐藏（导弹命中消失后隐藏并回收实例状态）。
  - 导弹高度梯形曲线（纯客户端视觉，服务端与协议 v3 仍是 2D 不含 y；协议亦不含 target，以距最近非 owner 车的 XZ 距离近似「将要命中」）：常量 `MissileCruiseAltitude = 2.2f`（巡航高度，明显高于车顶 ≈0.65 m）、`MissileLowAltitude = 0.8f`（发射/俯冲低高度，离地悬空不贴地）、`MissileClimbSpeed = 5.0f` m/s、`MissileDiveSpeed = 20.0f` m/s、`MissileDiveDist = 8.0f` m、`MissileDiveReleaseDist = 12.0f` m。新导弹首次出现时 `Alt = MissileLowAltitude`、`Diving = false`（车头低处）；每帧 `Tick` 取该导弹到所有非 owner 车的最小 XZ 距离 `d`：`!Diving && d <= MissileDiveDist` → `Diving = true`；`Diving && d > MissileDiveReleaseDist` → `Diving = false`（迟滞防抖）；目标高度 `Diving ? MissileLowAltitude : MissileCruiseAltitude`，`Alt` 以 `目标高于 Alt ? MissileClimbSpeed : MissileDiveSpeed` 用 `MoveTowards` 线性逼近。效果：发射后上升 → 2.2 m 巡航平顶 → 将要命中时俯冲下降 → 若目标扭开未命中（导弹飞过、距离再次拉开）重新上升 → 再次接近再俯冲；渲染 transform 用 `(x, Alt, z)`。
  - `Clear()`：隐藏全部箱子/导弹/香蕉并清池与高度状态（`race_start` 重置、`race_end`、回 `Ready`、断线清理时调用）。
  - `Tick(float timeSec, float dt)`（每帧由 `NetworkRunner.Update` 调用）：推进箱子自转/浮动（缓存最新 boxMask）与全部活跃导弹的 `Alt` 梯形高度动画（`ApplySnapshot` 仅更新实体位置/显隐与高度判定所需缓存；无新快照时也持续动画）。
- **`Resources/Props/`（新增 4 个 prefab，由 BlueFlash FBX 桥接）**：`ItemBox.prefab`（`Art/Props/BlueFlash/ItemBox.fbx`）、`Missile.prefab`（`Missile.fbx`）、`BananaPeel.prefab`（`BananaPeel.fbx`）、`BoostItem.prefab`（`BoostItem.fbx`）；通过 Unity MCP/编辑器脚本创建（沿用现有 Karts/Characters prefab 桥接方式与占位材质 `PlaceholderLit.mat`）。`BoostItem` 预留给 S6 正式道具图标/可选 HUD 图标，S3 HUD 不强制使用。
- **`Game/KartView.cs`**：Boost 尾焰占位色块 —— 在 `Create` 时于车尾挂默认隐藏的橙色小方块/Quad 子物体；`Apply` 时根据 `flags` bit1（或 `driftState == 2`）启用/禁用（本机与其他车均显示）。命中打转/减速由服务端 yaw 自转 + 速度下降经插值呈现，不额外做假动作。

### 7.3 HUD（S3-7）

- **`UiModels.cs` `HudModel`** 新增：`byte ItemHeld`（0..3）、`string ItemToast`、`float ItemToastRemaining`（秒，>0 显示）、`bool Spinning`、`bool Slowed`。
- **`Hud.cs`**（IMGUI）：
  - 底部中央**道具槽**（约 96×96 px 方框，屏幕下方居中、避开右下速度表与左上/右上信息）：空槽深灰暗框；有道具时高亮边框 + 颜色块（加速=橙、导弹=红、香蕉=黄）+ 中文名（加速/追踪导弹/香蕉）+ 键位提示 `[Z]`；观战时显示当前观战目标所持道具且不显示 `[Z]`。
  - 命中状态提示：`Spinning` 时道具槽附近显示「失控！」，`Slowed` 时显示「减速中」。
  - 事件 toast：`ItemToast`（如「获得 加速」「使用了 追踪导弹」「被 追踪导弹 命中！」「被 香蕉 命中！」），`ItemToastRemaining > 0` 时在道具槽上方居中显示，约 2 s 淡出（由 `NetworkRunner` 每帧按 dt 递减）。
- **`HudMath.cs`**：新增纯函数 `ItemDisplayName(byte item)`（0=""、1="加速"、2="追踪导弹"、3="香蕉"）等可测辅助；EditMode 断言名称映射。
- **`LocalInput.cs`**：确认 Z 键映射 `Buttons |= 2`（S2 已实现），无需功能改动。

### 7.4 `NetworkRunner.cs` 集成

- 生命周期：在 `_udp.Open(...)` 之后创建并 `_kcp.Open(_tokenHash, send => _udp.SendKcp(send, NowSec))`，接线 `_udp.OnKcpPacket += pkt => _kcp.Input(pkt)`、`_kcp.OnMessage += HandleKcpMessage`；`OnSession`/`OnRaceStart` 重开 `_udp` 处同步重建 `_kcp`；`CloseAll`/断线清理时关闭 `_kcp` 并 `_itemVisual.Clear()`。
- 每帧 `Update`：`_kcp.Update(nowSec)`；`_itemVisual` 刷新（快照到达时 `ApplySnapshot`，否则 `TickIdle`）；toast 计时递减。
- `HandleKcpMessage(byte[] payload)`：`Protocol.DecodeEvent` 成功 → 打日志 `[TK] ITEM_EVENT type=%d seq=%d tick=%d slot=%d a=%d b=%d c=%d`；按事件生成 toast（本机 `slot` 对应的 `item_get`/`item_use`/`hit`）；解码失败打告警。
- `HandleSnapshot`：`Protocol.DecodeSnapshot` v3 → `_buf.Push`（`SampledKart.Item`）；保存最新 `boxMask/missiles/bananas` 并调用 `_itemVisual.ApplySnapshot`。
- `SyncModels`：`model.ItemHeld = 本机（或观战目标）采样 Item`；`model.Spinning = (Flags & 0x10) != 0`；`model.Slowed = (Flags & 0x20) != 0`。
- 清理：`race_start`/`race_end`/回 `Ready`/断线时 `_itemVisual.Clear()` 并清实体缓存与 toast。
- 自动驾驶（`autopilot=true`）：持有道具且未打转时，延迟约 0.5 s（15 tick）通过 `_input.SetDrive(steer, throttle, brake, 2)` 发一帧 Z 脉冲（下一帧恢复 0），用于 4 人自动整局验收；手动模式由 Z 键控制。

### 7.5 客户端日志与验收可观测性

- 事件日志统一前缀 `[TK] ITEM_EVENT ...`（字段顺序同事件结构）；快照相关沿用现有 `[TK]` 日志风格（可加道具槽/箱掩码简略日志，不强制）。

---

## 8. 测试与验收（S3 DoD，S3-8）

### 8.1 单元测试

- **C++ gtest（`simcore/tests/`）**：
  - `test_items.cpp`（新增）：
    - 配置校验（合法/缺字段/负数/倍率越界/`BANANA_MAX_PER_OWNER` 非整数或越界）。
    - 箱子：拾取半径边界（=半径命中、略大于不命中）；`active_mask` 排除不拾取；非空槽不拾取且箱不冷却；两车争一箱取最近（平局小下标）；一车一 tick 仅拾一箱（箱下标升序）；冷却精确（`BOX_RESPAWN_S` 恰好重生；重生当 tick 可再拾取）；结构体尺寸断言（`ItemConfig 64 / ItemBox 16 / ItemMissile 20 / ItemBanana 16`）。
    - 导弹：空槽发射成功/满槽返回 0 不修改；发射位置前向偏移；目标选择（除自己外进度 `(laps_done+s)` 最大的活跃车；自己第 1 名时锁第 2 名；排除自身与非活跃；跨圈进度最大正确；平局小下标；除自己外无活跃车时 `target=-1`）；追踪：直线目标必中；目标横向急移/急弯超出转向速率可甩掉（甩开后导弹仍存在并继续追踪，**无射程/超时失效**，超长飞行 tick 后仍在）；目标失效（完赛/不再 active）下一 tick 重锁当前最前其他活跃车，无候选转直线且不消失；单目标（非锁定车穿过不触发）；命中效果数值（`speed×0.4`、`spin_t=1.0`、`spin_rate=2π·2/1.0`、`slow_t=1.5`、`slow_factor=0.4`、漂移/Boost/集气槽/侧滑清零、hit 事件字段）。
    - 香蕉：放置位置后向偏移；放置者永久不触发（多 tick 后仍不触发，无免疫计时字段）；他车立即触发；半径边界；单车上限 2（放第 3 个移除该车主最旧）；全局上限 8（移除全局最旧）；单枚只命中一辆；命中效果（`×0.3`、spin 1.4、`spin_rate=2π·2/1.4`、slow 1.5、`slow_factor=0.3`）；`age` 步进。
    - 命中叠加：先香蕉后导弹 → factor 0.3 / slow_t 1.5；先导弹后香蕉 → 仍 0.3 / 1.5；重复命中 `spin_t` 取 max（香蕉 1.4 s 优先于导弹 1.0 s）。
  - `test_sim.cpp`（更新/追加）：S2 既有用例在默认新字段（item=0、spin=0、slow_t=0、slow_factor=1）下全部保持通过；新增：打转期间 yaw 按 `spin_rate·dt` 匀速转、漂移键无效、漂移/Boost 被打断；`slow` 期间极速上限 = `MAX_SPEED×slow_factor`（与 Boost 叠加取较小）；命中瞬间 `speed×factor` 生效；`spin_t`/`slow_t` 到期恢复且 `slow_factor` 回 1.0；flags bit4/bit5 置位与清除；**减速/打转期间左右移动失效**（`slow_t > 0` 时任意 steer 不改变 yaw、不能进入漂移蓄力；打转时 yaw 仍按 `spin_rate` 自转；`slow_t` 归零后 steer 恢复生效）；`static_assert(sizeof(KartState)==72)`。
  - `test_protocol.cpp`（更新）：v3 快照往返 + 黄金（含多条/零条实体、`box_mask` 全 1/0）；事件往返 + 黄金；解码非法长度/超容量返回 -1；`static_assert(sizeof(SnapshotKart)==31 / SnapshotMissile==14 / SnapshotBanana==10 / TcEvent==12)`。
- **Lua 单测（`server/test/`）**：
  - `test_items.lua`（新增）：`items.validate` 成功/各类失败；`items.pack` 64B 与字段顺序；`pick_segment` 各名次/人数；`roll` 分布统计（固定种子或 20000 次大样本，各段三项比例落在权重 ±2% 内）；权重为 0 的项不出现；`make_boxes_blob` 长度与 active=1。
  - `test_race.lua`（更新）：72B `pack/unpack_karts` 往返（新字段缺省与显式值）；`pack_snapshot_karts` 31B 与 flags bit4/5 派生；`pack_event` 12B 布局与 seq 截断。
  - `test_track.lua`（更新）：v2 `item_boxes` 校验与返回值。
  - `test_hotfix.lua`（更新）：items 通道 `reload_items` 成功/失败（非法数值/语法错误/缺字段）推送计数与旧值保留；与 tuning 通道互不影响；结束时恢复原文件。
  - `test_core.lua`（更新）：`STATE_SIZE==72`；`items_config_valid`、`items_boxes_step`、`items_fire_missile`、`items_drop_banana`、`items_advance` 基本往返与长度错误抛错。
  - `test_room_items.lua`（新增，集成）：stub `udp_rt`/`hotfix`/`room_mgr` 与 `kcp_rt`（捕获 `send(th, bytes)`；对应 `server/test/test_stub_hotfix.lua`/`test_stub_udp.lua`/`test_stub_kcp.lua`/`test_stub_room_mgr.lua` 四个测试服务），4 成员 ready 进入 Racing 后驱动输入前进/使用道具，断言日志出现 `ROOM_EVENT item_get`、`ROOM_EVENT item_use`、`ROOM_EVENT hit`，捕获到的 12B 事件 `seq` 连续且字段与日志一致，且热重载后 `ROOM_ITEMS_UPDATE` 生效。
- **C# EditMode（`TickKart/Assets/Tests/EditMode/`）**：
  - `ProtocolGoldenTests.cs`：v3 快照 + 事件黄金、往返、非法输入。
  - `SnapshotBufferTests.cs`：`Item` 离散字段取较早帧；位置/朝向插值不受影响。
  - `TrackDataTests.cs`：v2 `item_boxes` 解析、v1 拒绝、非法项拒绝。
  - `HudMathTests.cs`：`ItemDisplayName` 映射（0..3）。
  - 新增 `KcpChannelTests.cs`：两个 `KcpChannel`（A/B 两实例，经 `simcore.dll` 的 `tc_kcp_*`）回环互发 N 条消息（经丢包/乱序模拟后）双方均按序可靠收到全部消息。

### 8.2 端到端与实机验收（对应 S3-1..S3-8）

1. **S3-1 道具箱**：gtest 覆盖拾取/冷却/重生时序；快照 `box_mask` 位变化（拾取置 0、3 s 后置 1）。
2. **S3-2 权重抽取**：`test_items.lua` 分布统计符合权重；整局日志中 `item_get` 的 `b` 可与名次段分布复核。
3. **S3-3 加速**：gtest/sim 覆盖 Boost 状态；Unity 实机使用 Z 后车尾橙色尾焰出现、持续约 1.5 s；快照 `flags` bit1 置位。
4. **S3-4 追踪导弹**：gtest「直线必中」「急弯目标可甩掉（仍持续追踪、无射程消失）」「命中效果数值正确（减速至 40%×1.5 s、打转 1.0 s、受影响期间左右转向无效）」；整局 `hit` 事件 `a=2` 出现且命中车打转/掉速（日志与快照 `flags` bit4/bit5）。
5. **S3-5 香蕉**：gtest 覆盖放置/永久不伤自己/上限/命中（打转 1.4 s、减速至 30%×1.5 s、受影响期间左右转向无效）；实机观察到香蕉模型、命中打转与掉速（`hit` 事件 `a=3`）。
6. **S3-6 协议 v3 与事件**：`tools/bot` chaos（`--loss 0.3 --delay 100`）整局或 KCP 回归下事件按 `seq` 连续不重不漏，打印 `KCP_EVT_OK count=N last_seq=M`；`dod_s3.py` 同步校验服务端日志事件数与客户端收到数一致、seq 连续；黄金 C++/C# 同步更新。
7. **S3-7 客户端**：Unity 实机或 `dod_s3.py` + 实机截图确认：道具槽（中下）空/持有三态显示、Z 键使用、箱/导弹/香蕉占位模型（BlueFlash Props + 回退）、Boost 尾焰、命中打转表现与提示正确。
8. **S3-8 热重载 + 4 人整局**：
   - 4 人整局（2 Unity autopilot 客户端 + 2 C++ bot，或 4 bot 自动化脚本）跑完 2 圈带道具：`lap` 事件每车 2 次、`finish` 4 次、`race_end` 下发、道具事件出现（至少含 `item_get`/`item_use`/`hit`，记录实际出现的三种道具覆盖情况）；`Results` 5 s 后回 `Ready` 可再开一局。
   - 比赛中修改 `items.lua`（如 `BOX_RESPAWN_S` 3.0→1.0 或 `MISSILE_SPEED` 55→20）：≤2 s 内日志出现 `ITEMS_RELOAD ...` 与 `ROOM_ITEMS_UPDATE ...`；改 `BOX_RESPAWN_S` 时箱重生周期变化 / 改 `MISSILE_SPEED` 时导弹飞行速度变化可观测；恢复文件后还原且 `ITEMS_RELOAD` 再次输出；房间不掉线；写坏 `items.lua` 时 `ITEMS_RELOAD_FAIL` 且旧值继续生效。
   - **公网联机验收**：重新构建部署公网服务器（脱敏记录，不写真实 IP/账号/密钥），用 v3 客户端与 bot 跑通 ≥2 人一轮（含道具使用与事件通道），更新验收报告 `docs/superpowers/reports/2026-12-19-s3-acceptance.md`、README、路线图勾选。
9. **工具/脚本**：`check_track.py` v2；新增 `tools/smoke/dod_s3.py`（4 客户端带道具整局 + 事件 seq 连续 + 快照断言 + 热重载场景）；`tools/smoke/dod_s2.py`、`tools/bot`（快照 v3、KCP 事件接收与自动用道具、`--kcp-test` 回归）同步适配，保证 S2 回归可跑。

### 8.3 构建与运行（验收沿用；**服务端运行步骤由用户执行**）

- `simcore` gtest：WSL 内 `cmake -S simcore -B simcore/build -G Ninja && cmake --build simcore/build && ./simcore/build/tests`（实现方可本地执行）。
- `tickkart_core.so`：WSL 内 `cmake -S server/luaclib -B server/luaclib/build -G Ninja && cmake --build server/luaclib/build`（实现方可本地执行编译）。
- Windows `simcore.dll`：`native_build/build_windows.ps1`（实现方可本地执行编译）。
- **Lua 测试服务（由用户执行）**：沿用 `sed 's/start = "main"/start = "<name>"/' server/etc/config > /tmp/config.<name>` 后 `(cd server && timeout 30 ./skynet/skynet /tmp/config.<name>)`，grep 测试标记（`ITEMS_TEST_OK`、`HOTFIX_TEST_OK`、`RACE_TEST_OK`、`TRACK_TEST_OK`、`CORE_TEST_OK`、`ROOM_ITEMS_TEST_OK` 等，沿用既有命名）。
- **联调/端到端脚本（由用户执行）**：`tools/smoke/dod_s2.py`、`tools/smoke/dod_s3.py`、`tools/bot` 与服务端联调/公网实机测试由用户运行验证；实现方负责编写/适配脚本并保证编译通过。
- Unity EditMode：Unity MCP `run_tests` 或 Unity CLI `-runTests`（EditMode 全绿）；Unity 导出 `track01.json`、创建 `Resources/Props` prefab、运行 Windows64 构建实机测试（实机联调环节由用户执行）。

---

## 9. 文件结构（S3 涉及）

```
shared/
├── tracks/track01.json                 # 更新：schema v2 + 16 个 item_boxes（TrackExporter 重导）
└── vectors/golden.json                 # 更新：快照 v3 黄金 + 事件黄金
native_build/
└── CMakeLists.txt                      # 启用 C 语言；DLL 源列表加 items.cpp + kcp_wrap.cpp + ikcp.c（含 kcp include）
simcore/
├── include/simcore/sim.h               # KartState 72B（新增 item/spin_t/spin_rate/slow_t/slow_factor）
├── include/simcore/items.h             # 新增：ItemConfig/ItemBox/ItemMissile/ItemBanana/ItemPick/ItemHit 与纯函数 API
├── include/simcore/kcp_wrap.h          # 新增：tc_kcp_* C ABI（仅编入 Windows simcore.dll，不进静态库）
├── include/simcore/protocol.h          # v3：SnapshotKart 31B、SnapshotMissile/SnapshotBanana、TcEvent、新签名
├── src/sim.cpp                         # spin/slow 物理、flags bit4/5
├── src/items.cpp                       # 新增：道具纯函数实现
├── src/kcp_wrap.cpp                    # 新增：基于 ikcp.c 的 KcpChannel 原生封装（仅 DLL）
├── src/protocol.cpp                    # v3 编解码
├── tests/test_sim.cpp                  # 追加 spin/slow 用例
├── tests/test_items.cpp                # 新增
├── tests/test_protocol.cpp             # 更新 v3 + 事件黄金
└── CMakeLists.txt                      # 加 items.cpp / test_items.cpp（不含 kcp_wrap / ikcp）
server/
├── service/config.lua                  # 新增 ITEMS_PATH
├── service/rules/items.lua             # 新增：道具配置 + DRAW 权重 + validate/pack/pick_segment/roll/make_boxes_blob
├── service/rules/track.lua             # v2 校验 + item_boxes 返回
├── service/rules/race.lua              # 72B pack/unpack、31B 快照、make_karts 新字段、pack_event
├── service/hotfix.lua                  # items 双通道（subscribe_items/unsubscribe_items/reload_items/items_update + 日志 + 轮询）
├── service/kcp_rt.lua                  # ensure + send 懒建会话
├── service/udp_rt.lua                  # VER=3 + HELLO 通知 kcp_rt ensure
├── service/room.lua                    # 道具阶段/事件/快照 v3/热重载/清理
├── luaclib/kcp/ikcp.c                  # 复用（不修改）：编入 simcore.dll 供客户端 KCP 使用
├── luaclib/tickkart_core.c             # items_* 绑定 + 新常量
├── test/test_items.lua                 # 新增
├── test/test_core.lua                  # 更新 72B + items 绑定
├── test/test_race.lua                  # 更新 72B/31B/pack_event
├── test/test_track.lua                 # 更新 v2
├── test/test_hotfix.lua                # 更新 items 通道
├── test/test_room_items.lua            # 新增：房间道具集成
├── test/test_stub_hotfix.lua           # 新增：stub hotfix（默认 tuning/items、unsubscribe 转发）
├── test/test_stub_udp.lua              # 新增：stub udp_rt（捕获 snapshot）
├── test/test_stub_kcp.lua              # 新增：stub kcp_rt（捕获 send）
└── test/test_stub_room_mgr.lua         # 新增：stub room_mgr（捕获 empty）
tools/
├── bot/main.cpp                        # 快照 v3 + KCP 事件接收 + 自动用道具 + chaos 统计
├── smoke/check_track.py                # v2 校验
├── smoke/dod_s2.py                     # 适配 v3 快照解析（S2 回归）
└── smoke/dod_s3.py                     # 新增：S3 端到端验收
TickKart/Assets/
├── Art/Props/BlueFlash/*.fbx           # 已交付：ItemBox/BananaPeel/Missile/BoostItem 等
├── Resources/Props/*.prefab            # 新增：ItemBox/Missile/BananaPeel/BoostItem 桥接 prefab
├── Plugins/SimCore/simcore.dll         # 重编同步（含 items.cpp 与 kcp_wrap/ikcp）
├── Scripts/TrackAuthoring/Editor/TrackExporter.cs   # 导出 v2 + 16 箱
├── Scripts/Net/Protocol.cs             # v3 + 事件
├── Scripts/Net/UdpRt.cs                # ch1 接收回调 + SendKcp
├── Scripts/Net/KcpChannel.cs           # 新增：KCP 客户端封装（P/Invoke simcore.dll tc_kcp_*）
├── Scripts/Sim/SimNative.cs            # 检查/同步常量（KartStateSize 72 等）
├── Scripts/Interp/SnapshotBuffer.cs    # SampledKart.Item
├── Scripts/Game/TrackData.cs           # v2 item_boxes
├── Scripts/Game/ItemVisual.cs          # 新增：箱/导弹/香蕉占位渲染
├── Scripts/Game/KartView.cs            # Boost 尾焰占位色块
├── Scripts/Game/UiModels.cs / Hud.cs / HudMath.cs   # 道具槽 + 提示 + 状态
├── Scripts/Game/NetworkRunner.cs       # KCP 生命周期、事件处理、实体/道具同步、autopilot 用道具
└── Tests/EditMode/*                    # ProtocolGolden/SnapshotBuffer/TrackData/HudMath 更新 + KcpChannelTests 新增
docs/
├── specs/2026-12-19-tickkart-s3-items-design.md   # 本文件
├── plans/2026-12-19-tickkart-s3-items.md          # writing-plans 产出
└── reports/2026-12-19-s3-acceptance.md            # 验收完成后产出
```

---

## 10. 风险与注意事项

- **协议 v3 破坏性升级**：部署公网时须服务端、客户端（含桌面分发包）、bot、`dod_s2.py` 一起切到 v3（含包头 `VER=3`）；旧 v2 客户端会连不上 UDP（预期）。S2 回归测试（`test_race.lua`/`test_core.lua`/gtest 旧用例）必须随 72B/31B 格式同步更新后全绿。
- **客户端 KCP 复用 `ikcp.c`**：`simcore/src/kcp_wrap.cpp` + `server/luaclib/kcp/ikcp.c` 只编入 Windows `simcore.dll`，不进入 `simcore` 静态库，避免 `tickkart_core.so` 与 `lua_kcp.so` 重复 `ikcp_*` 符号；`native_build/CMakeLists.txt` 需启用 C 语言（`project(... C CXX)`）；须先 WIN-DLL 重编（含 `kcp_wrap`）再做 Unity `KcpChannelTests`；仅支持 Windows 独立客户端（与现 `simcore.dll` 一致）。事件 12B 一条消息、conv=token、顺序可靠必须满足；输出队列语义与 `lua_kcp.c` 对齐（input/send/update 后 `take_output` 取包）。
- **C++/Lua/C# 三端 blob 布局不一致**：`KartState 72B`、`ItemConfig 64B`、`ItemBox 16B`、`ItemMissile 20B`、`ItemBanana 16B`、`SnapshotKart 31B`、`TcEvent 12B` 用 `static_assert` + gtest 黄金 + C# 黄金 + Lua 单测多方对拍；修改布局必须同步 `sim.h`/`items.h`/`protocol.h`、`race.lua`/`room.lua`、`tickkart_core.c`、`Protocol.cs`、`golden.json`。
- **快照体积**：最坏 342B（含头）< 512；若后续增加槽位/实体数量需重新核算并调整 `udp_rt MAX_PKT` 或拆包。
- **事件与快照一致性**：事件在 `rank_change` 之后、`send_snapshot` 之前发给每个在线成员（KCP 与 UDP 走不同通道，到达顺序不保证）；客户端以快照为准渲染状态、事件仅做表现与提示；验收脚本以 `seq` 连续性判断不重不漏（KCP 保证），不依赖事件与快照的先后到达顺序。
- **KCP 首包丢失**：事件早于 HELLO/客户端首包到达时，首个数据包可能被 `udp_rt` 丢弃，由 KCP RTO 重传补发（最多数十~200 ms）；客户端 `KcpChannel` 打开后正常方式下先发 HELLO 且服务端 `ensure` 建会话，比赛中事件通常不受影响。
- **热重载写文件测试**：自动化测试修改 `items.lua` 后必须恢复原文件内容（防污染工作区）；写坏时旧值继续生效；`hotfix` 两个通道互不影响。
- **道具箱点位**：`item_boxes`（4 组 × 4 = 16 个，横向与发车格 `z = -5.25/-1.75/+1.75/+5.25` 对齐，保证 4 人每人都有箱可吃）由 TrackExporter 按 `s` 采样生成后需用 `check_track.py` 与 `test_track.lua` 双校验；发车格 `s=3` 与组 1 `s=100` 的间距 > 3 m 校验自动通过；横向最外侧 5.25 m ≤ 6.0 m 满足路边距离校验；如后续调整赛道线形需重新导出。
- **客户端表现边界**：打转/减速/打滑完全由服务端快照驱动，客户端不做本地预测；仅箱子自转浮动与 Boost 尾焰为纯视觉；`ItemVisual` 池上限 8/8 与协议常量一致，超出忽略。
- **工作区清洁**：S3 spec/plan/验收报告不加入 `.gitignore`（正常随仓库版本管理）；自动化测试写 `items.lua`/`tuning.lua` 后务必恢复原文件内容；不自动 commit/push，按用户指令执行。
