# TickKart S3「道具系统」实施计划

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** 在 S2 载具物理与赛道进度基础上实现 S3 道具系统：道具箱点位（schema v2）、服务端拾取/3 s 重生、按名次段加权的单槽抽取、加速/追踪导弹/香蕉三种道具与命中打转减速、协议 v3（快照带道具状态 + KCP 12B 事件）、`items.lua` 热重载、Unity 客户端 KCP/道具渲染/道具槽 HUD/Z 键使用，以及 4 人整局带道具端到端验收。

**Architecture:** `simcore` C++ 继续作为唯一物理与道具判定实现：`KartState` 扩为 72B 并加入打转/减速物理，新增 `items.cpp` 纯函数（箱拾取/重生、导弹追踪与命中、香蕉放置与碰撞、命中效果）经 `tickkart_core.c` 暴露给 Lua；`room.lua` 每 tick 按「道具使用 → `sim_step` → 圈/名次 → 箱子 → 推进/命中 → 事件/KCP → v3 快照」顺序驱动，道具事件通过 `kcp_rt` 可靠下发；`hotfix` 新增 items 独立热重载通道；客户端复用仓库内 `ikcp.c`（新增 `kcp_wrap` C ABI 编入 `simcore.dll`，C# `KcpChannel` P/Invoke），`UdpRt` 处理 ch1，快照 v3 驱动 `ItemVisual`/`Hud`/`KartView`。

**Tech Stack:** C++17（simcore、googleTest）、Lua 5.4 + skynet（server）、Unity 6 + C# + Input System（客户端）、`ikcp.c`（复用，经 `simcore.dll` P/Invoke 提供客户端 KCP）、Python 3（smoke/验收脚本）、CMake/Ninja。

**设计依据（实现细节以 spec 为准）：** `docs/superpowers/specs/2026-12-19-tickkart-s3-items-design.md`

## Global Constraints

- 固定 tick 30 Hz、dt = 1/30 s；快照 30 Hz 全量；坐标系与 Unity 一致（Y-up 左手系、米、弧度）；`forward = (sin yaw, cos yaw)`。
- `sim_core` 禁 fast-math、浮点运算顺序固定；纯函数、无 IO、无全局随机（权重抽取在 Lua 层，随机源可注入）。
- 玩法数值集中 Lua 配置表：载具参数在 `server/service/rules/tuning.lua`，道具参数与权重在 `server/service/rules/items.lua`，均支持热重载。
- 服务端权威：位置、速度、碰撞、进度、名次、道具持有/使用/命中/箱重生均由服务端计算；客户端仅渲染与提示，不做道具本地预测。
- 所有二进制结构 `#pragma pack(1)`、小端；C++ / Lua / C# 三端字节一致，用 `static_assert` + gtest + C# 黄金 + Lua 单测多方对拍。
- 协议破坏性升级：`TC_VERSION 2 → 3`（包头 ver=3）、快照单车 30B → 31B + 尾部 `box_mask/导弹/香蕉`、新增 12B 事件；服务端/客户端/bot/smoke 同步升级。
- 文档/脚本中禁止写入真实公网 IP、SSH 凭据、主机名、WSL 用户名/内网 IP（用占位符）；不写死本机绝对路径。
- 提交规范 `feat/fix/test/docs/chore:`；不推送，等用户明确指令；每完成一个 Task 先汇报并等指令再继续（本计划不自动 commit/push）。S3 的 spec/plan/验收报告**不加入 `.gitignore`**，随任务提交（仅在用户明确指示 commit 时执行）。
- **调试分工（用户要求）**：服务端的调试全部**由用户执行**——skynet 测试服务（`test_*.lua`）、`dod_s2.py`/`dod_s3.py`、`tools/bot` 联调、实机/公网服务器运行等运行期验证均标注「由用户执行」；实现方只做代码实现与编译类检查（`simcore` gtest、`tickkart_core.so` 构建、`simcore.dll` 重编、Unity EditMode、`check_track.py`、Unity 导出等）。
- Windows PowerShell 5.1 不支持 `&&`，用 `;` 分隔；WSL 命令统一 `wsl -d Ubuntu -- bash -lc "..."`，仓库在 Windows 为 `e:\pro\TickKart`（WSL 内 `/mnt/e/pro/TickKart`）。

**计划粒度约定（用户要求）：** 自 S3 起，实施计划**只写任务拆分、文件清单、接口契约、行为约束与验证标准，不预写完整实现代码**。各 Task 的「行为约束」给出实现必须满足的精确规则与不变量；「验证标准」给出失败/通过的可观察证据。完整字段表、格式串、公式、时序见 spec 对应章节。

**标准验证命令（下文引用时用简称）：**

- **GTEST 构建+运行**（WSL，仓库根）：
  `wsl -d Ubuntu -- bash -lc "cd /mnt/e/pro/TickKart && cmake -S simcore -B simcore/build -G Ninja && cmake --build simcore/build && ./simcore/build/tests"`
  （可按用例过滤：`./simcore/build/tests --gtest_filter='...'`）
- **LUACLIB 构建**（WSL，仓库根）：
  `wsl -d Ubuntu -- bash -lc "cd /mnt/e/pro/TickKart && cmake -S server/luaclib -B server/luaclib/build -G Ninja && cmake --build server/luaclib/build"`
- **WIN-DLL 重编**（PowerShell，仓库根）：`powershell -ExecutionPolicy Bypass -File native_build/build_windows.ps1`
- **LUA 测试（由用户执行）**（标准 test 命令，`<name>` 为测试服务名、`<标记>` 为期望输出）：
  `wsl -d Ubuntu -- bash -lc "cd /mnt/e/pro/TickKart && sed 's/start = \"main\"/start = \"<name>\"/' server/etc/config > /tmp/config.<name> && (cd server && timeout 30 ./skynet/skynet /tmp/config.<name> 2>&1 | tee /tmp/<name>.log); grep -q '<标记>' /tmp/<name>.log"`
- **PY 脚本（由用户执行）**（WSL，仓库根；`check_track.py` 为纯本地校验可由实现方执行）：`wsl -d Ubuntu -- bash -lc "cd /mnt/e/pro/TickKart && python3 tools/smoke/<script>.py"`
- **UNITY 导出**：通过 Unity MCP 调用 `TrackExporter.ExportTrack01()`（或菜单 `TickKart/Export Track01`），从 Console/日志核对 `TRACK_EXPORT_OK`。
- **UNITY EDITMODE**：通过 Unity MCP `run_tests`（EditMode，可按类/测试过滤）或 Unity CLI `-runTests`；记录通过/总数。

> 说明：实现方只执行构建/gtest/EditMode/本地文件校验；任何需要启动 skynet 服务、运行 Lua 测试服务、bot/dod 联调或实机服务器的步骤均为「**由用户执行**」，实现完成后向用户报告待跑命令并等待其反馈结果。

---

## 文件结构总览

```
shared/
├── tracks/track01.json                 # Task 1 更新：schema v2 + 16 个 item_boxes（TrackExporter 重导）
└── vectors/golden.json                 # Task 4 更新：快照 v3 黄金 + 事件黄金
native_build/
└── CMakeLists.txt                      # Task 13：启用 C 语言；DLL 源列表加 items.cpp + kcp_wrap.cpp + ../server/luaclib/kcp/ikcp.c
simcore/
├── include/simcore/sim.h               # Task 2：KartState 72B
├── include/simcore/items.h             # Task 3 新增
├── include/simcore/kcp_wrap.h          # Task 13 新增：tc_kcp_* C ABI（仅 DLL）
├── include/simcore/protocol.h          # Task 4：v3
├── src/sim.cpp                         # Task 2：spin/slow 物理
├── src/items.cpp                       # Task 3 新增
├── src/kcp_wrap.cpp                    # Task 13 新增：ikcp.c 输出队列包装（仅 DLL，不进静态库）
├── src/protocol.cpp                    # Task 4：v3
├── tests/test_sim.cpp                  # Task 2 追加
├── tests/test_items.cpp                # Task 3 新增
├── tests/test_protocol.cpp             # Task 4 更新
└── CMakeLists.txt                      # Task 3：加 items.cpp / test_items.cpp（不含 kcp_wrap / ikcp）
server/
├── service/config.lua                  # Task 5：ITEMS_PATH
├── service/rules/items.lua             # Task 5 新增
├── service/rules/track.lua             # Task 1：v2 + item_boxes
├── service/rules/race.lua              # Task 7：72B/31B/pack_event
├── service/hotfix.lua                  # Task 8：items 双通道
├── service/kcp_rt.lua                  # Task 9：ensure + 懒建
├── service/udp_rt.lua                  # Task 9：VER=3 + HELLO ensure
├── service/room.lua                    # Task 10：道具阶段/事件/快照 v3/清理
├── luaclib/kcp/ikcp.c                  # 复用（不修改）：Task 13 编入 simcore.dll
├── luaclib/tickkart_core.c             # Task 6：items_* 绑定 + 常量
├── test/test_track.lua                 # Task 1
├── test/test_items.lua                 # Task 5 新增
├── test/test_core.lua                  # Task 6
├── test/test_race.lua                  # Task 7
├── test/test_hotfix.lua                # Task 8
├── test/test_room_items.lua            # Task 10 新增
├── test/test_stub_hotfix.lua           # Task 10 新增：stub hotfix（默认 tuning/items、unsubscribe 转发）
├── test/test_stub_udp.lua              # Task 10 新增：stub udp_rt（捕获 snapshot）
├── test/test_stub_kcp.lua              # Task 10 新增：stub kcp_rt（捕获 send）
└── test/test_stub_room_mgr.lua         # Task 10 新增：stub room_mgr（捕获 empty）
tools/
├── bot/main.cpp                        # Task 11：v3 + KCP 事件 + 自动用道具 + chaos 统计
├── smoke/check_track.py                # Task 1：v2
├── smoke/dod_s2.py                     # Task 11：适配 v3
└── smoke/dod_s3.py                     # Task 12 新增
TickKart/Assets/
├── Resources/Props/*.prefab            # Task 15 新增：ItemBox/Missile/BananaPeel/BoostItem
├── Plugins/SimCore/simcore.dll         # Task 13 重编（含 items.cpp + kcp_wrap + ikcp）
├── Scripts/TrackAuthoring/Editor/TrackExporter.cs   # Task 1
├── Scripts/Net/Protocol.cs             # Task 4
├── Scripts/Net/UdpRt.cs                # Task 13
├── Scripts/Net/KcpChannel.cs           # Task 13 新增（P/Invoke simcore.dll tc_kcp_*）
├── Scripts/Sim/SimNative.cs            # Task 14 检查/同步（KartStateSize 72 等）
├── Scripts/Interp/SnapshotBuffer.cs    # Task 14
├── Scripts/Game/TrackData.cs           # Task 1
├── Scripts/Game/ItemVisual.cs          # Task 15 新增
├── Scripts/Game/KartView.cs            # Task 15
├── Scripts/Game/UiModels.cs / Hud.cs / HudMath.cs   # Task 15
├── Scripts/Game/NetworkRunner.cs       # Task 16
└── Tests/EditMode/*                    # Task 1/4/13/14/15 更新或新增
docs/
├── specs/2026-12-19-tickkart-s3-items-design.md   # 已有（随任务提交，不 ignore）
├── plans/2026-12-19-tickkart-s3-items.md          # 本文件（随任务提交，不 ignore）
└── reports/2026-12-19-s3-acceptance.md            # Task 17 产出（不 ignore）
```

依赖顺序：Task 1 → Task 2 → Task 3 → Task 4；Task 5 可与 Task 2/3 并行；Task 6 依赖 Task 2/3；Task 7 依赖 Task 4（格式约定）；Task 8 依赖 Task 5；Task 9 依赖现有 `udp_rt`/`kcp_rt`；Task 10 依赖 Task 1/5/6/7/8/9；Task 11 依赖 Task 4 与 Task 9/10；Task 12 依赖 Task 11；Task 13 依赖 Task 3（`items.cpp` 进 DLL）与 Task 4（`Protocol.cs`）与 Task 9（服务端 KCP 接入）；Task 14 依赖 Task 4 与 Task 13（72B 契约 + DLL 已重编）；Task 15 依赖 Task 1/4/14；Task 16 依赖 Task 13/14/15；Task 17 依赖全部。

---

### Task 1: 赛道 schema v2 与道具箱点位（S3-1 数据部分）

**Files:**
- Modify: `TickKart/Assets/Scripts/TrackAuthoring/Editor/TrackExporter.cs`
- Modify（运行导出重写）: `shared/tracks/track01.json`
- Modify: `tools/smoke/check_track.py`
- Modify: `server/service/rules/track.lua`
- Modify: `server/test/test_track.lua`
- Modify: `TickKart/Assets/Scripts/Game/TrackData.cs`
- Modify: `TickKart/Assets/Tests/EditMode/TrackDataTests.cs`

