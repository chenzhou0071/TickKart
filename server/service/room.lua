-- 房间服务：一个房间一个实例（key 由 newservice 参数传入）。
-- Task 8：成员管理 + Ready/Countdown/Racing 状态机。
-- Task 10：Racing 后 30Hz tick 跑 sim_core，经 udp_rt 广播快照。
local skynet = require "skynet"
local cfg = require "config"
local core = require "tickkart_core"

local key = ... -- 房间 key
local members = {} -- 数组：{ pid, name, token, ready }
local index = {} -- pid -> member
local state = "Ready"
local countdown_gen = 0 -- 倒计时代号：成员变化时 +1，旧定时器作废
local RACE_TRACK = "track01"
local ARENA_HALF_X, ARENA_HALF_Z = 60, 60

-- ---- Racing 数据（Task 10）----
local karts = {} -- 1..n：{ id(=slot), x, y, z, yaw, speed, last_input_tick }
local slot_input = {} -- 1..n：归一化后的最新输入 { steer, throttle, brake, buttons, tick }
local slot_of = {} -- pid -> 槽位下标 1..n
local spectator = {} -- pid -> true：赛中暂离/重连者，仅观战（输入忽略直到本局结束）
local tick_count = 0
local TICK_INTERVALS = { 3, 3, 4 } -- 单位 1/100s，平均 3.33 → 30Hz
local tick_idx = 1

local function member_view()
	local arr = {}
	for i, m in ipairs(members) do
		arr[i] = { id = m.pid, name = m.name, ready = m.ready, offline = m.offline == true }
	end
	return arr
end

local function broadcast(msg)
	for _, m in ipairs(members) do
		skynet.send(m.pid, "lua", "push", msg)
	end
end

local function broadcast_room_state()
	broadcast({
		type = "room_state",
		room_id = skynet.self(),
		room_key = key,
		state = state,
		members = member_view(),
	})
end

local function all_ready()
	if #members < 2 then
		return false
	end
	for _, m in ipairs(members) do
		if not m.ready or m.offline then
			return false
		end
	end
	return true
end

local function cancel_countdown()
	countdown_gen = countdown_gen + 1
	if state == "Countdown" then
		state = "Ready"
		skynet.error("ROOM_COUNTDOWN_CANCEL", key)
	end
end

-- ---- Task 10：快照打包 / 输入归一化 / 30Hz tick ----

local function pack_karts() -- KartState 25B：u8 id, 5×f32, u32
	local parts = {}
	for i, k in ipairs(karts) do
		parts[i] = string.pack("<BfffffI4", k.id, k.x, k.y, k.z, k.yaw, k.speed, k.last_input_tick)
	end
	return table.concat(parts)
end

local function unpack_karts(blob)
	for i = 1, #karts do
		local off = (i - 1) * 25 + 1
		local id, x, y, z, yaw, speed, lit = string.unpack("<BfffffI4", blob, off)
		local k = karts[i]
		k.id, k.x, k.y, k.z, k.yaw, k.speed, k.last_input_tick = id, x, y, z, yaw, speed, lit
	end
end

local function pack_inputs() -- KartInput 13B：3×f32 + u8
	local parts = {}
	for i, v in ipairs(slot_input) do
		parts[i] = string.pack("<fffB", v.steer, v.throttle, v.brake, v.buttons)
	end
	return table.concat(parts)
end

-- udp_rt 转发来的输入体：u8 count + count×(u32 tick, i8 steer, u8 throttle, u8 brake, u8 buttons)
local function on_inputs(pid, body)
	local s = slot_of[pid]
	if not s then
		return -- 非本局参赛者/尚未开赛/已离场
	end
	local m = index[pid]
	if not m or m.offline or spectator[pid] then
		return -- 暂离或观战：输入忽略（车位保持静止/由服务端控制）
	end
	local count = body:byte(1)
	if not count or count == 0 or #body < 1 + count * 8 then
		return
	end
	-- 冗余携带多帧时取最后一帧（最新）生效
	local off = 1 + (count - 1) * 8 + 1
	local tk, steer, thr, brk, btn = string.unpack("<I4bBBB", body, off)
	local v = slot_input[s]
	v.steer = math.max(-1, math.min(1, steer / 127))
	v.throttle = thr / 255
	v.brake = brk / 255
	v.buttons = btn
	v.tick = tk
end

local tick -- 前置声明（next_tick 与其互递归）

local function next_tick()
	local iv = TICK_INTERVALS[tick_idx]
	tick_idx = tick_idx % 3 + 1
	skynet.timeout(iv, tick)
end

tick = function()
	tick_count = tick_count + 1
	local n = #karts
	for i = 1, n do
		karts[i].last_input_tick = slot_input[i].tick
	end
	local st = core.sim_step(pack_karts(), pack_inputs(), n, ARENA_HALF_X, ARENA_HALF_Z, cfg.TICK_DT)
	unpack_karts(st)
	-- 快照 = u32 tick, u8 n, n×KartState；udp_rt 只发给已绑定 UDP 的玩家
	local blob = string.pack("<I4B", tick_count, n) .. st
	local pids = {}
	for i, m in ipairs(members) do
		pids[i] = m.pid
	end
	skynet.send("udp_rt", "lua", "snapshot", skynet.self(), pids, blob)
	next_tick()
end

