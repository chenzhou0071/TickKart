-- 全局常量（控制面/实时面端口、房间与 tick 参数）
return {
	TCP_PORT = 9001,
	UDP_PORT = 9002,
	MAX_PLAYERS_PER_ROOM = 4,
	TICK_HZ = 30,
	TICK_DT = 1 / 30,
	RECONNECT_GRACE_S = 60,
	SNAPSHOT_HZ = 30,
}