**Interfaces:**
- Consumes: S2 现有 `TrackExporter` 的线形/按 `s` 采样中心点与切线的逻辑、`MiniJson`、`rules.track.load` 现有返回结构。
- Produces:
  - `shared/tracks/track01.json`：`version: 2`，`item_boxes` = 16 项 `{id,x,z,s}`（§spec 2.1/2.2）。
  - `rules.track.load(id)` 返回表新增 `item_boxes`（1 基 `{id,x,z,s}`）。
  - `TrackData`：`List<TrackItemBox> ItemBoxes`；`struct TrackItemBox { int Id; float X, Z, S; }`；`Parse` 仅接受 `version == 2`。
  - 导出日志 `TRACK_EXPORT_OK ... item_boxes=16`；校验输出 `TRACK_OK ... item_boxes=16`。

**行为约束（spec §2）：**
- 16 箱（4 组 × 4 并排）：组中心沿环道四等分（间距 `length/4 ≈ 400.87 m`）`s = 100.0 / 500.870692 / 901.741384 / 1302.612076`，每组横向 `-5.25 / -1.75 / +1.75 / +5.25 m`（与现有 4 条发车格横向对齐，右法线 `(tz,-tx)` 为正），id 1..16 按「组序 → 横向序」；`points/checkpoints/spawns/visual` 不变，`length` 保持 `1603.482768`。
- 校验四处一致：v2；N∈[1,16]；id 连续 1..N；x/z/s 有限；`0 ≤ s < length`；横向距中心线 ≤ `road_width/2 - 1.0`（6.0 m）；两两箱距 ≥ 1.5 m；距任一 spawn 中心 > 3.0 m。
- `TKT1` track blob 格式不变（版本仍 1）；`item_boxes` 不写入 blob。

**Steps:**
- [ ] Step 1: 更新失败测试：
  - `server/test/test_track.lua`：断言 v2 加载成功、`#item_boxes == 16`、id 连续、全部校验通过；构造非法样本（version=1、横向越界、箱距 <1.5、距 spawn ≤3.0、id 断号）断言加载报错。
  - `TrackDataTests.cs`：v2 样例解析 `ItemBoxes`；v1 抛 `FormatException`；缺失/非法 `item_boxes` 抛异常。
  - `tools/smoke/check_track.py`：断言 `version == 2` 并按 §2.3 校验 `item_boxes`（替换原「item_boxes == []」断言）。
- [ ] Step 2: 确认失败：`check_track.py` 本地运行失败（当前 track01 v1）；EditMode `TrackDataTests` 失败；`test_track` 标准命令**由用户执行**（预期失败）。
- [ ] Step 3: 实现：`TrackExporter` 输出 v2 并按 §2.2 生成 16 箱与日志；经 Unity MCP 执行 `TrackExporter.ExportTrack01()` 重写 `shared/tracks/track01.json`；同步 `check_track.py`、`rules/track.lua`、`TrackData.cs` 及两个测试文件。
- [ ] Step 4: 验证通过：
  - `shared/tracks/track01.json`：`version` 为 2、`item_boxes` 16 项、`length` 仍 `1603.482768`；Unity 日志 `TRACK_EXPORT_OK ... item_boxes=16`。
  - `check_track.py` → `TRACK_OK ... item_boxes=16`。
  - EditMode `TrackDataTests` 全绿。
  - `test_track` 标准命令**由用户执行** → `TRACK_TEST_OK`，所有非法样本被拒（等用户反馈）。
- [ ] Step 5: 汇报结果并等指令（建议提交信息：`feat: track schema v2 with S3 item box layout`）。

---

### Task 2: sim_core KartState 72B 与打转/减速物理

**Files:**
- Modify: `simcore/include/simcore/sim.h`
- Modify: `simcore/src/sim.cpp`
- Modify: `simcore/tests/test_sim.cpp`

**Interfaces:**
- Consumes: S2 `sim_step` / `step_one` 现有流程与 `Tuning`。
- Produces: `KartState`（72B，新增 `item, spin_t, spin_rate, slow_t, slow_factor`，偏移 §spec 3.1）；`flags` bit4=`spin_t>0`、bit5=`slow_t>0`；`static_assert(sizeof(KartState) == 72)`。

**行为约束（spec §3.1/3.2）：**
- 55B 既有字段顺序不变，新字段追加在偏移 55..71。
- 入口 `spinning = spin_t > 0`；`slow_t > 0`（含 `spinning`）时有效转向输入 `steer_eff = 0`（受影响期间左右移动失效）：`spinning` 时强制 `drift_state=0, drift_t=0, boost_t=0, drift_dir=0` 并跳过漂移进入/松手判定；`slow_t > 0` 且非 `spinning` 时禁止进入漂移蓄力（`DRIFT_CHARGING` 强制回 `DRIFT_NORMAL` 不喷射），`DRIFT_BOOST` 照常但受 `vmax` 上限约束；未命中时 S2 逻辑完全不变。
- `slow_t > 0` 时 `vmax = fmin(vmax, MAX_SPEED * slow_factor)`（普通态转弯降极速用 `|steer_eff|`）；转向：`spinning` 时 `yaw_rate = spin_rate`（忽略 steer/grip），否则 `slow_t > 0` 时 `yaw_rate = 0`（忽略 steer/grip，车头朝向不变），否则 S2 逻辑（`steer_eff`）；位置积分/投影/边界/车车碰撞沿用 S2。
- 步末 `spin_t/slow_t -= dt`，`≤1e-4` 归 0（`slow_t` 归 0 时 `slow_factor = 1.0`）；flags 保留 bit3 与 bit0-2，输出 bit4/bit5。
- 二进制布局即 struct（`#pragma pack(1)`）；Lua 格式串由 Task 7 同步为 `<BfffffI4ffffBBBBBHHfbBffff`。

**Steps:**
- [ ] Step 1: 在 `test_sim.cpp` 追加失败用例：打转中 yaw 每 tick 增量 = `spin_rate*dt`、漂移键无效、漂移/Boost 被打断；`slow` 期间极限速度 = `MAX_SPEED*slow_factor`（与 Boost 叠加取较小）；**减速/打转期间左右移动失效**（`slow_t>0` 时任意 steer 不改变 yaw、不能进入漂移蓄力；打转仍按 `spin_rate` 自转；`slow_t` 归零后 steer 恢复）；`spin_t/slow_t` 到期恢复且 `slow_factor` 回 1.0；flags bit4/bit5 置位与清除；`sizeof(KartState)==72`。
- [ ] Step 2: 运行 GTEST 确认失败（字段/size 不存在）。
- [ ] Step 3: 按 spec §3.2 修改 `sim.h` 与 `sim.cpp`（`step_one` 仅在指定位置插入 spinning/slow/steer 抑制分支）。
- [ ] Step 4: 运行 GTEST 全绿（含 S2 原有用例，默认新字段下行为等价）。
- [ ] Step 5: 汇报并等指令（建议提交信息：`feat: extend KartState with item slot, spin and slow physics`）。

---

### Task 3: sim_core 道具纯函数（items.h / items.cpp）与 gtest

**Files:**
- Create: `simcore/include/simcore/items.h`
- Create: `simcore/src/items.cpp`
- Create: `simcore/tests/test_items.cpp`
- Modify: `simcore/CMakeLists.txt`

**Interfaces:**
- Consumes: Task 2 的 `KartState` 72B。
- Produces（spec §3.3/3.4/3.5）：
  - 常量 `TC_ITEM_NONE/BOOST/MISSILE/BANANA = 0/1/2/3`、`TC_ITEM_MAX_BOXES=16`、`TC_ITEM_MAX_MISSILES=8`、`TC_ITEM_MAX_BANANAS=8`、`TC_FLAG_SPIN=0x10`、`TC_FLAG_SLOW=0x20`。
  - 结构体 `ItemConfig(64B)`、`ItemBox(16B)`、`ItemMissile(20B)`、`ItemBanana(16B)`、`ItemPick(2B)`、`ItemHit(4B)`（字段/偏移/格式串见 spec §3.3/3.4）。
  - 函数：`tc_items_config_valid`、`tc_items_boxes_step`、`tc_items_fire_missile`、`tc_items_drop_banana`、`tc_items_advance`、`tc_items_apply_hit`（签名与返回值见 spec §3.5）。

**行为约束（spec §3.3/3.4/3.5）：**
- 所有函数先校验指针/范围/配置/`dt>0`，非法返回负值且不修改输入；`boxes_step`/`advance` 返回 0 成功；`fire_missile` 成功 1 / 无空槽 0；`drop_banana` 返回 1。
- `boxes_step`：先扣 `respawn_t` 到 0 置 `active=1` → 再按 box 下标升序对 active 箱找 `active_mask` 内空槽（`item==0`）且本 tick 未拾取过的最近车（平局小下标），半径 `≤ PICKUP_RADIUS`；命中 `active=0, respawn_t=BOX_RESPAWN_S`；一车每调用最多拾一箱。
- `fire_missile`：首个 inactive 槽；位置 = owner 前向 `MISSILE_LAUNCH_FORWARD_M`（车头）；目标 = `active_mask` 内排除 owner 后进度 `(laps_done+s)` 最大的活跃车（= 当前第一名；自己第 1 名时锁第 2 名；平局小下标），无候选 `target=-1`；有目标时 `yaw = atan2(target.x - m.x, target.z - m.z)`（发射即在车头朝锁定目标，目标在身后时直接越过自车射向目标），无候选时保持 `owner.yaw` 直线飞行。
- `drop_banana`：同 owner 满额先淘汰该车主 `age` 最大者，否则空槽，否则淘汰全局 `age` 最大者；位置 = owner 后向 `BANANA_DROP_BACK_M`；写入 `id, owner, active=1, x, z, age=0`（无免疫字段）。
- `advance`：先导弹（按槽序：`target` 越界或不在 `active_mask` 时按 `fire_missile` 同规则重锁当前最前其他活跃车，无候选转 `-1` 直线；转向限速 `±MISSILE_TURN_RATE*dt` 后积分；锁定目标且距 `≤ MISSILE_HIT_RADIUS` 命中并 `apply_hit`；**无射程/超时失效**，仅命中才 `active=0`，结构体不存 `traveled`）再香蕉（按槽序：`age+=dt`；**`kart_idx == owner` 永久跳过**（永久不伤自己）；其他活跃车车序升序首个 `≤ BANANA_HIT_RADIUS` 命中并失效，单枚只中一辆）。
- `apply_hit`：`speed *= slow_factor`；清 `drift_state/drift_t/boost_t/drift_dir/drift_charge/slip`；`spin_t=max`、`spin_rate=新`；`slow_factor=min(旧有效, 新)`、`slow_t=max`。默认数值：导弹 `spin=1.0 s / slow=1.5 s / slow_factor=0.4`（`spin_rate=4π`）；香蕉 `spin=1.4 s / slow=1.5 s / slow_factor=0.3`（`spin_rate=2π·2/1.4`）。
- `static_assert`：`ItemConfig 64 / ItemBox 16 / ItemMissile 20 / ItemBanana 16`。

**Steps:**
- [ ] Step 1: 新建 `test_items.cpp`，按 `Config* / Size* / Boxes* / Missile* / Banana* / Hit*` 分组写失败用例（覆盖 spec §8.1 `test_items.cpp` 清单：边界、争抢/平局、冷却精确时序、满槽、目标选择（第一名/自己第一锁第二/平局小下标/无候选 -1）、直线必中、急弯甩掉（甩开后仍存在持续追踪、无射程超时）、目标失效重锁、单目标、命中数值（导弹 40%/1.0 s、香蕉 30%/1.4 s、命中叠取 max/min）、香蕉永久不伤自己/上限/最旧淘汰、命中叠加）。
- [ ] Step 2: 更新 `simcore/CMakeLists.txt` 后运行 GTEST，确认因 `items.cpp` 缺失/用例失败而失败。
- [ ] Step 3: 实现 `items.h` / `items.cpp`（纯函数、禁 fast-math 约束下保持固定运算顺序）。
- [ ] Step 4: 运行 GTEST 全绿（`--gtest_filter='Items*'` 与全量均通过）。
- [ ] Step 5: 汇报并等指令（建议提交信息：`feat: add item box, missile, banana pure logic in simcore`）。

---

### Task 4: 协议 v3 与黄金样本（C++ + C#）

**Files:**
- Modify: `simcore/include/simcore/protocol.h`
- Modify: `simcore/src/protocol.cpp`
- Modify: `simcore/tests/test_protocol.cpp`
- Modify: `shared/vectors/golden.json`
- Modify: `TickKart/Assets/Scripts/Net/Protocol.cs`
- Modify: `TickKart/Assets/Tests/EditMode/ProtocolGoldenTests.cs`

**Interfaces:**
- Consumes: S2 包头/输入编码、`golden.json` 现有 `header/input` 样本。
- Produces（spec §6）：`TC_VERSION=3`、`SnapshotKart(31B)`、`SnapshotMissile(14B)`、`SnapshotBanana(10B)`、`TcEvent(12B)`、`TC_EVENT_SIZE=12`、`TC_EVT_ITEM_GET/USE/HIT=1/2/3`、`tc_encode_snapshot`/`tc_decode_snapshot` v3 签名、`tc_encode_event`/`tc_decode_event`；C# `Protocol.Version=3`、`KartWireSize=31`、`KartState.Item`、`EventWireSize=12`、`Evt*` 常量、`TkEvent` 结构与 v3 编解码。

