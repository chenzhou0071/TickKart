-- 回放存储服务（注册全局名 "replay"）：
-- 启动扫描 runtime-data/replays 重建索引（清残余 .tmp、坏文件跳过）、
-- save/list/stat/read_chunk 命令与按总字节上限裁剪（永不删除最新一局）。
-- 测试可通过 skynet.newservice("replay", dir, max_bytes, list_max) 覆盖目录与上限；
-- 服务参数由 loader 以字符串传入，数值参数需 tonumber。
local skynet = require "skynet"
require "skynet.manager" -- 这版 skynet.register 在 manager 模块里
local cfg = require "config"
local replay_rules = require "rules.replay"

local dir_override, max_override, list_override = ...

local function opt_int(v, default)
	if v == nil or v == "" then
		return default
	end
	local n = tonumber(v)
	if not n then
		return default
	end
	n = math.tointeger(n) or math.floor(n)
	if n < 1 then
		return default
	end
	return n
end

local dir = tostring(dir_override or cfg.REPLAY_DIR)
local max_bytes = opt_int(max_override, cfg.REPLAY_MAX_BYTES)
local list_max = opt_int(list_override, cfg.REPLAY_LIST_MAX)

-- id -> { id, path, size, time, room, track, players, duration_ms, frames, events, end_tick }
local idx = {}
local seq = 0

local function valid_id(id)
	return type(id) == "string" and id:match("^[%w_]+$") ~= nil
end

local function file_exists(path)
	local f = io.open(path, "rb")
	if f then
		f:close()
		return true
	end
	return false
end

local function read_file(path)
	local f = io.open(path, "rb")
	if not f then
		return nil
	end
	local data = f:read("*a")
	f:close()
	return data
end

local function id_epoch(id)
	local s = id:match("^r(%d+)_")
	if not s then
		return nil
	end
	local n = tonumber(s)
	if not n then
		return nil
	end
	return math.tointeger(n)
end

local function file_mtime(path)
	local p = io.popen("stat -c %Y -- '" .. path .. "' 2>/dev/null")
	if not p then
		return nil
	end
	local line = p:read("*l")
	p:close()
	if not line then
		return nil
	end
	local n = tonumber(line)
	if not n then
		return nil
	end
	return math.tointeger(n) or math.floor(n)
end

local function make_entry(id, meta, path, time, size)
	local players = {}
	for i = 1, #meta.roster do
		players[i] = meta.roster[i].name
	end
	local duration_ms = math.floor((meta.end_tick - meta.start_tick + 1) * 1000 / meta.tick_hz + 0.5)
	return {
		id = id,
		path = path,
		size = size,
		time = time,
		room = meta.room_key,
		track = meta.track_id,
		players = players,
		duration_ms = duration_ms,
		frames = meta.frame_count,
		events = meta.event_count,
		end_tick = meta.end_tick,
	}
end

