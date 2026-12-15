# TickKart

卡丁车联机原型（**S1 联机底座**）：Unity 6 客户端 + skynet（C + Lua）权威服务端。同一房间 key 的客户端可看到彼此的服务端权威移动（占位方块车），带 30Hz 快照插值、弱网模拟、断线 60s 重连、UDP 2s 告警/5s 暂离、TCP 心跳（5s ping / 15s 无 pong 断开暂离）与公网 systemd 一键部署。

## 架构

```
┌──────────────────────────────┐    TCP 9001 控制面（JSON）   ┌────────────────────────────────┐
│ Unity 客户端（TickKart/）    │◄────────────────────────────►│ skynet 服务端（server/）       │
│  LocalInput                  │  login/join_room/ready/...   │  tcp_gate → agent / room_mgr   │
│  TcpGate（后台读线程+队列）  │  ping/pong 心跳（5s/15s）    │  room：30Hz 逻辑 + 快照广播    │
│  UdpRt + SnapshotBuffer      │◄────────────────────────────►│  udp_rt（9002） / kcp_rt       │
│  PlaceholderRacer + 插值/外推│  UDP 9002 实时面（二进制）   │  simcore C++17（luaclib 模块） │
└──────────────────────────────┘                              └────────────────────────────────┘
        shared/：协议常量、赛道数据   simcore/：双端共享模拟核心（CMake）
        tools/bot/：无头测试客户端/压测   tools/smoke/：TCP/房间/UDP/DoD 冒烟验收脚本
```

## 目录说明

| 路径 | 说明 |
|---|---|
| `TickKart/` | Unity 6000.3.21f1 工程（URP 17.3 + Input System 1.20），核心脚本在 `Assets/Scripts/`（`Net/` 协议与网络、`Game/` NetworkRunner/场景占位） |
| `server/` | 服务端：`skynet/`（vendor 源码+构建产物）、`service/`（Lua 服务：tcp_gate/agent/room_mgr/room/udp_rt/kcp_rt）、`luaclib/`（`tickkart_core.so`、`lua_kcp.so` C 模块）、`etc/config`、`test/`、`deploy/`（构建/部署脚本与 systemd 单元） |
| `simcore/` | 服务端与客户端共享的 C++17 模拟核心（占位运动学），Windows 产 DLL / Linux 产 `.so`，含 gtest 单测 |
| `shared/` | 协议常量与赛道 JSON 等共享数据 |
| `tools/bot/` | C++ 无头 bot、弱网/KCP 测试、N 房×M bot 压测（`tickkart_bot.exe` / `tickkart_loadtest.exe`） |
| `tools/smoke/` | Python 冒烟与 S1 DoD 验收脚本（`tcp_login.py`、`room_flow.py`、`udp_move.py`、`dod_s1.py`） |
| `docs/superpowers/` | 规格（specs）、实现计划（plans）、验收报告（reports） |
| `runtime-data/` | 本地运行产物（打包 exe、日志、部署 tar 等），不入库 |

## 端口与配置

| 端口/协议 | 用途 |
|---|---|
| TCP `9001` | 控制面：u32 大端长度 + UTF-8 JSON（`login`/`join_room`/`ready`/`ping`/`pong`，下行 `session`/`room_joined`/`room_state`/`countdown`/`race_start`/`error`） |
| UDP `9002` | 实时面：16B 小端头（magic `0x544B`、ver 1、ch、seq、ack、token_hash）+ ch0 payload（`0=HELLO`、`1=INPUT`、`2=SNAPSHOT`）；ch=1 为 KCP 通道 |

全局参数在 `server/service/config.lua`：`MAX_PLAYERS_PER_ROOM=4`、`TICK_HZ=30`、`SNAPSHOT_HZ=30`、`RECONNECT_GRACE_S=60`、`UDP_AWAY_S=5`、`TCP_PING_INTERVAL_S=5`、`TCP_PONG_TIMEOUT_S=15`。

## 快速开始

环境：Windows + WSL2 Ubuntu（gcc/make/cmake/python3）、Unity 6000.3.21f1、C++17 工具链（MinGW/Ninja 或任意，供 bot 构建）。

```bash
# 1) 服务端构建（WSL，仓库根目录）——构建 skynet + luaclib 并打包到 runtime-data/deploy/
bash server/deploy/build.sh

# 2) 本地启动服务端（WSL，前台运行；开发联调）
cd server && ./skynet/skynet etc/config

# 3) 冒烟（WSL，另开终端；默认连 127.0.0.1，可用 HOST/TCP_HOST/UDP_HOST 指向远端）
python3 tools/smoke/tcp_login.py
python3 tools/smoke/room_flow.py
python3 tools/smoke/udp_move.py
python3 tools/smoke/dod_s1.py all        # DoD 验收：房间隔离/重连/心跳

# 4) bot 与压测（构建见 tools/bot/README.md）
cmake -S tools/bot -B tools/bot/build -G Ninja
cmake --build tools/bot/build
tools/bot/build/tickkart_loadtest.exe --host <IP> --udp-host <IP> --rooms 10 --bots-per-room 4 --seconds 600
```

Unity 客户端：用 Unity 6000.3.21f1 打开 `TickKart/` 工程，构建 Windows64 独立包；打包产物可用 CLI 参数直连服务端（示例）：

```powershell
TickKart.exe --tk-tcp-host <IP> --tk-udp-host <IP> --tk-room <key> --tk-name A --tk-auto --tk-ready --tk-autopilot --tk-steer 0.45 --tk-seconds 26
```

## 公网部署（systemd）

```bash
# 在 WSL 中执行：构建 → tar → scp → 安装到 /opt/tickkart/server → systemctl restart tickkart
# 私钥需为 600 权限（WSL 内 ~/.ssh/ 下）；远端用户需可免密 sudo
SSH_KEY=~/.ssh/<key> bash server/deploy/deploy.sh <user>@<host>
```

服务器要求：Linux x86_64（Ubuntu 等，带 systemd）、9001/TCP 与 9002/UDP 在云安全组/防火墙放行。部署后：

```bash
systemctl status tickkart
journalctl -u tickkart -f            # 服务端日志（TICKKART_BOOT_OK / GATE_LISTEN / AGENT_* / UDP_*）
python3 tools/smoke/tcp_login.py     # HOST=<公网IP> 验证外网连通
```

详细的服务端说明见 [server/README.md](server/README.md)。

## 已知限制（S1 范围）

- 运动学为占位实现（直线加速+转向+边界墙），无道具、圈数/进度/名次、碰撞、漂移与回放（S2 起）。
- 开赛后新成员不能加入；Racing 无结算/回房，倒计时 3s 后持续比赛。
- 赛中 TCP 断开重连回房后进入观战（`race_start.spectator=true`），不恢复驾驶；Ready/Countdown 阶段断线重连可正常继续。
- 房间不持久化（服务端重启即清空）；token 为 31bit 随机整数。
- Unity 侧仅 EditMode 单测（13 项）；双端/混合房/重连/弱网验收由打包 exe 的 CLI autopilot 与 Python 脚本完成。

## 文档

- 规格：`docs/superpowers/specs/2026-12-13-tickkart-server-design.md`
- 计划：`docs/superpowers/plans/2026-12-13-tickkart-s1-networking.md`
- 验收报告：`docs/superpowers/reports/2026-12-13-s1-acceptance.md`
- Bot 使用说明：`tools/bot/README.md`
