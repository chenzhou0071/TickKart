-- 数值热重载服务：监视 config.TUNING_PATH，解析+校验成功后递增版本并推送给订阅房间。
-- 接口：subscribe -> 当前 tuning 表并登记订阅；unsubscribe 移除订阅；
--       reload -> 立即重读，返回 ok[, tuning|err]。
-- 轮询：每 1s 读取文件，仅内容变化时尝试解析/校验；失败保留旧值并打印 TUNING_RELOAD_FAIL。
local skynet = require "skynet"
require "skynet.manager" -- 这版 skynet.register 在 manager 模块里
local cfg = require "config"
local race = require "rules.race"

local PATH = cfg.TUNING_PATH
local current = nil
local version = 0
local last_content = nil
local subscribers = {} -- addr -> true

local function read_file()
	local f, err = io.open(PATH, "rb")
	if not f then
		return nil, "open failed: " .. tostring(err)
	end
	local content = f:read("*a")
	f:close()
	return content
end

local function parse_tuning(content)
	local chunk, lerr = load(content, PATH, "t", {})
	if not chunk then
		return nil, "parse: " .. tostring(lerr)
	end
	local ok, res = pcall(chunk)
	if not ok then
		return nil, "eval: " .. tostring(res)
	end
	if type(res) ~= "table" then
		return nil, "tuning must return a table"
	end
	local valid, verr = race.validate_tuning(res)
	if not valid then
		return nil, verr
	end
	return res
end

local function push_all()
	for addr in pairs(subscribers) do
		skynet.send(addr, "lua", "tuning_update", current)
	end
end

-- 读取并应用文件内容；force=true 时即使内容未变也重新解析并推送（reload 用）。
-- 成功返回 true；失败返回 false, err（已打印日志），旧 current/version 保留。
local function apply_file(force)
	local content, rerr = read_file()
	if not content then
		skynet.error("TUNING_RELOAD_FAIL err=" .. tostring(rerr))
		return false, rerr
	end
	if not force and content == last_content then
		return true
	end
	last_content = content
	local tuning, perr = parse_tuning(content)
	if not tuning then
		skynet.error("TUNING_RELOAD_FAIL err=" .. tostring(perr))
		return false, perr
	end
	current = tuning
	version = version + 1
	push_all()
	skynet.error(string.format("TUNING_RELOAD version=%d max_speed=%g", version, current.MAX_SPEED))
	return true
end

local function initial_load()
	local content, rerr = read_file()
	if not content then
		error("TUNING_LOAD_FAIL " .. tostring(rerr))
	end
	local tuning, perr = parse_tuning(content)
	if not tuning then
		error("TUNING_LOAD_FAIL " .. tostring(perr))
	end
	last_content = content
	current = tuning
	version = 1
	skynet.error(string.format("TUNING_LOAD version=%d max_speed=%g", version, current.MAX_SPEED))
end

local function poll()
	apply_file(false)
	skynet.timeout(100, poll)
end

skynet.start(function()
	initial_load()
	skynet.register("hotfix")
	skynet.dispatch("lua", function(session, source, cmd, ...)
		if cmd == "subscribe" then
			subscribers[source] = true
			skynet.ret(skynet.pack(current))
		elseif cmd == "unsubscribe" then
			subscribers[source] = nil
			skynet.ret(skynet.pack(true))
		elseif cmd == "reload" then
			local ok, err = apply_file(true)
			if ok then
				skynet.ret(skynet.pack(true, current))
			else
				skynet.ret(skynet.pack(false, tostring(err)))
			end
		end
	end)
	skynet.timeout(100, poll)
end)
