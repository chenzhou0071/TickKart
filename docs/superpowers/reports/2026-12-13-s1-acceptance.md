# TickKart S1 联机底座验收报告

- 日期：2026-12-15（含 TCP 控制面心跳补充复验见 §8、Task 15 公网部署验收见 §9）
- 对照：`docs/superpowers/specs/2026-12-13-tickkart-server-design.md` §5.7（S1 DoD 六条）、`docs/superpowers/plans/2026-12-13-tickkart-s1-networking.md` Task 14 / Task 15
- 结论：**DoD ①–⑥ 全部通过**
- 原始日志：`runtime-data/logs/`（运行时数据不入库，日志文件名见 §7）

## 1. 结论汇总

| # | DoD 条目（规格 §5.7） | 结果 | 关键证据 |
|---|---|---|---|
| ① | 两个 Unity 客户端同 key 进房，100ms 延迟 + 2% 丢包下平滑互见 | 通过 | 双端 rate 30/s、rtt 129–132ms、warn=0、位置镜像；`t14_dod1_A/B.log` |
| ② | bot×3 + 真人×1 混合房间正常 | 通过 | Unity karts=4 rate 30/s rtt ~130ms warn=0；3 bot `karts=4`、tick=896 一致；`t14_dod2_*.log` |
| ③ | 断线 60s 内重连回房成功，超时被移出 | 通过 | Unity 赛中重连同 pid/token、spectator=true；恢复 0.005s、超时 59.99s 移出；`t14_dod3u_*.log`、`t14_dod_all.log` |
| ④ | 不同 key 房间完全隔离，第 5 人 ROOM_FULL | 通过 | 两房 room_id 82/83 成员/快照互不交叉；第 5 人 `ROOM_FULL`；`t14_dod_all.log` |
| ⑤ | 10 房 × 4 bot 压测 10 分钟，单核 CPU 与带宽无异常增长 | 通过 | 40/40 完成、errors=0、missed_ticks=0；CPU 平均 6.6%（峰值 10%）、RSS 23.0MB 恒定、~1.72Mbps 平稳、30Hz/bot |
| ⑥ | 公网服务器（Linux systemd）部署成功，外网可连 | 通过 | 公网 Ubuntu 26.04 `systemd` 服务 `tickkart.service` active（`/opt/tickkart/server`）；外网 `TCP_LOGIN_OK` / `ROOM_FLOW_OK` / `UDP_MOVE_OK`；`t15_public_*.log`、详见 §9 |

## 2. 环境与构建

| 项 | 值 |
|---|---|
| 宿主机 | Windows 11（25H2），PowerShell 5.1 |
| 服务端 | WSL2 Ubuntu（用户 `<wsl-user>`），skynet + Lua 5.5.1，WSL IP `<wsl-ip>`；压测期间 skynet pid=1155，心跳复验期间 skynet pid=460 |
| 公网服务器 | 腾讯云 Linux Ubuntu 26.04 LTS x86_64（具体地址、账号与 SSH 凭据不写入文档；2 vCPU / 1.9GB）；`/opt/tickkart/server`，systemd 单元 `tickkart.service`（enabled/active），skynet 监听 `0.0.0.0:9001`（TCP）与 `0.0.0.0:9002`（UDP）；轻量防火墙已放行 9001/TCP、9002/UDP |
| 端口 | TCP 9001（控制面）/ UDP 9002（实时面） |
| Unity | 6000.3.21f1；EditMode 单测 13/13 passed（9 协议 + 4 SnapshotBuffer） |
| Windows64 包 | `runtime-data/build/TickKart.exe`（667,136 B，2026-12-15 21:37:58 心跳适配后 clean build；初版 20:56:16） |
| Bot 工具 | CMake + Ninja 构建 `tools/bot/build/tickkart_bot.exe`、`tickkart_loadtest.exe`（均在 Task 14 之前/期间构建通过） |

## 3. DoD 逐条证据

### DoD ① 双 Unity 客户端弱网平滑互见 —— 通过

配置：同 key `dod1_1797339936`（room_id=52），A pid=51 token=1920413663 slot=1，B pid=50 token=731829321 slot=0；双方均 `--tk-delay 100 --tk-loss 2 --tk-autopilot --tk-steer ±0.45`。

| 客户端 | TK_DONE | 过程采样（末尾 `t=25.0s`） |
|---|---|---|
| A（steer +0.45） | snaps=779 rendered=11226 extrapFrames=182 warnFrames=0 maxStep=0.155m maxYawStep=0.346° simDropped=21 reconnects=0 | karts=2 rate=30.0/s rtt=131ms buf=64 warn=0 pos=(42.1,-6.9) |
| B（steer −0.45） | snaps=779 rendered=11334 extrapFrames=194 warnFrames=0 maxStep=0.472m maxYawStep=1.052° simDropped=21 reconnects=0 | karts=2 rate=30.0/s rtt=130ms buf=64 warn=0 pos=(-42.2,-6.9) |

- 两端位置 x 镜像（±42.1 vs ±42.2），karts=2 稳定，快照率稳定 30/s；rtt 稳定 129–132ms（≈2×100ms 模拟延迟 + 处理）。
- `warnFrames=0`（无缺帧告警/定格）；`extrapFrames` 少量出现是 2% 丢包产生的 ≤100ms 缺口正常外推；`simDropped=21` 为 NetSimulator 发送侧丢包生效。
- 单帧位移上限 maxStep ≤0.472m、maxYawStep ≤1.052°（30Hz × 满油转向）无跳变。

