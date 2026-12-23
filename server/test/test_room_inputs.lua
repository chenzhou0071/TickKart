-- S4 Task 2 服务端输入环测试（spec §8.3）：
-- 用 stub（hotfix/udp_rt/kcp_rt/room_mgr/test_stub_push）隔离外部依赖，2 名成员（runner 自身 slot0 +
-- push stub slot1）ready 进入 Racing 后依次验证：
-- 1) 无输入默认：活跃车每帧 last_input_tick == 快照 tick，dup == consumed、buffered == 0；
-- 2) 单帧瞄准未来 tick X 命中并生效，之后不发送仍沿用上一帧（speed 持续增加、dup 继续增加）；
-- 3) 同 tick 重发覆盖：先发满油门再发全零，生效内容为全零且只算一次命中；
-- 4) 边界丢弃：count>8 / 截断包 / count=0 / 旧帧 tk<=consumed / 过远帧 tk>consumed+64；
-- 5) 环回绕：瞄准 consumed+64 的帧在 ~64 tick 后仍能命中；
-- 6) on_offline / on_leave 后该槽输入环与计数复位，其余槽不受影响；
-- 7) tuning_update 向房内每个成员广播（含 offline 成员），27 字段与推送值一致、state 不变；
-- 输出 ROOM_INPUTS_TEST_OK。
local skynet = require "skynet"
local race = require "rules.race"
local tuning_mod = require "rules.tuning"

local snaps = {} -- 解码后的快照数组
local snap_errors = {} -- 快照解码失败信息

