# TickKart S6「美术 / UX / 演示」规格

- 日期：2027-01-02
- 状态：设计已确认（用户 2027-01-02 确认三节设计、大厅「皮肤」按钮、对局归属判定、结算自动回房重新准备、移除客户端自动模式、演示视频面向 Bilibili 投稿且保持紧凑），待实施
- 设计依据：`docs/superpowers/specs/2026-12-13-tickkart-server-design.md` §6.5、`docs/superpowers/plans/2026-12-13-tickkart-s2-s6-roadmap.md` S6 任务清单（S6-1~S6-7）、S1–S5 已验收实现（30Hz v4 快照、KCP 12B 事件、回放 v1、`tcp_gate` 长度前缀 JSON、IMGUI 客户端模块、`tools/bot` 与 `tools/smoke`）、用户 2027-01-02 确认的设计决策
- 适用范围：S6 全量（S6-1~S6-7）：MySQL 账号/云端设置/历史战绩/回放归属、三界面（大厅/房间/游戏）拆分与统一皮肤、登录注册、设置改键与音量、大厅皮肤页、多赛道（`track02`/`track03` + 房间选图）、低模美术与场景视觉升级、粒子/音效/相机手感、演示物料（架构图/README/Bilibili 演示视频）；同时包含「必须登录才能玩」对既有 bot/smoke 测试工具的登录适配，以及客户端移除自动进房/自动准备（一律走完整 UI 注册登录）

---

## 1. 目标与范围

**目标**：把 TickKart 做到可以录一段紧凑演示视频（发 Bilibili，约 1–2 分钟、不要太长）、放进简历/面试的完成态：
- **账号与我的**：注册/登录（必须登录才能玩）；「我的」页列出自己参与过的最近 50 局（时间、赛道、名次、用时、结果、玩家摘要），每行右侧像英雄联盟一样有下载键（下载 → 已下载 · 播放）；单场可展开玩家结果详情；本地已下载回放可播放/删除。
- **三界面**：拆成 `Menu.unity`（登录/注册 → 大厅 → 房间，以及大厅下的皮肤/设置/我的子页）与 `Race.unity`（游戏界面 + 回放播放界面）两个场景；`NetworkRunner` 跨场景常驻；`SampleScene.unity` 退役。
- **大厅**：按钮「创建房间」「加入房间」「我的」「设置」「皮肤」+ 房间 key 输入框 + 账号信息（昵称/@用户名、动物小图标）+「退出登录」。
- **皮肤页**：展示四个动物（Fika/Mimi/Mochi/Pudding），可选择并保存到账号（`profile_set`）。
- **房间**：固定四个玩家框（动物模型 + 昵称 + 准备状态，空位显示等待加入），右下角「准备/取消准备」，顶部房间 key/状态/选图（三张图可切换，Ready/Countdown 可改，Racing 锁定）；全员准备（≥2 人）后服务端 3 秒倒计时结束自动进入 `Race.unity` 游戏界面；退出房间回大厅。
- **游戏界面**：按 `race_start.track` 加载对应赛道与主题视觉，HUD/小地图/道具槽/结算面板统一明亮低模卡通皮肤；结算面板显示约 5 秒后自动切回房间界面（不要求点按钮；面板保留「返回房间」立即返回与「返回大厅」），回房间后全员 ready 清零，各自重新点「准备」后全员准备才再次 3s 倒计时；保留 S2–S5 的完赛弹窗、观战、断线重连、回放跟车/自由视角/完赛车规则。
- **设置页**：6 动作（油门/刹车/左转/右转/漂移/使用道具）主键 + 副键改键（冲突拒绝、恢复默认），主音量/音效音量/静音；改键与音量云端同步（`tk_user_settings`）并本地缓存，重启后仍生效；`LocalInput` 改读绑定表。
- **多赛道**：新增 `track02`（U 型弯技巧图，1200–1500m，路宽 12–14m）与 `track03`（长直道速度图，1600–1900m，路宽 14–16m），各配 8 检查点/4 发车位/16 道具箱/独立主题；房间选图并下发 `race_start.track`；`track01.json` 字节保持不变。
- **美术/音效/相机**：Blender 补护栏/路肩/起终点门/检查点旗/树/看台/道具箱/香蕉/导弹低模；`TrackVisual` 按主题生成路面/路肩/护栏/门/旗/装饰；Boost 尾焰、漂移火花/烟、导弹尾烟、命中爆炸、拾取闪光粒子 + 基础音效（倒计时/拾取/使用/命中/过圈/完赛等）；相机随速 FOV 与轻微震动。
- **演示物料**：架构图、README 更新（截图/动图/多赛道/MySQL 初始化/协议增量）、演示视频（发 Bilibili 用：时长不框死，但不要太长，约 1–2 分钟、保持紧凑）+ 分镜与录素材（best-effort）。

**不在 S6**：匹配/排位、好友/聊天、充值/换装商城、账号找回/改密码/邮箱、移动端、跨节点多房间集群、回放上传/分享、高级反作弊；`tools/bot/loadtest.cpp` 的 v4 输入 tick 适配保持既有已知缺口；旧 `SampleScene.unity` 与旧 `LobbyPanel`/`ReplayDialog` 界面退役（见 §3.12）。

### 1.1 已敲定决策（用户确认 + 本 spec 定稿）

| 决策点 | 结论 |
|---|---|
| 范围与顺序 | 全量 S6-1~S6-7 一次规划；实施顺序**服务端/流程优先，美术与多赛道其次**（§7） |
| 界面路线 | 拆 `Menu.unity` + `Race.unity` 两场景 + IMGUI 统一皮肤（不引入 UGUI 页面；`com.unity.ugui` 已装但不用） |
| 美术风格 | 明亮低模卡通赛道（参考 QQ 飞车）：高明度色块、低模模块化路面/护栏/道具模型；Blender 资产一律走 Blender MCP 活会话逐件建模 + `look` 检查图 + 每次调用带用户原话 user_prompt + 用户验收后才继续/提交 |
| 账号存储 | MySQL/MariaDB；服务端用 skynet 自带纯 Lua 客户端 `skynet.db.mysql`（`server/skynet/lualib/skynet/db/mysql.lua`），新增独立 `account` 服务集中访问数据库 |
| 登录策略 | **必须登录才能玩**：除握手（`login`→`session`/`resume`）与 `auth_register/auth_login/ping/pong` 外，所有业务消息未登录一律返回 `NOT_LOGGED_IN`；不提供游客模式 |
| 无自动模式 | 客户端移除旧的自动登录/自动进房/自动准备（`autoJoin`/`autoReady`、`--tk-auto/--tk-ready/--tk-user/--tk-pass/--tk-register/--tk-room/--tk-name` 及 `client.json` 的账号/房间字段全部取消）；打开游戏一律进登录页，注册/登录、进房、准备全部由玩家在 UI 手动完成（旧自动模式是因为以前没有完整 UI，S6 起有完整 UI 就不再需要） |
| 三界面 | 大厅 / 房间 / 游戏三界面独立拆分（参考 QQ 飞车）：大厅按钮 `创建房间 / 加入房间 / 我的 / 设置 / 皮肤`；房间固定四个玩家框（进房显示动物与昵称）+ 右下角「准备」；全员准备后 3 秒倒计时进入游戏界面（沿用服务端 `Countdown` 3s） |
| 结算与下一局 | 结算面板（`results_show` 后）显示约 5 秒**自动返回房间界面**（与服务端 `Results` 停留 `RESULTS_DURATION_S=5` 后回 `Ready` 同步，本地 5 秒计时兜底，收到回 Ready 的 `room_state` 可提前触发）；面板保留「返回房间」（点击立即回房）与「返回大厅」（`leave_room` 回大厅）按钮；回房间后全员 `ready` 清零（服务端现有逻辑），需各自重新点「准备」，全员准备后服务端重新 3s 倒计时开下一局 |
| 皮肤按钮 | 大厅「皮肤」进入皮肤页：展示四个动物 Fika/Mimi/Mochi/Pudding（对应 `fika/mimi/mochi/pudding`）可选，保存到账号；此后进房使用账号当前动物（房间界面不设切换动物入口，`set_animal` 协议仅保留兼容） |
| 我的/历史战绩 | 「我的」页显示最近 50 局倒序；只显示自己参与过的对局（服务端按 `account_id` 过滤）；每行右侧下载键（未下载→下载→已下载·播放），点击行展开单场玩家结果详情；另有「本地回放」标签扫描 `runtime-data/replays/*.tkr` 播放/删除 |
| 对局归属 | 以 MySQL 自增 `account_id`（永久唯一，昵称/动物可改、归属不变）为唯一依据；`tk_races` + `tk_race_players` 在 `finish_race` 时写入；`my_races`/`replay_list`/`replay_download` 全部 join `tk_race_players` 校验（§2.6） |
| 旧回放 | S6 之前已落盘的回放没有 `tk_races`/`tk_race_players` 记录：服务端列表任何账号都看不到，下载返回 `REPLAY_FORBIDDEN`；已下载到本地的旧 `.tkr` 仍可在「本地回放」播放（格式 v1 不变，`track01` 字节不变） |
| 同账号多端 | 后登录顶掉旧会话：旧连接收到 `account_kicked {reason:"login_elsewhere"}` 后回登录页并停止自动重连；旧 agent 离开房间、注销 token、退出 |
| 密码哈希 | PBKDF2-HMAC-SHA1（`skynet.crypt.hmac_sha1(key, text)` 返回 20 字节原始摘要；该函数在 `server/skynet/lualib-src/lsha1.c`），16 字节随机盐，`LOGIN_PBKDF2_ITERATIONS = 10000`，存 hex（hash 40 字符 + salt 32 字符）；仓库无 sha256 实现，故用 HMAC-SHA1（验收报告注明安全边界） |
| 改键方案 | 6 动作主键 + 副键（默认：油门 W/↑、刹车 S/↓、左转 A/←、右转 D/→、漂移 Space/无、使用道具 Z/无）；使用 Unity Input System `Key` 枚举名存储；同键冲突拒绝（主/副全表唯一），保留键禁止绑定；支持恢复默认与清空副键；云端 `tk_user_settings.keybinds_json` + 本地缓存双写 |
| 音量 | 主音量 `master`(0–100，默认 100)、音效 `sfx`(0–100，默认 80)、静音 `muted`(默认 false)；`AudioListener.volume = muted ? 0 : master/100`，单次音效音量 = 基准 × `sfx/100`；云同步 `volume_json` + 本地缓存 |
| 多赛道 | 新增 2 张：`track02`（U 型弯技巧图）与 `track03`（长直道速度图）；track01 字节不变；房间任意成员在 Ready/Countdown 可 `set_track` 改图并广播 `room_state.track`，`Racing/Finished/Results` 锁定；`race_start.track` 下发本局赛道；回放按文件 `track_id` 加载并校验 hash |
| 音效/粒子 | 粒子 + 基础音效都做（§5.3），素材用 Unity MCP `generate_audio` 或脚本合成短 WAV，不使用版权不明素材 |
| 演示物料 | 演示视频发 Bilibili 用：时长不严格框死但不要太长（约 1–2 分钟，按内容取舍镜头、保持紧凑）；录素材优先桌面自动化 + 抓屏（best-effort，见 §6.6），不具备则出分镜步骤卡由用户手动录制；成片由用户验收后入库 |
| 客户端场景 | `Menu.unity`=构建索引 0（启动场景），`Race.unity`=构建索引 1；`SampleScene.unity` 删除；`NetworkRunner` 挂 Menu 并 `DontDestroyOnLoad`，不随场景销毁；3D 显示对象进入 Race 时构建、离开时销毁（§3.1） |
| 协议版本 | `TC_VERSION` 保持 4；快照/KCP 字节不变；仅新增 TCP JSON 消息与字段（`room_state` 增 `track`/`tracks`，均向后兼容增量） |

### 1.2 全局约束（沿用设计文档 + S2–S5）

- 固定 tick 30Hz；快照 v4 30Hz；坐标系 Y-up 左手系、米、弧度；服务端仍是唯一权威。
- 客户端仅用 Unity 新 Input System（`Keyboard.current`/`Mouse.current`），禁止旧 `UnityEngine.Input`（IMGUI 文本输入框除外，沿用 `GUI.TextField`）。
- `runtime-data/`（含 `replays/`、`mysql.json`、`build/`）不入库；不写死本机绝对路径；文档/脚本/日志/截图/视频禁止出现真实公网 IP、SSH 凭据、主机名、数据库密码、本机用户名/内网 IP。
- 不保存密码明文：客户端不保存密码（不进日志、不进任何缓存或配置文件；`client.json` 只有服务器地址/弱网/日志等连接参数，不含账号密码）。
- 提交规范 `feat/fix/test/docs/chore:`；不自动 commit/push；未得到用户逐任务确认前不自动连续推进后续任务。
- Windows PowerShell 5.1 用 `;` 分隔；WSL 命令形如 `wsl -d Ubuntu -- bash -lc "..."`；仓库 Windows 路径 `e:\pro\TickKart`（WSL `/mnt/e/pro/TickKart`）。
- 调试分工沿用 S3–S5：本地编译/单测/EditMode 由实现方执行；skynet Lua 测试、bot/smoke 联调、Unity 实机验收由用户执行（实现方给步骤卡并分析日志）；用户另行授权时再代跑。

