-- 赛道 JSON 加载/校验/打包（TKT1 blob，与服务端 simcore track.h 布局一致）。
local json = require "json"
local M = {}

local function read_file(path)
	local f = io.open(path, "rb")
	if not f then return nil end
	local s = f:read("*a")
	f:close()
	return s
end

local function find_text(id)
	local candidates = {
		"../shared/tracks/" .. id .. ".json",
		"./shared/tracks/" .. id .. ".json",
		"shared/tracks/" .. id .. ".json",
	}
	for _, p in ipairs(candidates) do
		local s = read_file(p)
		if s then return s, p end
	end
	return nil
end

local function finite(v)
	return type(v) == "number" and v == v and v ~= math.huge and v ~= -math.huge
end

local function seg_dist(px, pz, ax, az, bx, bz)
	local dx, dz = bx - ax, bz - az
	local l2 = dx * dx + dz * dz
	local t = l2 > 1e-12 and ((px - ax) * dx + (pz - az) * dz) / l2 or 0
	if t < 0 then t = 0 elseif t > 1 then t = 1 end
	local cx, cz = ax + dx * t, az + dz * t
	return math.sqrt((px - cx) ^ 2 + (pz - cz) ^ 2)
end

local function polyline_dist(px, pz, points)
	local n = #points
	local best = math.huge
	for i = 1, n do
		local a, b = points[i], points[i % n + 1]
		local d = seg_dist(px, pz, a.x, a.z, b.x, b.z)
		if d < best then best = d end
	end
	return best
end

-- spec 2.3：item_boxes 数组 1..16 项，id 连续 1..N，x/z/s 有限且 0<=s<length，
-- 到中心线最近距 <= road_width/2 - 1.0，两箱距 >= 1.5，距任一 spawn > 3.0。
local function validate_item_boxes(doc, length, road_width, points, spawns)
	local boxes = doc.item_boxes
	assert(type(boxes) == "table", "item_boxes missing")
	local n = #boxes
	assert(n >= 1 and n <= 16, "item_boxes count must be in [1,16]")
	local seen = {}
	for i = 1, n do
		local b = boxes[i]
		assert(type(b) == "table", "bad item_box")
		local id = b.id
		assert(type(id) == "number" and id == math.floor(id), "item_box id must be integer")
		assert(id >= 1 and id <= n, "item_box id out of range")
		assert(not seen[id], "duplicate item_box id")
		seen[id] = true
		assert(finite(b.x) and finite(b.z) and finite(b.s), "item_box x/z/s must be finite")
		assert(b.s >= 0 and b.s < length, "item_box s out of range")
	end
	local limit = road_width / 2 - 1.0
	local eps = 1e-6
	for i = 1, n do
		local b = boxes[i]
		local d = polyline_dist(b.x, b.z, points)
		assert(d <= limit + eps, string.format("item_box %d lateral dist %.3f > %.3f", i, d, limit))
		for k = 1, 4 do
			local sp = spawns[k]
			local dx, dz = b.x - sp.x, b.z - sp.z
			local ds = math.sqrt(dx * dx + dz * dz)
			assert(ds > 3.0 + eps, string.format("item_box %d too close to spawn %d: %.3f", i, k, ds))
		end
		for j = 1, i - 1 do
			local o = boxes[j]
			local dx, dz = b.x - o.x, b.z - o.z
			local d2 = math.sqrt(dx * dx + dz * dz)
			assert(d2 >= 1.5 - eps, string.format("item_boxes %d,%d too close: %.3f", j, i, d2))
		end
	end
	return boxes
end

local function validate(doc, id)
	assert(type(doc) == "table", "track json must be an object")
	assert(doc.version == 2, "track version must be 2")
	assert(doc.id == id, "track id mismatch")
	assert(type(doc.name) == "string", "track name missing")
	assert(doc.checkpoint_count == 8, "checkpoint_count must be 8")
	local length, road_width = tonumber(doc.length), tonumber(doc.road_width)
	assert(length and length > 0 and road_width and road_width > 0, "length/road_width must be > 0")
	local points = doc.points
	assert(type(points) == "table" and #points >= 16, "points must be >= 16")
	local prev_s
	for i = 1, #points do
		local p = points[i]
		assert(type(p) == "table", "bad point")
		local x, z, s = tonumber(p.x), tonumber(p.z), tonumber(p.s)
		assert(x and z and s, "point x/z/s missing")
		if i == 1 then assert(s == 0, "s[0] must be 0") else assert(s > prev_s, "s must be strictly increasing") end
		prev_s = s
	end
	local n = #points
	for i = 1, n do
		local a, b = points[i], points[i % n + 1]
		local ds = (i < n) and (b.s - a.s) or (length - a.s)
		local dist = math.sqrt((b.x - a.x) ^ 2 + (b.z - a.z) ^ 2)
		assert(math.abs(dist - ds) < 0.002, string.format("segment %d dist=%.4f ds=%.4f", i, dist, ds))
		assert(dist >= 0.45 and dist <= 0.55, string.format("segment %d length=%.4f out of range", i, dist))
	end
	local first, last = points[1], points[n]
	local close = math.sqrt((first.x - last.x) ^ 2 + (first.z - last.z) ^ 2)
	assert(math.abs(last.s + close - length) < 0.1, "closure error >= 0.1")
	local cps = doc.checkpoints
	assert(type(cps) == "table" and #cps == 8, "checkpoints must be 8")
	for k = 1, 8 do
		local c = cps[k]
		assert(c.id == k, "checkpoint id")
		assert(math.abs(c.s - length * k / 8) < 0.05, "checkpoint s mismatch")
	end
	assert(math.abs(cps[8].s - length) < 0.05, "last checkpoint must equal length")
	local spawns = doc.spawns
	assert(type(spawns) == "table" and #spawns == 4, "spawns must be 4")
	for i = 1, 4 do
		local sp = spawns[i]
		assert(tonumber(sp.x) and tonumber(sp.z) and tonumber(sp.yaw) and tonumber(sp.s) and sp.s > 0, "bad spawn")
	end
	local boxes = validate_item_boxes(doc, length, road_width, points, spawns)
	return length, road_width, points, cps, spawns, boxes
end

function M.load(id)
	id = id or "track01"
	local text, path = find_text(id)
	assert(text, "track file not found: " .. id)
	local doc = json.decode(text)
	local length, road_width, points, cps, spawns, boxes = validate(doc, id)
	local parts = { string.pack("<I4I2I2I4I4ff", 0x31544B54, 1, 0, #points, 8, length, road_width) }
	for i = 1, #points do
		local p = points[i]
		parts[#parts + 1] = string.pack("<fff", p.x, p.z, p.s)
	end
	return {
		id = id, name = doc.name, path = path, blob = table.concat(parts),
		length = length, road_width = road_width, checkpoint_count = 8,
		checkpoints = cps, spawns = spawns, points = points, item_boxes = boxes,
	}
end

M.validate = validate

return M
