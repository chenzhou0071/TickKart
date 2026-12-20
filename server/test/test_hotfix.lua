local skynet = require "skynet"
local cfg = require "config"

local PATH = cfg.TUNING_PATH
local ITEMS_PATH = cfg.ITEMS_PATH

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
	local original_items = read_raw(ITEMS_PATH)
	local got = 0
	local last = nil
	local got_items = 0
	local last_items = nil

	skynet.dispatch("lua", function(_, _, cmd, ...)
		if cmd == "tuning_update" then
			got = got + 1
			last = ...
		elseif cmd == "items_update" then
			got_items = got_items + 1
			last_items = ...
		end
	end)

	local function run()
		local hotfix = skynet.newservice("hotfix")
		-- subscribe 返回当前 tuning 表并登记订阅
		local cur = skynet.call(hotfix, "lua", "subscribe")
		assert(type(cur) == "table", "subscribe must return tuning table")
		assert(cur.MAX_SPEED == 30.0, "initial MAX_SPEED")
		assert(cur.ACCEL == 12.0 and cur.BOOST_MAX_SPEED_FACTOR == 1.3, "initial fields")
		-- subscribe_items 返回当前 items 表并登记独立订阅
		local cur_items = skynet.call(hotfix, "lua", "subscribe_items")
		assert(type(cur_items) == "table", "subscribe_items must return items table")
		assert(cur_items.MISSILE_SPEED == 55.0 and cur_items.BOX_RESPAWN_S == 3.0, "initial items fields")
		assert(type(cur_items.DRAW) == "table" and cur_items.DRAW.lead.boost == 30, "initial items DRAW")
		skynet.sleep(5)
		assert(got == 0 and got_items == 0, "no push before change")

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
		assert(got_items == 0, "tuning reload must not push items")

		-- ---------- items 通道 ----------
		-- 合法修改：MISSILE_SPEED 55 -> 20，reload_items 立即生效并推送
		local imod, icnt = original_items:gsub("M%.MISSILE_SPEED = 55%.0", "M.MISSILE_SPEED = 20.0")
		assert(icnt == 1, "items MISSILE_SPEED pattern")
		write_raw(ITEMS_PATH, imod)
		local iok, ival = skynet.call(hotfix, "lua", "reload_items")
		assert(iok == true and type(ival) == "table" and ival.MISSILE_SPEED == 20.0, "reload_items ok")
		skynet.sleep(5)
		assert(got_items == 1 and last_items ~= nil and last_items.MISSILE_SPEED == 20.0, "push after reload_items")
		assert(last_items.BOX_RESPAWN_S == 3.0 and last_items.DRAW.lead.boost == 30, "items other fields retained")
		assert(got == 2, "items reload must not push tuning")

		-- 非法值：负数被拒绝，保留旧值，不推送
		local ineg, inegc = original_items:gsub("M%.MISSILE_SPEED = 55%.0", "M.MISSILE_SPEED = -5.0")
		assert(inegc == 1, "items neg pattern")
		write_raw(ITEMS_PATH, ineg)
		iok, ival = skynet.call(hotfix, "lua", "reload_items")
		assert(iok == false and tostring(ival):find("MISSILE_SPEED"), "items negative rejected")
		skynet.sleep(5)
		assert(got_items == 1, "no items push on failed reload")
		local cur_items2 = skynet.call(hotfix, "lua", "subscribe_items")
		assert(cur_items2.MISSILE_SPEED == 20.0, "items old value kept after reject")

		-- 缺字段被拒绝
		local imissing, imcnt = original_items:gsub("\nM%.SPIN_TURNS = 2%.0", "\n")
		assert(imcnt == 1, "items missing pattern")
		write_raw(ITEMS_PATH, imissing)
		iok, ival = skynet.call(hotfix, "lua", "reload_items")
		assert(iok == false and tostring(ival):find("SPIN_TURNS"), "items missing field rejected")

		-- 语法错误被拒绝
		write_raw(ITEMS_PATH, "return { M.MISSILE_SPEED = ")
		iok, ival = skynet.call(hotfix, "lua", "reload_items")
		assert(iok == false, "items syntax error rejected")
		local cur_items3 = skynet.call(hotfix, "lua", "subscribe_items")
		assert(cur_items3.MISSILE_SPEED == 20.0, "items old value kept after syntax error")

		-- 恢复原文件并 reload_items：回到 55 并再次推送
		write_raw(ITEMS_PATH, original_items)
		iok, ival = skynet.call(hotfix, "lua", "reload_items")
		assert(iok == true and ival.MISSILE_SPEED == 55.0, "items restore reload")
		skynet.sleep(5)
		assert(got_items == 2 and last_items.MISSILE_SPEED == 55.0, "push after items restore")

		-- 取消 items 订阅不影响 tuning 订阅（两通道订阅独立）
		skynet.call(hotfix, "lua", "subscribe")
		skynet.call(hotfix, "lua", "unsubscribe_items")
		local tok = skynet.call(hotfix, "lua", "reload")
		assert(tok == true, "tuning reload after unsubscribe_items")
		skynet.sleep(5)
		assert(got == 3, "tuning still pushed after unsubscribe_items")
		iok = skynet.call(hotfix, "lua", "reload_items")
		assert(iok == true, "reload_items after unsubscribe_items")
		skynet.sleep(5)
		assert(got_items == 2, "no items push after unsubscribe_items")
	end

	local ok, err = xpcall(run, debug.traceback)
	write_raw(PATH, original) -- 无论成败都恢复默认数值表
	write_raw(ITEMS_PATH, original_items)
	if not ok then
		skynet.error("HOTFIX_TEST_FAIL", err)
		skynet.exit()
		return
	end
	skynet.error("HOTFIX_TEST_OK", "pushes=2 items_pushes=2 version=4")
	skynet.exit()
end)