> **大白话**：这一阶段是「把游戏做成能拿去面试演示的完整产品」。加一个 MySQL 账号系统，必须注册登录才能玩；大厅有创建/加入房间、我的战绩、设置、皮肤五个按钮；点皮肤能看四个动物并选一个存到账号；进房间能看到四个玩家框和右下角准备按钮，房内任何人都能切三张赛道图，全员准备数 3 秒就进比赛画面；打完可以在「我的」里看到自己打过的每一局，每行旁边有下载键，像英雄联盟一样点一下就能下载并播放回放，但只能看到和下载自己打过的局。设置页能改 6 个动作的主副键和音量并存到账号。美术换成明亮低模卡通风，加两张新图、粒子、音效和更有速度感的镜头，最后出架构图、README 和 2 分钟演示视频。

---

## 2. 服务端：账号 / 设置 / 战绩 / 回放归属（MySQL）

### 2.1 MySQL 接入与配置

- 新增 skynet 服务 `server/service/account.lua`（注册全局名 `account`），所有数据库访问集中在此服务，`agent`/`room` 只通过 `skynet.call("account", "lua", ...)` 调用。
- 使用 `server/skynet/lualib/skynet/db/mysql.lua`（纯 Lua，基于 `skynet.socketchannel` + `skynet.crypt`，无需编译 C 扩展）；`mysql.connect{host, port, user, password, database, charset="utf8mb4"}`、`conn:query(sql)`（返回结果表或 `{badresult=true, err=...}`），`mysql.quote_sql_str(s)` 做字符串转义，所有字符串参数先转义；用户名先过白名单正则再入库。
- **连接配置（不写死密码）**：`account` 服务按以下顺序加载：
  1. 环境变量 `TICKKART_MYSQL_HOST` / `TICKKART_MYSQL_PORT` / `TICKKART_MYSQL_USER` / `TICKKART_MYSQL_PASSWORD` / `TICKKART_MYSQL_DATABASE`（任一存在则覆盖文件同名项）；
  2. `../runtime-data/mysql.json`（相对 `server/` 运行目录，即仓库 `runtime-data/mysql.json` 或服务器 `/opt/tickkart/runtime-data/mysql.json`，不入库，权限 600）；
  3. `./runtime-data/mysql.json`。
  - 文件字段：`{"host":"127.0.0.1","port":3306,"database":"tickkart","user":"tickkart","password":"<运行时生成>"}`。
- **容错**：启动时尝试连接，失败不阻止 skynet 启动其他服务；每 5 秒重试并打印 `ACCOUNT_DB_DOWN`（连接成功后打印 `ACCOUNT_DB_UP`）。DB 不可用时所有 `auth_*`/`profile_set`/`settings_*`/`my_races`/`record_race` 返回 `{ok=false, code="SERVER_BUSY"}` 并打日志；`query` 失败后丢弃旧连接、重连一次重试当前语句，仍失败返回 `SERVER_BUSY`（不影响游戏内已有会话与房间进程）。
- **`schema.sql`**：`server/deploy/schema.sql`（幂等 `CREATE TABLE IF NOT EXISTS`，utf8mb4）：

| 表 | 字段 | 说明 |
|---|---|---|
| `tk_accounts` | `id BIGINT UNSIGNED AUTO_INCREMENT PK`、`username VARCHAR(16) NOT NULL UNIQUE`、`password_hash CHAR(40) NOT NULL`、`salt CHAR(32) NOT NULL`、`iterations INT NOT NULL DEFAULT 10000`、`nickname VARCHAR(24) NOT NULL`、`animal VARCHAR(16) NOT NULL DEFAULT 'fika'`、`created_at BIGINT NOT NULL`、`last_login_at BIGINT NOT NULL DEFAULT 0` | 账号主表；`id` 即 `account_id`（永久唯一归属依据）；`username` 唯一索引（MySQL 默认排序规则不区分大小写，注册保留原始大小写、登录不区分大小写匹配） |
| `tk_user_settings` | `account_id BIGINT UNSIGNED PK`、`keybinds_json TEXT NOT NULL`、`volume_json VARCHAR(255) NOT NULL`、`updated_at BIGINT NOT NULL` | 云端设置；注册时插入一行空串（空串 = 未自定义，客户端用默认表）；`keybinds_json` 合法结构见 §2.4 |
| `tk_races` | `id BIGINT UNSIGNED AUTO_INCREMENT PK`、`room_key VARCHAR(32) NOT NULL`、`track_id VARCHAR(32) NOT NULL`、`replay_id VARCHAR(64) NULL`、`reason VARCHAR(32) NOT NULL`、`started_at BIGINT NOT NULL`、`ended_at BIGINT NOT NULL`、`duration_ms INT NOT NULL`、`created_at BIGINT NOT NULL`，`KEY idx_ended_at (ended_at)` | 每局一行（`all_finished`/`timeout`）；`replay_id` 落盘失败或未录为 `NULL` |
| `tk_race_players` | `race_id BIGINT UNSIGNED NOT NULL`、`account_id BIGINT UNSIGNED NOT NULL`、`slot TINYINT NOT NULL`、`nickname VARCHAR(24) NOT NULL`、`animal VARCHAR(16) NOT NULL`、`rank INT NOT NULL`、`laps INT NOT NULL`、`time_ms INT NOT NULL`、`finished TINYINT(1) NOT NULL`、`abandoned TINYINT(1) NOT NULL`，`PRIMARY KEY (race_id, slot)`，`KEY idx_account_race (account_id, race_id)` | 每个开赛 slot 一行（含未完赛/弃赛/被踢/离线者）；`nickname/animal` 为开赛时快照；不加外键约束（由服务端保证） |

- **`server/deploy/setup_mysql.sh`**（幂等初始化脚本，在数据库主机以 root/sudo 运行；本地 WSL 与公网服务器通用）：
  - 用法：`sudo bash server/deploy/setup_mysql.sh`（默认库名 `tickkart`，可用环境变量 `TK_DB_NAME` 覆盖）；脚本按自身位置解析 `RUNTIME_DIR="$(cd "$(dirname "$0")/../.." && pwd)/runtime-data"`（仓库 `runtime-data/` 或 `/opt/tickkart/runtime-data/`，与 `account` 服务读取的 `../runtime-data/mysql.json` 为同一文件）。
  - 检测 `mysql`/`mariadb` 客户端与 systemd 单元（`mariadb` 或 `mysql`，存在则启动并 enable）；未安装时打印「请先安装 mariadb-server 或 mysql-server」并退出非 0（脚本不自动 apt 安装）。
  - `CREATE DATABASE IF NOT EXISTS <db> CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci;`
  - 创建/复用本地数据库用户 `tickkart`@`localhost`：若 `$RUNTIME_DIR/mysql.json` 已存在则读取其中的 `user/password` 复用；否则生成随机 20 位密码；经临时 SQL 文件（`mktemp`，`trap` 删除，不把密码放命令行参数/不打印到 stdout）执行 `CREATE USER IF NOT EXISTS ... IDENTIFIED BY ...`、`GRANT ALL PRIVILEGES ON <db>.* TO 'tickkart'@'localhost'`、`FLUSH PRIVILEGES`。
  - 执行 `schema.sql`（`mysql <db> < schema.sql`）。
  - 首次运行写 `$RUNTIME_DIR/mysql.json`（`host=127.0.0.1, port=3306`，`chmod 600`）；文件已存在且能连库时只补执行 `schema.sql`，不覆盖配置。
- **`server/deploy/build.sh`**：打包 `shared/tracks/*.json` 全部三张图（原仅 track01），且把 `server/deploy/schema.sql`、`server/deploy/setup_mysql.sh` 复制到包内 `deploy/` 目录。
- **`server/deploy/deploy.sh`**：上传解包后、重启服务前，若远端存在 `mysql` 或 `mariadb` 命令则执行 `<REMOTE_ROOT>/server/deploy/setup_mysql.sh`（首次部署自动建库建表并生成配置；重复部署幂等）；`tickkart.service` 的 `After` 增加 `mariadb.service mysql.service`（不存在的单元会被 systemd 忽略）。
- `server/service/config.lua` 新增：`DEFAULT_TRACK = "track01"`、`LOGIN_PBKDF2_ITERATIONS = 10000`、`NICKNAME_MAX = 16`、`USERNAME_MIN = 3`、`USERNAME_MAX = 16`、`PASSWORD_MIN = 6`、`PASSWORD_MAX = 32`、`MY_RACES_MAX = 50`、`MYSQL_CONFIG_PATHS = { "../runtime-data/mysql.json", "./runtime-data/mysql.json" }`。
- `main.lua` 启动顺序：`test_bootstrap → hotfix → replay → account → room_mgr → kcp_rt → udp_rt → tcp_gate`。

### 2.2 密码哈希与账号校验（`server/service/rules/account_logic.lua` 纯逻辑模块）

- 纯逻辑模块（无 skynet / 无 DB 依赖，可被 `test_account_logic.lua` 单独加载）：
  - `validate_username(u)`：3–16 字符，正则 `^[A-Za-z0-9_]+$`；失败 `BAD_USERNAME`。
  - `validate_password(p)`：6–32 个字符（UTF-8 字符数，不含控制字符）；失败 `BAD_PASSWORD`。
  - `validate_nickname(n)`：去首尾空白后 1–16 个 Unicode 字符，不含控制字符（`\0`–`\31`）；失败 `BAD_PROFILE`。
  - `validate_animal(a)`：`cfg.ANIMALS` 白名单（`fika/mimi/mochi/pudding`）；失败 `BAD_ANIMAL`。
  - `pbkdf2_sha1(password, salt, iterations, dklen=20)`：用 `skynet.crypt.hmac_sha1(key, text)`（第 1 个参数是 HMAC key，第 2 个是 message，返回 20 字节二进制）；`U1 = HMAC(password, salt .. "\0\0\0\1")`（`\1` 为大端 u32 块序号 1），`Ui = HMAC(password, U_{i-1})`，累加异或到 `U1`，重复 `iterations` 次，返回前 `dklen` 字节。`hex_encode(bytes)`/`hex_decode(hex)` 小写 hex；`constant_time_eq(a, b)` 固定长度逐字节异或比较。
  - `validate_keybinds(json_str)` / `validate_volume(json_str)`：见 §2.4。
- 注册：`salt = crypt.randomkey()`（16 字节）→ hex；`hash = pbkdf2_sha1(password, salt_raw, cfg.LOGIN_PBKDF2_ITERATIONS)` → hex；`INSERT tk_accounts (username, password_hash, salt, iterations, nickname, animal, created_at, last_login_at)`（`nickname=username`、`animal='fika'`）；`UNIQUE` 冲突（errno 1062）返回 `USERNAME_TAKEN`；同时 `INSERT tk_user_settings`（空串设置）。
- 登录：按 `username` 查行（`WHERE username='<esc>' LIMIT 1`，不区分大小写）；不存在或密码不符统一返回 `BAD_CREDENTIALS`（不区分原因）；成功则用行内 `salt`/`iterations` 重算并 `constant_time_eq` 比较，更新 `last_login_at=os.time()`，返回 `{ok=true, account={id, username, nickname, animal}, settings={keybinds, volume}}`。
- 性能兜底规则：登录单次目标 <1s；若实机/公网实测 >1s，则将 `LOGIN_PBKDF2_ITERATIONS` 降为 1000 并在验收报告记录（存量行按行内 `iterations` 字段兼容）。

### 2.3 协议增量（TCP JSON，`TC_VERSION` 保持 4）

握手不变：`login {name[, token]}` → `session {player_id, token, udp_port[, resumed:true]}`（`tcp_gate` 与 `agent.resume` 逻辑保留；`resume` 后 agent 仍保留已绑定的账号与房间）。

**未登录限制**：仅 `ping`/`pong`/`auth_register`/`auth_login`/`logout` 可在未登录时发送；其余客户端消息一律返回 `error {code:"NOT_LOGGED_IN"}`。

