local skynet = require "skynet"

skynet.start(function()
    local core = require "tickkart_core"
    local track = require("rules.track").load("track01")
    local tuning = require "rules.tuning"
    local items = require "rules.items"

    assert(core.STATE_SIZE == 72, "STATE_SIZE")
    assert(core.INPUT_SIZE == 13, "INPUT_SIZE")
    assert(core.TUNING_SIZE == 108, "TUNING_SIZE")
    assert(core.TRACK_HEADER_SIZE == 24, "TRACK_HEADER_SIZE")
    assert(core.TRACK_POINT_SIZE == 12, "TRACK_POINT_SIZE")
    -- items.h 常量与结构尺寸（spec 3.4/3.6）
    assert(core.ITEM_NONE == 0 and core.ITEM_BOOST == 1
        and core.ITEM_MISSILE == 2 and core.ITEM_BANANA == 3, "ITEM_*")
    assert(core.ITEM_MAX_BOXES == 16 and core.ITEM_MAX_MISSILES == 8
        and core.ITEM_MAX_BANANAS == 8, "ITEM_MAX_*")
    assert(core.ITEM_BOX_SIZE == 16 and core.ITEM_MISSILE_SIZE == 20
        and core.ITEM_BANANA_SIZE == 16, "ITEM_*_SIZE")
    assert(core.ITEMS_CONFIG_SIZE == 64, "ITEMS_CONFIG_SIZE")
    assert(core.MISSILE_WORLD_SIZE == 160 and core.BANANA_WORLD_SIZE == 128, "WORLD_SIZE")
    assert(core.FLAG_SPIN == 0x10 and core.FLAG_SLOW == 0x20, "FLAG_*")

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

    -- KartState 布局（72B，pack(1)）：B f f f f f I4 f f f f B B B B B H H f b B f f f f
    local STATE_FMT = "<BfffffI4ffffBBBBBHHfbBffff"
    local function pack_state(k)
        return string.pack(STATE_FMT,
            k.id or 0, k.x or 0, k.y or 0, k.z or 0, k.yaw or 0, k.speed or 0,
            k.last_input_tick or 0, k.s or 0, k.drift_t or 0, k.boost_t or 0, k.wall_cd or 0,
            k.laps_done or 0, k.next_cp or 1, k.rank or 1, k.drift_state or 0, k.flags or 0,
            k.seg or 0xFFFF, k.drift_charge or 0, k.slip or 0, k.drift_dir or 0,
            k.item or 0, k.spin_t or 0, k.spin_rate or 0, k.slow_t or 0, k.slow_factor or 1)
    end
    local function unpack_state(blob, off)
        local id, x, y, z, yaw, speed, lit, s, drift_t, boost_t, wall_cd,
              laps, next_cp, rank, drift_state, flags, seg, drift_charge, slip, drift_dir,
              item, spin_t, spin_rate, slow_t, slow_factor =
            string.unpack(STATE_FMT, blob, off or 1)
        return { id = id, x = x, y = y, z = z, yaw = yaw, speed = speed,
            last_input_tick = lit, s = s, drift_t = drift_t, boost_t = boost_t,
            wall_cd = wall_cd, laps_done = laps, next_cp = next_cp, rank = rank,
            drift_state = drift_state, flags = flags, seg = seg, drift_charge = drift_charge,
            slip = slip, drift_dir = drift_dir, item = item, spin_t = spin_t,
            spin_rate = spin_rate, slow_t = slow_t, slow_factor = slow_factor }
    end

    -- spawns 无 slot 字段：1 号出生点（数组索引 1）对应车辆 id=0
    local spawn = track.spawns[1]
    local st = pack_state({
        id = 0,
        x = spawn.x, z = spawn.z, yaw = spawn.yaw, speed = 0,
        s = spawn.s / track.length,
    })
    -- KartInput 布局（13B）：f f f B
    local inp = string.pack("<fffB", 0, 1, 0, 0)
    assert(#st == core.STATE_SIZE and #inp == core.INPUT_SIZE, "blob size")

    local out = core.sim_step(st, inp, 1, track.blob, tun, 1 / 30)
    assert(#out == core.STATE_SIZE, "out size")
    local ks = unpack_state(out)
    assert(ks.id == 0 and ks.rank == 1 and ks.laps_done == 0 and ks.next_cp == 1, "identity fields")
    assert(ks.y == 0, "y must stay 0")
    local speed = ks.speed
    assert(math.abs(speed - (tuning.ACCEL - tuning.DRAG) / 30) < 1e-3,
        string.format("speed=%.4f", speed))
    local fwd = (ks.x - spawn.x) * math.sin(spawn.yaw) + (ks.z - spawn.z) * math.cos(spawn.yaw)
    assert(fwd > 0.005, string.format("forward displacement=%.5f", fwd))
    assert(math.abs(ks.x - spawn.x) <= 0.02 and math.abs(ks.z - spawn.z) <= 0.02, "moved too far")
    local s_m = ks.s * track.length
    assert(math.abs(s_m - spawn.s - fwd) < 0.01,
        string.format("progress mismatch: s_m=%.5f spawn.s=%.5f fwd=%.5f", s_m, spawn.s, fwd))
    assert(ks.drift_t == 0 and ks.boost_t == 0 and ks.wall_cd == 0, "timers must stay 0")
    assert(ks.drift_state == 0 and ks.flags == 0 and ks.drift_charge == 0, "state flags")
    assert(ks.slip == 0 and ks.drift_dir == 0, "straight line no slip/drift_dir")
    assert(ks.item == 0 and ks.spin_t == 0 and ks.spin_rate == 0
        and ks.slow_t == 0 and ks.slow_factor == 1, "item/spin/slow fields idle")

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

    -- ---------- items 绑定：配置校验 ----------
    local cfg = items.pack(items)
    assert(#cfg == core.ITEMS_CONFIG_SIZE, "cfg size")
    assert(core.items_config_valid(cfg) == true, "default cfg valid")
    local bad_cfg = string.pack("<f", 0) .. string.sub(cfg, 5) -- PICKUP_RADIUS=0
    assert(#bad_cfg == core.ITEMS_CONFIG_SIZE and core.items_config_valid(bad_cfg) == false,
        "PICKUP_RADIUS=0 invalid")
    local ok_cfg, err_cfg = pcall(core.items_config_valid, string.sub(cfg, 1, 63))
    assert(not ok_cfg and string.find(tostring(err_cfg), "items_config_valid", 1, true),
        "bad cfg size must error: " .. tostring(err_cfg))

    -- ---------- items_boxes_step：拾取/冷却/重生 ----------
    -- 箱 0 在 (0.5, 0.5) 距原点 0.707 <= PICKUP_RADIUS；箱 1 在 (50, 50) 太远
    local boxes_in = string.pack("<fffBxxx", 0.5, 0.5, 0, 1)
        .. string.pack("<fffBxxx", 50, 50, 0, 1)
    local k_origin = pack_state({ id = 0, x = 0, z = 0 })
    local nb, picks = core.items_boxes_step(boxes_in, 2, k_origin, 1, 1, cfg, 1 / 30)
    assert(#nb == 2 * core.ITEM_BOX_SIZE, "boxes out size")
    local bx, bz, bt, bactive = string.unpack("<fffB", nb, 1)
    assert(math.abs(bx - 0.5) < 1e-5 and math.abs(bz - 0.5) < 1e-5, "box 0 pos kept")
    assert(bactive == 0, "picked box inactive")
    assert(math.abs(bt - items.BOX_RESPAWN_S) < 1e-4, string.format("respawn_t=%.4f", bt))
    assert(#picks == 1 + 2, "one pick blob size")
    local pcnt, pki, pbi = string.unpack("<BBB", picks, 1)
    assert(pcnt == 1 and pki == 0 and pbi == 0, "pick kart/box")
    local bx1, bz1, _, ba1 = string.unpack("<fffB", nb, 1 + core.ITEM_BOX_SIZE)
    assert(math.abs(bx1 - 50) < 1e-5 and math.abs(bz1 - 50) < 1e-5 and ba1 == 1, "box 1 untouched")
    -- 已有道具（item=2）的车不拾取
    local nb_full, picks_full = core.items_boxes_step(boxes_in, 2,
        pack_state({ id = 0, x = 0, z = 0, item = 2 }), 1, 1, cfg, 1 / 30)
    assert(#picks_full == 1 and string.unpack("<B", picks_full, 1) == 0, "item slot full: no pick")
    assert(#nb_full == 2 * core.ITEM_BOX_SIZE, "boxes out size (full)")
    -- 远离车辆 dt=BOX_RESPAWN_S：箱 0 冷却到点重生 active=1 respawn_t=0
    local nb_re, picks_re = core.items_boxes_step(nb, 2, pack_state({ id = 0, x = 100, z = 100 }),
        1, 1, cfg, items.BOX_RESPAWN_S)
    local rx, rz, rt, ractive = string.unpack("<fffB", nb_re, 1)
    assert(math.abs(rx - 0.5) < 1e-5 and math.abs(rz - 0.5) < 1e-5, "respawn box pos")
    assert(ractive == 1 and rt == 0, "box respawned")
    assert(#picks_re == 1 and string.unpack("<B", picks_re, 1) == 0, "no pick when far")

    -- ---------- items_fire_missile：车头生成并朝锁定目标 / 满槽失败 ----------
    -- 车 0 在原点朝 +z（s=0）；车 1 在 (5,0) 进度领先（s=0.3）
    local kblob2 = pack_state({ id = 0, x = 0, z = 0, yaw = 0, s = 0 })
        .. pack_state({ id = 1, x = 5, z = 0, yaw = 0, s = 0.3 })
    assert(#kblob2 == 2 * core.STATE_SIZE, "2 karts size")
    local missiles0 = string.rep("\0", core.MISSILE_WORLD_SIZE)
    local nm, ok_m = core.items_fire_missile(missiles0, 1, 0, kblob2, 2, 3, cfg)
    assert(ok_m == true and #nm == core.MISSILE_WORLD_SIZE, "fire ok / world size")
    -- 注：unpack 的 x padding 不返回值，仅 pack 时写 0 填充
    local mid, mowner, mactive, mpad, mx, mz, myaw, mtarget =
        string.unpack("<BBBBfffbxxx", nm, 1)
    assert(mid == 1 and mowner == 0 and mactive == 1 and mpad == 0, "missile header")
    assert(math.abs(mx) < 1e-5 and math.abs(mz - items.MISSILE_LAUNCH_FORWARD_M) < 1e-4,
        "missile launch forward")
    -- 发射即在车头朝锁定目标 kart1 (5,0)：yaw = atan2(5 - 0, 0 - 1.5)
    local exp_yaw = math.atan(5, -items.MISSILE_LAUNCH_FORWARD_M)
    assert(math.abs(myaw - exp_yaw) < 1e-4, "missile yaw aims at target")
    assert(mtarget == 1, "missile target = front other kart")
    -- 8 槽全满：ok=false，missiles_blob 原样返回
    local full_slot = string.pack("<BBBBfffbxxx", 7, 0, 1, 0, 1, 2, 0, -1)
    local full_world = string.rep(full_slot, core.ITEM_MAX_MISSILES)
    local nf, ok_f = core.items_fire_missile(full_world, 2, 0, kblob2, 2, 3, cfg)
    assert(ok_f == false and nf == full_world, "full world: ok=false and unchanged")

    -- ---------- items_drop_banana：后方放置 ----------
    local bananas0 = string.rep("\0", core.BANANA_WORLD_SIZE)
    local nbn = core.items_drop_banana(bananas0, 1, 0, kblob2, 2, cfg)
    assert(#nbn == core.BANANA_WORLD_SIZE, "banana world size")
    local bid, bowner, bactive, bpad, bnx, bnz, bage = string.unpack("<BBBBfff", nbn, 1)
    assert(bid == 1 and bowner == 0 and bactive == 1 and bpad == 0, "banana header")
    assert(math.abs(bnx) < 1e-5 and bage == 0, "banana x/age")
    assert(math.abs(bnz + items.BANANA_DROP_BACK_M) < 1e-4, "banana drop back")

    -- ---------- items_advance：导弹命中 / 香蕉命中 / 香蕉不伤放置者 ----------
    local m_world = string.pack("<BBBBfffbxxx", 7, 0, 1, 0, 4.0, 0, math.pi / 2, 1)
        .. string.rep("\0", (core.ITEM_MAX_MISSILES - 1) * core.ITEM_MISSILE_SIZE)
    local b_world = string.rep("\0", core.BANANA_WORLD_SIZE)
    local k_in = pack_state({ id = 0, x = 0, z = 0, speed = 10 })
        .. pack_state({ id = 1, x = 5, z = 0, speed = 10, s = 0.3 })
    -- 导弹 (4,0) 朝 +x，dt=1/30 前进 1.333m 到 (5.333,0)，距目标车 1 (5,0) 0.333 <= 1.8 → 命中
    local nm2, nb2, nk2, hits = core.items_advance(m_world, b_world, k_in, 2, 3, cfg, 1 / 30)
    assert(#nm2 == core.MISSILE_WORLD_SIZE and #nb2 == core.BANANA_WORLD_SIZE
        and #nk2 == 2 * core.STATE_SIZE, "advance blob sizes")
    local _, _, mact2 = string.unpack("<BBB", nm2, 1)
    assert(mact2 == 0, "missile deactivated after hit")
    local hcnt, hsrc, hatt, htgt, heid = string.unpack("<BBBBB", hits, 1)
    assert(hcnt == 1 and #hits == 1 + 4, "one hit blob")
    assert(hsrc == core.ITEM_MISSILE and hatt == 0 and htgt == 1 and heid == 7, "missile hit fields")
    local k1 = unpack_state(nk2, 1 + core.STATE_SIZE)
    assert(math.abs(k1.speed - 10 * items.MISSILE_SLOW_FACTOR) < 1e-3, "missile hit slow speed")
    assert(math.abs(k1.spin_t - items.MISSILE_SPIN_S) < 1e-4, "missile hit spin_t")
    assert(math.abs(k1.slow_t - items.MISSILE_SLOW_S) < 1e-4, "missile hit slow_t")
    assert(math.abs(k1.slow_factor - items.MISSILE_SLOW_FACTOR) < 1e-4, "missile hit slow_factor")
    assert(math.abs(k1.spin_rate - 2 * math.pi * items.SPIN_TURNS / items.MISSILE_SPIN_S) < 1e-3,
        "missile hit spin_rate")
    -- 香蕉在 (5,0)：车 0 是放置者（在原点不受影响），车 1 在 (5,0) 命中
    local b_slot = string.pack("<BBBBfff", 9, 0, 1, 0, 5.0, 0, 0)
    local b_world2 = b_slot .. string.rep("\0", (core.ITEM_MAX_BANANAS - 1) * core.ITEM_BANANA_SIZE)
    local m_world0 = string.rep("\0", core.MISSILE_WORLD_SIZE)
    local nm3, nb3, nk3, hits3 = core.items_advance(m_world0, b_world2, k_in, 2, 3, cfg, 1 / 30)
    assert(#nm3 == core.MISSILE_WORLD_SIZE and #nb3 == core.BANANA_WORLD_SIZE
        and #nk3 == 2 * core.STATE_SIZE, "banana advance blob sizes")
    local hcnt3, hsrc3, hatt3, htgt3, heid3 = string.unpack("<BBBBB", hits3, 1)
    assert(hcnt3 == 1 and hsrc3 == core.ITEM_BANANA and hatt3 == 0 and htgt3 == 1 and heid3 == 9,
        "banana hit fields")
    local bk1 = unpack_state(nk3, 1 + core.STATE_SIZE)
    assert(math.abs(bk1.speed - 10 * items.BANANA_SLOW_FACTOR) < 1e-3, "banana hit slow speed")
    assert(math.abs(bk1.spin_t - items.BANANA_SPIN_S) < 1e-4, "banana hit spin_t")
    assert(math.abs(bk1.slow_t - items.BANANA_SLOW_S) < 1e-4, "banana hit slow_t")
    assert(math.abs(bk1.slow_factor - items.BANANA_SLOW_FACTOR) < 1e-4, "banana hit slow_factor")
    -- 香蕉放在放置者脚下（车 0 在原点）永久不伤放置者
    local b_self = string.pack("<BBBBfff", 10, 0, 1, 0, 0, 0, 0)
        .. string.rep("\0", (core.ITEM_MAX_BANANAS - 1) * core.ITEM_BANANA_SIZE)
    local _, _, _, hits4 = core.items_advance(m_world0, b_self,
        pack_state({ id = 0, x = 0, z = 0 }), 1, 1, cfg, 1 / 30)
    assert(string.unpack("<B", hits4, 1) == 0, "banana never hits owner")

    -- ---------- items 绑定：非法长度/参数必须抛错（luaL_error 含函数名） ----------
    local function expect_err(fn, label, needle)
        local ok, err = pcall(fn)
        assert(not ok, label .. " must error")
        assert(string.find(tostring(err), needle, 1, true), label .. " err: " .. tostring(err))
    end
    expect_err(function()
        return core.items_boxes_step(string.sub(boxes_in, 1, 15), 1, k_origin, 1, 1, cfg, 1 / 30)
    end, "boxes size mismatch", "items_boxes_step")
    expect_err(function()
        return core.items_boxes_step(boxes_in, 17, k_origin, 1, 1, cfg, 1 / 30)
    end, "box_n out of range", "items_boxes_step")
    expect_err(function()
        return core.items_boxes_step(boxes_in, 2, string.sub(k_origin, 1, 55), 1, 1, cfg, 1 / 30)
    end, "karts size mismatch", "items_boxes_step")
    expect_err(function()
        return core.items_boxes_step(boxes_in, 2, k_origin, 1, 1, string.sub(cfg, 1, 63), 1 / 30)
    end, "cfg size mismatch", "items_boxes_step")
    expect_err(function()
        return core.items_boxes_step(boxes_in, 2, k_origin, 1, 1, cfg, 0)
    end, "dt zero", "items_boxes_step failed rc=-2")
    expect_err(function()
        return core.items_fire_missile(string.rep("\0", 30), 1, 0, kblob2, 2, 3, cfg)
    end, "missiles size mismatch", "items_fire_missile")
    expect_err(function()
        return core.items_fire_missile(missiles0, 0, 0, kblob2, 2, 3, cfg)
    end, "missile id 0", "items_fire_missile failed rc=-2")
    expect_err(function()
        return core.items_fire_missile(missiles0, 1, 2, kblob2, 2, 3, cfg)
    end, "owner out of range", "items_fire_missile failed rc=-2")
    expect_err(function()
        return core.items_drop_banana(string.rep("\0", 10), 1, 0, kblob2, 2, cfg)
    end, "bananas size mismatch", "items_drop_banana")
    expect_err(function()
        return core.items_drop_banana(bananas0, 1, 0, kblob2, 2, string.sub(cfg, 1, 8))
    end, "banana cfg size mismatch", "items_drop_banana")
    expect_err(function()
        return core.items_advance(string.rep("\0", 30), b_world, kblob2, 2, 3, cfg, 1 / 30)
    end, "advance missiles size mismatch", "items_advance")
    expect_err(function()
        return core.items_advance(m_world0, string.rep("\0", 10), kblob2, 2, 3, cfg, 1 / 30)
    end, "advance bananas size mismatch", "items_advance")
    expect_err(function()
        return core.items_advance(m_world0, b_world, string.sub(kblob2, 1, 72), 2, 3, cfg, 1 / 30)
    end, "advance karts size mismatch", "items_advance")
    expect_err(function()
        return core.items_advance(m_world0, b_world, kblob2, 2, 3, cfg, 0)
    end, "advance dt zero", "items_advance failed rc=-2")

    skynet.error(string.format("CORE_TEST_OK speed=%.4f fwd=%.5f s=%.6f items=1",
        speed, fwd, ks.s))
    skynet.exit()
end)
