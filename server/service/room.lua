-- 房间服务：一个房间一个实例（key 由 newservice 参数传入）。
-- 成员管理 + Ready/Countdown/Racing/Finished/Results 状态机；
-- Racing 期间 30Hz tick 调 sim_core（v2 物理 + 赛道进度 + 道具阶段），经 udp_rt 广播 v3 快照，
-- 道具事件经 kcp_rt 下行；圈/完赛/名次事件走 TCP push；比赛结束后 5s 自动回 Ready，赛末仍 offline 成员自动踢出。
local skynet = require "skynet"
local cfg = require "config"
local core = require "tickkart_core"
local track_rules = require "rules.track"
local race = require "rules.race"
local items = require "rules.items"
local replay_rules = require "rules.replay"

local key = ... -- 房间 key
local members = {} -- 数组：{ pid, name, token, ready, offline, animal }
local index = {} -- pid -> member
local state = "Ready"
local countdown_gen = 0 -- 倒计时/结算定时器代号：变化时 +1，旧定时器作废
local RACE_TRACK = "track01"
-- 回放录制（Racing 期间录 send_snapshot 产出的 blob 与 12B 事件字节；finish_race 开头落盘）
local track_hash = nil
local rec_active = false
local rec_frames = {}
local rec_events = {}
local rec_first_tick = nil
local rec_last_tick = nil
local rec_roster = nil

-- animal 白名单：成员携带的动物 ID（全房间可见；缺省/非法回退默认）
local ANIMAL_SET = {}
for _, a in ipairs(cfg.ANIMALS) do
	ANIMAL_SET[a] = true
end
local function valid_animal(a)
	if type(a) == "string" and ANIMAL_SET[a] then
		return a
	end
	return nil
end

-- ---- 赛道与数值表（启动时加载/订阅 hotfix）----
local track_blob = nil
local track_length = 0
local spawns = nil
local current_tuning = nil
local tuning_blob = nil
local track_boxes = nil -- 赛道道具箱点位（1 基，rules.track 的 item_boxes）
local current_items = nil -- 当前道具数值表（rules.items 纯数据，hotfix 订阅/更新）
local items_blob = nil -- 当前道具数值表 64B（items.pack）

-- ---- 比赛数据（1 基数组，下标 i 对应 slot=i-1）----
local karts = {} -- 1..n：KartState 同名字段表（rules.race）
local slot_input = {} -- 1..n：{ steer, throttle, brake, buttons, tick }（生效输入浮点表）
local input_buf = {} -- 1..n：64 槽输入环，索引 tk % 64：{ tick, steer, throttle, brake, buttons, valid }
local slot_consumed = {} -- 1..n：最近已消费 tick
local slot_dup = {} -- 1..n：累计「缺失重复补齐」次数
local slot_buffered = {} -- 1..n：当前环中 valid 槽数量
local slot_of = {} -- pid -> 槽位下标 1..n
local spectator = {} -- pid -> true：赛中暂离/重连观战（输入忽略直到本局结束）
local race_slots = {} -- 1..n：{ pid, name } 开赛名单快照（离场/被踢仍保留）
local abandoned = {} -- i -> true：离线/离场/被踢（不计入全员完赛，结果记 finished=false）
local finished = {} -- i -> true
local finished_order = {} -- 完赛下标顺序（固化名次）
local finish_time_ms = {} -- i -> ms
local post_finish = {} -- i -> "spectate"：完赛后选择（nil=弹窗等待自然滑行；spectate=隐藏建模并观战未完赛者）
local prev_laps = {} -- i -> 上一 tick 圈数
local last_lap_ms = {} -- i -> 最近一次过线时刻（ms）
local last_now_ms = 0 -- 最近 tick 的比赛时间（ms）
local tick_count = 0
local boxes_blob = nil -- 道具箱世界（16×16B；active 在每箱偏移 12）
local missiles_blob = nil -- 导弹世界（8×20B；active 在每槽偏移 2）
local bananas_blob = nil -- 香蕉世界（8×16B；active 在每槽偏移 2）
local prev_item_btn = {} -- i -> bool：上一 tick 道具键（buttons bit1）是否按下（边沿检测）
local next_entity_id = 1 -- 导弹/香蕉实体 id（1..255 循环）
local evt_seq = 0 -- 道具事件 seq（1..65535 循环）
local TICK_INTERVALS = { 3, 3, 4 } -- 单位 1/100s，平均 3.33 → 30Hz
local tick_idx = 1
local coasting = false -- 全员完赛滑行展示期：state 已是 Results，但继续 tick 广播快照让最后完赛者自然滑行
local coast_ticks_left = 0 -- 滑行展示期剩余 tick 数
local coast_done = nil -- 滑行展示期结束后的回调（启动 Results 停留计时）
local results_shown = false -- 本局 results_show 是否已广播（滑行期结束或最后完赛者点「继续」时广播一次，全员同时出成绩面板）

local function member_view()
	local arr = {}
	for i, m in ipairs(members) do
		arr[i] = { id = m.pid, name = m.name, ready = m.ready, offline = m.offline == true, animal = m.animal }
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

