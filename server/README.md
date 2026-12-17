# TickKart 服务端（skynet）

基于 skynet（Lua 5.5 + C 服务）的游戏服务端：TCP 9001 控制面（登录/房间/心跳）+ UDP 9002 实时面（HELLO/INPUT/SNAPSHOT、KCP 通道），逻辑 30Hz，权威模拟由 `luaclib/tickkart_core.so`（链接 `simcore`）完成。

## 目录

| 路径 | 说明 |
|---|---|
| `service/main.lua` | 启动入口：`test_bootstrap`、`room_mgr`、`kcp_rt`、`udp_rt`、`tcp_gate` |
| `service/config.lua` | 全局参数：端口、房间人数、tick、宽限、心跳等 |
| `service/tcp_gate.lua` | TCP 9001 网关：`u32 BE 长度 + JSON` 帧，登录/恢复会话，按 fd 写回与关闭 |
| `service/agent.lua` | 玩家会话：登录/进房/准备/重连宽限（60s）/UDP 暂离/TCP 心跳（5s ping，15s 无 pong 断开暂离） |
| `service/room_mgr.lua` | 按 key 管理/隔离房间，满 4 人拒绝（`ROOM_FULL`） |
| `service/room.lua` | 房间状态机（Waiting/Ready/Countdown/Racing）、30Hz tick + 快照广播、输入归一化 |
| `service/udp_rt.lua` | UDP 9002 实时网关：HELLO 绑定、INPUT 转发、SNAPSHOT 下发、5s 无包暂离扫描 |
| `service/kcp_rt.lua` | KCP（ch=1）可靠通道测试服务（`lua_kcp.so`） |
| `luaclib/` | C 模块源码与产物：`tickkart_core.c` → `tickkart_core.so`；`kcp/` → `lua_kcp.so` |
| `skynet/` | vendor skynet 源码与构建产物（`skynet/skynet`、`luaclib/*.so`、`cservice/*.so`） |
| `etc/config` | skynet 配置：线程数、lua_path/lua_cpath/luaservice 等（路径均相对 `server/`） |
| `deploy/` | `build.sh`（构建+打包）、`deploy.sh`（一键部署）、`tickkart.service`（systemd 单元） |
| `test/` | `test_core.lua`：启动时自检 simcore C 模块（`CORE_STEP_OK`） |

## 构建

在 WSL2 Ubuntu / Linux 中执行（仓库根目录）：

```bash
bash server/deploy/build.sh
```

脚本执行：
1. `make -C server/skynet linux -j` 构建 skynet 二进制、luaclib、cservice；
2. `cmake -S server/luaclib -B server/build` + `cmake --build server/build` 构建 `tickkart_core.so`、`lua_kcp.so`；
3. 打包运行所需文件（skynet 二进制/lualib/service/luaclib/cservice 的 `.so`、`etc/`、`service/`、`test/`、`luaclib/*.so`）到 `runtime-data/deploy/tickkart-server.tar.gz`（不入库）。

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

前台运行，日志输出到 stdout/stderr（关键行：`TICKKART_BOOT_OK`、`TEST_BOOTSTRAP_OK`、`CORE_STEP_OK`、`GATE_LISTEN 9001`、`UDP_RT_LISTEN 9002`、`AGENT_LOGIN`/`AGENT_OFFLINE`/`AGENT_PONG_TIMEOUT` 等）。

协议要点：
- TCP 9001：`u32 大端长度 + UTF-8 JSON`；`login` → `session{player_id, token, udp_port}`；`join_room{key, animal?}` → `room_joined`；`set_animal{animal}`（仅 `Ready`/`Countdown` 可改，成功广播 `room_state`；未进房 `NOT_IN_ROOM`、非法值 `BAD_ANIMAL`、比赛中 `IN_RACE`）；`ready` → `room_state`/`countdown`(3s)/`race_start{slot}`；`room_joined`/`room_state.members[{id,name,ready,offline,animal}]`（`animal` 白名单 `fika/mimi/mochi/pudding`，缺省/非法回退 `fika`，暂离/重连保留）；心跳 `ping{t}` ↔ `pong{t}`（服务端每 5s 发 ping，15s 无 pong 断开并暂离）。
- UDP 9002：16B 小端头（`<HBBIII`: magic `0x544B`、ver `1`、ch、seq、ack、token_hash）+ payload；ch=0 首字节 `0=HELLO`、`1=INPUT`、`2=SNAPSHOT`；ch=1 为 KCP 包。

参数见 `service/config.lua`：

| 字段 | 默认 | 说明 |
|---|---|---|
| `TCP_PORT` / `UDP_PORT` | 9001 / 9002 | 监听端口（`tcp_gate`/`udp_rt` 绑定 `0.0.0.0`） |
| `MAX_PLAYERS_PER_ROOM` | 4 | 单房上限，超出返回 `error{code="ROOM_FULL"}` |
| `TICK_HZ` / `SNAPSHOT_HZ` | 30 / 30 | 逻辑 tick 与快照频率 |
| `RECONNECT_GRACE_S` | 60 | TCP 断开后保留座位/可 token 重连的宽限 |
| `UDP_AWAY_S` | 5 | UDP 无包多久标记暂离（2s 告警阈值见规格） |
| `TCP_PING_INTERVAL_S` | 5 | 控制面心跳 ping 间隔 |
| `TCP_PONG_TIMEOUT_S` | 15 | 超过该时长无 pong 断开并暂离 |
| `ANIMALS` / `DEFAULT_ANIMAL` | `fika/mimi/mochi/pudding` / `fika` | 房间成员动物选择白名单与默认值（全房间可见） |

## 冒烟与验收（仓库根目录）

```bash
# 默认连 127.0.0.1；可用 HOST（或 TCP_HOST）与 UDP_HOST 指向远端/公网
python3 tools/smoke/tcp_login.py
HOST=<server> python3 tools/smoke/tcp_login.py
python3 tools/smoke/room_flow.py
python3 tools/smoke/udp_move.py        # 需要 UDP 可达
python3 tools/smoke/dod_s1.py all      # 房间隔离/重连宽限/心跳；约 80s
```

## 一键部署（WSL → 公网 Linux）

前置：远端 Linux x86_64（systemd）、SSH 登录（用户名具备免密 sudo 或 root）、云安全组/防火墙放行 `9001/TCP` 与 `9002/UDP`。

```bash
# WSL 内，仓库根目录；SSH_KEY 指向权限 600 的私钥
SSH_KEY=~/.ssh/<key> bash server/deploy/deploy.sh <user>@<host>

# 复用上次构建产物（跳过 build.sh）
SKIP_BUILD=1 SSH_KEY=~/.ssh/<key> bash server/deploy/deploy.sh <user>@<host>
```

`deploy.sh` 流程：`build.sh` 构建并打包 → `scp` 上传 `tickkart-server.tar.gz` 与 `tickkart.service` 到 `/tmp` → 远端解压到 `/opt/tickkart/server`（覆盖旧版本）、安装 `/etc/systemd/system/tickkart.service` → `systemctl daemon-reload && enable && restart` → 检查 `systemctl is-active` 与 `9001/9002` 监听。可用环境变量：`SSH_KEY`、`SSH_PORT`（默认 22）、`SKIP_BUILD=1`、`REMOTE_ROOT`（默认 `/opt/tickkart`）、`TICKKART_DEPLOY_OUT`（默认 `runtime-data/deploy`）。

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
