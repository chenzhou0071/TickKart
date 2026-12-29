-- S5 回放测试（Task 2 段：纯格式模块 rules.replay + replay 存储服务）。
-- 运行于单一 skynet 进程：全程只创建一个 replay 服务实例（同名二次注册会断言崩溃），
-- 因此启动扫描所需的 fixture 必须在启动 replay 服务之前铺到临时目录。
local skynet = require "skynet"
local rules = require "rules.replay"
local track_rules = require "rules.track"
local items_mod = require "rules.items"
local race_rules = require "rules.race"
local cfg = require "config"

local function set_u8(s, pos, v)
	return s:sub(1, pos - 1) .. string.char(v) .. s:sub(pos + 1)
end

local function set_u16(s, pos, v)
	return s:sub(1, pos - 1) .. string.pack("<H", v) .. s:sub(pos + 2)
end

local function set_u32(s, pos, v)
	return s:sub(1, pos - 1) .. string.pack("<I4", v) .. s:sub(pos + 4)
end

-- 1 车 0 实体 v4 快照 payload = 40B：<I4B> + <BfffffI4BBBBBB> + <HB> + <B>
local function small_payload(tick)
	local kart = string.pack("<BfffffI4BBBBBB", 0, 1.5, 0.0, -2.5, 0.25, 3.0, tick, 0, 1, 0, 0, 0, 0)
	return string.pack("<I4B", tick, 1) .. kart .. string.pack("<HB", 0, 0) .. string.pack("<B", 0)
end