| 方向 | 消息 | 字段与行为 |
|---|---|---|
| C→S | `auth_register` | `{username, password}`：校验格式 → 创建账号并自动登录；成功回 `auth_ok`；失败 error：`BAD_USERNAME`/`BAD_PASSWORD`/`USERNAME_TAKEN`/`IN_ROOM`/`SERVER_BUSY` |
| C→S | `auth_login` | `{username, password}`：成功绑定账号、顶掉同账号旧会话、回 `auth_ok`；失败 `BAD_CREDENTIALS`/`IN_ROOM`/`SERVER_BUSY`。**在房间内（`room ~= nil`）禁止登录/注册/切号**，返回 `IN_ROOM`（需先 `leave_room`） |
| S→C | `auth_ok` | `{account_id, username, nickname, animal, keybinds, volume}`：`keybinds`/`volume` 为云端保存的 JSON 字符串（未自定义为 `""`）；客户端据此初始化账号资料与设置 |
| C→S | `logout` | 已登录时：`leave_room()` → 清除 agent 账号字段 → `account.unbind(account_id, pid)` → 回 `logged_out`；未登录时幂等直接回 `logged_out`；TCP 会话保留，可再次 `auth_login` |
| C→S | `profile_set` | `{nickname?, animal?}`：登录后、且不在房间（在房返回 `IN_ROOM`）可发；校验后更新 `tk_accounts` 与 agent 缓存；成功回 `profile_ok {nickname, animal}`；失败 `BAD_PROFILE`/`BAD_ANIMAL`/`SERVER_BUSY` |
| C→S | `settings_get` | 返回 `settings_ok {keybinds, volume}`；失败 `SERVER_BUSY` |
| C→S | `settings_set` | `{keybinds, volume}`：按 §2.4 校验（服务端不解析具体按键语义，只校验结构与主副键非空唯一/音量范围）→ 更新 `tk_user_settings`（`updated_at=os.time()`）→ 回 `settings_ok {keybinds, volume}`；失败 `BAD_SETTINGS`/`SERVER_BUSY` |
| C→S | `my_races` | 返回 `my_races {items:[...]}`（字段见 §2.6；无对局时 `items` 为空表，客户端兼容 `{}` 与 `[]`）；失败 `RACES_UNAVAILABLE`/`SERVER_BUSY` |
| C→S | `join_room` | `{key[, animal]}`：必须已登录；成员昵称取账号 `nickname`；动物取 `valid_animal(msg.animal) or 账号 animal`（S6 客户端不传 `animal`，一律用账号资料）；`room_mgr.join(key, pid, nickname, token, animal, account_id)`。错误沿用 `ALREADY_IN_ROOM`/`ROOM_FULL`/`IN_RACE` |
| C→S | `set_track` | `{track}`：仅房内可发，否则 `NOT_IN_ROOM`；由房间校验状态与赛道（§2.5），失败 error：`BAD_STATE`/`TRACK_NOT_FOUND`；成功由房间广播 `room_state` |
| C→S | `replay_list` | 只返回当前账号参与过的、`replay_id` 存在的回放（§2.6）；未登录 `NOT_LOGGED_IN`；底层失败 `REPLAY_UNAVAILABLE` |
| C→S | `replay_download` | 登录后：`id` 格式非法或回放文件不存在 → `REPLAY_NOT_FOUND`；文件存在但当前账号不在该局 `tk_race_players`（含 S6 之前的旧回放）→ `REPLAY_FORBIDDEN`；通过后按 S5 原逻辑分块推送 `replay_chunk` |
| S→C | `room_state` / `room_joined` | 原有字段不变，新增 `track`（当前选图 id）与 `tracks`（服务端可用图 id 数组，按 id 排序，如 `["track01","track02","track03"]`）；`members` 仍为 `{id,name,ready,offline,animal}`（`id` 是会话 pid，不暴露 `account_id`） |
| S→C | `race_start` | `track` 为本局开赛时冻结的赛道 id（用于客户端加载对应地图）；其余字段（`slot`/`timeout_s`/`tuning`/`spectator`）不变 |
| S→C | `account_kicked` | `{reason:"login_elsewhere"}`：同账号在别处登录，旧连接收到后回登录页并停止自动重连；随后服务端关闭旧连接并退出旧 agent |

- 错误码汇总（新增）：`BAD_USERNAME`、`BAD_PASSWORD`、`USERNAME_TAKEN`、`BAD_CREDENTIALS`、`NOT_LOGGED_IN`、`IN_ROOM`、`BAD_PROFILE`、`BAD_SETTINGS`、`SERVER_BUSY`、`RACES_UNAVAILABLE`、`TRACK_NOT_FOUND`、`BAD_STATE`、`REPLAY_FORBIDDEN`。
- 空表编码注意：服务端 `json.lua` 将空表编码为 `{}`（现有行为）；客户端解析 `items`/`tracks`/`members` 时把非数组值一律视为空列表。

### 2.4 设置校验规则（服务端与客户端共用语义）

- `keybinds_json`（≤2048 字节）：JSON 对象，恰好 6 个键 `throttle`、`brake`、`steerLeft`、`steerRight`、`drift`、`useItem`；每个值是 `{"primary":"<Key枚举名 1..32 字符>","secondary":"<Key枚举名 0..32 字符>"}`；`primary` 非空；同一动作主副不同；全部非空键值互不重复（大小写敏感精确比较；`secondary` 为空串表示未绑定）。`json.decode` 用 `pcall` 包裹。
- `volume_json`（≤128 字节）：`{"master":0..100,"sfx":0..100,"muted":true|false}`，`master`/`sfx` 必须为整数（`math.tointeger`）。
- 任一不合法返回 `BAD_SETTINGS`，不写库、不覆盖旧值。
- 默认值由客户端 `KeyBindings` 定义：`throttle W/UpArrow`、`brake S/DownArrow`、`steerLeft A/LeftArrow`、`steerRight D/RightArrow`、`drift Space/None`、`useItem Z/None`；音量 `master=100, sfx=80, muted=false`。云端字段为空串时用默认。
- 客户端保留键（不可绑定，服务端不校验）：`Escape`、`Backquote`、`F1`–`F12`、`PrintScreen`、`Pause`；`Backquote` 保留给比赛中/回放中呼出鼠标、`F1` 保留给网络调试面板。允许绑定常规字母/数字/方向键/Space/Shift/Ctrl/Alt/Enter 等物理键。

### 2.5 服务端模块改动

- **`agent.lua`**：
  - 新增会话字段：`account_id, username, nickname, animal`（`logged_in = account_id ~= nil`）。
  - `handle_client_msg` 新增分支：`auth_register`、`auth_login`、`logout`、`profile_set`、`settings_get`、`settings_set`、`my_races`、`set_track`（转 `room.set_track`）；未登录守卫（§2.3）。
  - `auth_login`/`auth_register` 成功后调 `account.bind(account_id, skynet.self())` 取 `old_pid`；若 `old_pid` 存在且 `old_pid ~= skynet.self()` 则 `skynet.send(old_pid, "lua", "kick_by_login")`。若本 agent 原先绑定了另一账号，先 `account.unbind(旧 account_id, self)`。
  - `join_room`：`name_` 改用账号昵称；传给 `room_mgr.join` 的参数为 `(key, pid, nickname, token, valid_animal(msg.animal) or self.animal, account_id)`；重连恢复的幂等返回带上 `track`/`tracks`/`state`（来自 `room.info`）。
  - `replay_list`：改为 `account.replay_list(account_id)`（内部向 `replay` 服务取 `meta`）；`replay_download`：先 `replay.stat`（不存在 `REPLAY_NOT_FOUND`），再 `account.can_access_replay(account_id, id)`，不通过推 `error {code="REPLAY_FORBIDDEN", id}`，通过后沿用分块推送。
  - `disconnect` / `mark_offline` / 60s 超时退出 / `exiting`：行为沿用；agent 退出（`skynet.exit()` 前的统一清理函数）时调用 `account.unbind(account_id, skynet.self())`（仅当在线映射仍是自己），保留原 token 注销与 `leave_room`。
  - `resume`（`tcp_gate` 断线重连）：保留账号字段与房间，返回 `session {resumed=true}`；客户端重连后无需再次 `auth_login`。
  - `kick_by_login` 命令：`leave_room()` → `unregister_tokens()` → `push({type="account_kicked", reason="login_elsewhere"})` → `tcp_gate close fd` → `account.unbind`（映射已属于新 pid 时为空操作）→ `skynet.exit()`。
- **`account.lua`**（新服务）：加载配置/连接/重试；命令：`register(username, password)`、`login(username, password)`、`bind(account_id, pid)`→返回旧 pid、`unbind(account_id, pid)`、`profile_set(account_id, nickname?, animal?)`、`settings_get(account_id)`、`settings_set(account_id, keybinds, volume)`、`my_races(account_id)`、`replay_list(account_id)`、`can_access_replay(account_id, replay_id)`、`record_race(race)`（事务写入 `tk_races` + `tk_race_players`，失败回滚并返回 `{ok=false, code=...}`）。
- **`room_mgr.lua`**：`join` 多接收 `account_id` 并透传 `room.enter(pid, name, token, animal, account_id)`。
- **`room.lua`**：
  - 成员 `m` 增加 `account_id`；`race_slots[i] = {pid, name, account_id}`（开赛名单冻结，含离场/被踢/超时者）；`rec_roster` 不变（回放格式不变）。
  - 多赛道：`room_track`（当前选图，初始 `cfg.DEFAULT_TRACK`）与 `race_track`（开赛冻结）；按 id 加载并缓存 `track_rules.load(id)` 结果（`blob/length/spawns/item_boxes/points` + `hash = replay_rules.fnv1a64(blob)`）。`track_rules.available_ids()` 返回可用图 id 数组。
  - `on_set_track(pid, track_id)`：非成员 `NOT_IN_ROOM`；`state` 为 `Racing/Finished/Results` 返回 `BAD_STATE`；`track_id` 不在 `available_ids` 或加载失败返回 `TRACK_NOT_FOUND`；成功则 `room_track = track_id`，`broadcast_room_state()`（Countdown 中改图不取消倒计时、不清准备）。`on_enter` 幂等返回与 `info` 返回都带 `track`/`tracks`/`state`/`members`。
  - `maybe_start`：3s 倒计时到点后按 `room_track` 取缓存赛道数据（blob/hash/length/spawns/boxes），置 `race_track = room_track`、`race_started_at = os.time()`；`race_start.track = race_track`；观战/完赛观战的 `race_start` 同样用 `race_track`。回放 meta 的 `track_id = race_track`。
  - `finish_race` 顺序：落盘回放得 `replay_id` → 计算 `results = race.build_results(...)` → 组装战绩并 `pcall(skynet.call, "account", "lua", "record_race", race_data)`（失败只打 `ROOM_RACE_RECORD_FAIL code=...`，不阻塞结算；`replay_id` 可为 nil）→ 再执行原有踢 offline 成员 / `#members==0` 退出 / 广播 `race_end` / Results 计时。`record_race` 数据：`room_key=key, track_id=race_track, replay_id=replay_id, reason=reason, started_at=race_started_at, ended_at=os.time(), duration_ms=race_time_ms`，`players` 按开赛 slot 1..#race_slots：`{account_id, slot=i-1, nickname=race_slots[i].name, animal=rec_roster[i].animal, rank=results[i].rank, laps=karts[i].laps_done, time_ms=(finished[i] and finish_time_ms[i]) or race_time_ms, finished=finished[i]==true, abandoned=abandoned[i]==true}`。`Results` 停留 `RESULTS_DURATION_S`(5s) 后回 `Ready` 并清零全员 `ready`、广播 `room_state`（现有行为，保留；客户端结算面板约 5 秒自动回房间与之对齐）。
  - `on_set_animal` 保留兼容（房间界面不提供入口）；`on_enter` 的 `valid_animal(animal) or cfg.DEFAULT_ANIMAL` 不变（agent 已传入账号动物）。
  - `broadcast_room_state` 附加 `track = room_track`、`tracks = available_ids()`（room 实例内缓存一次列表）。
- **`replay.lua`**：新增命令 `meta(id)` → 不存在 `{ok=false, code="REPLAY_NOT_FOUND"}`，存在返回 `{ok=true, item={id,time,room,track,players,duration_ms,size,frames,events}}`；其余（save/list/stat/read_chunk/prune）不变。
- **`rules/track.lua`**：新增 `M.available_ids()`：在候选目录（`../shared/tracks`、`./shared/tracks`、`shared/tracks` 中第一个存在者）用 `io.popen("ls -1 -- '" .. dir .. "'")` 列出 `*.json`，去掉扩展名、排序返回（如 `{"track01","track02","track03"}`）；`M.load(id)` 已支持任意 id（校验 `doc.id == id`、schema v2 规则不变）。

### 2.6 对局与回放归属判定（用户 2027-01-02 确认的链路）

1. **登录绑定**：`auth_login`/`auth_register` 成功后，`agent` 持有 `account_id`（MySQL 自增主键，永久不变）；断线重连（`resume`）保留该绑定。
2. **开赛冻结**：进入 `Racing` 时 `room.race_slots[i] = {pid, name, account_id}` 与 `rec_roster[i] = {animal, name}` 冻结本局名单；之后改昵称/换动物/被顶号都不影响本局归属与落库快照。
3. **同处落库**：`finish_race` 里落盘回放拿到 `replay_id` 后，同一流程调用 `account.record_race`：一个事务写 1 行 `tk_races`（带 `replay_id`，可为 NULL）+ 每个开赛 slot 1 行 `tk_race_players`（含未完赛、超时、离线、离场、被踢者；`finished=0/1`，`abandoned=0/1`，`rank` 用 `race.build_results` 的全员名次）。DB 写失败只记日志，不影响回放文件与客户端结算。
4. **「我的」查询**：`my_races` 仅按 `account_id`：
   `SELECT r.id, r.room_key, r.track_id, r.replay_id, r.reason, r.started_at, r.ended_at, r.duration_ms, p.rank, p.laps, p.time_ms, p.finished, p.abandoned FROM tk_races r JOIN tk_race_players p ON p.race_id = r.id WHERE p.account_id = <id> ORDER BY r.ended_at DESC, r.id DESC LIMIT 50`；再按返回的 `race_id` 批量取该局全部玩家（`ORDER BY rank, slot`）。返回给客户端的 `players` 只含 `{nickname, animal, rank, laps, time_ms, finished, abandoned, is_me}`（**不返回任何 account_id**）；每条 item 字段：`id, room_key, track_id, replay_id(可缺省), reason, started_at, ended_at, duration_ms, my_rank, my_laps, my_time_ms, my_finished, my_abandoned, players[]`。无对局时 `items` 为空。
