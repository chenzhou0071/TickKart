"""S2 冒烟：UDP 实时网关 v2 —— HELLO 绑定 / room 30Hz 快照(30B/车) / INPUT 推进位移。

流程：
  A/B 通过 TCP 登录 → 同 key 进房 → 双 ready → 等 race_start →
  A 开 UDP 发 HELLO（token_hash = token & 0xFFFFFFFF）→ 500ms 内收到 SNAPSHOT →
  30Hz 发 2s 满油门 INPUT → 最新快照里己方（slot 0）位移明显增大。

坐标约定（sim_core）：forward = (sin yaw, cos yaw)；track01 发车格 yaw≈0，沿 +z 出发。

UDP 包格式（protocol.h v2，小端）：
  头 16B: u16 magic(0x544B), u8 ver(2), u8 ch(0), u32 seq, u32 ack, u32 token_hash
  ch=0 payload 首字节: 0=HELLO / 1=INPUT / 2=SNAPSHOT
  INPUT  : u8 count + count×(u32 tick, i8 steer, u8 throttle, u8 brake, u8 buttons)
  SNAPSHOT: u32 tick + u8 n + n×(u8 id, f32 x, f32 y, f32 z, f32 yaw, f32 speed, u32 last_input_tick,
            u8 laps_done, u8 rank, u8 drift_state, u8 flags, u8 drift_charge)   # 30B/车
"""
import os
import socket
import json
import math
import struct
import time

TCP_HOST = os.environ.get("TCP_HOST") or os.environ.get("HOST") or "127.0.0.1"
TCP_PORT = int(os.environ.get("TCP_PORT", "9001"))
UDP_HOST = os.environ.get("UDP_HOST") or TCP_HOST
MAGIC = 0x544B
VER = 2
HDR_FMT = "<HBBIII"  # 16B（Lua 写法 <HBBI4I4I4）
HDR_SIZE = 16


def connect():
    return socket.create_connection((TCP_HOST, TCP_PORT), timeout=5)


def send(s, obj):
    b = json.dumps(obj).encode()
    s.sendall(struct.pack(">I", len(b)) + b)


def recv_exact(s, n):
    buf = b""
    while len(buf) < n:
        chunk = s.recv(n - len(buf))
        if not chunk:
            raise ConnectionError("peer closed")
        buf += chunk
    return buf


def recv_msg(s):
    n = struct.unpack(">I", recv_exact(s, 4))[0]
    return json.loads(recv_exact(s, n))


def recv_until(s, typ, timeout=5.0):
    deadline = time.time() + timeout
    while True:
        remain = deadline - time.time()
        if remain <= 0:
            raise TimeoutError(f"waiting for {typ}")
        s.settimeout(remain)
        msg = recv_msg(s)
        if msg.get("type") == "ping":  # 控制面心跳：回 pong 保活
            send(s, {"type": "pong", "t": msg.get("t")})
            continue
        if msg.get("type") == typ:
            return msg


def login(s, name):
    send(s, {"type": "login", "name": name})
    r = recv_until(s, "session")
    assert r["player_id"] >= 1, r
    return r


def recv_snapshot(u, th, timeout):
    """读 UDP 直到收到属于本 token 的 SNAPSHOT（type=2），解析后返回。"""
    deadline = time.time() + timeout
    while True:
        remain = deadline - time.time()
        if remain <= 0:
            raise TimeoutError("waiting snapshot")
        u.settimeout(remain)
        data, _ = u.recvfrom(2048)
        if len(data) < HDR_SIZE + 1 + 5:
            continue
        magic, ver, ch, seq, ack, pth = struct.unpack_from(HDR_FMT, data, 0)
        if magic != MAGIC or ver != VER or ch != 0 or pth != th:
            continue
        if data[HDR_SIZE] != 2:
            continue
        tick, n = struct.unpack_from("<IB", data, HDR_SIZE + 1)
        off = HDR_SIZE + 1 + 5
        karts = []
        for _i in range(n):
            # Python struct：5B = 5×u8（共 30B：id + 5×f32 + u32 + 5×u8）
            (kid, x, y, z, yaw, speed, lit, laps_done, rank,
             drift_state, flags, drift_charge) = struct.unpack_from("<BfffffI5B", data, off)
            off += 30
            karts.append({"id": kid, "x": x, "y": y, "z": z, "yaw": yaw, "speed": speed,
                          "last_input_tick": lit, "laps_done": laps_done, "rank": rank,
                          "drift_state": drift_state, "flags": flags, "drift_charge": drift_charge})
        return {"tick": tick, "seq": seq, "ack": ack, "karts": karts}


