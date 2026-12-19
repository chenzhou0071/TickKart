# TickKart 服务端（skynet）

基于 skynet（Lua 5.5 + C 服务）的游戏服务端（S2 载具模拟 + 赛道进度 + 名次）：TCP 9001 控制面（登录/房间/准备/完赛选择/观战/心跳）+ UDP 9002 实时面（HELLO/INPUT/SNAPSHOT、KCP 通道），逻辑 30Hz，权威模拟由 `luaclib/tickkart_core.so`（链接 `simcore`）完成：完整卡丁车物理（油门/刹车/倒车/转向随速衰减/漂移蓄力与单档 Boost/撞墙撞车减速）、赛道归一化进度 + 8 检查点 + 跨终点计圈；房间为 2 圈比赛状态机（Ready→Countdown→Racing→Finished→Results），服务端实时排名、完赛结算与数值表热重载。

## 目录

| 路径 | 说明 |
|---|---|
| `service/main.lua` | 启动入口：`test_bootstrap`、`hotfix`、`room_mgr`、`kcp_rt`、`udp_rt`、`tcp_gate` |
| `service/config.lua` | 全局参数：端口、房间人数、tick、宽限、心跳、圈数/超时/结算时长、数值表路径、动物白名单 |
| `service/tcp_gate.lua` | TCP 9001 网关：`u32 BE 长度 + JSON` 帧，登录/恢复会话，按 fd 写回与关闭 |
| `service/agent.lua` | 玩家会话：登录/进房/准备/切换动物/完赛选择/重连宽限（60s）/UDP 暂离/TCP 心跳（5s ping，15s 无 pong 断开暂离） |
| `service/room_mgr.lua` | 按 key 管理/隔离房间，满 4 人拒绝（`ROOM_FULL`） |
| `service/room.lua` | 房间状态机（Ready/Countdown/Racing/Finished/Results）：30Hz tick 调 `tickkart_core` v2、快照广播、发车格/3s 倒计时、`lap`/`finish`/`rank_change`/`race_end` 事件、名次稳定排序与完赛名次固化、超时结算、全员完赛后滑行展示期（`FINISH_COAST_S`，期间继续 30Hz 广播快照，结束后再 Results 5s 回 Ready）、赛末仍 offline 自动踢出（`room_kicked`） |
| `service/hotfix.lua` | 数值热重载服务：每 1s 检查 `config.TUNING_PATH`，解析+校验成功后递增版本并推送 `tuning_update` 给订阅房间；失败打印 `TUNING_RELOAD_FAIL` 并保留旧值 |
| `service/rules/tuning.lua` | 27 项玩法数值（极速/加速/刹车/倒车/漂移/Boost/撞墙撞车/转向等，唯一数值来源） |
| `service/rules/race.lua` | 规则纯函数：数值校验与打包、发车状态、检查点/圈事件与稳定名次、完赛与结果表 |
| `service/rules/track.lua` | 赛道数据加载/校验/TKT1 blob 打包（`shared/tracks/track01.json` → `tickkart_core` 赛道初始化） |
| `service/udp_rt.lua` | UDP 9002 实时网关：HELLO 绑定、INPUT 转发、SNAPSHOT 下发、5s 无包暂离扫描 |
| `service/kcp_rt.lua` | KCP（ch=1）可靠通道测试服务（`lua_kcp.so`） |
| `luaclib/` | C 模块源码与产物：`tickkart_core.c` → `tickkart_core.so`（链接 `simcore`：物理/赛道/协议 v2）；`kcp/` → `lua_kcp.so` |
| `skynet/` | vendor skynet 源码与构建产物（`skynet/skynet`、`luaclib/*.so`、`cservice/*.so`） |
| `etc/config` | skynet 配置：线程数、lua_path/lua_cpath/luaservice 等（路径均相对 `server/`） |
| `deploy/` | `build.sh`（构建+打包）、`deploy.sh`（一键部署）、`tickkart.service`（systemd 单元） |
| `test/` | `test_core.lua`（simcore C 模块自检）、`test_track.lua`（赛道加载/校验）、`test_race.lua`（数值校验/发车/名次/完赛结算）、`test_room.lua`（房间状态机/观战/踢出）、`test_hotfix.lua`（热重载成功/失败保留旧值） |

## 构建

