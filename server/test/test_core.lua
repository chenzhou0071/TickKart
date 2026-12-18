local skynet = require "skynet"

skynet.start(function()
    local core = require "tickkart_core"
    local track = require("rules.track").load("track01")
    local tuning = require "rules.tuning"

    assert(core.STATE_SIZE == 55, "STATE_SIZE")
    assert(core.INPUT_SIZE == 13, "INPUT_SIZE")
    assert(core.TUNING_SIZE == 108, "TUNING_SIZE")
    assert(core.TRACK_HEADER_SIZE == 24, "TRACK_HEADER_SIZE")
    assert(core.TRACK_POINT_SIZE == 12, "TRACK_POINT_SIZE")

    -- Tuning 表必须覆盖 sim.h 的全部 27 个字段且顺序固定
    local fields = {
        "MAX_SPEED", "ACCEL", "BRAKE", "DRAG", "REVERSE_MAX_SPEED", "REVERSE_ACCEL",
        "OVERSPEED_DECEL", "TURN_RATE", "GRIP_MIN", "DRIFT_CHARGE_TIME", "DRIFT_MIN_SPEED",
        "DRIFT_MIN_STEER", "DRIFT_DECEL_START", "DRIFT_DECEL_END", "DRIFT_TURN_GAIN",
        "BOOST_TIME", "BOOST_MAX_SPEED_FACTOR", "BOOST_ACCEL", "WALL_LOSS", "WALL_COOLDOWN",
        "CAR_RADIUS", "CAR_LOSS", "TURN_SPEED_FACTOR", "DRIFT_SLIP_MAX", "DRIFT_SLIP_BUILD",
        "DRIFT_SLIP_RECOVER", "DRIFT_COUNTER_GAIN",
    }
    local args = {}
    for i, k in ipairs(fields) do
        assert(type(tuning[k]) == "number", "tuning missing " .. k)
        args[i] = tuning[k]
    end
    -- Lua 5.4 string.pack 不支持重复计数（27f），动态拼格式串
    local tun = string.pack("<" .. string.rep("f", #args), table.unpack(args))
    assert(#tun == core.TUNING_SIZE, "tuning pack size")

    -- spawns 无 slot 字段：1 号出生点（数组索引 1）对应车辆 id=0
    local spawn = track.spawns[1]
    -- KartState 布局（55B，pack(1)）：B f f f f f I4 f f f f B B B B B H H f b
    local st = string.pack("<BfffffI4ffffBBBBBHHfb",
        0,                                  -- id
        spawn.x, 0, spawn.z, spawn.yaw, 0,  -- x y z yaw speed
        0,                                  -- last_input_tick
        spawn.s / track.length,             -- s（归一化进度）
        0, 0, 0,                            -- drift_t boost_t wall_cd
        0, 1, 1, 0, 0,                      -- laps_done next_cp rank drift_state flags
        0xFFFF, 0,                          -- seg（无缓存） drift_charge（集气槽）
        0, 0)                               -- slip drift_dir
    -- KartInput 布局（13B）：f f f B
    local inp = string.pack("<fffB", 0, 1, 0, 0)
    assert(#st == core.STATE_SIZE and #inp == core.INPUT_SIZE, "blob size")

    local out = core.sim_step(st, inp, 1, track.blob, tun, 1 / 30)
    assert(#out == core.STATE_SIZE, "out size")
    local id, x, y, z, yaw, speed, lit, s, drift_t, boost_t, wall_cd,
          laps, next_cp, rank, drift_state, flags, seg, drift_charge, slip, drift_dir =
        string.unpack("<BfffffI4ffffBBBBBHHfb", out)
    assert(id == 0 and rank == 1 and laps == 0 and next_cp == 1, "identity fields")
    assert(y == 0, "y must stay 0")
    assert(math.abs(speed - (tuning.ACCEL - tuning.DRAG) / 30) < 1e-3,
        string.format("speed=%.4f", speed))
    local fwd = (x - spawn.x) * math.sin(spawn.yaw) + (z - spawn.z) * math.cos(spawn.yaw)
    assert(fwd > 0.005, string.format("forward displacement=%.5f", fwd))
    assert(math.abs(x - spawn.x) <= 0.02 and math.abs(z - spawn.z) <= 0.02, "moved too far")
    local s_m = s * track.length
    assert(math.abs(s_m - spawn.s - fwd) < 0.01,
        string.format("progress mismatch: s_m=%.5f spawn.s=%.5f fwd=%.5f", s_m, spawn.s, fwd))
    assert(drift_t == 0 and boost_t == 0 and wall_cd == 0, "timers must stay 0")
    assert(drift_state == 0 and flags == 0 and drift_charge == 0, "state flags")
    assert(slip == 0 and drift_dir == 0, "straight line no slip/drift_dir")

    -- 非法参数必须抛错（错误文本断言用 plain find，避免 `-` 被当 Lua pattern）
    local ok_dt, err_dt = pcall(core.sim_step, st, inp, 1, track.blob, tun, 0)
    assert(not ok_dt and string.find(tostring(err_dt), "sim_step failed rc=-2", 1, true),
        "bad dt must fail: " .. tostring(err_dt))
    local ok_sz, err_sz = pcall(core.sim_step, string.sub(st, 1, 10), inp, 1, track.blob, tun, 1 / 30)
    assert(not ok_sz and string.find(tostring(err_sz), "blob size mismatch", 1, true),
        "bad state size must fail: " .. tostring(err_sz))
    local ok_tun, err_tun = pcall(core.sim_step, st, inp, 1, track.blob, string.sub(tun, 1, 8), 1 / 30)
    assert(not ok_tun and string.find(tostring(err_tun), "tuning blob size", 1, true),
        "bad tuning size must fail: " .. tostring(err_tun))

    skynet.error(string.format("CORE_STEP_OK speed=%.4f fwd=%.5f s=%.6f", speed, fwd, s))
    skynet.exit()
end)
