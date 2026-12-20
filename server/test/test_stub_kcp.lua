-- test_room_items 用 stub kcp_rt：register "kcp_rt"，
-- 把 send(th, bytes) 转发给 owner，便于断言 12B 道具事件与离线过滤。
local skynet = require "skynet"
require "skynet.manager" -- skynet.register 在 manager 模块里
local owner = ...

skynet.start(function()
	skynet.register("kcp_rt")
	skynet.dispatch("lua", function(_, _, cmd, ...)
		if cmd == "send" then
			local th, bytes = ...
			skynet.send(owner, "lua", "kcp_send", th, bytes)
		end
	end)
	skynet.send(owner, "lua", "stub_ready", "kcp_rt")
end)
