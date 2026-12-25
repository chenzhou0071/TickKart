"""Task 9 S2 DoD 验收脚本（跑在 WSL 内，连本机 skynet 服务端）。

模式：
  python3 tools/smoke/dod_s2.py full       # 4 人完整 2 圈 + 事件/名次/结算/Results→Ready/再开一局
  python3 tools/smoke/dod_s2.py spectate   # 掉线暂离、重连观战（输入忽略）、赛末踢出、Results 面板与重新进房
  python3 tools/smoke/dod_s2.py all        # 全部（约 3–5 分钟）

协议 v4（输入 tick 为服务器 tick 语义，包内最多带最近 5 帧冗余；快照布局同 v3）：
  TCP 9001：u32 BE 长度 + UTF-8 JSON
  UDP 9002：16B 小端头 + ch0 payload（首字节 0=HELLO / 1=INPUT / 2=SNAPSHOT）；ch1 为 KCP 事件（本脚本不消费）
             SNAPSHOT：u32 tick + u8 n + n×31B SnapshotKart（<BfffffI6B>）
                       + u16 box_mask + u8 n_missiles + n×14B SnapshotMissile（<BBfff>）
                       + u8 n_bananas + n×10B SnapshotBanana（<BBff>）
"""
import json
import math
import os
import socket
import struct
import sys
import time

TCP_HOST = os.environ.get("TCP_HOST") or os.environ.get("HOST") or "127.0.0.1"
TCP_PORT = int(os.environ.get("TCP_PORT", "9001"))
UDP_HOST = os.environ.get("UDP_HOST") or TCP_HOST
UDP_PORT = int(os.environ.get("UDP_PORT", "9002"))
TRACK_PATH = os.environ.get("TRACK_PATH", "shared/tracks/track01.json")

MAGIC, VER = 0x544B, 4
TOTAL_LAPS = 2  # 与服务端 config.lua TOTAL_LAPS 一致
HDR_STRUCT = struct.Struct("<HBBIII")
HDR_SIZE = HDR_STRUCT.size  # 16
# Python struct：共 31B：id + 5×f32(x,y,z,yaw,speed) + u32(last_input_tick) + 6×u8
# （laps_done, rank, drift_state, flags, drift_charge, item）
SNAP_KART = struct.Struct("<BfffffI6B")
assert SNAP_KART.size == 31
SNAP_MISSILE = struct.Struct("<BBfff")  # 14B：id, owner, x, z, yaw
assert SNAP_MISSILE.size == 14
SNAP_BANANA = struct.Struct("<BBff")  # 10B：id, owner, x, z
assert SNAP_BANANA.size == 10


class Client:
    """TCP 控制面客户端：非阻塞 socket + 收包缓冲 + 消息列表（自动回 pong，不入 msgs）。"""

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
        self.auto_pong = True

    def send(self, obj):
        b = json.dumps(obj, separators=(",", ":")).encode("utf-8")
        self.sock.sendall(struct.pack(">I", len(b)) + b)

    def pump(self):
        if self.closed:
            return
        while True:
            try:
                chunk = self.sock.recv(65536)
            except BlockingIOError:
                break
            except OSError:
                self.closed = True
                return
            if not chunk:
                self.closed = True
                return
            self.rxbuf += chunk
        while len(self.rxbuf) >= 4:
            ln = struct.unpack_from(">I", self.rxbuf, 0)[0]
            if len(self.rxbuf) < 4 + ln:
                break
            body = self.rxbuf[4:4 + ln]
            self.rxbuf = self.rxbuf[4 + ln:]
            m = json.loads(body.decode("utf-8"))
            if m.get("type") == "ping":
                if self.auto_pong:
                    self.send({"type": "pong", "t": m.get("t")})
                continue
            self.msgs.append(m)

    def wait(self, typ, timeout=5.0, pred=None):
        deadline = time.time() + timeout
        while time.time() < deadline:
            self.pump()
            for i, m in enumerate(self.msgs):
                if m.get("type") == typ and (pred is None or pred(m)):
                    return self.msgs.pop(i)
            time.sleep(0.005)
        raise TimeoutError(
            f"{self.name}: timeout waiting {typ}; "
            f"pending={[m.get('type') for m in self.msgs[-8:]]}")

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
        return self.wait("room_joined")

    def ready(self, value=True):
        m = {"type": "ready"}
        if not value:
            m["value"] = False
        self.send(m)

    def close(self):
        self.closed = True
        try:
            self.sock.close()
        except OSError:
            pass