**行为约束（spec §6）：**
- 快照 payload：`u32 tick, u8 n, n×31B, u16 box_mask, u8 n_missiles, n×14B(<BBfff>), u8 n_bananas, n×10B(<BBff>)`；解码 `*out_*` 入口容量、出口数量，越界/长度不足返回 -1。
- 事件 12B `<BBBBHI4BB`：`type,a,b,c,seq,tick,slot,pad=0`；字段含义表见 spec §6.3。
- `golden.json`：`snapshot` 更新为 spec §6.5 指定字段的 v3 样本 hex（用 WSL python `struct.pack` 生成并与 C++ 编码输出对拍）；新增 `event` 样本 hex `0202070009002a0000000100`；`header/input` 不变。
- C# 与 C++ 严格逐字节一致；`DecodeEvent` 长度不足返回 false。

**Steps:**
- [ ] Step 1: 用临时 Python 片段按布局生成 v3 snapshot 样本 hex（不写入仓库临时文件），将 `golden.json` 更新为 v3 snapshot + event 样本；更新 `test_protocol.cpp` / `ProtocolGoldenTests.cs` 断言（当前实现失败/编译失败）。
- [ ] Step 2: 运行 GTEST 确认失败；EditMode `ProtocolGoldenTests` 确认失败（可在完成 C# 实现后重跑）。
- [ ] Step 3: 按 spec §6 实现 `protocol.h/cpp` 与 `Protocol.cs`。
- [ ] Step 4: 验证通过：GTEST 的 `Protocol*` 全绿、全量 gtest 通过；EditMode `ProtocolGoldenTests` 全绿（含 v3 快照/事件黄金与非法输入用例）。
- [ ] Step 5: 汇报并等指令（建议提交信息：`feat: protocol v3 snapshot and item events with golden vectors`）。

---

### Task 5: Lua 规则层 `items.lua` 与名次权重抽取（S3-2）

**Files:**
- Create: `server/service/rules/items.lua`
- Create: `server/test/test_items.lua`
- Modify: `server/service/config.lua`

**Interfaces:**
- Consumes: 无（纯 Lua 模块 + `config`）。
- Produces（spec §4.1/4.2）：
  - 配置表：`version=1` + 16 个数值字段（默认值见 spec §3.3 表，含导弹 `MISSILE_SLOW_FACTOR=0.4`、香蕉 `BANANA_SPIN_S=1.4` / `BANANA_SLOW_FACTOR=0.3`，无 `MISSILE_RANGE_M`）+ `DRAW = { lead={boost=30,missile=30,banana=40}, mid={boost=35,missile=35,banana=30}, trail={boost=45,missile=45,banana=10} }`。
  - 模块函数：`ITEM_NONE/BOOST/MISSILE/BANANA`、`CONFIG_FIELDS`（16 字段）、`validate(cfg) -> true | nil, err`、`pack(cfg) -> 64B`、`pick_segment(rank, n) -> "lead"|"mid"|"trail"`、`roll(cfg, rank, n, rng) -> 1|2|3`、`make_boxes_blob(item_boxes) -> N×16B`。
  - `config.lua` 新增 `ITEMS_PATH = "service/rules/items.lua"`。

**行为约束（spec §3.3/§4.1）：**
- `validate`：16 字段有限（无 `BANANA_IMMUNE_S`，香蕉对放置者永久免疫；无射程字段）；两个 `*_SLOW_FACTOR ∈ (0,1]`；`BANANA_MAX_PER_OWNER` 为整数且 1..8；其余 `>0`；`DRAW` 三段齐全、每段 `boost/missile/banana` 有限且 `≥0`、段和 `>0`。
- `roll`：`r = rng()*total`，区间顺序 boost → missile → banana；`rng` 缺省 `math.random`；`pick_segment` 规则：`n<=1` 或 `rank<=1` → lead，`rank>=n` → trail，否则 mid。
- `make_boxes_blob`：每箱 16B `<fffBxxx`（`x,z,respawn_t=0,active=1`）。

**Steps:**
- [ ] Step 1: 新建 `server/test/test_items.lua`（失败用例）：validate 成功/缺字段/负数/倍率越界/上限非整数/DRAW 缺失或和为 0；pack 64B 字段顺序（`string.unpack` 回读）；pick_segment 各情形；roll 用固定或大样本（如 20000 次）断言 lead/mid/trail 三项比例在权重 ±2% 内、权重为 0 的项不出现；make_boxes_blob 长度/active 字节。
- [ ] Step 2: 标准 `test_items` **由用户执行**，确认失败（`require "rules.items"` 失败）。
- [ ] Step 3: 按 spec §4.1/4.2 实现 `items.lua` 与 `config.lua` 常量（先做 `luac -p` 类本地语法检查，若有可用 Lua 解释器）。
- [ ] Step 4: 标准 `test_items` **由用户执行** → 日志出现 `ITEMS_TEST_OK`（建议同时打印分布摘要如 `DIST lead=... mid=... trail=...` 供验收引用）；等待用户反馈。
- [ ] Step 5: 汇报并等指令（建议提交信息：`feat: add items rules config and rank-weighted draw table`）。

---

### Task 6: `tickkart_core.c` Lua 绑定与 `test_core.lua`

**Files:**
- Modify: `server/luaclib/tickkart_core.c`
- Modify: `server/test/test_core.lua`

**Interfaces:**
- Consumes: Task 2 `KartState 72B`、Task 3 `items.h` 函数与结构体。
- Produces（spec §3.6）：导出常量 `ITEM_NONE/BOOST/MISSILE/BANANA`、`ITEM_MAX_BOXES/MISSILES/BANANAS`、`ITEM_BOX_SIZE=16`、`ITEM_MISSILE_SIZE=20`、`ITEM_BANANA_SIZE=16`、`ITEMS_CONFIG_SIZE=64`、`MISSILE_WORLD_SIZE=160`、`BANANA_WORLD_SIZE=128`、`STATE_SIZE=72`；Lua 函数 `core.items_config_valid`、`core.items_boxes_step`、`core.items_fire_missile`、`core.items_drop_banana`、`core.items_advance`（参数与返回 blob 布局见 spec §3.6 表）。

**行为约束（spec §3.6）：**
- 所有字符串参数用 `luaL_checklstring` + 精确长度校验（boxes=`box_n×16` 且 `box_n 0..16`；missiles 长度可被 20 整除且 1..8 槽；bananas 长度可被 16 整除且 1..8 槽；karts=`n×72`；cfg=64）；错误一律 `luaL_error` 含函数名与原因。
- 输出为新 Lua string；`items_fire_missile` 第二个返回值为 boolean（`ok=false` 时 `missiles_blob` 原样返回）；`picks_blob = <B count + count×<BB`；`hits_blob = <B count + count×<BBBB`。
- 沿用现有 `tickkart_core.c` 的参数拷贝/创建 userdata/`luaL_error` 风格；`STATE_SIZE` 由 `sizeof(KartState)` 导出。

**Steps:**
- [ ] Step 1: 更新 `server/test/test_core.lua`：`STATE_SIZE == 72`；`TUNING_SIZE == 108`；新常量断言（`ITEMS_CONFIG_SIZE==64`、`ITEM_MISSILE_SIZE==20`、`MISSILE_WORLD_SIZE==160`、`ITEM_BANANA_SIZE==16`、`BANANA_WORLD_SIZE==128` 等）；五个新绑定的基本往返断言（含合法配置、64B 配置校验、一次 boxes_step 拾取、fire_missile 返回 ok 且 8×20=160B、drop_banana 长度 8×16=128、advance 返回四段与 hits 解析）以及长度非法抛错（`pcall` 捕获）。
- [ ] Step 2: 运行 LUACLIB 构建（编译检查，确保 Task 2/3 源码已就绪）与标准 `test_core` **由用户执行**，确认失败（绑定缺失 / STATE_SIZE 不符）。
- [ ] Step 3: 按 spec §3.6 实现绑定与常量。
- [ ] Step 4: 重新执行 LUACLIB 构建成功；标准 `test_core` **由用户执行** → `CORE_TEST_OK`（等用户反馈）。
- [ ] Step 5: 汇报并等指令（建议提交信息：`feat: expose item simulation bindings in tickkart_core`）。

---

### Task 7: `rules/race.lua` 72B 状态、31B 快照与事件打包

**Files:**
- Modify: `server/service/rules/race.lua`
- Modify: `server/test/test_race.lua`

**Interfaces:**
- Consumes: Task 2/4 约定格式。
- Produces（spec §5.3/§5.4）：
  - `make_karts` 新字段 `item=0, spin_t=0, spin_rate=0, slow_t=0, slow_factor=1`。
  - `pack_karts / unpack_karts`：72B `<BfffffI4ffffBBBBBHHfbBffff`。
  - `pack_snapshot_karts(karts, n, charge_time)`：31B `<BfffffI4BBBBBB`，flags 重算 bit4/bit5。
  - `EVENT_ITEM_GET/ITEM_USE/HIT = 1/2/3`；`pack_event(type, seq, tick, slot, a, b, c) -> 12B <BBBBHI4BB`。

**行为约束（spec §5.3/§5.4）：**
- 既有函数（validate_tuning/pack_tuning/pack_inputs/charge_byte/lap_events/mark_finishes/rank_karts/rank_changes/all_finished/build_results）语义不变。
- `pack_karts` 新字段缺省值：`item=0, spin_t=0, spin_rate=0, slow_t=0, slow_factor=1`；`unpack_karts` 返回表含新字段（1 基索引与 slot、id 约定不变）。
- `pack_snapshot_karts` 中 `flags` = `(flags & ~0x30) | (spin_t>0 and 0x10 or 0) | (slow_t>0 and 0x20 or 0)`；`drift_charge` 仍用 `charge_byte`。
- `pack_event` 的 `seq` 取 `seq % 65536`，`pad = 0`。

**Steps:**
- [ ] Step 1: 更新 `server/test/test_race.lua` 增加失败用例：72B pack/unpack 往返（含新字段显式值与非 1.0 slow_factor）、31B 快照（含 bit4/bit5 派生与 charge_byte 不变）、pack_event 12B 用 `string.unpack` 回读并验证 seq 截断（如 65536→0）。
- [ ] Step 2: 标准 `test_race` **由用户执行**确认失败。
- [ ] Step 3: 按 spec §5.3/§5.4 修改 `race.lua`。
- [ ] Step 4: 标准 `test_race` **由用户执行** → `RACE_TEST_OK`（等用户反馈）。
- [ ] Step 5: 汇报并等指令（建议提交信息：`feat: race v3 kart packing and item event encoding`）。

---

### Task 8: `hotfix.lua` items 热重载通道（S3-8 基础）

**Files:**
- Modify: `server/service/hotfix.lua`
- Modify: `server/test/test_hotfix.lua`

**Interfaces:**
- Consumes: Task 5 `items.validate`、`config.ITEMS_PATH`。
- Produces（spec §4.3）：`subscribe_items`/`unsubscribe_items`/`reload_items` 命令、`items_update` 推送、日志 `ITEMS_LOAD version=1 missile_speed=<g> box_respawn_s=<g>` / `ITEMS_RELOAD version=%d missile_speed=%g box_respawn_s=%g` / `ITEMS_RELOAD_FAIL err=<err>`；tuning 通道接口/日志/行为不变。

**行为约束（spec §4.3）：**
- 两个通道各自保存 path/current/version/last_content/订阅者；内容未变且非强制跳过；1 s 轮询同时检查两个文件；任一通道失败不影响另一通道（失败保留旧值）。
- 启动加载失败：tuning 保持 `TUNING_LOAD_FAIL`，items 打 `ITEMS_LOAD_FAIL`（`error`）；`reload_items` 返回 `true, current` 或 `false, err`。

**Steps:**
- [ ] Step 1: 更新 `server/test/test_hotfix.lua`：保持原有 tuning 用例；新增 items 通道用例——订阅后收到 `items_update` 计数、`reload_items` 改 `MISSILE_SPEED` 成功推送（断言 `ITEMS_RELOAD` 日志与返回 table）、非法值/语法错误/缺字段失败且保留旧值（`ITEMS_RELOAD_FAIL`）、tuning 与 items 互不影响；用例结束把 `items.lua` 恢复原内容并确认再次 reload 成功（或内容相同跳过）。
- [ ] Step 2: 标准 `test_hotfix` **由用户执行**确认失败（items 命令缺失）。
- [ ] Step 3: 按 spec §4.3 扩展 `hotfix.lua`。
- [ ] Step 4: 标准 `test_hotfix` **由用户执行** → `HOTFIX_TEST_OK`，且工作区 `server/service/rules/items.lua` 内容与测试前一致（等用户反馈）。
- [ ] Step 5: 汇报并等指令（建议提交信息：`feat: hotfix items reload channel`）。

---

