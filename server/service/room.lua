-- 房间服务：一个房间一个实例（key 由 newservice 参数传入）。
-- Task 8 职责：成员管理 + Ready/Countdown/Racing 状态机。
-- 30Hz tick / 模拟 / 快照广播在 Task 10 接入。
local skynet = require "skynet"
local cfg = require "config"

local key = ... -- 房间 key
local members = {} -- 数组：{ pid, name, token, ready }
local index = {} -- pid -> member
local state = "Ready"
local countdown_gen = 0 -- 倒计时代号：成员变化时 +1，旧定时器作废
local RACE_TRACK = "track01"

local function member_view()
	local arr = {}
	for i, m in ipairs(members) do
		arr[i] = { id = m.pid, name = m.name, ready = m.ready }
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
		if not m.ready then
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
		skynet.error("ROOM_RACE_START", key, #members)
		broadcast({ type = "race_start", track = RACE_TRACK })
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
	local m = { pid = pid, name = name, token = token, ready = false }
	members[#members + 1] = m
	index[pid] = m
	if state == "Countdown" then
		cancel_countdown() -- 新人默认未准备，倒计时作废
	end
	skynet.error("ROOM_ENTER", key, pid, name, #members)
	broadcast_room_state()
	return { ok = true, room_id = skynet.self(), members = member_view() }
end

local function on_ready(pid, value)
	local m = index[pid]
	if not m then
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
		end
	end)
end)
