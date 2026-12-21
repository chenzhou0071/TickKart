# TickKart C++ Bot（S3：v3 快照 + KCP 道具事件 + 赛道自动驾驶）

无头测试客户端（S2/S3）：走完整 TCP 控制面 + UDP 实时面，链接 `simcore`（protocol/sim 零重复实现）
与 `server/luaclib/kcp` 的同一份 vendor ikcp。支持 v3 快照（每车 31B 含 `item`，尾部 `box_mask` + 导弹 14B/枚 + 香蕉 10B/个）、
ch=1 KCP 收 12B 道具事件（`item_get`/`item_use`/`hit`）并校验 seq 连续（结束打印 `KCP_EVT_OK`/`KCP_EVT_FAIL`）、
比赛事件（`lap`/`finish`/`rank_change`/`race_end`/`room_kicked`）、`--autopilot track` 赛道纯追踪自动驾驶
（读 `shared/tracks/track01.json`，按槽位奇偶取 ±1.5m 车道；持有道具且非打转时累计 15 个输入帧后发单帧 Z 自动使用）与完赛后的观战选择（`--finish-action`）。

## 构建（Windows，MinGW + Ninja 或任意 C++17 工具链；WSL/Linux 同样可编）

```powershell
cmake -S tools/bot -B tools/bot/build -G Ninja
cmake --build tools/bot/build
```

产物：`tools/bot/build/tickkart_bot.exe`（单 bot/弱网/KCP 回环）与 `tools/bot/build/tickkart_loadtest.exe`（N 房 × M bot 压测）；Linux 下同样可编，无 ws2_32。

## 用法

```powershell
# 恒定油门/转向（非自动驾驶）
tickkart_bot --room k1 --throttle 1 --steer 0.45 --seconds 5 [--loss 0.02] [--delay 100] [--host 127.0.0.1] [--udp-host X] [--tcp-port 9001] [--name bot]

# 赛道自动驾驶：完整跑完 2 圈并收 race_end（2 个 bot 同 room；持有道具会自动使用）
tickkart_bot --room s3 --name bot1 --autopilot track --track shared/tracks/track01.json --seconds 300
tickkart_bot --room s3 --name bot2 --autopilot track --track shared/tracks/track01.json --seconds 300

# 弱网 chaos 整局（5% 丢包 + 50ms 延迟，验证 KCP 道具事件不重不漏）
tickkart_bot --room s3c --name cbot1 --autopilot track --loss 0.05 --delay 50 --seconds 300
tickkart_bot --kcp-test 100 --loss 0.3 --delay 100 [--udp-host X]
```

- `--room` 房间 key（至少 2 个 bot 同 key 才倒计时开赛）
- `--throttle` 0..1 恒定油门（u8 = throttle×255 上行；非 autopilot 模式）
- `--steer` -1..1：非 autopilot 为恒定转向（i8 = steer×127）；autopilot 下为追踪增益（>0.05 生效，默认 2.5）
- `--autopilot track` 赛道纯追踪：按快照自身位姿投影到赛道点列，取前视 8m 目标点输出转向/油门/刹车；`--track` 指定赛道 JSON（默认 `shared/tracks/track01.json`，会依次尝试当前目录及向上 1..3 级目录）；**持有道具（快照 `item != 0`）且未打转（`flags & 0x10 == 0`）累计 15 个输入帧后，下一帧 INPUT 的 `buttons` 置 bit1（单帧 Z 脉冲）自动使用道具**
- `--finish-action spectate|none`：自己完赛后自动发送 `finish_action`（默认 `spectate` 观战，并打印 `BOT_FINISH_ACTION action=spectate`）
- `--seconds` 跑多少秒后退出（autopilot 到点仍未收到 `race_end` 视为失败）
- `--host` TCP 控制面地址；`--udp-host` UDP 地址（默认同 host；WSL NAT 下 TCP 可走 localhost 而 UDP 填 WSL IP）；`--tcp-port` 默认 9001；`--name` 玩家名
- `--kcp-test N`：KCP 事件回环测试（登录 + UDP HELLO 后不进房直接测 ch=1）：发 N 条 `PING%04d`，
  服务端 agent 把字节反转回发（PONG），校验按序、不重不漏；测试期间后台线程维持 TCP 心跳
  （收到服务端 `ping` 立即回 `pong`），结束时打印 `BOT_KCP_TCP_HEARTBEAT pings=.. tcp=ok|closed`；
  退出码 0=通过，4=失败（含心跳线程发现 TCP 被服务端断开）
