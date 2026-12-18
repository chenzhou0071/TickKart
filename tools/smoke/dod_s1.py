"""Task 14 S1 DoD 验收脚本（跑在 WSL 内，连本机 skynet 服务端）。

模式：
  python3 tools/smoke/dod_s1.py room        # DoD④ 异 key 隔离 + 第 5 人 ROOM_FULL
  python3 tools/smoke/dod_s1.py reconnect   # DoD③ 60s 宽限内 token 重连成功 + 超时移出 + UDP 5s 暂离
  python3 tools/smoke/dod_s1.py heartbeat   # 规格 §5.3/§5.5 TCP ping/pong：主动 ping 回显、回 pong 保活 >15s、不回 pong 约 15s 断开暂离
  python3 tools/smoke/dod_s1.py all         # 全部

协议：
  TCP 9001：u32 BE 长度 + UTF-8 JSON
  UDP 9002：16B 小端头 + ch0 payload（首字节 0=HELLO / 1=INPUT / 2=SNAPSHOT；v2 快照 30B/车）
"""
import json
import os
import select
import socket
import struct
import sys
import time

TCP_HOST = os.environ.get("TCP_HOST") or os.environ.get("HOST") or "127.0.0.1"
TCP_PORT = int(os.environ.get("TCP_PORT", "9001"))
UDP_HOST = os.environ.get("UDP_HOST") or TCP_HOST
UDP_PORT = int(os.environ.get("UDP_PORT", "9002"))
MAGIC, VER = 0x544B, 2
HDR_STRUCT = struct.Struct("<HBBIII")
HDR_SIZE = HDR_STRUCT.size  # 16


class Client:
    """TCP 控制面客户端：非阻塞 socket + 收包缓冲 + 消息列表。"""

    def __init__(self, name):
        self.name = name
        self.sock = socket.create_connection((TCP_HOST, TCP_PORT), timeout=5)
        self.sock.setblocking(False)
        self.rxbuf = b""
        self.msgs = []
        self.closed = False
        self.pid = None
        self.token = None
        self.udp_port = None
        self.auto_pong = True  # 收到服务端 ping 自动回 pong（规格 §5.3/§5.5 心跳）
        self.pings_rx = 0

    def send(self, obj):
        b = json.dumps(obj, separators=(",", ":")).encode()
        self.sock.sendall(struct.pack(">I", len(b)) + b)

    def pump(self):
        if self.closed:
            return
        while True:
            r, _, _ = select.select([self.sock], [], [], 0)
            if not r:
                break
            try:
                chunk = self.sock.recv(65536)
            except (BlockingIOError, ConnectionResetError):
                break
            if not chunk:
                self.closed = True
                break
            self.rxbuf += chunk
        while len(self.rxbuf) >= 4:
            n = struct.unpack(">I", self.rxbuf[:4])[0]
            if len(self.rxbuf) < 4 + n:
                break
            msg = json.loads(self.rxbuf[4:4 + n].decode())
            self.rxbuf = self.rxbuf[4 + n:]
            if msg.get("type") == "ping":
                self.pings_rx += 1
                if self.auto_pong:
                    try:
                        self.send({"type": "pong", "t": msg.get("t")})
                    except OSError:
                        pass
                continue  # 心跳不入业务消息列表，不干扰 wait
            self.msgs.append(msg)

    def wait(self, typ, timeout=5.0, pred=None, consume=True):
        deadline = time.time() + timeout
        while True:
            self.pump()
            for i, m in enumerate(self.msgs):
                if m.get("type") == typ and (pred is None or pred(m)):
                    if consume:
                        self.msgs.pop(i)
                    return m
            if time.time() >= deadline:
                raise TimeoutError(f"{self.name}: waiting for {typ} timeout={timeout}s, pending={self.msgs[-5:]}")
            time.sleep(0.005)

    def drain(self):
        self.pump()
        out = self.msgs
        self.msgs = []
        return out

    def login(self, token=None):
        msg = {"type": "login", "name": self.name}
        if token is not None:
            msg["token"] = token
        self.send(msg)
        s = self.wait("session")
        self.pid = s["player_id"]
        self.token = s["token"]
        self.udp_port = s["udp_port"]
        return s

    def join(self, key):
        self.send({"type": "join_room", "key": key})
        rj = self.wait("room_joined")
        return rj

    def ready(self, value=True):
        m = {"type": "ready"}
        if not value:
            m["value"] = False
        self.send(m)

    def close(self):
        try:
            self.sock.close()
        except OSError:
            pass
        self.closed = True


