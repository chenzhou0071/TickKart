local skynet = require "skynet"

skynet.start(function()
	local track = require("rules.track").load("track01")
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
	skynet.error(string.format("TRACK_TEST_OK points=%d length=%.2f blob=%d spawn0=(%.2f,%.2f)", n, length, #track.blob, track.spawns[1].x, track.spawns[1].z))
	skynet.exit()
end)