5. **回放列表**：`replay_list` = `SELECT r.replay_id FROM tk_races r JOIN tk_race_players p ON p.race_id = r.id WHERE p.account_id = <id> AND r.replay_id IS NOT NULL ORDER BY r.ended_at DESC, r.id DESC LIMIT 50`；逐个向 `replay` 服务取 `meta(id)`，已被裁剪/不存在的跳过；返回的条目结构沿用 S5（`id/time/room/track/players/duration_ms/size/frames/events`）。
6. **下载权限**：`replay_download` 先 `replay.stat(id)`（不存在/非法 → `REPLAY_NOT_FOUND`），再 `can_access_replay`：`SELECT 1 FROM tk_races r JOIN tk_race_players p ON p.race_id = r.id WHERE r.replay_id = '<esc>' AND p.account_id = <id> LIMIT 1`；无行（含 S6 之前的旧回放、别人的对局）→ `REPLAY_FORBIDDEN`；有行才按 S5 分块推送。分块只在开始时校验一次归属。
7. **历史旧回放**：S6 前落盘的 `.tkr` 在 MySQL 中没有 `tk_races` 记录 → 任何账号的 `replay_list` 不包含、`replay_download` 返回 `REPLAY_FORBIDDEN`；已下载到本地的旧 `.tkr` 在「本地回放」标签仍可播放与删除。
8. **同账号多端**：以最后一次 `auth_login`/`auth_register` 成功的连接为准；旧连接收 `account_kicked` 并断线；旧 agent 离房按既有离场规则处理（取消准备/取消倒计时/Racing 中标记 abandoned）。
9. 换昵称、换动物、改键位、静音均不改变 `account_id`；归属始终只看 `account_id`。

### 2.7 客户端移除自动模式；bot / smoke 登录适配（因「必须登录才能玩」）

- **客户端（Unity）：不做自动登录/自动进房/自动准备**。移除旧 `autoJoin`/`autoReady` 自动逻辑及参数（`--tk-auto`/`--tk-ready`/`--tk-user`/`--tk-pass`/`--tk-register`/`--tk-room`/`--tk-name`、`client.json` 的 `username`/`password`/`name`/`room_key`/`auto_join`/`auto_ready`）；启动一律进登录页，由玩家在 UI 手动注册/登录、输入房间 key 进房、点准备（进房与准备在房间页手动完成）。`client.json` 与 `--tk-*` 仅保留连接与调试参数：`tcp_host`/`tcp_port`/`udp_host`/`log_path`/`delay_ms`/`loss_pct`（对应 `--tk-tcp-host`/`--tk-tcp-port`/`--tk-udp-host`/`--tk-log`/`--tk-delay`/`--tk-loss`）及比赛内调试参数 `--tk-autopilot`/`--tk-seconds`/`--tk-finish`/`--tk-drop-at`（使用这些调试参数前仍需玩家先手动登录/进房/准备；握手 `login {name}` 的 `name` 仅作连接标识，固定 `"player"`）。
- **`tools/bot/main.cpp`**：新增 `--user <username>`、`--pass <password>`（缺省按 `--name` 派生：仅保留 `[A-Za-z0-9_]` 后加前缀 `tk_`、截断 16 字符、不足 3 回退 `tk_bot`；`pass = user + "_pass"`）；握手 `login` 后发 `auth_login`，若返回 `BAD_CREDENTIALS` 则 `auth_register`，成功后按原流程 `join_room`/`ready`；房间、ready、race_start 等其余逻辑不变。收到 `race_start.track` 后若 `--track` 指向的目录中存在 `<track>.json`（或传入路径同目录下 `<track>.json`）则改加载该图，否则回退现有 `--track`。`loadtest.cpp` 不在本阶段适配范围（保持已知缺口）。
- **`tools/smoke/*.py` 公共登录助手**（可放 `tools/smoke/smoke_auth.py`）：`auth_login_or_register(sock, user, password)`；默认每个脚本每次运行自动生成唯一合法用户名 `s6_<时间戳后 6 位>_<pid 后 3 位>_<n>`（≤16 字符，仅 `[a-z0-9_]`，`n` 为该次运行内账号序号 0..9；脚本名只进日志不写用户名）与固定密码 `tickkart_test_pass`（`TICKKART_TEST_USER` / `TICKKART_TEST_PASS` 环境变量存在时复用指定账号：先登录，失败再注册）。
- 需适配的既有脚本：`tcp_login.py`（保留仅测 `login→session` 握手，另新增 `auth_flow.py` 测注册/登录/错误码/设置/退出）、`room_flow.py`（两个账号登录后进房；`set_animal` 兼容断言保留）、`udp_move.py`、`dod_s1.py`、`dod_s2.py`、`dod_s3.py`、`dod_s5.py`（探针客户端改用账号登录并通过归属校验）。各脚本其余断言与输出标记不变（`dod_s5.py` 输出仍 `DOD_S5_OK ...`）。
- 新增 `tools/smoke/dod_s6.py`（端到端验收脚本，清单见 §6.3）。

---

## 3. 客户端：两场景 + 三界面 + 统一皮肤

### 3.1 场景与生命周期

- **场景**：
  - `TickKart/Assets/Scenes/Menu.unity`（构建索引 0，启动场景）：Main Camera、Directional Light、`MenuRoot`（挂 `MenuController`）、`NetworkRunner` 节点（挂 `NetworkRunner` 与 `AudioService` 等常驻组件）。登录/大厅/房间/皮肤/设置/我的全部是此场景上的 IMGUI 页面（`MenuRoot` 用 3D 舞台做背景：低模展台 + 展示车模/当前动物缓慢旋转）。
  - `TickKart/Assets/Scenes/Race.unity`（构建索引 1）：Main Camera（tag `MainCamera`）、Directional Light、`RaceRoot`（挂 `RaceController`）。赛道、车辆、道具、粒子等 3D 对象由 `NetworkRunner.LoadRaceTrack` 在此场景内动态构建；`Hud`、`Minimap`、`ReplayPanel` 由 `NetworkRunner` 常驻（`DontDestroyOnLoad` 节点上 AddComponent，仅 Race 场景期间绘制），菜单界面不显示。
  - `SampleScene.unity`（含 `.meta`）删除；`ProjectSettings/EditorBuildSettings.asset` 场景列表改为仅 `Menu.unity`(0)、`Race.unity`(1)。
- **`NetworkRunner` 跨场景**：`Menu.unity` 的 `NetworkRunner` 在 `Awake` 中 `DontDestroyOnLoad`；切场景后保留 TCP/UDP/KCP 连接、登录/房间状态机、回放状态机、预测器、音频服务。
  - 重绑相机：`NetworkRunner` 监听 `SceneManager.sceneLoaded`，每次场景加载后重新 `_cam = Camera.main` 与 `_baseFov = _cam.fieldOfView`。
  - **3D 对象按场景生命周期**：`NetworkRunner.LoadRaceTrack(trackId)` 在进入 Race 场景（实时开赛/观战/回放）前调用：加载 `TrackCatalog` 对应赛道、构建 `TrackVisual`、`ItemVisual.Init`、重置 `_racers`/`_pilot`/预测器与相机参数；`UnloadRaceTrack()` 在离开 Race 场景时销毁所有生成的 3D 对象并清空引用。菜单页面不显示 HUD/小地图/回放面板。
  - 场景切换入口（唯一）：
    - `race_start` 到达（正常开赛/观战/重连观战）→ `LoadRaceTrack(msg.track)` → `SceneManager.LoadScene("Race")`。
    - 「我的」页点「播放 / 已下载 · 播放」→ 回放文件校验通过后 `LoadRaceTrack(replay.TrackId)` 并校验 hash → `SceneManager.LoadScene("Race")`（回放模式）。
    - 退出回放（ReplayPanel 退出按钮）→ 停止回放、`UnloadRaceTrack()` → `SceneManager.LoadScene("Menu")`，`MenuController.Page = MyRaces`。
    - 结算面板显示约 5 秒后**自动返回房间**：`UnloadRaceTrack()` → `SceneManager.LoadScene("Menu")` 且 `Page = Room`（约 5 秒与服务端 `Results` 停留 `RESULTS_DURATION_S=5` 后回 `Ready` 同步；本地 5 秒计时兜底，收到回 Ready 的 `room_state` 可提前触发）；面板上「返回房间」可立即回房，「返回大厅」→ 发 `leave_room` → `UnloadRaceTrack()` → `LoadScene("Menu")` 且 `Page = Lobby`。
    - `account_kicked` → 清空登录/房间/回放状态并停止自动重连 → 若不在 Menu 则 `LoadScene("Menu")` → `Page = Login` 并提示「账号已在其他地方登录」。
- **页面路由 `MenuController.Page`**：`Login`（未登录）、`Lobby`（已登录且未进房，默认）、`Room`（已登录且在房）、`Skin`、`Settings`、`MyRaces`（后三者为大厅子页，返回大厅即回 `Lobby`）。`room_state` 到达时自动同步：进房成功 → `Page = Room`；`leave_room` 后回 `Lobby`；断线重连恢复（`session.resumed` 且仍在房）→ `Page = Room`。
- **无自动模式**：客户端启动一律停在登录页，没有自动登录/自动进房/自动准备（`autoJoin`/`autoReady` 与对应 CLI/`client.json` 字段移除，§2.7）；保留服务器连接、弱网模拟、日志与比赛内调试参数。脚本化端到端验收用 Python/bot 测试客户端（仍自动注册登录），Unity 实机验收与演示由玩家手动操作 UI。

### 3.2 统一皮肤 `UiSkin`（`TickKart/Assets/Scripts/UI/UiSkin.cs`）

- IMGUI 统一皮肤与绘制工具，全部界面（登录、大厅、房间、皮肤、设置、我的、本地回放、状态提示、HUD、小地图、倒计时、完赛弹窗、结算面板、回放控制条/车辆列表）迁移到同一套视觉：
  - **逻辑分辨率**：1920×1080；`scale = min(Screen.width / 1920f, Screen.height / 1080f)`；每个 `OnGUI` 开头 `UiSkin.Begin()` 设置 `GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1f))`，结束 `UiSkin.End()` 还原。所有面板按逻辑坐标布局。
  - **色板与风格**（明亮低模卡通）：背景渐变（天空蓝→浅青或主题暖色，用程序生成的 1×1/渐变贴图）；面板底白色 0.92 不透明圆角卡片 + 深蓝文字 `#1F2A44`；主按钮橙黄 `#FFB300`（按下加深）；次按钮蓝 `#3D8BFD`；成功绿 `#38C172`；危险红 `#E5484D`；禁用灰 `#9AA5B8`；强调描边白/深蓝 2px。圆角/渐变/小图标用程序生成 `Texture2D`（缓存，不依赖外部 UI 图集）。
  - **字体**：沿用 `Font.CreateDynamicFontFromOSFont({"Microsoft YaHei","SimHei","Noto Sans CJK SC","Arial"}, 16)` 缓存；逻辑字号：页面标题 40、区块标题 28、正文 20、按钮 22（主按钮加粗）、小字/提示 16。
  - **通用 API**（静态方法，逻辑坐标 Rect 传参）：`Begin/End`、`Panel(rect)`、`Card(rect)`、`Label(rect, text, style)`、`Title/Heading/Body/Small`、`Button(rect, text, ButtonKind)`（`Primary/Secondary/Danger/Tab/TabActive`，返回是否点击）、`TextField(rect, text, maxLen)`、`PasswordField`、`Slider(rect, ref value, min, max)`、`Toggle(rect, ref value, text)`、`ProgressBar(rect, 0..1)`、`ScrollArea(rect, ref scroll, contentHeight, drawContent)`（封装 `BeginScrollView`）、`WrapLabel(rect, text)`（自动换行）。
  - **实现约束**：只替换绘制层，不改变各 Model 的数据结构与业务逻辑；`GUI.matrix` 缩放与 IMGUI 鼠标事件坐标自动一致；不使用 UGUI Canvas。

### 3.3 登录 / 注册页（`LoginPanel`）

- 入口：启动 `Menu.unity`；未登录时 `MenuController.Page = Login`。居中卡片（约 640×560 逻辑像素）：标题「TickKart」、Tab「登录 / 注册」（切换表单模式）、用户名输入框、密码输入框（掩码显示）、主按钮「登录」/「注册」、状态/错误提示行、底部小字「必须登录后才能游戏」。
- 客户端预校验：用户名 3–16 位字母/数字/下划线，密码 6–32 位；不满足时按钮禁用或点击提示中文原因（与 §2.2 同一规则）。
- 交互：点击登录 → 发 `auth_login {username,password}`；点击注册 → 发 `auth_register`。收到 `auth_ok` → 写入 `AccountModel`（`account_id/username/nickname/animal/keybinds/volume`）→ 初始化设置（云端非空覆盖本地缓存，空则保留本地缓存/默认）→ `Page = Lobby`。
- 错误码中文提示（`error.code` → 文本）：`BAD_CREDENTIALS`→「用户名或密码错误」；`USERNAME_TAKEN`→「用户名已被注册」；`BAD_USERNAME`→「用户名需为 3–16 位字母、数字或下划线」；`BAD_PASSWORD`→「密码需为 6–32 个字符」；`IN_ROOM`→「请先退出房间」；`SERVER_BUSY`→「服务器繁忙，请稍后重试」；连接中/重连中/断线状态在提示行显示。
- 断线重连：已登录后网络断开自动按 S1 现有逻辑重连（token resume）；重连成功 `session.resumed=true` 时保持当前登录与房间状态；重连宽限过期导致新会话无账号 → 回登录页并提示「连接已过期，请重新登录」。
- 不提供游客按钮；不保存密码（输入框内容不落盘、不进日志）。

