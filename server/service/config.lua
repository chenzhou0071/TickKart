-- 全局常量（控制面/实时面端口、房间与 tick 参数）
return {
	TCP_PORT = 9001,
	UDP_PORT = 9002,
	MAX_PLAYERS_PER_ROOM = 4,
	TICK_HZ = 30,
	TICK_DT = 1 / 30,
	RECONNECT_GRACE_S = 60,
	UDP_AWAY_S = 5, -- UDP 无包多久标记暂离（规格 5.1/5.5）
	TCP_PING_INTERVAL_S = 5, -- TCP 控制面心跳 ping 间隔（规格 5.3/5.5：5s 间隔、15s 超时）
	TCP_PONG_TIMEOUT_S = 15, -- TCP 超过多久无 pong 断开并暂离
	SNAPSHOT_HZ = 30,
	TOTAL_LAPS = 2,
	RACE_TIMEOUT_S = 240, -- 兜底超时（秒）：2 圈约 3km，正常约 2 分钟跑完，慢速也可跑完
	RESULTS_DURATION_S = 5,
	FINISH_COAST_S = 5, -- 全员完赛后滑行展示期（秒）：继续广播快照让最后完赛者自然滑行并看成绩弹窗，结束后再停留 RESULTS_DURATION_S
	TUNING_PATH = "service/rules/tuning.lua", -- 数值表路径（相对 server/ 运行目录）
	ITEMS_PATH = "service/rules/items.lua", -- 道具数值/权重表路径（相对 server/ 运行目录）
	ANIMALS = { "fika", "mimi", "mochi", "pudding" }, -- 可选角色动物白名单（全房间可见的 animal）
	DEFAULT_ANIMAL = "fika", -- 缺省/非法时的默认动物
	REPLAY_DIR = "../runtime-data/replays", -- 回放文件目录（相对 server/ 运行目录；位于 server/ 外避免升级清空）
	REPLAY_MAX_BYTES = 200 * 1024 * 1024, -- 回放目录总大小上限（超出按最旧裁剪，永不删最新一局）
	REPLAY_LIST_MAX = 50, -- replay list 最多返回条数
	REPLAY_CHUNK_SIZE = 32768, -- read_chunk 单次最大字节数（下载分块大小）
}