class UdpEnd:
    """UDP 实时面客户端：HELLO / INPUT(1 帧) / 解析 v2 SNAPSHOT（30B/车）。"""

    def __init__(self, token):
        self.th = token & 0xFFFFFFFF
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.sock.setblocking(False)
        self.dest = (UDP_HOST, UDP_PORT)
        self.seq = 0
        self.tick = 0
        self.rx = 0
        self.last = None

    def hello(self):
        pkt = HDR_STRUCT.pack(MAGIC, VER, 0, 0, 0, self.th) + b"\x00"
        self.sock.sendto(pkt, self.dest)

    def input(self, steer=0, throttle=255, brake=0, buttons=0):
        self.seq += 1
        self.tick += 1
        body = struct.pack("<BIbBBB", 1, self.tick, steer, throttle, brake, buttons)
        pkt = HDR_STRUCT.pack(MAGIC, VER, 0, self.seq, 0, self.th) + b"\x01" + body
        self.sock.sendto(pkt, self.dest)

    def pump(self):
        got = []
        while True:
            try:
                data, _ = self.sock.recvfrom(2048)
            except (BlockingIOError, ConnectionResetError, OSError):
                break
            if len(data) < HDR_SIZE + 1 + 5:
                continue
            magic, ver, ch, seq, ack, th = HDR_STRUCT.unpack_from(data, 0)
            if magic != MAGIC or ver != VER or ch != 0 or th != self.th:
                continue
            if data[HDR_SIZE] != 2:
                continue
            tick, n = struct.unpack_from("<IB", data, HDR_SIZE + 1)
            off = HDR_SIZE + 1 + 5
            karts = []
            ok = True
            for _ in range(n):
                if off + 30 > len(data):
                    ok = False
                    break
                (kid, x, y, z, yaw, speed, lit, laps_done, rank,
                 drift_state, flags, drift_charge) = struct.unpack_from("<BfffffI5B", data, off)  # 30B: 5B = 5×u8
                off += 30
                karts.append({"id": kid, "x": x, "y": y, "z": z, "yaw": yaw, "speed": speed,
                              "lit": lit, "laps_done": laps_done, "rank": rank,
                              "drift_state": drift_state, "flags": flags, "drift_charge": drift_charge})
            if not ok:
                continue
            snap = {"tick": tick, "seq": seq, "ack": ack, "karts": karts, "t": time.time()}
            self.last = snap
            self.rx += 1
            got.append(snap)
        return got

    def close(self):
        try:
            self.sock.close()
        except OSError:
            pass


def connect_login(name):
    c = Client(name)
    c.login()
    return c


RUN_SUFFIX = str(int(time.time()))[-6:]


def rk(key):
    """每轮运行用唯一房间 key，避免上一轮遗留的暂离座位影响断言。"""
    return f"{key}_{RUN_SUFFIX}"


def start_race(clients, key, throttle_check=True):
    """全部进房 → ready → 倒计时 → race_start；断言成员数。"""
    for c in clients:
        c.join(key)
    for c in clients:
        c.ready()
    starts = {}
    for c in clients:
        # 排空 countdown/room_state，等 race_start
        deadline = time.time() + 8
        while time.time() < deadline:
            c.pump()
            found = None
            for i, m in enumerate(c.msgs):
                if m.get("type") == "race_start":
                    found = c.msgs.pop(i)
                    break
            if found:
                starts[c.name] = found
                break
            time.sleep(0.005)
        if c.name not in starts:
            raise TimeoutError(f"{c.name}: no race_start")
    if throttle_check:
        assert len({s["track"] for s in starts.values()}) == 1
    return starts


