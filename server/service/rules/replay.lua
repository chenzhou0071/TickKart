-- 回放文件格式 v1 纯模块（规则与 shared/replay_format.md、C++ simcore 参考实现一致）。
-- 无 skynet / 文件 IO / os 依赖；所有对外函数不抛异常，失败返回 nil, err。
local M = {}

local MAGIC = "TKR1"
local FOOTER_MAGIC = "TKRE"
local VERSION = 1
local HEADER_FIXED_SIZE = 38
local FOOTER_SIZE = 16
local TICK_HZ = 30
local MAX_KARTS = 4
local MAX_ANIMAL_LEN = 32
local MAX_NAME_LEN = 64
local KART_WIRE_SIZE = 31
local MISSILE_WIRE_SIZE = 14
local BANANA_WIRE_SIZE = 10
local MAX_MISSILES = 8
local MAX_BANANAS = 8
local EVENT_SIZE = 12

local function is_int(v, lo, hi)
	if type(v) ~= "number" or v ~= math.floor(v) then
		return false
	end
	return v >= lo and v <= hi
end

-- FNV-1a 64：offset basis 0xcbf29ce484222325、prime 0x100000001b3；
-- Lua 5.4 整数乘法按 64 位二补码回绕，返回 64 位位模式（可能为负的 integer）。
function M.fnv1a64(s)
	local h = 0xcbf29ce484222325
	for i = 1, #s do
		h = (h ~ s:byte(i)) * 0x100000001b3
	end
	return h
end

-- 读取 v4 快照 payload 的 tick/n/nm/nb 并自算精确长度 need = 9 + 31n + 14nm + 10nb。
-- 任一读取越出 plen 或 nm/nb 超上限返回 nil；need <= plen 才返回 info，调用方仍需检查 need == #payload。
local function inspect_payload(payload)
	if type(payload) ~= "string" then
		return nil
	end
	local plen = #payload
	if plen < 5 then
		return nil
	end
	local tick, n = string.unpack("<I4B", payload, 1)
	local pos = 5 + n * KART_WIRE_SIZE
	if pos + 3 > plen then
		return nil
	end
	local nm = payload:byte(pos + 3)
	if nm > MAX_MISSILES then
		return nil
	end
	local pos_b = pos + 3 + nm * MISSILE_WIRE_SIZE
	if pos_b + 1 > plen then
		return nil
	end
	local nb = payload:byte(pos_b + 1)
	if nb > MAX_BANANAS then
		return nil
	end
	local need = pos_b + 1 + nb * BANANA_WIRE_SIZE
	if need > plen then
		return nil
	end
	return { tick = tick, n = n, nm = nm, nb = nb, need = need }
end