### DoD ② bot×3 + 真人×1 混合房间 —— 通过

配置：key `dod2b_1797340038`（room_id=59）；真人=Unity `U1`（pid=58 slot=0，`--tk-delay 100 --tk-loss 2 --tk-autopilot --tk-steer 0.45`）；bot×3（pid 60/61/62，slot 1/2/3，`--loss 0.02 --delay 100 --steer 0.45 / -0.45 / 0.2`）。

> 测试编排注意：Unity 启动到 `room_joined` 约 4s，若 3 个 bot 先 ready 会触发 3s 倒计时开赛，Unity 晚到被 `IN_RACE` 拒绝（首轮失败暴露）。改为先启 Unity、轮询其日志出现 `room_joined` 后再启 3 bot，最后 4 人共同开赛。

| 端 | 末尾数据 |
|---|---|
| Unity U1 | `[TK_DONE] snaps=785 rendered=15831 extrapFrames=744 warnFrames=0 maxStep=0.386m maxYawStep=0.861° simDropped=21 reconnects=0`；`t=26.0s karts=4 rate=31.0/s rtt=131ms buf=64 warn=0` |
| bot1（slot=1, pid=60） | `snaps=878 karts=4 moved=850.63m maxSpeed=30.00 drop_tx=15 drop_rx=18 mono=NO tick=896` |
| bot2（slot=2, pid=61） | `snaps=880 karts=4 moved=850.64m maxSpeed=30.00 drop_tx=21 drop_rx=16 mono=NO tick=896` |
| bot3（slot=3, pid=62） | `snaps=871 karts=4 moved=399.52m maxSpeed=30.00 drop_tx=18 drop_rx=25 mono=NO tick=896` |

- Unity 视角 `karts=4`、快照 30/s、warn=0；3 个 bot 均 `karts=4`、末尾 tick 同为 896，满足 BOT_DONE 判据（`snap_rx>0 && moved>1.0`），弱网下 `drop_tx/drop_rx` 非 0。

### DoD ③ 断线 60s 内重连成功 / 超时移出 —— 通过

**（a）Unity 客户端赛中重连（观战）**：key `dod3u_1797340093`（room_id=66），A pid=64 slot=1，B pid=63 slot=0，B 启动 `--tk-drop-at 5`。

- B：`t=5.0s` 模拟 TCP 断 → `tcp disconnected race=True slot=0` → 1s 后 `reconnect attempt #1` → `reconnect ok pid=63 token=838701321 resumed=True`（同 pid、同 token）→ `room_joined room_id=66` → `race_start spectator=true (reconnected mid-race)` / `race_start slot=0`（原 slot 保留）；`[TK_DONE] snaps=609 rendered=6400 extrapFrames=0 warnFrames=0 maxStep=0.454m maxYawStep=1.012° simDropped=0 reconnects=1`。
- A：期间收到 `room_state state=Racing members=2`（座位保留），`[TK_DONE] snaps=643 warnFrames=0 maxStep=0.169m reconnects=0`。

**（b）服务端重连/暂离/超时全流程**：`python3 tools/smoke/dod_s1.py all`（`t14_dod_all.log`）

| 断言 | 输出 |
|---|---|
| UDP 5s 无包暂离 → 恢复自动上线 | `DOD3_UDP_AWAY_OK {'away_s': 5.27, 'resume_s': 0.0}` |
| 赛中 TCP+UDP 断开 3s 内凭旧 token 重连 | `DOD3_GRACE_RESUME_OK {'resumed_pid': 94, 'slot': 1, 'offline_s': 0.005, 'b_speed': '19.85->3.79', 'a_moved_m': 35.73, 'rx': 74, 'spectator_lit': 0}`：同 pid、同 token、`resumed=true`、同 slot；重连后 `race_start.spectator=true`；观战输入被服务端忽略（速度仅按 DRAG 衰减 19.85→3.79，A 继续行驶 35.73m），`last_input_tick` 保持 0，观战端快照 rx=74 |
| 60s 宽限超时移出 + 注销 token | `DOD3_TIMEOUT_REMOVAL_OK {'removed_after_s': 59.99, 'old_pid': 97, 'new_pid': 99, 'new_token': True}`：59.99s 后从成员表移除、房间回到 Ready；旧 token 再登录得到全新 pid/新 token 且 `resumed` 非真 |
| 汇总 | `DOD_ALL_OK` |

### DoD ④ 异 key 隔离 + 第 5 人 ROOM_FULL —— 通过

`dod_s1.py room`（`t14_dod_all.log`）：`DOD4_ROOM_OK {'iso_room_ids': [82, 83], 'full_error': 'ROOM_FULL'}`

- 两个 2 人房分别用不同 key，room_id=82/83 不同；`room_joined` / `room_state` 的成员表各自只含本房 2 个 pid，两房 pid 集合互斥。
- 两房各自独立开赛，UDP 快照均只含本房 2 车（tick>0）。
- 4 人满员后第 5 人 join 收到 `error{code: ROOM_FULL}`，原成员表仍为 4 人。

### DoD ⑤ 10 房 × 4 bot 压测 10 分钟 —— 通过