# ---------------------------------------------------------------------------
# DoD④：不同 key 房间隔离 + 第 5 人 ROOM_FULL
# ---------------------------------------------------------------------------
def test_room():
    # --- 隔离：两个 2 人房 ---
    a = [connect_login("isoA1"), connect_login("isoA2")]
    b = [connect_login("isoB1"), connect_login("isoB2")]
    rj_a1 = a[0].join(rk("iso_a"))
    rj_a2 = a[1].join(rk("iso_a"))
    rj_b1 = b[0].join(rk("iso_b"))
    rj_b2 = b[1].join(rk("iso_b"))
    assert rj_a1["room_id"] == rj_a2["room_id"], (rj_a1, rj_a2)
    assert rj_b1["room_id"] == rj_b2["room_id"], (rj_b1, rj_b2)
    assert rj_a1["room_id"] != rj_b1["room_id"], "different keys must map to different rooms"
    pids_a = {a[0].pid, a[1].pid}
    pids_b = {b[0].pid, b[1].pid}
    assert {m["id"] for m in rj_a2["members"]} == pids_a, rj_a2
    assert {m["id"] for m in rj_b2["members"]} == pids_b, rj_b2
    rsa = a[0].wait("room_state", timeout=2.0, pred=lambda m: len(m["members"]) == 2)
    rsb = b[0].wait("room_state", timeout=2.0, pred=lambda m: len(m["members"]) == 2)
    assert {m["id"] for m in rsa["members"]} == pids_a, rsa
    assert {m["id"] for m in rsb["members"]} == pids_b, rsb
    assert not (pids_a & pids_b)

    # 两房各自独立开赛，快照只含本房 2 车
    sa = start_race(a, rk("iso_a"))
    sb = start_race(b, rk("iso_b"))
    assert sa[a[0].name]["slot"] in (0, 1) and sb[b[0].name]["slot"] in (0, 1)
    ua = UdpEnd(a[0].token)
    ub = UdpEnd(b[0].token)
    ua.hello()
    ub.hello()
    time.sleep(0.1)
    for _ in range(30):
        ua.input(steer=10)
        ub.input(steer=10)
        ua.pump()
        ub.pump()
        a[0].pump()
        b[0].pump()
        time.sleep(1 / 30)
    assert ua.last and ub.last, "both rooms should broadcast snapshots"
    assert len(ua.last["karts"]) == 2 and len(ub.last["karts"]) == 2, (ua.last, ub.last)
    assert ua.last["tick"] > 0 and ub.last["tick"] > 0
    ua.close()
    ub.close()
    for c in a + b:
        c.close()

    # --- 第 5 人 ROOM_FULL ---
    f = [connect_login(f"full{i}") for i in range(1, 5)]
    rj = [c.join(rk("full4")) for c in f]
    assert all(r["room_id"] == rj[0]["room_id"] for r in rj)
    assert len(rj[-1]["members"]) == 4
    c5 = connect_login("full5")
    c5.send({"type": "join_room", "key": rk("full4")})
    err = c5.wait("error")
    assert err.get("code") == "ROOM_FULL", err
    # 成员表仍为 4 人
    f[0].pump()
    rs = f[0].wait("room_state", timeout=1.0, pred=lambda m: len(m["members"]) == 4)
    assert len(rs["members"]) == 4, rs
    c5.close()
    for c in f:
        c.close()
    print("DOD4_ROOM_OK", {"iso_room_ids": [rj_a1["room_id"], rj_b1["room_id"]], "full_error": err.get("code")})