local function build_impl(meta, frames, events)
	if type(meta) ~= "table" then
		return nil, "bad meta"
	end
	if meta.tick_hz ~= TICK_HZ then
		return nil, "bad tick_hz"
	end
	local n_karts = meta.n_karts
	if not is_int(n_karts, 1, MAX_KARTS) then
		return nil, "bad n_karts"
	end
	local total_laps = meta.total_laps
	if not is_int(total_laps, 1, 255) then
		return nil, "bad total_laps"
	end
	local start_tick = meta.start_tick
	if not is_int(start_tick, 0, 0xFFFFFFFF) then
		return nil, "bad start_tick"
	end
	local timeout_s = meta.timeout_s
	if not is_int(timeout_s, 0, 0xFFFF) then
		return nil, "bad timeout_s"
	end
	local track_hash = meta.track_hash
	local seed = meta.seed
	if seed == nil then
		seed = 0
	end
	if math.type(track_hash) ~= "integer" or math.type(seed) ~= "integer" then
		return nil, "bad hash/seed"
	end
	local track_id = meta.track_id
	if type(track_id) ~= "string" or #track_id < 1 or #track_id > 0xFFFF then
		return nil, "bad track_id"
	end
	local room_key = meta.room_key
	if type(room_key) ~= "string" or #room_key > 0xFFFF then
		return nil, "bad room_key"
	end
	local roster = meta.roster
	if type(roster) ~= "table" or #roster ~= n_karts then
		return nil, "bad roster"
	end
	local roster_parts = {}
	local header_size = HEADER_FIXED_SIZE + #track_id + #room_key
	for i = 1, n_karts do
		local re = roster[i]
		if type(re) ~= "table" then
			return nil, "bad roster entry"
		end
		local animal = re.animal
		local name = re.name
		if type(animal) ~= "string" or #animal < 1 or #animal > MAX_ANIMAL_LEN then
			return nil, "bad roster animal"
		end
		if type(name) ~= "string" or #name > MAX_NAME_LEN then
			return nil, "bad roster name"
		end
		header_size = header_size + 1 + #animal + 2 + #name
		roster_parts[i] = string.pack("<B", #animal) .. animal .. string.pack("<H", #name) .. name
	end
	if header_size > 0xFFFF then
		return nil, "header too large"
	end
	if type(frames) ~= "table" or #frames < 1 then
		return nil, "bad frames"
	end
	local frame_count = #frames
	if frame_count > 0xFFFFFFFF then
		return nil, "too many frames"
	end
	if start_tick + frame_count - 1 > 0xFFFFFFFF then
		return nil, "frame tick overflow"
	end
	local frame_parts = {}
	for i = 1, frame_count do
		local payload = frames[i]
		if type(payload) ~= "string" then
			return nil, "bad frame payload"
		end
		local info = inspect_payload(payload)
		if not info or info.need ~= #payload then
			return nil, "bad frame payload"
		end
		if info.n ~= n_karts then
			return nil, "frame n != n_karts"
		end
		if info.tick ~= start_tick + i - 1 then
			return nil, "frame tick mismatch"
		end
		frame_parts[i] = string.pack("<H", #payload) .. payload
	end
	local ev_list = {}
	local event_count = 0
	if events ~= nil then
		if type(events) ~= "table" then
			return nil, "bad events"
		end
		event_count = #events
		for i = 1, event_count do
			local ev = events[i]
			if type(ev) ~= "string" or #ev ~= EVENT_SIZE then
				return nil, "bad event"
			end
			ev_list[i] = ev
		end
	end
	local end_tick = start_tick + frame_count - 1
	local header = string.pack("<c4HHBBBBI4I8I8HHH", MAGIC, VERSION, header_size, TICK_HZ, n_karts,
		total_laps, 0, start_tick, track_hash, seed, timeout_s, #track_id, #room_key)
	local footer = string.pack("<I4I4I4c4", frame_count, event_count, end_tick, FOOTER_MAGIC)
	return table.concat({
		header,
		track_id,
		room_key,
		table.concat(roster_parts),
		table.concat(frame_parts),
		table.concat(ev_list),
		footer,
	})
end

function M.build(meta, frames, events)
	local ok, bytes_or_err, err = pcall(build_impl, meta, frames, events)
	if not ok then
		return nil, "build error: " .. tostring(bytes_or_err)
	end
	return bytes_or_err, err
end

local function parse_impl(bytes)
	if type(bytes) ~= "string" then
		return nil, "bad bytes"
	end
	local len = #bytes
	if len < HEADER_FIXED_SIZE + FOOTER_SIZE then
		return nil, "too short"
	end
	local magic, version, header_size, tick_hz, n_karts, total_laps, reserved,
		start_tick, track_hash, seed, timeout_s, track_id_len, room_key_len =
		string.unpack("<c4HHBBBBI4I8I8HHH", bytes, 1)
	if magic ~= MAGIC then
		return nil, "bad magic"
	end
	if version ~= VERSION then
		return nil, "bad version"
	end
	if header_size < HEADER_FIXED_SIZE or header_size > len - FOOTER_SIZE then
		return nil, "bad header_size"
	end
	if n_karts < 1 or n_karts > MAX_KARTS then
		return nil, "bad n_karts"
	end
	if track_id_len < 1 then
		return nil, "bad track_id_len"
	end
	if header_size - HEADER_FIXED_SIZE < track_id_len + room_key_len then
		return nil, "var header overflow"
	end
	local pos = HEADER_FIXED_SIZE -- 0 基偏移
	local track_id = bytes:sub(pos + 1, pos + track_id_len)
	pos = pos + track_id_len
	local room_key = bytes:sub(pos + 1, pos + room_key_len)
	pos = pos + room_key_len
	local roster = {}
	for i = 1, n_karts do
		if pos + 1 > header_size then
			return nil, "roster overflow"
		end
		local animal_len = bytes:byte(pos + 1)
		pos = pos + 1
		if animal_len < 1 or animal_len > MAX_ANIMAL_LEN then
			return nil, "bad animal_len"
		end
		if pos + animal_len > header_size then
			return nil, "roster animal overflow"
		end
		local animal = bytes:sub(pos + 1, pos + animal_len)
		pos = pos + animal_len
		if pos + 2 > header_size then
			return nil, "roster overflow"
		end
		local name_len = string.unpack("<H", bytes, pos + 1)
		pos = pos + 2
		if name_len > MAX_NAME_LEN then
			return nil, "bad name_len"
		end
		if pos + name_len > header_size then
			return nil, "roster name overflow"
		end
		local name = bytes:sub(pos + 1, pos + name_len)
		pos = pos + name_len
		roster[i] = { animal = animal, name = name }
	end
	if pos ~= header_size then
		return nil, "roster end != header_size"
	end
	-- Footer（末尾 16B）
	local footer_off = len - FOOTER_SIZE -- 0 基
	if bytes:sub(footer_off + 13, footer_off + 16) ~= FOOTER_MAGIC then
		return nil, "bad footer magic"
	end
	local frame_count, event_count, end_tick = string.unpack("<I4I4I4", bytes, footer_off + 1)
	if frame_count < 1 then
		return nil, "frame_count == 0"
	end
	if end_tick < start_tick then
		return nil, "end_tick < start_tick"
	end
	if tick_hz ~= TICK_HZ then
		return nil, "bad tick_hz"
	end
	if total_laps < 1 then
		return nil, "bad total_laps"
	end
	local end_expect = start_tick + frame_count - 1
	if end_expect > 0xFFFFFFFF or end_expect ~= end_tick then
		return nil, "end_tick mismatch"
	end
	local region_end = len - FOOTER_SIZE - event_count * EVENT_SIZE
	if region_end < header_size then
		return nil, "event region overflow"
	end
	local fpos = header_size -- 0 基
	for i = 0, frame_count - 1 do
		if fpos + 2 > region_end then
			return nil, "frame length truncated"
		end
		local plen = string.unpack("<H", bytes, fpos + 1)
		fpos = fpos + 2
		if fpos + plen > region_end then
			return nil, "frame payload overflow"
		end
		local payload = bytes:sub(fpos + 1, fpos + plen)
		local info = inspect_payload(payload)
		if not info then
			return nil, "bad frame payload"
		end
		if info.need ~= plen then
			return nil, "payload_len != need"
		end
		if info.n ~= n_karts then
			return nil, "payload n != n_karts"
		end
		local expect_tick = start_tick + i
		if expect_tick > 0xFFFFFFFF or info.tick ~= expect_tick then
			return nil, "frame tick mismatch"
		end
		fpos = fpos + plen
	end
	if fpos ~= region_end then
		return nil, "frame region end mismatch"
	end
	return {
		version = version,
		header_size = header_size,
		tick_hz = tick_hz,
		n_karts = n_karts,
		total_laps = total_laps,
		reserved = reserved,
		start_tick = start_tick,
		track_hash = track_hash,
		seed = seed,
		timeout_s = timeout_s,
		track_id = track_id,
		room_key = room_key,
		roster = roster,
		frame_count = frame_count,
		event_count = event_count,
		end_tick = end_tick,
		size = len,
	}
end

function M.parse_meta(bytes)
	local ok, meta, err = pcall(parse_impl, bytes)
	if not ok then
		return nil, "parse error: " .. tostring(meta)
	end
	return meta, err
end

return M