执行：`powershell -ExecutionPolicy Bypass -File tools\bot\run_loadtest.ps1`（默认参数：10 房 × 4 bot × 600s，steer=0.45，每 15s 采样本机 top/ss），服务端 skynet pid=1155，`base_key=lt340234`；`t14_loadtest.log`、`t14_loadtest.samples.csv`、`t14_loadtest_runner.log`。

**压测客户端结果**（`LOADTEST_DONE`，退出码 0，stderr 为空）：

```
LOADTEST_DONE rooms=10 bots=40 raced=40 ok=40 errors=0 seconds=600.0 elapsed=604.0s
  snaps=719960 rate=1192.1/s tx_pkts=720008 rx_pkts=719960
  tx_bytes=41757264 rx_bytes=87835120 bw=1.717Mbps
  missed_ticks=0 rtt_ms=30.78 max_gap_ms=63.5 moved_min_m=17956.63 full_room=40/40
```

- 10 房 × 4 bot 全部进房开赛（`raced=40/40 ok=40/40 full_room=40/40`），无错误；每 bot 快照率 ≈29.8/s（30Hz），`missed_ticks=0`、最大快照间隔 63.5ms、平均 RTT 30.78ms。
- 流量合计 129.6MB / 604s = 1.717Mbps（40 bot 合计）：下行 87.84MB ≈ 29.1kbps/bot，上行 41.76MB ≈ 13.8kbps/bot，每客户端合计 ≈ 43kbps。

**服务端资源采样**（41 个样本，间隔 15s，`t14_loadtest.samples.csv`）：

```
LOADTEST_SUMMARY samples=41 cpu_avg=6.6% cpu_max=10.0% res_max_kb=23552 res_max_mb=23.0 tcp_estab_max=40 udp_max=9 sockets_max=281
```

- CPU（skynet 单进程 `top %CPU`）：min 4.0% / avg 6.62% / max 10.0%（峰值出现在 t=0 连接建立突发首样本；t≥15s 稳定在 4–8%）。
- 内存 RSS：t=0 23040KB → t=15.1s 起 23552KB（23.0MB），此后 588s 全程恒定，无增长。
- 连接：`ss -s` TCP established 稳态 40（40 bot 各 1 条长连接；末尾 t=603.3s=1 为 bot 已退出）；UDP 8–9；sockets_total 281 → 266。
- 速率/带宽趋势：无爬升

| t(s) | snaps | rate(/s) | bw(Mbps) |
|---|---|---|---|
| 20.2 | 19994 | 1201.3 | 1.428 |
| 50.5 | 56360 | 1198.3 | 1.608 |
| 303.3 | 359720 | 1200.9 | 1.708 |
| 495.9 | 590865 | 1201.2 | 1.716 |
| 596.7 | 711852 | 1201.2 | 1.718 |

- 服务端日志（`t14_server.log`）：本次服务端生命周期共 74 个不同 player 的 `UDP_HELLO`，**74/74 token 唯一**（76 行中 2 行为重连玩家同 token 重复 HELLO：Unity pid=63、dod 脚本 pid=94），无 `BAD/FAIL` 类告警；压测 40 bot 的 HELLO 全部来自 `<host-veth-ip>:564xx` 且 token 互不相同。

结论：10 房 × 4 bot × 10 分钟负载下，单核 CPU 平均 6.6%、内存恒定 23MB、带宽稳定 1.72Mbps（与 30Hz×40 客户端理论值吻合），无异常增长。

### DoD ⑥ 公网部署（Linux systemd，外网可连）—— 通过

- 服务器：腾讯云 Ubuntu 26.04 LTS x86_64（SSH 密钥登录、免密 sudo；具体 IP/账号/密钥名不写入文档），部署目录 `/opt/tickkart/server`，systemd 单元 `/etc/systemd/system/tickkart.service`（`WorkingDirectory=/opt/tickkart/server`、`ExecStart=/opt/tickkart/server/skynet/skynet etc/config`、`Restart=always`）。
- 部署：WSL 内执行 `SSH_KEY=~/.ssh/<key> bash server/deploy/deploy.sh <user>@<host>`：`build.sh` 构建 skynet + luaclib 并打包 `runtime-data/deploy/tickkart-server.tar.gz`（4.4MB）→ scp → 远端解压 → `systemctl daemon-reload/enable/restart`；部署脚本自检 `systemctl is-active` 输出 `[deploy] systemd: active`，`ss -lntup` 显示 `0.0.0.0:9001`（TCP）、`0.0.0.0:9002`（UDP）由 skynet 监听。
- 服务启动日志（`journalctl -u tickkart`）：`TICKKART_BOOT_OK`、`TEST_BOOTSTRAP_OK`、`CORE_STEP_OK`、`ROOM_MGR_READY`、`KCP_RT_READY`、`UDP_RT_LISTEN 9002 1`、`GATE_LISTEN 9001`。
- 放行：腾讯云轻量应用服务器防火墙添加规则 TCP 9001 / UDP 9002（来源全部 IPv4/IPv6，允许）后，从外网（本机 Windows）执行冒烟脚本：

