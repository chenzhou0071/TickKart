# TickKart C++ Bot（Task 10 首版 + Task 11 KCP 回环）

无头测试客户端：走完整 TCP 控制面 + UDP 实时面，链接 `simcore`（protocol/sim 零重复实现）
与 `server/luaclib/kcp` 的同一份 vendor ikcp。

## 构建（Windows，MinGW + Ninja 或任意 C++17 工具链）

```powershell
cmake -S E:\pro\TickKart\tools\bot -B E:\pro\TickKart\tools\bot\build -G Ninja
cmake --build E:\pro\TickKart\tools\bot\build
```

产物：`tools/bot/build/tickkart_bot.exe`（Linux 下同样可编，无 ws2_32）。

## 用法

```powershell
tickkart_bot --room k1 --throttle 1 --seconds 5 [--host 127.0.0.1] [--udp-host X] [--tcp-port 9001] [--name bot]
tickkart_bot --kcp-test 100 [--loss 0.3] [--delay 100] [--udp-host X]
```

- `--room` 房间 key（至少 2 个 bot 同 key 才会倒计时开赛）
- `--throttle` 0..1 恒定油门（u8 = throttle×255 上行）
- `--seconds` 跑多少秒后退出
- `--host` TCP 控制面地址；`--udp-host` UDP 地址（默认同 host；WSL NAT 下 TCP 可走 localhost 而 UDP 填 WSL IP）
- `--kcp-test N`：KCP 事件回环测试（登录 + UDP HELLO 后不进房直接测 ch=1）：发 N 条 `PING%04d`，
  服务端 agent 把字节反转回发（PONG），校验按序、不重不漏；退出码 0=通过，4=失败
- `--loss p` / `--delay ms`：仅在 `--kcp-test` 下生效，bot 侧对出/入 UDP 包各自按概率丢弃、双向延迟 ms（模拟弱网）

## 流程

1. TCP：`login` → 收 `session{player_id, token, udp_port}` → `join_room{key}` → 收 `room_joined` → `ready` → 收 `race_start{slot}`
2. UDP：发 `HELLO`（ch=0, type=0, token_hash=token）绑定地址
3. 30Hz 发 `INPUT`（count=1，帧：tick=seq, steer=0, throttle=args, brake=0, buttons=0）
4. 收 `SNAPSHOT`（tick, n, n×KartState），每秒打印 `slot` 对应车位姿
5. 到时打印 `BOT_DONE` 并退出（退出码 0=收到过快照且 z 非降，3=失败）

## 期望输出（2 bots，满油门 5s）

坐标约定 `forward=(sin yaw, cos yaw)`，初始 yaw=0 → 沿 **+z** 前进；场地半边长 60，约 3.4s 顶到 z=60 墙后速度被衰减再爬升，z 保持 60（非降）。

```
BOT_SESSION pid=14 token=1504511449 udp_port=9002
BOT_RACE_START slot=0
t=1s tick=30 slot=0 id=0 x=0.000 z=5.425 speed=10.500 snaps=30 mono=ok
t=2s tick=60 slot=0 id=0 x=0.000 z=21.350 speed=21.000 snaps=60 mono=ok
t=3s tick=91 slot=0 id=0 x=0.000 z=48.642 speed=30.000 snaps=91 mono=ok
t=4s tick=120 slot=0 id=0 x=0.000 z=60.000 speed=1.211 snaps=120 mono=ok
BOT_DONE slot=0 id=0 x=0.000 z=60.000 tick=150 snaps=150 mono=ok
```

说明：5s 到点时直接进 BOT_DONE（不再打印 t=5s）；顶墙后 speed 被 WALL_LOSS 衰减又加速，z 恒为 60。

两个 bot 同速并排：同一 tick 起跑则各秒 z 完全相同（实测差 0.000m < 0.1m）。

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

# 30% 丢包 + 100ms 延迟
BOT_SESSION pid=15 token=1133328748 udp_port=9002
KCP_TEST_OK n=100 recv=100 bad=0 waitsnd=0 drops_tx=9 drops_rx=9 udp_pkts=20 time=1.32s
```