local function maybe_start()
	if state ~= "Ready" or not all_ready() then
		return
	end
	state = "Countdown"
	countdown_gen = countdown_gen + 1
	local gen = countdown_gen
	skynet.error("ROOM_COUNTDOWN", key, 3)
	broadcast({ type = "countdown", seconds = 3 })
	skynet.timeout(300, function() -- 300 x 1/100s = 3s
		if gen ~= countdown_gen or state ~= "Countdown" then
			return -- 已被取消/重建
		end
		state = "Racing"
		local n = #members
		karts, slot_input, slot_of = {}, {}, {}
		for i, m in ipairs(members) do
			slot_of[m.pid] = i
			karts[i] = { id = i - 1, x = 0, y = 0, z = 0, yaw = 0, speed = 0, last_input_tick = 0 }
			slot_input[i] = { steer = 0, throttle = 0, brake = 0, buttons = 0, tick = 0 }
		end
		tick_count, tick_idx = 0, 1
		skynet.error("ROOM_RACE_START", key, n)
		-- 每人一条带自己槽位号的 race_start（slot = 快照里 KartState.id）
		for i, m in ipairs(members) do
			skynet.send(m.pid, "lua", "push", { type = "race_start", track = RACE_TRACK, slot = i - 1 })
		end
		next_tick() -- 启动 30Hz tick
	end)
end

local function remove_member(pid)
	local m = index[pid]
	if not m then
		return false
	end
	index[pid] = nil
	for i, x in ipairs(members) do
		if x == m then
			table.remove(members, i)
			break
		end
	end
	return true
end

local function on_enter(pid, name, token)
	if index[pid] then -- 重复 enter（重连/重发）：幂等返回
		return { ok = true, room_id = skynet.self(), members = member_view() }
	end
	if state == "Racing" then
		return { ok = false, code = "IN_RACE" }
	end
	if #members >= cfg.MAX_PLAYERS_PER_ROOM then
		return { ok = false, code = "ROOM_FULL" }
	end
	local m = { pid = pid, name = name, token = token, ready = false, offline = false }
	members[#members + 1] = m
	index[pid] = m
	if state == "Countdown" then
		cancel_countdown() -- 新人默认未准备，倒计时作废
	end
	skynet.error("ROOM_ENTER", key, pid, name, #members)
	broadcast_room_state()
	return { ok = true, room_id = skynet.self(), members = member_view() }
end

-- Task 14：暂离（TCP 断/UDP 5s 无包）——保留座位与槽位，取消准备；赛中将其输入清零并转观战
local function on_offline(pid)
	local m = index[pid]
	if not m or m.offline then
		return
	end
	m.offline = true
	m.ready = false
	skynet.error("ROOM_OFFLINE", key, pid, state)
	if state == "Countdown" then
		cancel_countdown()
	end
	if state == "Racing" then
		local s = slot_of[pid]
		if s then
			spectator[pid] = true
			slot_input[s] = { steer = 0, throttle = 0, brake = 0, buttons = 0, tick = 0 } -- 车位静止
		end
	end
	broadcast_room_state()
end

local function on_online(pid)
	local m = index[pid]
	if not m or not m.offline then
		return
	end
	m.offline = false
	skynet.error("ROOM_ONLINE", key, pid, state)
	broadcast_room_state()
end

local function on_ready(pid, value)
	local m = index[pid]
	if not m then
		return
	end
	if state == "Racing" then
		-- 赛中重连：以观战身份同步画面（slot 用于认车；输入被忽略直到本局结束，S1 无结算）
		if value then
			spectator[pid] = true
			local s = slot_of[pid]
			skynet.send(pid, "lua", "push", {
				type = "race_start",
				track = RACE_TRACK,
				slot = (s and (s - 1)) or -1,
				spectator = true,
			})
			skynet.error("ROOM_SPECTATE", key, pid)
		end
		return
	end
	m.ready = value and true or false
	if not m.ready and state == "Countdown" then
		cancel_countdown()
	end
	broadcast_room_state()
	maybe_start()
end

local function on_leave(pid)
	if not remove_member(pid) then
		return
	end
	spectator[pid] = nil
	if state == "Racing" then
		local s = slot_of[pid]
		if s then
			slot_of[pid] = nil
			slot_input[s] = { steer = 0, throttle = 0, brake = 0, buttons = 0, tick = 0 } -- 离场车位静止
		end
	end
	skynet.error("ROOM_LEAVE", key, pid, #members)
	if #members == 0 then
		skynet.send("room_mgr", "lua", "empty", key, skynet.self())
		skynet.exit()
		return
	end
	if state == "Countdown" then
		cancel_countdown()
	end
	broadcast_room_state()
	maybe_start()
end

skynet.start(function()
	skynet.error("ROOM_LAUNCH", key, skynet.self())
	skynet.dispatch("lua", function(_, _, cmd, ...)
		if cmd == "enter" then
			local pid, name, token = ...
			skynet.ret(skynet.pack(on_enter(pid, name, token)))
		elseif cmd == "ready" then
			local pid, value = ...
			on_ready(pid, value)
		elseif cmd == "leave" then
			local pid = ...
			on_leave(pid)
		elseif cmd == "inputs" then
			local pid, body = ...
			on_inputs(pid, body)
		elseif cmd == "info" then
			-- 重连恢复后 agent 重新 join_room 时取当前房间成员/状态
			skynet.ret(skynet.pack({ room_id = skynet.self(), state = state, members = member_view() }))
		elseif cmd == "offline" then
			local pid = ...
			on_offline(pid)
		elseif cmd == "online" then
			local pid = ...
			on_online(pid)
		end
	end)
end)
