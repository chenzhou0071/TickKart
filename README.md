# TickKart

卡丁车联机原型（**S3 道具系统**）：Unity 6 客户端 + skynet（C + Lua）权威服务端。在 S2（完整卡丁车物理/赛道进度/名次/2 圈比赛状态机/热重载）基础上新增道具层：赛道 16 个道具箱（4 组×4 并排，3s 重生）、按名次段加权抽取加速/追踪导弹/香蕉三种道具、命中打转+减速（导弹减速强于香蕉，受影响期间左右转向失效）、道具规则独立热重载；协议 v3（快照含道具槽、箱掩码与导弹/香蕉实体；12B 道具事件走 KCP ch=1 可靠通道）；客户端含 3D 道具槽预览（框内模型旋转+名称）、道具箱/导弹/香蕉 3D 表现、Boost 尾焰、命中「失控！」「减速中」提示与 toast、Z 键使用道具（autopilot 自动使用）。

## 架构

```
┌──────────────────────────────────┐    TCP 9001 控制面（JSON）   ┌──────────────────────────────────────┐
│ Unity 客户端（TickKart/）        │◄────────────────────────────►│ skynet 服务端（server/）             │
│  LocalInput / TrackPilot(自动)   │  login/join_room/ready/...   │  tcp_gate → agent / room_mgr         │
│  TcpGate（后台读线程+队列）      │  事件：lap/finish/rank_change│  room：30Hz tick + v3 快照广播        │
│  UdpRt + KcpChannel + Snapshot   │  /race_end/room_kicked       │  hotfix：tuning.lua + items.lua 双通道│
│  ItemVisual/ItemSlotPreview/Hud  │◄────────────────────────────►│  udp_rt（9002）/ kcp_rt（ch1 事件）   │
│  KartView/Minimap/LobbyPanel     │  UDP 9002 实时面（二进制）   │  simcore C++17（物理/赛道/道具/协议） │
└──────────────────────────────────┘  ch0 快照/输入  ch1 KCP 事件 └──────────────────────────────────────┘
        shared/：协议常量、赛道数据   simcore/：双端共享模拟核心（CMake + gtest）
        tools/bot/：无头测试客户端（含赛道自动驾驶）/压测   tools/smoke/：TCP/房间/UDP/赛道/DoD 冒烟验收脚本
```

## 目录说明

| 路径 | 说明 |
|---|---|
| `TickKart/` | Unity 6000.3.21f1 工程（URP 17.3 + Input System 1.20）：`Assets/Scripts/Net/`（协议 v3/TCP/UDP/KcpChannel/JSON）、`Sim/`（原生插件绑定，KartState 72B 含 item 字段）、`Game/`（NetworkRunner/LocalInput/TrackData/TrackVisual/KartView/ItemVisual/ItemSlotPreview/Hud/Minimap/LobbyPanel/TrackPilot/NetSimulator）、`TrackAuthoring/`（赛道导出工具）；`Assets/Art/{Karts,Characters,Props}` 与 `Assets/Resources/{Karts,Characters,Props}`（BlueFlash 车模/角色 + 道具箱/导弹/香蕉/加速 Prefab）；`Assets/Tests/EditMode`（42 例） |
| `server/` | 服务端：`skynet/`（vendor 源码+构建产物）、`service/`（Lua 服务：tcp_gate/agent/room_mgr/room/udp_rt/kcp_rt/hotfix，以及 `rules/{tuning,items,track,race}.lua`）、`luaclib/`（`tickkart_core.so`、`lua_kcp.so` C 模块）、`etc/config`、`test/`（test_core/track/items/race/hotfix/room/room_items 及 4 个 stub）、`deploy/`（构建/部署脚本与 systemd 单元） |
| `simcore/` | 服务端与客户端共享的 C++17 模拟核心：赛道投影/检查点/回绕、载具物理（漂移/Boost/碰撞/倒车）、道具规则（道具箱/导弹追踪/香蕉/命中叠加）、协议 v3 编解码，Windows 产 DLL / Linux 产 `.so`，含 gtest 单测（64 例） |
| `shared/` | `tracks/track01.json`（漂移回环赛道 "TickKart Drift Loop"，schema v2，3207 点 / 约 1603.5m / 路宽 14m / 8 检查点 / 16 个道具箱 4 组×4 并排）、`vectors/golden.json`（C++/C# 双端黄金样本，含 v3 快照与 12B 道具事件） |
| `tools/bot/` | C++ 无头 bot（含 `--autopilot track` 赛道自动驾驶、自动用道具、KCP 道具事件接收校验 `KCP_EVT_OK/FAIL`）、弱网/KCP 测试、N 房×M bot 压测（`tickkart_bot.exe` / `tickkart_loadtest.exe`） |
| `tools/smoke/` | Python 冒烟与 DoD 验收脚本（`check_track.py`、`tcp_login.py`、`room_flow.py`、`udp_move.py`、`dod_s1.py`、`dod_s2.py`、`dod_s3.py`） |
| `docs/superpowers/` | 规格（specs）、实现计划（plans）、验收报告（reports） |
| `runtime-data/` | 本地运行产物（打包 exe、日志、部署 tar 等），不入库 |

