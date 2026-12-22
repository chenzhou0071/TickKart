-- S2 规则层：数值校验与打包、发车状态、事件与稳定名次、完赛与结果表。
-- S3：KartState 72B（道具槽/打转/减速）、31B 快照、12B 道具事件。
-- 约定：karts / race_slots / inputs / prev_laps / last_lap_ms / finished / finish_time_ms
-- 均为 1 基数组，下标 i 对应 slot = i - 1、karts[i].id = i - 1；
-- finished_order 的元素是 karts 的下标 i（1..n），不是 pid 或 slot。
local cfg = require "config"

local M = {}

M.TUNING_FIELDS = {
	"MAX_SPEED", "ACCEL", "BRAKE", "DRAG", "REVERSE_MAX_SPEED", "REVERSE_ACCEL",
	"OVERSPEED_DECEL", "TURN_RATE", "GRIP_MIN", "DRIFT_CHARGE_TIME", "DRIFT_MIN_SPEED",
	"DRIFT_MIN_STEER", "DRIFT_DECEL_START", "DRIFT_DECEL_END", "DRIFT_TURN_GAIN",
	"BOOST_TIME", "BOOST_MAX_SPEED_FACTOR", "BOOST_ACCEL", "WALL_LOSS", "WALL_COOLDOWN",
	"CAR_RADIUS", "CAR_LOSS", "TURN_SPEED_FACTOR", "DRIFT_SLIP_MAX", "DRIFT_SLIP_BUILD",
	"DRIFT_SLIP_RECOVER", "DRIFT_COUNTER_GAIN",
}

local function is_finite(v)
	return type(v) == "number" and v == v and v ~= math.huge and v ~= -math.huge
end

-- 与 simcore/src/sim.cpp tuning_valid 一致：
-- 字段齐全且为有限数；仅 DRIFT_MIN_STEER 允许为 0，其余必须 > 0；DRIFT_DECEL_END >= DRIFT_DECEL_START。
function M.validate_tuning(t)
	if type(t) ~= "table" then
		return nil, "tuning must be a table"
	end
	for _, k in ipairs(M.TUNING_FIELDS) do
		local v = t[k]
		if not is_finite(v) then
			return nil, "field " .. k .. " must be a finite number"
		end
		if k == "DRIFT_MIN_STEER" then
			if v < 0 then
				return nil, "field " .. k .. " must be >= 0"
			end
		elseif v <= 0 then
			return nil, "field " .. k .. " must be > 0"
		end
	end
	if t.DRIFT_DECEL_END < t.DRIFT_DECEL_START then
		return nil, "field DRIFT_DECEL_END must be >= DRIFT_DECEL_START"
	end
	return true
end

-- 108B：27 个 f32 按 TUNING_FIELDS 顺序打包（调用方保证已通过 validate_tuning）。
-- Lua 5.4 string.pack 不支持重复计数（<22f 会报 invalid format option），故动态生成格式串。
function M.pack_tuning(t)
	local args = {}
	local n = #M.TUNING_FIELDS
	for i = 1, n do
		args[i] = t[M.TUNING_FIELDS[i]]
	end
	return string.pack("<" .. string.rep("f", n), table.unpack(args, 1, n))
end

-- 发车初始状态：karts[i].id = i - 1，spawns[i] 来自 rules.track.load(id).spawns（1 基）。
function M.make_karts(spawns, length, n)
	local karts = {}
	for i = 1, n do
		local sp = spawns[i]
		karts[i] = {
			id = i - 1,
			x = sp.x, y = 0, z = sp.z, yaw = sp.yaw,
			speed = 0, last_input_tick = 0,
			s = sp.s / length,
			drift_t = 0, boost_t = 0, wall_cd = 0,
			laps_done = 0, next_cp = 1, rank = i, drift_state = 0, flags = 0,
			seg = 0xFFFF, drift_charge = 0, slip = 0, drift_dir = 0,
			item = 0, spin_t = 0, spin_rate = 0, slow_t = 0, slow_factor = 1,
		}
	end
	return karts
end

-- n×72B：<BfffffI4ffffBBBBBHHfbBffff（S2 55B + item/spin_t/spin_rate/slow_t/slow_factor）
function M.pack_karts(karts, n)
	local parts = {}
	for i = 1, n do
		local k = karts[i]
		parts[i] = string.pack("<BfffffI4ffffBBBBBHHfbBffff",
			k.id or (i - 1), k.x, k.y or 0, k.z, k.yaw, k.speed or 0,
			k.last_input_tick or 0, k.s or 0, k.drift_t or 0, k.boost_t or 0, k.wall_cd or 0,
			k.laps_done or 0, k.next_cp or 1, k.rank or i, k.drift_state or 0, k.flags or 0,
			k.seg or 0xFFFF, k.drift_charge or 0, k.slip or 0, k.drift_dir or 0,
			k.item or 0, k.spin_t or 0, k.spin_rate or 0, k.slow_t or 0, k.slow_factor or 1)
	end
	return table.concat(parts)
