-- 全局常量（控制面/实时面端口、房间与 tick 参数）
return {
	TCP_PORT = 9001,
	UDP_PORT = 9002,
	MAX_PLAYERS_PER_ROOM = 4,
	TICK_HZ = 30,
	TICK_DT = 1 / 30,
	RECONNECT_GRACE_S = 60,
	UDP_AWAY_S = 5, -- UDP 无包多久标记暂离（规格 5.1/5.5）
	SNAPSHOT_HZ = 30,
}
