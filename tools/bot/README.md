# TickKart C++ Bot（S4：v4 输入 tick 语义 + 5 帧冗余 + `--rounds` 多局 + 赛道自动驾驶）

无头测试客户端（S2/S3/S4）：走完整 TCP 控制面 + UDP 实时面，链接 `simcore`（protocol/sim 零重复实现）
与 `server/luaclib/kcp` 的同一份 vendor ikcp。协议 v4：包头 ver 4；输入改为服务器 tick 语义——30Hz INPUT
携带最近 5 帧冗余（帧号 = 预计服务器将消费的服务器 tick，快照到达后对齐 `est_tick = max(est_tick, snap_tick + lead)`，
bot 无 RTT 估计固定 `lead=2`）；支持 v4 快照（布局同 v3：每车 31B 含 `item`，尾部 `box_mask` + 导弹 14B/枚 + 香蕉 10B/个）、
ch=1 KCP 收 12B 道具事件（`item_get`/`item_use`/`hit`）并校验 seq 连续（结束打印 `KCP_EVT_OK`/`KCP_EVT_FAIL`）、
比赛事件（`lap`/`finish`/`rank_change`/`race_end`/`room_kicked`）、`--rounds N` 多局续跑、`--autopilot track` 赛道纯追踪自动驾驶
（读 `shared/tracks/track01.json`，按槽位奇偶取 ±1.5m 车道；持有道具且未受击（`(flags & 0x50) == 0`）时累计 15 个输入帧后发单帧 Z 自动使用）与完赛后的观战选择（`--finish-action`）。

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
tickkart_bot --room s4 --name bot1 --autopilot track --track shared/tracks/track01.json --seconds 300
tickkart_bot --room s4 --name bot2 --autopilot track --track shared/tracks/track01.json --seconds 300

# 多局：自动续局 2 局；或持续到 --seconds 做完当前局（用于 S4 10 分钟验收陪跑）
tickkart_bot --room s4 --name bot1 --autopilot track --rounds 2 --seconds 600
tickkart_bot --room s4 --name bot1 --autopilot track --rounds 0 --seconds 600