def main():
    # ---- TCP 控制面：两客户端进房 → 双 ready → race_start ----
    a = connect()
    sa = login(a, "udpA")
    b = connect()
    sb = login(b, "udpB")

    key = f"um_{int(time.time())}"  # 每次运行用唯一房间 key，避免上一轮遗留的宽限座位干扰
    send(a, {"type": "join_room", "key": key})
    recv_until(a, "room_joined")
    send(b, {"type": "join_room", "key": key})
    recv_until(b, "room_joined")
    recv_until(a, "room_state")

    send(a, {"type": "ready"})
    recv_until(a, "room_state")
    recv_until(b, "room_state")
    send(b, {"type": "ready"})
    recv_until(b, "room_state")
    recv_until(a, "room_state")
    recv_until(a, "countdown")
    recv_until(b, "countdown")
    race = recv_until(a, "race_start", timeout=6)
    recv_until(b, "race_start", timeout=6)
    assert race["track"] == "track01", race
    print("RACE_START", race)

    # ---- UDP：HELLO 绑定 ----
    th = sa["token"] & 0xFFFFFFFF
    udp_port = sa["udp_port"]
    u = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)

    hello = struct.pack(HDR_FMT, MAGIC, VER, 0, 0, 0, th) + b"\x00"
    t0 = time.time()
    u.sendto(hello, (UDP_HOST, udp_port))
    first = recv_snapshot(u, th, timeout=0.5)
    dt_hello = time.time() - t0
    assert dt_hello < 0.5, f"hello->snapshot too slow: {dt_hello}"
    assert len(first["karts"]) == 2, first  # 房内 2 人，每人一个 KartState
    assert first["karts"][0]["id"] == 0, first  # A 先进房 → slot 0
    print("HELLO_SNAPSHOT", {"dt": round(dt_hello, 3), "tick": first["tick"], "z": round(first["karts"][0]["z"], 2)})

    # ---- UDP：30Hz 发 2s 满油门 INPUT ----
    tick0 = first["tick"]
    seq = 1
    t_start = time.time()
    while time.time() - t_start < 2.0:
        # count=1；帧：tick, steer=0, throttle=255, brake=0, buttons=0
        body = struct.pack("<BIbBBB", 1, seq, 0, 255, 0, 0)
        pkt = struct.pack(HDR_FMT, MAGIC, VER, 0, seq, 0, th) + b"\x01" + body
        u.sendto(pkt, (UDP_HOST, udp_port))
        seq += 1
        time.sleep(1.0 / 30.0)

    # ---- 排空接收缓冲（0.15s 内读到的最新快照）：2s 满油位移必须明显增大（约 +21m）----
    last = first
    drain_until = time.time() + 0.15
    while time.time() < drain_until:
        try:
            last = recv_snapshot(u, th, timeout=max(0.01, drain_until - time.time()))
        except socket.timeout:
            break
    assert last["tick"] > tick0, (last["tick"], tick0)
    k0 = first["karts"][0]
    k1 = last["karts"][0]
    dist = math.hypot(k1["x"] - k0["x"], k1["z"] - k0["z"])
    assert dist > 1.0, f"kart did not advance: dist={dist:.2f} ({k0['x']:.2f},{k0['z']:.2f})->({k1['x']:.2f},{k1['z']:.2f})"
    assert k1["laps_done"] == 0 and k1["rank"] >= 1, (k1["laps_done"], k1["rank"])

    print("UDP_MOVE_OK", {
        "dist": round(dist, 2),
        "x1": round(k1["x"], 2),
        "z1": round(k1["z"], 2),
        "laps": k1["laps_done"],
        "rank": k1["rank"],
        "frames": seq - 1,
        "tick0": tick0,
        "tick1": last["tick"],
    })
    u.close()
    a.close()
    b.close()


if __name__ == "__main__":
    main()
