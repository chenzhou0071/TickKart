-- test_room_items 用 stub hotfix：register "hotfix"，返回默认 tuning / items 纯数据表，
-- 并把 unsubscribe / unsubscribe_items 转发给 owner 以便断言房间退出清理。
local skynet = require "skynet"
require "skynet.manager" -- skynet.register 在 manager 模块里
local owner = ...

local tuning_mod = require "rules.tuning"
local items_mod = require "rules.items"

local function copy_items()
	local t = { version = items_mod.version }
	for _, k in ipairs(items_mod.CONFIG_FIELDS) do
		t[k] = items_mod[k]
	end
	t.DRAW = {}
	for seg, w in pairs(items_mod.DRAW) do
		t.DRAW[seg] = { boost = w.boost, missile = w.missile, banana = w.banana }
	end
	return t
end

local current_tuning = tuning_mod
local current_items = copy_items()

skynet.start(function()
	skynet.register("hotfix")
	skynet.dispatch("lua", function(_, _, cmd, ...)
		if cmd == "subscribe" then
			skynet.ret(skynet.pack(current_tuning))
		elseif cmd == "subscribe_items" then
			skynet.ret(skynet.pack(current_items))
		elseif cmd == "unsubscribe" then
			skynet.send(owner, "lua", "hotfix_unsub", "tuning")
			skynet.ret(skynet.pack(true))
		elseif cmd == "unsubscribe_items" then
			skynet.send(owner, "lua", "hotfix_unsub", "items")
			skynet.ret(skynet.pack(true))
		elseif cmd == "reload" then
			skynet.ret(skynet.pack(true, current_tuning))
		elseif cmd == "reload_items" then
			skynet.ret(skynet.pack(true, current_items))
		end
	end)
	skynet.send(owner, "lua", "stub_ready", "hotfix")
end)
