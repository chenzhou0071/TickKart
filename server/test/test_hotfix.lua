local skynet = require "skynet"
local cfg = require "config"

local PATH = cfg.TUNING_PATH

local function read_raw(p)
	local f = assert(io.open(p, "rb"))
	local s = f:read("*a")
	f:close()
	return s
end

local function write_raw(p, s)
	local f = assert(io.open(p, "wb"))
	f:write(s)
	f:close()
end

skynet.start(function()
	local original = read_raw(PATH)
	local got = 0
	local last = nil

	skynet.dispatch("lua", function(_, _, cmd, ...)
		if cmd == "tuning_update" then
			got = got + 1
			last = ...
		end
	end)

	local function run()
		local hotfix = skynet.newservice("hotfix")
		-- subscribe 返回当前 tuning 表并登记订阅
		local cur = skynet.call(hotfix, "lua", "subscribe")
		assert(type(cur) == "table", "subscribe must return tuning table")
		assert(cur.MAX_SPEED == 30.0, "initial MAX_SPEED")
		assert(cur.ACCEL == 12.0 and cur.BOOST_MAX_SPEED_FACTOR == 1.3, "initial fields")
		skynet.sleep(5)
		assert(got == 0, "no push before change")

		-- 合法修改：MAX_SPEED 30 -> 15，reload 立即生效并推送
		local modified, cnt = original:gsub("MAX_SPEED = 30%.0", "MAX_SPEED = 15.0")
		assert(cnt == 1, "MAX_SPEED pattern")
		write_raw(PATH, modified)
		local ok, val = skynet.call(hotfix, "lua", "reload")
		assert(ok == true and type(val) == "table" and val.MAX_SPEED == 15.0, "reload ok")
		skynet.sleep(5)
		assert(got == 1 and last ~= nil and last.MAX_SPEED == 15.0, "push after reload")
		assert(last.ACCEL == 12.0, "other fields retained")

		-- 非法值：负数被拒绝，保留旧值，不推送
		local neg, ncnt = original:gsub("MAX_SPEED = 30%.0", "MAX_SPEED = -5.0")
		assert(ncnt == 1, "neg pattern")
		write_raw(PATH, neg)
		ok, val = skynet.call(hotfix, "lua", "reload")
		assert(ok == false and tostring(val):find("MAX_SPEED"), "negative rejected")
		skynet.sleep(5)
		assert(got == 1, "no push on failed reload")
		local cur2 = skynet.call(hotfix, "lua", "subscribe")
		assert(cur2.MAX_SPEED == 15.0, "old value kept after reject")

		-- 缺字段被拒绝
		local missing, mcnt = original:gsub("\n%s*DRAG = 1%.5,", "\n")
		assert(mcnt == 1, "missing pattern")
		write_raw(PATH, missing)
		ok, val = skynet.call(hotfix, "lua", "reload")
		assert(ok == false and tostring(val):find("DRAG"), "missing field rejected")

		-- 语法错误被拒绝
		write_raw(PATH, "return { MAX_SPEED = ")
		ok, val = skynet.call(hotfix, "lua", "reload")
		assert(ok == false, "syntax error rejected")
		local cur3 = skynet.call(hotfix, "lua", "subscribe")
		assert(cur3.MAX_SPEED == 15.0, "old value kept after syntax error")

		-- 恢复原文件并 reload：回到 30 并再次推送
		write_raw(PATH, original)
		ok, val = skynet.call(hotfix, "lua", "reload")
		assert(ok == true and val.MAX_SPEED == 30.0, "restore reload")
		skynet.sleep(5)
		assert(got == 2 and last.MAX_SPEED == 30.0, "push after restore")

		-- 取消订阅后不再收到推送
		skynet.call(hotfix, "lua", "unsubscribe")
		ok = skynet.call(hotfix, "lua", "reload")
		assert(ok == true, "reload after unsubscribe")
		skynet.sleep(5)
		assert(got == 2, "no push after unsubscribe")
	end

	local ok, err = xpcall(run, debug.traceback)
	write_raw(PATH, original) -- 无论成败都恢复默认数值表
	if not ok then
		skynet.error("HOTFIX_TEST_FAIL", err)
		skynet.exit()
		return
	end
	skynet.error("HOTFIX_TEST_OK", "pushes=2 version=4")
	skynet.exit()
end)
