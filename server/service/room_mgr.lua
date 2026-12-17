-- 房间管理器：key -> 房间服务地址。注册名 "room_mgr" 供 agent 调用。
-- 房间空了会主动通知 "empty"，这里负责回收映射。
local skynet = require "skynet"
local queue = require "skynet.queue"
require "skynet.manager" -- 这版 skynet.register 在 manager 模块里

local rooms = {}
-- join 串行化：newservice/enter 里的 call 会让出，两个同 key 并发 join 会各建一个房间
local lock = queue()

skynet.start(function()
	skynet.register("room_mgr")
	skynet.error("ROOM_MGR_READY")
	skynet.dispatch("lua", function(_, _, cmd, ...)
		if cmd == "join" then
			local key, pid, name, token, animal = ...
			local ret = lock(function()
				local addr = rooms[key]
				if not addr then
					addr = skynet.newservice("room", key)
					rooms[key] = addr
					skynet.error("ROOM_CREATE", key, addr)
				end
				-- 准入判断（满员/比赛中）在 room 内做，room_mgr 只负责找房
				return skynet.call(addr, "lua", "enter", pid, name, token, animal)
			end)
			skynet.ret(skynet.pack(ret))
		elseif cmd == "empty" then
			local key, addr = ...
			if rooms[key] == addr then
				rooms[key] = nil
				skynet.error("ROOM_RECLAIM", key, addr)
			end
		end
	end)
end)