-- 全员同时显示成绩面板：滑行展示期（coast）结束或最后完赛者提前点「继续」时广播一次
local function broadcast_results_show()
	if results_shown then
		return
	end
	results_shown = true
	broadcast({ type = "results_show" })
	skynet.error("ROOM_RESULTS_SHOW", key)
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

local function reset_recording()
	rec_active, rec_frames, rec_events, rec_first_tick, rec_last_tick, rec_roster = false, {}, {}, nil, nil, nil
end

local function clear_race_data()
	karts, slot_input, slot_of, spectator = {}, {}, {}, {}
	input_buf, slot_consumed, slot_dup, slot_buffered = {}, {}, {}, {}
	race_slots, abandoned, finished, finished_order, finish_time_ms = {}, {}, {}, {}, {}
	post_finish = {}
	prev_laps, last_lap_ms = {}, {}
	tick_count, tick_idx, last_now_ms = 0, 1, 0
	coasting, coast_ticks_left, coast_done = false, 0, nil
	results_shown = false
	boxes_blob, missiles_blob, bananas_blob = nil, nil, nil
	prev_item_btn = {}
	next_entity_id, evt_seq = 1, 0
	reset_recording()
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

local function quit_room()
	reset_recording()
	skynet.send("hotfix", "lua", "unsubscribe")
	skynet.call("hotfix", "lua", "unsubscribe_items")
	skynet.send("room_mgr", "lua", "empty", key, skynet.self())
	skynet.exit()
end

-- ---- 快照 / 输入 / 30Hz tick ----