```
TCP_LOGIN_OK {'token': 1292043765, 'player_id': 15, 'type': 'session', 'udp_port': 9002}
ROOM_FLOW_OK {'dt': 2.93, 'members': 2, 'track': 'track01', 'cancel': True}
RACE_START {'track': 'track01', 'type': 'race_start', 'slot': 0}
HELLO_SNAPSHOT {'dt': 0.031, 'tick': 1, 'z': 0.0}
UDP_MOVE_OK {'z0': 0.0, 'z1': 25.03, 'frames': 60, 'tick0': 1, 'tick1': 66}
```

- 服务端 journal 对应记录：`GATE_CONN 5 <client-ip>:12010` → `AGENT_LOGIN`/`GATE_SESSION` → `ROOM_CREATE k1`/`ROOM_ENTRY` → `ROOM_RACE_START k1 2` → `UDP_HELLO 1776664744 <client-ip>:11892 player=20`（UDP 双向可达，HELLO→首帧快照 31ms，2s 满油 INPUT 后 z 0→25.03m；留档 `t15_public_server.log` 已脱敏）。
- 说明：放行前外网 `9001` 超时而 `80` 可连（服务端本机 `LOCAL_LOGIN` 正常），确认是云侧防火墙；规则保存后外网 TCP/UDP 均通，服务保持运行（enabled + active）。

## 4. 本任务发现并修复的缺陷

**Token 随机种子碰撞导致多房 UDP 串扰**（`server/service/agent.lua`）

- 现象：loadtest 第二次短跑（2 房×4 bot，10s）`missed_ticks=995969`、`snaps=3292`（应为 ~2400/每 bot 量级），远高于正常；服务端日志显示新一批 8 个 agent 中有 3 个 token 与上一批重复（916498542、1215909432、111277238）。
- 根因：每个 agent 是独立 Lua VM，原代码在 `skynet.start` 顶层用 `math.randomseed(os.time() ~ skynet.self())`（单参数经 Lua 5.5 的 32bit seed 处理，不同 (时间,地址) 异或后可撞同一 seed），且独立 VM 默认序列一致 → 不同 agent 生成相同 token → `udp_rt` 的 `TOKEN_OF/BIND` 串扰，旧房快照发到新房玩家。用服务端自带 Lua 5.5.1 探针复现了三个目标 token 的种子碰撞。
- 修复：把 seed 移入 `login` 分支并改用双参数 `math.randomseed(os.time(), skynet.self() * 131 + gid)`（Lua 5.5 `lmathlib.c` 支持 `n1,n2`），重启服务端（pid 1155）。
- 回归：修复后连续两轮 2 房短跑均 `missed_ticks=0`、`snaps=2392`、16/16 token 唯一；`dod_s1.py all` 全过；smoke 回归全过（`TCP_LOGIN_OK` pid=100 token=465836453；`ROOM_FLOW_OK {'dt': 3.0, 'members': 2, 'track': 'track01', 'cancel': True}`；`UDP_MOVE_OK {'z0': 0.0, 'z1': 24.27, 'frames': 60, 'tick0': 1, 'tick1': 65}`）；10 分钟压测 40/40 token 唯一、`missed_ticks=0`。

## 5. 本任务新增/修改的文件