-- 快照 v4 布局与 v3 相同：<I4B>(tick,n) + n×<BfffffI4BBBBBB>(31B) + <H box_mask
--         + <B n_missiles> + n×<BBfff> + <B n_bananas> + n×<BBff>
local function decode_snapshot(blob)
	local tick, n, pos = string.unpack("<I4B", blob, 1)
	assert(n <= 8, "snapshot n=" .. tostring(n))
	local karts = {}
	for _ = 1, n do
		local id, x, y, z, yaw, speed, lit, laps, rank, dstate, flags, charge, item
		id, x, y, z, yaw, speed, lit, laps, rank, dstate, flags, charge, item, pos =
			string.unpack("<BfffffI4BBBBBB", blob, pos)
		karts[id] = {
			id = id, x = x, y = y, z = z, yaw = yaw, speed = speed,
			last_input_tick = lit, laps_done = laps, rank = rank,
			drift_state = dstate, flags = flags, drift_charge = charge, item = item,
		}
	end
	local box_mask, n_missiles
	box_mask, n_missiles, pos = string.unpack("<HB", blob, pos)
	local missiles = {}
	for i = 1, n_missiles do
		local id, owner, mx, mz, myaw
		id, owner, mx, mz, myaw, pos = string.unpack("<BBfff", blob, pos)
		missiles[i] = { id = id, owner = owner, x = mx, z = mz, yaw = myaw }
	end
	local n_bananas
	n_bananas, pos = string.unpack("<B", blob, pos)
	local bananas = {}
	for i = 1, n_bananas do
		local id, owner, bx, bz
		id, owner, bx, bz, pos = string.unpack("<BBff", blob, pos)
		bananas[i] = { id = id, owner = owner, x = bx, z = bz }
	end
	assert(pos == #blob + 1, "snapshot trailing bytes pos=" .. tostring(pos) .. " len=" .. tostring(#blob))
	return { tick = tick, n = n, karts = karts, box_mask = box_mask, missiles = missiles, bananas = bananas }
end

local function wait_fn(pred, max_cs, what)
	local waited = 0
	while true do
		local v = pred()
		if v then
			return v
		end
		if waited >= max_cs then
			error("timeout waiting for " .. tostring(what))
		end
		skynet.sleep(1)
		waited = waited + 1
	end
end

skynet.start(function()
	local stub_ready = {}
	local room_empty_key = nil
	local last_race_start = nil
	local tuning_updates = {} -- runner 自身收到的 tuning_update
	local stub_tuning_updates = {} -- push stub 收到的 tuning_update：{ src, msg }
	local room = nil

	skynet.dispatch("lua", function(_, _, cmd, ...)
		if cmd == "push" then
			local msg = ...
			if msg and msg.type == "race_start" then
				last_race_start = msg
			elseif msg and msg.type == "tuning_update" then
				tuning_updates[#tuning_updates + 1] = msg
			end
		elseif cmd == "captured_push" then
			local src, msg = ...
			if msg and msg.type == "tuning_update" then
				stub_tuning_updates[#stub_tuning_updates + 1] = { src = src, msg = msg }
			end
		elseif cmd == "udp_snapshot" then
			local room_addr, blob = ...
			local ok, res = pcall(decode_snapshot, blob)
			if ok then
				res.room = room_addr
				snaps[#snaps + 1] = res
			else
				snap_errors[#snap_errors + 1] = tostring(res)
			end
		elseif cmd == "kcp_send" then
			-- 本测试不校验道具事件
		elseif cmd == "hotfix_unsub" then
			-- 房间退出清理，忽略
		elseif cmd == "room_empty" then
			local k = ...
			room_empty_key = k
		elseif cmd == "stub_ready" then
			local name = ...
			stub_ready[name] = true
		end
	end)

	local me = skynet.self()
	skynet.newservice("test_stub_hotfix", me)
	skynet.newservice("test_stub_udp", me)
	skynet.newservice("test_stub_kcp", me)
	skynet.newservice("test_stub_room_mgr", me)
	local stub_pid = skynet.newservice("test_stub_push", me)
	wait_fn(function()
		return stub_ready["hotfix"] and stub_ready["udp_rt"] and stub_ready["kcp_rt"]
			and stub_ready["room_mgr"] and stub_ready["push"]
	end, 200, "stubs ready")

	room = skynet.newservice("room", "room_inputs_test")

	local function stats()
		local r = skynet.call(room, "lua", "input_stats")
		assert(type(r) == "table" and type(r.slots) == "table", "input_stats result")
		return r.slots
	end

	local function stats_of(slot)
		local list = stats()
		local row = list[slot + 1]
		assert(row ~= nil and row.slot == slot, "input_stats missing slot " .. tostring(slot))
		return row
	end

	local function latest_snap()
		return snaps[#snaps]
	end

	local function wait_snap_tick_ge(t, max_cs, what)
		return wait_fn(function()
			local s = snaps[#snaps]
			if s and s.tick >= t then
				return s
			end
			return nil
		end, max_cs or 300, what or ("snapshot tick>=" .. tostring(t)))
	end

	-- 进房：me 为 slot0，push stub 为 slot1
	local r1 = skynet.call(room, "lua", "enter", me, "A", 3001, "fika")
	assert(r1.ok, "enter me failed: " .. tostring(r1.code))
	local r2 = skynet.call(room, "lua", "enter", stub_pid, "B", 3002, "mimi")
	assert(r2.ok, "enter stub failed: " .. tostring(r2.code))
	skynet.send(room, "lua", "ready", me, true)
	skynet.send(room, "lua", "ready", stub_pid, true)
	skynet.sleep(330)
	local info = skynet.call(room, "lua", "info")
	assert(info.state == "Racing", "expected Racing, got " .. tostring(info.state))

	-- 正常 race_start 带 27 字段 tuning（与当前生效默认 tuning 一致）
	assert(last_race_start ~= nil and last_race_start.type == "race_start"
		and not last_race_start.spectator, "race_start received")
	assert(type(last_race_start.tuning) == "table", "race_start.tuning present")
	for _, f in ipairs(race.TUNING_FIELDS) do
		assert(type(last_race_start.tuning[f]) == "number"
			and math.abs(last_race_start.tuning[f] - tuning_mod[f]) < 1e-6,
			"race_start tuning " .. f)
	end

	-- 1) 无输入默认：活跃车每帧 last_input_tick == 快照 tick；dup == consumed、buffered == 0
	wait_fn(function() return #snaps >= 4 end, 300, "initial snapshots")
	for i = 1, #snaps do
		local s = snaps[i]
		for id = 0, 1 do
			assert(s.karts[id] ~= nil and s.karts[id].last_input_tick == s.tick,
				"default last_input_tick slot " .. id .. " tick " .. s.tick)
		end
	end
	local st0 = stats_of(0)
	assert(st0.consumed >= latest_snap().tick, "slot0 consumed >= latest snap tick")
	assert(st0.dup == st0.consumed, "slot0 dup == consumed before any input")
	assert(st0.buffered == 0, "slot0 buffered == 0 before any input")
	local st1 = stats_of(1)
	assert(st1.consumed > 0 and st1.dup == st1.consumed and st1.buffered == 0, "slot1 default stats")
	local c1 = st0.consumed
	skynet.sleep(8)
	local c2 = stats_of(0).consumed
	assert(c2 > c1, "consumed advances monotonically")
	assert(c2 >= c1, "consumed monotonic")

	-- 2) 单帧命中与沿用（slot0/me）：瞄准未来 X 的满油门帧
	local c0 = stats_of(0).consumed
	if latest_snap().tick > c0 then
		c0 = latest_snap().tick
	end
	local X = c0 + 3
	local mark2 = #snaps
	skynet.send(room, "lua", "inputs", me,
		string.pack("<B", 1) .. string.pack("<I4bBBB", X, 0, 255, 0, 0))
	wait_snap_tick_ge(c0 + 1, 100, "snap after send")
	local first_hit = wait_fn(function()
		for i = mark2 + 1, #snaps do
			if snaps[i].tick >= X then
				return snaps[i]
			end
		end
		return nil
	end, 300, "snapshot tick>=" .. X)
	for i = mark2 + 1, #snaps do
		local s = snaps[i]
		if s.tick < X then
			assert(math.abs(s.karts[0].speed) < 1e-6, "slot0 must stay still before X at tick " .. s.tick)
		end
	end
	assert(first_hit.tick >= X and first_hit.karts[0].speed > 0, "slot0 accelerates at first tick >= X")
	assert(math.abs(first_hit.karts[1].speed) < 1e-6, "slot1 still still at X")
	wait_snap_tick_ge(X + 4, 300, "snapshot tick>=X+4")
	local later = nil
	for i = mark2 + 1, #snaps do
		if snaps[i].tick >= X + 4 then
			later = snaps[i]
		end
	end
	assert(later ~= nil, "later snapshot")
	assert(later.karts[0].speed > first_hit.karts[0].speed, "slot0 keeps accelerating after X")
	assert(math.abs(later.karts[1].speed) < 1e-6, "slot1 still still after X")
	local st2 = stats_of(0)
	assert(st2.consumed >= X + 4, "slot0 consumed reached X+4")
	assert(st2.dup == st2.consumed - 1, "slot0 only X missed dup accounting")
	assert(st2.buffered >= 1, "slot0 ring entry retained after consume")

	-- 3) 同 tick 重发覆盖（slot1/stub_pid）：先发满油门 Y，再发同 tick 全零 -> 生效全零
	local Y = stats_of(1).consumed + 5
	local mark3 = #snaps
	skynet.send(room, "lua", "inputs", stub_pid,
		string.pack("<B", 1) .. string.pack("<I4bBBB", Y, 0, 255, 0, 0))
	skynet.send(room, "lua", "inputs", stub_pid,
		string.pack("<B", 1) .. string.pack("<I4bBBB", Y, 0, 0, 0, 0))
	wait_snap_tick_ge(Y + 2, 300, "snapshot tick>=Y+2")
	for i = mark3 + 1, #snaps do
		local s = snaps[i]
		if s.tick >= Y then
			assert(math.abs(s.karts[1].speed) < 1e-6,
				"slot1 same-tick overwrite must be zero at tick " .. s.tick)
		end
	end
	local st3 = stats_of(1)
	assert(st3.consumed >= Y + 2, "slot1 consumed >= Y+2")
	assert(st3.dup == st3.consumed - 1, "slot1 Y hit counted once")
	assert(st3.buffered == 1, "slot1 buffered == 1 after Y overwrite")

	-- 4) 边界丢弃（slot1）：count>8 / 截断包 / count=0 / 旧帧 / 过远帧均忽略
	local b4 = stats_of(1)
	assert(b4.buffered == 1, "slot1 buffered baseline 1")

	local function assert_slot1_quiet(tag, from_snap)
		local st = stats_of(1)
		assert(st.dup == st.consumed - 1, tag .. ": unexpected hit on slot1")
		assert(st.buffered == b4.buffered, tag .. ": ring must not change (" .. tostring(st.buffered) .. ")")
		for i = from_snap + 1, #snaps do
			local s = snaps[i]
			if s.karts[1] then
				assert(math.abs(s.karts[1].speed) < 1e-6, tag .. ": slot1 moved at tick " .. s.tick)
			end
		end
	end

	-- 4a) count=9（>8）：整包忽略，9 个未来 tick 的满油门帧一帧都不写入
	local mark4a = #snaps
	local parts = { string.pack("<B", 9) }
	for i = 0, 8 do
		parts[#parts + 1] = string.pack("<I4bBBB", b4.consumed + 1 + i, 0, 255, 0, 0)
	end
	skynet.send(room, "lua", "inputs", stub_pid, table.concat(parts))
	wait_fn(function() return stats_of(1).consumed >= b4.consumed + 10 end, 200, "consumed past count=9 frames")
	wait_snap_tick_ge(b4.consumed + 10, 100, "snap after count=9")
	assert_slot1_quiet("count=9", mark4a)

	-- 4b) 截断包：count=2 仅 1 帧、count=0、count=1 体长不足（5B）
	local mark4b = #snaps
	local c4b = stats_of(1).consumed
	local tk4b = c4b + 3
	skynet.send(room, "lua", "inputs", stub_pid,
		string.pack("<B", 2) .. string.pack("<I4bBBB", tk4b, 0, 255, 0, 0))
	skynet.send(room, "lua", "inputs", stub_pid, string.pack("<B", 0))
	skynet.send(room, "lua", "inputs", stub_pid, string.pack("<B", 1) .. string.pack("<I4", tk4b))
	wait_fn(function() return stats_of(1).consumed >= tk4b + 1 end, 200, "consumed past truncated frames")
	wait_snap_tick_ge(tk4b + 1, 100, "snap after truncated")
	assert_slot1_quiet("truncated", mark4b)

	-- 4c) 旧帧 tk <= consumed：迟到丢弃
	local mark4c = #snaps
	local c_old = stats_of(1).consumed
	wait_fn(function() return stats_of(1).consumed > c_old end, 50, "consumed advance for old frame")
	skynet.send(room, "lua", "inputs", stub_pid,
		string.pack("<B", 1) .. string.pack("<I4bBBB", c_old, 0, 255, 0, 0))
	skynet.sleep(1)
	assert_slot1_quiet("old frame", mark4c)

	-- 4d) 过远帧 tk > consumed + 64：丢弃（选与 Y 槽不同模的 tick，确保误写入会体现在 buffered）
	local mark4d = #snaps
	local c_far = stats_of(1).consumed
	local tk_far = c_far + 100
	if tk_far % 64 == Y % 64 then
		tk_far = tk_far + 1
	end
	assert(tk_far > c_far + 64, "far frame beyond window")
	skynet.send(room, "lua", "inputs", stub_pid,
		string.pack("<B", 1) .. string.pack("<I4bBBB", tk_far, 0, 255, 0, 0))
	skynet.sleep(1)
	assert_slot1_quiet("far frame", mark4d)

	-- 5) 环回绕：瞄准 consumed+64 的帧在 ~64 tick 后仍能命中
	local b5 = stats_of(1)
	local Z = b5.consumed + 64
	if Z % 64 == Y % 64 then
		Z = Z - 1
	end
	assert(Z > b5.consumed and Z <= b5.consumed + 64, "ring wrap target in window")
	local mark5 = #snaps
	skynet.send(room, "lua", "inputs", stub_pid,
		string.pack("<B", 1) .. string.pack("<I4bBBB", Z, 0, 255, 0, 0))
	skynet.sleep(1)
	local st5w = stats_of(1)
	assert(st5w.buffered == b5.buffered + 1, "Z frame written into ring")
	assert(st5w.dup == st5w.consumed - 1, "no early hit before Z")
	wait_fn(function() return stats_of(1).consumed >= Z + 2 end, 600, "ring wrap consume")
	wait_snap_tick_ge(Z + 2, 200, "snapshot tick>=Z+2")
	local first_hit5 = nil
	for i = mark5 + 1, #snaps do
		local s = snaps[i]
		if s.tick < Z then
			assert(math.abs(s.karts[1].speed) < 1e-6,
				"slot1 must stay still before Z at tick " .. s.tick)
		elseif first_hit5 == nil then
			first_hit5 = s
			assert(s.karts[1].speed > 0, "slot1 accelerates at first tick >= Z")
		end
	end
	assert(first_hit5 ~= nil and first_hit5.tick >= Z, "ring wrap hit snapshot")
	local st5 = stats_of(1)
	assert(st5.consumed >= Z + 2, "slot1 consumed >= Z+2")
	assert(st5.dup - b5.dup == (st5.consumed - b5.consumed) - 1, "ring wrap single hit accounting")
	assert(st5.buffered == b5.buffered + 1, "consume keeps ring entry (buffered unchanged)")
	assert(st5.buffered == 2, "slot1 ring has Y and Z entries")

	-- 6a) offline 复位：slot1 输入环与三项计数清零，slot0 不受影响
	skynet.send(room, "lua", "offline", stub_pid)
	skynet.sleep(3)
	info = skynet.call(room, "lua", "info")
	assert(info.state == "Racing", "still Racing after offline")
	assert(info.members[2].offline == true, "stub member marked offline")
	local rst1 = stats_of(1)
	assert(rst1.consumed == 0 and rst1.dup == 0 and rst1.buffered == 0,
		"offline resets slot1 input ring/stats")
	local st0b = stats_of(0)
	assert(st0b.consumed > 0, "slot0 stats unaffected by slot1 offline")
	assert(st0b.dup == st0b.consumed - 1, "slot0 hit accounting unaffected")

	-- 7) tuning_update 广播：offline 成员仍在 members 中，同样收到广播；27 字段一致、state 不变
	local t = {}
	for _, f in ipairs(race.TUNING_FIELDS) do
		t[f] = tuning_mod[f]
	end
	t.MAX_SPEED = 25.5
	t.BOOST_TIME = 1.25
	local tok, terr = race.validate_tuning(t)
	assert(tok, "test tuning invalid: " .. tostring(terr))
	local n_self = #tuning_updates
	local n_stub = #stub_tuning_updates
	skynet.send(room, "lua", "tuning_update", t)
	wait_fn(function()
		return #tuning_updates > n_self and #stub_tuning_updates > n_stub
	end, 200, "tuning_update broadcast")
	local function check_update(msg, label)
		assert(msg ~= nil and msg.type == "tuning_update", label .. ": type")
		assert(type(msg.tuning) == "table", label .. ": tuning table")
		local cnt = 0
		for _ in pairs(msg.tuning) do
			cnt = cnt + 1
		end
		assert(cnt == 27, label .. ": tuning field count " .. cnt)
		for _, f in ipairs(race.TUNING_FIELDS) do
			assert(type(msg.tuning[f]) == "number" and math.abs(msg.tuning[f] - t[f]) < 1e-6,
				label .. ": tuning field " .. f)
		end
		assert(math.abs(msg.tuning.MAX_SPEED - 25.5) < 1e-6, label .. ": MAX_SPEED updated")
		assert(math.abs(msg.tuning.BOOST_TIME - 1.25) < 1e-6, label .. ": BOOST_TIME updated")
	end
	check_update(tuning_updates[n_self + 1], "runner")
	check_update(stub_tuning_updates[n_stub + 1].msg, "push stub")
	assert(skynet.call(room, "lua", "info").state == "Racing", "state stays Racing after tuning_update")

	-- 6b) leave 复位：slot1 计数保持 0；快照中 slot1 last_input_tick 归 0，slot0 仍按 tick 推进
	local c_before_leave = stats_of(0).consumed
	skynet.send(room, "lua", "leave", stub_pid)
	skynet.sleep(3)
	local rst1b = stats_of(1)
	assert(rst1b.consumed == 0 and rst1b.dup == 0 and rst1b.buffered == 0,
		"leave keeps slot1 input ring/stats reset")
	info = skynet.call(room, "lua", "info")
	assert(info.state == "Racing" and #info.members == 1, "one member left keeps Racing")
	local post = wait_snap_tick_ge(c_before_leave + 1, 200, "post-leave snapshot")
	assert(post.karts[0].last_input_tick == post.tick, "slot0 last_input_tick follows snap tick after leave")
	assert(post.karts[1] == nil or post.karts[1].last_input_tick == 0, "slot1 last_input_tick reset to 0")

	-- 结束：最后一人离场触发房间回收
	skynet.send(room, "lua", "leave", me)
	wait_fn(function() return room_empty_key == "room_inputs_test" end, 300, "room cleanup")
	assert(#snap_errors == 0, "snapshot decode errors: " .. tostring(snap_errors[1]))
	skynet.error("ROOM_INPUTS_TEST_OK", "snaps=" .. #snaps)
	skynet.exit()
end)
