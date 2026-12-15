-- TCP 网关（9001）：u32 BE 长度 + JSON 帧。
-- 注意：不能叫 gate —— skynet/service/gate.lua 是引擎自带同名服务，luaservice 里它排在前面会抢先命中。
-- 每连接一个协程阻塞读定长（vendor skynet 为协程式 socket，不用回调攒包）；
-- 登录后创建 agent 服务；之后的消息统一转发给 agent。
-- 注册名 "tcp_gate"：agent/room 通过 skynet.send("tcp_gate", "lua", "send", fd, json) 写回客户端。
local skynet = require "skynet"
require "skynet.manager" -- 这版 skynet.register 在 manager 模块里
local socket = require "skynet.socket"
local json = require "json"
local cfg = require "config"

local gid = 0

local function send_json(fd, obj)
	local out = json.encode(obj)
	socket.write(fd, string.pack(">I4", #out) .. out)
end

local function read_frame(fd)
	local head = socket.read(fd, 4)
	if not head then
		return nil
	end
	local len = string.unpack(">I4", head)
	if len == 0 then
		return ""
	end
	local body = socket.read(fd, len)
	if not body then
		return nil
	end
	return body
end

local function try_resume(conn_id, fd, name, token)
	if type(token) ~= "number" then
		return nil
	end
	local th = math.tointeger(token)
	if not th then
		return nil
	end
	th = th & 0xFFFFFFFF
	local ok, res = pcall(skynet.call, "udp_rt", "lua", "lookup_token", th)
	if not ok or type(res) ~= "table" or not res.pid then
		return nil
	end
	local rok, rret = pcall(skynet.call, res.pid, "lua", "resume", conn_id, fd, name, th)
	if rok and type(rret) == "table" and rret.ok then
		return res.pid, rret.session
	end
	return nil
end

local function handle(fd, addr)
	gid = gid + 1
	local conn_id = gid
	local agent
	socket.start(fd)
	skynet.error("GATE_CONN", conn_id, addr, fd)
	while true do
		local body = read_frame(fd)
		if not body then
			break
		end
		local ok, msg = pcall(json.decode, body)
		if not ok or type(msg) ~= "table" then
			skynet.error("GATE_BAD_MSG", conn_id, body)
			break
		end
		if msg.type == "login" and not agent then
			-- Task 14：login 带 token 时先尝试恢复暂离中的旧会话（保留房间座位）
			local resumed_pid, session = try_resume(conn_id, fd, msg.name, msg.token)
			if resumed_pid then
				agent = resumed_pid
				session.type = "session"
				send_json(fd, session)
				skynet.error("GATE_RESUME", conn_id, msg.name, resumed_pid)
			else
				agent = skynet.newservice("agent")
				local ret = skynet.call(agent, "lua", "login", conn_id, fd, msg.name, cfg.UDP_PORT)
				ret.type = "session"
				send_json(fd, ret)
				skynet.error("GATE_SESSION", conn_id, msg.name, ret.player_id)
			end
		elseif agent then
			skynet.send(agent, "lua", "client_msg", msg)
		else
			skynet.error("GATE_EXPECT_LOGIN", conn_id)
			break
		end
	end
	skynet.error("GATE_CLOSE", conn_id)
	if agent then
		skynet.send(agent, "lua", "disconnect", conn_id)
	end
	pcall(socket.close, fd)
end

skynet.start(function()
	skynet.register("tcp_gate")
	skynet.dispatch("lua", function(_, _, cmd, ...)
		if cmd == "send" then -- agent/room 的推送出口：包一帧写回连接
			local sfd, body = ...
			local ok, err = pcall(socket.write, sfd, string.pack(">I4", #body) .. body)
			if not ok then
				skynet.error("GATE_SEND_FAIL", sfd, err)
			end
		elseif cmd == "close" then -- 服务端主动断连（重连超时 / 会话被新连接接管）
			local sfd = ...
			pcall(socket.close, sfd)
		end
	end)
	local listen = socket.listen("0.0.0.0", cfg.TCP_PORT)
	socket.start(listen, function(fd, addr)
		skynet.fork(handle, fd, addr)
	end)
	skynet.error("GATE_LISTEN", cfg.TCP_PORT)
end)