class UdpEnd:
    """UDP 实时面客户端 v4：HELLO / INPUT(最近 5 帧冗余) / 解析 31B SNAPSHOT 车体与尾部箱子/导弹/香蕉（布局同 v3）。"""

    def __init__(self, token):
        self.th = token & 0xFFFFFFFF
        self.sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        self.sock.setblocking(False)
        self.dest = (UDP_HOST, UDP_PORT)
        self.seq = 0
        self.est_tick = 0   # 预计服务器将消费的 tick（快照到达后对齐 max(est_tick, snap_tick+2)）
        self.hist = []      # 最近 5 帧输入环：(tick, steer_i8, throttle_u8, brake_u8, buttons_u8)，旧→新
        self.rx = 0
        self.bad = 0
        self.last = None

    def _bad_snap(self, what):
        """v4 快照（布局同 v3）长度不足：丢弃该帧并限频告警（stderr，不污染验收输出）。"""
        self.bad += 1
        if self.bad <= 3 or self.bad % 100 == 0:
            print(f"dod_s2: bad snapshot ({what}) count={self.bad}", file=sys.stderr)

    def hello(self):
        pkt = HDR_STRUCT.pack(MAGIC, VER, 0, 0, 0, self.th) + b"\x00"
        self.sock.sendto(pkt, self.dest)

    def input(self, steer=0.0, throttle=0.0, brake=0.0, buttons=0):
        self.seq += 1
        self.est_tick += 1
        st = max(-127, min(127, int(round(steer * 127.0))))
        th = max(0, min(255, int(round(throttle * 255.0))))
        br = max(0, min(255, int(round(brake * 255.0))))
        bt = int(buttons) & 0xFF
        entry = (self.est_tick, st, th, br, bt)
        if self.hist and self.hist[-1][0] == self.est_tick:
            self.hist[-1] = entry
        else:
            self.hist.append(entry)
            if len(self.hist) > 5:
                del self.hist[:-5]
        body = struct.pack("<B", len(self.hist)) + b"".join(
            struct.pack("<IbBBB", *e) for e in self.hist)
        pkt = HDR_STRUCT.pack(MAGIC, VER, 0, self.seq, 0, self.th) + b"\x01" + body
        self.sock.sendto(pkt, self.dest)

    def pump(self):
        got = []
        while True:
            try:
                data, _ = self.sock.recvfrom(4096)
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
            if off + n * SNAP_KART.size + 3 > len(data):
                self._bad_snap("karts")
                continue
            karts = []
            for _ in range(n):
                (kid, x, y, z, yaw, speed, lit,
                 laps_done, rank, drift_state, flags, drift_charge, item) = SNAP_KART.unpack_from(data, off)
                off += SNAP_KART.size
                karts.append({
                    "id": kid, "x": x, "y": y, "z": z, "yaw": yaw, "speed": speed,
                    "lit": lit, "laps_done": laps_done, "rank": rank,
                    "drift_state": drift_state, "flags": flags, "drift_charge": drift_charge,
                    "item": item,
                })
            box_mask, n_missiles = struct.unpack_from("<HB", data, off)
            off += 3
            if off + n_missiles * SNAP_MISSILE.size + 1 > len(data):
                self._bad_snap("missiles")
                continue
            missiles = []
            for _ in range(n_missiles):
                mid, owner, mx, mz, myaw = SNAP_MISSILE.unpack_from(data, off)
                off += SNAP_MISSILE.size
                missiles.append({"id": mid, "owner": owner, "x": mx, "z": mz, "yaw": myaw})
            n_bananas = data[off]
            off += 1
            if off + n_bananas * SNAP_BANANA.size > len(data):
                self._bad_snap("bananas")
                continue
            bananas = []
            for _ in range(n_bananas):
                bid, owner, bx, bz = SNAP_BANANA.unpack_from(data, off)
                off += SNAP_BANANA.size
                bananas.append({"id": bid, "owner": owner, "x": bx, "z": bz})
            # 快照对齐：输入 tick 领先服务器当前 tick 至少 2 帧（直连固定 lead=2）
            self.est_tick = max(self.est_tick, tick + 2)
            snap = {"tick": tick, "seq": seq, "ack": ack, "karts": karts,
                    "box_mask": box_mask, "missiles": missiles, "bananas": bananas,
                    "t": time.time()}
            self.last = snap
            self.rx += 1
            got.append(snap)
        return got

    def close(self):
        try:
            self.sock.close()
        except OSError:
            pass


def load_track():
    """读 track01.json（与 bot 相同的候选路径：cwd 与 script/../../）。"""
    here = os.path.dirname(os.path.abspath(__file__))
    cands = [TRACK_PATH, os.path.normpath(os.path.join(here, "..", "..", TRACK_PATH))]
    path = next((p for p in cands if os.path.exists(p)), None)
    if path is None:
        raise FileNotFoundError(f"track not found: {cands}")
    with open(path, "r", encoding="utf-8") as f:
        d = json.load(f)
    pts = d["points"]
    return {
        "length": float(d["length"]),
        "x": [float(p["x"]) for p in pts],
        "z": [float(p["z"]) for p in pts],
        "s": [float(p["s"]) for p in pts],
    }