### 3.4 大厅（`LobbyMenuPanel`）

- 布局：顶部栏（左：标题；右：账号信息：动物小图标 + 昵称 + `@username` + 「退出登录」小按钮）；中央主卡片：房间 key 输入框（默认 `k1`，最大 16 字符）+ 两枚主按钮「创建房间」「加入房间」+ 提示行（错误/状态/被踢原因）；导航按钮「我的」「设置」「皮肤」；背景为 3D 舞台。
- 行为：
  - 「创建房间」：key 为空时按 `k1` 发送，非空按输入值发送 `join_room {key}`（服务端同 key 即同房，若已存在则直接加入）；成功（`room_joined`/`room_state`）→ `Page = Room`。
  - 「加入房间」：key 为空提示「请输入房间 key」，非空发送 `join_room {key}`；成功 → `Room`。
  - 「我的」→ `Page = MyRaces`；「设置」→ `Page = Settings`；「皮肤」→ `Page = Skin`。
  - 「退出登录」：发送 `logout`，收到 `logged_out` → 清空账号/房间/设置状态 → `Page = Login`。
  - 错误码提示：`ROOM_FULL`→「房间已满（最多 4 人）」、`IN_RACE`→「该房间正在比赛中」、`NOT_LOGGED_IN`→「请先登录」。
- 连接状态：TCP 连接中/重连中/离线状态行；未连接时登录/加入按钮禁用。

### 3.5 房间（`RoomPanel`）

- 数据源：`room_state` / `room_joined`（`members`、`state`、`track`、`tracks`、`room_key`）。模型 `RoomModel`：固定 4 个槽位（按成员数组顺序填充 0..n-1，剩余槽位为空位）。
- 布局：
  - 顶部：房间 key（大号）、状态文案（`Ready`→「等待准备」、`Countdown`→「倒计时中」、`Racing/Finished/Results`→「比赛中」）、左侧「退出房间」按钮。
  - 中央：**四个玩家框**（2×2 或一排 4 张卡片）：有人的框显示动物模型/头像 + 昵称 + 准备状态徽章（已准备=绿、未准备=灰、离线=红「离线」、本机=描边 + 「(我)」）；空位显示「等待加入…」；配色按槽位 `slot % 4`。房间内动物来自 `room_state.members[].animal`（由账号资料带入）。
  - 选图区：列出 `tracks` 中每张图（名称优先读客户端 `TrackCatalog` 的 `name`，读不到回退 id；主题色小图标），当前 `track` 高亮；`state` 为 `Ready/Countdown` 时可点击 → 发 `set_track {track}`；`Racing/Finished/Results` 时禁用；收到 `room_state` 后以服务端 `track` 为准。
  - 右下角：主按钮「准备」/「取消准备」（`LocalReady` 切换：发 `ready` / `ready {value:false}`；`state` 为 `Ready/Countdown` 且在线时可用；`Racing/Finished/Results` 禁用）。所有玩家都需自己点击「准备」，没有自动准备。
  - 倒计时：`room_state.state == "Countdown"` 或收到 `countdown {seconds:3}` 时中央覆盖显示 3-2-1 大数字（本地每秒递减，收到 `countdown` 重置为 3）；收到 `race_start` → 切 `Race`；若 `room_state` 回 `Ready`（取消倒计时）则隐藏倒计时。
  - 赛后返回：从结算面板自动返回房间时服务端已回 `Ready` 且全员 `ready=false`（`room_state`），玩家需要各自重新点「准备」，全员准备后服务端重新广播 `countdown{seconds:3}`，房间再次显示 3-2-1 后进入下一局。
  - 「退出房间」：发 `leave_room` → 清空房间模型 → `Page = Lobby`（空房由服务端自动回收）。
- 房间中不提供切换动物入口（皮肤在大厅「皮肤」页设置）；`set_animal` 协议保留兼容。

### 3.6 皮肤页（`SkinPanel`）

- 入口：大厅「皮肤」→ `Page = Skin`，左上「返回大厅」。
- 内容：标题「选择你的角色」；横向四张卡片：**Fika / Mimi / Mochi / Pudding**（`fika/mimi/mochi/pudding`）。每张卡片：动物模型预览（用已导入 `Resources/Characters/<Animal>_Red.prefab` 在卡片内小 3D 舞台/`RenderTexture` 渲染，模型慢速旋转；若运行时渲染成本高可用编辑期生成的贴图，但必须能清楚看到四个动物）+ 名称 + 选中描边/「当前使用」角标。
- 点击卡片选中（本地高亮）；点击主按钮「使用」→ 发送 `profile_set {animal}`；收到 `profile_ok {nickname, animal}` → 更新 `AccountModel.Animal`，显示「已保存」并返回大厅。失败 `BAD_ANIMAL/IN_ROOM/SERVER_BUSY` 用提示行显示。
- 初始选中 = `AccountModel.Animal`。不改 `tk_accounts` 以外的任何归属信息。

### 3.7 我的（`MyRacesPanel`）

- 入口：大厅「我的」→ `Page = MyRaces`，左上「返回大厅」。顶部两个 Tab：「我的对局」（默认）与「本地回放」；右上「刷新」按钮（重新发 `my_races` 并扫描本地目录）。
- **我的对局 Tab**：
  - 数据源：`my_races` 响应（§2.6）；模型 `MyRaceRow`：`RaceId, RoomKey, TrackId, ReplayId, Reason, StartedAt, EndedAt, DurationMs, MyRank, MyLaps, MyTimeMs, MyFinished, MyAbandoned, Players[]`；下载状态 `ReplayRowState`（`None/Downloading/Downloaded/Failed`）+ 进度。
  - 行展示（按服务端顺序，最近在前，最多 50 行，可滚动）：`时间（本地时间 yyyy-MM-dd HH:mm）`、`赛道名`、`结果`（`my_finished` → 「第 N 名」；未完赛且未弃赛 → 「未完赛」；`my_abandoned` → 「弃赛」）、`用时`（完赛显示 `mm:ss.mmm`；未完赛/弃赛显示「—」）、玩家摘要（`A、B、C…`，自己名字前加 `★`）。
  - 行右侧按钮（三态）：
    - `ReplayId` 为空 → 灰显「无回放」（不可点）；
    - 本地 `runtime-data/replays/<ReplayId>.tkr` 已存在 → 「已下载 · 播放」（点击进入回放，切 `Race` 场景）；
    - 否则 → 「下载」/下载中「下载中 x%」/失败「重试」（失败行显示红色「失败」）；下载逻辑复用 S5：发 `replay_download {id}`，按 `id/seq/total` 拼块 base64 解码，收齐校验 `ReplayFile.Parse` 后写 `.tmp` 再改名；`REPLAY_FORBIDDEN` 在行上标「无权限」并记日志，不污染其他流程。
  - 点击行（非按钮区域）展开/收起该行详情：玩家结果表（名次、昵称、动物、圈数、用时、状态：完赛/未完赛/弃赛；本机行高亮）。
- **本地回放 Tab**：
  - 扫描客户端本地回放目录（沿用 S5 的 `runtime-data/replays/` 解析逻辑）`*.tkr`，按时间倒序：时间、赛道、玩家、时长、大小；每行「播放」（校验合法后进入回放）与「删除」（点击后按钮变「确认删除」，3 秒内再点才 `File.Delete`，超时自动还原）；损坏/赛道 hash 不匹配的文件标红提示不可播放、可删除。包含 S5 时代下载的旧回放（无归属）。
  - 回放入口从旧大厅移除：`LobbyPanel`/`ReplayDialog` 退役（§3.12）；`ReplayPanel`（控制条+车辆列表）与 `ReplayCameraController` 保留并在 `Race` 场景播放时使用，鼠标/光标/完赛车规则完全沿用 S5 最新行为。
  - 退出回放（ReplayPanel 的退出按钮）→ 回 `Menu.unity` 的 `MyRaces` 页（不再回大厅/不再自动进房；S5 的 `_autoJoinBeforeReplay`/`_wantRoom` 自动进房机制整体移除）。

### 3.8 设置页（`SettingsPanel`）与输入/音量

- 入口：大厅「设置」→ `Page = Settings`，左上「返回大厅」；分「按键」「音量」两块。
- **按键**（`KeyBindings`，`TickKart/Assets/Scripts/UI/KeyBindings.cs`）：
  - 6 个动作行：油门 / 刹车 / 左转 / 右转 / 漂移 / 使用道具；每行两枚按键按钮：「主键」「副键」（显示当前 `Key` 名称，空副键显示「未绑定」）。
  - 点击某按钮进入捕获态（文案「请按新按键…（Esc 取消，Backspace 清空副键）」）：下一帧监听 `Keyboard.current` 按下的任意 `Key`；
    - Esc → 取消捕获，不改绑定；
    - Backspace/Delete 仅在副键捕获时 → 清空（`Key.None`）；主键不可清空；
    - 保留键（`Escape/Backquote/F1..F12/PrintScreen/Pause`）→ 拒绝并提示「该按键为系统保留键」；
    - 与任何动作的主/副键冲突（含同动作另一键）→ 拒绝并提示「该按键已被 <动作名> 使用」；
    - 合法 → 更新绑定、退出捕获态、立即 `settings_set` 保存并写本地缓存。
  - 「恢复默认」按钮：一键恢复 §2.4 默认主副键并保存。
  - 纯逻辑：`KeyBindingSet.CreateDefault()`、`TryAssign(action, slot, key, out error)`、`ResetDefaults()`、`ToJson()/FromJson(json, out usedFallback)` 可 EditMode 测试。
  - `LocalInput` 接入：`public KeyBindingSet Bindings = KeyBindingSet.CreateDefault();`；`Poll()` 中每个动作取「主键或副键按下」（`kb[Key]` 索引器，`Key.None` 跳过）：油门→throttle=1、刹车→brake=1、左转→steer-=1、右转→steer+=1、漂移→buttons bit0、道具→buttons bit1；量化公式/`Autopilot`/`SetDrive`/`Reset` 不变。提供可测纯函数 `LocalInput.Sample(Func<Key,bool> isPressed, KeyBindingSet b, out sbyte steer, out byte throttle, out byte brake, out byte buttons)` 供测试。
  - 生效时机：按键每个采样帧读取当前 `Bindings`（改键后下一帧生效）；改键只在 `Menu` 设置页进行。
- **音量 / 静音**（`AudioService`，`TickKart/Assets/Scripts/UI/AudioService.cs`）：
  - 两个滑块（0–100）：「主音量」「音效音量」+ 复选「静音」；改动即时应用并 `settings_set`（滑块松手或值变化防抖 0.5s 保存，静音切换立即保存）。
  - 应用：`AudioListener.volume = muted ? 0f : master / 100f`；播放音效时 `AudioSource.PlayOneShot(clip, baseVolume * (sfx / 100f))`。
  - `AudioService` 跨场景常驻（挂 `NetworkRunner` 同节点），提供 `Play(Sfx id)`、`ApplyVolume(master, sfx, muted)`。
- **持久化与云同步**：
  - 本地缓存文件 `<runtime-data>/settings-<username>.json`（找不到 `runtime-data` 时回退 `Application.persistentDataPath/settings-<username>.json`），内容 `{"keybinds":"<json>","volume":"<json>"}`（无凭据）；未登录/离线时设置页仍可打开（只改本地缓存并提示「未同步到账号」）。
  - 登录成功收到 `auth_ok`：云端 `keybinds` 非空则解析并覆盖本地绑定（无效 JSON 回退默认并记录日志）；`volume` 同理；立即应用到 `LocalInput`/`AudioService`。`settings_set` 成功收到 `settings_ok` 后写本地缓存。
  - 「改键后重启仍生效」：重启进登录页 → 登录成功拉云端（或离线用本地缓存）→ 应用生效。

### 3.9 游戏界面（`Race.unity` / `RaceController`）

- 进入后在 `Race` 场景内：
  - 实时比赛/观战：`Hud`（左上圈数/名次、右上剩余时间、倒计时 3-2-1/GO、右下速度表、中下道具槽 3D 预览、集气条、完赛弹窗、结算面板）与 `Minimap`（右上剩余时间下方）、`ItemVisual`、`TrackVisual`、`KartView` 全部沿用 S2–S5 行为，仅绘制迁移到 `UiSkin`（§3.2）。
  - 结算面板（`RaceEndView` 出现且 `results_show` 后）：表格显示名次/昵称/圈数/用时/状态；显示「x 秒后自动返回房间」倒计时（5 秒，对齐服务端 `Results` 5s 结束回 `Ready`；本地计时兜底，收到回 Ready 的 `room_state` 可提前触发），倒计时结束自动按「返回房间」切场景（§3.1）；底部保留「返回房间」（主按钮，点击立即回房）与「返回大厅」（次按钮，发 `leave_room` 回大厅）。回房间后 `ready` 清零，需各自重新点「准备」，全员准备后重新 3s 倒计时开下一局（§3.5）。`race_end.replay_id` 有值时结算面板可附小字「回放已保存，可在「我的」中查看」（可选）。
  - 回放播放：同一场景，`ReplayPlayback/ReplayCameraController/ReplayPanel` 按 S5 逻辑运行（赛道、车辆、道具由回放帧驱动；实时网络逻辑跳过，仅保留 TCP 心跳）；退出回放按 §3.7 回 `Menu` 的「我的」。
  - 光标规则沿用 S5 最新：实时比赛开赛后锁中心+隐藏（`·` 切换；完赛弹窗自动显示；结算面板显示鼠标）；回放跟车鼠标可见、自由视角锁中心+隐藏+中心准星、`·` 临时呼出鼠标；菜单界面（Menu 场景所有页面）鼠标始终可见、不锁定。
  - 声音与粒子（§5.3）在实时比赛与回放中按事件/状态触发（实时必须；回放可选）。