local function list_dir_names()
	local names = {}
	local p = io.popen("ls -1A -- '" .. dir .. "' 2>/dev/null")
	if not p then
		return names
	end
	for line in p:lines() do
		if line ~= "" then
			names[#names + 1] = line
		end
	end
	p:close()
	return names
end

-- 按 (time, id) 排序：newest=true 为 list 顺序（time 降序、id 降序），false 为裁剪候选（升序）
local function sort_ids(ids, newest)
	table.sort(ids, function(a, b)
		local ea, eb = idx[a], idx[b]
		if ea.time ~= eb.time then
			if newest then
				return ea.time > eb.time
			end
			return ea.time < eb.time
		end
		if newest then
			return a > b
		end
		return a < b
	end)
end

local function prune()
	local total = 0
	local ids = {}
	for id, e in pairs(idx) do
		total = total + e.size
		ids[#ids + 1] = id
	end
	if total <= max_bytes then
		return
	end
	sort_ids(ids, false)
	while total > max_bytes and #ids > 1 do
		local vid = ids[1]
		local victim = idx[vid]
		local new_total = total - victim.size
		if os.remove(victim.path) then
			skynet.error(string.format("REPLAY_PRUNE id=%s size=%d total=%d",
				victim.id, victim.size, new_total))
		else
			skynet.error("REPLAY_PRUNE_FAIL", "id=" .. victim.id)
		end
		idx[vid] = nil
		total = new_total
		table.remove(ids, 1)
	end
end

local function init()
	if not os.execute("mkdir -p '" .. dir .. "'") then
		skynet.error("REPLAY_INIT_FAIL", "dir=" .. dir)
	end
	local names = list_dir_names()
	for _, name in ipairs(names) do
		if name:sub(-4) == ".tmp" then
			os.remove(dir .. "/" .. name)
		end
	end
	for _, name in ipairs(names) do
		if name:sub(-4) == ".tkr" then
			local id = name:sub(1, -5)
			local path = dir .. "/" .. name
			if not valid_id(id) then
				skynet.error("REPLAY_SKIP", "file=" .. name, "err=bad_id")
			else
				local bytes = read_file(path)
				if not bytes then
					skynet.error("REPLAY_SKIP", "file=" .. name, "err=read_failed")
				else
					local ok, meta, err = pcall(replay_rules.parse_meta, bytes)
					if not ok or type(meta) ~= "table" then
						skynet.error("REPLAY_SKIP", "file=" .. name,
							"err=" .. tostring(ok and err or meta))
					else
						local time = id_epoch(id) or file_mtime(path) or os.time()
						idx[id] = make_entry(id, meta, path, time, #bytes)
					end
				end
			end
		end
	end
	prune()
end

local function save_impl(bytes)
	if type(bytes) ~= "string" then
		return { ok = false, code = "BAD_REPLAY" }
	end
	local ok_parse, meta = pcall(replay_rules.parse_meta, bytes)
	if not ok_parse or type(meta) ~= "table" then
		return { ok = false, code = "BAD_REPLAY" }
	end
	local now = os.time()
	local id, path
	repeat
		seq = seq + 1
		id = string.format("r%d_%04d", now, seq)
		path = dir .. "/" .. id .. ".tkr"
	until idx[id] == nil and not file_exists(path)
	local tmp = path .. ".tmp"
	local f = io.open(tmp, "wb")
	if not f then
		skynet.error("REPLAY_SAVE_FAIL", "id=" .. id, "err=open_failed")
		return { ok = false, code = "WRITE_FAILED" }
	end
	local wok, wres = pcall(function()
		return f:write(bytes)
	end)
	if not wok or not wres then
		pcall(f.close, f)
		os.remove(tmp)
		skynet.error("REPLAY_SAVE_FAIL", "id=" .. id, "err=write_failed:" .. tostring(wres))
		return { ok = false, code = "WRITE_FAILED" }
	end
	local cok, cres = pcall(function()
		return f:close()
	end)
	if not cok or not cres then
		os.remove(tmp)
		skynet.error("REPLAY_SAVE_FAIL", "id=" .. id, "err=close_failed:" .. tostring(cres))
		return { ok = false, code = "WRITE_FAILED" }
	end
	local rok, rerr = os.rename(tmp, path)
	if not rok then
		os.remove(tmp)
		skynet.error("REPLAY_SAVE_FAIL", "id=" .. id, "err=rename_failed:" .. tostring(rerr))
		return { ok = false, code = "WRITE_FAILED" }
	end
	local entry = make_entry(id, meta, path, now, #bytes)
	idx[id] = entry
	skynet.error(string.format("REPLAY_SAVE id=%s size=%d frames=%d events=%d room=%s track=%s players=%s",
		id, #bytes, meta.frame_count, meta.event_count, meta.room_key, meta.track_id,
		table.concat(entry.players, ",")))
	prune()
	return { ok = true, id = id, size = #bytes }
end

local function save(bytes)
	local ok, res = pcall(save_impl, bytes)
	if not ok then
		skynet.error("REPLAY_SAVE_FAIL", "err=" .. tostring(res))
		return { ok = false, code = "WRITE_FAILED" }
	end
	return res
end

local function list()
	local ids = {}
	for id in pairs(idx) do
		ids[#ids + 1] = id
	end
	sort_ids(ids, true)
	local items = {}
	local n = math.min(#ids, list_max)
	for i = 1, n do
		local e = idx[ids[i]]
		local players = {}
		for j = 1, #e.players do
			players[j] = e.players[j]
		end
		items[i] = {
			id = e.id,
			time = e.time,
			room = e.room,
			track = e.track,
			players = players,
			duration_ms = e.duration_ms,
			size = e.size,
			frames = e.frames,
			events = e.events,
		}
	end
	return { items = items }
end

local function stat(id)
	if not valid_id(id) or not idx[id] then
		return { ok = false, code = "REPLAY_NOT_FOUND" }
	end
	return { ok = true, size = idx[id].size }
end

local function read_chunk_impl(id, offset, len)
	if not valid_id(id) then
		return { ok = false, code = "BAD_ARGS" }
	end
	if math.type(offset) ~= "integer" or math.type(len) ~= "integer" then
		return { ok = false, code = "BAD_ARGS" }
	end
	local e = idx[id]
	if not e then
		return { ok = false, code = "REPLAY_NOT_FOUND" }
	end
	local size = e.size
	if offset < 0 or offset >= size or len < 1 or len > cfg.REPLAY_CHUNK_SIZE then
		return { ok = false, code = "BAD_ARGS" }
	end
	local want = math.min(len, size - offset)
	local f = io.open(e.path, "rb")
	if not f then
		return { ok = false, code = "READ_FAILED" }
	end
	if not f:seek("set", offset) then
		f:close()
		return { ok = false, code = "READ_FAILED" }
	end
	local data = f:read(want)
	f:close()
	if type(data) ~= "string" or #data ~= want then
		return { ok = false, code = "READ_FAILED" }
	end
	return { ok = true, data = data, size = size }
end

local function read_chunk(id, offset, len)
	local ok, res = pcall(read_chunk_impl, id, offset, len)
	if not ok then
		skynet.error("REPLAY_READ_FAIL", "id=" .. tostring(id), "err=" .. tostring(res))
		return { ok = false, code = "READ_FAILED" }
	end
	return res
end

skynet.start(function()
	init()
	local count = 0
	for _ in pairs(idx) do
		count = count + 1
	end
	skynet.dispatch("lua", function(_, _, cmd, ...)
		local res
		if cmd == "save" then
			res = save((...))
		elseif cmd == "list" then
			res = list()
		elseif cmd == "stat" then
			res = stat((...))
		elseif cmd == "read_chunk" then
			local id, offset, len = ...
			res = read_chunk(id, offset, len)
		else
			res = { ok = false, code = "UNKNOWN_CMD" }
		end
		skynet.ret(skynet.pack(res))
	end)
	skynet.register("replay")
	skynet.error("REPLAY_READY", "dir=" .. dir, "count=" .. tostring(count))
end)
