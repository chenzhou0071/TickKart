-- test_room_items 用 stub udp_rt：register "udp_rt"，
-- 把 snapshot 调用转发给 owner（room, blob）以便测试解码校验快照 v3。
local skynet = require "skynet"
require "skynet.manager" -- skynet.register 在 manager 模块里
local owner = ...

skynet.start(function()
	skynet.register("udp_rt")
	skynet.dispatch("lua", function(_, _, cmd, ...)
		if cmd == "snapshot" then
			local room, pids, blob = ...
			skynet.send(owner, "lua", "udp_snapshot", room, blob)
		end
	end)
	skynet.send(owner, "lua", "stub_ready", "udp_rt")
end)