-- 4 车 payload：无实体 133B；nm 导弹 + nb 香蕉时 9+31*4+14*nm+10*nb
local function make_payload4(tick, nm, nb)
	local parts = { string.pack("<I4B", tick, 4) }
	for i = 0, 3 do
		parts[#parts + 1] = string.pack("<BfffffI4BBBBBB",
			i, i * 1.5, 0.0, -i * 2.5, 0.1 * i, 5.0 + i, tick, 0, i + 1, 0, 0, 0, 0)
	end
	parts[#parts + 1] = string.pack("<HB", 0x0005, nm)
	for k = 1, nm do
		parts[#parts + 1] = string.pack("<BBfff", k, k - 1, 10.0 + k, -3.0 * k, 0.5 * k)
	end
	parts[#parts + 1] = string.pack("<B", nb)
	for k = 1, nb do
		parts[#parts + 1] = string.pack("<BBff", 100 + k, k - 1, -4.0 - k, 7.5 + k)
	end
	return table.concat(parts)
end

local function small_meta(start_tick)
	return {
		tick_hz = 30,
		n_karts = 1,
		total_laps = 2,
		start_tick = start_tick,
		track_hash = rules.fnv1a64("blob"),
		seed = 0,
		timeout_s = 240,
		track_id = "track01",
		room_key = "k1",
		roster = { { animal = "fika", name = "A" } },
	}
end

-- 1 车 2 帧 1 事件的小回放：header 55 + 2*(2+40) + 12 + 16 = 167B
local function small_replay(start_tick)
	local frames = { small_payload(start_tick), small_payload(start_tick + 1) }
	local events = { string.pack("<BBBBHI4BB", 1, 0, 1, 0, 1, start_tick, 0, 0) }
	local bytes, err = rules.build(small_meta(start_tick), frames, events)
	assert(bytes ~= nil, "small build failed: " .. tostring(err))
	assert(#bytes == 167, "small replay size " .. tostring(#bytes))
	return bytes
end

local function frame_offsets(bytes, header_size, frame_count)
	local offs = {}
	local pos = header_size + 1
	for i = 1, frame_count do
		local plen = string.unpack("<H", bytes, pos)
		offs[i] = { len_pos = pos, payload_pos = pos + 2, plen = plen }
		pos = pos + 2 + plen
	end
	return offs, pos
end

local function write_file(path, data)
	local f = assert(io.open(path, "wb"))
	assert(f:write(data))
	assert(f:close())
end

local function exists(path)
	local f = io.open(path, "rb")
	if f then
		f:close()
		return true
	end
	return false
end

local function dir_names(path)
	local p = assert(io.popen("ls -1A -- '" .. path .. "'"))
	local names = {}
	for line in p:lines() do
		if line ~= "" then
			names[#names + 1] = line
		end
	end
	p:close()
	return names
end

local function count_suffix(path, suffix)
	local n = 0
	for _, name in ipairs(dir_names(path)) do
		if name:sub(-#suffix) == suffix then
			n = n + 1
		end
	end
	return n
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

local function run_pure_tests()
	-- 1) FNV-1a 64 黄金向量与位模式
	local h_empty = rules.fnv1a64("")
	assert(h_empty == 0xcbf29ce484222325, "fnv empty value")
	assert(string.pack("<i8", h_empty) ==
		string.char(0x25, 0x23, 0x22, 0x84, 0xe4, 0x9c, 0xf2, 0xcb), "fnv empty bits")
	local h_num = rules.fnv1a64("123456789")
	assert(h_num == 0x06d5573923c6cdfc, "fnv golden value")
	assert(string.pack("<i8", h_num) ==
		string.char(0xfc, 0xcd, 0xc6, 0x23, 0x39, 0x57, 0xd5, 0x06), "fnv golden bits")
	assert(rules.fnv1a64("a") == 0xaf63dc4c8601ec8c, "fnv a")
	assert(rules.fnv1a64("foobar") == 0x85944171f73967e8, "fnv foobar")
	local function fnv_ref(s)
		local h = 0xcbf29ce484222325
		for i = 1, #s do
			h = (h ~ s:byte(i)) * 0x100000001b3
		end
		return h
	end
	local sample = "tickkart replay 测试"
	assert(rules.fnv1a64(sample) == fnv_ref(sample), "fnv sample")

	-- 2) 4 车 3 帧 2 事件往返（含 UTF-8 昵称与 2 导弹 1 香蕉帧）
	local meta4 = {
		tick_hz = 30,
		n_karts = 4,
		total_laps = 2,
		start_tick = 500,
		track_hash = rules.fnv1a64("track-blob"),
		seed = 0,
		timeout_s = 240,
		track_id = "track01",
		room_key = "r1",
		roster = {
			{ animal = "fika", name = "A" },
			{ animal = "mimi", name = "B" },
			{ animal = "mochi", name = "C" },
			{ animal = "pudding", name = "小四" },
		},
	}
	local frames4 = { make_payload4(500, 0, 0), make_payload4(501, 0, 0), make_payload4(502, 2, 1) }
	assert(#frames4[1] == 133 and #frames4[2] == 133 and #frames4[3] == 171, "payload sizes")
	local events4 = {
		string.pack("<BBBBHI4BB", 1, 1, 2, 0, 1, 500, 0, 0),
		string.pack("<BBBBHI4BB", 2, 2, 1, 0, 2, 501, 1, 0),
	}
	local bytes4, err4 = rules.build(meta4, frames4, events4)
	assert(bytes4 ~= nil, "build4 failed: " .. tostring(err4))
	local bytes4_same = rules.build(meta4, frames4, events4)
	assert(bytes4 == bytes4_same, "build must be deterministic")
	local pm, perr = rules.parse_meta(bytes4)
	assert(pm ~= nil, "parse4 failed: " .. tostring(perr))
	assert(pm.version == 1 and pm.header_size == 88 and pm.tick_hz == 30, "header basic")
	assert(pm.n_karts == 4 and pm.total_laps == 2 and pm.reserved == 0, "header counts")
	assert(pm.start_tick == 500 and pm.track_hash == meta4.track_hash and pm.seed == 0 and pm.timeout_s == 240,
		"header tick/hash/seed/timeout")
	assert(pm.track_id == "track01" and pm.room_key == "r1", "header ids")
	assert(#pm.roster == 4, "roster count")
	for i = 1, 4 do
		assert(pm.roster[i].animal == meta4.roster[i].animal, "roster animal " .. i)
		assert(pm.roster[i].name == meta4.roster[i].name, "roster name " .. i)
	end
	assert(pm.roster[4].name == "小四" and #pm.roster[4].name == 6, "utf8 name bytes")
	assert(pm.frame_count == 3 and pm.event_count == 2 and pm.end_tick == 502 and pm.size == #bytes4,
		"meta footer fields")
	local fc, ec, et, fm, fend = string.unpack("<I4I4I4c4", bytes4, #bytes4 - 15)
	assert(fc == 3 and ec == 2 and et == 502 and fm == "TKRE" and fend == #bytes4 + 1, "footer bytes")
	local foffs, after_frames = frame_offsets(bytes4, pm.header_size, 3)
	local frames_bytes = 0
	for i = 1, 3 do
		frames_bytes = frames_bytes + 2 + foffs[i].plen
	end
	assert(after_frames - 1 == pm.header_size + frames_bytes, "frame walk end")
	assert(#bytes4 == pm.header_size + frames_bytes + 2 * 12 + 16, "size formula")
	assert(bytes4:sub(after_frames, after_frames + 11) == events4[1], "event1 bytes")
	assert(bytes4:sub(after_frames + 12, after_frames + 23) == events4[2], "event2 bytes")
	local bytes_noev, err_noev = rules.build(meta4, frames4, nil)
	assert(bytes_noev ~= nil, "build no events failed: " .. tostring(err_noev))
	local pm_noev, pne_err = rules.parse_meta(bytes_noev)
	assert(pm_noev ~= nil and pm_noev.event_count == 0, "parse no events: " .. tostring(pne_err))

	-- 3) parse_meta 拒绝路径（每次只破坏一项）
	local function expect_reject(bad, what)
		local ok, meta, err = pcall(rules.parse_meta, bad)
		assert(ok, "parse_meta threw for " .. what .. ": " .. tostring(meta))
		assert(meta == nil, "expected reject for " .. what)
		assert(type(err) == "string" and #err > 0, "missing err for " .. what)
	end
	local footer_pos = #bytes4 - 15 -- footer 起始（1 基）
	expect_reject(nil, "nil bytes")
	expect_reject(123, "non-string bytes")
	expect_reject("garbage", "garbage")
	expect_reject(bytes4:sub(1, 53), "too short")
	expect_reject("XKR1" .. bytes4:sub(5), "bad magic")
	expect_reject(set_u16(bytes4, 5, 2), "version 2")
	expect_reject(set_u8(bytes4, 9, 15), "tick_hz 15")
	expect_reject(set_u8(bytes4, 11, 0), "total_laps 0")
	expect_reject(set_u16(bytes4, 7, 37), "header_size < 38")
	expect_reject(set_u16(bytes4, 7, #bytes4 - 15), "header_size > len-16")
	expect_reject(set_u8(bytes4, 10, 0), "n_karts 0")
	expect_reject(set_u8(bytes4, 10, 5), "n_karts 5")
	expect_reject(set_u16(bytes4, 35, 0), "track_id_len 0")
	expect_reject(set_u8(bytes4, 48, 0), "animal_len 0")
	expect_reject(set_u8(bytes4, 48, 33), "animal_len 33")
	expect_reject(set_u16(bytes4, 53, 65), "name_len 65")
	expect_reject(set_u16(bytes4, 53, 64), "roster name overflow")
	expect_reject(set_u16(bytes4, 7, 89), "roster end < header_size")
	expect_reject(set_u16(bytes4, 7, 87), "roster end > header_size")
	expect_reject(bytes4:sub(1, #bytes4 - 4) .. "XXXX", "bad footer magic")
	expect_reject(set_u32(bytes4, footer_pos, 0), "frame_count 0")
	expect_reject(set_u32(bytes4, footer_pos + 8, 499), "end_tick < start_tick")
	expect_reject(set_u32(bytes4, footer_pos + 8, 503), "end_tick mismatch")
	expect_reject(set_u32(bytes4, footer_pos + 4, 0x01000000), "event_count overflow")
	expect_reject(set_u16(bytes4, foffs[1].len_pos, foffs[1].plen + 1), "payload_len +1")
	expect_reject(set_u16(bytes4, foffs[1].len_pos, foffs[1].plen - 1), "payload_len -1")
	expect_reject(set_u8(bytes4, foffs[1].payload_pos + 4, 3), "payload n != n_karts")
	expect_reject(set_u32(bytes4, foffs[2].payload_pos, 503), "frame tick non-contiguous")
	expect_reject(set_u32(bytes4, foffs[1].payload_pos, 499), "first frame tick != start_tick")
	expect_reject(set_u32(bytes4, foffs[3].payload_pos, 503), "last frame tick != end_tick")
	do
		local p = foffs[2].payload_pos + 10
		expect_reject(bytes4:sub(1, p - 1) .. bytes4:sub(p + 1), "frame region truncate")
	end
	do
		local extra = bytes4:sub(1, after_frames - 1) .. "\0" .. bytes4:sub(after_frames)
		expect_reject(extra, "frame region trailing byte")
	end
	do
		local p = after_frames + 5
		expect_reject(bytes4:sub(1, p - 1) .. bytes4:sub(p + 1), "event region incomplete")
	end

	-- 4) build 非法输入
	local function expect_build_reject(meta, frames, events, what)
		local ok, bytes, err = pcall(rules.build, meta, frames, events)
		assert(ok, "build threw for " .. what .. ": " .. tostring(bytes))
		assert(bytes == nil, "expected build reject for " .. what)
		assert(type(err) == "string" and #err > 0, "missing build err for " .. what)
	end
	local function copy(t)
		local o = {}
		for k, v in pairs(t) do
			o[k] = v
		end
		return o
	end
	expect_build_reject(nil, frames4, events4, "nil meta")
	expect_build_reject(meta4, {}, events4, "no frames")
	expect_build_reject(meta4, { "short", frames4[2], frames4[3] }, events4, "short frame")
	expect_build_reject(meta4, { frames4[1]:sub(1, 132), frames4[2], frames4[3] }, events4, "frame len mismatch")
	local m_bad_roster = copy(meta4)
	m_bad_roster.roster = { meta4.roster[1], meta4.roster[2], meta4.roster[3] }
	expect_build_reject(m_bad_roster, frames4, events4, "roster count mismatch")
	local m_bad_animal = copy(meta4)
	m_bad_animal.roster = { { animal = "", name = "A" }, meta4.roster[2], meta4.roster[3], meta4.roster[4] }
	expect_build_reject(m_bad_animal, frames4, events4, "empty animal")
	local m_bad_name = copy(meta4)
	m_bad_name.roster = { { animal = "fika", name = string.rep("x", 65) }, meta4.roster[2], meta4.roster[3], meta4.roster[4] }
	expect_build_reject(m_bad_name, frames4, events4, "name too long")
	expect_build_reject(meta4, frames4, { "bad" }, "bad event length")
	expect_build_reject(meta4, frames4, "events", "events not table")
	expect_build_reject(meta4, { frames4[1], make_payload4(503, 0, 0), frames4[3] }, events4, "frame tick mismatch")
	local m_bad_n = copy(meta4)
	m_bad_n.n_karts = 5
	expect_build_reject(m_bad_n, frames4, events4, "n_karts 5")
	local m_bad_start = copy(meta4)
	m_bad_start.start_tick = 0xFFFFFFFE
	expect_build_reject(m_bad_start, frames4, events4, "start_tick overflow")
end

skynet.start(function()
	run_pure_tests()

	-- 收集 stub 回调（room 集成段用）
	local stub_ready = {}
	local kcp_events = {} -- token -> { 12B bytes, ... }
	local snaps_by_room = {} -- room_addr -> { by_tick = {[tick]=blob}, count, max_tick }
	local captured_push = {} -- pid -> { msg, ... }
	local hotfix_unsub = {}
	local room_empty_key = nil
	skynet.dispatch("lua", function(_, _, cmd, ...)
		if cmd == "stub_ready" then
			local name = ...
			stub_ready[name] = (stub_ready[name] or 0) + 1
		elseif cmd == "kcp_send" then
			local th, bytes = ...
			local list = kcp_events[th]
			if not list then
				list = {}
				kcp_events[th] = list
			end
			list[#list + 1] = bytes
		elseif cmd == "udp_snapshot" then
			local room_addr, blob = ...
			local tick = string.unpack("<I4", blob, 1)
			local rb = snaps_by_room[room_addr]
			if not rb then
				rb = { by_tick = {}, count = 0, max_tick = -1 }
				snaps_by_room[room_addr] = rb
			end
			rb.by_tick[tick] = blob
			rb.count = rb.count + 1
			if tick > rb.max_tick then
				rb.max_tick = tick
			end
		elseif cmd == "captured_push" then
			local pid, msg = ...
			local list = captured_push[pid]
			if not list then
				list = {}
				captured_push[pid] = list
			end
			list[#list + 1] = msg
		elseif cmd == "hotfix_unsub" then
			local which = ...
			hotfix_unsub[which] = (hotfix_unsub[which] or 0) + 1
		elseif cmd == "room_empty" then
			local k = ...
			room_empty_key = k
		end
	end)

	-- 准备启动扫描 fixture（必须在创建 replay 服务之前）
	local tmpdir = "/tmp/tickkart_replay_test_" .. tostring(os.time()) .. "_" .. tostring(math.random(1000, 9999))
	assert(os.execute("mkdir -p '" .. tmpdir .. "'"))
	local fixture = small_replay(100)
	assert(#fixture == 167, "fixture size " .. tostring(#fixture))
	write_file(tmpdir .. "/r1700000001_0001.tkr", fixture)
	write_file(tmpdir .. "/bad_corrupt.tkr", "garbage")
	write_file(tmpdir .. "/stale.tkr.tmp", "x")

	-- 全程唯一 replay 服务实例（覆盖 max_bytes=1200、list_max=3）
	skynet.newservice("replay", tmpdir, 1200, 3)
	skynet.sleep(50)

	local function call(...)
		return skynet.call("replay", "lua", ...)
	end

	local function match_id(id)
		return type(id) == "string" and id:match("^r%d+_%d%d%d%d$") ~= nil
	end

	local function read_all_svc(id, expected_size)
		local st = call("stat", id)
		assert(type(st) == "table" and st.ok == true and st.size == expected_size,
			"stat " .. tostring(id) .. " size=" .. tostring(st and st.size))
		local parts = {}
		local offset = 0
		while offset < st.size do
			local want = math.min(32768, st.size - offset)
			local res = call("read_chunk", id, offset, want)
			assert(type(res) == "table" and res.ok == true,
				"read_chunk failed at " .. offset .. " code=" .. tostring(res and res.code))
			assert(type(res.data) == "string" and #res.data == want, "chunk data length")
			assert(res.size == st.size, "chunk size field")
			parts[#parts + 1] = res.data
			offset = offset + #res.data
		end
		return table.concat(parts)
	end

	-- 1) 启动扫描结果：stale.tkr.tmp 被清、坏文件跳过、唯一合法 fixture 入索引
	assert(not exists(tmpdir .. "/stale.tkr.tmp"), "stale .tmp must be removed")
	assert(exists(tmpdir .. "/bad_corrupt.tkr"), "corrupt .tkr must be skipped, not deleted")
	local l0 = call("list")
	assert(type(l0) == "table" and type(l0.items) == "table" and #l0.items == 1, "startup list count")
	local item0 = l0.items[1]
	assert(item0.id == "r1700000001_0001", "fixture id")
	assert(item0.time == 1700000001, "fixture time " .. tostring(item0.time))
	assert(item0.room == "k1" and item0.track == "track01", "fixture room/track")
	assert(type(item0.players) == "table" and #item0.players == 1 and item0.players[1] == "A", "fixture players")
	assert(item0.duration_ms == 67, "fixture duration_ms " .. tostring(item0.duration_ms))
	assert(item0.size == 167 and item0.frames == 2 and item0.events == 1, "fixture sizes")
	assert(item0.path == nil, "list item must not expose path")
	assert(read_all_svc("r1700000001_0001", 167) == fixture, "fixture read back")
	-- 坏文件确认未被服务删除后由测试自身清理，后续磁盘 .tkr 计数只含有效回放
	assert(os.remove(tmpdir .. "/bad_corrupt.tkr"))

	-- 2) save 合法小回放 + list/stat/read_chunk 往返
	local sbytes = small_replay(200)
	local sres = call("save", sbytes)
	assert(type(sres) == "table" and sres.ok == true and sres.size == 167, "save ok")
	assert(match_id(sres.id), "save id format " .. tostring(sres.id))
	local id1 = sres.id
	local l1 = call("list")
	assert(#l1.items >= 1 and l1.items[1].id == id1, "newest item first")
	assert(read_all_svc(id1, 167) == sbytes, "saved bytes read back")

	-- 3) read_chunk 边界
	local c_eof = call("read_chunk", id1, 100, 100)
	assert(c_eof.ok == true and #c_eof.data == 67 and c_eof.data == sbytes:sub(101), "EOF truncate")
	local c_full = call("read_chunk", id1, 0, 32768)
	assert(c_full.ok == true and #c_full.data == 167 and c_full.data == sbytes, "full chunk read")
	local function expect_chunk(code, ...)
		local r = call("read_chunk", ...)
		assert(type(r) == "table" and r.ok == false and r.code == code,
			"expected " .. code .. " got " .. tostring(r and r.code))
	end
	expect_chunk("BAD_ARGS", id1, 167, 1)
	expect_chunk("BAD_ARGS", id1, -1, 1)
	expect_chunk("BAD_ARGS", id1, 0, 0)
	expect_chunk("BAD_ARGS", id1, 0, 32769)
	expect_chunk("BAD_ARGS", id1, 0.5, 1)
	expect_chunk("BAD_ARGS", "../x", 0, 1)
	expect_chunk("BAD_ARGS", 123, 0, 1)
	expect_chunk("REPLAY_NOT_FOUND", "r9999999999_0001", 0, 1)
	local s_nope = call("stat", "nope")
	assert(s_nope.ok == false and s_nope.code == "REPLAY_NOT_FOUND", "stat missing")
	local s_bad = call("stat", "../x")
	assert(s_bad.ok == false and s_bad.code == "REPLAY_NOT_FOUND", "stat bad id")
	local u = skynet.call("replay", "lua", "no_such_cmd")
	assert(u.ok == false and u.code == "UNKNOWN_CMD", "unknown cmd")

	-- 4) save 坏字节：返回 BAD_REPLAY 且不产生文件
	local before_tkr = count_suffix(tmpdir, ".tkr")
	local before_tmp = count_suffix(tmpdir, ".tmp")
	local b1 = call("save", "garbage")
	assert(b1.ok == false and b1.code == "BAD_REPLAY", "save garbage")
	local b2 = call("save", 123)
	assert(b2.ok == false and b2.code == "BAD_REPLAY", "save non-string")
	local b3 = call("save")
	assert(b3.ok == false and b3.code == "BAD_REPLAY", "save nil")
	assert(count_suffix(tmpdir, ".tkr") == before_tkr and count_suffix(tmpdir, ".tmp") == before_tmp,
		"bad save must not touch files")

	-- 5) 再 save 3 份：共 5 条（fixture + 4 保存），list 截断为 3 且 time/id 降序
	local saved = { id1 }
	local last_id = id1
	for i = 1, 3 do
		local r = call("save", small_replay(300 + i * 10))
		assert(r.ok == true and r.size == 167 and match_id(r.id), "save batch " .. i)
		saved[#saved + 1] = r.id
		last_id = r.id
	end
	local l2 = call("list")
	assert(#l2.items == 3, "list_max=3 got " .. tostring(#l2.items))
	assert(l2.items[1].id == last_id, "list first must be last saved")
	for i = 1, #l2.items - 1 do
		local a, b = l2.items[i], l2.items[i + 1]
		assert(a.time > b.time or (a.time == b.time and a.id > b.id), "list order at " .. i)
	end
	assert(count_suffix(tmpdir, ".tkr") == 5, "5 tkr files after 5 saves")

	-- 6) 小上限裁剪：7 文件 1169B <= 1200 不删；第 8 个 1336 > 1200 删最旧 fixture
	local r6 = call("save", small_replay(400))
	local r7 = call("save", small_replay(410))
	assert(r6.ok == true and r7.ok == true, "save 6/7")
	saved[#saved + 1] = r6.id
	saved[#saved + 1] = r7.id
	assert(count_suffix(tmpdir, ".tkr") == 7, "7 tkr files under cap")
	assert(count_suffix(tmpdir, ".tmp") == 0, "no tmp files after saves")
	assert(call("stat", "r1700000001_0001").ok == true, "oldest fixture kept when under cap")
	local r8 = call("save", small_replay(420))
	assert(r8.ok == true, "save 8")
	saved[#saved + 1] = r8.id
	local fx_stat = call("stat", "r1700000001_0001")
	assert(fx_stat.ok == false and fx_stat.code == "REPLAY_NOT_FOUND", "oldest fixture must be pruned")
	assert(not exists(tmpdir .. "/r1700000001_0001.tkr"), "pruned fixture file removed")
	assert(count_suffix(tmpdir, ".tkr") == 7, "disk back to 7 tkr files")
	local total_small = 0
	for _, id in ipairs(saved) do
		local st = call("stat", id)
		assert(st.ok == true and st.size == 167, "remaining replay " .. id)
		total_small = total_small + st.size
	end
	assert(total_small == 1169, "remaining index total " .. tostring(total_small))

	-- 7) 单文件超上限仅留最新：4 车 20 帧无事件 2795B
	local big_meta = {
		tick_hz = 30,
		n_karts = 4,
		total_laps = 2,
		start_tick = 900,
		track_hash = rules.fnv1a64("track-blob"),
		seed = 0,
		timeout_s = 240,
		track_id = "track01",
		room_key = "k1",
		roster = {
			{ animal = "fika", name = "A" },
			{ animal = "mimi", name = "B" },
			{ animal = "fika", name = "C" },
			{ animal = "mimi", name = "D" },
		},
	}
	local big_frames = {}
	for i = 1, 20 do
		big_frames[i] = make_payload4(900 + i - 1, 0, 0)
	end
	local big_bytes, big_err = rules.build(big_meta, big_frames, nil)
	assert(big_bytes ~= nil, "big build failed: " .. tostring(big_err))
	assert(#big_bytes == 2795, "big replay size " .. tostring(#big_bytes))
	local rb = call("save", big_bytes)
	assert(rb.ok == true and rb.size == 2795 and match_id(rb.id), "save big")
	local lb = call("list")
	assert(#lb.items == 1 and lb.items[1].id == rb.id, "only newest big replay remains")
	assert(count_suffix(tmpdir, ".tkr") == 1, "disk holds exactly newest tkr")
	assert(count_suffix(tmpdir, ".tmp") == 0, "no tmp residue")
	for _, id in ipairs(saved) do
		local st = call("stat", id)
		assert(st.ok == false and st.code == "REPLAY_NOT_FOUND", "old replay pruned " .. id)
	end
	assert(read_all_svc(rb.id, 2795) == big_bytes, "big replay read back")

	-- ===================== Task 3：room 录制集成段 =====================
	-- 复用上面启动的唯一 replay 服务实例与同一临时目录（上一段结束时目录内仅剩 1 个 2795B 回放）
	local me = skynet.self()
	skynet.newservice("test_stub_hotfix", me)
	skynet.newservice("test_stub_udp", me)
	skynet.newservice("test_stub_kcp", me)
	skynet.newservice("test_stub_room_mgr", me)
	wait_fn(function()
		return (stub_ready["hotfix"] or 0) >= 1 and (stub_ready["udp_rt"] or 0) >= 1
			and (stub_ready["kcp_rt"] or 0) >= 1 and (stub_ready["room_mgr"] or 0) >= 1
	end, 200, "room stubs ready")
	local pids = {}
	for i = 1, 4 do
		pids[i] = skynet.newservice("test_stub_push", me)
	end
	wait_fn(function()
		return (stub_ready["push"] or 0) == 4
	end, 200, "push stubs ready")

	local room = skynet.newservice("room", "replay_rec_test")
	local tokens = { 3001, 3002, 3003, 3004 }
	local names = { "A", "B", "C", "小四" }
	local animals = { "fika", "mimi", "mochi", "pudding" }
	for i = 1, 4 do
		local r = skynet.call(room, "lua", "enter", pids[i], names[i], tokens[i], animals[i])
		assert(type(r) == "table" and r.ok, "room1 enter " .. i .. " failed: " .. tostring(r and r.code))
	end
	for i = 1, 4 do
		skynet.send(room, "lua", "ready", pids[i], true)
	end
	local room_items = base_items()
	room_items.PICKUP_RADIUS = 200
	room_items.BOX_RESPAWN_S = 1000
	skynet.send(room, "lua", "items_update", room_items)
	skynet.sleep(330)
	local info = skynet.call(room, "lua", "info")
	assert(info.state == "Racing", "room1 expected Racing, got " .. tostring(info.state))

	wait_fn(function()
		local list = kcp_events[tokens[1]]
		return list and #list >= 1
	end, 300, "first item event")
	wait_fn(function()
		local rb1 = snaps_by_room[room]
		return rb1 and rb1.count >= 30
	end, 300, "room1 30 snapshots")

	-- 触发 finish_race：等到刚收到一条新快照，在同一协程内连发 offline×4 + online×4
	local rb1 = snaps_by_room[room]
	local seen_before = rb1.count
	wait_fn(function()
		local r1 = snaps_by_room[room]
		return r1 and r1.count > seen_before
	end, 200, "fresh snapshot before finish trigger")
	for i = 1, 4 do
		skynet.send(room, "lua", "offline", pids[i])
	end
	for i = 1, 4 do
		skynet.send(room, "lua", "online", pids[i])
	end
	skynet.call(room, "lua", "info") -- 栅栏：确保 offline/online 已按序处理

	local function find_race_end(pid)
		local list = captured_push[pid] or {}
		for _, msg in ipairs(list) do
			if type(msg) == "table" and msg.type == "race_end" then
				return msg
			end
		end
		return nil
	end
	wait_fn(function()
		for i = 1, 4 do
			local re = find_race_end(pids[i])
			if not (re and re.replay_id) then
				return false
			end
		end
		return true
	end, 400, "race_end with replay_id for all 4 members")
	local rid = nil
	for i = 1, 4 do
		local re = find_race_end(pids[i])
		assert(type(re.replay_id) == "string" and match_id(re.replay_id),
			"bad replay_id: " .. tostring(re.replay_id))
		if i == 1 then
			rid = re.replay_id
		else
			assert(re.replay_id == rid, "race_end replay_id mismatch")
		end
	end

	-- 读出并校验回放文件
	local st = call("stat", rid)
	assert(type(st) == "table" and st.ok == true and type(st.size) == "number", "stat room replay")
	local file_parts = {}
	local offset = 0
	while offset < st.size do
		local want = math.min(cfg.REPLAY_CHUNK_SIZE, st.size - offset)
		local res = call("read_chunk", rid, offset, want)
		assert(type(res) == "table" and res.ok == true and type(res.data) == "string" and #res.data == want,
			"read_chunk room replay at " .. offset)
		file_parts[#file_parts + 1] = res.data
		offset = offset + #res.data
	end
	local bytes = table.concat(file_parts)
	assert(#bytes == st.size, "room replay bytes size")
	local meta, merr = rules.parse_meta(bytes)
	assert(meta ~= nil, "room replay parse failed: " .. tostring(merr))
	assert(meta.version == 1 and meta.tick_hz == 30, "meta version/tick_hz")
	assert(meta.n_karts == 4 and meta.total_laps == cfg.TOTAL_LAPS, "meta karts/laps")
	assert(meta.timeout_s == cfg.RACE_TIMEOUT_S and meta.seed == 0, "meta timeout/seed")
	assert(meta.track_id == "track01" and meta.room_key == "replay_rec_test", "meta track/room")
	local track_blob = track_rules.load("track01").blob
	assert(meta.track_hash == rules.fnv1a64(track_blob), "meta track_hash")
	assert(meta.size == #bytes, "meta size")
	assert(#meta.roster == 4, "meta roster count")
	for i = 1, 4 do
		assert(meta.roster[i].animal == animals[i], "roster animal " .. i)
		assert(meta.roster[i].name == names[i], "roster name " .. i)
	end
	assert(meta.roster[4].name == "小四" and #meta.roster[4].name == 6, "utf8 roster name")
	assert(meta.frame_count >= 31, "frame_count >= 31 got " .. tostring(meta.frame_count))
	assert(meta.end_tick - meta.start_tick + 1 == meta.frame_count, "end_tick span")

	-- 等 coast 期快照到达（tick > end_tick）确保所有 Racing 期快照已转发到测试进程
	wait_fn(function()
		local r = snaps_by_room[room]
		return r and r.max_tick > meta.end_tick
	end, 300, "coast snapshot tick > end_tick")
	local snaps_room = snaps_by_room[room]
	local pos = meta.header_size + 1 -- 1 基
	for i = 1, meta.frame_count do
		local plen = string.unpack("<H", bytes, pos)
		local payload_pos = pos + 2
		assert(payload_pos + plen - 1 <= #bytes, "frame bounds " .. i)
		local payload = bytes:sub(payload_pos, payload_pos + plen - 1)
		local tick, n = string.unpack("<I4B", payload, 1)
		local pos_nm = 5 + 31 * n + 2
		local nm = payload:byte(pos_nm + 1)
		local pos_nb = pos_nm + 1 + 14 * nm
		local nb = payload:byte(pos_nb + 1)
		assert(plen == 9 + 31 * n + 14 * nm + 10 * nb, "plen formula @" .. i)
		assert(n == 4, "frame n @" .. i)
		assert(tick == meta.start_tick + i - 1, "frame tick @" .. i)
		local captured = snaps_room.by_tick[tick]
		assert(captured ~= nil, "missing captured snapshot tick " .. tostring(tick))
		assert(payload == captured, "snapshot payload mismatch tick " .. tostring(tick))
		pos = payload_pos + plen
	end
	local ev_off = pos -- 事件区起点（1 基）
	assert(ev_off + meta.event_count * 12 + 15 == #bytes, "event/footer layout")
	-- 事件区与 KCP 下发字节完全一致；4 个 token 事件流一致；至少 1 条 item_get
	local ev1 = kcp_events[tokens[1]]
	assert(type(ev1) == "table", "kcp events missing")
	assert(meta.event_count == #ev1, "event_count mismatch " .. tostring(meta.event_count) .. " vs " .. tostring(#ev1))
	for i = 2, 4 do
		local ei = kcp_events[tokens[i]]
		assert(type(ei) == "table" and #ei == #ev1, "event stream count token " .. i)
		for j = 1, #ev1 do
			assert(ei[j] == ev1[j], "event stream mismatch token " .. i .. " @" .. j)
		end
	end
	local has_get = false
	for j = 1, #ev1 do
		local ev_bytes = ev1[j]
		assert(#ev_bytes == 12, "event width @" .. j)
		assert(bytes:sub(ev_off + (j - 1) * 12, ev_off + j * 12 - 1) == ev_bytes, "event bytes mismatch @" .. j)
		if ev_bytes:byte(1) == race_rules.EVENT_ITEM_GET then
			has_get = true
		end
	end
	assert(has_get, "expected at least one item_get event")
	-- coast 不录：末帧 tick == end_tick，coast 帧（tick > end_tick）未入文件
	assert(meta.frame_count == meta.end_tick - meta.start_tick + 1, "coast frames must not be recorded")

	-- 8) quit_room 不落盘：新房间 Racing 录满 >=20 帧后全员 leave → 整房销毁不保存
	local n_before = count_suffix(tmpdir, ".tkr")
	assert(n_before == 1, "expected 1 tkr after room1, got " .. tostring(n_before))
	local list_before = call("list")
	assert(#list_before.items == 1, "expected 1 list item before quit test")
	local unsub_tuning_before = hotfix_unsub["tuning"] or 0
	local unsub_items_before = hotfix_unsub["items"] or 0
	local room2 = skynet.newservice("room", "replay_quit_test")
	local tokens2 = { 3101, 3102, 3103, 3104 }
	for i = 1, 4 do
		local r = skynet.call(room2, "lua", "enter", pids[i], names[i], tokens2[i], animals[i])
		assert(type(r) == "table" and r.ok, "room2 enter " .. i .. " failed: " .. tostring(r and r.code))
	end
	for i = 1, 4 do
		skynet.send(room2, "lua", "ready", pids[i], true)
	end
	skynet.sleep(330)
	local info2 = skynet.call(room2, "lua", "info")
	assert(info2.state == "Racing", "room2 expected Racing, got " .. tostring(info2.state))
	wait_fn(function()
		local r2 = snaps_by_room[room2]
		return r2 and r2.count >= 20
	end, 300, "room2 20 snapshots")
	for i = 1, 4 do
		skynet.send(room2, "lua", "leave", pids[i])
	end
	wait_fn(function()
		return room_empty_key == "replay_quit_test"
			and (hotfix_unsub["tuning"] or 0) > unsub_tuning_before
			and (hotfix_unsub["items"] or 0) > unsub_items_before
	end, 300, "room2 quit cleanup")
	assert(count_suffix(tmpdir, ".tkr") == n_before, "quit_room must not save replay")
	assert(count_suffix(tmpdir, ".tmp") == 0, "quit_room must not leave tmp")
	local list_after = call("list")
	assert(#list_after.items == #list_before.items, "list count unchanged after quit_room")

	-- 清理临时目录（原 Task 2 清理移到所有 room 段之后）
	for _, name in ipairs(dir_names(tmpdir)) do
		assert(os.remove(tmpdir .. "/" .. name), "cleanup " .. name)
	end
	assert(os.execute("rmdir '" .. tmpdir .. "'"))

	skynet.error("REPLAY_TEST_OK")
	skynet.exit()
end)
