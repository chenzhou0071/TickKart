local skynet = require "skynet"
local race = require "rules.race"
local track_rules = require "rules.track"
local default_tuning = require "rules.tuning"
local cfg = require "config"

skynet.start(function()
    -- ---------- config 常量 ----------
    assert(cfg.TOTAL_LAPS == 2, "TOTAL_LAPS")
    assert(cfg.RACE_TIMEOUT_S == 240, "RACE_TIMEOUT_S")
    assert(cfg.RESULTS_DURATION_S == 5, "RESULTS_DURATION_S")
    assert(cfg.FINISH_COAST_S == 5, "FINISH_COAST_S")
    assert(cfg.TUNING_PATH == "service/rules/tuning.lua", "TUNING_PATH")

    -- ---------- tuning 校验与打包 ----------
    assert(race.validate_tuning(default_tuning) == true, "default tuning must be valid")
    assert(#race.TUNING_FIELDS == 27, "TUNING_FIELDS must have 27 fields")
    local tun = race.pack_tuning(default_tuning)
    assert(#tun == 108, "tuning blob must be 108B")
    local vals = { string.unpack("<" .. string.rep("f", 27), tun) }
    assert(math.abs(vals[1] - default_tuning.MAX_SPEED) < 1e-4, "tuning[1] MAX_SPEED")
    assert(math.abs(vals[11] - default_tuning.DRIFT_MIN_SPEED) < 1e-4, "tuning[11] DRIFT_MIN_SPEED")
    assert(math.abs(vals[12] - default_tuning.DRIFT_MIN_STEER) < 1e-4, "tuning[12] DRIFT_MIN_STEER")
    assert(math.abs(vals[23] - default_tuning.TURN_SPEED_FACTOR) < 1e-4, "tuning[23] TURN_SPEED_FACTOR")
    assert(math.abs(vals[24] - default_tuning.DRIFT_SLIP_MAX) < 1e-4, "tuning[24] DRIFT_SLIP_MAX")
    assert(math.abs(vals[27] - default_tuning.DRIFT_COUNTER_GAIN) < 1e-4, "tuning[27] DRIFT_COUNTER_GAIN")
    assert(math.abs(default_tuning.TURN_SPEED_FACTOR - 22.0 / 30.0) < 1e-6, "turn speed cap 22 m/s")

    local function clone_tuning(overrides)
        local t = {}
        for k, v in pairs(default_tuning) do t[k] = v end
        for k, v in pairs(overrides or {}) do t[k] = v end
        return t
    end
    assert(race.validate_tuning(clone_tuning({ DRIFT_MIN_STEER = 0 })) == true, "DRIFT_MIN_STEER=0 allowed")
    assert(race.validate_tuning(clone_tuning({ DRIFT_DECEL_END = default_tuning.DRIFT_DECEL_START })) == true, "END==START allowed")
    local ok, err
    ok, err = race.validate_tuning(clone_tuning({ MAX_SPEED = 0 }))
    assert(ok == nil and tostring(err):find("MAX_SPEED"), "MAX_SPEED=0 rejected")
    ok, err = race.validate_tuning(clone_tuning({ ACCEL = -1 }))
    assert(ok == nil and tostring(err):find("ACCEL"), "negative rejected")
    ok, err = race.validate_tuning(clone_tuning({ BRAKE = "20" }))
    assert(ok == nil and tostring(err):find("BRAKE"), "non-number rejected")
    ok, err = race.validate_tuning(clone_tuning({ BOOST_ACCEL = 0 / 0 }))
    assert(ok == nil and tostring(err):find("BOOST_ACCEL"), "NaN rejected")
    ok, err = race.validate_tuning(clone_tuning({ DRIFT_MIN_STEER = -0.1 }))
    assert(ok == nil and tostring(err):find("DRIFT_MIN_STEER"), "negative DRIFT_MIN_STEER rejected")
    ok, err = race.validate_tuning(clone_tuning({ TURN_SPEED_FACTOR = 0 }))
    assert(ok == nil and tostring(err):find("TURN_SPEED_FACTOR"), "TURN_SPEED_FACTOR=0 rejected")
    ok, err = race.validate_tuning(clone_tuning({ DRIFT_SLIP_MAX = 0 }))
    assert(ok == nil and tostring(err):find("DRIFT_SLIP_MAX"), "DRIFT_SLIP_MAX=0 rejected")
    ok, err = race.validate_tuning(clone_tuning({ DRIFT_COUNTER_GAIN = -0.5 }))
    assert(ok == nil and tostring(err):find("DRIFT_COUNTER_GAIN"), "negative DRIFT_COUNTER_GAIN rejected")
    ok, err = race.validate_tuning(clone_tuning({ DRIFT_DECEL_START = 16, DRIFT_DECEL_END = 15 }))
    assert(ok == nil and tostring(err):find("DRIFT_DECEL_END"), "END < START rejected")
    local t_missing = clone_tuning()
    t_missing.DRAG = nil
    ok, err = race.validate_tuning(t_missing)
    assert(ok == nil and tostring(err):find("DRAG"), "missing field rejected")

    -- ---------- 发车初始化 / KartState 72B 打包往返 ----------
    local track = track_rules.load("track01")
    local n = 4
    local karts = race.make_karts(track.spawns, track.length, n)
    assert(#karts == n, "kart count")
    for i = 1, n do
        local k = karts[i]
        local sp = track.spawns[i]
        assert(k.id == i - 1, "id")
        assert(k.x == sp.x and k.z == sp.z and k.yaw == sp.yaw, "spawn pose")
        assert(k.y == 0 and k.speed == 0 and k.last_input_tick == 0, "initial motion")
        assert(math.abs(k.s - sp.s / track.length) < 1e-6, "initial s")
        assert(k.laps_done == 0 and k.next_cp == 1 and k.rank == i, "initial progress")
        assert(k.drift_t == 0 and k.boost_t == 0 and k.wall_cd == 0, "initial timers")
        assert(k.drift_state == 0 and k.flags == 0 and k.seg == 0xFFFF and k.drift_charge == 0, "initial misc")
        assert(k.slip == 0 and k.drift_dir == 0, "initial slip/drift_dir")
        assert(k.item == 0 and k.spin_t == 0 and k.spin_rate == 0 and k.slow_t == 0 and k.slow_factor == 1, "initial item state")
    end
    local kb = race.pack_karts(karts, n)
    assert(#kb == n * 72, "karts blob size")
    local unpacked = race.unpack_karts(kb, n)
    assert(#unpacked == n, "unpacked count")
    for i = 1, n do
        for field, v in pairs(karts[i]) do
            assert(unpacked[i][field] ~= nil, "unpacked missing " .. field)
            assert(math.abs(unpacked[i][field] - v) < 1e-4, "roundtrip " .. field)
        end
    end
    -- 新字段显式值往返（含非 1.0 slow_factor）与尾部字节偏移
    karts[1].item = 2
    karts[1].spin_t = 1.0
    karts[1].spin_rate = 2 * math.pi * 2.0 / 1.0
    karts[1].slow_t = 1.5
    karts[1].slow_factor = 0.4
    karts[2].item = 3
    karts[2].slow_factor = 0.3
    kb = race.pack_karts(karts, n)
    assert(#kb == n * 72, "karts blob size v3")
    local unpacked2 = race.unpack_karts(kb, n)
    assert(unpacked2[1].item == 2 and unpacked2[2].item == 3, "item roundtrip")
    assert(math.abs(unpacked2[1].spin_t - 1.0) < 1e-4 and math.abs(unpacked2[1].slow_t - 1.5) < 1e-4, "spin/slow roundtrip")
    assert(math.abs(unpacked2[1].spin_rate - 4 * math.pi) < 1e-3 and math.abs(unpacked2[1].slow_factor - 0.4) < 1e-4, "rate/factor roundtrip")
    assert(math.abs(unpacked2[2].slow_factor - 0.3) < 1e-4, "banana slow_factor roundtrip")
    assert(string.unpack("<B", kb, 56) == 2, "item at offset 55")
    assert(math.abs(string.unpack("<f", kb, 57) - 1.0) < 1e-4, "spin_t at offset 56")
    assert(string.unpack("<B", kb, 128) == 3, "kart 2 item at offset 127")
    -- pack_karts 缺省值：缺新字段时按 item=0/spin=0/slow=0/slow_factor=1 打包
    karts[1].item = 0
    karts[1].spin_t = 0
    karts[1].spin_rate = 0
    karts[1].slow_t = 0
    karts[1].slow_factor = 1
    karts[2].item = 0
    karts[2].slow_factor = 1
    local legacy = {}
    for k, v in pairs(karts[1]) do legacy[k] = v end
    legacy.item = nil
    legacy.spin_t = nil
    legacy.spin_rate = nil
    legacy.slow_t = nil
    legacy.slow_factor = nil
    local lb = race.pack_karts({ legacy }, 1)
    assert(#lb == 72, "legacy kart still 72B")
    local lu = race.unpack_karts(lb, 1)[1]
    assert(lu.item == 0 and lu.spin_t == 0 and lu.spin_rate == 0 and lu.slow_t == 0 and lu.slow_factor == 1, "new field defaults")

    -- ---------- KartInput 13B 打包 ----------
    local inputs = {
        { steer = 0.5, throttle = 1.0, brake = 0.0, buttons = 1 },
        { steer = -1.0, throttle = 0.0, brake = 0.5, buttons = 0 },
        { steer = 0.0, throttle = 0.0, brake = 1.0, buttons = 0 },
        { steer = 0.25, throttle = 0.75, brake = 0.0, buttons = 0x06 },
    }
    local ib = race.pack_inputs(inputs, n)
    assert(#ib == n * 13, "inputs blob size")
    for i = 1, n do
        local st, th, br, bt = string.unpack("<fffB", ib, (i - 1) * 13 + 1)
        assert(math.abs(st - inputs[i].steer) < 1e-6 and math.abs(th - inputs[i].throttle) < 1e-6
            and math.abs(br - inputs[i].brake) < 1e-6 and bt == inputs[i].buttons, "input roundtrip")
    end

    -- ---------- 快照单车 31B 打包 ----------
    karts[1].laps_done = 2
    karts[1].rank = 1
    karts[1].drift_state = 1
    karts[1].drift_t = 0.6
    karts[1].flags = 3
    karts[1].last_input_tick = 123
    karts[1].item = 2
    karts[2].drift_state = 2 -- Boost 非蓄力态：charge 必须为 0
    karts[2].drift_t = 0.9
    karts[2].drift_charge = 30000 -- 即使槽非空，Boost 态也必须输出 0
    local sb = race.pack_snapshot_karts(karts, n)
    assert(#sb == n * 31, "snapshot karts blob size")
    local id, x, y, z, yaw, speed, lit, laps, rank, ds, fl, ch, item = string.unpack("<BfffffI4BBBBBB", sb)
    assert(id == 0 and math.abs(x - karts[1].x) < 1e-5 and math.abs(z - karts[1].z) < 1e-5
        and math.abs(yaw - karts[1].yaw) < 1e-5 and speed == 0 and lit == 123
        and laps == 2 and rank == 1 and ds == 1 and fl == 3 and item == 2, "snapshot kart fields")
    assert(ch == 128, "drift_charge 0.6/1.2 -> 128, got " .. tostring(ch))
    assert(string.unpack("<B", sb, 32) == 1, "snapshot kart 1 starts at byte 32")
    assert(string.unpack("<B", sb, 61) == 0, "boost state drift_charge must be 0")
    karts[1].drift_t = 1.2
    local full = race.pack_snapshot_karts(karts, 1)
    assert(string.unpack("<B", full, 30) == 255, "full charge -> 255")
    karts[1].drift_t = 0.5 -- 自定义 charge_time 参数同样生效
    local custom = race.pack_snapshot_karts(karts, 1, 1.0)
    assert(string.unpack("<B", custom, 30) == 128, "custom charge_time 0.5/1.0 -> 128")
    -- 集气槽：非漂移态也输出已存进度（16384/65535 ≈ 0.25 -> 64）
    karts[1].drift_state = 0
    karts[1].drift_t = 0
    karts[1].drift_charge = 16384
    local stored = race.pack_snapshot_karts(karts, 1)
    assert(string.unpack("<B", stored, 30) == 64, "stored charge 0.25 -> 64, got " .. tostring(string.unpack("<B", stored, 30)))
    -- 漂移中：已存槽 + 本次蓄力（0.25 + 0.6/1.2=0.75 -> 191）
    karts[1].drift_state = 1
    karts[1].drift_t = 0.6
    local mixed = race.pack_snapshot_karts(karts, 1)
    assert(string.unpack("<B", mixed, 30) == 191, "stored 0.25 + drift 0.5 -> 191, got " .. tostring(string.unpack("<B", mixed, 30)))
    -- 累加超 1 截断到 255
    karts[1].drift_charge = 65535
    karts[1].drift_t = 1.2
    local clamped = race.pack_snapshot_karts(karts, 1)
    assert(string.unpack("<B", clamped, 30) == 255, "clamped full -> 255")
    assert(string.unpack("<B", clamped, 31) == 2, "snapshot item at byte 31")
    -- flags bit4/bit5 由 spin_t/slow_t 重算（原 flags 里的 bit4/5 先清除）
    karts[1].flags = 0x33
    local stale = race.pack_snapshot_karts(karts, 1)
    assert(string.unpack("<B", stale, 29) == 0x03, "stale bit4/5 cleared, got " .. tostring(string.unpack("<B", stale, 29)))
    karts[1].flags = 3
    karts[1].spin_t = 1.0
    local spin = race.pack_snapshot_karts(karts, 1)
    assert(string.unpack("<B", spin, 29) == 0x13, "spin_t>0 sets bit4, got " .. tostring(string.unpack("<B", spin, 29)))
    karts[1].spin_t = 0
    karts[1].slow_t = 1.5
    local slow = race.pack_snapshot_karts(karts, 1)
    assert(string.unpack("<B", slow, 29) == 0x23, "slow_t>0 sets bit5, got " .. tostring(string.unpack("<B", slow, 29)))
    karts[1].spin_t = 1.0
    local both = race.pack_snapshot_karts(karts, 1)
    assert(string.unpack("<B", both, 29) == 0x33, "spin+slow sets bit4|bit5")
    assert(string.unpack("<B", both, 30) == 255 and string.unpack("<B", both, 31) == 2, "charge/item unaffected by flags")
    karts[1].spin_t = 0
    karts[1].slow_t = 0

    -- ---------- 事件 12B 打包（pack_event） ----------
    assert(race.EVENT_ITEM_GET == 1 and race.EVENT_ITEM_USE == 2 and race.EVENT_HIT == 3, "event constants")
    local ev = race.pack_event(race.EVENT_ITEM_USE, 9, 42, 1, 2, 7, 0)
    assert(#ev == 12, "event blob size")
    local et, ea, eb, ec, eseq, etick, eslot, epad = string.unpack("<BBBBHI4BB", ev)
    assert(et == 2 and ea == 2 and eb == 7 and ec == 0 and eseq == 9 and etick == 42
        and eslot == 1 and epad == 0, "event roundtrip fields")
    assert(ev == string.char(0x02, 0x02, 0x07, 0x00, 0x09, 0x00, 0x2a, 0x00, 0x00, 0x00, 0x01, 0x00),
        "event golden bytes")
    local ev_get = race.pack_event(race.EVENT_ITEM_GET, 1, 100, 3, 12, 2, 0)
    local gt, ga, gb, gc, gs, gtk, gsl, gp = string.unpack("<BBBBHI4BB", ev_get)
    assert(gt == 1 and ga == 12 and gb == 2 and gc == 0 and gs == 1 and gtk == 100 and gsl == 3 and gp == 0, "item_get event")
    local ev_hit = race.pack_event(race.EVENT_HIT, 2, 101, 2, 3, 0, 9)
    local ht, ha, hb, hc, hs, htk, hsl, hp = string.unpack("<BBBBHI4BB", ev_hit)
    assert(ht == 3 and ha == 3 and hb == 0 and hc == 9 and hs == 2 and htk == 101 and hsl == 2 and hp == 0, "hit event")
    local ev_wrap0 = race.pack_event(race.EVENT_ITEM_GET, 65536, 1, 0, 1, 1, 0)
    assert(string.unpack("<H", ev_wrap0, 5) == 0, "seq 65536 -> 0")
    local ev_wrap1 = race.pack_event(race.EVENT_ITEM_GET, 65537, 1, 0, 1, 1, 0)
    assert(string.unpack("<H", ev_wrap1, 5) == 1, "seq 65537 -> 1")
    local ev_max = race.pack_event(race.EVENT_HIT, 65535, 1, 0, 1, 1, 0)
    assert(string.unpack("<H", ev_max, 5) == 65535, "seq 65535 kept")

    local race_slots = {
        { pid = 101, name = "A" }, { pid = 102, name = "B" },
        { pid = 103, name = "C" }, { pid = 104, name = "D" },
    }
    local function mk(ranks)
        local ks = {}
        for i = 1, #ranks do
            ks[i] = { id = i - 1, laps_done = 0, s = 0, rank = ranks[i] }
        end
        return ks
    end

    -- ---------- 稳定名次排序 ----------
    -- 同进度保持上一 tick 名次顺序
    local ks = mk({ 2, 1, 4, 3 })
    local order = race.rank_karts(ks, 4, {})
    assert(table.concat(order, ",") == "2,1,4,3", "stable tie order")
    assert(ks[2].rank == 1 and ks[1].rank == 2 and ks[4].rank == 3 and ks[3].rank == 4, "ranks written")
    -- 进度优先：laps_done + s 降序
    ks = mk({ 1, 2, 3, 4 })
    ks[1].s = 0.5
    ks[2].s = 0.9
    ks[3].laps_done = 1
    ks[3].s = 0.1
    ks[4].s = 0.9
    order = race.rank_karts(ks, 4, {})
    assert(table.concat(order, ",") == "3,2,4,1", "progress order")
    -- 已完成车辆名次固化在未完赛车辆之前
    ks = mk({ 1, 2, 3, 4 })
    ks[1].laps_done = 3
    ks[2].laps_done = 2
    ks[2].s = 0.9
    ks[3].laps_done = 3
    order = race.rank_karts(ks, 4, { 3 })
    assert(table.concat(order, ",") == "3,1,2,4", "finished order fixed")
    assert(ks[3].rank == 1 and ks[2].rank == 3, "finished rank protected")

    -- ---------- 完赛判定 ----------
    ks = mk({ 2, 1, 3, 4 })
    ks[1].laps_done = cfg.TOTAL_LAPS
    ks[2].laps_done = cfg.TOTAL_LAPS
    local finished, finished_order, finish_time_ms = {}, {}, {}
    local events = race.mark_finishes(ks, 4, race_slots, finished, finished_order, finish_time_ms, 5000)
    assert(#events == 2, "two finish events")
    assert(events[1].type == "finish" and events[1].id == 102 and events[1].rank == 1 and events[1].time_ms == 5000, "finish 1")
    assert(events[2].id == 101 and events[2].rank == 2, "finish 2")
    assert(finished[1] == true and finished[2] == true and not finished[3], "finished flags")
    assert(#finished_order == 2 and finished_order[1] == 2 and finished_order[2] == 1, "finished_order")
    assert(finish_time_ms[1] == 5000 and finish_time_ms[2] == 5000, "finish times")
    local again = race.mark_finishes(ks, 4, race_slots, finished, finished_order, finish_time_ms, 6000)
    assert(#again == 0, "no duplicate finish")
    ks[3].laps_done = cfg.TOTAL_LAPS
    local ev3 = race.mark_finishes(ks, 4, race_slots, finished, finished_order, finish_time_ms, 9000)
    assert(#ev3 == 1 and ev3[1].id == 103 and ev3[1].rank == 3 and ev3[1].time_ms == 9000, "third finish")
    assert(finish_time_ms[3] == 9000, "third finish time")

    -- ---------- 圈事件 ----------
    ks = mk({ 1, 2, 3, 4 })
    local prev_laps = { 0, 0, 0, 0 }
    local last_lap_ms = { 0, 0, 0, 0 }
    ks[2].laps_done = 1
    local lev = race.lap_events(ks, 4, race_slots, prev_laps, last_lap_ms, 12345)
    assert(#lev == 1 and lev[1].type == "lap" and lev[1].id == 102 and lev[1].laps_done == 1 and lev[1].lap_ms == 12345, "lap event")
    assert(last_lap_ms[2] == 12345 and last_lap_ms[1] == 0 and prev_laps[2] == 1, "lap state updated")
    local lev2 = race.lap_events(ks, 4, race_slots, prev_laps, last_lap_ms, 13000)
    assert(#lev2 == 0, "unchanged laps no event")
    ks[2].laps_done = 2
    ks[4].laps_done = 1
    local lev3 = race.lap_events(ks, 4, race_slots, prev_laps, last_lap_ms, 20000)
    assert(#lev3 == 2, "multi lap events")
    assert(lev3[1].id == 102 and lev3[1].laps_done == 2 and lev3[1].lap_ms == 20000 - 12345, "lap event 1")
    assert(lev3[2].id == 104 and lev3[2].laps_done == 1 and lev3[2].lap_ms == 20000, "lap event 2")
    assert(last_lap_ms[2] == 20000 and last_lap_ms[4] == 20000, "last_lap_ms second")
    -- 完赛槽位继续过线（laps_done 4）不再发圈事件，prev_laps 仍同步
    ks[2].laps_done = 4
    ks[1].laps_done = 1
    local lev4 = race.lap_events(ks, 4, race_slots, prev_laps, last_lap_ms, 30000, { [2] = true })
    assert(#lev4 == 1 and lev4[1].id == 101 and lev4[1].laps_done == 1, "finished slot no lap event")
    assert(prev_laps[2] == 4 and last_lap_ms[2] == 20000, "finished slot lap state synced")

    -- ---------- 名次变化事件 ----------
    ks = mk({ 1, 2, 3, 4 })
    local old_rank = { 1, 2, 3, 4 }
    ks[1].rank = 2
    ks[2].rank = 1
    local changes = race.rank_changes(ks, 4, race_slots, old_rank)
    assert(#changes == 2, "two rank changes")
    assert(changes[1].id == 102 and changes[1].from == 2 and changes[1].to == 1, "change 1")
    assert(changes[2].id == 101 and changes[2].from == 1 and changes[2].to == 2, "change 2")
    assert(#race.rank_changes(mk({ 1, 2, 3, 4 }), 4, race_slots, old_rank) == 0, "no rank change")

    -- ---------- 全员完赛判定（忽略 abandoned） ----------
    assert(race.all_finished(4, {}, {}) == false, "none finished")
    assert(race.all_finished(4, { 1, 2, 3, 4 }, {}) == true, "all finished")
    assert(race.all_finished(4, { 1, 2 }, {}) == false, "half finished")
    local abandoned = { [3] = true, [4] = true }
    assert(race.all_finished(4, { 1, 2 }, abandoned) == true, "active finished, abandoned ignored")
    assert(race.all_finished(4, { 1 }, abandoned) == false, "one active unfinished")
    local all_abandoned = { [1] = true, [2] = true, [3] = true, [4] = true }
    assert(race.all_finished(4, {}, all_abandoned) == true, "no active karts ends race")

    -- ---------- 结果表（超时/未完赛/保留离场条目） ----------
    ks = mk({ 1, 2, 3, 4 })
    ks[1].laps_done = 2
    ks[1].rank = 1
    ks[2].laps_done = 1
    ks[2].rank = 3
    ks[3].laps_done = 2
    ks[3].rank = 2
    ks[4].laps_done = 0
    ks[4].rank = 4
    finished = { [1] = true }
    finished_order = { 1 }
    finish_time_ms = { [1] = 77777 }
    local results = race.build_results(race_slots, ks, finished_order, finish_time_ms, 4)
    assert(#results == 4, "results count")
    assert(results[1].id == 101 and results[1].name == "A" and results[1].rank == 1
        and results[1].laps == 2 and results[1].time_ms == 77777 and results[1].finished == true, "result 1")
    assert(results[2].id == 103 and results[2].rank == 2 and results[2].laps == 2
        and results[2].finished == false and results[2].time_ms == 0, "result 2 unfinished")
    assert(results[3].id == 102 and results[3].rank == 3 and results[3].laps == 1, "result 3 DNF")
    assert(results[4].id == 104, "result 4")
    local timeout_results = race.build_results(race_slots, ks, {}, {}, 4)
    assert(timeout_results[1].finished == false and timeout_results[1].time_ms == 0
        and timeout_results[1].laps == 2, "timeout results keep laps and DNF")
    -- 完赛后继续跑：laps_done 超过 TOTAL_LAPS 时结果与圈数封顶为 2
    ks[1].laps_done = 4
    ks[3].laps_done = 5
    finished_order = { 1, 3 }
    finish_time_ms = { [1] = 77777, [3] = 88888 }
    local capped = race.build_results(race_slots, ks, finished_order, finish_time_ms, 4)
    assert(capped[1].id == 101 and capped[1].laps == 2 and capped[1].finished == true, "finished laps clamped")
    assert(capped[2].id == 103 and capped[2].laps == 2 and capped[2].time_ms == 88888, "finished second clamped")

    skynet.error("RACE_TEST_OK", string.format("fields=%d results=%d", #race.TUNING_FIELDS, #results))
    skynet.exit()
end)
