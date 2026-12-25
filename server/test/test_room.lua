local skynet = require "skynet"
local cfg = require "config"
local race = require "rules.race"
local tuning_default = require "rules.tuning"

skynet.start(function()
	skynet.newservice("udp_rt")
	skynet.newservice("hotfix")
	skynet.newservice("room_mgr")

	local last_race_start = nil
	local last_room_state = nil
	skynet.dispatch("lua", function(_, _, cmd, ...)
		if cmd == "push" then
			local msg = ...
			if msg and msg.type == "race_start" then
				last_race_start = msg
			elseif msg and msg.type == "room_state" then
				last_room_state = msg
			end
		end
	end)

	local me = skynet.self()
	local p2 = skynet.newservice("test_bootstrap")
	local p3 = skynet.newservice("test_bootstrap")

	local r1 = skynet.call("room_mgr", "lua", "join", "room_test", me, "A", 1001, "mimi")
	assert(r1.ok, "join 1")
	assert(r1.members[1].animal == "mimi", "join animal kept")
	local room = r1.room_id
	local r2 = skynet.call("room_mgr", "lua", "join", "room_test", p2, "B", 1002)
	assert(r2.ok and r2.room_id == room, "join 2")
	assert(r2.members[2].animal == "fika", "default animal fika")
	-- 非法 animal 进房回退默认；用完退出临时房
	local rx = skynet.call("room_mgr", "lua", "join", "room_animal", p3, "C", 1003, "dragon")
	assert(rx.ok and rx.members[1].animal == "fika", "invalid join animal falls back to default")
	skynet.send(rx.room_id, "lua", "leave", p3)
	skynet.sleep(5)

	-- animal：重复 join 保留已存值；set_animal 仅房内大厅态可改并广播 room_state
	local r1b = skynet.call("room_mgr", "lua", "join", "room_test", me, "A", 1001, "pudding")
	assert(r1b.ok and r1b.members[1].animal == "mimi", "repeat join keeps stored animal")
	local sa = skynet.call(room, "lua", "set_animal", me, "mochi")
	assert(sa.ok and sa.animal == "mochi", "set_animal ok")
	skynet.sleep(2)
	assert(last_room_state ~= nil and last_room_state.members[1].animal == "mochi"
		and last_room_state.members[2].animal == "fika", "set_animal broadcasts room_state")
	local sbad = skynet.call(room, "lua", "set_animal", me, "dragon")
	assert(sbad.ok == false and sbad.code == "BAD_ANIMAL", "set_animal rejects bad animal")
	local snm = skynet.call(room, "lua", "set_animal", p3, "mimi")
	assert(snm.ok == false and snm.code == "NOT_IN_ROOM", "set_animal rejects non-member")

	-- finish_action 仅 Racing（spectate）/Results（continue）且完赛后可用：Ready 返回 NOT_RACING
	local fa0 = skynet.call(room, "lua", "finish_action", me, "spectate")
	assert(fa0.ok == false and fa0.code == "NOT_RACING", "finish_action rejected outside Racing")
	local fc0 = skynet.call(room, "lua", "finish_action", me, "continue")
	assert(fc0.ok == false and fc0.code == "NOT_RACING", "finish_action continue rejected outside Results")
	local fc1 = skynet.call(room, "lua", "finish_action", p3, "continue")
	assert(fc1.ok == false and fc1.code == "NOT_IN_ROOM", "finish_action continue rejects non-member")

	-- 单人 ready 不启动；双人 ready 进入 Countdown；取消准备回到 Ready
	skynet.send(room, "lua", "ready", me, true)
	skynet.sleep(2)
	local info = skynet.call(room, "lua", "info")
	assert(info.state == "Ready" and #info.members == 2, "one ready stays Ready")
	skynet.send(room, "lua", "ready", p2, true)
	skynet.sleep(2)
	info = skynet.call(room, "lua", "info")
	assert(info.state == "Countdown", "countdown started")
	-- Countdown 中改动物成功且不取消倒计时
	local sc = skynet.call(room, "lua", "set_animal", me, "pudding")
	assert(sc.ok and sc.animal == "pudding", "set_animal in countdown ok")
	skynet.sleep(2)
	info = skynet.call(room, "lua", "info")
	assert(info.state == "Countdown" and info.members[1].animal == "pudding", "countdown kept with animal update")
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
	-- 正常开赛 race_start 带 27 字段 tuning（与当前生效 tuning 一致）
	assert(type(last_race_start.tuning) == "table", "race_start tuning present")
	for _, f in ipairs(race.TUNING_FIELDS) do
		assert(type(last_race_start.tuning[f]) == "number"
			and math.abs(last_race_start.tuning[f] - tuning_default[f]) < 1e-6,
			"race_start tuning " .. f)
	end

	-- Racing 中 set_animal 被拒绝（IN_RACE），animal 保持不变
	local srace = skynet.call(room, "lua", "set_animal", me, "mimi")
	assert(srace.ok == false and srace.code == "IN_RACE", "set_animal rejected in race")

	-- finish_action：未完赛返回 NOT_FINISHED；非成员返回 NOT_IN_ROOM
	local fa1 = skynet.call(room, "lua", "finish_action", me, "spectate")
	assert(fa1.ok == false and fa1.code == "NOT_FINISHED", "finish_action rejected before finish")
	local fa2 = skynet.call(room, "lua", "finish_action", p3, "spectate")
	assert(fa2.ok == false and fa2.code == "NOT_IN_ROOM", "finish_action rejects non-member")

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
	assert(last_race_start.tuning == nil, "spectator race_start has no tuning")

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
	assert(info.members[1].animal == "pudding", "animal kept while offline")
	skynet.send(room, "lua", "online", me)
	skynet.sleep(2)
	info = skynet.call(room, "lua", "info")
	assert(info.members[1].offline == false, "online restored")
	assert(info.members[1].animal == "pudding", "animal kept after online")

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