class Autopilot:
    """与 tools/bot/main.cpp Pursuit 相同：局部窗口最近点 + 8m 弧长前视 + 车道偏移。"""

    def __init__(self, track, gain=2.5, lookahead=8.0, lane=0.0):
        self.tr = track
        self.gain = gain
        self.lookahead = lookahead
        self.lane = lane
        self.last_idx = 0
        self.has_idx = False

    def control(self, x, z, yaw, speed):
        xs, zs, ss = self.tr["x"], self.tr["z"], self.tr["s"]
        n = len(xs)
        length = self.tr["length"]
        if self.has_idx:
            cand = [(self.last_idx + k) % n for k in range(-60, 61)]
        else:
            cand = list(range(n))
        best = 0
        best_d2 = float("inf")
        for i in cand:
            dx = x - xs[i]
            dz = z - zs[i]
            d2 = dx * dx + dz * dz
            if d2 < best_d2:
                best_d2 = d2
                best = i
        self.last_idx = best
        self.has_idx = True
        ti = best
        acc = 0.0
        for _ in range(n):
            ni = (ti + 1) % n
            ds = ss[ni] - ss[ti]
            if ds < 0.0:
                ds += length
            acc += ds
            ti = ni
            if acc >= self.lookahead:
                break
        ni = (ti + 1) % n
        tx = xs[ni] - xs[ti]
        tz = zs[ni] - zs[ti]
        tl = math.hypot(tx, tz)
        if tl > 1e-9:
            tx /= tl
            tz /= tl
        else:
            tx, tz = 0.0, 1.0
        # 切线右侧法线 (tz, -tx)：lane>0 为右侧车道，偶 slot=-1.5 左 / 奇 slot=+1.5 右
        target_x = xs[ti] + tz * self.lane
        target_z = zs[ti] - tx * self.lane
        dx = target_x - x
        dz = target_z - z
        desired = math.atan2(dx, dz)
        err = desired - yaw
        while err > math.pi:
            err -= 2.0 * math.pi
        while err < -math.pi:
            err += 2.0 * math.pi
        steer = max(-1.0, min(1.0, err * self.gain))
        if abs(err) > 0.7:
            return steer, 0.0, 0.25
        return steer, 1.0, 0.0


class Driver:
    def __init__(self, name):
        self.name = name
        self.c = None
        self.u = None
        self.pid = None
        self.token = None
        self.room_id = None
        self.slot = -1
        self.race_start = None
        self.auto = None
        self.delay = 0.0
        self.udp_send = True
        self.udp_pump = True
        self.probe_drive = False
        self.events = {}
        self.t_start = 0.0
        self.next_ka = 0.0  # pump_keepalive 下次发零输入保活的时间（30Hz 节流）


def kart_of(snap, slot):
    for k in snap["karts"]:
        if k["id"] == slot:
            return k
    return None


def own_kart(d):
    if d.u is None or d.u.last is None:
        return None
    return kart_of(d.u.last, d.slot)


def wait_race_start(c, timeout=8.0):
    """等待首个 race_start，丢弃其之前的 Ready/countdown；保留其后的比赛事件。"""
    deadline = time.time() + timeout
    while time.time() < deadline:
        c.pump()
        for i, m in enumerate(c.msgs):
            if m.get("type") == "race_start":
                c.msgs = c.msgs[i + 1:]
                return m
        time.sleep(0.005)
    raise TimeoutError(
        f"{c.name}: no race_start; pending={[m.get('type') for m in c.msgs[-8:]]}")


def check_race_start(rs, spectator=False):
    assert rs.get("type") == "race_start", rs
    assert rs.get("track") == "track01", rs
    assert rs.get("timeout_s") == 240, rs
    slot = rs.get("slot")
    assert isinstance(slot, int) and 0 <= slot <= 3, rs
    assert bool(rs.get("spectator", False)) == spectator, rs


def start_race_session(drivers, key):
    """全部 login/join（列表顺序即进房顺序/slot 顺序）→ 全部 ready → 各自收 race_start 开 UDP。"""
    for d in drivers:
        d.c = Client(d.name)
        d.c.login()
        d.pid, d.token = d.c.pid, d.c.token
    for d in drivers:
        rj = d.c.join(key)
        assert rj.get("room_id") is not None, rj
        d.room_id = rj["room_id"]
        assert d.pid in {m["id"] for m in rj.get("members", [])}, rj
    assert len({d.room_id for d in drivers}) == 1
    for d in drivers:
        d.c.msgs.clear()
        d.c.ready(True)
    t0 = None
    for d in drivers:
        rs = wait_race_start(d.c, timeout=8.0)
        check_race_start(rs, spectator=False)
        d.race_start = rs
        d.slot = rs["slot"]
        d.events = {}
        d.u = UdpEnd(d.token)
        d.u.hello()
        d.udp_send = True
        d.udp_pump = True
        if t0 is None:
            t0 = time.time()
        d.t_start = t0
    assert len({d.room_id for d in drivers}) == 1
    assert sorted(d.slot for d in drivers) == list(range(len(drivers))), [d.slot for d in drivers]


def drain_into(d, pump_udp=True):
    """把 TCP 到达消息按 type 归档进 d.events；按需 pump UDP 到 d.u.last。"""
    if d.c is not None and not d.c.closed:
        d.c.pump()
        if d.c.msgs:
            for m in d.c.msgs:
                d.events.setdefault(m.get("type"), []).append(m)
            d.c.msgs = []
    if pump_udp and d.u is not None and d.udp_pump:
        d.u.pump()


def pump_keepalive(drivers):
    """收 TCP 进 events、pump UDP 并发零输入保活（30Hz 节流，防止 est_tick 跑得比服务器 tick 快）。

    服务端 udp_rt 对在房玩家 UDP 静默 >= UDP_AWAY_S(5s) 即标暂离（不分房间状态），
    因此赛后 Results→Ready→再准备 Countdown 期间也不能停发 UDP。
    """
    now = time.monotonic()
    for d in drivers:
        if d.c is not None and not d.c.closed:
            d.c.pump()
            if d.c.msgs:
                for m in d.c.msgs:
                    d.events.setdefault(m.get("type"), []).append(m)
                d.c.msgs = []
        if d.u is not None and d.udp_pump:
            d.u.pump()
            if d.udp_send and now >= d.next_ka:
                d.u.input(0.0, 0.0, 0.0, 0)
                d.next_ka = now + 1.0 / 30.0