# ---------------------------------------------------------------------------
# DoD③：60s 宽限内重连成功（含赛中观战）/ 超时移出 / UDP 5s 暂离恢复
# ---------------------------------------------------------------------------
def test_udp_away():
    e = connect_login("udpE")
    f = connect_login("udpF")
    start_race([e, f], rk("udp_away"))
    ue = UdpEnd(e.token)
    uf = UdpEnd(f.token)
    ue.hello()
    uf.hello()

    def drive(seconds, send_e=True, send_f=True):
        end = time.time() + seconds
        while time.time() < end:
            if send_e:
                ue.input(steer=0)
            if send_f:
                uf.input(steer=0)
            ue.pump()
            uf.pump()
            e.pump()
            f.pump()
            time.sleep(1 / 30)

    drive(1.5)
    assert ue.rx > 10 and uf.rx > 10, (ue.rx, uf.rx)

    # F 停发 UDP（TCP 保持连接）
    t_stop = time.time()
    e.msgs.clear()
    rs = e.wait("room_state", timeout=9.0,
                pred=lambda m: any(mm["id"] == f.pid and mm.get("offline") for mm in m["members"]))
    dt_away = time.time() - t_stop
    assert 4.5 <= dt_away <= 8.5, f"UDP away detection took {dt_away:.2f}s"
    assert all(mm.get("offline") for mm in rs["members"] if mm["id"] == f.pid), rs

    # F 恢复发送 UDP → 自动上线（同一 token/连接）
    t_resume = time.time()
    f.msgs.clear()
    rs2 = None
    end = time.time() + 3.0
    while time.time() < end:
        uf.input(steer=0)
        ue.input(steer=0)
        ue.pump()
        uf.pump()
        e.pump()
        f.pump()
        for m in list(f.msgs):
            if m.get("type") == "room_state" and any(
                    mm["id"] == f.pid and not mm.get("offline") for mm in m["members"]):
                rs2 = m
                f.msgs.remove(m)
                break
        if rs2:
            break
        time.sleep(1 / 30)
    dt_resume = time.time() - t_resume
    assert rs2 is not None, "F should come back online after UDP resumes"
    assert dt_resume <= 2.5, f"UDP resume took {dt_resume:.2f}s"
    ue.close()
    uf.close()
    e.close()
    f.close()
    print("DOD3_UDP_AWAY_OK", {"away_s": round(dt_away, 2), "resume_s": round(dt_resume, 2)})