# 弱网 chaos 整局（5% 丢包 + 50ms 延迟，验证 KCP 道具事件不重不漏）
tickkart_bot --room s3c --name cbot1 --autopilot track --loss 0.05 --delay 50 --seconds 300
tickkart_bot --kcp-test 100 --loss 0.3 --delay 100 [--udp-host X]
```

- `--room` 房间 key（至少 2 个 bot 同 key 才倒计时开赛）
- `--throttle` 0..1 恒定油门（u8 = throttle×255 上行；非 autopilot 模式）
- `--steer` -1..1：非 autopilot 为恒定转向（i8 = steer×127）；autopilot 下为追踪增益（>0.05 生效，默认 2.5）
- `--autopilot track` 赛道纯追踪：按快照自身位姿投影到赛道点列，取前视 8m 目标点输出转向/油门/刹车；`--track` 指定赛道 JSON（默认 `shared/tracks/track01.json`，会依次尝试当前目录及向上 1..3 级目录）；**持有道具（快照 `item != 0`）且未受击（`(flags & 0x50) == 0`，即非香蕉失控 bit4 / 导弹晕眩 bit6，减速 bit5 期间仍可用）累计 15 个输入帧后，下一帧 INPUT 的 `buttons` 置 bit1（单帧 Z 脉冲）自动使用道具**
- `--finish-action spectate|none`：自己完赛后自动发送 `finish_action`（默认 `spectate` 观战，并打印 `BOT_FINISH_ACTION action=spectate`）
- `--seconds` 跑多少秒后退出（多局时到点结束当前局后退出；autopilot 到点仍未收到 `race_end` 视为失败）
- `--rounds N`：多局（默认 `1`=单局，行为同旧版）。`N > 1`：收到 `race_end` 后不退出，等 `room_state` 回到 `Ready` 自动发 `ready`、等新 `race_start` 后重置本局状态续局，直到跑完 N 局；`N = 0`：无限续局直到 `--seconds` 到点（结束当前局）；`N < 0` 或非整数打印 `invalid --rounds: <v>` 并退出码 2。多局期间 UDP 包头 `seq` 与 HELLO 绑定跨局保持不重置；每局重置 `est_tick`/5 帧输入环/快照统计/本局 KCP 事件校验。每局 `race_end` 后打印 `BOT_ROUND_END round=<n> rank=<r>`，`BOT_DONE` 末尾带 `rounds=<完成局数>`；结束时 `KCP_EVT_OK/KCP_EVT_FAIL` 报告跨局累计（`count` 累计、`last_seq` 为末局最后 seq），任一分局有 gaps/dups/bad 即判 FAIL
- `--host` TCP 控制面地址；`--udp-host` UDP 地址（默认同 host；WSL NAT 下 TCP 可走 localhost 而 UDP 填 WSL IP）；`--tcp-port` 默认 9001；`--name` 玩家名
- `--kcp-test N`：KCP 事件回环测试（登录 + UDP HELLO 后不进房直接测 ch=1）：发 N 条 `PING%04d`，
  服务端 agent 把字节反转回发（PONG），校验按序、不重不漏；测试期间后台线程维持 TCP 心跳
  （收到服务端 `ping` 立即回 `pong`），结束时打印 `BOT_KCP_TCP_HEARTBEAT pings=.. tcp=ok|closed`；
  退出码 0=通过，4=失败（含心跳线程发现 TCP 被服务端断开）
- `--loss p` / `--delay ms`：bot 侧对出/入 UDP 包各自按概率丢弃、双向固定延迟 ms（固定种子可复现）。
  `--kcp-test` 下作用于 KCP 会话；普通模式作用于 INPUT/SNAPSHOT 与 KCP 事件包（HELLO 不模拟），
  用于验收混合房/chaos 整局（bot 弱网 + 道具事件仍按序不丢）

## 流程

1. TCP：`login{name}` → 收 `session{player_id, token, udp_port}` → `join_room{key}` → 收 `room_joined` → `ready` → 收 `race_start{slot, timeout_s, tuning?}`（v4 正常开赛附带 27 字段 `tuning`）
2. UDP：发 `HELLO`（ch=0, type=0, token_hash=token）绑定地址；收到 ch=1 的 KCP 包即喂给本地 `KcpClient`（ACK 由其 update 发出）
3. 30Hz 发 `INPUT`（包头 ver 4；`count`=最近 5 帧冗余（旧→新，最后一帧最新，同 tick 重发覆盖末帧）；每帧 8B `<I4bBBB>`：`tick`=预计服务器将消费的服务器 tick，steer=i8、throttle/brake=u8、buttons=Z 脉冲或 0）：快照到达后对齐 `est_tick = max(est_tick, snap_tick + 2)`（bot 无 RTT 估计，`lead=2`；带 RTT 的公式为 `clamp(floor(0.5*rtt_ms/(1000/30)+1e-6)+2, 2, 8)`），之后每发一帧 `est_tick+1`；服务端每槽 64 帧输入环只接受 `consumed < tick <= consumed+64`，tick 必须贴近/领先服务器当前 tick；autopilot 时每帧用最新快照自身位姿计算转向/油门/刹车，并按上条规则自动用道具
4. TCP 心跳与比赛事件：服务端每 5s 发 `{type:"ping",t:..}`，bot 立即回 `{type:"pong",t:..}`（t 回显）；15s 无 pong 服务端会断开并暂离。普通模式比赛循环每轮用 `tcp_poll()` 非阻塞排空 TCP 帧（`lap`/`finish`/`rank_change`/`race_end`/`room_kicked`）：自己完赛收 `finish{rank,time_ms}` 打印 `BOT_FINISH` 并按 `--finish-action` 自动发送观战选择；收 `race_end` 打印 `BOT_RACE_END`（单局退出循环；多局续跑见 `--rounds`）；收 `room_kicked` 打印 `BOT_KICKED`
5. 收 `SNAPSHOT` v4（布局同 v3：tick, n, n×31B KartState：id/x/y/z/yaw/speed/last_input_tick/laps_done/rank/drift_state/flags/drift_charge/item + `box_mask` + 导弹/香蕉尾部实体），累计本车移动距离/最高速度，每秒打印 `slot` 对应车位姿、圈数、名次与丢包计数
6. ch=1 KCP 收 12B 道具事件（`<BBBBHIBB>`，pad 必须为 0）：校验首条 `seq==1`、后续 `seq==prev%65535+1`（重复 seq 计 dups 并忽略，跳号计 gaps）；每局从 `seq==1` 重新校验（多局时跨局累计统计），结束前打印 `KCP_EVT_OK count=.. last_seq=..`（无 gaps/dups/bad 时）或 `KCP_EVT_FAIL count=.. last_seq=.. gaps=.. dups=.. bad=..`
7. 到时/收到 `race_end`（多局时跑完目标局数或 `--seconds` 到点结束当前局）打印 `BOT_DONE ... laps= rank= ... race_end=ok|NO|NO_RESULT rounds=..` 并退出：
   - 单局（`--rounds 1`，默认）：
     - `KCP_EVT_FAIL` 视为失败（退出码 3，即使收到了 `race_end`）；
     - 收到 `race_end` 且结果中能查到本车名次（`my_rank > 0`）：退出码 0；
     - 收到 `race_end` 但查不到本车（`race_end=NO_RESULT`）：退出码 3；
     - autopilot 到 `--seconds` 仍未收到 `race_end`（`race_end=NO`）：退出码 3；
     - 非 autopilot 模式：收到过快照、累计位移 >1m 且 TCP 心跳未断则退出码 0，否则 3
   - 多局（`--rounds N>1` 或 `0`）：KCP 累计校验失败、未达目标局数（`N` 局；`0` 至少完成 1 局）、任一局缺失 `race_end`/名次无效、或 TCP 断开 → 退出码 3；否则 0

## 期望输出（`--autopilot track` 示例，具体数值随对局变化）

```
BOT_TRACK points=3207 length=1603.48 gain=2.50
BOT_SESSION pid=21 token=1504511449 udp_port=9002
BOT_RACE_START round=1 slot=0 timeout_s=240 spectator=0 lane=-1.50
t=1s tick=30 slot=0 id=0 x=... z=... speed=10.150 laps=0 rank=1 snaps=30 moved=... mono=ok drop_tx=0 drop_rx=0
...
BOT_FINISH id=21 rank=1 time_ms=...
BOT_FINISH_ACTION action=spectate
BOT_RACE_END reason=all_finished rank=1 laps=2 finished=1 time_ms=... race_time_ms=... lap_events=8 finish_events=4 rank_changes=...
KCP_EVT_OK count=35 last_seq=35
BOT_DONE slot=0 id=0 x=... z=... laps=2 rank=1 tick=... snaps=... karts=2 moved=... maxSpeed=30.00 mono=ok drop_tx=0 drop_rx=0 pings=... tcp=ok race_end=ok rounds=1
```

多局示例（`--rounds 2` 或 `--rounds 0 --seconds 600`）：

```
BOT_RACE_START round=1 slot=0 ...
...
BOT_RACE_END reason=all_finished rank=1 ...
BOT_ROUND_END round=1 rank=1
...（等 room_state Ready 自动 ready，等新 race_start）
BOT_RACE_START round=2 slot=1 ...
...
BOT_RACE_END reason=all_finished rank=2 ...
BOT_ROUND_END round=2 rank=2
KCP_EVT_OK count=70 last_seq=35
BOT_DONE ... race_end=ok rounds=2
```

chaos 整局（`--loss 0.05 --delay 50`，2 个 autopilot bot，2 圈约 125s）实测：两侧均 `KCP_EVT_OK count=35 last_seq=35`（`item_get 16 + item_use 16 + hit 3 = 35`，与服务端 `ROOM_EVENT` 计数一致）、`BOT_DONE ... race_end=ok`、退出码 0；中途被导弹/香蕉命中打转与减速后仍完赛。

当前赛道 `track01.json`（3207 点 / 1603.48m）2 圈约 2–3 分钟，`--seconds` 建议 ≥ 300；两个 bot 按槽位奇偶分到左右 ±1.5m 车道避免并线相撞。S4 10 分钟验收时用 `--rounds 0 --seconds 600` 与桌面客户端同房连跑约 4~5 局（每局打印 `BOT_ROUND_END`，结束时核对累计 `KCP_EVT_OK` 与 `BOT_DONE ... rounds=`）。

## 压测（loadtest）

```powershell
# 10 房 × 4 bot × 600s（默认参数），同时采 skynet 进程 CPU/RSS 与 ss -s，输出 log + samples.csv
powershell -ExecutionPolicy Bypass -File tools\bot\run_loadtest.ps1