| 文件 | 说明 |
|---|---|
| `tools/bot/loadtest.cpp`（新建） | 压测客户端：单进程多线程 N 房间 × M bot；`--rooms/--bots-per-room/--seconds/--host/--udp-host/--tcp-port/--steer/--progress/--base-key`；每 bot 每帧 5 帧冗余 INPUT、RTT EMA（用快照头 ack）、missed/dup/reorder/max_gap/moved 统计；输出 `LOADTEST_START/PROGRESS/FAIL/DONE`；退出码 0 仅当 `errors==0 && ok==total && raced==total` |
| `tools/bot/CMakeLists.txt` | 新增 `tickkart_loadtest` target（loadtest.cpp + net.cpp，链接 simcore/ws2_32） |
| `tools/bot/run_loadtest.ps1`（新建） | 压测编排：自动探测 WSL IP 与 skynet pid；启动 loadtest 并按 `SampleSec` 采 WSL `top -b -n 2 -d 1 -p <pid>`（%CPU/RES）与 `ss -s`（TCP estab/UDP/Total）写入 CSV；收集 stdout/stderr 落 `.log/.err.log`，输出 `LOADTEST_SUMMARY` 与 `LOADTEST_DONE`；`-Rooms/-BotsPerRoom/-Seconds/-TcpPort/-HostAddr/-UdpHost/-ProgressSec/-SampleSec/-OutDir/-Tag` 可调 |
| `tools/bot/main.cpp` | 单 bot 客户端支持 `--steer`（autopilot 转向）、普通模式弱网 `--delay/--loss`（作用于 INPUT/SNAPSHOT，固定种子可复现）；`BOT_DONE` 输出含 karts/mono/drop_tx/drop_rx |
| `tools/bot/README.md` | 补充弱网/--steer/退出码说明与“压测（Task 14）”章节（脚本参数、直接跑 loadtest、输出字段、CSV 列） |
| `tools/smoke/dod_s1.py`（新建） | DoD③④ 服务端自动化：`room`（隔离+ROOM_FULL）/`reconnect`（UDP 5s 暂离恢复、60s 宽限内重连观战、超时移出+token 失效）/`all`；补充（§8）：`Client.pump` 自动回 pong、`heartbeat` 模式 |
| `server/service/agent.lua` | 修复 token 随机种子碰撞（见 §4）；新增 TCP 控制面心跳（见 §8） |
| `server/service/config.lua` | 补充（§8）：新增 `TCP_PING_INTERVAL_S=5`、`TCP_PONG_TIMEOUT_S=15` |
| `TickKart/Assets/Scripts/Game/NetworkRunner.cs` | 补充（§8）：收到 `ping` 立即回 `pong`（t 回显），`[TK_DONE]` 增 `pings=` |
| `tools/bot/net.h`、`net.cpp` | 补充（§8）：`TcpConn::readable(timeout_ms)`（select 可读检查） |
| `tools/bot/main.cpp`、`loadtest.cpp` | 补充（§8）：`tcp_wait_type`/`tcp_service` 遇 ping 回 pong（kcp-test 用后台线程）；`BOT_DONE` 增 `pings=/tcp=`，`LOADTEST_DONE` 增 `pings_rx=`，TCP 断开判失败 |
| `tools/smoke/room_flow.py`、`udp_move.py` | 补充（§8）：`recv_until` 与 room_flow 取消倒计时读取循环遇 ping 回 pong |
| `server/deploy/build.sh`（新建） | Task 15：WSL/Linux 构建 skynet（`make -C skynet linux`）+ luaclib（cmake `tickkart_core.so`/`lua_kcp.so`），打包运行所需文件到 `runtime-data/deploy/tickkart-server.tar.gz`（不入库） |
| `server/deploy/deploy.sh`（新建） | Task 15：`deploy.sh <user>@<host>` 一键构建 → scp → 解压 `/opt/tickkart/server` → 安装 systemd `tickkart.service` → daemon-reload/enable/restart → 自检 active 与 9001/9002 监听；支持 `SSH_KEY`/`SSH_PORT`/`SKIP_BUILD`/`REMOTE_ROOT`/`TICKKART_DEPLOY_OUT` |
| `server/deploy/tickkart.service`（新建） | Task 15：systemd 单元（`WorkingDirectory=/opt/tickkart/server`、`ExecStart=.../skynet/skynet etc/config`、`Restart=always`、`RestartSec=2`） |
| `README.md`、`server/README.md`（新建） | Task 15：架构图、目录说明、构建/本地启动/冒烟/压测/Unity CLI 命令、端口与配置表、公网一键部署与运维、S1 已知限制 |
| `tools/smoke/{tcp_login,room_flow,udp_move,dod_s1}.py` | 补充（§9）：支持 `HOST`/`TCP_HOST`/`UDP_HOST`/`TCP_PORT`/`UDP_PORT` 环境变量指定目标（默认 `127.0.0.1`），可在公网执行冒烟 |

## 6. 已知缺口与说明

- 赛中重连后进入观战（`race_start.spectator=true`，输入被忽略、`last_input_tick` 不更新），不恢复驾驶；这是 S1 设计行为。
- Racing 无结算/回房，倒计时 3s 后持续比赛；动力/碰撞为 S1 占位物理（直线+转向+边界）。
- Unity 侧仅 EditMode 单测（13/13），无 PlayMode 自动化；双端/混合房/重连验收由打包 exe 的 CLI 自动跑完成（autopilot）。
- Token 为 31bit 随机整数；修复后实测无碰撞，S2 可考虑更强的会话标识。
- 压测期间 skynet 日志显示客户端退出后有 `UDP_AWAY`（sweep 判定），属正常收尾行为。

## 7. 复现命令与原始日志索引

```powershell
# 服务端（WSL）
wsl -d Ubuntu -u <wsl-user> bash -lc "cd /mnt/e/pro/TickKart/server && ./skynet/skynet etc/config"

# 构建 bot/压测工具
cmake --build E:\pro\TickKart\tools\bot\build

# 10 房 × 4 bot × 10 分钟压测（含 top/ss 采样）
powershell -ExecutionPolicy Bypass -File tools\bot\run_loadtest.ps1

# DoD③④ 服务端自动化（含心跳专项）
wsl -d Ubuntu -u <wsl-user> bash -lc "cd /mnt/e/pro/TickKart && python3 tools/smoke/dod_s1.py all"
wsl -d Ubuntu -u <wsl-user> bash -lc "cd /mnt/e/pro/TickKart && python3 tools/smoke/dod_s1.py heartbeat"
wsl -d Ubuntu -u <wsl-user> bash -lc "cd /mnt/e/pro/TickKart && HOST=127.0.0.1 python3 tools/smoke/tcp_login.py && python3 tools/smoke/room_flow.py && python3 tools/smoke/udp_move.py"

# 心跳短压测（10 房 × 4 bot × 60s；需先启动 WSL 服务端）
tools\bot\build\tickkart_loadtest.exe --host <wsl-ip> --udp-host <wsl-ip> --rooms 10 --bots-per-room 4 --seconds 60 --progress 10

# Unity 打包版客户端（DoD①②③，示例）
runtime-data\build\TickKart.exe --tk-tcp-host <wsl-ip> --tk-udp-host <wsl-ip> --tk-room <key> --tk-name A --tk-auto --tk-ready --tk-delay 100 --tk-loss 2 --tk-autopilot --tk-steer 0.45 --tk-seconds 26 --tk-log runtime-data\logs\A.log

# Task 15 公网部署（WSL，仓库根目录）与公网冒烟（Windows，HOST=公网 IP）
SSH_KEY=~/.ssh/<key> bash server/deploy/deploy.sh <user>@<host>
$env:HOST="<公网IP>"; $env:UDP_HOST="<公网IP>"; python tools/smoke/tcp_login.py; python tools/smoke/room_flow.py; python tools/smoke/udp_move.py
```

