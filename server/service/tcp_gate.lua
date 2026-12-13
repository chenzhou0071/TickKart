-- TCP 网关（9001）：u32 BE 长度 + JSON 帧。
-- 注意：不能叫 gate —— skynet/service/gate.lua 是引擎自带同名服务，luaservice 里它排在前面会抢先命中。
-- 每连接一个协程阻塞读定长（vendor skynet 为协程式 socket，不用回调攒包）；
-- 登录后创建 agent 服务；之后的消息统一转发给 agent（Task 8 起处理 join_room/ready）。
local skynet = require "skynet"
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
			agent = skynet.newservice("agent")
			local ret = skynet.call(agent, "lua", "login", conn_id, msg.name, cfg.UDP_PORT)
			ret.type = "session"
			send_json(fd, ret)
			skynet.error("GATE_SESSION", conn_id, msg.name, ret.player_id)
		elseif agent then
			skynet.send(agent, "lua", "client_msg", msg)
		else
			skynet.error("GATE_EXPECT_LOGIN", conn_id)
			break
		end
	end
	skynet.error("GATE_CLOSE", conn_id)
	if agent then
		skynet.send(agent, "lua", "disconnect")
	end
	socket.close(fd)
end

skynet.start(function()
	local listen = socket.listen("0.0.0.0", cfg.TCP_PORT)
	socket.start(listen, function(fd, addr)
		skynet.fork(handle, fd, addr)
	end)
	skynet.error("GATE_LISTEN", cfg.TCP_PORT)
end)