def test_grace_resume():
    a = connect_login("rcA")
    b = connect_login("rcB")
    starts = start_race([a, b], rk("rc_grace"))
    slot_b = starts[b.name]["slot"]
    ua = UdpEnd(a.token)
    ub = UdpEnd(b.token)
    ua.hello()
    ub.hello()

    def drive(seconds):
        end = time.time() + seconds
        while time.time() < end:
            ua.input(steer=0)
            ub.input(steer=0)
            ua.pump()
            ub.pump()
            a.pump()
            b.pump()
            time.sleep(1 / 30)

    drive(2.0)
    assert ua.last and ub.last, "snapshots expected before disconnect"
    b_before = next(k for k in ub.last["karts"] if k["id"] == slot_b)
    assert b_before["speed"] > 8.0, b_before

    # --- 模拟 B 断线（TCP 关 + UDP 关）---
    b_pid, b_token = b.pid, b.token
    b.close()
    ub.close()
    t_drop = time.time()
    rs = a.wait("room_state", timeout=2.0,
                pred=lambda m: any(mm["id"] == b_pid and mm.get("offline") for mm in m["members"]))
    assert rs.get("state") == "Racing", rs
    dt_offline = time.time() - t_drop
    assert dt_offline < 1.0, f"offline detected too slow: {dt_offline:.2f}s"

    # --- 3s 内凭旧 token 重连（<60s 宽限）---
    time.sleep(0.7)
    b2 = Client("rcB")
    sess = b2.login(token=b_token)
    assert sess.get("player_id") == b_pid, (sess, b_pid)
    assert sess.get("token") == b_token, sess
    assert sess.get("resumed") is True, sess
    rj = b2.join(rk("rc_grace"))
    assert len(rj["members"]) == 2 and any(m["id"] == b_pid for m in rj["members"]), rj
    assert rj.get("state") == "Racing", rj
    b2.ready()
    st = b2.wait("race_start", timeout=2.0)
    assert st.get("slot") == slot_b and st.get("spectator") is True, st
    u2 = UdpEnd(b_token)
    u2.hello()

    # B 观战：输入被服务端忽略（速度持续按 DRAG 衰减），A 正常行驶；B 能收到快照
    a_pos0 = None
    b_speed0 = None
    end = time.time() + 2.5
    while time.time() < end:
        ua.input(steer=0)
        u2.input(steer=40, throttle=255)  # 观战输入应被忽略
        ua.pump()
        u2.pump()
        a.drain()  # 排空 A 的 TCP 推送
        b2.pump()
        if ua.last and u2.last:
            if a_pos0 is None:
                la = ua.last["karts"]
                lb = u2.last["karts"]
                a_pos0 = next(k for k in la if k["id"] == a_slot(starts, a))
                b_speed0 = next(k for k in lb if k["id"] == slot_b)["speed"]
            last_a = ua.last["karts"]
            last_b = u2.last["karts"]
        time.sleep(1 / 30)
    assert u2.rx > 20, f"resumed client should receive snapshots, rx={u2.rx}"
    ka_end = next(k for k in last_a if k["id"] == a_slot(starts, a))
    kb_end = next(k for k in last_b if k["id"] == slot_b)
    a_moved = ((ka_end["x"] - a_pos0["x"]) ** 2 + (ka_end["z"] - a_pos0["z"]) ** 2) ** 0.5
    assert a_moved > 1.0, f"A should keep moving, moved={a_moved:.2f}"
    assert kb_end["speed"] < b_speed0 - 1.0, (
        f"spectator input must be ignored: speed {b_speed0:.2f} -> {kb_end['speed']:.2f}")
    assert kb_end["lit"] == 0, f"spectator input must not update last_input_tick: lit={kb_end['lit']}"
    ua.close()
    u2.close()
    a.close()
    b2.close()
    print("DOD3_GRACE_RESUME_OK", {
        "resumed_pid": b_pid, "slot": slot_b,
        "offline_s": round(dt_offline, 3),
        "b_speed": f"{b_speed0:.2f}->{kb_end['speed']:.2f}",
        "a_moved_m": round(a_moved, 2), "rx": u2.rx, "spectator_lit": kb_end["lit"],
    })


def a_slot(starts, c):
    return starts[c.name]["slot"]


def test_timeout_removal():
    c = connect_login("rcC")
    d = connect_login("rcD")
    c.join(rk("rc_timeout"))
    d.join(rk("rc_timeout"))
    c.ready(True)
    c.wait("room_state", timeout=2.0,
           pred=lambda m: any(mm["id"] == c.pid and mm.get("ready") for mm in m["members"]))
    d_pid, d_token = d.pid, d.token

    # D 断线（不准备、不进赛），C 观察 D offline → 60s 后移出
    t_drop = time.time()
    d.close()
    c.msgs.clear()
    c.wait("room_state", timeout=2.0,
           pred=lambda m: any(mm["id"] == d_pid and mm.get("offline") for mm in m["members"]))
    # 等待成员被移出（room_state members 剩 1 人）
    rs = c.wait("room_state", timeout=70.0,
                pred=lambda m: len(m["members"]) == 1 and m["members"][0]["id"] == c.pid)
    dt_removed = time.time() - t_drop
    assert 58.0 <= dt_removed <= 66.0, f"timeout removal took {dt_removed:.2f}s"
    assert rs.get("state") == "Ready", rs

    # 超时后旧 token 已失效：带旧 token 登录得到全新会话（新 pid / 新 token）
    d2 = Client("rcD")
    sess = d2.login(token=d_token)
    assert sess.get("player_id") != d_pid, (sess, d_pid)
    assert sess.get("token") != d_token, sess
    assert not sess.get("resumed"), sess
    rj = d2.join(rk("rc_timeout"))
    assert len(rj["members"]) == 2, rj
    assert any(m["id"] == d2.pid for m in rj["members"]), rj
    c.wait("room_state", timeout=1.0,
           pred=lambda m: any(mm["id"] == d2.pid for mm in m["members"]))
    d2.close()
    c.close()
    print("DOD3_TIMEOUT_REMOVAL_OK", {
        "removed_after_s": round(dt_removed, 2),
        "old_pid": d_pid, "new_pid": sess.get("player_id"), "new_token": sess.get("token") != d_token,
    })