在 WSL2 Ubuntu / Linux 中执行（仓库根目录）：

```bash
bash server/deploy/build.sh
```

脚本执行：
1. `make -C server/skynet linux -j` 构建 skynet 二进制、luaclib、cservice；
2. `cmake -S server/luaclib -B server/build` + `cmake --build server/build` 构建 `tickkart_core.so`、`lua_kcp.so`；
3. 打包运行所需文件（skynet 二进制/lualib/service/luaclib/cservice 的 `.so`、`etc/`、`service/`（含 `rules/{tuning,track,race}.lua`）、`test/`、`luaclib/*.so`、`shared/tracks/track01.json`）到 `runtime-data/deploy/tickkart-server.tar.gz`（不入库）。

手动构建等价命令：

```bash
make -C server/skynet linux -j
cmake -S server/luaclib -B server/build -DCMAKE_BUILD_TYPE=Release && cmake --build server/build -j
```

## 本地运行（开发/联调）

```bash
cd server
./skynet/skynet etc/config
```

前台运行，日志输出到 stdout/stderr（关键行：`TICKKART_BOOT_OK`、`TEST_BOOTSTRAP_OK`、`CORE_STEP_OK`、`TUNING_LOAD version=1 max_speed=30`、`TRACK_LOAD id=track01 points=3207 length=1603.48 spawns=4`、`GATE_LISTEN 9001`、`ROOM_MGR_READY`、`UDP_RT_LISTEN 9002`、`ROOM_ENTER`、`ROOM_COUNTDOWN`、`ROOM_RACE_START`、`ROOM_EVENT lap|finish|rank_change`、`ROOM_RACE_FINISH`、`ROOM_COAST_START`、`ROOM_COAST_DONE`、`ROOM_RESULTS_DONE`、`ROOM_KICK_OFFLINE`、`AGENT_LOGIN`/`AGENT_OFFLINE`/`AGENT_PONG_TIMEOUT` 等）。

协议要点（v2）：
- TCP 9001：`u32 大端长度 + UTF-8 JSON`。
  - 上行：`login{name?, token?}` → `session{player_id, token, udp_port}`（带旧 token 为断线重连）；`join_room{key, animal?}` → `room_joined`（满员 `ROOM_FULL`、开赛后 `IN_RACE`）；`set_animal{animal}`（仅 `Ready`/`Countdown` 可改，成功广播 `room_state`；未进房 `NOT_IN_ROOM`、非法值 `BAD_ANIMAL`、比赛中 `IN_RACE`）；`ready` → `room_state`/`countdown{seconds:3}`/`race_start{track, slot, timeout_s, spectator?}`；`finish_action{action:"spectate"}`（仅 `Racing` 且已完赛者：隐藏自身并转为观战未完赛者；错误码 `NOT_IN_ROOM`/`NOT_RACING`/`NOT_FINISHED`/`BAD_ACTION`）；`pong{t}`。`room_state` 含 `state`（`Ready|Countdown|Racing|Finished|Results`）与 `members[{id,name,ready,offline,animal}]`（`animal` 白名单 `fika/mimi/mochi/pudding`，缺省/非法回退 `fika`，暂离/重连保留）。
  - 下行事件（广播）：`lap{id, laps_done, lap_ms}`、`finish{id, rank, time_ms}`、`rank_change{changes:[{id, from, to}]}`（名次实际变化才发）、`race_end{reason:"all_finished"|"timeout", race_time_ms, coast_s, results:[...]}`（`results` 按开赛名单全部 slot，含离场/被踢/超时未完赛；`coast_s` 为全员完赛后滑行展示期秒数：`all_finished` 时先广播 `race_end` 再继续广播快照 `coast_s` 秒后进入 Results 停留，`timeout` 时 `coast_s=0` 直接出战绩面板）；单播：`room_kicked{reason:"race_end_offline"}`（赛末仍 offline 自动踢出，被踢者收不到本局 `race_end`）；心跳 `ping{t}` ↔ `pong{t}`（服务端每 5s 发 ping，15s 无 pong 断开并暂离）。