- `Hud` 的结算面板按钮回调由 `NetworkRunner`/`RaceController` 注入（`OnBackToRoom`/`OnBackToLobby`），5 秒自动返回计时由 `RaceController` 维护（到点走同一返回房间流程），不直接操作场景。

### 3.10 菜单模型、网络层与资源加载

- `TickKart/Assets/Scripts/Game/MenuModels.cs`（新）：`AccountModel`（`LoggedIn, AccountId, Username, Nickname, Animal, Keybinds, Volume`）、`RoomModel`（`RoomKey, State, Track, Tracks[], Members[4 槽位，空位为 null], LocalReady, CanSelectTrack, CountdownSeconds`）、`MyRaceRow` / `MyRacePlayer` / `MyRacesModel`（`Rows, LocalReplays, Loading, Error, Tab, ExpandedRaceId, SelectedTrackId…`）、`SettingsModel`（`Bindings, Master, Sfx, Muted, CapturingAction/Slot, StatusText`）、`MenuPage` 枚举。
- `NetworkRunner.cs` 改造（不改变网络核心/预测/回放状态机）：
  - 移除 `LobbyPanel`/`LobbyModel`/`ReplayDialog`/`ReplayDialogModel` 及 `_lobby`、`_replayDialog` 引用与旧大厅交互逻辑；移除 `autoJoin`/`autoReady` 自动进房/自动准备逻辑及对应 `--tk-auto/--tk-ready/--tk-room/--tk-name` 参数与 `client.json` 账号/房间字段（§2.7）；保留连接/弱网/日志/比赛内调试参数。
  - 新增发送：`auth_register`/`auth_login`（`SendAuth`）、`logout`、`profile_set`、`settings_get`/`settings_set`、`my_races`、`set_track`；新增接收处理：`auth_ok`、`logged_out`、`profile_ok`、`settings_ok`、`my_races`、`account_kicked`；`room_state`/`room_joined` 解析 `track`/`tracks`；`error` 新错误码路由到对应面板提示，不污染进房/回放流程。
  - 新增公开方法供 `MenuController`/`RaceController`：`SendAuth`、`Logout`、`SaveProfile`、`SaveSettings`、`RequestMyRaces`、`RequestSetTrack`、`RequestDownloadReplay(id)`（复用 S5 下载状态）、`TryStartReplay(id, path)`、`ExitReplay`、`BackToRoom`、`BackToLobby`、`OnRaceSceneLoaded()`/`OnMenuSceneLoaded()`；各 Model 共享引用。
- 新增 `TrackCatalog.cs`（`TickKart/Assets/Scripts/Game/TrackCatalog.cs`）：`FindPath(id)`（沿用 6 层向上 `shared/tracks/<id>.json` + 当前目录 + `AppContext.BaseDirectory/shared/tracks/<id>.json`）、`TryLoad(id, out TrackData, out error)`、缓存；`TrackData` 增加读取 `visual.theme`（`Theme` 字段；JSON 缺省时按 id 映射 `track01→meadow`、`track02→canyon`、`track03→speedway`）；`BuildBlob()` 与解析/校验逻辑不变。

### 3.11 客户端本地文件

- 回放目录：沿用 S5（`runtime-data/replays/<id>.tkr`）。
- 设置缓存：`runtime-data/settings-<username>.json`（§3.8）。
- 配置：`runtime-data/client.json` 只保留连接与调试参数（`tcp_host`/`tcp_port`/`udp_host`/`log_path`/`delay_ms`/`loss_pct`/`finish_action` 等，不入库），不含账号密码；旧字段 `username`/`password`/`name`/`room_key`/`auto_join`/`auto_ready` 忽略。
- 其他本地文件不含密码明文或凭据。

### 3.12 退役清单

- 删除：`TickKart/Assets/Scripts/Game/LobbyPanel.cs`（+ `.meta`）、`TickKart/Assets/Scripts/Replay/ReplayDialog.cs`（+ `.meta`）、`TickKart/Assets/Scenes/SampleScene.unity`（+ `.meta`）。
- `UiModels.cs` 中删除 `LobbyModel`、`ReplayDialogMode`、`ReplayServerRow`、`ReplayLocalRow`、`ReplayDialogModel`；保留 `ReplayCarRow`（含 `Finished`）、`ReplayPanelModel`、`HudModel`、`MinimapModel`、`ResultRow`、`RaceEndView`（`MemberRow` 可用于 `RoomModel`）。
- `Replay/ReplayPanel.cs`、`Replay/ReplayCameraController.cs`、`Replay/ReplayPlayback.cs`、`Replay/ReplayFile.cs` 保留（仅 `ReplayPanel` 绘制迁移 `UiSkin`）。

---

## 4. 多赛道（S6-7）

### 4.1 赛道规格与主题

| 项 | track01（不变） | track02（新增，U 型弯技巧图） | track03（新增，长直道速度图） |
|---|---|---|---|
| id / 名称 | `track01` / `TickKart Drift Loop` | `track02` / `TickKart Canyon U` | `track03` / `TickKart Speedway` |
| 长度 | 约 1603.5m（现文件） | 1200–1500m（目标约 1350m） | 1600–1900m（目标约 1750m） |
| 路宽 | 14m | 12–14m（目标 13m） | 14–16m（目标 15m） |
| 检查点 | 8（均分） | 8（均分） | 8（均分） |
| 发车位 | 4（单排等距 = road_width/4） | 4（同规则） | 4（同规则） |
| 道具箱 | 16（4 组 × 4 并排） | 16（4 组 × 4 并排，组 s 约 100/450/950/1350 附近，相邻箱距/离中心线/离 spawn 约束同 schema） | 16（4 组 × 4 并排，组 s 约 150/650/1150/1550 附近） |
| 线形要求 | 现状 38 段环道 | 至少 2 个标准 180° U 型弯 + 1 组连续 S 弯；最小转弯半径 ≥ 12m；含一段 ≥ 150m 直道助跑 | 至少 1 段 ≥ 300m 连续长直道 + 1–2 个高速大弯（半径 ≥ 30m）+ 2 个发卡/直角弯 |
| `visual` | 保持 `{}`（文件字节不变） | `{"theme":"canyon"}` | `{"theme":"speedway"}` |
| 主题配色 | 草地绿/沥青灰/黄黑路肩（现有基因提亮） | 暖沙色地面/赤陶红岩护栏/晴空 | 蓝绿竞速场/蓝白护栏/看台 |

- 全部赛道 JSON 满足 schema v2：`version=2`、`checkpoint_count=8`、0.5m 等弧长重采样（相邻点距 0.45–0.55m 且 `|dist - ds| < 0.002`）、首末闭合误差 <0.1m、`points` 数量 = `round(length / 0.5)`、4 spawn 同一 `s` 且 >0、`item_boxes` 1..16 连续 id 且满足间距 ≥1.5m / 距中心线 ≤ road_width/2−1.0 / 距任一 spawn >3.0m。
- **`track01.json` 字节不变**：任何 S6 工具/导出不得改写 `shared/tracks/track01.json`（验收时 `git diff --stat shared/tracks/track01.json` 为空，且旧回放赛道 hash 仍匹配）。

### 4.2 导出与校验工具

- `TickKart/Assets/Scripts/TrackAuthoring/Editor/TrackExporter.cs`：把现有段序列生成能力参数化为预设；新增菜单项 `TickKart/Export Track02`、`TickKart/Export Track03`（保留 `TickKart/Export Track01` 但验收流程不运行它，避免改写 track01）；导出时自动生成 `checkpoints`（按长度 8 等分）、`spawns`（`s=3` 附近单排横向 `road_width/4` 等距）、`item_boxes`（每组按中心线法向横向并排 4 箱：偏移 −3·d、−d、+d、+3·d，d = road_width/4；`s` 取组中心弧长）、`visual.theme`，写文件到 `shared/tracks/<id>.json`；控制台打印 `EXPORT_OK id=... length=... points=...`。
- `tools/smoke/check_track.py` 泛化：接受任意路径参数；校验 `doc["id"]` 与文件名（去 `.json`）一致且匹配 `^track[0-9]+$`，去掉 `id == "track01"` 硬编码；其余校验规则不变；输出 `TRACK_OK id=<id> points=... length=... closure=... item_boxes=...`。三张图逐一运行通过。

### 4.3 服务端/客户端接入

- 服务端：`rules/track.lua` 支持任意 id（§2.5）；`build.sh` 打包全部 `shared/tracks/*.json`；`room.lua` 房间选图 `set_track` 与 `race_start.track`（§2.5）；回放 meta 的 `track_id` 用本局冻结的 `race_track`。
- 客户端：`TrackCatalog.TryLoad(id)`；`race_start.track` 到达后加载该图（失败时回退 `track01` 并日志 `[TK] track load failed id=.. fallback=track01`）；回放播放用 `ReplayFile.TrackId` 加载并校验 `TrackHash`（不匹配/找不到拒绝播放并提示，沿用 S5）。
- 房间选图区展示 `tracks` 列表（名称/主题色优先读 `TrackCatalog` 本地 JSON 的 `name`，读不到显示 id）。
- 桌面/构建打包：`runtime-data/build/shared/tracks/` 与桌面 `TickKart-win64/shared/tracks/` 同步三张图（`AppContext.BaseDirectory/shared/tracks/<id>.json` 可被找到）。
- bot：`--track` 与 `race_start.track` 自适应（§2.7）；smoke：`dod_s2/s3/s5` 支持环境变量 `TRACK_ID`（默认 `track01`）与按 track 的路径查找；`dod_s6.py` 默认在 `track02` 上验证选图/开赛/回放。

---

## 5. 美术 / 场景 / 粒子 / 音效 / 相机（S6-1 / S6-2 / S6-3 / S6-5）

### 5.1 Blender 低模资产（S6-1 剩余，Blender MCP 活会话逐件 + `look` 图 + 用户验收）

- 流程约束：每件资产在 Blender 活会话中建模/导出 FBX/GLB 到 `TickKart/Assets/Art/...`（同时生成 Unity 可加载的 `Resources` prefab 或材质），调用 `look` 生成检查图交用户验收；每次 Blender MCP 调用带用户原话 user_prompt；用户验收后才继续下一件/提交；单件 ≤1h 预算。
- 资产清单（新增/升级；已交付的 BlueFlash 车模 4 色与角色 Fika/Mimi/Mochi/Pudding × 4 色不重做）：
  1. 护栏模块（`Guardrail`，直线段 4m；弯道由沿样条逐段摆放拼接；明亮低模，纯视觉无 Collider）
  2. 路肩/路缘模块（`Curb`，红白相间 2m 段）
  3. 起终点门（`StartGate`，低模拱门 + 格子旗横幅）
  4. 检查点旗/拱标（`CheckpointFlag` / 小拱门，8 检查点位置摆放）
  5. 树/灌木（2–3 个变体，低模卡通球/锥组合）
  6. 看台（可选，时间允许时做 1 件；不做不阻塞 DoD）
  7. 道具正式低模（替换 S3 占位 prefab，名称与挂点约定保持不变）：`ItemBox`（六面 X 彩色箱）、`Banana`（`BananaPeel.prefab` 视觉升级）、`Missile`（`Missile.prefab` 视觉升级）
- 资源目录约定：`TickKart/Assets/Art/Props/`、`TickKart/Assets/Art/Track/`（新增）、`TickKart/Assets/Resources/Props/*.prefab` 保留原文件名（`ItemBox/BananaPeel/Missile/BoostItem`）供 `ItemVisual` 加载；新增场景装饰 prefab 放 `TickKart/Assets/Resources/Track/`。

### 5.2 `TrackVisual` 场景升级与主题

- `TrackVisual.Build(TrackData track, Transform parent = null)` 扩展为按 `track.Theme`（§3.10）生成：
  - 地面：明亮纯色/轻微渐变的大地面（按主题配色）；路面：宽度 = `track.RoadWidth` 的带状网格（主题沥青/沙石/竞速道色），沿中心线 0.5m 点带；路肩：左右两侧红白相间（或主题色）模块带（宽约 0.6m）；护栏：沿左右边界（`road_width/2 + 1.0m` 外侧）按固定间距摆放护栏模块（直段用模块实例合并/实例化，弯段切向对齐），位置与逻辑边界一致（贴护栏能滑）；起终点门放 `s=0` 两侧跨路；检查点旗/拱放 8 个检查点 `s` 处两侧；装饰（树/看台/广告牌可选）沿赛道外侧随机但固定种子摆放，避开路面（距中心线 > road_width/2 + 3m）。所有纯视觉，无物理碰撞（物理仍由服务端 sim + 客户端预测处理）。
  - 三主题：`meadow`（track01：亮绿草地、深灰沥青、黄黑路肩、彩色树）、`canyon`（track02：暖沙地面、沙黄路面、赤陶护栏、红岩柱装饰）、`speedway`（track03：蓝绿场地、深蓝灰赛道、蓝白路肩、看台/广告牌）。色彩明度高、饱和适中，符合明亮低模卡通。
