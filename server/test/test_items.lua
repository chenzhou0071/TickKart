local skynet = require "skynet"
local items = require "rules.items"
local track_rules = require "rules.track"
local cfg = require "config"

local function clone_items(overrides)
    local t = {}
    for k, v in pairs(items) do t[k] = (type(v) == "table") and nil or v end
    -- 深拷贝 DRAW，避免修改默认表
    local d = {}
    for seg, w in pairs(items.DRAW) do
        local cw = {}
        for key, val in pairs(w) do cw[key] = val end
        d[seg] = cw
    end
    t.DRAW = d
    t.version = items.version
    for k, v in pairs(overrides or {}) do t[k] = v end
    return t
end

skynet.start(function()
    -- ---------- config 常量 ----------
    assert(cfg.ITEMS_PATH == "service/rules/items.lua", "ITEMS_PATH")

    -- ---------- 模块常量与默认字段 ----------
    assert(items.ITEM_NONE == 0 and items.ITEM_BOOST == 1
        and items.ITEM_MISSILE == 2 and items.ITEM_BANANA == 3, "ITEM_* constants")
    assert(#items.CONFIG_FIELDS == 16, "CONFIG_FIELDS must have 16 fields")
    local expect_fields = {
        "PICKUP_RADIUS", "BOX_RESPAWN_S",
        "MISSILE_SPEED", "MISSILE_TURN_RATE", "MISSILE_HIT_RADIUS",
        "MISSILE_SPIN_S", "MISSILE_SLOW_S", "MISSILE_SLOW_FACTOR", "MISSILE_LAUNCH_FORWARD_M",
        "BANANA_MAX_PER_OWNER", "BANANA_HIT_RADIUS",
        "BANANA_SPIN_S", "BANANA_SLOW_S", "BANANA_SLOW_FACTOR", "BANANA_DROP_BACK_M",
        "SPIN_TURNS",
    }
    for i = 1, 16 do
        assert(items.CONFIG_FIELDS[i] == expect_fields[i], "CONFIG_FIELDS order " .. i)
        assert(type(items[expect_fields[i]]) == "number", "default field " .. expect_fields[i])
    end
    assert(items.version == 1, "version")
    assert(items.MISSILE_SPIN_S == 1.35, "default missile stun seconds")
    assert(items.BANANA_SPIN_S == 1.2, "default banana spin seconds")
    assert(items.BANANA_SLOW_S == 1.4, "default banana slow seconds")
    assert(items.BANANA_SLOW_FACTOR == 0.3, "default banana slow factor")
    assert(type(items.DRAW) == "table", "DRAW table")
    -- 默认权重表（spec 4.1）
    assert(items.DRAW.lead.boost == 30 and items.DRAW.lead.missile == 30 and items.DRAW.lead.banana == 40, "DRAW.lead")
    assert(items.DRAW.mid.boost == 35 and items.DRAW.mid.missile == 35 and items.DRAW.mid.banana == 30, "DRAW.mid")
    assert(items.DRAW.trail.boost == 45 and items.DRAW.trail.missile == 45 and items.DRAW.trail.banana == 10, "DRAW.trail")

    -- ---------- validate：默认表与非法配置 ----------
    assert(items.validate(items) == true, "default items must be valid")
    assert(items.validate(clone_items()) == true, "cloned default must be valid")
    local ok, err
    ok, err = items.validate(nil)
    assert(ok == nil and err ~= nil, "non-table rejected")
    ok, err = items.validate(clone_items({ MISSILE_SLOW_FACTOR = 1, BANANA_SLOW_FACTOR = 1, BANANA_MAX_PER_OWNER = 8 }))
    assert(ok == true, "boundary slow_factor=1 and max_per_owner=8 allowed")
    ok, err = items.validate(clone_items({ BANANA_MAX_PER_OWNER = 1 }))
    assert(ok == true, "max_per_owner=1 allowed")

    ok, err = items.validate(clone_items({ PICKUP_RADIUS = 0 }))
    assert(ok == nil and tostring(err):find("PICKUP_RADIUS"), "zero rejected")
    ok, err = items.validate(clone_items({ MISSILE_TURN_RATE = -1 }))
    assert(ok == nil and tostring(err):find("MISSILE_TURN_RATE"), "negative rejected")
    ok, err = items.validate(clone_items({ BOX_RESPAWN_S = "3" }))
    assert(ok == nil and tostring(err):find("BOX_RESPAWN_S"), "non-number rejected")
    ok, err = items.validate(clone_items({ MISSILE_HIT_RADIUS = 0 / 0 }))
    assert(ok == nil and tostring(err):find("MISSILE_HIT_RADIUS"), "NaN rejected")
    ok, err = items.validate(clone_items({ SPIN_TURNS = math.huge }))
    assert(ok == nil and tostring(err):find("SPIN_TURNS"), "inf rejected")
    local missing = clone_items()
    missing.DRAG = nil
    missing.SPIN_TURNS = nil
    ok, err = items.validate(missing)
    assert(ok == nil and tostring(err):find("SPIN_TURNS"), "missing field rejected")

    -- 倍率必须在 (0,1]
    ok, err = items.validate(clone_items({ MISSILE_SLOW_FACTOR = 0 }))
    assert(ok == nil and tostring(err):find("MISSILE_SLOW_FACTOR"), "missile factor 0 rejected")
    ok, err = items.validate(clone_items({ MISSILE_SLOW_FACTOR = 1.1 }))
    assert(ok == nil and tostring(err):find("MISSILE_SLOW_FACTOR"), "missile factor >1 rejected")
    ok, err = items.validate(clone_items({ BANANA_SLOW_FACTOR = 0 }))
    assert(ok == nil and tostring(err):find("BANANA_SLOW_FACTOR"), "banana factor 0 rejected")
    ok, err = items.validate(clone_items({ BANANA_SLOW_FACTOR = -0.2 }))
    assert(ok == nil and tostring(err):find("BANANA_SLOW_FACTOR"), "banana factor negative rejected")
    ok, err = items.validate(clone_items({ BANANA_SLOW_FACTOR = 1.01 }))
    assert(ok == nil and tostring(err):find("BANANA_SLOW_FACTOR"), "banana factor >1 rejected")

    -- BANANA_MAX_PER_OWNER 必须为 [1,8] 整数
    ok, err = items.validate(clone_items({ BANANA_MAX_PER_OWNER = 2.5 }))
    assert(ok == nil and tostring(err):find("BANANA_MAX_PER_OWNER"), "max_per_owner non-integer rejected")
    ok, err = items.validate(clone_items({ BANANA_MAX_PER_OWNER = 0 }))
    assert(ok == nil and tostring(err):find("BANANA_MAX_PER_OWNER"), "max_per_owner 0 rejected")
    ok, err = items.validate(clone_items({ BANANA_MAX_PER_OWNER = 9 }))
    assert(ok == nil and tostring(err):find("BANANA_MAX_PER_OWNER"), "max_per_owner 9 rejected")

    -- DRAW 校验
    local d1 = clone_items()
    d1.DRAW = nil
    ok, err = items.validate(d1)
    assert(ok == nil and tostring(err):find("DRAW"), "DRAW missing rejected")
    local d2 = clone_items()
    d2.DRAW.mid = nil
    ok, err = items.validate(d2)
    assert(ok == nil and tostring(err):find("mid"), "DRAW.mid missing rejected")
    ok, err = items.validate(clone_items({ DRAW = {
        lead = { boost = 1, missile = 1, banana = 1 },
        mid = { boost = 1, missile = 1, banana = 1 },
        trail = { boost = -1, missile = 1, banana = 1 },
    } }))
    assert(ok == nil and tostring(err):find("trail"), "DRAW negative weight rejected")
    ok, err = items.validate(clone_items({ DRAW = {
        lead = { boost = 1, missile = 1, banana = 1 },
        mid = { boost = 1, missile = 1, banana = 1 },
        trail = { boost = 0, missile = 0, banana = "x" },
    } }))
    assert(ok == nil and tostring(err):find("trail"), "DRAW non-number weight rejected")
    ok, err = items.validate(clone_items({ DRAW = {
        lead = { boost = 0, missile = 0, banana = 0 },
        mid = { boost = 1, missile = 1, banana = 1 },
        trail = { boost = 1, missile = 1, banana = 1 },
    } }))
    assert(ok == nil and tostring(err):find("lead"), "DRAW zero-sum segment rejected")
    ok, err = items.validate(clone_items({ DRAW = {
        lead = { boost = 1, missile = 1, banana = 1 },
        mid = { boost = 1, missile = 1, banana = 1 },
        trail = { boost = 0, missile = 1, banana = 0 },
    } }))
    assert(ok == true, "DRAW with zero weight but positive sum allowed")

    -- ---------- pack：64B 与字段顺序 ----------
    local blob = items.pack(items)
    assert(#blob == 64, "pack must be 64B, got " .. #blob)
    local vals = { string.unpack("<" .. string.rep("f", 16), blob) }
    for i = 1, 16 do
        local expect = items[items.CONFIG_FIELDS[i]]
        assert(math.abs(vals[i] - expect) < 1e-4, "pack field " .. i .. " " .. items.CONFIG_FIELDS[i])
    end
    local custom = clone_items({ PICKUP_RADIUS = 3.5, MISSILE_SPEED = 12.25, BANANA_MAX_PER_OWNER = 5 })
    local cblob = items.pack(custom)
    assert(#cblob == 64, "custom pack size")
    local cvals = { string.unpack("<" .. string.rep("f", 16), cblob) }
    assert(math.abs(cvals[1] - 3.5) < 1e-5, "custom PICKUP_RADIUS")
    assert(math.abs(cvals[3] - 12.25) < 1e-5, "custom MISSILE_SPEED")
    assert(math.abs(cvals[10] - 5) < 1e-5, "custom BANANA_MAX_PER_OWNER")
    assert(math.abs(cvals[16] - items.SPIN_TURNS) < 1e-5, "custom SPIN_TURNS")

    -- ---------- pick_segment ----------
    assert(items.pick_segment(1, 1) == "lead", "n=1 lead")
    assert(items.pick_segment(1, 4) == "lead", "rank 1 lead")
    assert(items.pick_segment(0, 4) == "lead", "rank <= 1 lead")
    assert(items.pick_segment(2, 4) == "mid", "rank 2 mid")
    assert(items.pick_segment(3, 4) == "mid", "rank 3 mid")
    assert(items.pick_segment(4, 4) == "trail", "last trail")
    assert(items.pick_segment(2, 2) == "trail", "rank 2 of 2 trail")
    assert(items.pick_segment(1, 2) == "lead", "rank 1 of 2 lead")

    -- ---------- roll：确定性边界与零权重 ----------
    local fixed = clone_items({ DRAW = {
        lead = { boost = 1, missile = 1, banana = 1 },
        mid = { boost = 1, missile = 1, banana = 1 },
        trail = { boost = 1, missile = 1, banana = 1 },
    } })
    local function const_rng(v) return function() return v end end
    assert(items.roll(fixed, 1, 4, const_rng(0)) == items.ITEM_BOOST, "r=0 -> boost")
    assert(items.roll(fixed, 1, 4, const_rng(0.33)) == items.ITEM_BOOST, "r<boost -> boost")
    assert(items.roll(fixed, 1, 4, const_rng(1 / 3)) == items.ITEM_MISSILE, "r==boost -> missile")
    assert(items.roll(fixed, 1, 4, const_rng(0.66)) == items.ITEM_MISSILE, "boost<r<boost+missile -> missile")
    assert(items.roll(fixed, 1, 4, const_rng(2 / 3)) == items.ITEM_BANANA, "r==boost+missile -> banana")
    assert(items.roll(fixed, 1, 4, const_rng(0.99)) == items.ITEM_BANANA, "r high -> banana")

    local zero_weights = clone_items({ DRAW = {
        lead = { boost = 10, missile = 0, banana = 0 },
        mid = { boost = 0, missile = 10, banana = 0 },
        trail = { boost = 0, missile = 0, banana = 10 },
    } })
    assert(items.roll(zero_weights, 1, 4, const_rng(0.99)) == items.ITEM_BOOST, "lead boost only")
    assert(items.roll(zero_weights, 2, 4, const_rng(0)) == items.ITEM_MISSILE, "mid missile only")
    assert(items.roll(zero_weights, 2, 4, const_rng(0.99)) == items.ITEM_MISSILE, "mid missile only at 0.99")
    assert(items.roll(zero_weights, 4, 4, const_rng(0)) == items.ITEM_BANANA, "trail banana only")
    assert(items.roll(zero_weights, 4, 4, const_rng(0.99)) == items.ITEM_BANANA, "trail banana only at 0.99")

    -- 段选择随名次切换：lead→boost / mid→missile / trail→banana
    assert(items.roll(zero_weights, 1, 4) == items.ITEM_BOOST, "segment lead uses lead weights")
    assert(items.roll(zero_weights, 2, 4) == items.ITEM_MISSILE, "segment mid uses mid weights")
    assert(items.roll(zero_weights, 4, 4) == items.ITEM_BANANA, "segment trail uses trail weights")

    -- ---------- roll：大样本分布（20000 次，权重 ±2%） ----------
    math.randomseed(20261219)
    local N = 20000
    local function dist(rank)
        local c = { 0, 0, 0, 0 }
        for _ = 1, N do
            local it = items.roll(items, rank, 4)
            assert(it >= 1 and it <= 3, "roll result in 1..3")
            c[it] = c[it] + 1
        end
        return c
    end
    local function check_dist(rank, seg, w)
        local c = dist(rank)
        local total = w.boost + w.missile + w.banana
        local p1, p2, p3 = w.boost / total, w.missile / total, w.banana / total
        assert(math.abs(c[1] / N - p1) <= 0.02, seg .. " boost ratio " .. (c[1] / N))
        assert(math.abs(c[2] / N - p2) <= 0.02, seg .. " missile ratio " .. (c[2] / N))
        assert(math.abs(c[3] / N - p3) <= 0.02, seg .. " banana ratio " .. (c[3] / N))
        return string.format("%s=%.3f/%.3f/%.3f", seg, c[1] / N, c[2] / N, c[3] / N)
    end
    local d_lead = check_dist(1, "lead", items.DRAW.lead)
    local d_mid = check_dist(2, "mid", items.DRAW.mid)
    local d_trail = check_dist(4, "trail", items.DRAW.trail)

    -- ---------- make_boxes_blob：16B/箱（<fffBxxx：x,z,respawn_t=0,active=1） ----------
    local fake_boxes = {
        { id = 1, x = 1.5, z = -2.25, s = 10 },
        { id = 2, x = 10.0, z = 20.5, s = 30 },
        { id = 3, x = -7.25, z = 4.0, s = 50 },
    }
    local bb = items.make_boxes_blob(fake_boxes)
    assert(#bb == 3 * 16, "boxes blob size must be 3*16")
    for i = 1, 3 do
        local off = (i - 1) * 16 + 1
        local x, z, respawn, active = string.unpack("<fffB", bb, off)
        assert(math.abs(x - fake_boxes[i].x) < 1e-5, "box x " .. i)
        assert(math.abs(z - fake_boxes[i].z) < 1e-5, "box z " .. i)
        assert(respawn == 0, "box respawn_t must be 0")
        assert(active == 1, "box active must be 1")
        assert(bb:byte(off + 13) == 0 and bb:byte(off + 14) == 0 and bb:byte(off + 15) == 0, "box pad zero")
    end
    -- 实际 track01 的 16 个箱子
    local track = track_rules.load("track01")
    local tbb = items.make_boxes_blob(track.item_boxes)
    assert(#tbb == 16 * 16, "track01 boxes blob size must be 256")
    for i = 1, 16 do
        local off = (i - 1) * 16 + 1
        local x, z, respawn, active = string.unpack("<fffB", tbb, off)
        -- blob 以 float32 存储，track01 坐标可达数百米（ulp 约 3e-5），容差取 1e-3
        assert(math.abs(x - track.item_boxes[i].x) < 1e-3
            and math.abs(z - track.item_boxes[i].z) < 1e-3, "track01 box pos " .. i)
        assert(respawn == 0 and active == 1, "track01 box state " .. i)
    end
    local empty = items.make_boxes_blob({})
    assert(#empty == 0, "empty boxes blob")

    skynet.error("ITEMS_TEST_OK",
        string.format("fields=%d boxes=%d DIST %s %s %s", #items.CONFIG_FIELDS, #track.item_boxes,
            d_lead, d_mid, d_trail))
    skynet.exit()
end)