- UDP 9002：16B 小端头（`<HBBIII`: magic `0x544B`、ver `2`、ch、seq、ack、token_hash）+ payload；ch=0 首字节 `0=HELLO`、`1=INPUT`（每帧 8B：`<I4bBBB` tick/steer/throttle/brake/buttons，可冗余多帧取最新）、`2=SNAPSHOT`（v2：`tick + n + 每车 30B`：id/x/y/z/yaw/speed/last_input_tick/laps_done/rank/drift_state/flags/drift_charge）；ch=1 为 KCP 包。

参数见 `service/config.lua`：

| 字段 | 默认 | 说明 |
|---|---|---|
| `TCP_PORT` / `UDP_PORT` | 9001 / 9002 | 监听端口（`tcp_gate`/`udp_rt` 绑定 `0.0.0.0`） |
| `MAX_PLAYERS_PER_ROOM` | 4 | 单房上限，超出返回 `error{code="ROOM_FULL"}` |
| `TICK_HZ` / `TICK_DT` / `SNAPSHOT_HZ` | 30 / 1/30 / 30 | 逻辑 tick、步长与快照频率 |
| `TOTAL_LAPS` | 2 | 每局圈数（跨终点次数达到即完赛） |
| `RACE_TIMEOUT_S` | 240 | 比赛兜底超时（秒），到点按当前状态结算 |
| `RESULTS_DURATION_S` | 5 | 结算 `Results` 停留时长，之后自动回 `Ready` 并清空准备 |
| `FINISH_COAST_S` | 5 | 全员完赛后滑行展示期（秒）：`all_finished` 后继续广播快照 `FINISH_COAST_S` 秒（最后完赛者自然滑行+看成绩弹窗），结束再停留 `RESULTS_DURATION_S` 后回 `Ready`；`timeout` 不滑行 |
| `RECONNECT_GRACE_S` | 60 | TCP 断开后保留座位/可 token 重连的宽限 |
| `UDP_AWAY_S` | 5 | UDP 无包多久标记暂离（2s 告警阈值见规格） |
| `TCP_PING_INTERVAL_S` | 5 | 控制面心跳 ping 间隔 |
| `TCP_PONG_TIMEOUT_S` | 15 | 超过该时长无 pong 断开并暂离 |
| `TUNING_PATH` | `service/rules/tuning.lua` | 数值表路径（相对 `server/` 运行目录，热重载监视此文件） |
| `ANIMALS` / `DEFAULT_ANIMAL` | `fika/mimi/mochi/pudding` / `fika` | 房间成员动物选择白名单与默认值（全房间可见） |

## 数值热重载（hotfix）

- `service/hotfix.lua` 启动时读取 `config.TUNING_PATH` 并打印 `TUNING_LOAD version=1 max_speed=30`；房间启动时 `subscribe` 当前表，把 27 项数值打包为 27×f32（108B）传入 `tickkart_core`。
- 运行中每 1s 轮询文件内容，变化则解析并校验（27 项字段齐全且为有限数；除 `DRIFT_MIN_STEER >= 0` 外均须 > 0；`DRIFT_DECEL_END >= DRIFT_DECEL_START`）：
  - 成功：版本 +1，向所有订阅房间推送 `tuning_update`（下一 tick 生效，不重启/不断线），日志 `TUNING_RELOAD version=<n> max_speed=<v>` 与各房间 `ROOM_TUNING_UPDATE <key> max_speed=<v>`；
  - 失败（语法错误/缺字段/非法值）：保留旧值继续运行，日志 `TUNING_RELOAD_FAIL err=...`。
- 直接修改 `server/service/rules/tuning.lua` 保存即可；`test/test_hotfix.lua` 覆盖成功推送与非法内容保留旧值。

## 赛道数据

- 赛道 JSON 位于仓库 `shared/tracks/track01.json`（漂移回环赛道 "TickKart Drift Loop"，3207 点 / 总长 1603.483m / 路宽 14m / 8 检查点 / 47 段展开仅 2 段直线 / 最小转弯半径 12m），由 `service/rules/track.lua` 加载校验（version 1、`s` 严格递增、约 0.5m 采样段长、闭合误差 < 0.1m、8 检查点）并打包为 TKT1 blob 传入 `tickkart_core`；首个房间启动时打印 `TRACK_LOAD id=track01 points=3207 length=1603.48 spawns=4`。
- 赛道修改后在 Unity 中用菜单 `TickKart/Export Track01` 重新导出，再重新打包/部署服务端（`shared/tracks/track01.json` 已包含在部署 tar 中）。