- `Race.unity` 场景光照/天空：方向光（暖白）+ 环境光提亮 + 渐变天空（程序生成天空盒或相机 clear color 按主题）；URP 设置沿用工程现有管线。
- `Menu.unity` 舞台：低模圆形展台 + 当前动物角色/卡丁车缓慢旋转（用 `Resources` 既有模型），背景色随主题；`MenuController` 负责旋转动画。
- 验收：三张图各进入比赛/回放截图检查路面与边界一致、主题可区分、无明显穿帮。

### 5.3 粒子与基础音效

- **粒子**（Unity `ParticleSystem`，代码配置，卡通高饱和色，简单对象池，挂载到 `NetworkRunner` 管理的根节点并在 `UnloadRaceTrack` 清理）：
  1. Boost 尾焰：车辆 `DriftState == 2` 时车尾两侧喷焰粒子（本机与对手、回放均可，颜色按槽位）。
  2. 漂移火花/轮胎烟：`DriftState == 1` 时车尾/后轮位置短促粒子。
  3. 导弹尾烟：飞行中导弹位置持续散出小烟团（快照 missiles 驱动，`ItemVisual` 更新时生成）。
  4. 命中爆炸/星星：`hit` 事件或受击状态进入时在目标位置爆一簇星星/火花。
  5. 拾取闪光：`item_get` 事件或道具箱被拾取时箱位置闪光。
  6. 完赛彩带（可选）。
- **音效**（基础，`TickKart/Assets/Resources/Audio/*.wav`，优先 Unity MCP `generate_audio` 生成，或脚本合成短波形；单条 ≤2s，单声道 44.1kHz/22.05kHz；生成后用户试听验收；禁止版权不明素材）：
  - `countdown_tick`（倒计时 3-2-1 嘀）、`countdown_go`（GO 高音）、`item_get`（拾取）、`use_boost`、`use_missile`、`use_banana`、`hit_self`（本机被命中）、`missile_warning`（本机被锁定预警）、`lap`（过圈）、`finish`（完赛）、`boost`（Boost 释放/漂移蓄满），可选 `ui_click`。
  - 触发：`NetworkRunner` 在对应事件/状态转换处调用 `AudioService.Play(Sfx)`（每类有冷却/去重，避免每帧重复播放：拾取/使用/命中按事件各一次；过圈/完赛按事件；倒计时按秒；预警按锁定时一次；Boost 释放按上升沿）。回放播放时按回放事件游标触发可选（实时比赛必须触发）。
  - 音量应用与设置页联动（§3.8）：`AudioListener.volume` 与单次 `PlayOneShot` 音量比例；静音全静。

### 5.4 相机手感

- 在 S2–S5 既有跟车相机（漂移/Boost FOV 平滑、距离/位置平滑、旋转 Slerp、回放跟车复用）基础上追加：
  - **随速 FOV**：正常行驶时按当前速度比例（`speed / MAX_SPEED`，0..1）在基础 FOV 上小幅提升（最高 +3°，指数平滑）；与既有漂移/Boost FOV 叠加取较大值；回放跟车保持 S5 现状。
  - **轻微抖动**：Boost/高速（速度比例 >0.85）时相机位置/旋转小幅噪声抖动（幅度约 0.02–0.05m / 0.2°，频率 10–20Hz，按速度平滑）；本机受击瞬间（`HitFlash` 进入 / `IncomingMissile` 锁定进入）短促震动 0.15s 衰减；观战/回放不加受击震动。
  - 纯函数（`CameraFeel`：`FovTarget(speedRatio, drifting, boosting, baseFov)`、`ShakeAmplitude(speedRatio, boosting, hitAge, warningAge, dt)` 等）放 `HudMath` 或新 `CameraFeel.cs`，EditMode 测试覆盖；相机应用代码在 `NetworkRunner`（实时）中调用。

---

## 6. 测试、验收与演示物料

### 6.1 服务端测试

- `server/test/test_account_logic.lua`（无 DB）：PBKDF2-HMAC-SHA1 黄金向量（密码/盐/迭代 10000/期望 40 位 hex 写死在测试内，与 Python `hashlib.pbkdf2_hmac("sha1", ...)` 生成结果对照）；`validate_username/password/nickname/animal` 边界；`validate_keybinds`（合法、缺动作、主键空、主副重复、跨动作重复、非法 JSON、超长）与 `validate_volume`（越界、非整数、缺字段）；hex/常量时间比较；SQL 转义样例（单引号/反斜杠）。
- 现有 Lua 标准测试更新：`test_track.lua` 增加 `track02`/`track03` 加载与 `available_ids()` 断言；`test_room.lua`/`test_room_inputs.lua`/`test_room_items.lua` 等适配 `enter` 新签名（新增 `test_stub_account.lua` 捕获 `record_race` 并断言字段；新增 `set_track` 状态约束、`race_start.track`、`room_state.track/tracks`、超时/全员完赛落库数据断言）；`test_replay.lua` 增加 `meta(id)`。
- 标准测试列表在 README 中更新（原 8 个 + 新增的 `test_account_logic`；room 相关测试继续用 stub account）。

### 6.2 客户端 EditMode 测试

- 既有 157 例全部保持通过（涉及 `LocalInputTests`、`TrackDataTests` 等按新 API 更新）。
- 新增：`KeyBindingsTests`（默认表、TryAssign 冲突/保留键/清空副键、JSON 往返与非法回退、恢复默认、`LocalInput.Sample` 主副任一按下/量化）；`TrackCatalogTests`（按 id 查路径/加载/`Theme` 字段/缺省映射、三图数据校验通过）；`MenuModelsTests`（房间 4 槽位填充与空位、MyRace 行三态按钮、错误码文案映射、`settings` 空串回退默认、`my_races` 空 `{}` 解析、`room_state.tracks` 为空兼容、结算面板自动返回倒计时（5s 到点/提前回 Ready））；`CameraFeelTests`（FOV 随速上限/漂移 Boost 叠加/震动幅度与衰减）；`UiSkin` 纯计算（缩放因子/逻辑坐标换算，如可测）。
- 回放相关旧测试（`ReplayCameraTests`/`ReplayFileTests`/`ReplayPlaybackTests`）保持通过；回放面板 UI 迁移不影响纯逻辑测试。

### 6.3 端到端 smoke（WSL，连本地/公网服务端）

- `auth_flow.py`（新）：握手 `login→session`；注册（含 `USERNAME_TAKEN`、`BAD_USERNAME`、`BAD_PASSWORD`）；登录（`BAD_CREDENTIALS`）；未登录 `join_room` → `NOT_LOGGED_IN`；`profile_set`（昵称/动物）→ `profile_ok`；`settings_set` 合法/非法（`BAD_SETTINGS`）→ `settings_get` 读回；`logout` → `logged_out` 后再 `join_room` → `NOT_LOGGED_IN`。
- `dod_s6.py`（新，端到端全链路，输出末行 `DOD_S6_OK ...`，失败 `DOD_S6_FAIL ...`）：
  1. 注册 A、B 两账号并各自登录；再注册 C（不参赛）。
  2. A `profile_set {animal:"mimi", nickname:"..."}` → `profile_ok`；A、B `join_room` 同 key（A 不传 animal → 成员表 A 动物为 `mimi`）；`room_state`/`room_joined` 含 `track` 与 `tracks`（至少含 `track01/track02/track03`）。
  3. A 发 `set_track {track:"track02"}` → 双方收到 `room_state.track=="track02"`；B 发 `set_track {track:"nope"}` → `error TRACK_NOT_FOUND`。
  4. A、B ready → `countdown{seconds:3}` → `race_start.track=="track02"`；开赛后发 `set_track` → `error BAD_STATE`；双方用 autopilot/bot 跑完 2 圈 → `race_end` 带 `replay_id`。
  5. `my_races`：A 的最新一局含 `track_id=="track02"`、`my_rank`、`replay_id`、`players` 含 A 与 B（昵称/名次/`is_me` 正确，且 players 中不含 `account_id` 字段）；B 同样可见；C 的 `items` 为空。
  6. A `replay_list` 包含该 `replay_id`；C `replay_list` 不包含；A `replay_download` 成功（沿用 `dod_s5` 的 `.tkr` 校验：头 `track_id=="track02"`、赛道 hash 与 track02 blob 一致、分块完整）；C 下载该 id → `error REPLAY_FORBIDDEN`；随机不存在 id → `REPLAY_NOT_FOUND`。
  7. 顶号：A 用第二连接 `auth_login` 同账号 → 旧连接收到 `account_kicked {reason:"login_elsewhere"}` 并被关闭；新连接正常发 `my_races` 成功。
  8. 结束：`logout` → `logged_out`。
- 回归：`check_track.py` 三图全部 `TRACK_OK`；更新后的 `room_flow.py`、`dod_s1.py`、`dod_s2.py`、`dod_s3.py`、`dod_s5.py` 在本地服务端（已配 MySQL）通过；`tools/bot` 注册/登录 + 指定 `track02` 跑通一整局。
- 数据清理：`dod_s6.py` 生成的测试账号/对局留在测试库并在输出注明（不影响公网演示账号；公网跑 dod 前确认可接受测试数据）。

### 6.4 Unity 实机验收（用户执行，验收报告逐项回填）

1. 启动进登录页：注册新账号 → 进大厅；错密码/重名提示正确；杀掉进程重开需重新登录。
2. 大厅：创建房间、加入房间（第二个客户端同 key 进入）；「皮肤」选四个动物之一保存，进房后四框显示新动物；「退出登录」回登录页。
3. 房间：四个玩家框显示动物/昵称/准备状态，空位显示等待加入；右下「准备/取消准备」与 3-2-1 倒计时；倒计时中取消准备回 Ready；切换 track02/track03 后开赛进入对应地图。
4. 游戏界面：HUD/小地图/道具槽/倒计时/结算面板为新皮肤；结算面板约 5 秒后自动回房间（倒计时内点「返回大厅」可提前退）；回到房间 ready 清零，各自重新点「准备」后重新 3s 倒计时开下一局；三张图各跑一局（含道具命中、过圈、完赛）。
5. 「我的」：列表按时间倒序且只含自己参与的对局（用 B 账号确认看不到 A 单独与 bot 的对局）；点击行展开详情；点「下载」→ 进度 →「已下载 · 播放」进入回放；回放跟车鼠标可见、自由视角隐藏+准星+`·`、已完赛车隐藏/灰显/自动切车不回归；退出回放回「我的」；「本地回放」播放/二次确认删除/旧回放可播。
6. 设置：改 6 动作主副键（冲突/保留键拒绝）、恢复默认、调音量/静音；重启并重新登录后键位与音量保持；比赛中按键按新绑定生效。
7. 粒子与音效：Boost 尾焰、漂移火花/烟、导弹尾烟、命中爆炸、拾取闪光可见；倒计时/拾取/使用/命中/过圈/完赛音效可听且受音量/静音控制。
8. 相机：高速/Boost 视野变化与轻微抖动、受击震动；回放相机不回归。
9. Windows 打包并同步桌面：`Menu.unity` 启动、三张图（`shared/tracks/` 同步）、新 `TrackVisual`/资产/音效齐全，`玩法说明.txt` 更新 S6 版（登录/三界面/皮肤/设置/我的/回放/多赛道）。

### 6.5 构建与产物

- gtest（simcore 71 例不变）；luaclib 若未改 C 代码无需重编；Windows `simcore.dll` 不变。
- Unity：`refresh_unity` 编译 0 error；EditMode 全绿；Windows64 打包（`manage_build`）；把 `shared/tracks/*.json` 复制到 `runtime-data/build/shared/tracks/`；同步桌面 `TickKart-win64`（保留 `玩法说明.txt`、`runtime-data/client.json`，同步 `shared/tracks/` 三图；`client.json` 仅服务器地址等连接参数，无需账号字段）；`TickKart-win64.zip` 重打。
- 服务端：`bash server/deploy/build.sh`（三图 + `schema.sql` + `setup_mysql.sh`）→ `deploy.sh` 部署公网；远端 `setup_mysql.sh` 建库建表并生成 `/opt/tickkart/runtime-data/mysql.json`（chmod 600，日志不打印密码）；公网跑 `auth_flow.py` 与（如可行）`dod_s6.py`；验收记录全程脱敏。

### 6.6 演示物料（S6-6）