| 日志文件（`runtime-data/logs/`） | 内容 |
|---|---|
| `t14_dod1_A.log` / `t14_dod1_B.log` | DoD① 双 Unity 弱网（delay 100 / loss 2%） |
| `t14_dod2_unity.log`、`t14_dod2_bot1..3.log` | DoD② Unity+3 bot 混合房 |
| `t14_dod3u_A.log`、`t14_dod3u_B.log` | DoD③ Unity 赛中 TCP 断开重连回归 |
| `t14_dod_all.log` | DoD③④ 服务端脚本全量输出 |
| `t14_smoke_regression.log` | tcp_login / room_flow / udp_move 回归 |
| `t14_loadtest.log` / `t14_loadtest.samples.csv` / `t14_loadtest_runner.log` / `t14_loadtest.err.log` | DoD⑤ 10 分钟压测客户端输出、服务端采样、runner 记录 |
| `t14_server.log` | 验收期间服务端日志（token 唯一性/UDP_HELLO/重连事件） |
| `t15_server.log` | 心跳复验期间服务端日志（AGENT_PONG_TIMEOUT/AGENT_OFFLINE/登录与恢复事件） |
| `t15_dod_all.log` | 心跳复验 `dod_s1.py all` 全量输出（room/udp away/grace resume/timeout removal/heartbeat） |
| `t15_smoke_regression.log` | 心跳复验 tcp_login / room_flow / udp_move 回归 |
| `t15_bot_A.log` / `t15_bot_B.log` | 单 bot 常规模式 2 bot 同房 22s（pings=5 tcp=ok） |
| `t15_kcp_hb.log` / `t15_kcp_hb2.log` | `--kcp-test` 短/长时场景（长时 45s 验证后台线程回 ping，pings=9 tcp=ok） |
| `t15_loadtest_hb.log` / `t15_loadtest_hb.err.log` | 心跳短压测 10 房 × 4 bot × 60s（pings_rx=480） |
| `t15_dod1_A.log` / `t15_dod1_B.log` | 重打包后双 Unity 弱网 26s（pings=5 reconnects=0 warn=0） |
| `t15_public_tcp_login.log` | Task 15 公网部署后从外网复跑 `tcp_login.py` 的输出（HOST=公网 IP） |
| `t15_public_server.log` | 公网服务器 `journalctl -u tickkart` 全量快照（含启动日志、外网 smoke 的 GATE_CONN/AGENT_LOGIN/UDP_HELLO/ROOM_RACE_START） |

## 8. 补充：TCP 控制面心跳（规格 §5.3 / §5.5，2026-12-15）

**实现**

- 服务端 `server/service/config.lua`：`TCP_PING_INTERVAL_S = 5`、`TCP_PONG_TIMEOUT_S = 15`。
- 服务端 `server/service/agent.lua`：每个会话（login/resume 时重置 `last_pong = skynet.now()`）启动每秒一次的 `heartbeat` 检查：每 5s 经 `tcp_gate` 向客户端 `push({type="ping", t=skynet.now()})`（t 为厘秒）；`skynet.now() - last_pong >= 1500`（15s）即日志 `AGENT_PONG_TIMEOUT` → 清空 `conn_id/fd` → `tcp_gate close` 旧 fd → `mark_offline("tcp_pong")`（复用既有 60s 重连宽限，保留座位、超时移出）；收到 `pong` 更新 `last_pong`；收到客户端主动 `ping` 原样回 `{"type":"pong","t":msg.t}`；旧连接迟到的 `disconnect` 因 conn_id 不匹配被忽略。
- 客户端统一在收到 `ping` 时立即回 `{"type":"pong","t":<原样>}`：
  - Unity `NetworkRunner.HandleTcpMsg` 增 `ping` 分支（回 pong 带 t 回显）与 `pong` 忽略分支；`_pingsRx` 计数写入 `[TK_DONE] ... pings=`。
  - `tools/bot/net.h/net.cpp` 增 `TcpConn::readable(timeout_ms)`（select：Windows `select(0,...)` / POSIX `select(fd+1,...)`）；`main.cpp`、`loadtest.cpp` 的 `tcp_wait_type` 遇 ping 回 pong，比赛主循环每轮调用 `tcp_service`（`while (readable(0))` 读 JSON 帧，ping→pong 带 t 回显）；`--kcp-test` 期间用后台线程每 100ms 轮询 TCP 维持心跳；`BOT_DONE` 增 `pings=... tcp=ok/closed`（tcp 断开判失败），`LOADTEST_DONE` 增 `pings_rx=...`（TCP 被服务端断开计 `tcp_closed` 失败）。
  - `tools/smoke/room_flow.py`、`udp_move.py`：`recv_until`（及 room_flow 取消倒计时的 3.5s 读取循环）遇 ping 回 pong。
  - `tools/smoke/dod_s1.py`：`Client.pump` 遇 ping 自动回 pong 且不入 `msgs`（`auto_pong` 可关、`pings_rx` 计数）；新增 `heartbeat` 模式并纳入 `all`。

**验收证据**（服务端 skynet pid=460，日志 `runtime-data/logs/`）