### Task 9: KCP 服务端接入（`udp_rt.lua` VER=3 + HELLO ensure；`kcp_rt.lua` ensure/懒建）

**Files:**
- Modify: `server/service/udp_rt.lua`
- Modify: `server/service/kcp_rt.lua`

**Interfaces:**
- Consumes: 现有 `kcp_rt` 会话管理（`new_session`/`send_pkts`/`deliver`/`feed`/`send`）与 `udp_rt` HELLO/ch1 逻辑。
- Produces（spec §5.5）：
  - `udp_rt.lua`: `VER = 3`；ch0 `HELLO` 成功后 `skynet.send("kcp_rt", "lua", "ensure", th)`；ch1 `feed` 不变。
  - `kcp_rt.lua`: dispatch 新增 `ensure(th)`（`SESS[th]` 不存在且 `TOKENS[th]` 存在时建会话）；`send(th, bytes)` 在无会话但 `TOKENS[th]` 存在时懒建会话再发送；仍无会话打 `KCP_SEND_NO_SESSION th`。

**行为约束（spec §5.5）：**
- 不与 `agent.lua` 的 `kcp_msg` 回环冲突（本任务不改 `agent.lua`）。
- `ensure` 幂等（已有会话不重建）；`unregister_token` 现有清理逻辑不变；`new_session` 日志 `KCP_SESSION_NEW` 保留。

**Steps:**
- [ ] Step 1: 按 spec §5.5 修改 `udp_rt.lua` 与 `kcp_rt.lua`（`luac -p` 或 `lua -e` 语法检查可用时先做本地语法检查）。
- [ ] Step 2: 独立验证（可选前置，**由用户执行**）：临时把客户端/bot 包头版本对齐后跑 `--kcp-test`；正式回归在 Task 11 的 bot 适配后由用户执行——`tools/bot --kcp-test` 打印 `KCP_TEST_OK`，服务端日志出现 `KCP_SESSION_NEW` 且无多余 `KCP_SEND_NO_SESSION`。
- [ ] Step 3: 汇报并等指令（建议提交信息：`feat: kcp session ensure on hello and lazy send`）。

---

### Task 10: `room.lua` 道具阶段/事件/快照 v3 与 `test_room_items.lua`

**Files:**
- Modify: `server/service/room.lua`
- Create: `server/test/test_room_items.lua`
- Create: `server/test/test_stub_hotfix.lua`
- Create: `server/test/test_stub_udp.lua`
- Create: `server/test/test_stub_kcp.lua`
- Create: `server/test/test_stub_room_mgr.lua`

**Interfaces:**
- Consumes: Task 1 `tk.item_boxes`；Task 5 `rules.items`（`ITEM_*`、`pack`、`roll`、`make_boxes_blob`、`DRAW`）；Task 6 `core.items_config_valid/items_boxes_step/items_fire_missile/items_drop_banana/items_advance` 与常量 `ITEMS_CONFIG_SIZE/ITEM_BOX_SIZE/ITEM_MISSILE_SIZE/ITEM_BANANA_SIZE/MISSILE_WORLD_SIZE/BANANA_WORLD_SIZE`；Task 7 `race.pack_karts/unpack_karts/pack_snapshot_karts/pack_event`、`EVENT_ITEM_GET/USE/HIT`；Task 8 `hotfix` `subscribe_items/unsubscribe_items/items_update`；Task 9 KCP `ensure`/懒建 `send`；现有 `udp_rt.snapshot`、`kcp_rt.send`。
- Produces（spec §5.1/5.2/5.6）：
  - `room.lua` 状态字段：`items`（模块）、`track_boxes`、`current_items`、`items_blob`（64B）、`boxes_blob`（16×16=256B）、`missiles_blob`（8×20=160B）、`bananas_blob`（8×16=128B）、`prev_item_btn`（`{[slot]=bool}`，按 karts 槽下标）、`next_entity_id=1`、`evt_seq=0`；dispatch 新增/扩展 `items_update`（无返回值，push 调用）；`quit_room` 追加 `skynet.call("hotfix","lua","unsubscribe_items")`（spec §5.1；现有 `unsubscribe` 在代码中是 `skynet.send`，stub 需对两命令均 `skynet.ret` 以兼容）。
  - 日志：`ROOM_ITEMS_UPDATE key missile_speed=%g box_respawn_s=%g`、`ROOM_EVENT item_get slot=%d box=%d item=%d`、`ROOM_EVENT item_use slot=%d item=%d entity=%d`、`ROOM_EVENT hit slot=%d source=%d attacker=%d entity=%d`。
  - `send_snapshot` v3 载荷：`<I4B`(tick,n) + n×31B + `<H`(box_mask) + `<B`(n_missiles) + n×14B `<BBfff>`(id,owner,x,z,yaw) + `<B`(n_bananas) + n×10B `<BBff>`(id,owner,x,z)；经 `udp_rt.snapshot` 下发。
  - 事件下行：`skynet.send("kcp_rt","lua","send", m.token, bytes)`，对每个 `not m.offline` 成员逐条发送同一 12B 字节串。
  - Stub 测试服务（`server/etc/config` 的 `luaservice` 含 `./test/?.lua`，可由 `skynet.newservice("test_stub_*", owner)` 加载）：
    - `test_stub_hotfix.lua`：`skynet.register("hotfix")`；`local owner = ...`；`subscribe` ret `require "rules.tuning"`（默认表）；`subscribe_items` ret 纯数据副本（`version`、16 数值字段、`DRAW` 深拷贝，不含函数键）；`unsubscribe`/`unsubscribe_items` 转发 owner `("hotfix_unsub", which)` 且 `skynet.ret(skynet.pack(true))`；`reload`/`reload_items` ret `true, current`。
    - `test_stub_udp.lua`：注册 `udp_rt`；`snapshot(room, pids, blob)` 转发 owner `("udp_snapshot", room, blob)`；其他命令忽略。
    - `test_stub_kcp.lua`：注册 `kcp_rt`；`send(th, bytes)` 转发 owner `("kcp_send", th, bytes)`；`ensure` 忽略。
    - `test_stub_room_mgr.lua`：注册 `room_mgr`；`empty(key, addr)` 转发 owner `("room_empty", key, addr)`；其余命令忽略。
  - `test_room_items.lua`：捕获上述转发消息 + 自身 `dispatch("lua")` 收 `push`（race_start/race_end）；输出 `ROOM_ITEMS_TEST_OK`。

**行为约束（spec §5.1-§5.3/§5.6）：**
- 启动（`skynet.start` 前/初始化）：`local items = require "rules.items"`、`track_boxes = tk.item_boxes`、`current_items = skynet.call("hotfix","lua","subscribe_items")`、`items_blob = items.pack(current_items)`；`dispatch("lua")` 新分支 `items_update`：仅当参数为 table 且经 `items.validate` 通过时替换 `current_items`、`items_blob = items.pack(...)` 并 `skynet.error("ROOM_ITEMS_UPDATE key", "missile_speed=" .. current_items.MISSILE_SPEED, "box_respawn_s=" .. current_items.BOX_RESPAWN_S)`（`%g` 格式化，值非法忽略并打日志）。s2 的 `tuning_update` 分支保持不变；`enter/set_animal/finish_action/info` 仍有返回值，`ready` 仍为无返回 send 调用。
- `maybe_start`（进入 Racing 时）：`boxes_blob = items.make_boxes_blob(track_boxes)`、`missiles_blob = string.rep("\0", MISSILE_WORLD_SIZE)`、`bananas_blob = string.rep("\0", BANANA_WORLD_SIZE)`、`prev_item_btn = {}`、`next_entity_id = 1`、`evt_seq = 0`。
- `finish_race`：在构造/广播 `race_end` 之前清空道具世界（`boxes_blob = string.rep("\0", #boxes_blob)` 256B 全 0、`missiles_blob = string.rep("\0", 160)`、`bananas_blob = string.rep("\0", 128)`）、清空每车 `item=0, spin_t=0, spin_rate=0, slow_t=0, slow_factor=1`、`prev_item_btn={}`；之后 coasting 分支快照自然为空世界（`box_mask=0`、无实体），race_end 后不再发道具事件。
- `tick` Racing 分支 12 步顺序（以 spec §5.2 为准，`dt=1/30`，tick 开始时记录 `ev_tick = tick_count + 1`（等于步 4 自增后的 `tick_count`，发送事件与快照同 tick 编号）与 `active_mask`（非 abandoned 且非 finished 车））：
  1. 输入/旧名次：记录 `old_rank`、`karts[i].last_input_tick`、构造 `eff_inputs`（finished 槽用 `coast_input()`）——沿用 S2 逻辑。
  2. 道具使用阶段（`sim_step` 之前，按槽升序）：触发条件同时满足 `active_mask` 位为 1、`prev_item_btn[i] ~= true`（按下边沿）、`(eff_inputs[i].buttons & 2) ~= 0`、`karts[i].item ~= 0`、`karts[i].spin_t <= 0`（打转中不可用）。Boost：`item=0`、`drift_state=2`、`boost_t=current_tuning.BOOST_TIME`、`drift_t=0`、`drift_dir=0`（保留 `drift_charge`）、事件 `{ITEM_USE, slot=i-1, a=1, b=0}`。Missile：先分配 `eid=next_entity_id`，调 `core.items_fire_missile(missiles_blob, eid, i-1, pack_karts, n, active_mask, items_blob)`；`ok=true` 才采用新 blob、`item=0`、`next_entity_id = next_entity_id % 255 + 1`、事件 `{ITEM_USE, slot=i-1, a=2, b=eid}`；`ok=false`（满 8）保留道具、不耗 id、无事件。Banana：分配 `eid` 并推进 `next_entity_id = next_entity_id % 255 + 1`，调 `core.items_drop_banana(bananas_blob, eid, i-1, pack_karts, n, items_blob)`，采用新 blob、`item=0`、事件 `{ITEM_USE, slot=i-1, a=3, b=eid}`。阶段末对**所有槽**（含 inactive/finished，用 `eff_inputs`）更新 `prev_item_btn[i] = (((eff_inputs[i] and eff_inputs[i].buttons) or 0) & 2) ~= 0`。
  3. 物理推进：`core.sim_step(race.pack_karts(karts,n), race.pack_inputs(eff_inputs,n), n, track_blob, tuning_blob, cfg.TICK_DT)` → `race.unpack_karts`（含新字段）。
  4. tick 计数/时间：`tick_count = tick_count + 1`、`ms`、`last_now_ms = ms`（沿用 S2）。
  5. 圈/完赛/名次：`lap_events` → `mark_finishes` → finished 槽 `flags |= 8` → `rank_karts` → `rank_changes`（沿用 S2）。
  6. 道具箱阶段（sim 后）：`boxes_blob, picks = core.items_boxes_step(boxes_blob, #track_boxes, race.pack_karts(karts,n), n, active_mask, items_blob, cfg.TICK_DT)`；逐条解析 picks（`<B count + count×<BB`，0 基 kart/box 下标，条内顺序即 C 侧生成顺序）：`rank = karts[ki+1].rank or ki+1`（本 tick 最新名次）；`it = items.roll(current_items, rank, n, rng)`（`rng` 缺省 `math.random`，测试靠单权重 `DRAW` 确定）；`karts[ki+1].item = it`；事件 `{ITEM_GET, slot=ki, a=box_idx+1, b=it, c=0}`。
  7. 道具推进/命中阶段：`missiles_blob, bananas_blob, kblob, hits = core.items_advance(missiles_blob, bananas_blob, race.pack_karts(karts,n), n, active_mask, items_blob, cfg.TICK_DT)`；`karts = race.unpack_karts(kblob, n)`；逐条解析 hits（`<B` + `<BBBB`：`source, attacker, target, entity_id`）：事件 `{HIT, slot=target, a=source, b=attacker, c=entity_id}`。
  8. S2 事件广播（lap/finish、`rank_changes` 非空广播 `rank_change`）——沿用 S2。
  9. 道具事件发送：对 `ev_list` 按生成顺序逐条 `evt_seq = evt_seq % 65535 + 1`（1..65535 循环，无 0）、`bytes = race.pack_event(type, evt_seq, ev_tick, slot, a, b, c)`，并按类型打印恰好一行日志（get→`ROOM_EVENT item_get slot=%d box=%d item=%d`、use→`ROOM_EVENT item_use slot=%d item=%d entity=%d`、hit→`ROOM_EVENT hit slot=%d source=%d attacker=%d entity=%d`；不在生成阶段重复打印），再对每个 `not m.offline` 成员 `skynet.send("kcp_rt","lua","send", m.token, bytes)`。
  10. `send_snapshot` v3：构造 payload（`box_mask` 遍历 `boxes_blob` 第 k 箱偏移 `k*16+12` 的 active 字节，!=0 置 `bit k`；导弹遍历 8 槽偏移 `i*20` active!=0 按槽序写 `<BBfff>`；香蕉遍历 8 槽偏移 `i*16` active!=0 按槽序写 `<BBff>`）后 `skynet.send("udp_rt","lua","snapshot", skynet.self(), pids, blob)`。
  11. 完赛/超时判定：`all_finished` → `finish_race("all_finished", ...)`；`ms >= RACE_TIMEOUT_S*1000` → `finish_race("timeout", ...)`；否则 `next_tick()`（沿用 S2）。
  12. coasting 分支（非 Racing）：沿用 S2（全零输入 `sim_step`、unpack、finished `flags|=8`、tick、`send_snapshot()`、倒计时结束回 `clear_race_data`）；道具世界已清空（`box_mask=0`、无实体），不产生道具事件。