- **架构图**：`docs/architecture.md`（或并入 README 架构节）：Mermaid 图 + 说明，覆盖客户端模块（场景/UI/网络/预测/回放/音效）、TCP 控制面消息、UDP/KCP 数据面、skynet 服务（`tcp_gate/agent/account/room_mgr/room/replay/hotfix/udp_rt/kcp_rt`）、MySQL 表关系、simcore 双端共享、回放录制/下载链路、面试可讲要点（权威同步/预测校正/KCP/热重载/快照回放/账号归属）。
- **README.md** 更新：标题/简介更新到 S6；架构图；目录说明（新脚本/场景/测试）；端口协议增量（认证/设置/资料/我的/选图/顶号/错误码）；MySQL 初始化（`setup_mysql.sh`、`runtime-data/mysql.json`、表结构概览）；三赛道说明；快速开始（新增 `setup_mysql.sh`、`auth_flow.py`、`dod_s6.py`、多图 `check_track.py`）；截图/动图。
- **截图/动图**：`docs/media/` 下收录（登录、大厅、房间四框、皮肤页、设置页、我的列表含下载键、比赛 HUD 三主题、回放）；动图 GIF ≤5MB/个。
- **演示视频（Bilibili 投稿版）**：时长不框死，但不要太长（约 1–2 分钟、保持紧凑，避免拖沓），分镜写入 `docs/demo-storyboard.md`（登录→大厅→皮肤→房间选图/准备/倒计时→比赛片段含漂移/道具命中→结算→「我的」下载回放并播放；可按实际节奏增减镜头）；录素材（best-effort）：新增 `tools/demo/` 脚本提供分镜步骤卡与抓屏命令；客户端已无自动进房模式，登录/大厅/房间/皮肤/设置/我的/回放等 UI 操作需真实点击——执行时若环境具备桌面自动化（ComputerUse 或键鼠/窗口自动化脚本）则按分镜操作 UI 并用 `ffmpeg` 抓屏录制（bot 作陪跑；产物存 `runtime-data/demo/` 不入库），否则由用户按步骤卡手动录 UI 镜头（bot 与比赛片段仍可脚本陪跑）；最终成片由用户确认后放 `docs/media/tickkart-demo.mp4`（压缩到 ≤50MB、720p/1080p 30fps，画面不含敏感信息）。
- **验收报告**：`docs/superpowers/reports/2027-01-02-s6-acceptance.md`（沿用既有报告结构，脱敏）。

### 6.7 DoD（S6 完成定义）

1. 服务端：`account` 服务 + MySQL 四表 + `setup_mysql.sh`/`schema.sql` 幂等可用；注册/登录/资料/设置/战绩/回放归属/顶号/旧回放屏蔽全部按 §2 工作；`track02/track03` 可加载、可 `set_track`、随 `race_start.track` 下发；`build.sh` 打全三图与部署脚本。
2. 自动化：`test_account_logic.lua` 与更新后的 Lua 标准测试通过；gtest 保持 71/71；Unity EditMode 全绿（含新增测试）；`check_track.py` 三图通过；`auth_flow.py`、`dod_s6.py`、更新后的 `room_flow.py`/`dod_s1/s2/s3/s5` 与 bot 登录适配通过（本地+公网按既有分工）。
3. 客户端：两场景（`Menu`/`Race`）三界面（大厅/房间/游戏）独立切换；登录/注册、大厅五按钮、皮肤页四动物选择、房间四框/选图/准备/3s 倒计时、设置改键（主副键/冲突/恢复默认/重启保持）/音量静音、我的（列表/下载/已下载·播放/详情/本地回放/删除）、结算面板约 5 秒自动返回房间/提前返回大厅、回房后重新准备再 3s 倒计时全部可用；旧大厅/弹窗/场景退役。
4. 多赛道：`track02`（U 型弯）/`track03`（长直道）通过校验并可完整比赛+回放；`track01.json` 字节不变。
5. 美术/音效/相机：新增低模资产经用户验收接入；三主题 `TrackVisual` 与 UI 统一皮肤生效；基础粒子与音效可感知；相机随速 FOV 与震动生效不回归回放。
6. 演示物料：架构图、README、截图/动图、演示视频成片（Bilibili 投稿版，时长不框死但不要太长，约 1–2 分钟、保持紧凑，用户确认）入库；验收报告完成；Windows 打包与桌面 `TickKart-win64` / `TickKart-win64.zip` 同步，公网服务端部署并通过 `auth_flow.py`/`dod_s6.py` 冒烟。
7. 全程脱敏：文档/脚本/日志/截图/视频不含真实公网 IP、SSH 凭据、主机名、数据库密码、本机用户名/内网 IP；`runtime-data/` 与 `mysql.json` 不入库。

---

## 7. 实施顺序与任务拆分草案（供 writing-plans 展开）

按「服务端/流程优先 → 多赛道 → 美术/音效 → 演示物料」分阶段；每任务完成后汇报并等用户指令，不自动连续推进：

- **阶段 A：服务端账号/战绩/设置 + 工具适配**
  - A1 `schema.sql` + `setup_mysql.sh` + `account.lua` 骨架（配置/连接/重试/register/login/bind/unbind/profile/settings）+ `rules/account_logic.lua` + `test_account_logic.lua`。
  - A2 `account.lua` 的 `my_races`/`replay_list`/`can_access_replay`/`record_race` + `replay.lua` `meta(id)`。
  - A3 `agent.lua` 认证/资料/设置/我的/回放归属/顶号/未登录守卫/logout/kick_by_login；`main.lua` 启动 `account`；`config.lua` 新常量。
  - A4 `room.lua`/`room_mgr.lua` 账号字段 + `race_slots.account_id` + `finish_race` 落库 + `set_track` + 多赛道缓存 + `race_start.track` + `room_state.track/tracks`；`rules/track.lua` `available_ids()`；Lua 测试（stub account、test_track/test_room 更新）。
  - A5 `build.sh`/`deploy.sh`/`tickkart.service` 更新；bot `main.cpp` 登录与多图适配；smoke `smoke_auth.py` + `auth_flow.py` + 既有脚本登录适配；`dod_s6.py`（可先用 track01，待阶段 C 切 track02 断言）。
- **阶段 B：客户端三界面/皮肤/设置/我的/场景拆分**
  - B1 `UiSkin` + `MenuModels` + `Menu.unity`/`Race.unity` 创建与 `EditorBuildSettings`、`NetworkRunner` `DontDestroyOnLoad`/场景生命周期（相机重绑、`LoadRaceTrack`/`UnloadRaceTrack`）/旧 `SampleScene` 与 `LobbyPanel` 退役；移除 `autoJoin`/`autoReady` 自动进房/自动准备及对应 CLI/`client.json` 字段（无自动模式，§2.7）。
  - B2 登录/注册页（`LoginPanel`）+ 大厅（`LobbyMenuPanel`，含退出登录）+ `MenuController` 页面路由。
  - B3 房间（`RoomPanel`：四框/准备/退出/倒计时/选图）。
  - B4 皮肤页（`SkinPanel`）+ `profile_set`/`profile_ok`。
  - B5 设置页（`SettingsPanel`）+ `KeyBindings` + `LocalInput` 接入 + `AudioService` 音量 + 本地缓存/云同步 + `KeyBindingsTests`。
  - B6 我的页（`MyRacesPanel`：我的对局/下载/已下载·播放/详情/本地回放/删除）+ 回放迁到 Race 场景（退出回我的）+ 删除 `ReplayDialog`。
  - B7 `RaceController` 结算面板 5 秒自动返回房间 + 立即返回/返回大厅按钮 + 场景切换闭环 + 回房间后重新准备/重新 3s 倒计时核对 + `Hud`/`Minimap`/`ReplayPanel` 迁移 `UiSkin` + 光标规则核对。
  - B8 EditMode 测试（`MenuModelsTests`/`TrackCatalogTests` 等）与本地编译 0 error；用户实机冒烟。
- **阶段 C：多赛道**
  - C1 `TrackExporter` 预设 track02/track03 导出 + `shared/tracks/track02.json`/`track03.json` + `check_track.py` 泛化与三图校验（确认 `track01.json` 字节未变）。
  - C2 `TrackCatalog` 客户端按 id 加载 + `TrackData.Theme` + 回放按 `TrackId` + bot/smoke `TRACK_ID` 适配；`dod_s6.py` 切到 track02 全链路（本地/公网）。
  - C3 三张图 bot 整局跑通（track01/02/03）与回放校验。
- **阶段 D：美术/场景/粒子/音效/相机**
  - D1 Blender 低模资产逐件（护栏→路肩→起终点门→检查点旗→树→看台可选→道具箱/香蕉/导弹），每件 `look` 图交用户验收。
  - D2 `TrackVisual` 主题化 + 三主题场景布置 + `Menu.unity` 大厅 3D 舞台 + 场景光照/天空。
  - D3 粒子（Boost/漂移/导弹尾烟/命中/拾取/完赛彩带可选）+ 音效生成与 `AudioService` 播放接线 + 触发去重。
  - D4 `CameraFeel`（随速 FOV/抖动）+ `CameraFeelTests` + 接入 `NetworkRunner`。
- **阶段 E：演示物料与总验收**
  - E1 架构图 + README + 截图/动图（`docs/media/`）。
  - E2 `docs/demo-storyboard.md` + `tools/demo/` 录素材 best-effort（有桌面自动化 + ffmpeg 则自动操 UI 录屏；否则出步骤卡由用户手动录）+ 用户确认的演示视频成片入库（Bilibili 投稿版，约 1–2 分钟、保持紧凑）。
  - E3 全量回归（gtest/Lua/EditMode/smoke/Unity 实机）、Windows 打包与桌面同步、`玩法说明.txt` S6 版、公网部署与冒烟、验收报告 `docs/superpowers/reports/2027-01-02-s6-acceptance.md`。

---

## 8. 风险与边界

| 风险/边界 | 处理 |
|---|---|
| MySQL 未安装/未启动 | `account` 服务重试并返回 `SERVER_BUSY`，其余服务照常启动；本地开发先跑 `sudo bash server/deploy/setup_mysql.sh`（需已装 mariadb-server/mysql-server）；公网部署由 `deploy.sh` 自动调用 |
| PBKDF2 纯 Lua 性能 | 10000 次 HMAC-SHA1（C 实现）；单次登录目标 <1s；实测超 1s 则降为 1000 并在验收报告记录，行内 `iterations` 兼容旧值 |
| 账号安全边界 | 演示项目控制面为明文 TCP、无 TLS；密码哈希只保护库中落盘；文档/演示只用测试账号，不承诺生产级安全；不提供找回密码/改密码 |
| 同账号顶号对房间的影响 | 旧会话离房遵循 S2 既有离场规则（取消准备/取消倒计时/Racing 中 abandoned）；本局归属按开赛冻结名单，不受影响 |
| 旧客户端/旧脚本兼容 | 协议 v4 快照/KCP 不变，TCP 仅增量；未登录的旧客户端会收到 `NOT_LOGGED_IN`（必须同版本部署）；旧回放服务端不可见、本地可播 |
| `track01.json` 被误改 | 导出工具新增 Track02/Track03；验收检查 `git diff --stat shared/tracks/track01.json` 为空；`track01` 不回退旧 hash |
| 新赛道线形/道具箱校验不过 | 以 `check_track.py` 与 `rules/track.lua` 校验为准迭代段序列/箱组参数；`track01.json` 不参与修改 |
| 美术超时 | 单件 ≤1h；护栏/路肩/起终点门/道具模型为必须，检查点旗/树/看台/完赛彩带可选（尽量做）；美术不阻塞阶段 A/B/C 的流程与自动化验收 |
| 音效素材来源 | 仅用 Unity MCP `generate_audio` 或脚本合成；用户试听确认；不用版权不明素材 |
| 视频/截图脱敏与体积 | 录屏前清理桌面/窗口标题/日志中的敏感信息；成片保持紧凑（约 1–2 分钟，拖沓镜头裁剪）且 ≤50MB 压缩后入库；桌面自动化录素材失败不阻塞用户按步骤卡手动录制 |
| 旧 `SampleScene` 实机脚本/参数 | 旧的 `autoJoin`/`autoReady` 与 `--tk-auto/--tk-ready/--tk-room/--tk-name` 自动进房/准备参数移除；保留连接/弱网/日志/比赛内调试参数（`--tk-tcp-host/--tk-tcp-port/--tk-udp-host/--tk-delay/--tk-loss/--tk-log/--tk-autopilot/--tk-seconds/--tk-finish/--tk-drop-at`）；旧实机自动验收改用 Python/bot 测试客户端或玩家手动实机；编辑器内从 `Menu.unity` 启动 |
| `loadtest.cpp` | 已知未适配 v4，本阶段不处理；README 保留说明 |

---

## 9. 兼容与迁移说明

- **回放文件格式 v1 不变**：`shared/replay_format.md` 与 C++/Lua/C# 编解码不改；`track01` 字节不变保证旧回放 hash 有效；新赛道的回放按 `header.track_id` 加载对应图。
- **协议**：`TC_VERSION` 保持 4；UDP 快照/KCP 事件字节不变；TCP JSON 仅新增消息与 `room_state`/`room_joined` 的 `track`/`tracks` 字段（旧客户端忽略未知字段；新客户端兼容空表编码 `{}`）。
- **服务启动**：新增 `account` 服务，MySQL 不可用不影响 skynet 启动与其他服务；`main.lua` 启动顺序按 §2.1。
- **旧数据**：S6 前落盘的回放无归属（服务端不可见、本地可播）；`tk_*` 表为 S6 新建（`CREATE TABLE IF NOT EXISTS` 幂等，重复部署不破坏已有数据）。
- **桌面端**：`TickKart-win64` 保留 `玩法说明.txt` 与 `runtime-data/client.json`（仅连接/调试参数，无账号字段）；同步 `shared/tracks/` 三图；`TickKart-win64.zip` 重打。
- **文档与验收**：本次 spec 写入 `docs/superpowers/specs/2027-01-02-tickkart-s6-art-ux-demo-design.md`；实施前由用户审阅，审阅通过后再用 writing-plans 生成 `docs/superpowers/plans/2027-01-02-tickkart-s6.md` 逐任务执行。