# 短时试跑/自定义参数
powershell -ExecutionPolicy Bypass -File tools\bot\run_loadtest.ps1 -Rooms 2 -BotsPerRoom 4 -Seconds 30 -ProgressSec 10 -SampleSec 15 -Tag t14_try

# 直接运行压测 bot（自动检测 WSL IP 需自行传 --udp-host）
tickkart_loadtest --host <WSL IP> --udp-host <WSL IP> --rooms 10 --bots-per-room 4 --seconds 600 [--steer 0.45] [--progress 10] [--base-key prefix]
```

- 每个 bot：TCP login → join_room(`<base_key>_<房号>`) → ready → race_start(slot) → UDP HELLO → 30Hz INPUT（最近 5 帧冗余、满油、恒定转向）→ 收 SNAPSHOT 统计（快照数/丢 tick/重排/最大间隔/RTT 估计/本车位移）；全程每轮 `tcp_service()` 回 pong（15s 无 pong 会被服务端断开并暂离，断开记 `tcp_closed` 并判该 bot 失败）。loadtest 仍使用恒定油门/转向，不启用自动驾驶，定位为连接/快照/带宽/CPU 压测
- **v4 适配状态（已知缺口）**：包头随 `shared/protocol.h` 为 ver 4、v4 快照布局同 v3 可正常解码，但输入 tick 仍从 0 起自增、**未按快照 tick 对齐**（`race_start` 后开始 30Hz 发送，起点大致贴近服务器 tick，本地低延迟下多数帧可命中；一旦有 RTT/抖动使输入迟到 `tick <= consumed`，会被服务端输入环丢弃导致车辆不动、`moved<=1m` 判 `not_moved` 失败）。修复前不建议用于延迟/公网环境压测，需先按 `tickkart_bot` 的方式加入 `est_tick = max(est_tick, snap_tick + lead)` 对齐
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