## 端口与配置

| 端口/协议 | 用途 |
|---|---|
| TCP `9001` | 控制面：u32 大端长度 + UTF-8 JSON。上行 `login`/`join_room{key,animal?}`/`ready`/`set_animal`/`finish_action{action:"spectate"}`/`pong`；下行 `session`/`room_joined`/`room_state`/`countdown`/`race_start`/`lap`/`finish`/`rank_change`/`race_end`/`room_kicked`/`error`/`ping` |
| UDP `9002` | 实时面：16B 小端头（magic `0x544B`、ver 3、ch、seq、ack、token_hash）+ ch0 payload（`0=HELLO`、`1=INPUT` 每帧 8B、`2=SNAPSHOT` v3：`tick + n` + 每车 31B（id/x/y/z/yaw/speed/last_input_tick/laps_done/rank/drift_state/flags/drift_charge/item）+ `box_mask(u16)` + 导弹数(1B)+每枚 14B（id/owner/x/z/yaw）+ 香蕉数(1B)+每个 10B（id/owner/x/z））；ch=1 为 KCP 通道（可靠有序下发 12B 道具事件 `<BBBBHIBB>`：type/a/b/c/seq/tick/slot/pad，type 1=item_get 2=item_use 3=hit；`kcp_wrap` 编入 `simcore.dll`，客户端 `KcpChannel`） |

`server/service/config.lua` 主要参数：`MAX_PLAYERS_PER_ROOM=4`、`TICK_HZ=30`、`SNAPSHOT_HZ=30`、`TOTAL_LAPS=2`、`RACE_TIMEOUT_S=240`、`RESULTS_DURATION_S=5`、`FINISH_COAST_S=5`、`RECONNECT_GRACE_S=60`、`UDP_AWAY_S=5`、`TCP_PING_INTERVAL_S=5`、`TCP_PONG_TIMEOUT_S=15`、`TUNING_PATH="service/rules/tuning.lua"`、`ITEMS_PATH="service/rules/items.lua"`、`ANIMALS={fika,mimi,mochi,pudding}`、`DEFAULT_ANIMAL="fika"`。

玩法数值集中在 `server/service/rules/tuning.lua`（27 项，唯一数值来源，每 tick 打包 27×f32=108B 传给 sim_core）：极速 30 m/s、满抓地转向角速度 2.3 rad/s、街机式漂移甩尾（锁定甩尾方向、转向倍率 1.2、侧滑角稳态约 0.46 rad、反打 0.4 倍收弧；漂移有摩擦减速，手刹按本次漂移蓄力 5→10 m/s²；漂移蓄力按集气槽累计存储：单次满蓄 1.2s 或约 2~3 次短漂移攒满，未满松手保留已存进度，攒满松手自动 Boost 1.5s 并清空槽、极速 ×1.3；HUD 集气条常驻显示累计进度与百分比）、倒车极速 6 m/s、撞墙 ×0.75（沿墙滑动）、撞车 ×0.85 + 回弹冲量（前/后撞改速度、对撞反弹、侧撞借侧滑角偏转弹开）、普通态转向限速 22 m/s 等。修改该文件后服务端 ≤1s 自动热重载并推送到所有房间（日志 `TUNING_RELOAD version=<n> max_speed=<v>`；非法内容打印 `TUNING_RELOAD_FAIL` 并保留旧值）。

道具数值与抽取权重集中在 `server/service/rules/items.lua`（16 项字段 + `DRAW` 权重表，热重载时打包 64B=16×f32 传给 sim_core）：拾取半径 2.5m、箱重生 3.0s（单槽：已持道具不再拾取）、导弹速度 55 m/s、转向速率 2.2 rad/s、命中半径 1.8m、打转 1.0s、减速至 40%×1.5s、车头前 1.5m 发射；香蕉每车上限 2、命中半径 1.6m、打转 1.4s、减速至 30%×1.5s、车后 1.5m 放置；被打转/减速期间左右转向失效；`DRAW` 按名次段加权（lead 30/30/40、mid 35/35/30、trail 45/45/10，对应加速/导弹/香蕉；单人房或第一名取 lead，最后一名取 trail，其余 mid）。修改该文件后同样 ≤1s 热重载（日志 `ITEMS_RELOAD version=<n> missile_speed=<v> box_respawn_s=<v>`、房间 `ROOM_ITEMS_UPDATE`；非法内容打印 `ITEMS_RELOAD_FAIL` 并保留旧值）。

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
./simcore/build/tests                                      # 64 例全 PASS
for t in test_core test_track test_items test_race test_hotfix test_room_items test_room; do
  sed 's/start = "main"/start = "'"$t"'"/' server/etc/config > /tmp/config.$t
  (cd server && timeout 30 ./skynet/skynet /tmp/config.$t 2>&1 | grep -aE '_OK|FAIL')
done

