-- 每个 TCP 连接一个 agent 服务实例：玩家会话。
-- 职责：登录发 token；把客户端消息转给房间；把房间推送转回 tcp_gate 写回连接。
-- Task 9 起 UDP 绑定也通过本实例（token_hash -> pid）。
-- Task 14：TCP 断 / UDP 5s 无包 → 标记暂离并保留座位 RECONNECT_GRACE_S(60s)；
--          期间凭 token 重连（tcp_gate login 带 token → resume）恢复会话与座位；超时退房并注销 token。
local skynet = require "skynet"
local json = require "json"
local cfg = require "config"
local crypt = require "skynet.crypt"

local conn_id, fd, name_, token, room, room_key
local offline = false
local grace_gen = 0 -- 暂离代号：恢复/再次暂离时 +1，旧 60s 定时器作废
local exiting = false
local last_pong = 0 -- 最近一次收到 pong 的 skynet 时刻（厘秒）
local hb_elapsed = 0 -- 距上次 ping 的秒数（心跳检查每秒一次，保证 15s 超时判定误差 <1s）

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

local function unregister_tokens()
	if token then
		skynet.send("udp_rt", "lua", "unregister_token", token, skynet.self())
		skynet.send("kcp_rt", "lua", "unregister_token", token, skynet.self())
	end
end

local function leave_room()
	if room then
		skynet.send(room, "lua", "leave", skynet.self())
		skynet.send("udp_rt", "lua", "set_room", skynet.self(), false)
		room = nil
		room_key = nil
	end
end

-- 标记暂离：通知房间保留座位（offline），启动 60s 重连窗口；超时退房并销毁会话
local function mark_offline(reason)
	if offline or exiting then
		return
	end
	offline = true
	grace_gen = grace_gen + 1
	local gen = grace_gen
	skynet.error("AGENT_OFFLINE", name_, reason, cfg.RECONNECT_GRACE_S)
	if room then
		skynet.send(room, "lua", "offline", skynet.self())
	end
	skynet.timeout(cfg.RECONNECT_GRACE_S * 100, function()
		if exiting or grace_gen ~= gen or not offline then
			return
		end
		exiting = true
		skynet.error("AGENT_RECONNECT_TIMEOUT", name_, room)
		if fd then
			-- UDP 暂离但 TCP 仍在（或客户端未主动断）：服务端关闭连接触发对端重连
			skynet.send("tcp_gate", "lua", "close", fd)
			conn_id, fd = nil, nil
		end
		leave_room()
		unregister_tokens()
		skynet.exit()
	end)
end

-- 结束暂离（UDP 恢复等；TCP resume 走 "resume" 分支自行处理 fd/conn_id）
local function mark_online(reason)
	if not offline then
		return
	end
	offline = false
	grace_gen = grace_gen + 1
	skynet.error("AGENT_ONLINE", name_, reason)
	if room then
		skynet.send(room, "lua", "online", skynet.self())
	end
end

-- TCP 控制面心跳（规格 5.3/5.5）：每 5s 发 ping，15s 内无 pong 断开连接并暂离
local function heartbeat()
	if exiting then
		return
	end
	if fd then
		hb_elapsed = hb_elapsed + 1
		if hb_elapsed >= cfg.TCP_PING_INTERVAL_S then
			hb_elapsed = 0
			push({ type = "ping", t = skynet.now() })
		end
		if skynet.now() - last_pong >= cfg.TCP_PONG_TIMEOUT_S * 100 then
			skynet.error("AGENT_PONG_TIMEOUT", name_, fd)
			local old_fd = fd
			conn_id, fd = nil, nil
			skynet.send("tcp_gate", "lua", "close", old_fd)
			mark_offline("tcp_pong")
		end
	end
	skynet.timeout(100, heartbeat)
end

local function handle_client_msg(msg)
	local t = msg.type
	if t == "join_room" then
		local key = msg.key or ""
		if room then
			if room_key ~= key then
				push({ type = "error", code = "ALREADY_IN_ROOM" })
				return
			end
			-- 重连恢复后客户端会重新 join_room：座位仍在，返回当前成员表
			local ret = skynet.call(room, "lua", "info")
			push({ type = "room_joined", room_id = ret.room_id, members = ret.members, state = ret.state })
			return
		end
		local ret = skynet.call("room_mgr", "lua", "join", key, skynet.self(), name_, token, msg.animal)
		if ret.ok then
			room = ret.room_id
			room_key = key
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
	elseif t == "set_animal" then
		-- 大厅切换动物（全房间可见）：房间校验状态/白名单并广播 room_state，失败码原样回 error
		if room then
			local ret = skynet.call(room, "lua", "set_animal", skynet.self(), msg.animal)
			if not ret.ok then
				push({ type = "error", code = ret.code })
			end
		else
			push({ type = "error", code = "NOT_IN_ROOM" })
		end
	elseif t == "finish_action" then
		-- 完赛选择（全 2 圈后）：spectate=转观战（等待本局结束）
		if room then
			local ret = skynet.call(room, "lua", "finish_action", skynet.self(), msg.action)
			if not ret.ok then
				push({ type = "error", code = ret.code })
			end
		else
			push({ type = "error", code = "NOT_IN_ROOM" })
		end
	elseif t == "pong" then
		last_pong = skynet.now()
	elseif t == "ping" then
		-- 客户端主动 ping：原样回 pong（t 回显）
		push({ type = "pong", t = msg.t })
	elseif t == "replay_list" then
		-- 服务端回放列表（不要求已在房间、不改会话状态）
		local ok, res = pcall(skynet.call, "replay", "lua", "list")
		if ok and type(res) == "table" and type(res.items) == "table" then
			push({ type = "replay_list", items = res.items })
		else
			push({ type = "error", code = "REPLAY_UNAVAILABLE" })
		end
	elseif t == "replay_download" then
		-- 分块读取回放并以 base64 推 replay_chunk（不要求已在房间、不改会话状态）
		local id = type(msg.id) == "string" and msg.id or ""
		if not id:match("^[%w_]+$") then
			push({ type = "error", code = "REPLAY_NOT_FOUND", id = id })
			return
		end
		local ok_s, st = pcall(skynet.call, "replay", "lua", "stat", id)
		if not ok_s then
			push({ type = "error", code = "REPLAY_UNAVAILABLE" })
			return
		end
		if type(st) ~= "table" or not st.ok or type(st.size) ~= "number" then
			push({ type = "error", code = "REPLAY_NOT_FOUND", id = id })
			return
		end
		local size = st.size
		local chunk = cfg.REPLAY_CHUNK_SIZE
		local total = math.max(1, math.ceil(size / chunk))
		for seq = 0, total - 1 do
			local offset = seq * chunk
			local want = math.min(chunk, size - offset)
			local ok_c, res = pcall(skynet.call, "replay", "lua", "read_chunk", id, offset, want)
			if not ok_c or type(res) ~= "table" or not res.ok or type(res.data) ~= "string" then
				push({ type = "error", code = "REPLAY_READ_FAILED", id = id })
				return
			end
			push({
				type = "replay_chunk",
				id = id,
				seq = seq,
				total = total,
				size = size,
				data = crypt.base64encode(res.data),
				eof = (seq == total - 1),
			})
		end
	elseif t == "leave_room" then
		leave_room()
	else
		push({ type = "error", code = "UNKNOWN_MSG" })
	end