end

function M.unpack_karts(blob, n)
	local karts = {}
	for i = 1, n do
		local id, x, y, z, yaw, speed, lit, s, drift_t, boost_t, wall_cd,
			laps_done, next_cp, rank, drift_state, flags, seg, drift_charge, slip, drift_dir,
			item, spin_t, spin_rate, slow_t, slow_factor =
			string.unpack("<BfffffI4ffffBBBBBHHfbBffff", blob, (i - 1) * 72 + 1)
		karts[i] = {
			id = id, x = x, y = y, z = z, yaw = yaw, speed = speed,
			last_input_tick = lit, s = s, drift_t = drift_t, boost_t = boost_t, wall_cd = wall_cd,
			laps_done = laps_done, next_cp = next_cp, rank = rank,
			drift_state = drift_state, flags = flags, seg = seg, drift_charge = drift_charge,
			slip = slip, drift_dir = drift_dir,
			item = item, spin_t = spin_t, spin_rate = spin_rate, slow_t = slow_t, slow_factor = slow_factor,
		}
	end
	return karts
end

-- n×13B：<fffB（inputs[i] = {steer, throttle, brake, buttons}）
function M.pack_inputs(inputs, n)
	local parts = {}
	for i = 1, n do
		local inp = inputs[i]
		parts[i] = string.pack("<fffB", inp.steer or 0, inp.throttle or 0, inp.brake or 0, inp.buttons or 0)
	end
	return table.concat(parts)
end

-- 集气槽总进度量化到 0..255：已存槽(drift_charge/65535) + 本次蓄力(drift_t/charge_time，仅 DriftCharging)，clamp 0..1；Boost 态固定 0
local function charge_byte(k, charge_time)
	local state = k.drift_state or 0
	if state == 2 then
		return 0
	end
	local r = (k.drift_charge or 0) / 65535
	if state == 1 then
		r = r + (k.drift_t or 0) / charge_time
	end
	if r < 0 then r = 0 elseif r > 1 then r = 1 end
	return math.floor(r * 255 + 0.5)
end

-- n×31B：<BfffffI4BBBBBB（不含外层 u32 tick + u8 n）；charge_time 缺省 1.2 与默认 tuning 一致
-- flags 写入前重算 bit4/bit5/bit6：spin_t>0 → 0x10（香蕉失控），slow_t>0 → 0x20（减速），
-- spin_t<0 → 0x40（导弹晕眩）；命中当 tick 快照即时带位
function M.pack_snapshot_karts(karts, n, charge_time)
	charge_time = charge_time or 1.2
	local parts = {}
	for i = 1, n do
		local k = karts[i]
		local fl = (k.flags or 0) & ~0x70
		local spin_t = k.spin_t or 0
		if spin_t > 0 then fl = fl | 0x10 end
		if (k.slow_t or 0) > 0 then fl = fl | 0x20 end
		if spin_t < 0 then fl = fl | 0x40 end
		parts[i] = string.pack("<BfffffI4BBBBBB",
			k.id or (i - 1), k.x, k.y or 0, k.z, k.yaw, k.speed or 0,
			k.last_input_tick or 0, k.laps_done or 0, k.rank or i, k.drift_state or 0, fl,
			charge_byte(k, charge_time), k.item or 0)
	end
	return table.concat(parts)
end

-- 道具事件类型（与 protocol.h TC_EVT_* 一致）
M.EVENT_ITEM_GET = 1
M.EVENT_ITEM_USE = 2
M.EVENT_HIT = 3

-- 12B：<BBBBHI4BB（type, a, b, c, seq(u16), tick(u32), slot, pad=0）；seq 取 seq % 65536
function M.pack_event(ev_type, seq, tick, slot, a, b, c)
	return string.pack("<BBBBHI4BB", ev_type, a, b, c, seq % 65536, tick, slot, 0)
end

-- 圈事件：laps_done 相对上一 tick 增加时发 {type="lap", id=pid, laps_done, lap_ms}，
-- 并同步更新 prev_laps / last_lap_ms（重复调用不重复发事件）；
-- finished[i] 为 true 的槽位（完赛后继续跑）不再发圈事件，但 prev_laps 仍同步更新。
function M.lap_events(karts, n, race_slots, prev_laps, last_lap_ms, now_ms, finished)
	local events = {}
	for i = 1, n do
		local cur = karts[i].laps_done or 0
		local prev = prev_laps[i] or 0
		if cur > prev and not (finished and finished[i]) then
			local last = last_lap_ms[i] or 0
			events[#events + 1] = {
				type = "lap", id = race_slots[i].pid, laps_done = cur, lap_ms = now_ms - last,
			}
			last_lap_ms[i] = now_ms
		end
		prev_laps[i] = cur
	end
	return events