- `test_room_items.lua` 流程：起 4 个 stub（hotfix→udp→kcp→room_mgr，均 `skynet.newservice("test_stub_*", skynet.self())`），`local room = skynet.newservice("room", key)` 直接建房；用 4 个 `test_bootstrap` 假玩家（`test_bootstrap` 服务可作 dummy pid，沿用 `test_room.lua` 做法）；`skynet.call(room,"lua","enter",pid,name,token,animal)`（enter 有返回值）、`skynet.send(room,"lua","ready",pid,true)`（ready 无返回值必须 send）；`skynet.sleep` 等倒计时（`maybe_start` 用 `skynet.timeout(300)`=3s，推荐 sleep 330 帧=3.3s 进入 Racing）。进入后用 `skynet.send(room,"lua","items_update", cfg)` 注入确定性配置（放大 `PICKUP_RADIUS` 使起步附近必拾取、`BOX_RESPAWN_S` 缩短便于观察重生、放大 `MISSILE_TURN_RATE`/`MISSILE_HIT_RADIUS`/`BANANA_HIT_RADIUS`、`DRAW` 单权重锁定道具），依次验证：
  - 拾取：收到 `ITEM_GET` 事件与日志 `ROOM_EVENT item_get`；快照 `box_mask` 对应位由 1→0，重生冷却后恢复 1 并可再次拾取；
  - Boost 使用：`ITEM_USE a=1 b=0 c=0`、日志 `ROOM_EVENT item_use slot=%d item=1`；
  - 导弹使用+命中：`ITEM_USE a=2 b=eid c=0`、快照 `n_missiles>0` 且对应 id/owner、`HIT slot=target a=2 b=attacker c=eid`（target 为领先者）、目标快照 flags bit4|bit5 置位；日志 `ROOM_EVENT hit`；
  - 香蕉使用+命中：`ITEM_USE a=3 b=eid c=0`、快照 `n_bananas>0`、`HIT slot=target a=3 b=attacker c=eid` 且 `target != attacker`、目标 flags bit4|bit5；且放置者自己不触发命中；
  - 一名成员 `offline` 后其 token 不再收到 `kcp_send` 事件，其余在线成员收到相同字节流；
  - 输入帧构造：`skynet.send(room,"lua","inputs",pid, string.pack("<B", 1) .. string.pack("<I4bBBB", tick, steer, thr, brk, buttons))`（`buttons` bit1=2 为本帧 Z 使用）；使用边沿后下一帧 buttons 回 0。
  - 断言捕获事件 `<BBBBHI4BB`：`seq` 从 1 起按 `prev%65535+1` 连续递增、`pad==0`、字段合法（get: a∈1..16,b∈1..3,c=0；use: a∈1..3,c=0，b==0（a==1）或 b∈1..255（a∈{2,3}）；hit: a∈{2,3}, b!=slot, c>=1）、在线成员收到完全相同字节流且顺序一致、日志行数匹配；
  - 结束时对所有成员发送 `leave`，断言 hotfix stub 收到 `unsubscribe_items`、room_mgr stub 收到 `empty`，输出 `ROOM_ITEMS_TEST_OK` 后 `skynet.exit()`。

**Steps:**
- [ ] Step 1: 新建 4 个 stub 服务与 `server/test/test_room_items.lua`（先写断言，使当前 `room.lua` 失败）。
- [ ] Step 2: 标准 `test_room_items` **由用户执行**，确认失败（无 `items_update` 命令/无道具事件/快照非 v3）。
- [ ] Step 3: 按 spec §5.1-§5.3/§5.6 修改 `room.lua`（`quit_room` 现有 `unsubscribe` 是 `skynet.send`，新增的 `unsubscribe_items` 按 spec §5.1 用 `skynet.call("hotfix","lua","unsubscribe_items")`，stub 端对两命令均 `skynet.ret(true)`；`ready` 无返回值保持 send 不被测试 call）。
- [ ] Step 4: 标准 `test_room_items` **由用户执行** → 日志同时含 `ROOM_EVENT item_get`/`ROOM_EVENT item_use`/`ROOM_EVENT hit`/`ROOM_ITEMS_UPDATE key` 并以 `ROOM_ITEMS_TEST_OK` 结束；标准 `test_room` 回归 **由用户执行** → `ROOM_TEST_OK`（等用户反馈）。
- [ ] Step 5: 汇报并等指令（建议提交信息：`feat: room item tick stage, kcp item events and v3 snapshot`）。

---

### Task 11: 协议 v3 适配 bot 与 `dod_s2.py`

**Files:**
- Modify: `tools/bot/main.cpp`
- Modify: `tools/smoke/dod_s2.py`
- Modify（若头文件需对齐 v3 常量/接口）: `tools/bot/net.h` / `kcp_client.h`（默认不改逻辑；`kcp_client.h` 复用现有 API）

**Interfaces:**
- Consumes: Task 4 `protocol.h` v3（`tc_encode_header`/`tc_decode_header`、`tc_decode_snapshot` 新签名、`tc_decode_event`、`TC_CH_KCP`、`TC_VERSION=3`）；现有 `KcpClient`（`set_nodelay/set_wndsize/send/input/update/take_out/wait_snd`）；Task 10 服务端事件下行与 v3 快照。
- Produces:
  - `tools/bot/main.cpp`：普通模式在 HELLO 后建立 KCP 会话（`KcpClient kcp(th, on_msg)`，`nodelay(1,10,2,1)`、`wndsize(256,256)`、MTU 480），每轮 loop 调 `kcp.update(now_ms)` 并 `take_out()` 逐个 KCP 载荷加 16B UDP 头（`ChKcp=1`、seq 自增、ack 取最近快照 seq 或 0、`token_hash`）经现有 `--loss/--delay` 模拟（`tx_q`/`rx_q`，HELLO 不模拟）发出；`handle_packet` 对 `ch==TC_CH_KCP && th` 调 `kcp.input(payload)`（也经 `rx_q` 模拟），对 ch0 快照调用 v3 `tc_decode_snapshot(..., &box_mask, ms[8], &nm, bn[8], &nb)`；保留现有统计输出（`BOT_DONE` 字段不削）；`on_msg` 统计 12B 事件：长度==12、`tc_decode_event` 成功、`pad==0`、首条 `seq==1`、后续 `seq == prev%65535+1`（重复可记 dups，跳号/非法记 gaps/bad）；普通模式结束在 `BOT_DONE` 前打印 `KCP_EVT_OK count=N last_seq=M` 或 `KCP_EVT_FAIL count=N last_seq=M gaps=G dups=D bad=B`（`KCP_EVT_FAIL` 视为失败，收到 race_end 也退出 3）；`--kcp-test` 流程与输出 `KCP_TEST_OK` 不变（包头随 `TC_VERSION=3`）。
  - autopilot 自动用道具：最新快照己方 `item != 0 && (flags & 0x10) == 0` 时累计持有 tick，达 15 tick 的下一帧 INPUT `btn_u8 |= 2`（单帧 Z 脉冲，下一帧回 0 形成按下边沿），计数清零；仍持有则再等 15 tick 重试；打转或无道具计数清零；非 autopilot 恒定输入保持 `buttons=0`。
  - `tools/smoke/dod_s2.py`：`VER=3`；`SNAP_KART = struct.Struct("<BfffffI4BBBBBB")`（31B，末字节 `item`）；`UdpEnd.pump` 解析尾部 `<H box_mask`、`<B n_missiles` + n×`<BBfff>`、`<B n_bananas` + n×`<BBff>`（长度不足丢弃/告警）；kart 字典加 `"item"`，`last` 加 `"box_mask"/"missiles"/"bananas"`；其余断言与输出标记 `DOD_S2_OK`/`DOD_S2_FULL_OK`/`DOD_S2_SPECTATE_OK` 不变。

**行为约束（spec §6/§8.2）：**
- bot 的 UDP 总包头版本必须为 3；KCP 载荷经 `ChKcp` 包发送，单包总长 ≤512（超长丢弃告警）；KCP `update` 用单调时钟毫秒（steady clock）。
- 事件与快照均在 bot 主循环单线程处理；`on_msg` 回调不阻塞。
- `dod_s2.py` 头部注释同步为协议 v3；保持纯标准库、环境变量 `TCP_HOST/TCP_PORT/UDP_HOST/UDP_PORT/TRACK_PATH`；autopilot `±1.5m` 车道逻辑不动。

**Steps:**
- [ ] Step 1: 修改 `tools/bot/main.cpp`（v3 快照解码、KCP 事件接收与校验、自动用道具、`KCP_EVT_OK/FAIL` 输出）与 `tools/smoke/dod_s2.py`（`VER=3`、31B 车结构、快照尾部实体解析）。
- [ ] Step 2: 本地编译检查：按 `tools/bot/README.md` 重建 bot（`cmake -S tools/bot -B tools/bot/build -G Ninja; cmake --build tools/bot/build`）零错误；`python3 -m py_compile tools/smoke/dod_s2.py` 本地通过（`check_track.py` 等本地校验脚本同步 v2 已在 Task 1）。
- [ ] Step 3: 联调 **由用户执行**：`tools/bot/build/tickkart_bot --kcp-test 100 --udp-host <UDP_HOST> --loss 0.3 --delay 100` → `KCP_TEST_OK n=100 recv=100 bad=0`；2 个 autopilot bot 同房 chaos 整局（`--autopilot track --track shared/tracks/track01.json --seconds 300`，可叠 `--loss 0.05 --delay 50`）→ `BOT_DONE ... race_end=ok` 且 `KCP_EVT_OK count>0 last_seq=...`、服务端日志可见 `ROOM_EVENT item_get/item_use/hit`；`dod_s2.py all` → `DOD_S2_OK`/`DOD_S2_FULL_OK`/`DOD_S2_SPECTATE_OK` 全过
- [ ] Step 4: 汇报并等指令（建议提交信息：`feat: adapt bot and dod_s2 to protocol v3 with kcp event checks`）。

---

### Task 12: `tools/smoke/dod_s3.py` 端到端验收脚本（4 客户端整局 + 道具 + 热重载）

**Files:**
- Create: `tools/smoke/dod_s3.py`

**Interfaces:**
- Consumes: 协议 v3（包 16B 头 `<HBBI4I4I4`、快照 v3、事件 12B）；服务端 `room`/`hotfix`/`udp_rt`/`kcp_rt`；`items.lua` 文件与日志 `ITEMS_RELOAD`/`ITEMS_RELOAD_FAIL`/`ROOM_ITEMS_UPDATE`/`ROOM_EVENT`。
- Produces: 可独立运行的 4 客户端（纯 Python 标准库）整局验收脚本，输出 `DOD_S3_OK {...}`；异常非 0 退出并打印 `DOD_S3_FAIL ...`。

**行为约束（spec §8.2 验收 8/9）：**
- 环境变量：`TCP_HOST`/`TCP_PORT`/`UDP_HOST`/`UDP_PORT`/`TRACK_PATH` 沿用 `dod_s2.py`；`SERVER_LOG`（服务端日志文件路径）必需——缺失打印 `DOD_S3_NEED_SERVER_LOG` 退出码 2；`ITEMS_LUA_PATH` 默认 `server/service/rules/items.lua`。
- 登录/进房/ready/选 animal 流程与 `dod_s2.py` 相同；4 客户端各自 slot 0..3，30Hz 循环：赛道 `Autopilot` 按 slot 奇偶 `±1.5m` 车道；race_start 后发 HELLO（每 0.3 s 重发直至收到首帧快照）；INPUT 帧 `buttons` 默认 0，自动用道具规则同 Task 11（持 `item!=0 && (flags&0x10)==0` 计 15 tick 后一帧 `buttons=2`）。
- 内置最小 KCP 下行接收器（仅需 ACK 与事件交付）：IKCP 24B 头小端（conv u32, cmd u8, frg u8, wnd u16, ts u32, sn u32, una u32, len u32）；`cmd=81(PUSH)` 时：`sn == rcv_nxt` 则收 12B 完整消息（`frg=0` 单段事件）、`rcv_nxt++`，立即回 ACK 段（`cmd=82, sn=收到的 sn, una=rcv_nxt, wnd=256, len=0, conv=th`）；重复 sn 重发 ACK；ACK 经 UDP ch1 16B 头（VER=3, ch=1, seq 自增, ack=最新快照 seq 或 0, th）发回；校验回包 `ch==1`、ver=3、th 匹配、总长 ≤512；不实现上行 KCP 发送（客户端上行走 ch0 INPUT）。
- 整局断言（4 客户端 2 圈）：
  - 每客户端收 2 次 lap、finish 与 `race_end`；Results 约 5 s 后回 Ready，再发 `ready` 可收到新 `race_start`（slot 0..3 重排）；
  - 快照 v3 合法解析、tick 单调；观察到 `item` 非 0 → 0、`box_mask` 某位 1→0→1 且 1.0s 重生配置下回归间隔 ≤1.8s、`missiles` 与 `bananas` 非空快照各 ≥1 次、某车 `flags & 0x30 != 0`；
  - 事件 `pad==0`、`seq` 从 1 起 `prev%65535+1` 连续、4 客户端最终事件数量与 `(type,seq,tick,slot,a,b,c)` 序列完全一致；分类型计数 `item_get>0`、`item_use>0`、`hit>0` 且字段合法（get: a∈1..16,b∈1..3,c=0；use: a∈1..3,c=0，b==0（a==1）或 b∈1..255（a∈{2,3}）；hit: a∈{2,3}, b!=slot, c>=1）；
  - 与 `SERVER_LOG` 新增窗口内 `ROOM_EVENT item_get/item_use/hit` 行数/分类型计数一致。