def test_heartbeat():
    # --- 1) 客户端主动 ping：服务端 pong 原样回显 t ---
    a = connect_login("hbA")
    stamp = 1797340000
    a.send({"type": "ping", "t": stamp})
    pong = a.wait("pong", timeout=2.0)
    assert pong.get("t") == stamp, pong
    a.close()

    # --- 2) 正常回 pong：跨过 15s 超时窗口，连接保持可用 ---
    b = connect_login("hbB")
    t0 = time.time()
    while time.time() - t0 < 17.0:
        b.pump()
        assert not b.closed, f"connection closed at {time.time() - t0:.2f}s despite pongs"
        time.sleep(0.01)
    assert b.pings_rx >= 3, f"expected >=3 server pings in 17s, got {b.pings_rx}"
    rj = b.join(rk("hb_keep"))
    assert len(rj["members"]) == 1, rj
    b.close()

    # --- 3) 不回 pong：约 15s 后服务端断开连接并标记暂离（房间其他成员可见 offline）---
    silent = Client("hbSilent")
    silent.auto_pong = False
    silent.login()
    w = connect_login("hbWatch")
    silent.join(rk("hb_drop"))
    w.join(rk("hb_drop"))
    w.wait("room_state", timeout=2.0, pred=lambda m: len(m["members"]) == 2)

    t_silent = time.time()
    offline_seen = None
    while time.time() - t_silent < 20.0:
        silent.pump()  # auto_pong=False：只收不回
        w.pump()
        for i, m in enumerate(w.msgs):
            if m.get("type") == "room_state" and any(
                    mm["id"] == silent.pid and mm.get("offline") for mm in m["members"]):
                offline_seen = w.msgs.pop(i)
                break
        if offline_seen:
            break
        time.sleep(0.01)
    dt_drop = time.time() - t_silent
    assert offline_seen is not None, "silent client should be marked offline after pong timeout"
    assert 14.0 <= dt_drop <= 18.0, f"pong timeout took {dt_drop:.2f}s"
    assert silent.pings_rx >= 2, f"expected server pings before timeout, got {silent.pings_rx}"
    assert len(offline_seen["members"]) == 2, offline_seen  # 60s 宽限保留座位
    end = time.time() + 1.0
    while not silent.closed and time.time() < end:
        silent.pump()
        time.sleep(0.01)
    assert silent.closed, "server should close the TCP connection after pong timeout"

    silent.close()
    w.close()
    print("DOD_HEARTBEAT_OK", {
        "echo_t": pong.get("t"),
        "keepalive_17s_pings": b.pings_rx,
        "timeout_s": round(dt_drop, 2),
        "silent_pings": silent.pings_rx,
        "offline_members": len(offline_seen["members"]),
        "silent_closed": silent.closed,
    })


def main():
    mode = sys.argv[1] if len(sys.argv) > 1 else "all"
    if mode in ("room", "all"):
        test_room()
    if mode in ("reconnect", "all"):
        test_udp_away()
        test_grace_resume()
        test_timeout_removal()
    if mode in ("heartbeat", "all"):
        test_heartbeat()
    print("DOD_ALL_OK" if mode == "all" else "DOD_OK")


if __name__ == "__main__":
    main()
