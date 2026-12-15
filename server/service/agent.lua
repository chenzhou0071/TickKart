-- 每个 TCP 连接一个 agent 服务实例：玩家会话。
-- 职责：登录发 token；把客户端消息转给房间；把房间推送转回 tcp_gate 写回连接。
-- Task 9 起 UDP 绑定也通过本实例（token_hash -> pid）。
local skynet = require "skynet"
local json = require "json"

local conn_id, fd, name_, token, room

local function push(msg)
	if not fd then
		return
	end
	local ok, out = pcall(json.encode, msg)
	if ok then
		skynet.send("tcp_gate", "lua", "send", fd, out)
	else
		skynet.error("AGENT_PUSH_FAIL", conn_id, out)
	end
end

local function leave_room()
	if room then
		skynet.send(room, "lua", "leave", skynet.self())
		skynet.send("udp_rt", "lua", "set_room", skynet.self(), false)
		room = nil
	end
end

local function handle_client_msg(msg)
	local t = msg.type
	if t == "join_room" then
		if room then
			push({ type = "error", code = "ALREADY_IN_ROOM" })
			return
		end
		local ret = skynet.call("room_mgr", "lua", "join", msg.key or "", skynet.self(), name_, token)
		if ret.ok then
			room = ret.room_id
			skynet.send("udp_rt", "lua", "set_room", skynet.self(), room)
			skynet.error("AGENT_JOIN", conn_id, name_, room)
			push({ type = "room_joined", room_id = ret.room_id, members = ret.members })
		else
			push({ type = "error", code = ret.code })
		end
	elseif t == "ready" then
		if room then
			skynet.send(room, "lua", "ready", skynet.self(), msg.value ~= false)
		else
			push({ type = "error", code = "NOT_IN_ROOM" })
		end
	elseif t == "leave_room" then
		leave_room()
	else
		push({ type = "error", code = "UNKNOWN_MSG" })
	end
end

skynet.start(function()
	-- 每个 agent 是独立 Lua VM，默认随机种子下首个 math.random 相同（同秒登录会撞 token）
	-- 用时间与自身地址混合重置，保证 token 不重复
	math.randomseed(os.time() ~ skynet.self())
	skynet.dispatch("lua", function(_, _, cmd, ...)
		if cmd == "login" then
			local gid, gfd, name, udp_port = ...
			conn_id, fd, name_ = gid, gfd, name
			token = math.random(1, 2 ^ 31 - 1)
			local pid = skynet.self()
			skynet.send("udp_rt", "lua", "register_token", token, pid)
			skynet.send("kcp_rt", "lua", "register_token", token, pid)
			skynet.error("AGENT_LOGIN", conn_id, name_, pid)
			skynet.ret(skynet.pack({ player_id = pid, token = token, udp_port = udp_port }))
		elseif cmd == "push" then
			local msg = ...
			push(msg)
		elseif cmd == "client_msg" then
			local msg = ...
			handle_client_msg(msg)
		elseif cmd == "kcp_msg" then
			-- S1 可靠通道回环测试（Task 11）：原字节反转回发（PING→PONG）；S2 起由比赛事件逻辑处理
			local body = ...
			skynet.send("kcp_rt", "lua", "send", token, body:reverse())
		elseif cmd == "disconnect" then
			skynet.error("AGENT_DISCONNECT", conn_id, name_)
			leave_room()
			skynet.exit()
		end
	end)
end)
