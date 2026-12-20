-- KCP 可靠通道会话管理（ch=1，Task 11）。
-- 每个 token_hash 一个 ikcp 会话（懒创建，conv=token_hash）；10ms 定时驱动 update；
-- recv 出来的完整消息按序投递给该玩家的 agent（lua cmd "kcp_msg"）。
-- 对外接口（skynet lua dispatch）：
--   register_token(th, player)  -- agent login 时注册 th -> agent 地址（与 udp_rt 同款）
--   feed(th, bytes)             -- udp_rt 收到 ch=1 包后把 KCP 字节喂进来
--   ensure(th)                  -- udp_rt 收到 HELLO 后确保会话存在（已存在不重建）
--   send(th, bytes)             -- 把一条事件消息交给 KCP 可靠发送（无会话且 token 已注册时懒建）
local skynet = require "skynet"
require "skynet.manager"
local kcp = require "lua_kcp"

local SESS = {}   -- token_hash -> { k = lua_kcp userdata, player = agent 地址 }
local TOKENS = {} -- token_hash -> agent 地址

-- KCP 调优：无延迟 ACK + 10ms interval + 快重传(2 次重复 ACK) + 关拥塞窗口（实时游戏小流量）
local ND_NODELAY, ND_INTERVAL, ND_RESEND, ND_NOCWND = 1, 10, 2, 1
local WND_SND, WND_RCV = 256, 256

local function send_pkts(th, pkts)
	for _, pkt in ipairs(pkts) do
		skynet.send("udp_rt", "lua", "kcp_out", th, pkt)
	end
end

local function new_session(th)
	local ok, k = pcall(kcp.create, th)
	if not ok then
		skynet.error("KCP_CREATE_FAIL", th, k)
		return nil
	end
	k:nodelay(ND_NODELAY, ND_INTERVAL, ND_RESEND, ND_NOCWND)
	k:wndsize(WND_SND, WND_RCV)
	skynet.error("KCP_SESSION_NEW", th, "player=" .. tostring(TOKENS[th]))
	return { k = k, player = TOKENS[th] }
end

-- 取出所有已按序到达的完整消息，逐条投递给该玩家的 agent
local function deliver(th, s)
	local player = s.player or TOKENS[th]
	if not player then
		return
	end
	while true do
		local msg = s.k:recv()
		if not msg then
			break
		end
		skynet.send(player, "lua", "kcp_msg", msg)
	end
end

skynet.start(function()
	skynet.register("kcp_rt")
	skynet.error("KCP_RT_READY")

	skynet.dispatch("lua", function(_, _, cmd, ...)
		if cmd == "register_token" then
			local th, player = ...
			TOKENS[th] = player
			local s = SESS[th]
			if s then
				s.player = player
			end
		elseif cmd == "unregister_token" then
			-- Task 14：会话超时/销毁时清理 token -> agent 与 KCP 会话（防止旧 token 复活）
			local th, player = ...
			if TOKENS[th] == player then
				TOKENS[th] = nil
			end
			local s = SESS[th]
			if s and s.player == player then
				SESS[th] = nil
			end
		elseif cmd == "ensure" then
			-- HELLO 后建会话；已有会话不重建（幂等），token 未注册不建
			local th = ...
			if not SESS[th] and TOKENS[th] then
				local s = new_session(th)
				if s then
					SESS[th] = s
				end
			end
		elseif cmd == "feed" then
			local th, bytes = ...
			local s = SESS[th]
			if not s then
				s = new_session(th)
				if not s then
					return
				end
				SESS[th] = s
			end
			-- input 自身可能产出包（如 ACK），立即经 udp_rt 发回
			send_pkts(th, { s.k:input(bytes) })
			deliver(th, s)
		elseif cmd == "send" then
			local th, bytes = ...
			local s = SESS[th]
			if not s and TOKENS[th] then
				-- 懒建：事件早于 HELLO 到达时先建会话（首包可能因无 BIND 被丢，由 KCP 重传补发）
				s = new_session(th)
				if s then
					SESS[th] = s
				end
			end
			if not s then
				skynet.error("KCP_SEND_NO_SESSION", th)
				return
			end
			send_pkts(th, { s.k:send(bytes) }) -- ikcp_send 通常不直接出包，等 10ms update flush
		end
	end)

	-- 10ms 定时驱动：update（重传/ACK/新数据发出）+ 收取完整消息
	local function loop()
		local now_ms = skynet.now() * 10 -- skynet.now 单位 1/100s；10ms 粒度对 interval=10 足够
		for th, s in pairs(SESS) do
			send_pkts(th, { s.k:update(now_ms) })
			deliver(th, s)
		end
		skynet.timeout(1, loop)
	end
	skynet.timeout(1, loop)
end)
