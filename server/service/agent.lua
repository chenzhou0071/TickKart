-- 每个 TCP 连接一个 agent 服务实例：玩家会话状态直接存实例字段。
-- Task 7 只做 login；Task 8 起处理 client_msg（join_room/ready）与 disconnect。
local skynet = require "skynet"

local conn_id, name_, token

skynet.start(function()
	skynet.dispatch("lua", function(_, _, cmd, ...)
		if cmd == "login" then
			local gid, name, udp_port = ...
			conn_id, name_ = gid, name
			token = math.random(1, 2 ^ 31 - 1)
			local pid = skynet.self() -- 简化：player_id 直接用服务地址
			skynet.error("AGENT_LOGIN", conn_id, name_, pid)
			skynet.ret(skynet.pack({ player_id = pid, token = token, udp_port = udp_port }))
		end
	end)
end)
