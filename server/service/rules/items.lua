-- S3 道具规则层：16 个数值字段 + 名次权重表 DRAW 的校验、打包与抽取。
-- 字段顺序与 simcore/include/simcore/items.h 的 ItemConfig（16×f32=64B）一致；
-- 本模块同时是可热重载的数值表（hotfix 按 config.ITEMS_PATH 读取后可整体替换字段与 DRAW）。
local M = {}

M.version = 1

M.PICKUP_RADIUS = 2.5
M.BOX_RESPAWN_S = 3.0
M.MISSILE_SPEED = 55.0
M.MISSILE_TURN_RATE = 2.2
M.MISSILE_HIT_RADIUS = 1.8
M.MISSILE_SPIN_S = 1.35 -- 导弹命中原地晕眩秒数（字段沿用旧名）
M.MISSILE_SLOW_S = 1.5   -- 兼容保留字段（导弹命中不再减速）
M.MISSILE_SLOW_FACTOR = 0.4 -- 兼容保留字段（导弹命中不再减速）
M.MISSILE_LAUNCH_FORWARD_M = 1.5
M.BANANA_MAX_PER_OWNER = 2.0 -- 整数 1..8，float 存储
M.BANANA_HIT_RADIUS = 1.6
M.BANANA_SPIN_S = 1.2    -- 香蕉命中失控秒数（逻辑朝向不变，客户端模型顺时针旋转）
M.BANANA_SLOW_S = 1.4
M.BANANA_SLOW_FACTOR = 0.3
M.BANANA_DROP_BACK_M = 1.5
M.SPIN_TURNS = 2.0       -- 兼容保留字段（视觉整圈数由客户端定义）

-- 名次权重表（规格 4.1）：领先/中游/落后三段，每段 boost/missile/banana 权重。
M.DRAW = {
	lead = { boost = 30, missile = 30, banana = 40 },
	mid = { boost = 35, missile = 35, banana = 30 },
	trail = { boost = 45, missile = 45, banana = 10 },
}

-- 道具槽/抽取结果编码，与 items.h / protocol v3 的 item 字节一致。
M.ITEM_NONE = 0
M.ITEM_BOOST = 1
M.ITEM_MISSILE = 2
M.ITEM_BANANA = 3

M.CONFIG_FIELDS = {
	"PICKUP_RADIUS", "BOX_RESPAWN_S",
	"MISSILE_SPEED", "MISSILE_TURN_RATE", "MISSILE_HIT_RADIUS",
	"MISSILE_SPIN_S", "MISSILE_SLOW_S", "MISSILE_SLOW_FACTOR", "MISSILE_LAUNCH_FORWARD_M",
	"BANANA_MAX_PER_OWNER", "BANANA_HIT_RADIUS",
	"BANANA_SPIN_S", "BANANA_SLOW_S", "BANANA_SLOW_FACTOR", "BANANA_DROP_BACK_M",
	"SPIN_TURNS",
}

local DRAW_SEGMENTS = { "lead", "mid", "trail" }
local DRAW_KEYS = { "boost", "missile", "banana" }

local function is_finite(v)
	return type(v) == "number" and v == v and v ~= math.huge and v ~= -math.huge
end

-- 与 simcore/src/items.cpp tc_items_config_valid 一致：
-- 16 字段齐全且为有限数；MISSILE_SLOW_FACTOR/BANANA_SLOW_FACTOR ∈ (0,1]；
-- BANANA_MAX_PER_OWNER 为 [1,8] 整数；其余 > 0。
-- DRAW 三段齐全，每段 boost/missile/banana 有限且 >= 0，段和 > 0。
function M.validate(cfg)
	if type(cfg) ~= "table" then
		return nil, "items config must be a table"
	end
	for _, k in ipairs(M.CONFIG_FIELDS) do
		local v = cfg[k]
		if not is_finite(v) then
			return nil, "field " .. k .. " must be a finite number"
		end
		if k == "MISSILE_SLOW_FACTOR" or k == "BANANA_SLOW_FACTOR" then
			if v <= 0 or v > 1 then
				return nil, "field " .. k .. " must be in (0,1]"
			end
		elseif k == "BANANA_MAX_PER_OWNER" then
			if v ~= math.floor(v) or v < 1 or v > 8 then
				return nil, "field " .. k .. " must be an integer in [1,8]"
			end
		elseif v <= 0 then
			return nil, "field " .. k .. " must be > 0"
		end
	end
	if type(cfg.DRAW) ~= "table" then
		return nil, "DRAW must be a table"
	end
	for _, seg in ipairs(DRAW_SEGMENTS) do
		local w = cfg.DRAW[seg]
		if type(w) ~= "table" then
			return nil, "DRAW." .. seg .. " must be a table"
		end
		local sum = 0
		for _, key in ipairs(DRAW_KEYS) do
			local v = w[key]
			if not is_finite(v) then
				return nil, "DRAW." .. seg .. "." .. key .. " must be a finite number"
			end
			if v < 0 then
				return nil, "DRAW." .. seg .. "." .. key .. " must be >= 0"
			end
			sum = sum + v
		end
		if sum <= 0 then
			return nil, "DRAW." .. seg .. " weight sum must be > 0"
		end
	end
	return true
end

-- 64B：16 个 f32 按 CONFIG_FIELDS 顺序打包（调用方保证已通过 validate）。
function M.pack(cfg)
	local args = {}
	local n = #M.CONFIG_FIELDS
	for i = 1, n do
		args[i] = cfg[M.CONFIG_FIELDS[i]]
	end
	return string.pack("<" .. string.rep("f", n), table.unpack(args, 1, n))
end

-- 名次分段：n<=1 或 rank<=1 -> lead；rank>=n -> trail；否则 mid。
function M.pick_segment(rank, n)
	if n <= 1 or rank <= 1 then
		return "lead"
	end
	if rank >= n then
		return "trail"
	end
	return "mid"
end

-- 按名次权重抽取道具：r = rng()*total，区间顺序 boost -> missile -> banana。
-- rng 缺省为 math.random（返回 [0,1)）。
function M.roll(cfg, rank, n, rng)
	rng = rng or math.random
	local seg = M.pick_segment(rank, n)
	local w = cfg.DRAW[seg]
	local boost = w.boost or 0
	local missile = w.missile or 0
	local banana = w.banana or 0
	local total = boost + missile + banana
	local r = rng() * total
	if r < boost then
		return M.ITEM_BOOST
	end
	if r < boost + missile then
		return M.ITEM_MISSILE
	end
	return M.ITEM_BANANA
end

-- N×16B：每箱 <fffBxxx>（x, z, respawn_t=0, active=1, pad 0），顺序即 1 基 item_boxes 顺序。
function M.make_boxes_blob(item_boxes)
	local parts = {}
	for i = 1, #item_boxes do
		local b = item_boxes[i]
		parts[i] = string.pack("<fffBxxx", b.x, b.z, 0, 1)
	end
	return table.concat(parts)
end

return M
