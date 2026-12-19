local skynet = require "skynet"

skynet.start(function()
	local json = require "json"
	local track_rules = require("rules.track")
	local track = track_rules.load("track01")
	assert(track.id == "track01", "id")
	assert(track.checkpoint_count == 8, "checkpoint_count")
	assert(#track.points >= 16, "points")
	assert(#track.checkpoints == 8, "checkpoints")
	assert(#track.spawns == 4, "spawns")
	local spawn_s = track.spawns[1].s
	for i = 1, 4 do
		assert(track.spawns[i].s == spawn_s, "spawns must be in one row")
		for j = i + 1, 4 do
			local dx = track.spawns[i].x - track.spawns[j].x
			local dz = track.spawns[i].z - track.spawns[j].z
			assert(math.sqrt(dx * dx + dz * dz) > 2.4, "spawns overlap")
		end
	end
	-- 4 个发车格单排等距：按到 spawns[1] 的距离排序后相邻间距 = road_width / 4（与赛道朝向无关）
	local order = { 1, 2, 3, 4 }
	table.sort(order, function(a, b)
		local ax, az = track.spawns[a].x - track.spawns[1].x, track.spawns[a].z - track.spawns[1].z
		local bx, bz = track.spawns[b].x - track.spawns[1].x, track.spawns[b].z - track.spawns[1].z
		return ax * ax + az * az < bx * bx + bz * bz
	end)
	for i = 1, 3 do
		local a, b = track.spawns[order[i]], track.spawns[order[i + 1]]
		local dx, dz = b.x - a.x, b.z - a.z
		assert(math.abs(math.sqrt(dx * dx + dz * dz) - track.road_width / 4) < 1e-3, "spawns must be evenly spaced")
	end
	assert(#track.blob == 24 + 12 * #track.points, "blob size")
	local magic, ver, rsv, n, cps, length, width = string.unpack("<I4I2I2I4I4ff", track.blob)
	assert(magic == 0x31544B54, "magic")
	assert(ver == 1 and rsv == 0, "version/reserved")
	assert(n == #track.points and cps == 8, "header counts")
	assert(math.abs(length - track.length) < 1e-3, "length")
	assert(math.abs(width - 14.0) < 1e-3, "road_width")
	local px, pz, ps = string.unpack("<fff", track.blob, 25)
	assert(math.abs(px - track.points[1].x) < 1e-3 and math.abs(pz - track.points[1].z) < 1e-3 and ps == 0, "point0")

	-- S3 schema v2：16 个道具箱（4 组 x 4 横向），id 1..16 连续
	local boxes = track.item_boxes
	assert(type(boxes) == "table" and #boxes == 16, "item_boxes must be 16")
	local function finite(v)
		return type(v) == "number" and v == v and v ~= math.huge and v ~= -math.huge
	end
	for i = 1, 16 do
		local b = boxes[i]
		assert(b.id == i, "item box id order")
		assert(b.id == math.floor(b.id), "item box id must be integer")
		assert(finite(b.x) and finite(b.z) and finite(b.s), "item box x/z/s must be finite")
		assert(b.s >= 0 and b.s < track.length, "item box s out of range")
	end
	local group_s = { 100.0, 500.870692, 901.741384, 1302.612076 }
	local lat = { -5.25, -1.75, 1.75, 5.25 }
	for g = 0, 3 do
		for l = 0, 3 do
			local b = boxes[g * 4 + l + 1]
			assert(math.abs(b.s - group_s[g + 1]) < 1e-3, "item box group s")
		end
	end
	-- 横向偏移：按 s 处中心点/切线反算 lat（右法线 (tz,-tx) 为正），并校验到中心线最近距 <= road_width/2 - 1
	local pts = track.points
	local npts = #pts
	local function sample(s)
		s = s % track.length
		local k = 1
		while k + 1 <= npts and pts[k + 1].s <= s do k = k + 1 end
		local a, b = pts[k], pts[k % npts + 1]
		local seg = (k < npts) and (b.s - a.s) or (track.length - a.s)
		local t = seg > 1e-12 and (s - a.s) / seg or 0
		local tx, tz = b.x - a.x, b.z - a.z
		local tl = math.sqrt(tx * tx + tz * tz)
		if tl > 1e-12 then tx, tz = tx / tl, tz / tl else tx, tz = 0, 1 end
		return a.x + (b.x - a.x) * t, a.z + (b.z - a.z) * t, tx, tz
	end
	local function seg_dist(pxx, pzz, ax, az, bx, bz)
		local dx, dz = bx - ax, bz - az
		local l2 = dx * dx + dz * dz
		local t = l2 > 1e-12 and ((pxx - ax) * dx + (pzz - az) * dz) / l2 or 0
		if t < 0 then t = 0 elseif t > 1 then t = 1 end
		local cx, cz = ax + dx * t, az + dz * t
		return math.sqrt((pxx - cx) ^ 2 + (pzz - cz) ^ 2)
	end
	local function polyline_dist(pxx, pzz)
		local best = math.huge
		for i = 1, npts do
			local a, b = pts[i], pts[i % npts + 1]
			local d = seg_dist(pxx, pzz, a.x, a.z, b.x, b.z)
			if d < best then best = d end
		end
		return best
	end
	local lat_limit = track.road_width / 2 - 1.0
	for g = 0, 3 do
		for l = 0, 3 do
			local b = boxes[g * 4 + l + 1]
			local cx, cz, tx, tz = sample(b.s)
			-- x = cx + tz*lat, z = cz - tx*lat  =>  lat = (x-cx)*tz - (z-cz)*tx
			local lateral = (b.x - cx) * tz - (b.z - cz) * tx
			assert(math.abs(lateral - lat[l + 1]) < 0.05,
				string.format("item box %d lateral=%.3f want %.2f", b.id, lateral, lat[l + 1]))
			assert(polyline_dist(b.x, b.z) <= lat_limit + 1e-4, "item box off road")
		end
	end

	-- 校验规则（spec 2.3）：非法样本须被 rules.track.validate 拒绝
	local function find_text()
		for _, p in ipairs({ "../shared/tracks/track01.json", "./shared/tracks/track01.json", "shared/tracks/track01.json" }) do
			local f = io.open(p, "rb")
			if f then
				local s = f:read("*a")
				f:close()
				return s
			end
		end
	end
	local raw = find_text()
	assert(raw, "track01.json not found for negative samples")
	local function fresh()
		return json.decode(raw)
	end
	local function must_reject(name, mutate)
		local doc = fresh()
		mutate(doc)
		local ok, err = pcall(track_rules.validate, doc, "track01")
		assert(not ok, "invalid sample accepted: " .. name)
		assert(type(err) == "string" and #err > 0, "reject reason missing: " .. name)
	end
	assert(pcall(track_rules.validate, fresh(), "track01"), "valid track must pass validate")
	must_reject("version=1", function(d) d.version = 1 end)
	must_reject("item_boxes missing", function(d) d.item_boxes = nil end)
	must_reject("item_boxes empty", function(d) d.item_boxes = {} end)
	must_reject("item_boxes count>16", function(d)
		local b = d.item_boxes[1]
		table.insert(d.item_boxes, { id = 17, x = b.x, z = b.z, s = b.s })
	end)
	must_reject("id gap", function(d) d.item_boxes[16].id = 17 end)
	must_reject("id duplicate", function(d) d.item_boxes[16].id = 15 end)
	must_reject("lateral>limit", function(d)
		local b1, b4 = d.item_boxes[1], d.item_boxes[4]
		local mx, mz = (b1.x + b4.x) / 2, (b1.z + b4.z) / 2
		local nx, nz = (b4.x - b1.x) / 10.5, (b4.z - b1.z) / 10.5
		b1.x = mx + nx * 7.0
		b1.z = mz + nz * 7.0
	end)
	must_reject("box spacing<1.5m", function(d)
		local b1, b2 = d.item_boxes[1], d.item_boxes[2]
		b2.x = b1.x + 1.0
		b2.z = b1.z
	end)
	must_reject("box near spawn", function(d)
		local b, sp = d.item_boxes[1], d.spawns[1]
		b.x, b.z, b.s = sp.x, sp.z, sp.s
	end)
	must_reject("s out of range", function(d) d.item_boxes[1].s = d.length end)
	must_reject("s negative", function(d) d.item_boxes[1].s = -1 end)
	must_reject("non-finite x", function(d) d.item_boxes[1].x = 0 / 0 end)
	must_reject("missing z", function(d) d.item_boxes[1].z = nil end)

	skynet.error(string.format("TRACK_TEST_OK points=%d length=%.2f blob=%d spawn0=(%.2f,%.2f) item_boxes=%d",
		n, length, #track.blob, track.spawns[1].x, track.spawns[1].z, #boxes))
	skynet.exit()
end)
