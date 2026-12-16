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
	local xs = { track.spawns[1].x, track.spawns[2].x, track.spawns[3].x, track.spawns[4].x }
	table.sort(xs)
	for i = 1, 3 do
		assert(math.abs((xs[i + 1] - xs[i]) - track.road_width / 4) < 1e-3, "spawns must be evenly spaced")
	end
	assert(#track.blob == 24 + 12 * #track.points, "blob size")
	local magic, ver, rsv, n, cps, length, width = string.unpack("<I4I2I2I4I4ff", track.blob)
	assert(magic == 0x31544B54, "magic")
	assert(ver == 1 and rsv == 0, "version/reserved")
	assert(n == #track.points and cps == 8, "header counts")
	assert(math.abs(length - track.length) < 1e-3, "length")
	assert(math.abs(width - 12.0) < 1e-3, "road_width")
	local px, pz, ps = string.unpack("<fff", track.blob, 25)
	assert(math.abs(px - track.points[1].x) < 1e-3 and math.abs(pz - track.points[1].z) < 1e-3 and ps == 0, "point0")
	skynet.error(string.format("TRACK_TEST_OK points=%d length=%.2f blob=%d spawn0=(%.2f,%.2f)", n, length, #track.blob, track.spawns[1].x, track.spawns[1].z))
	skynet.exit()
end)
