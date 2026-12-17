"""Task 8 冒烟：两客户端登录 → 同 key 进房 → 双 ready → countdown(3s) → race_start。

时序要点：
- 进房后房间会广播 room_state（可能先于 room_joined 到达），统一用 recv_until 按类型收。
- A ready 后 B 也会收到一封 A 状态的 room_state（B.ready 尚为 false），先排掉再让 B ready。
"""
import os
import socket
import json
import struct
import time

HOST = os.environ.get("TCP_HOST") or os.environ.get("HOST") or "127.0.0.1"
PORT = int(os.environ.get("TCP_PORT", "9001"))


def connect():
    return socket.create_connection((HOST, PORT), timeout=5)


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


a = connect()
sa = login(a, "flowA")
b = connect()
sb = login(b, "flowB")

# A 进房 k1（带 animal）；B 缺省 animal 回退默认 fika
send(a, {"type": "join_room", "key": "k1", "animal": "mimi"})
rj = recv_until(a, "room_joined")
assert len(rj["members"]) == 1, rj
assert rj["members"][0]["id"] == sa["player_id"], rj
assert rj["members"][0]["animal"] == "mimi", rj

# B 进房：B 收 room_joined(2 人)，A 收 room_state(2 人)
send(b, {"type": "join_room", "key": "k1"})
rj2 = recv_until(b, "room_joined")
assert len(rj2["members"]) == 2, rj2
assert [m["animal"] for m in rj2["members"]] == ["mimi", "fika"], rj2
rs_a = recv_until(a, "room_state")
assert len(rs_a["members"]) == 2, rs_a
assert [m["animal"] for m in rs_a["members"]] == ["mimi", "fika"], rs_a

# A 切换动物 set_animal：全房广播 room_state，A 变为 mochi、B 仍 fika
send(a, {"type": "set_animal", "animal": "mochi"})
rs_an_a = recv_until(a, "room_state")
rs_an_b = recv_until(b, "room_state")
assert [m["animal"] for m in rs_an_a["members"]] == ["mochi", "fika"], rs_an_a
assert [m["animal"] for m in rs_an_b["members"]] == ["mochi", "fika"], rs_an_b

# A ready 生效；B 也收到一封（A ready / B 未 ready），排掉
send(a, {"type": "ready"})
rs1 = recv_until(a, "room_state")
me_a = [m for m in rs1["members"] if m["id"] == sa["player_id"]]
assert me_a and me_a[0]["ready"] is True, rs1
_ = recv_until(b, "room_state")

# B ready → 双方收到全员 ready 的 room_state → countdown → race_start
send(b, {"type": "ready"})
rs_all = recv_until(b, "room_state")
assert all(m["ready"] for m in rs_all["members"]), rs_all
rs_all_a = recv_until(a, "room_state")
assert all(m["ready"] for m in rs_all_a["members"]), rs_all_a

cd = recv_until(b, "countdown")
assert cd["seconds"] == 3, cd
_ = recv_until(a, "countdown")

# --- 倒计时取消：B 取消准备 → 回 Ready，原倒计时作废 ---
send(b, {"type": "ready", "value": False})
rs_cancel_b = recv_until(b, "room_state")
assert rs_cancel_b["state"] == "Ready", rs_cancel_b
assert not all(m["ready"] for m in rs_cancel_b["members"]), rs_cancel_b
rs_cancel_a = recv_until(a, "room_state")
assert rs_cancel_a["state"] == "Ready", rs_cancel_a

# 原 3s 窗口过去后不应收到 race_start
b.settimeout(3.5)
while True:
    try:
        msg = recv_msg(b)
    except socket.timeout:
        break
    if msg.get("type") == "ping":  # 控制面心跳：回 pong 保活
        send(b, {"type": "pong", "t": msg.get("t")})
        continue
    assert msg.get("type") != "race_start", msg

# --- 重新准备 → 再次倒计时 → race_start ---
send(b, {"type": "ready"})
rs_again = recv_until(b, "room_state")
assert all(m["ready"] for m in rs_again["members"]), rs_again
cd2 = recv_until(b, "countdown")
assert cd2["seconds"] == 3, cd2
t0 = time.time()
race = recv_until(b, "race_start", timeout=6)
dt = time.time() - t0
assert race["track"] == "track01", race
assert dt >= 2.5, f"countdown too short: {dt}"

print("ROOM_FLOW_OK", {"dt": round(dt, 2), "members": len(rs_all["members"]), "track": race["track"], "cancel": True, "animal": "mochi"})
a.close()
b.close()