def _diag(drivers):
    out = {}
    for d in drivers:
        last = d.u.last if d.u is not None else None
        out[d.name] = {
            "slot": d.slot,
            "race_end": len(d.events.get("race_end", [])),
            "room_kicked": len(d.events.get("room_kicked", [])),
            "lap": len(d.events.get("lap", [])),
            "finish": len(d.events.get("finish", [])),
            "udp_rx": d.u.rx if d.u is not None else -1,
            "tick": last["tick"] if last else None,
            "laps": [k["laps_done"] for k in last["karts"]] if last else None,
        }
    return out


def drive_until(drivers, timeout_s, stop_fn, on_tick=None, tick_hz=30.0):
    """30Hz 驱动：收 TCP/UDP、按 driver 状态发驾驶/静止/试探输入，直到 stop_fn 或超时。"""
    deadline = time.time() + timeout_s
    period = 1.0 / tick_hz
    next_t = time.time()
    while True:
        now = time.time()
        for d in drivers:
            if d.c is None:
                if d.u is not None and d.udp_pump:
                    d.u.pump()
                continue
            drain_into(d, pump_udp=False)
            if d.u is not None and d.udp_pump:
                d.u.pump()
            if d.u is not None and d.udp_send:
                if d.auto is not None:
                    if now - d.t_start >= d.delay:
                        k = own_kart(d)
                        if k is not None:
                            st, th, br = d.auto.control(k["x"], k["z"], k["yaw"], k["speed"])
                        else:
                            st, th, br = 0.0, 0.0, 0.0
                        d.u.input(st, th, br, 0)
                    else:
                        # 等待发车期间发零输入（不要踩刹车：停稳后 brake 会触发倒车）
                        d.u.input(0.0, 0.0, 0.0, 0)
                elif d.probe_drive:
                    d.u.input(0.8, 1.0, 0.0, 0)  # 观战者试探输入：服务端应忽略
                else:
                    d.u.input(0.0, 0.0, 0.0, 0)
        if on_tick is not None:
            on_tick(drivers, now)
        if stop_fn(drivers):
            return
        if time.time() >= deadline:
            raise TimeoutError(f"drive_until timeout={timeout_s}s diag={_diag(drivers)}")
        next_t += period
        sleep_s = next_t - time.time()
        if sleep_s > 0:
            time.sleep(sleep_s)
        else:
            next_t = time.time()