- 热重载场景（第一局比赛进行中，`try/finally` 必恢复原文件并校验恢复后字节与备份一致）：
  1. 备份 `ITEMS_LUA_PATH` 原字节；把 `BOX_RESPAWN_S = 3.0` 改为 `1.0` 写回；轮询 `SERVER_LOG`（超时 2.5s，目标 spec ≤2s）等新的 `ITEMS_RELOAD version=<n> missile_speed=55 box_respawn_s=1` 与 `ROOM_ITEMS_UPDATE key ... box_respawn_s=1`，期间快照持续不断线；
  2. 恢复原文件，等 `ITEMS_RELOAD ... box_respawn_s=3` 与 `ROOM_ITEMS_UPDATE ... box_respawn_s=3`；
  3. 写入非法内容（如 `PICKUP_RADIUS = -1` 或语法错误）→ 等 `ITEMS_RELOAD_FAIL err=`，确认旧值仍生效（快照继续、事件仍可产生）；恢复原文件 → 等新的 `ITEMS_RELOAD ... box_respawn_s=3` 成功；
  4. finally 中无论成败都恢复原字节并校验一致（否则打印 `DOD_S3_RESTORE_FAIL` 非 0 退出）。
- 输出 `DOD_S3_OK {...}`（含 `events=<总数>`、`item_get/use/hit` 分类型计数、`last_seq`、箱重生观测间隔、热重载耗时 ms、`snapshots`、`kcp_clients=4`）；关闭全部 socket 后退出。

**Steps:**
- [ ] Step 1: 新建 `tools/smoke/dod_s3.py`（纯标准库，无第三方依赖）。
- [ ] Step 2: `python3 -m py_compile tools/smoke/dod_s3.py` 本地通过。
- [ ] Step 3: 联调 **由用户执行**（带 `SERVER_LOG` 启动服务端与 bot/dod）：`wsl -d Ubuntu -- bash -lc "cd /mnt/e/pro/TickKart && SERVER_LOG=<服务端日志路径> python3 tools/smoke/dod_s3.py"` → 输出 `DOD_S3_OK ...` 且 `git diff -- server/service/rules/items.lua` 为空（文件已恢复）。
- [ ] Step 4: 汇报并等指令（建议提交信息：`test: add S3 end-to-end smoke script dod_s3`）。

---

### Task 13: 客户端 KCP（`kcp_wrap` → `simcore.dll` → `KcpChannel`）与 `UdpRt` ch1

**Files:**
- Create: `simcore/include/simcore/kcp_wrap.h`
- Create: `simcore/src/kcp_wrap.cpp`
- Modify: `native_build/CMakeLists.txt`
- Create: `TickKart/Assets/Scripts/Net/KcpChannel.cs`
- Modify: `TickKart/Assets/Scripts/Net/UdpRt.cs`
- Modify（最小签名对齐，避免 Task 13→16 间编不过）: `TickKart/Assets/Scripts/Game/NetworkRunner.cs`（仅 `HandleSnapshot` 新签名/调用适配）
- Create: `TickKart/Assets/Tests/EditMode/KcpChannelTests.cs`
- 重编产物（由实现方执行 WIN-DLL 重编）: `TickKart/Assets/Plugins/SimCore/simcore.dll`

**Interfaces:**
- Consumes: 仓库内 `server/luaclib/kcp/ikcp.c/.h`（不修改）；Task 3 `items.cpp`（编入同一 DLL）；Task 4 `Protocol.cs` v3；现有 `UdpRt`（包头 `EncodeHeader/DecodeHeader`、`SendRaw`、`Simulator`、`Poll`）。
- Produces（spec §7.1）：
  - `kcp_wrap.h` C ABI（`extern "C"`）：`void* tc_kcp_create(uint32_t conv)`（默认 MTU 480，失败 NULL）、`void tc_kcp_destroy(void* h)`、`void tc_kcp_nodelay(void* h, int nd, int iv, int rs, int nc)`、`void tc_kcp_wndsize(void* h, int snd, int rcv)`、`void tc_kcp_setmtu(void* h, int mtu)`、`int tc_kcp_send(void* h, const void* data, int len)`（0 成功 / <0 失败）、`int tc_kcp_input(void* h, const void* data, int len)`（忽略返回值，ACK 等输出已入队）、`void tc_kcp_update(void* h, uint32_t now_ms)`（`ikcp_update` + `ikcp_flush`）、`int tc_kcp_recv(void* h, void* out, int cap)`（>0 长度 / 0 无消息 / <0 缓冲不足，不消费）、`int tc_kcp_take_output(void* h, void* out, int cap)`（FIFO 取一条：>0 长度 / 0 取完 / <0 缓冲不足且保留队首）、`int tc_kcp_wait_snd(void* h)`。
  - `kcp_wrap.cpp`：句柄 = `ikcpcb*` + 输出 FIFO 队列；`ikcp_setoutput` 回调把 `ikcp_send`/`input` 产生的每包拷贝入队（参考 `lua_kcp.c` 做法）；NULL/非法参数安全返回；`destroy` 幂等 NULL 安全。
  - `native_build/CMakeLists.txt`：`project(... C CXX)` 启用 C；DLL 源列表加 `../simcore/src/items.cpp`、`../simcore/src/kcp_wrap.cpp`、`../server/luaclib/kcp/ikcp.c`；include 目录加 `../server/luaclib/kcp`；保留 `WINDOWS_EXPORT_ALL_SYMBOLS`、`PREFIX ""`、`OUTPUT_NAME simcore`；`simcore/CMakeLists.txt` **不**加 kcp_wrap/ikcp（静态库不含）；`server/luaclib/CMakeLists.txt` 不变。
  - `KcpChannel`（`namespace TickKart.Net`，P/Invoke `[DllImport("simcore", CallingConvention = CallingConvention.Cdecl)]`）：`event Action<byte[]> OnMessage`；`void Open(uint conv, Action<byte[]> sendPacket)`（先 `Close()` 旧句柄 → `tc_kcp_create` → `nodelay(1,10,2,1)` → `wndsize(256,256)` → `setmtu(480)`；创建失败安全：记录错误、后续调用空操作）；`void Input(byte[] packet)`（未打开/空安全忽略）；`void Update(double nowSec)`（`now_ms=(uint)(nowSec*1000.0)` → update → 循环 take_output：>0 拷精确长度 `new byte[n]` 回调 `sendPacket`，0 停，<0 防御丢弃队首；循环 recv：>0 拷前 n 字节触发 `OnMessage(new byte[n])`，0 停）；`bool Send(byte[] message)`（`tc_kcp_send == 0`）；int 接收缓冲 ≥2048；`void Close()` 幂等（销毁句柄、清 sendPacket 回调）。
  - `UdpRt.cs`：新增 `event Action<byte[]> OnKcpPacket`、`long RxKcp`；`Poll` 中 token 匹配时：`ChUnreliable` 走 v3 `Protocol.DecodeSnapshot` 新签名并触发 `OnSnapshot(uint tick, Protocol.KartState[] karts, ushort boxMask, Protocol.SnapshotMissile[] missiles, Protocol.SnapshotBanana[] bananas, double localNow, uint seq, uint ack)`；`ChKcp` 且 `n > HeaderSize` → 拷贝 payload 触发 `OnKcpPacket`、`RxKcp++`（不计 `RxBad`）；其他/token 不匹配/过短 → `RxBad++`；新增 `void SendKcp(byte[] kcpPacket, double nowSec)`：`EncodeHeader(ChKcp, ++_seqOut, LastServerSeq, _tokenHash) + kcpPacket`，总长 >512 丢弃并告警，否则 `SendRaw(pkt, nowSec, true)`（走 `Simulator` 与 `TxPackets`）；`Open` 绑定成功末尾调用 `SendHello()`（重复无害，spec §7.1）。
  - `KcpChannelTests.cs`（EditMode NUnit）：A/B 两 `KcpChannel` 同 conv（如 `0xA1B2C3D4`），`sendPacket` 投递到模拟链路：固定种子 30% 丢包、0..100ms 随机延迟、虚拟时钟 10ms 步进调两端 `Update(virtualSec)` 驱动延迟队列与重传；双方各 `Send` 约 50 条唯一消息（长度与二进制内容各异），断言双方 `OnMessage` 按序收齐全部 50 条、不重不漏、KCP 载荷长度 ≤480；设最大虚拟时间上限防死循环；`Close` 幂等。

**行为约束（spec §7.1）：**
- 不新建 Kcp2k；客户端 KCP 复用 `ikcp.c` 编入 `simcore.dll`；`simcore.dll` 静态库构建（WSL `simcore` CMake）不引入 `kcp_wrap`/`ikcp`，避免重复符号。
- `UdpRt.Open` 重置会话态后 `SendHello()`；`Close()` 不清 `OnKcpPacket` 订阅（事件由 `NetworkRunner` 在 Start 订阅一次）。
- `KcpChannel` 在主线程 `Update` 内同步回调 `sendPacket`/`OnMessage`，不加锁；`nowSec` 允许回退（取 uint 毫秒由 ikcp 处理，不崩溃）。
- `NetworkRunner.HandleSnapshot` 仅按 Task 16 定义的新签名改参数列表与调用点，其余逻辑暂不变（完整集成在 Task 16）。

**Steps:**
- [ ] Step 1: 新建 `kcp_wrap.h/.cpp` 与 `KcpChannelTests.cs`（先写测试，预期编译失败/运行时未导出符号）。
- [ ] Step 2: 修改 `native_build/CMakeLists.txt`，执行 WIN-DLL 重编（`powershell -ExecutionPolicy Bypass -File native_build/build_windows.ps1`），确认 `TickKart/Assets/Plugins/SimCore/simcore.dll` 更新且导出 `tc_kcp_*` 符号（可用 `dumpbin /exports` 或等效工具检查，若环境可用）；WSL GTEST 全绿（静态库未受破坏）。
- [ ] Step 3: 实现 `KcpChannel.cs`；按 spec §7.1 扩展 `UdpRt.cs`（`OnKcpPacket`/`RxKcp`/v3 快照解码/`SendKcp`/`Open` 末尾 `SendHello`）；最小修改 `NetworkRunner.cs` `HandleSnapshot` 签名。
- [ ] Step 4: 验证通过：Unity EditMode `KcpChannelTests` 全绿（含丢包+延迟虚拟时钟回环）；Unity 编译零错误；既有 EditMode 回归全绿。
- [ ] Step 5: 汇报并等指令（建议提交信息：`feat: embed ikcp in simcore.dll with KcpChannel and UdpRt ch1`）。

---

### Task 14: 客户端 72B 状态常量与采样 `Item` 字段（`SimNative`/`SnapshotBuffer`）

**Files:**
- Modify: `TickKart/Assets/Scripts/Sim/SimNative.cs`
- Modify: `TickKart/Assets/Scripts/Interp/SnapshotBuffer.cs`
- Modify: `TickKart/Assets/Tests/EditMode/SnapshotBufferTests.cs`

**Interfaces:**
- Consumes: Task 2 `KartState 72B`；Task 4 `Protocol.KartState.Item` 与 `KartWireSize=31`。
- Produces:
  - `SimNative.KartStateSize = 72`（注释同步 `n×72B KartState`）；其余常量 `KartInputSize=13/TuningSize=108/TrackHeaderSize=24/TrackPointSize=12` 与 `sim_step` 签名不变。
  - `SnapshotBuffer.SampledKart` 新增 `public byte Item;`；`FillInterpolated` 赋 `Item = ka.Item`（离散取较早帧 a，不插值）；`FillExtrapolated` 与 `FillSingle` 赋 `Item = k.Item`（最新帧）。
  - `SnapshotBufferTests.cs`：帧 A `Item=2`、帧 B `Item=0` 时 t=0.5 采样 `Item==2`；外推/单帧分支取最新帧 `Item`；现有插值断言回归通过。