| 项 | 结果 |
|---|---|
| 心跳专项 `dod_s1.py heartbeat`（`t15_dod_all.log` 亦复跑） | `DOD_HEARTBEAT_OK {'echo_t': 1797340000, 'keepalive_17s_pings': 3, 'timeout_s': 14.91, 'silent_pings': 3, 'offline_members': 2, 'silent_closed': True}`：① 客户端主动 ping 回显 t；② 正常回 pong 持续 17s（3 次 ping）连接未断且可继续 `join_room`；③ 不回 pong 约 14.9–15.1s 被服务端断开，房间其他成员看到该成员 `offline=true` 且成员数仍为 2（60s 宽限保留座位），TCP 被关闭 |
| `dod_s1.py all` 回归 | `DOD4_ROOM_OK {'iso_room_ids': [32, 34], 'full_error': 'ROOM_FULL'}`；`DOD3_UDP_AWAY_OK {'away_s': 5.88, 'resume_s': 0.03}`；`DOD3_GRACE_RESUME_OK {'resumed_pid': 58, 'slot': 1, 'offline_s': 0.005, 'b_speed': '19.85->3.79', 'a_moved_m': 35.73, 'rx': 74, 'spectator_lit': 0}`；`DOD3_TIMEOUT_REMOVAL_OK {'removed_after_s': 60.0, 'old_pid': 61, 'new_pid': 63, 'new_token': True}`；`DOD_HEARTBEAT_OK ...`；`DOD_ALL_OK` |
| smoke 回归（`t15_smoke_regression.log`） | `TCP_LOGIN_OK ... pid=21`；`ROOM_FLOW_OK {'dt': 3.0, 'members': 2, 'track': 'track01', 'cancel': True}`；`UDP_MOVE_OK {'z0': 0.0, 'z1': 24.27, 'frames': 60, 'tick0': 1, 'tick1': 65}` |
| 单 bot 常规模式（`t15_bot_A/B.log`，同房 2 bot 跑 22s，会话总长 ~25s） | A/B `BOT_DONE slot=0/1 snaps=659 karts=2 moved=616.63 maxSpeed=30.00 pings=5 tcp=ok`（5 次 ping 全部应答，跨过 15s 超时） |
| 单 bot `--kcp-test` 长时场景（`t15_kcp_hb2.log`，`--kcp-test 400 --loss 0.7 --delay 1000`） | KCP 测试自身 45s 超时失败（`KCP_TEST_FAIL recv=203/400`，非心跳问题），后台心跳线程维持 TCP：`BOT_KCP_TCP_HEARTBEAT pings=9 tcp=ok`（45s 内 9 次 ping 全部应答） |
| 10 房 × 4 bot × 60s 短压测（`t15_loadtest_hb.log`，直接运行 `tickkart_loadtest.exe`） | `LOADTEST_DONE rooms=10 bots=40 raced=40 ok=40 errors=0 seconds=60.0 elapsed=64.0s snaps=71964 rate=1124.8/s tx_pkts=72000 rx_pkts=71964 bw=1.620Mbps missed_ticks=0 rtt_ms=29.42 max_gap_ms=63.0 moved_min_m=1756.63 full_room=40/40 pings_rx=480`（40 bot × 12 次 ping 全部应答），exit=0、stderr 空 |
| Unity 重打包 + 双端弱网 26s（`t15_dod1_A.log` / `t15_dod1_B.log`，key `hb1_1797341892`，delay 100 / loss 2%） | `TickKart.exe` 667,136 B / 2026-12-15 21:37:58 clean build；A/B 各 `snaps=658 rendered=10097/10021 extrapFrames=118/96 warnFrames=0 maxStep=0.249m/0.231m maxYawStep=0.554°/0.515° simDropped=16 reconnects=0 pings=5`；末尾 `t=21.0s karts=2 rate=30.0/s rtt=128–132ms warn=0`，位置镜像 ±42.1/±42.2 → 26s 会话跨过 15s 阈值 5 次 ping 无断线/重连 |
| 服务端日志（`t15_server.log`，1291 行） | `AGENT_PONG_TIMEOUT` 仅 2 条且均为 `hbSilent`（heartbeat 独立跑 + all 各一次）；`AGENT_LOGIN=77`、`AGENT_RESUME=1`、`AGENT_REBIND=0`；无其他会话超时；12 条 `socket: error ... Connection reset by peer / Broken pipe` 为测试结束主动关闭/服务端断开时的收尾记录（非业务错误）；末尾 `UDP_AWAY` 为客户端退出后正常收尾 |
| 清理 | WSL skynet 已停（`pgrep -x skynet` 无进程、9001/9002 无监听）；Windows 无残留 TickKart/bot/loadtest 进程 |

## 9. 公网部署与验收（Task 15，2026-12-15）

**交付物**

