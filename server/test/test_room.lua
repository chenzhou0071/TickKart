local skynet = require "skynet"
local cfg = require "config"

skynet.start(function()
	skynet.newservice("udp_rt")
	skynet.newservice("hotfix")
	skynet.newservice("room_mgr")

	local last_race_start = nil
	skynet.dispatch("lua", function(_, _, cmd, ...)
		if cmd == "push" then
			local msg = ...
			if msg and msg.type == "race_start" then
				last_race_start = msg
			end
		end
	end)

	local me = skynet.self()
	local p2 = skynet.newservice("test_bootstrap")
	local p3 = skynet.newservice("test_bootstrap")

	local r1 = skynet.call("room_mgr", "lua", "join", "room_test", me, "A", 1001)
	assert(r1.ok, "join 1")
	local room = r1.room_id
	local r2 = skynet.call("room_mgr", "lua", "join", "room_test", p2, "B", 1002)
	assert(r2.ok and r2.room_id == room, "join 2")

	-- 单人 ready 不启动；双人 ready 进入 Countdown；取消准备回到 Ready
	skynet.send(room, "lua", "ready", me, true)
	skynet.sleep(2)
	local info = skynet.call(room, "lua", "info")
	assert(info.state == "Ready" and #info.members == 2, "one ready stays Ready")
	skynet.send(room, "lua", "ready", p2, true)
	skynet.sleep(2)
	info = skynet.call(room, "lua", "info")
	assert(info.state == "Countdown", "countdown started")
	skynet.send(room, "lua", "ready", p2, false)
	skynet.sleep(2)
	info = skynet.call(room, "lua", "info")
	assert(info.state == "Ready", "countdown cancelled")

	-- 重新 ready，等待 3s 倒计时进入 Racing，race_start 带 track/slot/timeout_s
	skynet.send(room, "lua", "ready", p2, true)
	skynet.sleep(330)
	info = skynet.call(room, "lua", "info")
	assert(info.state == "Racing", "race started")
	assert(last_race_start ~= nil and last_race_start.type == "race_start"
		and last_race_start.slot == 0 and last_race_start.track == "track01"
		and last_race_start.timeout_s == cfg.RACE_TIMEOUT_S
		and not last_race_start.spectator, "race_start fields")

	-- Racing 中新玩家进房被拒绝
	local r3 = skynet.call("room_mgr", "lua", "join", "room_test", p3, "C", 1003)
	assert(r3.ok == false and r3.code == "IN_RACE", "enter rejected in race")

	-- Racing 中 ready(true) 进入观战：重新收到 race_start{spectator=true}
	skynet.send(room, "lua", "ready", me, true)
	skynet.sleep(2)
	info = skynet.call(room, "lua", "info")
	assert(info.state == "Racing", "spectator keeps racing")
	assert(last_race_start.spectator == true and last_race_start.slot == 0
		and last_race_start.timeout_s == cfg.RACE_TIMEOUT_S, "spectator race_start")

	-- 观战/非成员输入被忽略（不崩溃）
	local body = string.pack("<B", 1) .. string.pack("<I4bBBB", 5, 127, 255, 0, 0)
	skynet.send(room, "lua", "inputs", me, body)
	skynet.send(room, "lua", "inputs", p3, body)
	skynet.sleep(5)

	-- 离线 -> 标记 offline；重连 online -> 清除 offline，仍 Racing
	skynet.send(room, "lua", "offline", me)
	skynet.sleep(2)
	info = skynet.call(room, "lua", "info")
	assert(info.state == "Racing" and info.members[1].offline == true, "offline marked")
	skynet.send(room, "lua", "online", me)
	skynet.sleep(2)
	info = skynet.call(room, "lua", "info")
	assert(info.members[1].offline == false, "online restored")

	-- 离场一人仍 Racing；最后一人离场房间回收退出
	skynet.send(room, "lua", "leave", me)
	skynet.sleep(2)
	info = skynet.call(room, "lua", "info")
	assert(info.state == "Racing" and #info.members == 1, "one left keeps racing")
	skynet.send(room, "lua", "leave", p2)
	skynet.sleep(5)

	skynet.error("ROOM_TEST_OK", "states=Ready>Countdown>Racing")
	skynet.exit()
end)
