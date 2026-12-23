-- S3 道具房间集成测试（Task 10）：
-- 用 stub 服务（hotfix/udp_rt/kcp_rt/room_mgr）隔离外部依赖，4 名假玩家 ready 进入 Racing 后：
-- 1) 注入确定性 items 配置：起步必拾 boxes 1-4（距各 spawn 97.0m；PICKUP_RADIUS=97.02
--    介于 97.0 与 sqrt(97^2+3.5^2)≈97.06 之间，保证空槽车只能拾到自己正对的箱）；
--    DRAW 单权重锁定各名次道具：lead=missile、mid=boost、trail=banana；
-- 2) 依次验证：拾取 / 箱重生 / 持有不重复拾取、导弹发射+命中、香蕉放置+热重载半径后命中、
--    Boost 使用与位移后名次/重拾变化、离线成员不再收到事件、在线成员字节流一致；
-- 3) 断言 12B 事件 seq 连续 / pad=0 / 字段合法 / 精确序列，快照 v3 解码与 box_mask/实体/flags；
-- 4) 全员离场断言 hotfix unsubscribe_items/unsubscribe 与 room_mgr empty；输出 ROOM_ITEMS_TEST_OK。
local skynet = require "skynet"
local items_mod = require "rules.items"

local events = {} -- token -> { bytes, ... }（经 stub kcp_rt 转发）
local snaps = {} -- 解码后的快照 v3 数组
local snap_errors = {} -- 快照解码失败信息