**行为约束（spec §3.1/§7.2）：**
- `SnapshotBuffer` 其余字段与插值/外推/采样逻辑完全不变；仅新增离散字段赋值。
- `SimNative` 仅改常量与注释，不改变 P/Invoke 签名（DLL 已在 Task 13 重编）。

**Steps:**
- [ ] Step 1: 更新 `SnapshotBufferTests.cs` 新增失败断言（`Item` 不存在→编译失败）。
- [ ] Step 2: 修改 `SimNative.cs`（`KartStateSize = 72` 与注释）与 `SnapshotBuffer.cs`（字段 + 三处 Fill 赋值）。
- [ ] Step 3: 验证通过：Unity EditMode 全绿（`SnapshotBufferTests`、`ProtocolGoldenTests`、`HudMathTests`、`TrackDataTests`、`KcpChannelTests`）。
- [ ] Step 4: 汇报并等指令（建议提交信息：`feat: client 72B kart state constant and sampled item field`）。

---

### Task 15: 道具可视化、尾焰、HUD 道具槽与 `HudMath`

**Files:**
- Create: `TickKart/Assets/Scripts/Game/ItemVisual.cs`
- Create: `TickKart/Assets/Resources/Props/ItemBox.prefab` / `Missile.prefab` / `BananaPeel.prefab` / `BoostItem.prefab`（含 `.meta`）
- Modify: `TickKart/Assets/Scripts/Game/KartView.cs`
- Modify: `TickKart/Assets/Scripts/Game/UiModels.cs`
- Modify: `TickKart/Assets/Scripts/Game/Hud.cs`
- Modify: `TickKart/Assets/Scripts/Game/HudMath.cs`
- Modify: `TickKart/Assets/Tests/EditMode/HudMathTests.cs`

**Interfaces:**
- Consumes: Task 1 `TrackData.ItemBoxes`（`List<TrackItemBox>{Id,X,Z,S}`，16 项）；Task 4 `Protocol.SnapshotMissile(Id,Owner,X,Z,Yaw)`、`Protocol.SnapshotBanana(Id,Owner,X,Z)`；现有 `Art/Props/BlueFlash/{ItemBox,Missile,BananaPeel,BoostItem}.fbx` 与 `Resources/PlaceholderLit.mat`；现有 `KartView` `_flameL/_flameR`；现有 `PlaceholderRacer.CreatePart`。
- Produces（spec §7.2/§7.3/§7.4）：
  - `ItemVisual`（`MonoBehaviour`）：`Init(TrackData track)` 按 `track.ItemBoxes` 建 16 箱实例（`Resources.Load<GameObject>("Props/ItemBox")`，缺失用程序化占位，位置 `(x, y抬高, z)`）；`ApplySnapshot(ushort boxMask, SnapshotMissile[] missiles, SnapshotBanana[] bananas, Protocol.KartState[] karts, float timeSec)`：箱 active[k]=(mask&(1<<k))!=0 显隐并按本地时间自转/上下浮动；导弹按 id 复用最多 8 池（位置 `(x, Alt, z)`、yaw 朝向，模型 +Z 前向修正；缓存非 owner 车的 XZ 供俯冲判定；纯客户端视觉，协议不含 y/target）；香蕉按 id 复用最多 8 池（`(x, 0, z)`）；未出现实体隐藏；`Clear()` 隐藏全部并清池与高度状态；`Tick(float timeSec, float dt)` 每帧推进箱动画与导弹梯形高度。
  - 导弹高度梯形曲线（纯客户端视觉常量，服务端/协议保持 2D）：`MissileCruiseAltitude = 2.2f`（巡航高度，明显高于车顶 ≈0.65 m）、`MissileLowAltitude = 0.8f`（发射/俯冲低高度，离地悬空不贴地）、`MissileClimbSpeed = 5.0f` m/s、`MissileDiveSpeed = 20.0f` m/s、`MissileDiveDist = 8.0f` m、`MissileDiveReleaseDist = 12.0f` m。新导弹首次出现 `Alt = MissileLowAltitude`、`Diving = false`（车头低处）；每帧取导弹到所有非 owner 车的最小 XZ 距离 `d`：`!Diving && d <= MissileDiveDist` → `Diving = true`；`Diving && d > MissileDiveReleaseDist` → `Diving = false`（迟滞防抖）；目标高度 `Diving ? MissileLowAltitude : MissileCruiseAltitude`，`Alt` 按 `目标高于 Alt ? MissileClimbSpeed : MissileDiveSpeed` 用 `MoveTowards` 线性逼近。效果：发射后上升 → 2.2 m 巡航平顶 → 将要命中俯冲下降 → 被扭开飞过（距离拉开）重新上升 → 再次接近再俯冲。
  - `Resources/Props/*.prefab` 4 个（通过 Unity MCP/编辑器脚本按现有 `Resources/Karts`/`Characters` 桥接方式创建）：由 `Art/Props/BlueFlash/<Name>.fbx` 实例化 + `Resources/PlaceholderLit.mat`，确保 `Resources.Load<GameObject>("Props/<Name>")` 可加载。
  - `KartView`：复用现有 `_flameL/_flameR` 橙色尾焰方块；`UpdateDriftEffects` 的 `boosting` 条件扩为 `LastDriftState == 2 || (LastFlags & 2) != 0`（本机与其他车均显示）。
  - `HudModel` 新增 `byte ItemHeld`、`string ItemToast = ""`、`float ItemToastRemaining`、`bool Spinning`、`bool Slowed`。
  - `HudMath.ItemDisplayName(byte item)`：0→`""`、1→`"加速"`、2→`"追踪导弹"`、3→`"香蕉"`、其他→`""`。
  - `Hud`（IMGUI 风格沿用现有 Hud）：底部居中约 96×96 道具槽：空槽深灰暗框；持有高亮边框 + 颜色块（加速=橙、导弹=红、香蕉=黄）+ 中文名（`HudMath.ItemDisplayName`）+ `[Z]`；观战显示观战目标持有道具且不显 `[Z]`；`Spinning` 在槽附近显示「失控！」，`Slowed` 显示「减速中」；`ItemToast`（`ItemToastRemaining>0`）在槽上方居中显示约 2s 淡出。

**行为约束（spec §7.2-§7.4）：**
- 客户端只渲染服务端状态，不做道具本地预测；`ItemVisual` 池化复用不频繁实例化；`Clear()` 后无残留可见物；导弹高度动画仅在客户端本地推进，不得影响服务端位置/命中。
- `LocalInput` Z 已映射 `buttons |= 2`（第 46 行），无需改动。
- `Hud` 不引用 `NetworkRunner`，只读 `HudModel`；`HudMath` 纯静态方法便于单测。

**Steps:**
- [ ] Step 1: 更新 `HudMathTests.cs` 新增 `ItemDisplayName` 0..3 与未知值断言（失败）。
- [ ] Step 2: 通过 Unity MCP 创建 4 个 `Resources/Props/*.prefab`（确认 `.prefab` 与 `.meta` 存在、可被 `Resources.Load` 加载）。
- [ ] Step 3: 实现 `ItemVisual.cs`；修改 `KartView.cs`、`UiModels.cs`、`HudMath.cs`、`Hud.cs`。
- [ ] Step 4: 验证通过：Unity EditMode 全绿（`HudMathTests` + 既有测试）；Unity 控制台无编译错误；4 个 prefab 路径存在且桥接正确。
- [ ] Step 5: 汇报并等指令（建议提交信息：`feat: item visuals, boost flame, hud item slot and display names`）。

---

### Task 16: `NetworkRunner` 集成（KCP 事件、道具视觉、HUD 与自动用道具）

**Files:**
- Modify: `TickKart/Assets/Scripts/Game/NetworkRunner.cs`

**Interfaces:**
- Consumes: Task 13 `KcpChannel`/`UdpRt.OnKcpPacket`/`SendKcp`/v3 `OnSnapshot`；Task 14 `SnapshotBuffer.SampledKart.Item`；Task 15 `ItemVisual`、`KartView` 尾焰、`HudModel` 新字段、`HudMath.ItemDisplayName`；Task 4 `Protocol.TkEvent`/`DecodeEvent`/`EvtItemGet/Use/Hit`；现有 `LocalInput.SetDrive`、`_spectating/_spectateSlot`、`ClearRaceState`。
- Produces（spec §7.2-§7.4）：
  - 字段：`KcpChannel _kcp`、`ItemVisual _itemVisual`、`ushort _latestBoxMask`、`SnapshotMissile[] _latestMissiles`、`SnapshotBanana[] _latestBananas`、`bool _hasSnapshotWorld`、`string _itemToast=""`、`float _itemToastRemaining`、`int _autoItemTicks`。
  - `HandleKcpMessage(byte[] payload)`：`Protocol.DecodeEvent` 成功 → 日志 `[TK] ITEM_EVENT type=%d seq=%d tick=%d slot=%d a=%d b=%d c=%d`；若事件 `slot == _slot`（本机）按类型设 toast：`ITEM_GET` → `"获得 " + HudMath.ItemDisplayName(b)`；`ITEM_USE` → `"使用了 " + HudMath.ItemDisplayName(a)`；`HIT` → `"被 " + HudMath.ItemDisplayName(a) + " 命中！"`；`_itemToastRemaining = 2f`；解码失败打警告日志。
  - 日志格式 `[TK] ITEM_EVENT type=%d seq=%d tick=%d slot=%d a=%d b=%d c=%d`；其余日志沿用现有 `Log` 封装。

**行为约束（spec §7.2-§7.4）：**
- 生命周期：
  - `Start`：`_udp = new UdpRt { Simulator = _sim }` 后创建 `_kcp = new KcpChannel()`、`_itemVisual = new ItemVisual()`（或按现有场景挂载方式），订阅一次 `_udp.OnKcpPacket += p => _kcp.Input(p)`、`_kcp.OnMessage += HandleKcpMessage`、`_udp.OnSnapshot += HandleSnapshot`；`_itemVisual.Init(track)` 在赛道数据就绪处调用。
  - `OnSession` 的 `_udp.Open(...)` 成功处与 `OnRaceStart` 的补 Open 处：先 `_kcp.Close()`，再 `_kcp.Open(_tokenHash, send => _udp.SendKcp(send, NowSec()))`（`_tokenHash` 与 `UdpRt` 使用的值一致）；`OnRoomKicked`（707 行附近）、`HandleDisconnect`（1623 行附近）、`CloseAll`（1748 行附近）追加 `_kcp?.Close()`；`OnKicked`/断线同时 `_itemVisual?.Clear()`、清实体缓存与 toast。
  - `race_start`/`OnRaceStart`、`race_end`/`OnRaceEnd`、回 Ready、`ClearRaceState`：清空 `_latestBoxMask/_latestMissiles/_latestBananas/_hasSnapshotWorld`、`_itemVisual.Clear()`、`_itemToast=""`、`_itemToastRemaining=0`、`_autoItemTicks=0`。
- `Update`：`_udp.Poll(now)` 后调 `_kcp.Update(now)`；本帧收到新快照则 `_itemVisual.ApplySnapshot(...)`（在 `HandleSnapshot` 内），每帧调 `_itemVisual.Tick(now, Time.deltaTime)`（推进箱动画与导弹梯形高度）；`_itemToastRemaining -= Time.deltaTime`（≤0 清空 `_itemToast`）。
- `HandleSnapshot`（Task 13 已改 v3 签名）：`if (_buf.Push(tick, karts, localNow, _udp.RttSec)) { _sawSnapshot = true; _latestTick = tick; _latestKarts = karts; _latestBoxMask = boxMask; _latestMissiles = missiles; _latestBananas = bananas; _hasSnapshotWorld = true; _itemVisual.ApplySnapshot(boxMask, missiles, bananas, karts, (float)localNow); }`。
- `SyncModels`：`int viewSlot = _spectating ? _spectateSlot : _slot;` 有有效采样 `k = _sampled[viewSlot]` 时：`hm.ItemHeld = k.Item; hm.Spinning = (k.Flags & 0x10) != 0; hm.Slowed = (k.Flags & 0x20) != 0;`；否则三者清零；`hm.ItemToast = _itemToast; hm.ItemToastRemaining = _itemToastRemaining;`（非 Racing/无采样时清 toast 显示）。
- autopilot 用道具（`UpdateInput` 的 autopilot 分支）：取 `_latestKarts` 中己方 `own`（`Id == _slot` 或按现有查找方式）：若 `own.Item != 0 && (own.Flags & 0x10) == 0` → `_autoItemTicks++`，若 `>= 15` 则本帧 `_input.SetDrive(steer, throttle, brake, 2)` 并 `_autoItemTicks = 0`（下一帧恢复 0 形成按下边沿），否则 `SetDrive(steer, throttle, brake, 0)`；若 `own.Item == 0 || (own.Flags & 0x10) != 0` → `_autoItemTicks = 0`；手动模式保持 `_input.Poll()`（Z 键已在 `LocalInput` 映射 `buttons |= 2`）。非 autopilot/观战不受影响。
- `HudModel` 与 `KartView` 仅在服务端快照/事件驱动下更新，不引入本地计时预测。

