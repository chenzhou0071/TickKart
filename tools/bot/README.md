# TickKart C++ Bot（Task 10 首版 + Task 11 KCP 回环 + Task 14 弱网/压测 + TCP 心跳适配）

无头测试客户端：走完整 TCP 控制面 + UDP 实时面，链接 `simcore`（protocol/sim 零重复实现）
与 `server/luaclib/kcp` 的同一份 vendor ikcp。

## 构建（Windows，MinGW + Ninja 或任意 C++17 工具链）

```powershell
cmake -S E:\pro\TickKart\tools\bot -B E:\pro\TickKart\tools\bot\build -G Ninja
cmake --build E:\pro\TickKart\tools\bot\build
```

产物：`tools/bot/build/tickkart_bot.exe`（单 bot/弱网/KCP 回环）与 `tools/bot/build/tickkart_loadtest.exe`（N 房 × M bot 压测）；Linux 下同样可编，无 ws2_32。

## 用法

```powershell
tickkart_bot --room k1 --throttle 1 --steer 0.45 --seconds 5 [--loss 0.02] [--delay 100] [--host 127.0.0.1] [--udp-host X] [--tcp-port 9001] [--name bot]
tickkart_bot --kcp-test 100 [--loss 0.3] [--delay 100] [--udp-host X]
```

- `--room` 房间 key（至少 2 个 bot 同 key 才会倒计时开赛）
- `--throttle` 0..1 恒定油门（u8 = throttle×255 上行）
- `--steer` -1..1 恒定转向（i8 = steer×127 上行；0.45 约可在 60×60 场地内满油画圈）
- `--seconds` 跑多少秒后退出
- `--host` TCP 控制面地址；`--udp-host` UDP 地址（默认同 host；WSL NAT 下 TCP 可走 localhost 而 UDP 填 WSL IP）
- `--kcp-test N`：KCP 事件回环测试（登录 + UDP HELLO 后不进房直接测 ch=1）：发 N 条 `PING%04d`，
  服务端 agent 把字节反转回发（PONG），校验按序、不重不漏；测试期间后台线程维持 TCP 心跳
  （收到服务端 `ping` 立即回 `pong`），结束时打印 `BOT_KCP_TCP_HEARTBEAT pings=.. tcp=ok|closed`；
  退出码 0=通过，4=失败（含心跳线程发现 TCP 被服务端断开）
- `--loss p` / `--delay ms`：bot 侧对出/入 UDP 包各自按概率丢弃、双向固定延迟 ms（固定种子可复现）。
  `--kcp-test` 下作用于 KCP 会话；普通模式（Task 14）作用于 INPUT/SNAPSHOT（HELLO 不模拟），
  用于验收 DoD② 混合房（bot 弱网 100ms/2% + 真人客户端）

## 流程

1. TCP：`login` → 收 `session{player_id, token, udp_port}` → `join_room{key}` → 收 `room_joined` → `ready` → 收 `race_start{slot}`
2. UDP：发 `HELLO`（ch=0, type=0, token_hash=token）绑定地址
3. 30Hz 发 `INPUT`（count=1，帧：tick=seq, steer=steer_i8, throttle=args, brake=0, buttons=0）
4. TCP 心跳（规格 §5.3/§5.5）：服务端每 5s 发 `{type:"ping",t:..}`，bot 收到后立即回
   `{type:"pong",t:..}`（t 回显）；15s 无 pong 服务端会断开并暂离。普通模式比赛循环每轮用
   `tcp_service()` 非阻塞排空 TCP 帧，登录/等待阶段 `tcp_wait_type()` 同样处理
5. 收 `SNAPSHOT`（tick, n, n×KartState），累计本车移动距离/最高速度，每秒打印 `slot` 对应车位姿与丢包计数
6. 到时打印 `BOT_DONE ... moved=<累计位移m> maxSpeed=<最大速度> drop_tx= drop_rx= pings=<回 pong 次数> tcp=ok|closed` 并退出
   （退出码 0=收到过快照、累计位移>1m 且 TCP 心跳未断，3=失败）

## 期望输出（2 bots，满油门 5s）

坐标约定 `forward=(sin yaw, cos yaw)`，初始 yaw=0 → 沿 **+z** 前进；场地半边长 60，约 3.4s 顶到 z=60 墙后速度被衰减再爬升，z 保持 60（非降）。