# 5) bot 与压测（构建见 tools/bot/README.md）
cmake -S tools/bot -B tools/bot/build -G Ninja
cmake --build tools/bot/build
tools/bot/build/tickkart_loadtest.exe --host <IP> --udp-host <IP> --rooms 10 --bots-per-room 4 --seconds 600
```

Unity 客户端：用 Unity 6000.3.21f1 打开 `TickKart/` 工程，构建 Windows64 独立包到 `runtime-data/build/`；**打包后需复制赛道数据** `shared/tracks/track01.json` → `runtime-data/build/shared/tracks/track01.json`（`TrackData` 从 exe 同级/向上查找 `shared/tracks/track01.json`，缺失则回退占位场地）。打包产物可用 CLI 参数直连服务端（示例）：

```powershell
# 自动进房+准备+赛道自动驾驶（纯追踪，2 圈；autopilot 持有道具时自动用）
TickKart.exe --tk-tcp-host <IP> --tk-udp-host <IP> --tk-room <key> --tk-name A --tk-auto 1 --tk-ready 1 --tk-autopilot 1 --tk-seconds 240
# 手动迷你大厅（界面内填昵称/room key，点击进入房间/准备/切换动物）
TickKart.exe --tk-tcp-host <IP> --tk-udp-host <IP> --tk-auto 0 --tk-ready 0 --tk-seconds 0
```

CLI 开关：`--tk-tcp-host`/`--tk-tcp-port`/`--tk-udp-host`/`--tk-room`/`--tk-name`/`--tk-auto`/`--tk-ready`/`--tk-autopilot`/`--tk-steer`/`--tk-delay`（弱网延迟 ms）/`--tk-loss`（丢包 %）/`--tk-drop-at`（第 N 秒模拟 TCP 断开并自动重连观战）/`--tk-finish spectate|continue`（完赛自动选观战 / 最后完赛者自动查看战绩）/`--tk-seconds`/`--tk-log`；也可写 `runtime-data/client.json`。手动操作：方向键/空格驾驶，**Z 键使用道具**；HUD 中下道具槽显示持有道具的 3D 旋转模型与名称（观战不显示 `[Z]`），命中打转显示「失控！」、减速显示「减速中」，拾取/使用/命中弹出约 2s 提示。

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

## 已知限制（S3 范围）

- 赛道为占位渲染（路面带 + 黄色边界 + 起终点线），正式场景/美术、预测校正、回放留给 S4–S6；当前仅 `track01` 一张图（2 圈制）。
- 道具表现只由服务端快照/事件驱动（不做本地预测）：道具箱按 `box_mask` 显隐，导弹/香蕉位置来自快照插值（导弹客户端表现带梯形高度：车头低处发射→2.2m 巡航→命中前俯冲，被扭开飞过后重新上升再俯冲），道具槽/尾焰/命中提示来自最新快照与事件。
- 协议 v3 为破坏性升级（包头 ver 3、快照 31B/车 + 尾部实体、12B 事件走 KCP ch=1）：旧 v2 客户端无法连接新服务端，需同版本部署客户端与服务端。
- 道具为单槽，已持道具时不拾取；场上同时最多 8 枚导弹、8 个香蕉（池满时新使用无效）。
- 观战不恢复驾驶：赛中掉线重连或完赛选择观战后输入被服务端忽略；观战者可用鼠标左键/右键切换目标（2 人局循环），完赛弹窗可点「观战」。最后完赛者（`all_finished`）完赛后同样滑行 5s（`race_end.coast_s`）并显示成绩弹窗，按钮为「继续」：点击立刻弹出战绩面板，倒计时结束自动弹出；超时结束（`timeout`）则直接停并弹战绩面板。
- 开赛后新成员不能加入（`IN_RACE`）；赛中 offline 即 abandoned，赛末仍 offline 自动踢出房间（`room_kicked{reason="race_end_offline"}`）。
- 房间不持久化（服务端重启即清空）；token 为 31bit 随机整数。
- Unity 侧仅 EditMode 单测（42 项）；端到端验收由打包 exe 的 CLI autopilot/bot 与 `tools/smoke/dod_s2.py`/`dod_s3.py` 完成。

## 文档

- S1 规格/计划/验收报告：`docs/superpowers/specs/2026-12-13-tickkart-server-design.md`、`docs/superpowers/plans/2026-12-13-tickkart-s1-networking.md`、`docs/superpowers/reports/2026-12-13-s1-acceptance.md`
- S2 规格/计划/验收报告（本地文档，`.gitignore` 忽略、未入库）：`docs/superpowers/specs/2026-12-15-tickkart-s2-vehicle-progress-design.md`、`docs/superpowers/plans/2026-12-15-tickkart-s2-vehicle-progress.md`、`docs/superpowers/reports/2026-12-15-s2-acceptance.md`
- S3 规格/计划/验收报告：`docs/superpowers/specs/2026-12-19-tickkart-s3-items-design.md`、`docs/superpowers/plans/2026-12-19-tickkart-s3-items.md`、`docs/superpowers/reports/2026-12-19-s3-acceptance.md`
- 路线计划：`docs/superpowers/plans/2026-12-13-tickkart-s2-s6-roadmap.md`
- Bot 使用说明：`tools/bot/README.md`