-- 12B 事件：<BBBBHI4BB（type, a, b, c, seq(u16), tick(u32), slot, pad）
local function decode_event(bytes)
	assert(#bytes == 12, "event size=" .. tostring(#bytes))
	local t, a, b, c, seq, tick, slot, pad, pos = string.unpack("<BBBBHI4BB", bytes)
	assert(pos == 13, "event decode pos=" .. tostring(pos))
	return { type = t, a = a, b = b, c = c, seq = seq, tick = tick, slot = slot, pad = pad }
end

-- 快照 v3：<I4B>(tick,n) + n×<BfffffI4BBBBBB>(31B) + <H box_mask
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

local function ev_count(th)
	local list = events[th]
	return list and #list or 0
end

local function find_event(th, pred)
	local list = events[th] or {}
	for i = 1, #list do
		local ev = decode_event(list[i])
		if pred(ev) then
			return ev, i
		end
	end
	return nil
end

local function wait_event(th, pred, max_cs, what)
	return wait_fn(function()
		return find_event(th, pred)
	end, max_cs or 300, what or "event")
end

local function wait_snapshot(pred, max_cs, what)
	return wait_fn(function()
		for i = 1, #snaps do
			if pred(snaps[i]) then
				return snaps[i]
			end
		end
		return nil
	end, max_cs or 300, what or "snapshot")
end

local function streams_equal(th_a, th_b)
	local a, b = events[th_a] or {}, events[th_b] or {}
	if #a ~= #b then
		return false
	end
	for i = 1, #a do
		if a[i] ~= b[i] then
			return false
		end
	end
	return true
end

local function base_items()
	local t = { version = items_mod.version }
	for _, k in ipairs(items_mod.CONFIG_FIELDS) do
		t[k] = items_mod[k]
	end
	t.DRAW = {}
	for seg, w in pairs(items_mod.DRAW) do
		t.DRAW[seg] = { boost = w.boost, missile = w.missile, banana = w.banana }
	end
	return t
end

local function copy_items(src)
	local t = { version = src.version }
	for _, k in ipairs(items_mod.CONFIG_FIELDS) do
		t[k] = src[k]
	end
	t.DRAW = {}
	for seg, w in pairs(src.DRAW) do
		t.DRAW[seg] = { boost = w.boost, missile = w.missile, banana = w.banana }
	end
	return t
end

skynet.start(function()
	local stub_ready = {}
	local unsub_seen = {}
	local room_empty_key = nil
	local input_floor = 0 -- 已发送 5 帧冗余的目标区间末 tick（保证下次区间不重叠）
	local room = nil

	skynet.dispatch("lua", function(_, _, cmd, ...)
		if cmd == "kcp_send" then
			local th, bytes = ...
			local list = events[th]
			if not list then
				list = {}
				events[th] = list
			end
			list[#list + 1] = bytes
		elseif cmd == "udp_snapshot" then
			local room_addr, blob = ...
			local ok, res = pcall(decode_snapshot, blob)
			if ok then
				res.room = room_addr
				snaps[#snaps + 1] = res
			else
				snap_errors[#snap_errors + 1] = tostring(res)
			end
		elseif cmd == "hotfix_unsub" then
			local which = ...
			unsub_seen[which] = (unsub_seen[which] or 0) + 1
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
	wait_fn(function()
		return stub_ready["hotfix"] and stub_ready["udp_rt"] and stub_ready["kcp_rt"] and stub_ready["room_mgr"]
	end, 200, "stubs ready")

	local pids = {}
	for i = 1, 4 do
		pids[i] = skynet.newservice("test_bootstrap")
	end
	local tokens = { 2001, 2002, 2003, 2004 }
	room = skynet.newservice("room", "room_items_test")

	-- 发送 5 帧冗余输入：瞄准最新解码快照 tick 之后的 5 个连续未来 tick（旧→新），
	-- 与上次区间不重叠，保证按钮按下/复位形成边沿且不被同 tick 重发覆盖。
	local function send_input(pid, buttons)
		local base = input_floor
		if #snaps > 0 and snaps[#snaps].tick > base then
			base = snaps[#snaps].tick
		end
		local target = base + 1
		local parts = { string.pack("<B", 5) }
		for i = 0, 4 do
			parts[#parts + 1] = string.pack("<I4bBBB", target + i, 0, 0, 0, buttons or 0)
		end
		input_floor = target + 4
		skynet.send(room, "lua", "inputs", pid, table.concat(parts))
	end

	for i = 1, 4 do
		local r = skynet.call(room, "lua", "enter", pids[i], "P" .. i, tokens[i], "fika")
		assert(r.ok, "enter " .. i .. " failed: " .. tostring(r.code))
	end
	for i = 1, 4 do
		skynet.send(room, "lua", "ready", pids[i], true)
	end
	skynet.sleep(330)
	local info = skynet.call(room, "lua", "info")
	assert(info.state == "Racing", "expected Racing, got " .. tostring(info.state))

	-- 非法 items_update（PICKUP_RADIUS < 0）被忽略：不生效、不产生事件
	local bad = base_items()
	bad.PICKUP_RADIUS = -1
	skynet.send(room, "lua", "items_update", bad)
	skynet.sleep(10)
	info = skynet.call(room, "lua", "info")
	assert(info.state == "Racing", "still Racing after invalid items_update")
	assert(ev_count(tokens[1]) == 0 and ev_count(tokens[2]) == 0
		and ev_count(tokens[3]) == 0 and ev_count(tokens[4]) == 0, "no events under default items")

	-- 确定性配置：PICKUP_RADIUS=97.02 只覆盖各自正对的近端 boxes 1-4；DRAW 单权重锁定道具
	local cfg1 = base_items()
	cfg1.PICKUP_RADIUS = 97.02
	cfg1.BOX_RESPAWN_S = 0.5
	cfg1.MISSILE_SPEED = 15.0
	cfg1.MISSILE_TURN_RATE = 100.0
	cfg1.MISSILE_HIT_RADIUS = 0.5
	cfg1.BANANA_HIT_RADIUS = 1.0
	cfg1.DRAW = {
		lead = { boost = 0, missile = 1, banana = 0 },
		mid = { boost = 1, missile = 0, banana = 0 },
		trail = { boost = 0, missile = 0, banana = 1 },
	}
	skynet.send(room, "lua", "items_update", cfg1)

	-- 1) 初始拾取：4 车同 tick 各拾最近箱（slot0->box1 名次1->导弹2；slot1->box2 名次2->加速1；
	--    slot2->box3 名次3->加速1；slot3->box4 名次4->香蕉3）
	wait_fn(function() return ev_count(tokens[1]) >= 4 end, 300, "initial 4 get events")
	local expect_get = {
		{ slot = 0, a = 1, b = 2 },
		{ slot = 1, a = 2, b = 1 },
		{ slot = 2, a = 3, b = 1 },
		{ slot = 3, a = 4, b = 3 },
	}
	local first_tick = nil
	for i = 1, 4 do
		local ev = decode_event(events[tokens[1]][i])
		assert(ev.type == 1, "initial event " .. i .. " type")
		assert(ev.slot == expect_get[i].slot and ev.a == expect_get[i].a and ev.b == expect_get[i].b
			and ev.c == 0, "initial get " .. i)
		assert(ev.seq == i, "initial seq " .. i)
		assert(ev.pad == 0, "initial pad " .. i)
		if i == 1 then
			first_tick = ev.tick
		else
			assert(ev.tick == first_tick, "initial gets same tick")
		end
	end
	local pick_snap = wait_snapshot(function(x) return x.tick == first_tick end, 300, "pick snapshot")
	assert(pick_snap.n == 4 and pick_snap.box_mask == 0xFFF0, "box_mask after initial picks " .. pick_snap.box_mask)
	assert(pick_snap.karts[0].item == 2 and pick_snap.karts[1].item == 1
		and pick_snap.karts[2].item == 1 and pick_snap.karts[3].item == 3, "initial items in snapshot")
	assert(#pick_snap.missiles == 0 and #pick_snap.bananas == 0, "no entities initially")

	-- 箱重生：BOX_RESPAWN_S=0.5s 后 box_mask 回 0xFFFF；持有道具期间不重复拾取
	local respawn_snap = wait_snapshot(function(x)
		return x.box_mask == 0xFFFF and x.tick > first_tick
	end, 300, "boxes respawn")
	assert(respawn_snap.tick - first_tick >= 15, "respawn too early: " .. (respawn_snap.tick - first_tick))
	skynet.sleep(10)
	for i = 1, 4 do
		assert(ev_count(tokens[i]) == 4, "no pickup while holding item token " .. tokens[i])
	end

	-- 2) 导弹1（slot0）：USE a=2 b=1 -> 同 tick 重拾 box1（名次1->导弹2）；
	--    命中 slot1（目标=除自己外进度最大，平局小下标）
	send_input(pids[1], 2)
	wait_event(tokens[1], function(ev)
		return ev.type == 2 and ev.slot == 0 and ev.a == 2 and ev.b == 1 and ev.c == 2
	end, 300, "missile1 use")
	local missile_snap = wait_snapshot(function(x)
		return #x.missiles >= 1 and x.missiles[1].id == 1 and x.missiles[1].owner == 0
	end, 300, "missile1 snapshot")
	assert((missile_snap.box_mask & 0x0001) == 0, "box1 picked on missile use tick")
	assert(missile_snap.karts[0].item == 2, "slot0 repicked missile")
	send_input(pids[1], 0)
	local hit1 = wait_event(tokens[1], function(ev)
		return ev.type == 3 and ev.slot == 1 and ev.a == 2 and ev.b == 0 and ev.c == 1
	end, 400, "missile1 hit")
	local hit1_snap = wait_snapshot(function(x)
		return x.tick >= hit1.tick and x.karts[1] and ((x.karts[1].flags & 0x70) == 0x40)
	end, 300, "slot1 hit flags")
	assert(hit1_snap.karts[1].item == 1, "slot1 still holds boost after hit")

	-- 3) 香蕉（slot3）：USE a=3 b=2 -> 同 tick 重拾 box4（名次4->香蕉3）；半径 1.0 不命中放置者；
	--    热重载 BANANA_HIT_RADIUS=5.0 后命中最近非放置者 slot2（a=3 b=3 c=2）
	send_input(pids[4], 2)
	wait_event(tokens[1], function(ev)
		return ev.type == 2 and ev.slot == 3 and ev.a == 3 and ev.b == 2 and ev.c == 0
	end, 300, "banana use")
	local banana_snap = wait_snapshot(function(x)
		for _, bn in ipairs(x.bananas) do
			if bn.id == 2 and bn.owner == 3 then
				return true
			end
		end
		return false
	end, 300, "banana snapshot")
	assert((banana_snap.box_mask & 0x0008) == 0, "box4 picked on banana use tick")
	local placed = nil
	for _, bn in ipairs(banana_snap.bananas) do
		if bn.id == 2 and bn.owner == 3 then
			placed = bn
		end
	end
	assert(placed and math.abs(placed.x + 1.5) < 0.05 and math.abs(placed.z - 5.25) < 0.05, "banana drop position")
	send_input(pids[4], 0)
	skynet.sleep(10)
	assert(find_event(tokens[1], function(ev) return ev.type == 3 and ev.c == 2 end) == nil,
		"banana must not hit anyone with radius 1.0")
	local cfg2 = copy_items(cfg1)
	cfg2.BANANA_HIT_RADIUS = 5.0
	skynet.send(room, "lua", "items_update", cfg2)
	local hit2 = wait_event(tokens[1], function(ev)
		return ev.type == 3 and ev.slot == 2 and ev.a == 3 and ev.b == 3 and ev.c == 2
	end, 300, "banana hit")
	local hit2_snap = wait_snapshot(function(x)
		return x.tick >= hit2.tick and x.karts[2] and ((x.karts[2].flags & 0x70) == 0x30)
	end, 300, "slot2 hit flags")
	assert(#hit2_snap.bananas == 0, "banana removed after hit")

	-- 4) 等待 slot1 打转/减速恢复（flags bit4/bit5 清零）后使用 Boost：
	--    USE a=1 b=0 -> 同 tick 拾 box2；sim 推力使 slot1 前进变名次1 -> 重拾按 lead 抽到导弹2
	wait_snapshot(function(x)
		return x.karts[1] and x.tick > hit1_snap.tick and ((x.karts[1].flags & 0x70) == 0)
	end, 600, "slot1 recovered")
	send_input(pids[2], 2)
	wait_event(tokens[1], function(ev)
		return ev.type == 2 and ev.slot == 1 and ev.a == 1 and ev.b == 0 and ev.c == 0
	end, 300, "boost use")
	send_input(pids[2], 0)
	wait_event(tokens[1], function(ev)
		return ev.type == 1 and ev.slot == 1 and ev.a == 2 and ev.b == 2
	end, 300, "slot1 boost repick")

	-- 同步：此时 4 名成员收到完全相同的 12 条事件流
	skynet.sleep(15)
	for i = 1, 4 do
		assert(ev_count(tokens[i]) == 12, "expected 12 events before offline, token " .. tokens[i]
			.. " has " .. ev_count(tokens[i]))
	end
	assert(streams_equal(tokens[1], tokens[2]) and streams_equal(tokens[1], tokens[3])
		and streams_equal(tokens[1], tokens[4]), "all four streams equal before offline")

	-- 5) slot2（pids[3]）离线：之后不再收到道具事件（其流冻结在前 12 条）
	local offline_count = ev_count(tokens[3])
	skynet.send(room, "lua", "offline", pids[3])
	skynet.sleep(5)
	info = skynet.call(room, "lua", "info")
	assert(info.state == "Racing", "still Racing after offline")
	assert(info.members[3].offline == true, "member 3 marked offline")
	-- Boost 刚起步（低速滑行）：第二枚导弹（eid=3）追上 slot1；同 tick slot0 重拾 box1，名次2 -> mid -> boost1
	send_input(pids[1], 2)
	wait_event(tokens[1], function(ev)
		return ev.type == 2 and ev.slot == 0 and ev.a == 2 and ev.b == 3 and ev.c == 2
	end, 300, "missile2 use")
	send_input(pids[1], 0)
	wait_event(tokens[1], function(ev)
		return ev.type == 3 and ev.slot == 1 and ev.a == 2 and ev.b == 0 and ev.c == 3
	end, 400, "missile2 hit")
	skynet.sleep(15)
	assert(ev_count(tokens[3]) == offline_count, "offline token must not receive new events")
	assert(streams_equal(tokens[1], tokens[2]) and streams_equal(tokens[1], tokens[4]),
		"online streams equal after offline")
	for i = 1, offline_count do
		assert(events[tokens[3]][i] == events[tokens[1]][i], "offline stream is prefix " .. i)
	end
	assert(ev_count(tokens[1]) == 15, "expected 15 total events, got " .. ev_count(tokens[1]))

	-- 6) 全员离场：房间退出清理（hotfix unsubscribe/unsubscribe_items + room_mgr empty）
	for i = 1, 4 do
		skynet.send(room, "lua", "leave", pids[i])
	end
	wait_fn(function()
		return (unsub_seen["items"] or 0) >= 1 and (unsub_seen["tuning"] or 0) >= 1
			and room_empty_key == "room_items_test"
	end, 300, "room cleanup")
	assert(#snap_errors == 0, "snapshot decode errors: " .. tostring(snap_errors[1]))

	-- 7) 事件全局校验：seq 连续（1..65535 循环）、pad=0、字段合法、精确序列
	local raw = events[tokens[1]]
	local decoded = {}
	local prev_seq = 0
	for i = 1, #raw do
		local ev = decode_event(raw[i])
		assert(ev.seq == prev_seq % 65535 + 1, "seq continuity @" .. i)
		prev_seq = ev.seq
		assert(ev.pad == 0, "pad @" .. i)
		assert(ev.slot >= 0 and ev.slot <= 3, "slot range @" .. i)
		if ev.type == 1 then
			assert(ev.a >= 1 and ev.a <= 16 and ev.b >= 1 and ev.b <= 3 and ev.c == 0, "get fields @" .. i)
		elseif ev.type == 2 then
			assert(ev.a >= 1 and ev.a <= 3, "use fields @" .. i)
			if ev.a == 1 then
				assert(ev.b == 0 and ev.c == 0, "boost entity/c must be 0 @" .. i)
			elseif ev.a == 2 then
				assert(ev.b >= 1 and ev.b <= 255, "use entity id @" .. i)
				assert(ev.c >= 0 and ev.c <= 4 and ev.c ~= ev.slot + 1, "missile target slot @" .. i)
			else
				assert(ev.b >= 1 and ev.b <= 255 and ev.c == 0, "banana entity id/c @" .. i)
			end
		elseif ev.type == 3 then
			assert(ev.a == 2 or ev.a == 3, "hit source @" .. i)
			assert(ev.b >= 0 and ev.b <= 3 and ev.b ~= ev.slot, "hit attacker @" .. i)
			assert(ev.c >= 1, "hit entity @" .. i)
		else
			error("unknown event type " .. tostring(ev.type) .. " @" .. i)
		end
		decoded[i] = ev
	end
	local function count(pred)
		local c = 0
		for _, ev in ipairs(decoded) do
			if pred(ev) then
				c = c + 1
			end
		end
		return c
	end
	local function has(pred)
		for _, ev in ipairs(decoded) do
			if pred(ev) then
				return true
			end
		end
		return false
	end
	assert(count(function(e) return e.type == 1 end) == 8, "get count")
	assert(count(function(e) return e.type == 2 end) == 4, "use count")
	assert(count(function(e) return e.type == 3 end) == 3, "hit count")
	-- 拾取明细（slot/箱/道具）
	assert(count(function(e) return e.type == 1 and e.slot == 0 and e.a == 1 and e.b == 2 end) == 2,
		"slot0 box1 missile x2")
	assert(count(function(e) return e.type == 1 and e.slot == 0 and e.a == 1 and e.b == 1 end) == 1,
		"slot0 box1 boost x1")
	assert(count(function(e) return e.type == 1 and e.slot == 1 and e.a == 2 and e.b == 1 end) == 1,
		"slot1 box2 initial boost")
	assert(count(function(e) return e.type == 1 and e.slot == 1 and e.a == 2 and e.b == 2 end) == 1,
		"slot1 box2 boost-repick missile")
	assert(count(function(e) return e.type == 1 and e.slot == 2 and e.a == 3 and e.b == 1 end) == 1,
		"slot2 box3 boost")
	assert(count(function(e) return e.type == 1 and e.slot == 2 end) == 1, "slot2 picks once")
	assert(count(function(e) return e.type == 1 and e.slot == 3 and e.a == 4 and e.b == 3 end) == 2,
		"slot3 box4 banana x2")
	-- 使用与命中序列
	assert(has(function(e) return e.type == 2 and e.slot == 0 and e.a == 2 and e.b == 1 and e.c == 2 end), "use missile1")
	assert(has(function(e) return e.type == 2 and e.slot == 3 and e.a == 3 and e.b == 2 and e.c == 0 end), "use banana")
	assert(has(function(e) return e.type == 2 and e.slot == 1 and e.a == 1 and e.b == 0 and e.c == 0 end), "use boost")
	assert(has(function(e) return e.type == 2 and e.slot == 0 and e.a == 2 and e.b == 3 and e.c == 2 end), "use missile2")
	assert(has(function(e) return e.type == 3 and e.slot == 1 and e.a == 2 and e.b == 0 and e.c == 1 end), "hit missile1")
	assert(has(function(e) return e.type == 3 and e.slot == 2 and e.a == 3 and e.b == 3 and e.c == 2 end), "hit banana")
	assert(has(function(e) return e.type == 3 and e.slot == 1 and e.a == 2 and e.b == 0 and e.c == 3 end), "hit missile2")

	skynet.error("ROOM_ITEMS_TEST_OK", "events=" .. #decoded .. " snaps=" .. #snaps)
	skynet.exit()
end)