**Steps:**
- [ ] Step 1: 按上述约束修改 `NetworkRunner.cs`（字段/生命周期/Update/HandleSnapshot/SyncModels/UpdateInput/事件回调）。
- [ ] Step 2: 验证通过：Unity 编译零错误；EditMode 全绿。
- [ ] Step 3: 实机/联调验证 **由用户执行**：4 人整局（2 Unity autopilot + 2 bot 或 4 bot）确认：Unity Console 出现 `[TK] ITEM_EVENT ...` 且 seq 连续；道具箱 16 个按 `box_mask` 显隐/重生；导弹/香蕉沿快照位置显示与消失（导弹悬空高于车顶飞行，高度呈梯形：从车头低处上升至 2.2 m 巡航、将要命中时俯冲下降、被扭开飞过后重新上升再俯冲）；HUD 道具槽显示持有道具/颜色/名称/`[Z]`（观战不显 `[Z]`）、`toast` 约 2s、被打转显示「失控！」与减速「减速中」；Boost 车辆尾部橙色尾焰；Z 键（或 autopilot 15 tick 自动）使用道具；Results→Ready→再开一局后道具状态被清空；断线/被踢后 `ItemVisual` 清空无残留。
- [ ] Step 4: 汇报并等指令（建议提交信息：`feat: integrate item kcp events, item visuals and hud in network runner`）。

---

### Task 17: 汇总验收与文档（S3-10）

**Files:**
- Create: `docs/superpowers/reports/2026-12-19-s3-acceptance.md`
- Modify: `README.md`
- Modify: `server/README.md`
- Modify: `tools/bot/README.md`
- Modify: `docs/superpowers/plans/2026-12-13-tickkart-s2-s6-roadmap.md`（S3-1..S3-8 勾选）

**Interfaces:**
- Consumes: Task 1-16 全部产出与用户反馈的运行期测试结果。
- Produces: 脱敏验收报告（无真实 IP/凭据/主机名/绝对路径；记录命令、结果、数据、实施偏差与已知限制）；三处 README 更新（协议 v3、道具与 KCP 事件、bot `KCP_EVT_OK`、`dod_s3.py`、热重载说明）；roadmap 勾选 S3 条目。

**行为约束（spec §8.2/§8.3/§9）：**
- 实现方本地检查（必须全绿后汇报）：GTEST 构建+运行；LUACLIB 构建；WIN-DLL 重编；Unity EditMode（全部测试类）；`check_track.py`；`python3 -m py_compile` 所有改动/新增 Python 脚本；`git status` 确认 `server/service/rules/items.lua`、`server/service/rules/tuning.lua`、`shared/tracks/track01.json` 未被测试污染。
- 由用户执行的运行期验收清单（逐项记录结果到验收报告）：
  1. 标准 LUA 测试：`test_track`→`TRACK_TEST_OK`；`test_items`→`ITEMS_TEST_OK`；`test_core`→`CORE_TEST_OK`；`test_race`→`RACE_TEST_OK`；`test_hotfix`→`HOTFIX_TEST_OK`；`test_room_items`→`ROOM_ITEMS_TEST_OK`；`test_room`→`ROOM_TEST_OK`。
  2. bot：`tickkart_bot --kcp-test 100 --udp-host <UDP_HOST> --loss 0.3 --delay 100`→`KCP_TEST_OK`；autopilot chaos 整局→`BOT_DONE ... race_end=ok` 且 `KCP_EVT_OK count>0 last_seq=...`、服务端日志见 `ROOM_EVENT item_get/item_use/hit`。
  3. `dod_s2.py all`→`DOD_S2_OK`/`DOD_S2_FULL_OK`/`DOD_S2_SPECTATE_OK`；`dod_s3.py`（带 `SERVER_LOG`）→`DOD_S3_OK ...` 且 `git diff -- server/service/rules/items.lua` 为空。
  4. 热重载（可人工或经 dod_s3）：改 `BOX_RESPAWN_S` 3.0→1.0 或 `MISSILE_SPEED` 55→20，≤2s 内日志出现 `ITEMS_RELOAD version=... missile_speed=... box_respawn_s=...` 与 `ROOM_ITEMS_UPDATE key ...`；恢复原值再次触发；写坏 `items.lua` 出现 `ITEMS_RELOAD_FAIL err=` 且旧值继续生效。
  5. Unity 4 人整局带道具（2 Unity autopilot + 2 bot 或 4 bot）：道具槽/Z/箱/导弹/香蕉/尾焰/「失控！」/「减速中」/toast/Results→Ready→再开一局无残留。
  6. 公网服务器脱敏验收：≥2 人一轮含道具与 KCP 事件通道，记录观察结果（不写真实 IP/凭据）。
- 报告与 spec/plan 不加入 `.gitignore`；不自动 commit/push。

**Steps:**
- [ ] Step 1: 逐项执行实现方本地检查并记录结果；执行 `git status` 检查工作区无意外改动。
- [ ] Step 2: 更新 `README.md`、`server/README.md`、`tools/bot/README.md` 与 roadmap 勾选（协议 v3、道具说明、KCP 事件、bot 自动用道具与 `KCP_EVT_OK`、`dod_s3.py`、热重载步骤）。
- [ ] Step 3: 汇总用户运行期验收结果，编写脱敏 `docs/superpowers/reports/2026-12-19-s3-acceptance.md`（含命令、结果、数据、偏差、限制）。
- [ ] Step 4: 汇报并等指令（建议提交信息：`docs: S3 items acceptance report and docs update`）。

---

## Self-Review

**1. Spec 覆盖核对：**
- §1 目标/§1.1 数值（导弹 `slow_factor=0.4`/打转 1.0s/减速 1.5s；香蕉 `slow_factor=0.3`/打转 1.4s/减速 1.5s；受影响期间左右移动失效）→ Task 2（物理转向抑制）、Task 3（命中默认值/`apply_hit`）、Task 5（`items.lua` 默认与校验）、Task 10/11/12/15/16/17（测试与验收断言）。
- §2 轨道 v2 与 16 箱 → Task 1（TrackExporter/check_track/rules.track/TrackData + 测试）。
- §3.1/3.2 72B `KartState` 与 spin/slow/steer 抑制 → Task 2（+ gtest）、Task 7（格式串）、Task 14（`SimNative.KartStateSize=72`）。
- §3.3/3.4/3.5 结构体/常量/纯函数 → Task 3（+ `test_items.cpp`）、Task 6（Lua 绑定）。
- §3.6 Lua 绑定 → Task 6（+ `test_core.lua`）。
- §4.1/4.2 `items.lua` 抽取/权重/校验 → Task 5（+ `test_items.lua`）。
- §4.3 hotfix 双通道 → Task 8（+ `test_hotfix.lua`）、Task 10（`items_update` 分发 + `ROOM_ITEMS_UPDATE`）。
- §5.1-5.3/5.6 `room.lua` 集成/12 步顺序/事件/快照 v3/清理 → Task 10（+ `test_room_items.lua` + 4 stubs）。
- §5.4 `race.lua` 72B/31B/事件 → Task 7。
- §5.5 服务端 KCP `ensure`/懒建 → Task 9。
- §6 协议 v3（C++/C#/golden/黄金）→ Task 4（+ `test_protocol.cpp`/`ProtocolGoldenTests`）。
- §7.1 KCP 客户端（`kcp_wrap`/`simcore.dll`/`KcpChannel`/`UdpRt` ch1/`SendHello`）→ Task 13（+ `KcpChannelTests`）。
- §7.2 采样 `Item` 与 `ItemVisual` → Task 14/15/16。
- §7.3 `KartView` 尾焰/状态显示 → Task 15/16。
- §7.4 `HudModel`/`Hud`/`HudMath`/`LocalInput` → Task 15/16（`LocalInput` 已映射 Z 无需改）。
- §8.1 单测清单 → Task 1/2/3/4/5/6/7/8/10/13/14/15 各自测试步骤（`test_items.cpp`、`test_sim.cpp`、`test_core.lua`、`test_race.lua`、`test_hotfix.lua`、`test_room_items.lua`、`KcpChannelTests`、`SnapshotBufferTests`、`HudMathTests`、`ProtocolGoldenTests`）。
- §8.2 验收 1-9 → Task 10/11/12/17（bot `--kcp-test`/chaos `KCP_EVT_OK`、`dod_s2.py`、`dod_s3.py` 4 人整局/热重载/公网脱敏、Unity 整局）。
- §8.3 构建运行分工 → Global Constraints + Task 10-17 各 Steps 标注「由用户执行」。
- §9 文件结构 → 见「文件结构总览」与 spec §9（已同步 4 个 stub 测试服务）。
- §10 风险（KCP 丢包/乱序、事件 seq 回绕、热重载一致性、道具池上限）→ 在 Task 10/11/12/13 的断言与行为约束中覆盖（事件去重与 seq 连续性、`ITEMS_RELOAD_FAIL` 保留旧值、`KcpChannelTests` 丢包+延迟、8 槽满槽规则在 `test_items.cpp`）。

**2. 尺寸/类型/签名一致性：**
- 结构体尺寸：`KartState 72B`、`ItemConfig 64B`、`ItemBox 16B`、`ItemMissile 20B`、`ItemBanana 16B`、`SnapshotKart 31B`、`SnapshotMissile 14B`、`SnapshotBanana 10B`、`TcEvent 12B`、事件 `<BBBBHI4BB>`、`MISSILE_WORLD_SIZE=160`、`BANANA_WORLD_SIZE=128`、`ITEMS_CONFIG_SIZE=64`——在 Task 3/4/6/7/10/14 一致。
- 权重：`DRAW lead {boost=30,missile=30,banana=40}`、mid `35/35/30`、trail `45/45/10`——Task 5 与 spec §4.1 一致；`pick_segment`：`n<=1 || rank<=1 → lead`、`rank>=n → trail`、否则 mid。
- 新数值：`MISSILE_SLOW_FACTOR=0.4`、`MISSILE_SPIN_S=1.0`、`MISSILE_SLOW_S=1.5`、`BANANA_SLOW_FACTOR=0.3`、`BANANA_SPIN_S=1.4`、`BANANA_SLOW_S=1.5`、`SPIN_TURNS=2.0`——Task 2/3/5/10/12/15/17 一致（香蕉 `spin_rate=2π·2/1.4`，导弹 `4π`；减速/打转期间 `slow_t>0` 转向失效）。
- API 签名：`tc_decode_snapshot` v3 新签名（Task 4/11/13）；`UdpRt.OnSnapshot` 新参数顺序 `(tick, karts, boxMask, missiles, bananas, localNow, seq, ack)`（Task 13/16 一致）；`KcpChannel`（`Open/Input/Update/Send/Close/OnMessage`）在 Task 13 定义、Task 16 消费；`ItemVisual`（`Init/ApplySnapshot/Clear/TickIdle`）Task 15 定义、Task 16 消费；`HudModel` 新字段 Task 15 定义、Task 16 赋值；`HudMath.ItemDisplayName` Task 15 定义、Task 16 使用；`core.items_*` 返回顺序（spec §3.6）Task 6 实现、Task 10 消费；`race.pack_event(type, seq, tick, slot, a, b, c)` Task 7 定义、Task 10 调用；`items.validate/pack/roll/make_boxes_blob` Task 5 定义、Task 8/10 消费；`evt_seq = evt_seq % 65535 + 1`（1..65535）与 `pack_event` `% 65536` 在 Task 7/10/11/12 一致（首条 `seq==1`、后续 `prev%65535+1`）。
- 文件清单：`server/test/test_stub_hotfix.lua`、`test_stub_udp.lua`、`test_stub_kcp.lua`、`test_stub_room_mgr.lua` 已在 Task 10 与「文件结构总览」/spec §9 同步。

**3. 占位符扫描：**
- 已核对本计划无「TBD/TODO/implement later/fill in details」；没有预写完整实现代码（仅接口、行为约束与验证标准）；服务端/联调运行步骤均标注「由用户执行」；各 Task 以「汇报并等指令（建议提交信息：…）」结束。
- 时序一致性复核：Task 10 已按 spec §5.2 对齐——`ev_tick = tick_count + 1` 在 tick 开始记录（等于步 4 自增后的 `tick_count`，事件与快照同 tick 编号）；命中事件 `ITEM_USE` 字段为 `a=item, b=eid(Boost=0), c=0`、`HIT` 为 `slot=target, a=source, b=attacker, c=eid`（与 spec §6.3 表一致）；`finish_race` 将 boxes/missiles/bananas blob 全清零（coasting 快照 `box_mask=0` 无实体）。

**4. 遗留风险提示（实现阶段关注）：**
- Task 10 测试中 `rng` 随机性：通过 `items_update` 注入单权重 `DRAW` 段使 `roll` 结果确定，避免测试抖动。
- Task 13 WIN-DLL 重编需确认导出 `WINDOWS_EXPORT_ALL_SYMBOLS` 与 C 编译器 `project(... C CXX)` 均生效。
- Task 15 prefab 桥接需确认 Unity MCP 可用；若不可用，可用程序化占位兜底并在验收报告记录偏差。