## 冒烟与验收（仓库根目录）

```bash
# 默认连 127.0.0.1；可用 HOST（或 TCP_HOST）与 UDP_HOST 指向远端/公网
python3 tools/smoke/check_track.py shared/tracks/track01.json   # TRACK_OK points=.. length=.. closure=..
python3 tools/smoke/tcp_login.py
HOST=<server> python3 tools/smoke/tcp_login.py
python3 tools/smoke/room_flow.py
python3 tools/smoke/udp_move.py        # 需要 UDP 可达
python3 tools/smoke/dod_s1.py all      # S1：房间隔离/重连宽限/心跳；约 80s
python3 tools/smoke/dod_s2.py all      # S2：4 人完整 2 圈 + 观战/掉线/赛末踢出/再开一局；约 5 分钟
```

单测（gtest 29 例 + 5 个 Lua 规则测试）：

```bash
./simcore/build/tests
for t in test_core test_track test_race test_room test_hotfix; do
  sed 's/start = "main"/start = "'"$t"'"/' server/etc/config > /tmp/config.$t
  (cd server && timeout 30 ./skynet/skynet /tmp/config.$t 2>&1 | grep -aE '_OK|FAIL')
done
```

## 一键部署（WSL → 公网 Linux）

前置：远端 Linux x86_64（systemd）、SSH 登录（用户名具备免密 sudo 或 root）、云安全组/防火墙放行 `9001/TCP` 与 `9002/UDP`。

```bash
# WSL 内，仓库根目录；SSH_KEY 指向权限 600 的私钥
SSH_KEY=~/.ssh/<key> bash server/deploy/deploy.sh <user>@<host>

# 复用上次构建产物（跳过 build.sh）
SKIP_BUILD=1 SSH_KEY=~/.ssh/<key> bash server/deploy/deploy.sh <user>@<host>
```

`deploy.sh` 流程：`build.sh` 构建并打包（含 `service/rules/`、`shared/tracks/track01.json`、`luaclib/*.so`）→ `scp` 上传 `tickkart-server.tar.gz` 与 `tickkart.service` 到 `/tmp` → 远端解压到 `/opt/tickkart/server`（覆盖旧版本）、安装 `/etc/systemd/system/tickkart.service` → `systemctl daemon-reload && enable && restart` → 检查 `systemctl is-active` 与 `9001/9002` 监听。可用环境变量：`SSH_KEY`、`SSH_PORT`（默认 22）、`SKIP_BUILD=1`、`REMOTE_ROOT`（默认 `/opt/tickkart`）、`TICKKART_DEPLOY_OUT`（默认 `runtime-data/deploy`）。

systemd 单元（`deploy/tickkart.service`）：

- `WorkingDirectory=/opt/tickkart/server`
- `ExecStart=/opt/tickkart/server/skynet/skynet etc/config`
- `Restart=always`、`RestartSec=2`

运维命令：

```bash
systemctl status tickkart
sudo systemctl restart tickkart
journalctl -u tickkart -f              # 服务端日志
journalctl -u tickkart -n 100 --no-pager
```

## 排查

- 外网 TCP 连不上：检查云安全组/本机防火墙是否放行 9001/TCP；服务端 `ss -lntup` 应见 `0.0.0.0:9001`。
- 进房后收不到快照/不动：检查 9002/UDP 是否放行，以及客户端 `--tk-udp-host`/`UDP_HOST` 是否指向真实可达地址（WSL NAT 下 localhost TCP 可转发但 UDP 需用 WSL IP）。
- 刚启动即退出：`journalctl -u tickkart -n 50` 查看是否缺 `.so`/Lua 文件或端口被占用；确认 `/opt/tickkart/server` 完整解压（`skynet/skynet` 可执行）。
- 数值表修改未生效：看日志 `TUNING_RELOAD_FAIL err=...`（字段缺失/非法值/语法错误会保留旧值并继续运行）；修复 `server/service/rules/tuning.lua` 后 ≤1s 自动重载，成功会打印 `TUNING_RELOAD` 与 `ROOM_TUNING_UPDATE`。
- 启动报 `TRACK_LOAD` 失败：确认 `shared/tracks/track01.json` 存在且为最新导出（部署 tar 应包含该文件），并确认 `server/` 运行目录相对 `shared/tracks/` 的路径可达。
