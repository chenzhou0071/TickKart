-- UDP 实时网关（Task 9）：HELLO 绑定 / INPUT 收包转发 / SNAPSHOT 回显。
-- 包头 16B 小端（protocol.h）：u16 magic, u8 ver, u8 ch, u32 seq, u32 ack, u32 token_hash
-- ch=0 payload 首字节：0=HELLO / 1=INPUT / 2=SNAPSHOT（SNAPSHOT 仅下行，上行忽略）
local skynet = require "skynet"
require "skynet.manager" -- 这版 skynet.register 在 manager 模块里
local socket = require "skynet.socket"
local cfg = require "config"

local MAGIC, VER = 0x544B, 1
local HDR_FMT = "<HBBI4I4I4" -- 16B
local MAX_PKT = 512 -- 包长上限（规格 5.5）

local udp_id
local seq_out = 0
local BIND = {} -- token_hash -> { addr, seq, player, echo = { x, speed, throttle, last_tick } }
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
				b = { echo = { x = 0, speed = 0, throttle = 0, last_tick = 0 } }
				BIND[th] = b
			end
			b.addr = from
			b.seq = seq
			b.player = TOKENS[th]
			skynet.error("UDP_HELLO", th, addr_text(from), "player=" .. tostring(b.player))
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
			local body = data:sub(18)
			local count = body:byte(1)
			if not count or #body < 1 + count * 8 then
				return -- 长度不足丢弃
			end
			-- 取最后一帧的油门/tick 更新回显占位（Task 10 删：改由 room 的 sim 推进）
			if count > 0 then
				local e = b.echo
				local off = 2
				local tk, thr = e.last_tick, 0
				for _ = 1, count do
					local tk2, _s, thr2 = string.unpack("<I4bBBB", body, off)
					tk, thr = tk2, thr2
					off = off + 8
				end
				e.throttle = thr
				e.last_tick = tk
			end
			-- 转发给玩家所在房间（Task 10 起 room 处理 "inputs"）
			local player = b.player
			local room = player and PLAYER_ROOM[player]
			if room then
				skynet.send(room, "lua", "inputs", player, body)
			end
		end
		-- t == 2：SNAPSHOT 是下行类型，上行出现直接忽略
	elseif ch == 1 then
		-- Task 11：KCP 通道
	end
end

-- Task 9 占位回显：10Hz 给每个已绑定地址回一条 SNAPSHOT（Task 10 由 room 的 30Hz 快照替换）
local echo_tick = 0
local function echo_loop()
	echo_tick = echo_tick + 1
	for th, b in pairs(BIND) do
		local e = b.echo
		local speed = (e.throttle > 0) and 10 or 0
		if speed > 0 then
			e.x = e.x + speed * 0.1
		end
		e.speed = speed
		-- SNAPSHOT: u32 tick, u8 n, n×KartState(u8 id, 5×f32, u32 last_input_tick)
		local blob = string.pack("<I4B", echo_tick, 1)
			.. string.pack("<BfffffI4", 0, e.x, 0, 0, 0, speed, e.last_tick)
		send_packet(th, 2, blob)
	end
	skynet.timeout(10, echo_loop) -- 10 × 1/100s = 100ms
end

skynet.start(function()
	skynet.register("udp_rt")
	udp_id = socket.udp(function(data, from)
		handler(data, from)
	end, "0.0.0.0", cfg.UDP_PORT)
	skynet.error("UDP_RT_LISTEN", cfg.UDP_PORT, udp_id)
	skynet.timeout(10, echo_loop)

	skynet.dispatch("lua", function(_, _, cmd, ...)
		if cmd == "register_token" then
			local th, player = ...
			TOKENS[th] = player
			TOKEN_OF[player] = th
			local b = BIND[th]
			if b then
				b.player = player
			end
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
		end
	end)
end)