- `server/deploy/build.sh`：WSL/Linux 构建 `skynet`（`make -C server/skynet linux -j`）与 `luaclib`（cmake `tickkart_core.so` + `lua_kcp.so`），将运行所需文件（`skynet/skynet`、`skynet/lualib`、`skynet/service`、`skynet/luaclib/*.so`、`skynet/cservice/*.so`、`etc/`、`service/`、`test/`、`luaclib/*.so`）打包为 `runtime-data/deploy/tickkart-server.tar.gz`（4.4MB，不入库）。
- `server/deploy/deploy.sh`：`deploy.sh <user>@<host>` 一键：调用 `build.sh` → scp tar 与 unit 到 `/tmp` → 远端解压到 `/opt/tickkart/server`、安装 `/etc/systemd/system/tickkart.service` → `systemctl daemon-reload && enable && restart` → 校验 active 与 9001/9002 监听；支持 `SSH_KEY`/`SSH_PORT`/`SKIP_BUILD=1`/`REMOTE_ROOT`/`TICKKART_DEPLOY_OUT`。
- `server/deploy/tickkart.service`：systemd 单元（`WorkingDirectory=/opt/tickkart/server`、`ExecStart=/opt/tickkart/server/skynet/skynet etc/config`、`Restart=always`、`RestartSec=2`、`WantedBy=multi-user.target`）。
- `README.md` 与 `server/README.md`：架构 ASCII 图、目录说明、构建/启动/冒烟/压测/Unity CLI、端口与配置表、公网部署与 systemd 运维、故障排查、S1 已知限制。
- `tools/smoke/{tcp_login,room_flow,udp_move,dod_s1}.py`：支持 `HOST`/`TCP_HOST`/`UDP_HOST`/`TCP_PORT`/`UDP_PORT` 环境变量（默认仍 `127.0.0.1`），可在本地/公网复用。

**部署与验证记录**

| 项 | 结果 |
|---|---|
| 服务器 | 腾讯云 Ubuntu 26.04 LTS x86_64（地址/账号/凭据略，2 vCPU / 1.9GB / 39GB 磁盘），systemd 259，密钥 SSH + 免密 sudo |
| 部署命令 | WSL：`SSH_KEY=~/.ssh/<key> bash server/deploy/deploy.sh <user>@<host>`（`build.sh` 输出 `[build] OK ... 4.4M`，上传 4421KB + unit 232B） |
| 远端安装 | `/opt/tickkart/server`（skynet 运行时 + etc + service + luaclib + test），unit `/etc/systemd/system/tickkart.service`；`systemctl is-enabled`=enabled、`is-active`=active，skynet pid 3752396 |
| 监听与启动日志 | `ss -lntup`：`0.0.0.0:9001`（TCP）、`0.0.0.0:9002`（UDP）；journal：`TICKKART_BOOT_OK`、`TEST_BOOTSTRAP_OK`、`CORE_STEP_OK`、`ROOM_MGR_READY`、`KCP_RT_READY`、`UDP_RT_LISTEN 9002 1`、`GATE_LISTEN 9001` |
| 服务器本机登录自检 | `LOCAL_LOGIN {"token":891868293,"player_id":14,"type":"session","udp_port":9002}` |
| 防火墙 | 服务器本机 `iptables INPUT ACCEPT`（ufw inactive），轻量应用服务器防火墙（控制台）放行 TCP 9001、UDP 9002 全部 IPv4/IPv6 后生效；放行前外网 9001 超时而 80 可连 |
| 外网冒烟（Windows，`HOST=<server> UDP_HOST=<server>`） | `TCP_LOGIN_OK {'token': 1292043765, 'player_id': 15, 'type': 'session', 'udp_port': 9002}`；`ROOM_FLOW_OK {'dt': 2.93, 'members': 2, 'track': 'track01', 'cancel': True}`；`RACE_START {'track': 'track01', 'type': 'race_start', 'slot': 0}`；`HELLO_SNAPSHOT {'dt': 0.031, 'tick': 1, 'z': 0.0}`；`UDP_MOVE_OK {'z0': 0.0, 'z1': 25.03, 'frames': 60, 'tick0': 1, 'tick1': 66}` |
| 服务端 journal 对应 | `GATE_CONN 5 <client-ip>:12010` → `AGENT_LOGIN/GATE_SESSION` → `ROOM_CREATE k1`/`ROOM_ENTRY` → `ROOM_RACE_START k1 2`（倒计时 3s）→ `UDP_HELLO 1776664744 <client-ip>:11892 player=20`（UDP 双向）→ 结束 `AGENT_TCP_CLOSED/AGENT_OFFLINE tcp 60`（正常收尾）；快照 `t15_public_server.log`（已脱敏） |
| 复跑 TCP 登录（留档） | `TCP_LOGIN_OK {'token': 83910672, 'player_id': 23, 'type': 'session', 'udp_port': 9002}`（`t15_public_tcp_login.log`） |
| 服务状态 | 部署后保持运行（enabled + active），供真实联机/录屏使用；`journalctl -u tickkart -f` 可看实时日志 |

> 备注：Task 14（含本报告初版）已按用户指示分 3 次提交并推送（`4431c09` Unity、`793d58a` server、`9550f43` test/报告/计划）；§8 TCP 心跳补充改动与 §9 Task 15 部署/README/冒烟主机参数改动**均尚未提交**（涉及 `server/service/{agent.lua,config.lua}`、`server/deploy/{build.sh,deploy.sh,tickkart.service}`、`README.md`、`server/README.md`、`TickKart/Assets/Scripts/Game/NetworkRunner.cs`、`tools/bot/{net.h,net.cpp,main.cpp,loadtest.cpp,README.md}`、`tools/smoke/{dod_s1,room_flow,udp_move,tcp_login}.py`、本报告与计划文档），按约定待用户明确指示后再 commit/push。