- `--loss p` / `--delay ms`：bot 侧对出/入 UDP 包各自按概率丢弃、双向固定延迟 ms（固定种子可复现）。
  `--kcp-test` 下作用于 KCP 会话；普通模式作用于 INPUT/SNAPSHOT 与 KCP 事件包（HELLO 不模拟），
  用于验收混合房/chaos 整局（bot 弱网 + 道具事件仍按序不丢）

## 流程

1. TCP：`login{name}` → 收 `session{player_id, token, udp_port}` → `join_room{key}` → 收 `room_joined` → `ready` → 收 `race_start{slot, timeout_s}`
2. UDP：发 `HELLO`（ch=0, type=0, token_hash=token）绑定地址；收到 ch=1 的 KCP 包即喂给本地 `KcpClient`（ACK 由其 update 发出）
3. 30Hz 发 `INPUT`（count=1，帧：tick=seq, steer=steer_i8, throttle=args, brake=0, buttons=Z脉冲或0）；autopilot 时每帧用最新快照自身位姿计算转向/油门/刹车，并按上条规则自动用道具
4. TCP 心跳与比赛事件：服务端每 5s 发 `{type:"ping",t:..}`，bot 立即回 `{type:"pong",t:..}`（t 回显）；15s 无 pong 服务端会断开并暂离。普通模式比赛循环每轮用 `tcp_poll()` 非阻塞排空 TCP 帧（`lap`/`finish`/`rank_change`/`race_end`/`room_kicked`）：自己完赛收 `finish{rank,time_ms}` 打印 `BOT_FINISH` 并按 `--finish-action` 自动发送观战选择；收 `race_end` 打印 `BOT_RACE_END` 并退出循环；收 `room_kicked` 打印 `BOT_KICKED`
5. 收 `SNAPSHOT` v3（tick, n, n×31B KartState：id/x/y/z/yaw/speed/last_input_tick/laps_done/rank/drift_state/flags/drift_charge/item + `box_mask` + 导弹/香蕉尾部实体），累计本车移动距离/最高速度，每秒打印 `slot` 对应车位姿、圈数、名次与丢包计数
6. ch=1 KCP 收 12B 道具事件（`<BBBBHIBB>`，pad 必须为 0）：校验首条 `seq==1`、后续 `seq==prev%65535+1`（重复 seq 计 dups 并忽略，跳号计 gaps）；结束前打印 `KCP_EVT_OK count=.. last_seq=..`（`gaps=dups=bad=0` 时）或 `KCP_EVT_FAIL count=.. last_seq=.. gaps=.. dups=.. bad=..`
7. 到时/收到 `race_end` 打印 `BOT_DONE ... laps= rank= ... race_end=ok|NO|NO_RESULT` 并退出：
   - `KCP_EVT_FAIL` 视为失败（退出码 3，即使收到了 `race_end`）；
   - 收到 `race_end` 且结果中能查到本车名次（`my_rank > 0`）：退出码 0；
   - 收到 `race_end` 但查不到本车（`race_end=NO_RESULT`）：退出码 3；
   - autopilot 到 `--seconds` 仍未收到 `race_end`（`race_end=NO`）：退出码 3；
   - 非 autopilot 模式：收到过快照、累计位移 >1m 且 TCP 心跳未断则退出码 0，否则 3

## 期望输出（`--autopilot track` 示例，具体数值随对局变化）

```
BOT_TRACK points=3207 length=1603.48 gain=2.50
BOT_SESSION pid=21 token=1504511449 udp_port=9002
BOT_RACE_START slot=0 timeout_s=240 spectator=0 lane=-1.50
t=1s tick=30 slot=0 id=0 x=... z=... speed=10.150 laps=0 rank=1 snaps=30 moved=... mono=ok drop_tx=0 drop_rx=0
...
BOT_FINISH id=21 rank=1 time_ms=...
BOT_FINISH_ACTION action=spectate
BOT_RACE_END reason=all_finished rank=1 laps=2 finished=1 time_ms=... race_time_ms=... lap_events=8 finish_events=4 rank_changes=...
KCP_EVT_OK count=35 last_seq=35
BOT_DONE slot=0 id=0 x=... z=... laps=2 rank=1 tick=... snaps=... karts=2 moved=... maxSpeed=30.00 mono=ok drop_tx=0 drop_rx=0 pings=... tcp=ok race_end=ok
```