local function send_snapshot()
	local n = #karts
	-- v3 快照 = u32 tick, u8 n, n×SnapshotKart(31B 含 item), u16 box_mask,
	--            u8 n_missiles + n×SnapshotMissile(<BBfff>), u8 n_bananas + n×SnapshotBanana(<BBff>)；
	-- udp_rt 只发给已绑定 UDP 的玩家
	local charge_time = (current_tuning and current_tuning.DRIFT_CHARGE_TIME) or 1.2
	local base = string.pack("<I4B", tick_count, n) .. race.pack_snapshot_karts(karts, n, charge_time)
	-- 道具箱掩码：第 k 箱（0 基）active 字节（16B 结构偏移 12 → Lua 13）非 0 置 bit k
	local mask = 0
	if boxes_blob and track_boxes then
		for k = 1, #track_boxes do
			local off = (k - 1) * core.ITEM_BOX_SIZE
			if #boxes_blob >= off + core.ITEM_BOX_SIZE and boxes_blob:byte(off + 13) ~= 0 then
				mask = mask | (1 << (k - 1))
			end
		end
	end
	local mparts = {}
	if missiles_blob then
		for i = 0, core.ITEM_MAX_MISSILES - 1 do
			local off = i * core.ITEM_MISSILE_SIZE
			if #missiles_blob >= off + core.ITEM_MISSILE_SIZE and missiles_blob:byte(off + 3) ~= 0 then
				local id, owner = string.unpack("<BB", missiles_blob, off + 1)
				local x, z, yaw = string.unpack("<fff", missiles_blob, off + 5)
				mparts[#mparts + 1] = string.pack("<BBfff", id, owner, x, z, yaw)
			end
		end
	end
	local bparts = {}
	if bananas_blob then
		for i = 0, core.ITEM_MAX_BANANAS - 1 do
			local off = i * core.ITEM_BANANA_SIZE
			if #bananas_blob >= off + core.ITEM_BANANA_SIZE and bananas_blob:byte(off + 3) ~= 0 then
				local id, owner = string.unpack("<BB", bananas_blob, off + 1)
				local x, z = string.unpack("<ff", bananas_blob, off + 5)
				bparts[#bparts + 1] = string.pack("<BBff", id, owner, x, z)
			end
		end
	end
	local blob = base .. string.pack("<H", mask) ..
		string.pack("<B", #mparts) .. table.concat(mparts) ..
		string.pack("<B", #bparts) .. table.concat(bparts)
	if rec_active and state == "Racing" then
		rec_frames[#rec_frames + 1] = blob
		if not rec_first_tick then
			rec_first_tick = tick_count
		end
		rec_last_tick = tick_count
	end
	local pids = {}
	for i, m in ipairs(members) do
		pids[i] = m.pid
	end
	skynet.send("udp_rt", "lua", "snapshot", skynet.self(), pids, blob)
end

-- udp_rt 转发来的输入体：u8 count + count×(u32 tick, i8 steer, u8 throttle, u8 brake, u8 buttons)
-- 逐帧按 tk 写入该槽 64 槽输入环：tk 为预计消费的服务器 tick，仅接受 consumed < tk <= consumed+64；
-- 写入保留原始量化值，浮点换算留到 tick() 消费时做。
local function on_inputs(pid, body)
	local s = slot_of[pid]
	if not s then
		return -- 非本局参赛者/尚未开赛
	end
	local m = index[pid]
	if not m or m.offline or spectator[pid] or abandoned[s] then
		return -- 暂离/观战/已离场：输入忽略（车位静止）
	end
	if finished[s] then
		return -- 完赛：输入忽略（tick 内自然滑行/观战隐藏）
	end
	local count = body:byte(1)
	if not count or count < 1 or count > 8 or #body < 1 + count * 8 then
		return -- 非法帧数/截断包：整包忽略
	end
	local buf = input_buf[s]
	if not buf then
		buf = {}
		input_buf[s] = buf
	end
	local consumed = slot_consumed[s] or 0
	local pos = 2
	for _ = 1, count do
		local tk, steer, thr, brk, btn
		tk, steer, thr, brk, btn, pos = string.unpack("<I4bBBB", body, pos)
		if tk > consumed and tk <= consumed + 64 then
			local idx = tk % 64
			local cur = buf[idx]
			if not (cur and cur.valid and cur.tick > tk) then -- 旧帧不覆盖同槽更新的帧
				if not (cur and cur.valid) then
					slot_buffered[s] = (slot_buffered[s] or 0) + 1
				end
				buf[idx] = { tick = tk, steer = steer, throttle = thr, brake = brk, buttons = btn, valid = true }
			end
		end
	end
end

local tick -- 前置声明（next_tick 与其互递归）

local function next_tick()
	if state ~= "Racing" and not coasting then
		return
	end
	local iv = TICK_INTERVALS[tick_idx]
	tick_idx = tick_idx % 3 + 1
	skynet.timeout(iv, tick)
end

-- 结束流程（§7.4）：踢 offline → 结果/race_end → Results → 5s 后 Ready
-- coast_s > 0（全员完赛）：Results 状态下继续 tick 滑行展示 coast_s 秒（持续广播快照让最后完赛者自然滑行 + 看成绩弹窗），
-- 滑行结束广播 results_show（所有客户端同时出成绩面板），之后才开始停留 RESULTS_DURATION_S；
-- 最后完赛者提前点「继续」时 on_finish_action("continue") 立即广播 results_show（幂等）。
-- coast_s 缺省/0（超时等）：立即停 tick，停留 RESULTS_DURATION_S 后 Ready（与原先一致）。
local function finish_race(reason, race_time_ms, coast_s)
	-- 先落盘回放（必须在踢 offline 成员与 #members==0 判断之前：全员离线/被踢也能保存本局）
	local replay_id = nil
	if rec_active and rec_roster and #rec_frames > 0 then
		local meta = {
			tick_hz = cfg.TICK_HZ,
			n_karts = #rec_roster,
			total_laps = cfg.TOTAL_LAPS,
			start_tick = rec_first_tick,
			track_hash = track_hash,
			seed = 0,
			timeout_s = cfg.RACE_TIMEOUT_S,
			track_id = RACE_TRACK,
			room_key = key,
			roster = rec_roster,
		}
		local ok_b, bytes_or_err, build_err = pcall(replay_rules.build, meta, rec_frames, rec_events)
		if ok_b and type(bytes_or_err) == "string" then
			local ok_c, res = pcall(skynet.call, "replay", "lua", "save", bytes_or_err)
			if ok_c and type(res) == "table" and res.ok then
				replay_id = res.id
				skynet.error("ROOM_REPLAY_SAVED", "id=" .. tostring(res.id),
					"frames=" .. tostring(#rec_frames), "events=" .. tostring(#rec_events),
					"size=" .. tostring(res.size))
			else
				local code = ok_c and ((type(res) == "table" and res.code) or "BAD_RESULT") or tostring(res)
				skynet.error("ROOM_REPLAY_SAVE_FAIL", "code=" .. tostring(code))
			end
		else
			local err = ok_b and build_err or bytes_or_err
			skynet.error("ROOM_REPLAY_SAVE_FAIL", "code=BUILD_FAILED", "err=" .. tostring(err))
		end
		reset_recording()
	else
		reset_recording()
	end
	state = "Finished"
	countdown_gen = countdown_gen + 1
	results_shown = false
	-- 清空道具世界与车辆道具状态：之后 coasting 快照自然为空世界（box_mask=0、无实体），不再产生道具事件
	boxes_blob = string.rep("\0", #track_boxes * core.ITEM_BOX_SIZE)
	missiles_blob = string.rep("\0", core.MISSILE_WORLD_SIZE)
	bananas_blob = string.rep("\0", core.BANANA_WORLD_SIZE)
	for i = 1, #karts do
		karts[i].item = 0
		karts[i].spin_t = 0
		karts[i].spin_rate = 0
		karts[i].slow_t = 0
		karts[i].slow_factor = 1
	end
	prev_item_btn = {}
	-- 1) 自动踢出仍 offline 的成员（防卡人）；被踢者收不到本局 race_end
	local kicked = {}
	for _, m in ipairs(members) do
		if m.offline then
			kicked[#kicked + 1] = m
		end
	end
	for _, m in ipairs(kicked) do
		local pid = m.pid
		local s = slot_of[pid]
		if s then
			abandoned[s] = true
			slot_of[pid] = nil
		end
		spectator[pid] = nil
		remove_member(pid)
		skynet.send(pid, "lua", "room_kicked", "race_end_offline")
		skynet.error("ROOM_KICK_OFFLINE", "pid=" .. tostring(pid), "key=" .. key)
	end
	if #members == 0 then
		quit_room()
		return
	end
	-- 2) 结果表：按开赛名单全部 slot（含离场/被踢/超时未完赛）
	local results = race.build_results(race_slots, karts, finished_order, finish_time_ms, #race_slots)
	local coast = (coast_s and coast_s > 0) and coast_s or 0
	local race_end = {
		type = "race_end",
		reason = reason,
		race_time_ms = race_time_ms,
		coast_s = coast, -- 最后完赛者滑行/成绩弹窗展示期（秒）；0=直接出战绩面板
		results = results,
		replay_id = replay_id,
	}
	broadcast(race_end)
	local parts = {}
	for i, r in ipairs(results) do
		parts[i] = tostring(r.id) .. ":" .. tostring(r.rank)
	end
	skynet.error("ROOM_RACE_FINISH", "reason=" .. reason,
		"race_time_ms=" .. tostring(race_time_ms), "coast_s=" .. tostring(coast), "results=" .. table.concat(parts, ","))
	-- 3) Results 停留 RESULTS_DURATION_S 后回 Ready 并清理比赛数据
	state = "Results"
	broadcast_room_state()
	local gen = countdown_gen
	local function start_results_timer()
		skynet.timeout(cfg.RESULTS_DURATION_S * 100, function()
			if gen ~= countdown_gen or state ~= "Results" then
				return
			end
			state = "Ready"
			for _, m in ipairs(members) do
				m.ready = false
			end
			clear_race_data()
			broadcast_room_state()
			skynet.error("ROOM_RESULTS_DONE", key)
		end)
	end
	if coast > 0 then
		-- 全员完赛：先滑行展示 coast 秒（最后完赛者滑行 + 成绩弹窗「继续」），滑行结束才开始 Results 停留计时
		coasting = true
		coast_ticks_left = math.max(1, math.floor(coast * cfg.TICK_HZ + 0.5))
		coast_done = start_results_timer
		skynet.error("ROOM_COAST_START", key, "coast_s=" .. tostring(coast), "ticks=" .. tostring(coast_ticks_left))
		next_tick()
	else
		start_results_timer()
	end
end

-- 完赛未选择/观战时的零输入：不刹车不转向，靠 sim 内置 DRAG 阻力自然滑行减速
local function coast_input()
	return { steer = 0, throttle = 0, brake = 0, buttons = 0, tick = 0 }
end

-- 全员完赛后 race_time_ms 取最后完赛者用时
local function last_finish_time_ms()
	local last = finished_order[#finished_order]
	if last and finish_time_ms[last] then
		return finish_time_ms[last]
	end
	return last_now_ms
end

tick = function()
	if coasting then
		-- 全员完赛滑行展示期（state 已是 Results）：所有车零输入自然滑行，继续 30Hz 广播快照；
		-- 不再发圈/完赛/名次事件，避免滑行触线产生噪音；已完赛隐藏位保持
		local n = #karts
		local eff_inputs = {}
		for i = 1, n do
			eff_inputs[i] = coast_input()
		end
		local st = core.sim_step(race.pack_karts(karts, n), race.pack_inputs(eff_inputs, n), n,
			track_blob, tuning_blob, cfg.TICK_DT)
		local unpacked = race.unpack_karts(st, n)
		for i = 1, n do
			karts[i] = unpacked[i]
			if finished[i] then
				karts[i].flags = (karts[i].flags or 0) | 8
			end
		end
		tick_count = tick_count + 1
		local ms = math.floor(tick_count * cfg.TICK_DT * 1000 + 0.5)
		last_now_ms = ms
		send_snapshot()
		coast_ticks_left = coast_ticks_left - 1
		if coast_ticks_left <= 0 then
			coasting = false
			local done = coast_done
			coast_done = nil
			skynet.error("ROOM_COAST_DONE", key, "ms=" .. tostring(ms))
			broadcast_results_show()
			if done then
				done()
			end
			return
		end
		next_tick()
		return
	end
	if state ~= "Racing" then
		return
	end
	local n = #karts
	local ev_tick = tick_count + 1 -- 本 tick 编号（步 4 自增后与快照 tick 一致）
	local ev_list = {} -- 本 tick 道具事件（按生成顺序发送）
	local active_mask = 0
	for i = 1, n do
		if not abandoned[i] and not finished[i] then
			active_mask = active_mask | (1 << (i - 1))
		end
	end
	-- 按 tick 消费输入环（sim_step 与道具阶段之前）：命中本 tick 帧则换算生效（浮点口径与旧逻辑一致）；
	-- 缺失/迟到则沿用上一帧内容并累计 dup；非活跃槽不消费。消费不删环项、不减 buffered。
	local ev_idx = ev_tick % 64
	for i = 1, n do
		if (active_mask & (1 << (i - 1))) ~= 0 then
			local buf_i = input_buf[i]
			local entry = buf_i and buf_i[ev_idx]
			if entry and entry.valid and entry.tick == ev_tick then
				slot_input[i] = {
					steer = math.max(-1, math.min(1, entry.steer / 127)),
					throttle = entry.throttle / 255,
					brake = entry.brake / 255,
					buttons = entry.buttons,
					tick = ev_tick,
				}
			else
				slot_input[i].tick = ev_tick
				slot_dup[i] = (slot_dup[i] or 0) + 1
			end
			slot_consumed[i] = ev_tick
		end
	end
	-- 记录上一 tick 名次（rank_change 事件）并写入本 tick 的输入序号
	local old_rank = {}
	for i = 1, n do
		old_rank[i] = karts[i].rank or i
		karts[i].last_input_tick = slot_input[i].tick
	end
	-- 已完赛：零输入自然滑行（完赛即置隐藏位：他人看不到也撞不到；本人滑行期间仍可见自身，点击观战后再隐藏）
	local eff_inputs = {}
	for i = 1, n do
		if finished[i] then
			eff_inputs[i] = coast_input()
		else
			eff_inputs[i] = slot_input[i]
		end
	end
	-- 道具使用阶段（sim_step 之前，按槽升序）：活跃 + 按下边沿 + 有道具 + 未受击（香蕉失控/导弹晕眩中不可用道具）
	for i = 1, n do
		local btn = (eff_inputs[i] and eff_inputs[i].buttons) or 0
		local k = karts[i]
		if (active_mask & (1 << (i - 1))) ~= 0 and prev_item_btn[i] ~= true
			and (btn & 2) ~= 0 and (k.item or 0) ~= 0 and (k.spin_t or 0) == 0 then
			local it = k.item
			if it == items.ITEM_BOOST then
				k.item = 0
				k.drift_state = 2
				k.boost_t = current_tuning.BOOST_TIME
				k.drift_t = 0
				k.drift_dir = 0
				ev_list[#ev_list + 1] = { type = race.EVENT_ITEM_USE, slot = i - 1, a = 1, b = 0, c = 0 }
			elseif it == items.ITEM_MISSILE then
				local eid = next_entity_id
				local mnew, ok = core.items_fire_missile(missiles_blob, eid, i - 1,
					race.pack_karts(karts, n), n, active_mask, items_blob)
				if ok then -- 满 8 槽：保留道具、不耗 id、无事件
					missiles_blob = mnew
					k.item = 0
					next_entity_id = next_entity_id % 255 + 1
					-- 从新导弹槽读锁定目标：c = target + 1（0 表示无目标），供客户端给被锁定者显示红边预警
					local use_c = 0
					for s = 0, core.ITEM_MAX_MISSILES - 1 do
						local off = s * core.ITEM_MISSILE_SIZE
						if #mnew >= off + core.ITEM_MISSILE_SIZE and mnew:byte(off + 1) == eid
							and mnew:byte(off + 3) ~= 0 then
							local tgt = string.unpack("<b", mnew, off + 17)
							if tgt >= 0 then use_c = tgt + 1 end
							break
						end
					end
					ev_list[#ev_list + 1] = { type = race.EVENT_ITEM_USE, slot = i - 1, a = 2, b = eid, c = use_c }
				end
			elseif it == items.ITEM_BANANA then
				local eid = next_entity_id
				next_entity_id = next_entity_id % 255 + 1
				bananas_blob = core.items_drop_banana(bananas_blob, eid, i - 1,
					race.pack_karts(karts, n), n, items_blob)
				k.item = 0
				ev_list[#ev_list + 1] = { type = race.EVENT_ITEM_USE, slot = i - 1, a = 3, b = eid, c = 0 }
			end
		end
	end
	for i = 1, n do
		prev_item_btn[i] = (((eff_inputs[i] and eff_inputs[i].buttons) or 0) & 2) ~= 0
	end
	local st = core.sim_step(race.pack_karts(karts, n), race.pack_inputs(eff_inputs, n), n,
		track_blob, tuning_blob, cfg.TICK_DT)
	local unpacked = race.unpack_karts(st, n)
	for i = 1, n do
		karts[i] = unpacked[i]
	end

	tick_count = tick_count + 1
	local ms = math.floor(tick_count * cfg.TICK_DT * 1000 + 0.5)
	last_now_ms = ms

	-- 圈事件（已完赛不再发圈事件）
	local lap_events = race.lap_events(karts, n, race_slots, prev_laps, last_lap_ms, ms, finished)
	for _, ev in ipairs(lap_events) do
		broadcast(ev)
		skynet.error("ROOM_EVENT lap", ev.id, ev.laps_done, ev.lap_ms)
	end
	-- 完赛判定（按上一 tick 名次稳定定序）
	local finish_events = race.mark_finishes(karts, n, race_slots, finished, finished_order, finish_time_ms, ms)
	for _, ev in ipairs(finish_events) do
		broadcast(ev)
		skynet.error("ROOM_EVENT finish", ev.id, ev.rank, ev.time_ms)
	end
	-- 完赛即退出他人视野与车车碰撞：flags bit3；本人滑行特写期间仍可见自身，点击观战后自身也隐藏
	for i = 1, n do
		if finished[i] then
			karts[i].flags = (karts[i].flags or 0) | 8
		end
	end
	-- 稳定名次 + 名次变化事件
	race.rank_karts(karts, n, finished_order)
	local changes = race.rank_changes(karts, n, race_slots, old_rank)
	if #changes > 0 then
		broadcast({ type = "rank_change", changes = changes })
		local txt = {}
		for i, c in ipairs(changes) do
			txt[i] = string.format("%s:%d->%d", tostring(c.id), c.from, c.to)
		end
		skynet.error("ROOM_EVENT rank_change", table.concat(txt, ","))
	end

	-- 道具箱阶段（sim 后）：先扣冷却再拾取；用本 tick 最新名次按 DRAW 抽取道具
	local picks
	boxes_blob, picks = core.items_boxes_step(boxes_blob, #track_boxes, race.pack_karts(karts, n), n,
		active_mask, items_blob, cfg.TICK_DT)
	local pcount = picks:byte(1) or 0
	for p = 1, pcount do
		local ki, box_idx = string.unpack("<BB", picks, 2 + (p - 1) * 2)
		local idx = ki + 1
		local rank = (karts[idx] and karts[idx].rank) or idx
		local it = items.roll(current_items, rank, n)
		karts[idx].item = it
		ev_list[#ev_list + 1] = { type = race.EVENT_ITEM_GET, slot = ki, a = box_idx + 1, b = it, c = 0 }
	end
	-- 道具推进/命中阶段：导弹追踪、香蕉触发（命中即写回车辆 spin/slow 状态）
	local hits
	missiles_blob, bananas_blob, kblob, hits = core.items_advance(missiles_blob, bananas_blob,
		race.pack_karts(karts, n), n, active_mask, items_blob, cfg.TICK_DT)
	karts = race.unpack_karts(kblob, n)
	local hcount = hits:byte(1) or 0
	for h = 1, hcount do
		local source, attacker, target, eid = string.unpack("<BBBB", hits, 2 + (h - 1) * 4)
		ev_list[#ev_list + 1] = { type = race.EVENT_HIT, slot = target, a = source, b = attacker, c = eid }
	end
	-- 道具事件下行（KCP）：按生成顺序 seq 递增（1..65535 循环），离线成员不发送
	for _, ev in ipairs(ev_list) do
		evt_seq = evt_seq % 65535 + 1
		local bytes = race.pack_event(ev.type, evt_seq, ev_tick, ev.slot, ev.a, ev.b, ev.c or 0)
		if rec_active then
			rec_events[#rec_events + 1] = bytes
		end
		if ev.type == race.EVENT_ITEM_GET then
			skynet.error(string.format("ROOM_EVENT item_get slot=%d box=%d item=%d", ev.slot, ev.a, ev.b))
		elseif ev.type == race.EVENT_ITEM_USE then
			skynet.error(string.format("ROOM_EVENT item_use slot=%d item=%d entity=%d c=%d",
				ev.slot, ev.a, ev.b, ev.c or 0))
		elseif ev.type == race.EVENT_HIT then
			skynet.error(string.format("ROOM_EVENT hit slot=%d source=%d attacker=%d entity=%d",
				ev.slot, ev.a, ev.b, ev.c))
		end
		for _, m in ipairs(members) do
			if not m.offline then
				skynet.send("kcp_rt", "lua", "send", m.token, bytes)
			end
		end
	end

	-- 先广播本 tick 快照，再判断是否结束：
	-- 还有未完成者时保持 tick/快照：已完赛者自然滑行并置隐藏位（他人看不到/撞不到，本人滑行期间仍可见自身），点击观战后自身也隐藏并观战未完赛者；
	-- 最后一名活跃玩家完赛（或无活跃车）：立即广播 race_end（供最后完赛者「继续」弹战绩面板），但继续 tick 滑行 FINISH_COAST_S 秒（最后完赛者自然滑行 + 成绩弹窗），之后再进入 Results 停留计时；
	-- 超时：立即停 tick 直接出战绩面板（不滑行、无成绩弹窗）。
	send_snapshot()

	if race.all_finished(n, finished_order, abandoned) then
		finish_race("all_finished", last_finish_time_ms(), cfg.FINISH_COAST_S)
		return
	end
	if ms >= cfg.RACE_TIMEOUT_S * 1000 then
		finish_race("timeout", ms)
		return
	end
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
			return -- 已被取消/重建/人员变化
		end
		clear_race_data()
		local n = #members
		rec_frames, rec_events, rec_first_tick, rec_last_tick = {}, {}, nil, nil
		rec_roster = {}
		for i, m in ipairs(members) do
			slot_of[m.pid] = i
			race_slots[i] = { pid = m.pid, name = m.name }
			rec_roster[i] = { animal = m.animal or cfg.DEFAULT_ANIMAL, name = m.name or ("P" .. i) }
			slot_input[i] = { steer = 0, throttle = 0, brake = 0, buttons = 0, tick = 0 }
			input_buf[i] = {}
			slot_consumed[i] = 0
			slot_dup[i] = 0
			slot_buffered[i] = 0
			abandoned[i] = false
			finished[i] = false
			prev_laps[i] = 0
			last_lap_ms[i] = 0
		end
		karts = race.make_karts(spawns, track_length, n)
		boxes_blob = items.make_boxes_blob(track_boxes)
		missiles_blob = string.rep("\0", core.MISSILE_WORLD_SIZE)
		bananas_blob = string.rep("\0", core.BANANA_WORLD_SIZE)
		prev_item_btn = {}
		next_entity_id, evt_seq = 1, 0
		state = "Racing"
		rec_active = true
		skynet.error("ROOM_RACE_START", key, n)
		-- 每人一条带自己槽位号的 race_start（slot = 快照里 SnapshotKart.id = 下标-1）；
		-- 正常开赛附带当前生效 tuning（27 字段全量）；观战 race_start 不带
		for i, m in ipairs(members) do
			skynet.send(m.pid, "lua", "push", {
				type = "race_start", track = RACE_TRACK, slot = i - 1, timeout_s = cfg.RACE_TIMEOUT_S,
				tuning = current_tuning,
			})
		end
		next_tick() -- 启动 30Hz tick
	end)
end

local function on_enter(pid, name, token, animal)
	if index[pid] then -- 重复 enter（重连/重发）：幂等返回，保留房间内已存的 animal
		return { ok = true, room_id = skynet.self(), members = member_view() }
	end
	if state == "Racing" or state == "Finished" or state == "Results" then
		return { ok = false, code = "IN_RACE" }
	end
	if #members >= cfg.MAX_PLAYERS_PER_ROOM then
		return { ok = false, code = "ROOM_FULL" }
	end
	local m = {
		pid = pid, name = name, token = token, ready = false, offline = false,
		animal = valid_animal(animal) or cfg.DEFAULT_ANIMAL,
	}
	members[#members + 1] = m
	index[pid] = m
	if state == "Countdown" then
		cancel_countdown() -- 新人默认未准备，倒计时作废
	end
	skynet.error("ROOM_ENTER", key, pid, name, #members)
	broadcast_room_state()
	return { ok = true, room_id = skynet.self(), members = member_view() }
end

-- 大厅切换动物（animal 全房间可见）：仅 Ready/Countdown 允许；
-- 成功写入并广播 room_state（Countdown 中不清准备/不取消倒计时），失败返回 code 由 agent 回 error
local function on_set_animal(pid, animal)
	local m = index[pid]
	if not m then
		return { ok = false, code = "NOT_IN_ROOM" }
	end
	if state == "Racing" or state == "Finished" or state == "Results" then
		return { ok = false, code = "IN_RACE" }
	end
	local a = valid_animal(animal)
	if not a then
		return { ok = false, code = "BAD_ANIMAL" }
	end
	if m.animal ~= a then
		m.animal = a
		skynet.error("ROOM_ANIMAL", key, pid, a)
		broadcast_room_state()
	end
	return { ok = true, animal = a }
end

-- 暂离（TCP 断/UDP 5s 无包）——保留座位与槽位，取消准备；
-- 赛中：该 slot 标记 abandoned、输入清零、转观战（车位静止保留在快照中，不计入全员完赛）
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
			abandoned[s] = true
			spectator[pid] = true
			slot_input[s] = { steer = 0, throttle = 0, brake = 0, buttons = 0, tick = 0 }
			input_buf[s] = {}
			slot_consumed[s] = 0
			slot_dup[s] = 0
			slot_buffered[s] = 0
		end
	end
	broadcast_room_state()
	-- 赛中暂离后是否结束由 tick 统一判定（其余玩家完赛/离场后全员完赛即结算）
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
		-- 赛中重连：以观战身份同步画面（slot 用于认车；本局不可操作，在线到结束可收 race_end）
		if value then
			spectator[pid] = true
			local s = slot_of[pid]
			skynet.send(pid, "lua", "push", {
				type = "race_start",
				track = RACE_TRACK,
				slot = (s and (s - 1)) or -1,
				spectator = true,
				timeout_s = cfg.RACE_TIMEOUT_S,
			})
			skynet.error("ROOM_SPECTATE", key, pid)
		end
		return
	end
	if state == "Finished" or state == "Results" then
		return -- 结束后到回 Ready 前忽略 ready
	end
	m.ready = value and true or false
	if not m.ready and state == "Countdown" then
		cancel_countdown()
	end
	broadcast_room_state()
	maybe_start()
end

local function on_leave(pid)
	local m = index[pid]
	if not m then
		return
	end
	local s = slot_of[pid]
	if not remove_member(pid) then
		return
	end
	spectator[pid] = nil
	if s then
		slot_of[pid] = nil
		if state == "Racing" then
			abandoned[s] = true
		end
		if state == "Racing" or state == "Finished" or state == "Results" then
			slot_input[s] = { steer = 0, throttle = 0, brake = 0, buttons = 0, tick = 0 } -- 车位静止保留
			input_buf[s] = {}
			slot_consumed[s] = 0
			slot_dup[s] = 0
			slot_buffered[s] = 0
		end
	end
	skynet.error("ROOM_LEAVE", key, pid, #members)
	if #members == 0 then
		quit_room()
		return
	end
	if state == "Countdown" then
		cancel_countdown()
	end
	-- 赛中离场后是否结束由 tick 统一判定（全员完赛/无活跃车即结算）
	broadcast_room_state()
	maybe_start()
end

-- 完赛选择（全 2 圈后）：
--   spectate=隐藏自身建模并观战未完赛者（仅 Racing 且已完赛槽位可调用，重复下发幂等）；
--   continue=最后完赛者确认结束滑行立即查看战绩（Results 状态下已完赛成员可调用）：
--     滑行展示期内立即广播 results_show 让全员同时出成绩面板；滑行结束后下发幂等返回 ok。
local function on_finish_action(pid, action)
	local m = index[pid]
	if not m then
		return { ok = false, code = "NOT_IN_ROOM" }
	end
	if action == "continue" then
		if state ~= "Results" then
			return { ok = false, code = "NOT_RACING" }
		end
		local s = slot_of[pid]
		if not s then
			return { ok = false, code = "NOT_IN_ROOM" }
		end
		if not finished[s] then
			return { ok = false, code = "NOT_FINISHED" }
		end
		if coasting then
			broadcast_results_show()
			skynet.error("ROOM_FINISH_ACTION", key, pid, action)
		end
		return { ok = true, action = action }
	end
	if state ~= "Racing" then
		return { ok = false, code = "NOT_RACING" }
	end
	local s = slot_of[pid]
	if not s then
		return { ok = false, code = "NOT_IN_ROOM" }
	end
	if not finished[s] then
		return { ok = false, code = "NOT_FINISHED" }
	end
	if action ~= "spectate" then
		return { ok = false, code = "BAD_ACTION" }
	end
	if post_finish[s] ~= action then
		post_finish[s] = action
		spectator[pid] = true
		-- 完赛时已置隐藏位（flags bit3）；点击观战后确保保留并清零速度停在原地，本人建模随之隐藏
		karts[s].flags = (karts[s].flags or 0) | 8
		karts[s].speed = 0
		skynet.send(pid, "lua", "push", {
			type = "race_start",
			track = RACE_TRACK,
			slot = s - 1,
			spectator = true,
			timeout_s = cfg.RACE_TIMEOUT_S,
		})
		skynet.error("ROOM_SPECTATE", key, pid)
		skynet.error("ROOM_FINISH_ACTION", key, pid, action)
	end
	return { ok = true, action = action }
end

skynet.start(function()
	skynet.error("ROOM_LAUNCH", key, skynet.self())
	-- 启动加载赛道并订阅数值表（hotfix 由 main 在 room_mgr 之前启动）
	local tk = track_rules.load(RACE_TRACK)
	track_blob = tk.blob
	track_hash = replay_rules.fnv1a64(track_blob)
	track_length = tk.length
	spawns = tk.spawns
	track_boxes = tk.item_boxes
	skynet.error(string.format("TRACK_LOAD id=%s points=%d length=%.2f spawns=%d",
		RACE_TRACK, #tk.points, tk.length, #tk.spawns))
	current_tuning = skynet.call("hotfix", "lua", "subscribe")
	tuning_blob = race.pack_tuning(current_tuning)
	current_items = skynet.call("hotfix", "lua", "subscribe_items")
	items_blob = items.pack(current_items)
	skynet.dispatch("lua", function(_, _, cmd, ...)
		if cmd == "enter" then
			local pid, name, token, animal = ...
			skynet.ret(skynet.pack(on_enter(pid, name, token, animal)))
		elseif cmd == "set_animal" then
			local pid, animal = ...
			skynet.ret(skynet.pack(on_set_animal(pid, animal)))
		elseif cmd == "ready" then
			local pid, value = ...
			on_ready(pid, value)
		elseif cmd == "finish_action" then
			local pid, action = ...
			skynet.ret(skynet.pack(on_finish_action(pid, action)))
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
		elseif cmd == "tuning_update" then
			-- hotfix 推送的新数值表：下一 tick 生效（不重启房间/不断线）；并向房内成员广播
			local t = ...
			if type(t) == "table" then
				current_tuning = t
				tuning_blob = race.pack_tuning(current_tuning)
				skynet.error("ROOM_TUNING_UPDATE", key, string.format("max_speed=%g", current_tuning.MAX_SPEED))
				if #members > 0 then
					broadcast({ type = "tuning_update", tuning = current_tuning })
				end
			end
		elseif cmd == "input_stats" then
			-- 诊断/测试：返回各槽输入环状态（slot 0 基，按槽 1..n 顺序）；非 Racing 时全 0
			local active = state == "Racing"
			local slots = {}
			for i = 1, #race_slots do
				slots[i] = {
					slot = i - 1,
					consumed = (active and slot_consumed[i]) or 0,
					dup = (active and slot_dup[i]) or 0,
					buffered = (active and slot_buffered[i]) or 0,
				}
			end
			skynet.ret(skynet.pack({ slots = slots }))
		elseif cmd == "items_update" then
			-- hotfix 推送的新道具数值表：经 items.validate 校验通过才替换（下一 tick 生效）；非法值忽略
			local t = ...
			if type(t) == "table" then
				local ok, err = items.validate(t)
				if ok then
					current_items = t
					items_blob = items.pack(t)
					skynet.error("ROOM_ITEMS_UPDATE", key,
						string.format("missile_speed=%g box_respawn_s=%g", t.MISSILE_SPEED, t.BOX_RESPAWN_S))
				else
					skynet.error("ROOM_ITEMS_UPDATE_INVALID", key, tostring(err))
				end
			else
				skynet.error("ROOM_ITEMS_UPDATE_INVALID", key, "items config must be a table")
			end
		end
	end)
end)