def test_full():
    tr = load_track()
    key = f"s2_full_{int(time.time())}"
    drivers = [Driver(f"full{i}") for i in range(1, 5)]
    start_race_session(drivers, key)
    for d in drivers:
        d.auto = Autopilot(tr, lane=(-1.5 if d.slot % 2 == 0 else 1.5))
    drivers[0].delay = 2.0

    seen_laps = {}

    def on_tick(ds, now):
        for d in ds:
            last = d.u.last if d.u is not None else None
            if last is None:
                continue
            ks = last["karts"]
            assert len(ks) == 4, (d.name, len(ks))
            assert sorted(k["rank"] for k in ks) == [1, 2, 3, 4], (d.name, ks)
            own = kart_of(last, d.slot)
            assert own is not None, (d.name, d.slot)
            prev = seen_laps.get(d.name)
            if prev is not None:
                assert prev <= own["laps_done"] <= TOTAL_LAPS, (d.name, prev, own["laps_done"])
            seen_laps[d.name] = own["laps_done"]

    drive_until(drivers, 250.0,
                lambda ds: all(d.events.get("race_end") for d in ds),
                on_tick=on_tick)
    t_end = time.time()
    time.sleep(0.25)
    for d in drivers:
        drain_into(d)

    pids = {d.pid for d in drivers}
    re_by = {}
    for d in drivers:
        res = d.events.get("race_end", [])
        assert len(res) == 1, (d.name, len(res), res)
        re = res[0]
        assert re.get("reason") == "all_finished", (d.name, re)
        assert re.get("coast_s") == 5, (d.name, re)  # 全员完赛后滑行展示期（config.FINISH_COAST_S）
        assert isinstance(re.get("race_time_ms"), int) and re["race_time_ms"] > 0, re
        results = re.get("results")
        assert isinstance(results, list) and len(results) == 4, (d.name, results)
        assert [r["rank"] for r in results] == [1, 2, 3, 4], results
        assert {r["id"] for r in results} == pids, results
        assert {r["name"] for r in results} == {"full1", "full2", "full3", "full4"}, results
        for r in results:
            assert r.get("finished") is True, r
            assert r["laps"] == TOTAL_LAPS, r
            assert isinstance(r.get("time_ms"), int) and r["time_ms"] > 0, r
        times = [r["time_ms"] for r in results]
        assert times == sorted(times), times  # 名次按完赛用时升序
        assert re["race_time_ms"] == max(times), re
        re_by[d.name] = re
    base = re_by["full1"]["results"]
    for d in drivers[1:]:
        assert re_by[d.name]["results"] == base, (d.name, re_by[d.name]["results"], base)
    res_by_id = {r["id"]: r for r in base}

    # 每个客户端各收 8 条 lap（4 人×2 圈）、4 条 finish；lap_ms 递增圈事件正数
    for d in drivers:
        laps = d.events.get("lap", [])
        assert len(laps) == 4 * TOTAL_LAPS, (d.name, len(laps), laps)
        by_pid = {}
        for ev in laps:
            assert ev.get("id") in pids, ev
            by_pid.setdefault(ev["id"], []).append(ev)
        assert set(by_pid) == pids, (d.name, by_pid)
        for pid, evs in by_pid.items():
            assert [e.get("laps_done") for e in evs] == list(range(1, TOTAL_LAPS + 1)), (d.name, pid, evs)
            assert all(isinstance(e.get("lap_ms"), int) and e["lap_ms"] > 0 for e in evs), evs

    a = drivers[0]
    fins = a.events.get("finish", [])
    assert len(fins) == 4, (len(fins), fins)
    assert {e["id"] for e in fins} == pids, fins
    assert sorted(e["rank"] for e in fins) == [1, 2, 3, 4], fins
    for e in fins:
        r = res_by_id[e["id"]]
        assert e["rank"] == r["rank"] and e["time_ms"] == r["time_ms"], (e, r)

    # rank_change 回放：初值 pid→slot+1，逐条 from==当前、from!=to，最终与 results 一致
    changes = a.events.get("rank_change", [])
    assert len(changes) >= 1, changes
    sim_rank = {d.pid: d.slot + 1 for d in drivers}
    total_changes = 0
    for ev in changes:
        chs = ev.get("changes")
        assert isinstance(chs, list) and len(chs) >= 1, ev
        for c in chs:
            pid = c["id"]
            assert pid in sim_rank, c
            assert c["from"] == sim_rank[pid], (c, sim_rank)
            assert c["from"] != c["to"], c
            assert 1 <= c["to"] <= 4, c
            sim_rank[pid] = c["to"]
        assert sorted(sim_rank.values()) == [1, 2, 3, 4], sim_rank
        total_changes += len(chs)
    assert total_changes >= 4, total_changes
    final_rank = {r["id"]: r["rank"] for r in base}
    assert sim_rank == final_rank, (sim_rank, final_rank)

    # 最终快照：4 车均 2 圈，kart(slot) 名次与 results 一致
    for d in drivers:
        last = d.u.last
        assert last is not None and len(last["karts"]) == 4, (d.name, last)
        by_slot = {k["id"]: k for k in last["karts"]}
        for x in drivers:
            k = by_slot.get(x.slot)
            assert k is not None, (d.name, x.slot)
            assert k["laps_done"] == TOTAL_LAPS, (d.name, x.name, k)
            assert k["rank"] == res_by_id[x.pid]["rank"], (d.name, x.name, k, res_by_id[x.pid])

    # 全员完赛后先滑行展示 coast_s 秒（期间继续广播快照让最后完赛者自然滑行），再 Results 5s 后回 Ready；
    # Ready 成员全部 false；随后可再 ready 开新一局
    coast_s = re_by["full1"]["coast_s"]
    ticks_end = {d.name: (d.u.last["tick"] if d.u.last else None) for d in drivers}
    coast_ticks_ok = False
    results_show_at = {}
    results_ws = {}
    ready_ws = {}
    dt_ready = None
    deadline = time.time() + 8.0 + coast_s
    while time.time() < deadline:
        pump_keepalive(drivers)
        now_s = time.time() - t_end
        for d in drivers:
            if d.events.get("results_show") and d.name not in results_show_at:
                results_show_at[d.name] = now_s
        if now_s < coast_s - 0.5:
            # 无人点击「继续」：滑行展示期结束前不得广播 results_show（提前出成绩面板）
            for d in drivers:
                assert not d.events.get("results_show"), \
                    ("results_show broadcast before coast end", d.name, round(now_s, 3))
        if not coast_ticks_ok and now_s >= 1.0:
            # 滑行展示期：race_end 后 1s 内所有客户端快照 tick 必须继续推进
            coast_ticks_ok = True
            for d in drivers:
                tk = d.u.last["tick"] if d.u.last else None
                assert tk is not None and ticks_end[d.name] is not None and tk > ticks_end[d.name], \
                    ("coast snapshots must continue after race_end", d.name, ticks_end[d.name], tk)
        for d in drivers:
            for m in d.events.get("room_state", []):
                if m.get("state") == "Results":
                    results_ws.setdefault(d.name, m)
                elif m.get("state") == "Ready":
                    ready_ws.setdefault(d.name, m)
        if len(ready_ws) == len(drivers):
            dt_ready = time.time() - t_end
            break
        time.sleep(0.01)
    assert dt_ready is not None, f"no Ready after race_end; diag={_diag(drivers)}"
    assert coast_ticks_ok, "coast snapshot check never ran"
    # 滑行展示期结束：全员各收恰好 1 条 results_show，且时机在 coast_s 附近（同时出成绩面板）
    assert len(results_show_at) == len(drivers), (sorted(results_show_at), _diag(drivers))
    for d in drivers:
        rshows = d.events.get("results_show", [])
        assert len(rshows) == 1, (d.name, len(rshows), rshows)
        assert coast_s - 0.8 <= results_show_at[d.name] <= coast_s + 1.2, \
            (d.name, "results_show timing", round(results_show_at[d.name], 3), coast_s)
    assert 4.0 + coast_s <= dt_ready <= 7.5 + coast_s, \
        f"Results duration unexpected: {dt_ready:.2f}s (coast_s={coast_s})"
    assert len(results_ws) == len(drivers), (sorted(results_ws), _diag(drivers))
    for d in drivers:
        for m in (results_ws[d.name], ready_ws[d.name]):
            mm = m.get("members", [])
            assert {x["id"] for x in mm} == pids, (d.name, m)
        assert all("ready" in x and not x.get("ready") for x in ready_ws[d.name]["members"]), \
            (d.name, ready_ws[d.name])

    for d in drivers:
        d.c.ready(True)
    # 并发等 4 人 race_start：期间仍持续发 UDP 保活（否则 5s 静默被判暂离→Countdown 取消）
    new_slots = {}
    deadline = time.time() + 10.0
    while time.time() < deadline and len(new_slots) < len(drivers):
        for d in drivers:
            if d.c is not None and not d.c.closed:
                d.c.pump()
                if d.name not in new_slots:
                    for i, m in enumerate(d.c.msgs):
                        if m.get("type") == "race_start":
                            d.c.msgs.pop(i)
                            check_race_start(m, spectator=False)
                            new_slots[d.name] = m["slot"]
                            break
            if d.u is not None and d.udp_pump:
                d.u.pump()
                if d.udp_send:
                    d.u.input(0.0, 0.0, 0.0, 0)
        time.sleep(0.01)
    assert len(new_slots) == len(drivers), f"no race_start after re-ready; got={new_slots}"
    new_slots = [new_slots[d.name] for d in drivers]
    assert sorted(new_slots) == [0, 1, 2, 3], new_slots

    print("DOD_S2_FULL_OK", {
        "race_time_ms": re_by["full1"]["race_time_ms"],
        "results": [(r["name"], r["rank"], r["time_ms"]) for r in base],
        "lap_events": 4 * TOTAL_LAPS,
        "finish_events": 4,
        "rank_changes": len(changes),
        "results_to_ready_s": round(dt_ready, 2),
        "results_show_s": {k: round(v, 2) for k, v in sorted(results_show_at.items())},
        "next_slots": new_slots,
    })
    for d in drivers:
        if d.u is not None:
            d.u.close()
        if d.c is not None:
            d.c.close()


