-- 数值热重载服务：双通道监视 tuning（config.TUNING_PATH）与 items（config.ITEMS_PATH），
-- 解析+校验成功后递增对应通道版本并推送给该通道订阅房间；两通道状态/订阅/轮询互不影响。
-- 接口（tuning）：subscribe -> 当前 tuning 表并登记订阅；unsubscribe 移除订阅；
--       reload -> 立即重读，返回 ok[, tuning|err]。
-- 接口（items）：subscribe_items -> 当前 items 表并登记订阅；unsubscribe_items 移除订阅；
--       reload_items -> 立即重读，返回 ok[, items|err]。
-- 轮询：每 1s 读取两个文件，仅内容变化时尝试解析/校验；失败保留旧值并打印对应 *_RELOAD_FAIL。
local skynet = require "skynet"
require "skynet.manager" -- 这版 skynet.register 在 manager 模块里
local cfg = require "config"
local race = require "rules.race"
local items = require "rules.items"

local function read_file(path)
	local f, err = io.open(path, "rb")
	if not f then
		return nil, "open failed: " .. tostring(err)
	end
	local content = f:read("*a")
	f:close()
	return content
end

-- skynet.pack 无法序列化 function：items.lua 的表里挂着 validate/pack 等函数键，
-- 校验通过后剥离函数值，只保留可序列化的数据字段（数值、权重表、常量）用于返回与推送。
local function strip_functions(v)
	local tv = type(v)
	if tv ~= "table" then
		if tv == "function" or tv == "userdata" or tv == "thread" then
			return nil
		end
		return v
	end
	local t = {}
	for k, val in pairs(v) do
		local kt = type(k)
		if kt ~= "function" and kt ~= "userdata" and kt ~= "thread" then
			local sv = strip_functions(val)
			if sv ~= nil then
				t[k] = sv
			end
		end
	end
	return t
end

-- 在空环境中加载数值表文件（文件顶层只允许字面量/表构造，校验用 canonical 模块函数）。
local function parse_table(ch, content)
	local chunk, lerr = load(content, ch.path, "t", {})
	if not chunk then
		return nil, "parse: " .. tostring(lerr)
	end
	local ok, res = pcall(chunk)
	if not ok then
		return nil, "eval: " .. tostring(res)
	end
	if type(res) ~= "table" then
		return nil, ch.label .. " must return a table"
	end
	local valid, verr = ch.validate(res)
	if not valid then
		return nil, verr
	end
	return strip_functions(res)
end

local function push_all(ch)
	for addr in pairs(ch.subscribers) do
		skynet.send(addr, "lua", ch.update_msg, ch.current)
	end
end

-- 读取并应用某通道文件内容；force=true 时即使内容未变也重新解析并推送（reload 用）。
-- 成功返回 true；失败返回 false, err（已打印日志），旧 current/version 保留。
local function apply_file(ch, force)
	local content, rerr = read_file(ch.path)
	if not content then
		skynet.error(ch.reload_fail_prefix .. " err=" .. tostring(rerr))
		return false, rerr
	end
	if not force and content == ch.last_content then
		return true
	end
	ch.last_content = content
	local tbl, perr = parse_table(ch, content)
	if not tbl then
		skynet.error(ch.reload_fail_prefix .. " err=" .. tostring(perr))
		return false, perr
	end
	ch.current = tbl
	ch.version = ch.version + 1
	push_all(ch)
	skynet.error(ch.reload_log(ch.version, ch.current))
	return true
end

local function initial_load(ch)
	local content, rerr = read_file(ch.path)
	if not content then
		error(ch.load_fail_prefix .. tostring(rerr))
	end
	local tbl, perr = parse_table(ch, content)
	if not tbl then
		error(ch.load_fail_prefix .. tostring(perr))
	end
	ch.last_content = content
	ch.current = tbl
	ch.version = 1
	skynet.error(ch.load_log(ch.version, ch.current))
end

local tuning_ch = {
	label = "tuning",
	path = cfg.TUNING_PATH,
	validate = race.validate_tuning,
	subscribe_cmd = "subscribe",
	unsubscribe_cmd = "unsubscribe",
	reload_cmd = "reload",
	update_msg = "tuning_update",
	reload_fail_prefix = "TUNING_RELOAD_FAIL",
	load_fail_prefix = "TUNING_LOAD_FAIL ",
	current = nil, version = 0, last_content = nil, subscribers = {},
	load_log = function(v, cur)
		return string.format("TUNING_LOAD version=%d max_speed=%g", v, cur.MAX_SPEED)
	end,
	reload_log = function(v, cur)
		return string.format("TUNING_RELOAD version=%d max_speed=%g", v, cur.MAX_SPEED)
	end,
}

local items_ch = {
	label = "items",
	path = cfg.ITEMS_PATH,
	validate = items.validate,
	subscribe_cmd = "subscribe_items",
	unsubscribe_cmd = "unsubscribe_items",
	reload_cmd = "reload_items",
	update_msg = "items_update",
	reload_fail_prefix = "ITEMS_RELOAD_FAIL",
	load_fail_prefix = "ITEMS_LOAD_FAIL: ",
	current = nil, version = 0, last_content = nil, subscribers = {},
	load_log = function(v, cur)
		return string.format("ITEMS_LOAD version=%d missile_speed=%g box_respawn_s=%g",
			v, cur.MISSILE_SPEED, cur.BOX_RESPAWN_S)
	end,
	reload_log = function(v, cur)
		return string.format("ITEMS_RELOAD version=%d missile_speed=%g box_respawn_s=%g",
			v, cur.MISSILE_SPEED, cur.BOX_RESPAWN_S)
	end,
}

local channels = { tuning_ch, items_ch }

local function poll()
	for _, ch in ipairs(channels) do
		apply_file(ch, false)
	end
	skynet.timeout(100, poll)
end

skynet.start(function()
	for _, ch in ipairs(channels) do
		initial_load(ch)
	end
	skynet.register("hotfix")
	skynet.dispatch("lua", function(session, source, cmd, ...)
		for _, ch in ipairs(channels) do
			if cmd == ch.subscribe_cmd then
				ch.subscribers[source] = true
				skynet.ret(skynet.pack(ch.current))
				return
			elseif cmd == ch.unsubscribe_cmd then
				ch.subscribers[source] = nil
				skynet.ret(skynet.pack(true))
				return
			elseif cmd == ch.reload_cmd then
				local ok, err = apply_file(ch, true)
				if ok then
					skynet.ret(skynet.pack(true, ch.current))
				else
					skynet.ret(skynet.pack(false, tostring(err)))
				end
				return
			end
		end
	end)
	skynet.timeout(100, poll)
end)