```
BOT_SESSION pid=14 token=1504511449 udp_port=9002
BOT_RACE_START slot=0
t=1s tick=30 slot=0 id=0 x=0.000 z=5.425 speed=10.500 snaps=30 moved=... mono=ok drop_tx=0 drop_rx=0
...
BOT_DONE slot=0 id=0 x=0.000 z=60.000 tick=150 snaps=150 karts=2 moved=... maxSpeed=30.00 mono=ok drop_tx=0 drop_rx=0 pings=1 tcp=ok
```

说明：5s 到点时直接进 BOT_DONE（不再打印 t=5s）；顶墙后 speed 被 WALL_LOSS 衰减又加速，z 恒为 60。
两个 bot 同速并排：同一 tick 起跑则各秒 z 完全相同（实测差 0.000m < 0.1m）。

## 压测（Task 14）

```powershell
# 10 房 × 4 bot × 600s（默认参数），同时采 skynet 进程 CPU/RSS 与 ss -s，输出 log + samples.csv
powershell -ExecutionPolicy Bypass -File tools\bot\run_loadtest.ps1

# 短时试跑/自定义参数
powershell -ExecutionPolicy Bypass -File tools\bot\run_loadtest.ps1 -Rooms 2 -BotsPerRoom 4 -Seconds 30 -ProgressSec 10 -SampleSec 15 -Tag t14_try

# 直接运行压测 bot（自动检测 WSL IP 需自行传 --udp-host）
tickkart_loadtest --host <WSL IP> --udp-host <WSL IP> --rooms 10 --bots-per-room 4 --seconds 600 [--steer 0.45] [--progress 10] [--base-key prefix]
```

- 每个 bot：TCP login → join_room(`<base_key>_<房号>`) → ready → race_start(slot) → UDP HELLO → 30Hz INPUT（最近 5 帧冗余、满油、恒定转向）→ 收 SNAPSHOT 统计（快照数/丢 tick/重排/最大间隔/RTT 估计/本车位移）；全程每轮 `tcp_service()` 回 pong（15s 无 pong 会被服务端断开并暂离，断开记 `tcp_closed` 并判该 bot 失败）
- 输出：`LOADTEST_START`、每 `--progress` 秒 `LOADTEST_PROGRESS t=.. active=.. raced=../.. snaps=.. rate=.. tx=.. rx=.. bw=..Mbps missed=.. errors=..`、结束时
  `LOADTEST_DONE rooms=.. bots=.. raced=.. ok=.. errors=.. seconds=.. elapsed=.. snaps=.. rate=.. tx_pkts=.. rx_pkts=.. tx_bytes=.. rx_bytes=.. bw=..Mbps missed_ticks=.. rtt_ms=.. max_gap_ms=.. moved_min_m=.. full_room=../.. pings_rx=..`；
  退出码 0 当且仅当全部 bot 完成开赛、收到快照、移动>1m 且 TCP 心跳未断（errors=0）
- `run_loadtest.ps1` 额外产出 `<Tag>.samples.csv`（列：time,elapsed_s,pid,cpu_pct,res_kb,tcp_estab,udp_total,sockets_total）、
  结束时打印 `LOADTEST_SUMMARY samples=.. cpu_avg=..% cpu_max=..% res_max_kb=.. tcp_estab_max=.. udp_max=.. sockets_max=..`
- `--base-key` 默认 `lt<unix秒%1e6>`；短时间重复跑若遇上一轮 60s 暂离座位残留，可换 base-key 或重启服务端

## KCP 事件回环测试（Task 11）

```powershell
tickkart_bot --kcp-test 100 --udp-host <WSL IP>
tickkart_bot --kcp-test 100 --loss 0.3 --delay 100 --udp-host <WSL IP>
```

输出（实测）：

```
# 干净链路（13 个 UDP 包：KCP 并包 + 捎带 ACK）
BOT_SESSION pid=14 token=1963758498 udp_port=9002
KCP_TEST_OK n=100 recv=100 bad=0 waitsnd=0 drops_tx=0 drops_rx=0 udp_pkts=13 time=0.20s
BOT_KCP_TCP_HEARTBEAT pings=0 tcp=ok

# 30% 丢包 + 100ms 延迟
BOT_SESSION pid=15 token=1133328748 udp_port=9002
KCP_TEST_OK n=100 recv=100 bad=0 waitsnd=0 drops_tx=9 drops_rx=9 udp_pkts=20 time=1.32s
BOT_KCP_TCP_HEARTBEAT pings=0 tcp=ok
```