def test_spectate():
    tr = load_track()
    key = f"s2_spec_{int(time.time())}"
    # 进房顺序决定 slot：C/D 占 slot0/3（外侧发车格 -4.5/+4.5，静止），
    # A/B 占 slot1/2（自动驾驶，目标车道 ±1.5 与静止车保持 3m 间距）
    # 实施偏差③：原计划 C/D 占 slot0/1、A/B 占 slot2/3；但 A(slot2) 目标车道 -1.5
    # 正好经过静止 D(slot1) 的发车格，起步并线把 D 推走约 9.2m 导致位置断言误报；
    # 改为静止车停外侧发车格、A/B 走 ±1.5 车道，全程不与 C/D 发生碰撞。
    c = Driver("spec3")
    a = Driver("spec1")
    b = Driver("spec2")
    d = Driver("spec4")
    drivers = [c, a, b, d]
    start_race_session(drivers, key)
    assert (c.slot, a.slot, b.slot, d.slot) == (0, 1, 2, 3), \
        (c.slot, a.slot, b.slot, d.slot)
    for dr in (a, b):
        dr.auto = Autopilot(tr, lane=(-1.5 if dr.slot % 2 == 0 else 1.5))

    t0 = time.time()
    state = {
        "c_stop": None, "c_offline": None, "c_offline_s": None,
        "d_closed": None, "d_resumed": None, "d_resume_s": None,
        "d_resume_kart": None,
    }

    def final_lap_tail(dr):
        """A/B 进入最后一圈后段（或已完赛）。"""
        if dr.auto is None or dr.u is None or dr.u.last is None:
            return False
        k = own_kart(dr)
        if k is None:
            return False
        if k["laps_done"] >= TOTAL_LAPS:
            return True
        return k["laps_done"] == TOTAL_LAPS - 1 and dr.auto.last_idx >= int(0.6 * len(tr["x"]))

    def on_tick(ds, now):
        # 重连后首个观测帧（验证此后 probe 输入不改变 lit/速度/位置）
        if state["d_resumed"] is not None and d.u is not None and d.u.last is not None:
            k = kart_of(d.u.last, d.slot)
            if k is not None and state["d_resume_kart"] is None:
                state["d_resume_kart"] = (k["x"], k["z"], k["speed"], k["lit"])
        # A 视角看到 C offline（Racing room_state）
        if state["c_offline"] is None and state["c_stop"] is not None:
            for m in a.events.get("room_state", []):
                if m.get("state") != "Racing":
                    continue
                mm = next((x for x in m.get("members", []) if x["id"] == c.pid), None)
                if mm is not None and mm.get("offline"):
                    state["c_offline"] = now
                    state["c_offline_s"] = now - state["c_stop"]
                    break
        rel = now - t0
        # 实施偏差：C 若开局即停 UDP，60s 重连宽限到期会被服务器移出房间，覆盖不到
        # 「赛末踢出 offline 成员」。改为 A/B 进入最后一圈后段（约剩 40% 圈）再停 C 的 UDP：
        # 既留出 5–7s 离线检测窗口，又保证完赛发生在 C 离线后的 60s 宽限内。
        if state["c_stop"] is None and final_lap_tail(a) and final_lap_tail(b):
            # C 停止 UDP（TCP 仍回 pong），约 5–7s 后服务端标 offline
            c.udp_send = False
            c.udp_pump = False
            state["c_stop"] = now
        if state["d_closed"] is None and rel >= 2.0:
            # D 整端断开（TCP+UDP）；token 保留 60s 宽限
            d.c.close()
            d.u.close()
            d.c = None
            d.u = None
            d.udp_send = False
            d.udp_pump = False
            state["d_closed"] = now
        if state["d_resumed"] is None and rel >= 2.6:
            old_slot = d.slot
            c2 = Client("spec4")
            sess = c2.login(token=d.token)
            assert sess.get("player_id") == d.pid, (sess, d.pid)
            assert sess.get("token") == d.token, (sess, d.token)
            assert sess.get("resumed") is True, sess
            rj = c2.join(key)
            assert rj.get("room_id") == a.room_id, (rj, a.room_id)
            assert rj.get("state") == "Racing", rj
            assert len(rj.get("members", [])) == 4, rj
            assert any(x["id"] == d.pid for x in rj["members"]), rj
            c2.ready(True)
            rs = c2.wait("race_start", timeout=2.0)
            check_race_start(rs, spectator=True)
            assert rs["slot"] == old_slot, (rs, old_slot)
            u2 = UdpEnd(d.token)
            u2.hello()
            d.c = c2
            d.u = u2
            d.events = {}
            d.udp_send = True
            d.udp_pump = True
            d.auto = None
            d.probe_drive = True
            state["d_resumed"] = now
            state["d_resume_s"] = now - t0

    def stop_fn(ds):
        return (bool(a.events.get("race_end")) and bool(b.events.get("race_end"))
                and bool(d.events.get("race_end")) and bool(c.events.get("room_kicked")))

    drive_until(drivers, 250.0, stop_fn, on_tick=on_tick)
    t_end = time.time()
    time.sleep(0.25)
    for dr in drivers:
        drain_into(dr)

    assert state["c_offline"] is not None, ("C offline not observed", _diag(drivers))
    assert 4.5 <= state["c_offline_s"] <= 8.5, state["c_offline_s"]
    assert state["d_resumed"] is not None, ("D did not resume", _diag(drivers))
    assert d.c is not None and not d.c.closed, "D tcp should stay open after resume"
    assert c.u is not None and c.u.rx > 10, f"C should have snapshots before UDP stop, rx={c.u.rx}"
    assert d.u is not None and d.u.rx > 0, "D should receive snapshots after reconnect"

    pids = {a.pid, b.pid, c.pid, d.pid}
    re_by = {}
    for dr in (a, b, d):
        res = dr.events.get("race_end", [])
        assert len(res) == 1, (dr.name, len(res), res)
        re = res[0]
        assert re.get("reason") == "all_finished", (dr.name, re)
        assert re.get("coast_s") == 5, (dr.name, re)  # 全员完赛后滑行展示期（config.FINISH_COAST_S）
        assert isinstance(re.get("race_time_ms"), int) and re["race_time_ms"] > 0, re
        results = re.get("results")
        assert isinstance(results, list) and len(results) == 4, (dr.name, results)
        assert [r["rank"] for r in results] == [1, 2, 3, 4], results
        assert {r["id"] for r in results} == pids, results
        assert {r["name"] for r in results} == {"spec1", "spec2", "spec3", "spec4"}, results
        fin = [r for r in results if r.get("finished")]
        dnf = [r for r in results if not r.get("finished")]
        assert {r["id"] for r in fin} == {a.pid, b.pid}, results
        assert {r["id"] for r in dnf} == {c.pid, d.pid}, results
        assert sorted(r["rank"] for r in fin) == [1, 2], results
        assert sorted(r["rank"] for r in dnf) == [3, 4], results
        for r in fin:
            assert r["finished"] is True, r
            assert r["laps"] == TOTAL_LAPS, r
            assert isinstance(r["time_ms"], int) and r["time_ms"] > 0, r
        for r in dnf:
            assert r["finished"] is False, r
            assert r["laps"] == 0, r
            assert r["time_ms"] == 0, r
        assert re["race_time_ms"] == max(r["time_ms"] for r in results), re
        re_by[dr.name] = re
    base = re_by["spec1"]["results"]
    assert re_by["spec2"]["results"] == base, (re_by["spec2"]["results"], base)
    assert re_by["spec4"]["results"] == base, (re_by["spec4"]["results"], base)
    res_by_id = {r["id"]: r for r in base}

    ks = c.events.get("room_kicked", [])
    assert len(ks) == 1 and ks[0].get("reason") == "race_end_offline", (c.name, ks)
    assert not c.events.get("race_end"), ("kicked client must not get race_end", c.events.get("race_end"))
    c_states = [m.get("state") for m in c.events.get("room_state", [])]
    assert "Results" not in c_states and "Ready" not in c_states, c_states

    # A/B/D 最终快照：4 车名次/圈数与 results 一致；D 观战 probe 输入被忽略
    for dr in (a, b, d):
        last = dr.u.last
        assert last is not None and len(last["karts"]) == 4, (dr.name, last)
        by_slot = {k["id"]: k for k in last["karts"]}
        assert sorted(by_slot) == [0, 1, 2, 3], by_slot
        for x in drivers:
            k = by_slot[x.slot]
            r = res_by_id[x.pid]
            assert k["rank"] == r["rank"], (dr.name, x.name, k, r)
            assert k["laps_done"] == (TOTAL_LAPS if r["finished"] else 0), (dr.name, x.name, k, r)
    kd = kart_of(d.u.last, d.slot)
    assert kd is not None, (d.slot, d.u.last)
    assert kd["lit"] == 0, f"spectator input must not update last_input_tick: {kd}"
    assert abs(kd["speed"]) <= 1e-4, kd
    rk0 = state["d_resume_kart"]
    assert rk0 is not None, "D resume snapshot not captured"
    assert abs(kd["x"] - rk0[0]) <= 1e-3 and abs(kd["z"] - rk0[1]) <= 1e-3, (kd, rk0)

    # 全员完赛后先滑行展示 coast_s 秒（持续快照），再 Results 5s 后 A/B/D 收到 Ready
    # （成员只剩 3 人，全部 ready=false，C 不在其中）
    core3 = (a, b, d)
    coast_s = re_by["spec1"]["coast_s"]
    ticks_end = {dr.name: (dr.u.last["tick"] if dr.u.last else None) for dr in core3}
    coast_ticks_ok = False
    results_ws = {}
    ready_ws = {}
    dt_ready = None
    deadline = time.time() + 8.0 + coast_s
    while time.time() < deadline:
        pump_keepalive(core3)
        if not coast_ticks_ok and time.time() - t_end >= 1.0:
            coast_ticks_ok = True
            for dr in core3:
                tk = dr.u.last["tick"] if dr.u.last else None
                assert tk is not None and ticks_end[dr.name] is not None and tk > ticks_end[dr.name], \
                    ("coast snapshots must continue after race_end", dr.name, ticks_end[dr.name], tk)
        for dr in core3:
            for m in dr.events.get("room_state", []):
                if m.get("state") == "Results":
                    results_ws.setdefault(dr.name, m)
                elif m.get("state") == "Ready":
                    ready_ws.setdefault(dr.name, m)
        if len(ready_ws) == len(core3):
            dt_ready = time.time() - t_end
            break
        time.sleep(0.01)
    assert dt_ready is not None, _diag(drivers)
    assert coast_ticks_ok, "coast snapshot check never ran"
    assert 4.0 + coast_s <= dt_ready <= 7.5 + coast_s, \
        f"Results duration unexpected: {dt_ready:.2f}s (coast_s={coast_s})"
    assert len(results_ws) == len(core3), (sorted(results_ws), _diag(drivers))
    need_pids = {a.pid, b.pid, d.pid}
    for dr in core3:
        for m in (results_ws[dr.name], ready_ws[dr.name]):
            mm = m.get("members", [])
            assert {x["id"] for x in mm} == need_pids, (dr.name, m)
        assert all("ready" in x and not x.get("ready") for x in ready_ws[dr.name]["members"]), \
            (dr.name, ready_ws[dr.name])

    # C 已被踢出但 TCP 仍在：Ready 后可重新进房，A 收到 4 人 Ready room_state
    c.c.send({"type": "join_room", "key": key})
    rj = c.c.wait("room_joined", timeout=2.0)
    assert rj.get("room_id") == a.room_id, (rj, a.room_id)
    assert len(rj.get("members", [])) == 4, rj
    assert any(x["id"] == c.pid for x in rj["members"]), rj
    joined_state = None
    deadline = time.time() + 2.0
    while time.time() < deadline:
        pump_keepalive(core3)
        for m in a.events.get("room_state", []):
            if (m.get("state") == "Ready" and len(m.get("members", [])) == 4
                    and any(x["id"] == c.pid for x in m["members"])):
                joined_state = m
                break
        if joined_state is not None:
            break
        time.sleep(0.01)
    assert joined_state is not None, \
        ("A missing 4-member Ready after C rejoin", a.events.get("room_state", [])[-4:])

    print("DOD_S2_SPECTATE_OK", {
        "offline_s": round(state["c_offline_s"], 2),
        "d_resume_s": round(state["d_resume_s"], 2),
        "results": [(r["name"], r["rank"], r["time_ms"]) for r in base],
        "race_time_ms": re_by["spec1"]["race_time_ms"],
        "results_to_ready_s": round(dt_ready, 2),
        "spectator_lit": kd["lit"],
        "c_rejoin_members": len(rj["members"]),
    })
    for dr in drivers:
        if dr.u is not None:
            dr.u.close()
        if dr.c is not None:
            dr.c.close()


def main():
    mode = sys.argv[1] if len(sys.argv) > 1 else "all"
    if mode not in ("full", "spectate", "all"):
        print("usage: python3 tools/smoke/dod_s2.py [full|spectate|all]")
        sys.exit(2)
    if mode in ("full", "all"):
        test_full()
    if mode in ("spectate", "all"):
        test_spectate()
    print("DOD_S2_OK")


if __name__ == "__main__":
    main()