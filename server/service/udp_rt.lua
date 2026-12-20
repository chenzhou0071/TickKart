-- UDP 实时网关：HELLO 绑定 / INPUT 收包转发 room / SNAPSHOT 下发（room → udp_rt "snapshot"）。
-- 包头 16B 小端（protocol.h）：u16 magic, u8 ver(3), u8 ch, u32 seq, u32 ack, u32 token_hash
-- ch=0 payload 首字节：0=HELLO / 1=INPUT / 2=SNAPSHOT（SNAPSHOT 仅下行，上行忽略）
-- ch=1 payload = KCP 包（无 type 字节）：上行 feed kcp_rt，下行 kcp_rt → "kcp_out"（Task 11）
local skynet = require "skynet"
require "skynet.manager" -- 这版 skynet.register 在 manager 模块里
local socket = require "skynet.socket"
local cfg = require "config"

local MAGIC, VER = 0x544B, 3
local HDR_FMT = "<HBBI4I4I4" -- 16B
local MAX_PKT = 512 -- 包长上限（规格 5.5）

local udp_id
local seq_out = 0
local BIND = {} -- token_hash -> { addr, seq, player, last_seen, away }
local TOKENS = {} -- token_hash -> player(agent 地址)，agent login 时注册
local TOKEN_OF = {} -- player -> token_hash
local PLAYER_ROOM = {} -- player -> room 地址，agent 进/离房时更新
local bad_count = 0

local function bad_token(th)
	bad_count = bad_count + 1
	if bad_count == 1 or bad_count % 100 == 0 then
		skynet.error("UDP_BAD_TOKEN", th, bad_count)
	end
end

-- Task 14：记录 UDP 活跃时间；若之前已标记暂离，收到包即恢复（通知 agent "udp_back"）
local function touch(b)
	b.last_seen = skynet.now()
	if b.away then
		b.away = false
		if b.player then
			skynet.send(b.player, "lua", "udp_back")
		end
	end
end

local function addr_text(addr)
	local ok, ip, port = pcall(socket.udp_address, addr)
	if ok then
		return ip .. ":" .. port
	end
	return "?"
end

-- 给 token_hash 对应的已绑定地址发一个 ch=0 包：msg_type 为 payload 首字节
local function send_packet(th, msg_type, payload)
	local b = BIND[th]
	if not b then
		return
	end
	seq_out = seq_out + 1
	local pkt = string.pack(HDR_FMT, MAGIC, VER, 0, seq_out, b.seq or 0, th)
		.. string.char(msg_type) .. (payload or "")
	socket.sendto(udp_id, b.addr, pkt)
end

-- 给 token_hash 对应的已绑定地址发一个 ch=1（KCP）包：payload 即 ikcp 输出的一包（无 type 字节）
local function send_kcp(th, payload)
	local b = BIND[th]
	if not b then
		return
	end
	seq_out = seq_out + 1
	local pkt = string.pack(HDR_FMT, MAGIC, VER, 1, seq_out, b.seq or 0, th) .. payload
	socket.sendto(udp_id, b.addr, pkt)
end

local function handler(data, from)
	if #data < 17 or #data > MAX_PKT then
		return
	end
	local magic, ver, ch, seq, _, th = string.unpack(HDR_FMT, data)
	if magic ~= MAGIC or ver ~= VER then
		return
	end
	local t = data:byte(17)

	if ch == 0 then
		if t == 0 then -- HELLO：绑定 token_hash -> UDP 地址
			local b = BIND[th]
			if not b then
				b = {}
				BIND[th] = b
			end
			b.addr = from
			b.seq = seq
			b.player = TOKENS[th]
			touch(b)
			skynet.error("UDP_HELLO", th, addr_text(from), "player=" .. tostring(b.player))
			-- 通知 kcp_rt 建/复用会话（事件早于 HELLO 时由 kcp_rt lazy send 兜底）
			skynet.send("kcp_rt", "lua", "ensure", th)
		elseif t == 1 then -- INPUT
			local b = BIND[th]
			if not b then
				bad_token(th)
				return
			end
			if seq < (b.seq or 0) then
				return -- 序列号回退丢弃
			end
			b.seq = seq
			touch(b)
			local body = data:sub(18)
			local count = body:byte(1)
			if not count or #body < 1 + count * 8 then
				return -- 长度不足丢弃
			end
			-- 转发给玩家所在房间（room 的 on_inputs 解帧并归一化）
			local player = b.player
			local room = player and PLAYER_ROOM[player]
			if room then
				skynet.send(room, "lua", "inputs", player, body)
			end
		end
		-- t == 2：SNAPSHOT 是下行类型，上行出现直接忽略
	elseif ch == 1 then
		-- KCP 可靠通道（Task 11）：载荷从第 17 字节起（无 type 字节），需先 HELLO 绑定地址（回包要用）
		local b = BIND[th]
		if not b then
			bad_token(th)
			return
		end
		skynet.send("kcp_rt", "lua", "feed", th, data:sub(17))
	end
end

skynet.start(function()
	skynet.register("udp_rt")
	udp_id = socket.udp(function(data, from)
		handler(data, from)
	end, "0.0.0.0", cfg.UDP_PORT)
	skynet.error("UDP_RT_LISTEN", cfg.UDP_PORT, udp_id)

	-- Task 14：每秒扫描已绑定且在房玩家，UDP 无包 >= UDP_AWAY_S 则通知 agent 标记暂离
	local function sweep()
		local now = skynet.now()
		local limit = cfg.UDP_AWAY_S * 100
		for th, b in pairs(BIND) do
			local player = b.player
			if player and PLAYER_ROOM[player] and b.last_seen and not b.away and (now - b.last_seen) >= limit then
				b.away = true
				skynet.error("UDP_AWAY", th, "player=" .. tostring(player), "idle=" .. tostring(now - b.last_seen))
				skynet.send(player, "lua", "udp_away")
			end
		end
		skynet.timeout(100, sweep)
	end
	skynet.timeout(100, sweep)

	skynet.dispatch("lua", function(_, _, cmd, ...)
		if cmd == "register_token" then
			local th, player = ...
			TOKENS[th] = player
			TOKEN_OF[player] = th
			local b = BIND[th]
			if b then
				b.player = player
				b.last_seen = skynet.now()
			end
		elseif cmd == "unregister_token" then
			-- Task 14：会话超时/销毁时清理 token 映射与 UDP 绑定
			local th, player = ...
			if TOKENS[th] == player then
				TOKENS[th] = nil
			end
			if TOKEN_OF[player] == th then
				TOKEN_OF[player] = nil
			end
			PLAYER_ROOM[player] = nil
			local b = BIND[th]
			if b and (b.player == player or b.player == nil) then
				BIND[th] = nil
			end
		elseif cmd == "lookup_token" then
			local th = ...
			skynet.ret(skynet.pack({ pid = TOKENS[th] }))
		elseif cmd == "set_room" then
			local player, room = ...
			PLAYER_ROOM[player] = room or nil
		elseif cmd == "snapshot" then
			-- room 广播快照：skynet.send("udp_rt", "lua", "snapshot", room, player_ids, blob)
			local _, player_ids, blob = ...
			for _, pid in ipairs(player_ids) do
				local th = TOKEN_OF[pid]
				if th then
					send_packet(th, 2, blob)
				end
			end
		elseif cmd == "kcp_out" then
			-- kcp_rt 的 KCP 输出包：skynet.send("udp_rt", "lua", "kcp_out", th, payload)
			local th, payload = ...
			send_kcp(th, payload)
		end
	end)
end)