chaos 整局（`--loss 0.05 --delay 50`，2 个 autopilot bot，2 圈约 125s）实测：两侧均 `KCP_EVT_OK count=35 last_seq=35`（`item_get 16 + item_use 16 + hit 3 = 35`，与服务端 `ROOM_EVENT` 计数一致）、`BOT_DONE ... race_end=ok`、退出码 0；中途被导弹/香蕉命中打转与减速后仍完赛。

当前赛道 `track01.json`（3207 点 / 1603.48m）2 圈约 2–3 分钟，`--seconds` 建议 ≥ 300；两个 bot 按槽位奇偶分到左右 ±1.5m 车道避免并线相撞。

## 压测（loadtest）

```powershell
# 10 房 × 4 bot × 600s（默认参数），同时采 skynet 进程 CPU/RSS 与 ss -s，输出 log + samples.csv
powershell -ExecutionPolicy Bypass -File tools\bot\run_loadtest.ps1

# 短时试跑/自定义参数
powershell -ExecutionPolicy Bypass -File tools\bot\run_loadtest.ps1 -Rooms 2 -BotsPerRoom 4 -Seconds 30 -ProgressSec 10 -SampleSec 15 -Tag t14_try

# 直接运行压测 bot（自动检测 WSL IP 需自行传 --udp-host）
tickkart_loadtest --host <WSL IP> --udp-host <WSL IP> --rooms 10 --bots-per-room 4 --seconds 600 [--steer 0.45] [--progress 10] [--base-key prefix]
```

- 每个 bot：TCP login → join_room(`<base_key>_<房号>`) → ready → race_start(slot) → UDP HELLO → 30Hz INPUT（最近 5 帧冗余、满油、恒定转向）→ 收 SNAPSHOT 统计（快照数/丢 tick/重排/最大间隔/RTT 估计/本车位移）；全程每轮 `tcp_service()` 回 pong（15s 无 pong 会被服务端断开并暂离，断开记 `tcp_closed` 并判该 bot 失败）。loadtest 仍使用恒定油门/转向，不启用自动驾驶，定位为连接/快照/带宽/CPU 压测（已适配 v3 快照/包头 ver 3）
- 输出：`LOADTEST_START`、每 `--progress` 秒 `LOADTEST_PROGRESS t=.. active=.. raced=../.. snaps=.. rate=.. tx=.. rx=.. bw=..Mbps missed=.. errors=..`、结束时
  `LOADTEST_DONE rooms=.. bots=.. raced=.. ok=.. errors=.. seconds=.. elapsed=.. snaps=.. rate=.. tx_pkts=.. rx_pkts=.. tx_bytes=.. rx_bytes=.. bw=..Mbps missed_ticks=.. rtt_ms=.. max_gap_ms=.. moved_min_m=.. full_room=../.. pings_rx=..`；
  退出码 0 当且仅当全部 bot 完成开赛、收到快照、移动>1m 且 TCP 心跳未断（errors=0）
- `run_loadtest.ps1` 额外产出 `<Tag>.samples.csv`（列：time,elapsed_s,pid,cpu_pct,res_kb,tcp_estab,udp_total,sockets_total）、
  结束时打印 `LOADTEST_SUMMARY samples=.. cpu_avg=..% cpu_max=..% res_max_kb=.. tcp_estab_max=.. udp_max=.. sockets_max=..`
- `--base-key` 默认 `lt<unix秒%1e6>`；短时间重复跑若遇上一轮 60s 暂离座位残留，可换 base-key 或重启服务端

## KCP 事件回环测试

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
BOT_SESSION pid=16 token=1133328748 udp_port=9002
KCP_TEST_OK n=100 recv=100 bad=0 waitsnd=0 drops_tx=5 drops_rx=5 udp_pkts=14 time=0.76s
BOT_KCP_TCP_HEARTBEAT pings=0 tcp=ok
```