end

-- 完赛判定：按上一 tick 名次升序遍历（同 tick 多车达到 TOTAL_LAPS 时顺序稳定），
-- 标记 finished、追加 finished_order、记录 finish_time_ms 并发 finish 事件。
function M.mark_finishes(karts, n, race_slots, finished, finished_order, finish_time_ms, now_ms)
	local idx = {}
	for i = 1, n do idx[i] = i end
	table.sort(idx, function(a, b)
		local ra, rb = karts[a].rank or a, karts[b].rank or b
		if ra ~= rb then return ra < rb end
		return a < b
	end)
	local events = {}
	for _, i in ipairs(idx) do
		if not finished[i] and (karts[i].laps_done or 0) >= cfg.TOTAL_LAPS then
			finished[i] = true
			finished_order[#finished_order + 1] = i
			local rank = #finished_order
			finish_time_ms[i] = now_ms
			events[#events + 1] = {
				type = "finish", id = race_slots[i].pid, rank = rank, time_ms = now_ms,
			}
		end
	end
	return events
end

-- 稳定名次：finished_order 固化在前；其余按 (laps_done + s) 降序、上一 tick 名次升序、下标升序；
-- 写回 karts[i].rank = 1..n 并返回下标顺序。
function M.rank_karts(karts, n, finished_order)
	local used = {}
	local order = {}
	for _, i in ipairs(finished_order) do
		if not used[i] and i >= 1 and i <= n then
			used[i] = true
			order[#order + 1] = i
		end
	end
	local rest = {}
	for i = 1, n do
		if not used[i] then
			rest[#rest + 1] = {
				i = i,
				progress = (karts[i].laps_done or 0) + (karts[i].s or 0),
				prev = karts[i].rank or i,
			}
		end
	end
	table.sort(rest, function(a, b)
		if a.progress ~= b.progress then return a.progress > b.progress end
		if a.prev ~= b.prev then return a.prev < b.prev end
		return a.i < b.i
	end)
	for _, r in ipairs(rest) do
		order[#order + 1] = r.i
	end
	for rank, i in ipairs(order) do
		karts[i].rank = rank
	end
	return order
end

-- 名次变化事件：old_rank[i] 为上一 tick 名次，只列变化项并按 to 升序。
function M.rank_changes(karts, n, race_slots, old_rank)
	local changes = {}
	for i = 1, n do
		local from = old_rank[i]
		local to = karts[i].rank or i
		if from ~= nil and from ~= to then
			changes[#changes + 1] = { id = race_slots[i].pid, from = from, to = to }
		end
	end
	table.sort(changes, function(a, b)
		if a.to ~= b.to then return a.to < b.to end
		return a.id < b.id
	end)
	return changes
end

-- 结束条件：除 abandoned[i] 外的车全部完赛（无活跃车时返回 true）。
function M.all_finished(n, finished_order, abandoned)
	local done = {}
	for _, i in ipairs(finished_order) do done[i] = true end
	for i = 1, n do
		if not done[i] and not (abandoned and abandoned[i]) then
			return false
		end
	end
	return true
end

-- 结果表：全部参赛槽位（含离场/超时未完赛）；按最终 rank 升序；未完赛 time_ms=0、finished=false。
-- laps 封顶 TOTAL_LAPS（完赛后继续跑过线不会出现 4、5 圈）。
function M.build_results(race_slots, karts, finished_order, finish_time_ms, n)
	local done = {}
	for _, i in ipairs(finished_order) do done[i] = true end
	local results = {}
	for i = 1, n do
		local slot = race_slots[i] or {}
		local k = karts[i] or {}
		local is_fin = done[i] == true
		local laps = k.laps_done or 0
		if laps > cfg.TOTAL_LAPS then
			laps = cfg.TOTAL_LAPS
		end
		results[#results + 1] = {
			id = slot.pid, name = slot.name or "", rank = k.rank or i,
			laps = laps,
			time_ms = is_fin and (finish_time_ms[i] or 0) or 0,
			finished = is_fin,
		}
	end
	table.sort(results, function(a, b)
		if a.rank ~= b.rank then return a.rank < b.rank end
		return (a.id or 0) < (b.id or 0)
	end)
	return results
end

return M
