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
	TOTAL_LAPS = 3,
	RACE_TIMEOUT_S = 240, -- 兜底超时（秒）：满速 3 圈约 1.8–2 分钟，慢速 ~12.5 m/s 也能跑完
	RESULTS_DURATION_S = 5,
	TUNING_PATH = "service/rules/tuning.lua", -- 数值表路径（相对 server/ 运行目录）
	ANIMALS = { "fika", "mimi", "mochi", "pudding" }, -- 可选角色动物白名单（全房间可见的 animal）
	DEFAULT_ANIMAL = "fika", -- 缺省/非法时的默认动物
}