end

skynet.start(function()
	skynet.dispatch("lua", function(_, _, cmd, ...)
		if cmd == "login" then
			local gid, gfd, name, udp_port = ...
			conn_id, fd, name_ = gid, gfd, name
			-- 每个 agent 是独立 Lua VM，默认随机种子下首个 math.random 相同；单参数随机种子用
			-- (时间 ~ 地址) 仍可能与稍后启动的 agent 撞同一 seed（实测连续两批 agent 3/8 token 重复
			-- → udp_rt TOKEN_OF/BIND 串扰，旧房快照发到新房玩家）。改用双参数 seed（时间, 地址/连接混合）。
			math.randomseed(os.time(), skynet.self() * 131 + gid)
			token = math.random(1, 2 ^ 31 - 1)
			local pid = skynet.self()
			skynet.send("udp_rt", "lua", "register_token", token, pid)
			skynet.send("kcp_rt", "lua", "register_token", token, pid)
			skynet.error("AGENT_LOGIN", conn_id, name_, pid)
			last_pong = skynet.now()
			hb_elapsed = 0
			skynet.timeout(100, heartbeat)
			skynet.ret(skynet.pack({ player_id = pid, token = token, udp_port = udp_port }))
		elseif cmd == "resume" then
			-- 凭 token 重连：绑定新 TCP 连接，取消暂离/60s 定时器；房间座位保持不动
			local gid, gfd, name, th = ...
			if exiting or not token or token ~= th then
				skynet.ret(skynet.pack({ ok = false }))
				return
			end
			if fd then
				skynet.send("tcp_gate", "lua", "close", fd) -- 旧连接若还在：关闭；旧连接的 disconnect 因 conn_id 不匹配被忽略
			end
			conn_id, fd = gid, gfd
			last_pong = skynet.now()
			hb_elapsed = 0
			if name and name ~= "" then
				name_ = name
			end
			local was_offline = offline
			offline = false
			grace_gen = grace_gen + 1
			if was_offline then
				skynet.error("AGENT_RESUME", conn_id, name_, room)
				if room then
					skynet.send(room, "lua", "online", skynet.self())
				end
			else
				skynet.error("AGENT_REBIND", conn_id, name_)
			end
			skynet.ret(skynet.pack({
				ok = true,
				session = {
					type = "session",
					player_id = skynet.self(),
					token = token,
					udp_port = cfg.UDP_PORT,
					resumed = true,
				},
			}))
		elseif cmd == "push" then
			push((...))
		elseif cmd == "client_msg" then
			handle_client_msg((...))
		elseif cmd == "kcp_msg" then
			-- S1 可靠通道回环测试（Task 11）：原字节反转回发（PING→PONG）；S2 起由比赛事件逻辑处理
			local body = ...
			skynet.send("kcp_rt", "lua", "send", token, body:reverse())
		elseif cmd == "room_kicked" then
			-- 房间在比赛结束时自动踢出仍暂离的成员（防卡人）：
			-- 清空房间引用并通知客户端；不注销 token（保留到原 60s 重连宽限到期）
			local reason = ...
			skynet.send("udp_rt", "lua", "set_room", skynet.self(), false)
			room = nil
			room_key = nil
			skynet.error("AGENT_ROOM_KICKED reason=" .. tostring(reason), name_)
			push({ type = "room_kicked", reason = reason })
		elseif cmd == "disconnect" then
			local gid = ...
			if gid ~= conn_id then
				return -- 旧连接关闭（已被 resume 接管或会话已退出）
			end
			conn_id, fd = nil, nil
			skynet.error("AGENT_TCP_CLOSED", name_)
			mark_offline("tcp")
		elseif cmd == "udp_away" then
			if fd then
				mark_offline("udp")
			end
		elseif cmd == "udp_back" then
			if fd and offline then
				mark_online("udp")
			end
		end
	end)
end)
