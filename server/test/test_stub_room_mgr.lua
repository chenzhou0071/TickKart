-- test_room_items 用 stub room_mgr：register "room_mgr"，
-- 把 empty(key, addr) 转发给 owner，便于断言房间退出回收。
local skynet = require "skynet"
require "skynet.manager" -- skynet.register 在 manager 模块里
local owner = ...

skynet.start(function()
	skynet.register("room_mgr")
	skynet.dispatch("lua", function(_, _, cmd, ...)
		if cmd == "empty" then
			local key, addr = ...
			skynet.send(owner, "lua", "room_empty", key, addr)
		end
	end)
	skynet.send(owner, "lua", "stub_ready", "room_mgr")
end)
