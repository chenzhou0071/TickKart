"""Task 12 S3 DoD 端到端验收脚本（跑在 WSL 内，连本机 skynet 服务端）。

4 个内置客户端（纯 Python 标准库）同房跑 2 圈带道具整局：
  - 协议 v4（输入 tick 为服务器 tick 语义，包内最多带最近 5 帧冗余；快照布局同 v3）：
    16B 头 + 31B 快照车体 + box_mask / 导弹 / 香蕉尾部；
  - ch1 最小 KCP 下行接收器：只收 12B 事件（cmd=81 PUSH）并立即回 ACK（cmd=82），
    校验事件 pad==0、seq 连续、4 客户端完全一致，且与 SERVER_LOG 新增窗口内
    ROOM_EVENT item_get/item_use/hit 行数/分类型计数一致；
  - 第一局比赛中热重载 items.lua：BOX_RESPAWN_S 3.0→1.0（≤2.5s 内出现新的
    ITEMS_RELOAD 与 ROOM_ITEMS_UPDATE，快照不断线，1.0s 配置下箱重生间隔 ≤1.8s）
    → 恢复 3.0 → 写非法值（PICKUP_RADIUS = -1）等 ITEMS_RELOAD_FAIL 且旧值仍生效
    → 恢复原文件等新的 ITEMS_RELOAD 3.0 成功；finally 必恢复原字节并校验一致
    （失败打印 DOD_S3_RESTORE_FAIL 非 0 退出）；
  - 赛后 Results 约 5 s 后回 Ready，再 ready 可收到新 race_start（slot 0..3 重排）。

环境变量：
  TCP_HOST/TCP_PORT/UDP_HOST/UDP_PORT/TRACK_PATH 沿用 dod_s2.py；
  SERVER_LOG 必需（缺失打印 DOD_S3_NEED_SERVER_LOG，退出码 2）；
  ITEMS_LUA_PATH 默认 server/service/rules/items.lua。

用法：SERVER_LOG=/tmp/server.log python3 tools/smoke/dod_s3.py
"""
import json
import math
import os
import re
import socket
import struct
import sys
import time
import traceback

TCP_HOST = os.environ.get("TCP_HOST") or os.environ.get("HOST") or "127.0.0.1"
TCP_PORT = int(os.environ.get("TCP_PORT", "9001"))
UDP_HOST = os.environ.get("UDP_HOST") or TCP_HOST
UDP_PORT = int(os.environ.get("UDP_PORT", "9002"))
TRACK_PATH = os.environ.get("TRACK_PATH", "shared/tracks/track01.json")
SERVER_LOG = os.environ.get("SERVER_LOG", "")
ITEMS_LUA_PATH = os.environ.get("ITEMS_LUA_PATH", "server/service/rules/items.lua")

MAGIC, VER = 0x544B, 4
TOTAL_LAPS = 2  # 与服务端 config.lua TOTAL_LAPS 一致
HDR_STRUCT = struct.Struct("<HBBIII")
HDR_SIZE = HDR_STRUCT.size  # 16
# 快照 v4（布局同 v3）：31B 车体（id + 5×f32(x,y,z,yaw,speed) + u32(last_input_tick) + 6×u8
# （laps_done, rank, drift_state, flags, drift_charge, item））
SNAP_KART = struct.Struct("<BfffffI6B")
assert SNAP_KART.size == 31
SNAP_MISSILE = struct.Struct("<BBfff")  # 14B：id, owner, x, z, yaw
assert SNAP_MISSILE.size == 14
SNAP_BANANA = struct.Struct("<BBff")  # 10B：id, owner, x, z
assert SNAP_BANANA.size == 10

# ch1 KCP 最小下行接收（IKCP 24B 头小端）
KCP_CMD_PUSH = 81
KCP_CMD_ACK = 82
KCP_HDR = struct.Struct("<IBBHIIII")  # conv, cmd, frg, wnd, ts, sn, una, len
assert KCP_HDR.size == 24
KCP_WND = 256
MAX_PKT = 512
# 事件 12B：type, a, b, c, seq(u16), tick(u32), slot, pad
EVENT_STRUCT = struct.Struct("<BBBBHIBB")
assert EVENT_STRUCT.size == 12
EV_GET, EV_USE, EV_HIT = 1, 2, 3
EVENT_NAMES = {EV_GET: "item_get", EV_USE: "item_use", EV_HIT: "hit"}

TC_FLAG_SPIN = 0x10
TC_FLAG_SLOW = 0x20
TC_FLAG_STUN = 0x40

# 热重载场景常量
RELOAD_TIMEOUT_S = 2.5
PICK_TIMEOUT_S = 45.0
EVENT_AFTER_FAIL_TIMEOUT_S = 45.0
SNAP_CONTINUITY_MAX_GAP_S = 0.5
BOX_RESPAWN_MAX_S = 1.8

_RELOAD_1_RE = re.compile(r"ITEMS_RELOAD version=\d+ missile_speed=55 box_respawn_s=1\s*$")
_RELOAD_3_RE = re.compile(r"ITEMS_RELOAD version=\d+ missile_speed=55 box_respawn_s=3\s*$")


class LogTail:
    """从脚本启动时的文件末尾开始增量读取 SERVER_LOG（新增窗口）。

    只返回完整行（按 \\n 切分，末尾不完整残行留待下次）；skynet logger 每行 fflush，
    因此比赛进行中轮询可及时看到 ITEMS_RELOAD / ROOM_ITEMS_UPDATE 等日志。
    """

    def __init__(self, path):
        self.path = path
        if not os.path.exists(path):
            raise FileNotFoundError(f"SERVER_LOG not found: {path}")
        self.offset = os.path.getsize(path)
        self.buf = b""
        self.lines = []

    def poll(self):
        try:
            size = os.path.getsize(self.path)
        except OSError:
            return self.lines
        if size < self.offset:  # 文件被截断/轮转：从头继续
            self.offset = 0
            self.buf = b""
        if size > self.offset:
            with open(self.path, "rb") as f:
                f.seek(self.offset)
                chunk = f.read()
            self.offset += len(chunk)
            self.buf += chunk
            parts = self.buf.split(b"\n")
            self.buf = parts.pop()
            for raw in parts:
                self.lines.append(raw.decode("utf-8", "replace").rstrip("\r"))
        return self.lines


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
    """UDP v4 实时面客户端：ch0 快照解析 + ch1 最小 KCP 下行接收器。

    KCP 接收器只实现下行事件交付所需的最小逻辑（不实现上行 KCP 发送）：
      - 解析 IKCP 24B 头（一个 UDP 包可含多段）；
      - cmd=81 PUSH：sn==rcv_nxt 则收 12B 完整事件（frg=0）并 rcv_nxt++，立即回
        ACK 段（cmd=82, sn=收到的 sn, una=rcv_nxt, wnd=256, len=0, conv=th, ts 回显）；
      - 重复 sn 重发 ACK；sn>rcv_nxt（缺口）不 ACK 等重传。
      - ACK 经 UDP ch1 16B 头发出（VER=4, ch=1, seq 自增, ack=最新快照 seq 或 0, th）。
    """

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
        self.prev_tick = None
        self.tick_nonmono = 0
        self.last = None
        # ch1 KCP 下行接收状态
        self.kseq = 0
        self.rcv_nxt = 0
        self.kcp_pkts = 0
        self.kcp_bad = 0
        self.kcp_dups = 0
        self.kcp_ooo = 0
        self.events = []  # (type, seq, tick, slot, a, b, c)
        self.collect_events = True
        # 热重载期间快照到达间隔（“不断线”断言）
        self.gap_tracking = False
        self.last_snap_arrival = None
        self.max_snap_gap = 0.0

    def start_gap_tracking(self):
        self.gap_tracking = True
        self.last_snap_arrival = time.time()
        self.max_snap_gap = 0.0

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

    def _bad_pkt(self, what):
        self.bad += 1
        if self.bad <= 3 or self.bad % 100 == 0:
            print(f"dod_s3: bad packet ({what}) count={self.bad}", file=sys.stderr)

    def _bad_kcp(self, what):
        self.kcp_bad += 1
        if self.kcp_bad <= 5:
            print(f"dod_s3: bad kcp ({what}) count={self.kcp_bad}", file=sys.stderr)

    def _send_kcp_ack(self, sn, ts):
        seg = KCP_HDR.pack(self.th, KCP_CMD_ACK, 0, KCP_WND, ts & 0xFFFFFFFF,
                           sn & 0xFFFFFFFF, self.rcv_nxt & 0xFFFFFFFF, 0)
        self.kseq = (self.kseq + 1) & 0xFFFFFFFF
        ack = self.last["seq"] if self.last is not None else 0
        pkt = HDR_STRUCT.pack(MAGIC, VER, 1, self.kseq, ack, self.th) + seg
        if len(pkt) > MAX_PKT:
            self._bad_kcp(f"ack oversize {len(pkt)}")
            return
        self.sock.sendto(pkt, self.dest)

    def _handle_kcp(self, payload):
        self.kcp_pkts += 1
        off = 0
        plen = len(payload)
        while off + KCP_HDR.size <= plen:
            conv, cmd, frg, _wnd, ts, sn, _una, ln = KCP_HDR.unpack_from(payload, off)
            off += KCP_HDR.size
            if off + ln > plen:
                self._bad_kcp(f"truncated seg len={ln}")
                return
            body = payload[off:off + ln]
            off += ln
            if conv != self.th:
                self._bad_kcp(f"conv={conv} != {self.th}")
                continue
            if cmd != KCP_CMD_PUSH:
                continue  # ACK/WASK/WINS：本端不上行 KCP 数据，忽略
            if frg != 0 or ln != EVENT_STRUCT.size:
                self._bad_kcp(f"push frg={frg} len={ln}")
                continue
            if sn == self.rcv_nxt:
                et, a, b, c, eseq, etick, eslot, pad = EVENT_STRUCT.unpack(body)
                if pad != 0:
                    self._bad_kcp(f"pad={pad}")
                elif self.collect_events:
                    self.events.append((et, eseq, etick, eslot, a, b, c))
                self.rcv_nxt = (self.rcv_nxt + 1) & 0xFFFFFFFF
                self._send_kcp_ack(sn, ts)
            elif sn < self.rcv_nxt:
                # 重复段：重发 ACK，不重复交付事件
                self.kcp_dups += 1
                self._send_kcp_ack(sn, ts)
            else:
                # 乱序/缺口：不 ACK，等待服务端重传
                self.kcp_ooo += 1

    def pump(self):
        got = []
        while True:
            try:
                data, _ = self.sock.recvfrom(4096)
            except (BlockingIOError, ConnectionResetError, OSError):
                break
            if len(data) < HDR_SIZE:
                self._bad_pkt("short header")
                continue
            if len(data) > MAX_PKT:
                self._bad_pkt(f"oversize {len(data)}")
                continue
            magic, ver, ch, seq, ack, th = HDR_STRUCT.unpack_from(data, 0)
            if magic != MAGIC or ver != VER or th != self.th:
                self._bad_pkt("header")
                continue
            if ch == 1:
                self._handle_kcp(data[HDR_SIZE:])
                continue
            if ch != 0:
                self._bad_pkt(f"ch={ch}")
                continue
            if len(data) < HDR_SIZE + 1 + 5:
                self._bad_pkt("short snap")
                continue
            if data[HDR_SIZE] != 2:
                continue  # 非 SNAPSHOT 忽略
            tick, n = struct.unpack_from("<IB", data, HDR_SIZE + 1)
            off = HDR_SIZE + 1 + 5
            if n > 64 or off + n * SNAP_KART.size + 3 > len(data):
                self._bad_pkt("karts")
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
            if n_missiles > 8 or off + n_missiles * SNAP_MISSILE.size + 1 > len(data):
                self._bad_pkt("missiles")
                continue
            missiles = []
            for _ in range(n_missiles):
                mid, owner, mx, mz, myaw = SNAP_MISSILE.unpack_from(data, off)
                off += SNAP_MISSILE.size
                missiles.append({"id": mid, "owner": owner, "x": mx, "z": mz, "yaw": myaw})
            n_bananas = data[off]
            off += 1
            if n_bananas > 8 or off + n_bananas * SNAP_BANANA.size > len(data):
                self._bad_pkt("bananas")
                continue
            bananas = []
            for _ in range(n_bananas):
                bid, owner, bx, bz = SNAP_BANANA.unpack_from(data, off)
                off += SNAP_BANANA.size
                bananas.append({"id": bid, "owner": owner, "x": bx, "z": bz})
            if self.prev_tick is not None and tick <= self.prev_tick:
                self.tick_nonmono += 1
            self.prev_tick = tick
            # 快照对齐：输入 tick 领先服务器当前 tick 至少 2 帧（直连固定 lead=2）
            self.est_tick = max(self.est_tick, tick + 2)
            t_arr = time.time()
            if self.gap_tracking and self.last_snap_arrival is not None:
                gap = t_arr - self.last_snap_arrival
                if gap > self.max_snap_gap:
                    self.max_snap_gap = gap
            self.last_snap_arrival = t_arr
            snap = {"tick": tick, "seq": seq, "ack": ack, "karts": karts,
                    "box_mask": box_mask, "missiles": missiles, "bananas": bananas,
                    "t": t_arr}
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
    """读 track01.json（与 dod_s2 相同候选路径：cwd 与 script/../../）。"""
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
    """与 dod_s2.py / tools/bot 相同的追踪自动驾驶：局部窗口最近点 + 8m 前视 + 车道偏移。"""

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
        self.events = {}
        self.t_start = 0.0
        self.next_hello = 0.0
        self.next_ka = 0.0  # pump_keepalive 下次发零输入保活的时间（30Hz 节流）
        # 自动用道具（同 Task 11）：持 item!=0 && 未受击（flags 0x10/0x40 均为 0）计 15 tick 后一帧 buttons=2
        self.item_ticks = 0
        self.item_pulse = False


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
    """全部 login/join → 全部 ready → 各自收 race_start 开 UDP 并发 HELLO。"""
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
        d.next_hello = time.time() + 0.3
        if t0 is None:
            t0 = time.time()
        d.t_start = t0
    assert len({d.room_id for d in drivers}) == 1
    assert sorted(d.slot for d in drivers) == list(range(len(drivers))), [d.slot for d in drivers]


def drain_into(d):
    """把 TCP 到达消息按 type 归档进 d.events；pump UDP（快照 + KCP 事件/ACK）。"""
    if d.c is not None and not d.c.closed:
        d.c.pump()
        if d.c.msgs:
            for m in d.c.msgs:
                d.events.setdefault(m.get("type"), []).append(m)
            d.c.msgs = []
    if d.u is not None:
        d.u.pump()


def pump_keepalive(drivers):
    """收 TCP 进 events、pump UDP 并发零输入保活（30Hz 节流，防止 est_tick 跑得比服务器 tick 快）。

    防 5s UDP 静默被判暂离；30Hz 节流避免每 10ms 调 input() 让 est_tick 约 3× 增长。
    """
    now = time.monotonic()
    for d in drivers:
        if d.c is not None and not d.c.closed:
            d.c.pump()
            if d.c.msgs:
                for m in d.c.msgs:
                    d.events.setdefault(m.get("type"), []).append(m)
                d.c.msgs = []
        if d.u is not None:
            d.u.pump()
            if d.u.last is None and time.time() >= d.next_hello:
                d.u.hello()
                d.next_hello = time.time() + 0.3
            if now >= d.next_ka:
                d.u.input(0.0, 0.0, 0.0, 0)
                d.next_ka = now + 1.0 / 30.0


def _diag(drivers):
    out = {}
    for d in drivers:
        last = d.u.last if d.u is not None else None
        out[d.name] = {
            "slot": d.slot,
            "race_end": len(d.events.get("race_end", [])),
            "lap": len(d.events.get("lap", [])),
            "finish": len(d.events.get("finish", [])),
            "udp_rx": d.u.rx if d.u is not None else -1,
            "tick": last["tick"] if last else None,
            "kcp_events": len(d.u.events) if d.u is not None else -1,
        }
    return out


def drive_race(drivers, timeout_s, stop_fn, on_tick, tick_hz=30.0):
    """30Hz 驱动：收 TCP/UDP、发车道自动驾驶 + 自动用道具输入，直到 stop_fn 或超时。"""
    deadline = time.time() + timeout_s
    period = 1.0 / tick_hz
    next_t = time.time()
    while True:
        now = time.time()
        for d in drivers:
            drain_into(d)
            if d.u is None:
                continue
            if d.u.last is None and now >= d.next_hello:
                d.u.hello()
                d.next_hello = now + 0.3
            k = own_kart(d)
            buttons = 0
            if k is not None and k["item"] != 0 and (k["flags"] & (TC_FLAG_SPIN | TC_FLAG_STUN)) == 0:
                if d.item_pulse:
                    buttons = 2
                    d.item_pulse = False
                    d.item_ticks = 0
                else:
                    d.item_ticks += 1
                    if d.item_ticks >= 15:
                        d.item_pulse = True
            else:
                d.item_ticks = 0
                d.item_pulse = False
            if d.auto is not None and k is not None and now - d.t_start >= d.delay:
                st, th, br = d.auto.control(k["x"], k["z"], k["yaw"], k["speed"])
            else:
                st, th, br = 0.0, 0.0, 0.0
            d.u.input(st, th, br, buttons)
        on_tick(drivers, now)
        if stop_fn(drivers):
            return
        if time.time() >= deadline:
            raise TimeoutError(f"drive_race timeout={timeout_s}s diag={_diag(drivers)}")
        next_t += period
        sleep_s = next_t - time.time()
        if sleep_s > 0:
            time.sleep(sleep_s)
        else:
            next_t = time.time()


# ---------------- items.lua 热重载场景 ----------------

def read_items_file(path):
    with open(path, "rb") as f:
        return f.read()


def write_items_file(path, data):
    with open(path, "wb") as f:
        f.write(data)


def restore_items_file(path, orig):
    """finally 兜底：恢复原字节并校验一致；失败打印 DOD_S3_RESTORE_FAIL 并非 0 退出。"""
    try:
        cur = read_items_file(path)
    except OSError as e:
        print("DOD_S3_RESTORE_FAIL", f"read failed: {e}")
        raise SystemExit(3)
    if cur != orig:
        try:
            write_items_file(path, orig)
        except OSError as e:
            print("DOD_S3_RESTORE_FAIL", f"write failed: {e}")
            raise SystemExit(3)
    try:
        after = read_items_file(path)
    except OSError as e:
        print("DOD_S3_RESTORE_FAIL", f"read failed: {e}")
        raise SystemExit(3)
    if after != orig:
        print("DOD_S3_RESTORE_FAIL", f"bytes mismatch after restore ({len(after)} vs {len(orig)})")
        raise SystemExit(3)


def make_items_1s(orig):
    tok3 = b"BOX_RESPAWN_S = 3.0"
    tok1 = b"BOX_RESPAWN_S = 1.0"
    assert tok3 in orig, "items.lua 未找到 'BOX_RESPAWN_S = 3.0'"
    return orig.replace(tok3, tok1, 1)


def make_items_invalid(orig):
    tok_ok = b"PICKUP_RADIUS = 2.5"
    tok_bad = b"PICKUP_RADIUS = -1"
    assert tok_ok in orig, "items.lua 未找到 'PICKUP_RADIUS = 2.5'"
    return orig.replace(tok_ok, tok_bad, 1)


def _room_update_re(room_key, val):
    return re.compile(
        r"ROOM_ITEMS_UPDATE\s+" + re.escape(room_key) +
        r"\s+missile_speed=55\s+box_respawn_s=" + str(val) + r"\s*$")


class BoxTracker:
    """从快照 box_mask 观测 1→0→1 重生周期（仅 counting=True 时统计，1 tick = 1/30 s）。"""

    def __init__(self):
        self.prev_mask = None
        self.down_tick = {}
        self.counting = False
        self.intervals_s = []
        self.first_interval_s = None

    def feed(self, mask, tick):
        if self.prev_mask is None:
            self.prev_mask = mask
            return
        if self.counting:
            fell = self.prev_mask & (~mask & 0xFFFF)
            rose = mask & (~self.prev_mask & 0xFFFF)
            for bit in range(16):
                b = 1 << bit
                if fell & b:
                    self.down_tick[bit] = tick
                elif rose & b and bit in self.down_tick:
                    dt_s = (tick - self.down_tick.pop(bit)) / 30.0
                    self.intervals_s.append(dt_s)
                    if self.first_interval_s is None:
                        self.first_interval_s = dt_s
        else:
            self.down_tick.clear()
        self.prev_mask = mask


class HotReload:
    """第一局比赛进行中的 items.lua 热重载验收状态机（在 30Hz on_tick 内推进）。

    流程：写 BOX_RESPAWN_S=1.0 → 等 ITEMS_RELOAD+ROOM_ITEMS_UPDATE（≤2.5s）
    → 等某箱 1→0→1 重生间隔 ≤1.8s → 恢复原文件等 3.0 → 写非法 PICKUP_RADIUS=-1
    → 等 ITEMS_RELOAD_FAIL → 等新事件确认旧值仍生效 → 恢复原文件等新的 3.0 成功。
    """

    def __init__(self, items_path, orig):
        self.items_path = items_path
        self.orig = orig
        self.items_1s = make_items_1s(orig)
        self.items_bad = make_items_invalid(orig)
        self.log = None
        self.room_key = ""
        self.state = "idle"
        self.t_state = 0.0
        self.mark_idx = 0
        self.rx0 = {}
        self.box = BoxTracker()
        self.box_respawn_observed_s = None
        self.reload_ms = None
        self.restore_ms = None
        self.fail_ms = None
        self.recover_ms = None
        self.fail_ev_base = None
        self.gap_stopped = False

    @property
    def done(self):
        return self.state == "done"

    def _poll_new(self):
        self.log.poll()
        return self.log.lines[self.mark_idx:]

    def _mark(self):
        self.log.poll()
        self.mark_idx = len(self.log.lines)

    def _write(self, data):
        write_items_file(self.items_path, data)

    def _rx_all_advanced(self, drivers):
        return all(d.u is not None and d.u.rx > self.rx0.get(d.name, 0) for d in drivers)

    def _enter(self, state, now, drivers):
        self.state = state
        self.t_state = now
        self.rx0 = {d.name: d.u.rx for d in drivers if d.u is not None}

    def on_tick(self, drivers, now):
        if self.state == "done":
            return
        if self.state == "idle":
            if not all(d.u is not None and d.u.rx >= 3 for d in drivers):
                return
            for d in drivers:
                d.u.start_gap_tracking()
            self._mark()
            self._write(self.items_1s)
            self._enter("wait_reload_1", now, drivers)
            return
        lines = self._poll_new()
        elapsed = now - self.t_state
        if self.state == "wait_reload_1":
            reload_ok = any(_RELOAD_1_RE.search(ln) for ln in lines)
            room_ok = any(_room_update_re(self.room_key, 1).search(ln) for ln in lines)
            if reload_ok and room_ok:
                assert elapsed <= RELOAD_TIMEOUT_S, \
                    f"hot reload 1.0 took {elapsed:.3f}s > {RELOAD_TIMEOUT_S}s"
                assert self._rx_all_advanced(drivers), "snapshots stalled during reload 1.0 wait"
                self.reload_ms = elapsed * 1000.0
                self.box.counting = True
                self._enter("wait_pick_1s", now, drivers)
            elif elapsed > RELOAD_TIMEOUT_S:
                raise AssertionError(
                    f"hot reload 1.0 not observed in {RELOAD_TIMEOUT_S}s; new_lines={lines[-6:]}")
        elif self.state == "wait_pick_1s":
            iv = self.box.first_interval_s
            if iv is not None:
                assert iv <= BOX_RESPAWN_MAX_S, \
                    f"box respawn under BOX_RESPAWN_S=1.0 took {iv:.3f}s (> {BOX_RESPAWN_MAX_S}s)"
                assert iv > 0.5, f"box respawn interval suspiciously short: {iv:.3f}s"
                self.box_respawn_observed_s = iv
                self.box.counting = False
                self._mark()
                self._write(self.orig)
                self._enter("wait_reload_3a", now, drivers)
            elif elapsed > PICK_TIMEOUT_S:
                raise AssertionError(
                    f"no box 1->0->1 cycle under BOX_RESPAWN_S=1.0 in {PICK_TIMEOUT_S}s; "
                    f"intervals={self.box.intervals_s}")
        elif self.state == "wait_reload_3a":
            reload_ok = any(_RELOAD_3_RE.search(ln) for ln in lines)
            room_ok = any(_room_update_re(self.room_key, 3).search(ln) for ln in lines)
            if reload_ok and room_ok:
                assert self._rx_all_advanced(drivers), "snapshots stalled during restore 3.0 wait"
                self.restore_ms = elapsed * 1000.0
                self._mark()
                self._write(self.items_bad)
                self._enter("wait_fail", now, drivers)
            elif elapsed > RELOAD_TIMEOUT_S:
                raise AssertionError(
                    f"restore to 3.0 not observed in {RELOAD_TIMEOUT_S}s; new_lines={lines[-6:]}")
        elif self.state == "wait_fail":
            if any("ITEMS_RELOAD version=" in ln for ln in lines):
                raise AssertionError(f"invalid items.lua was accepted: {lines[-4:]}")
            if any("ITEMS_RELOAD_FAIL err=" in ln for ln in lines):
                assert self._rx_all_advanced(drivers), "snapshots stalled during invalid items wait"
                self.fail_ms = elapsed * 1000.0
                self.fail_ev_base = sum(len(d.u.events) for d in drivers)
                self._enter("wait_event_after_fail", now, drivers)
            elif elapsed > RELOAD_TIMEOUT_S:
                raise AssertionError(
                    f"ITEMS_RELOAD_FAIL not observed in {RELOAD_TIMEOUT_S}s; new_lines={lines[-6:]}")
        elif self.state == "wait_event_after_fail":
            cur = sum(len(d.u.events) for d in drivers)
            if cur > self.fail_ev_base:
                assert self._rx_all_advanced(drivers), "snapshots stalled while waiting event after fail"
                self._mark()
                self._write(self.orig)
                self._enter("wait_reload_3b", now, drivers)
            elif elapsed > EVENT_AFTER_FAIL_TIMEOUT_S:
                raise AssertionError(
                    f"no item event within {EVENT_AFTER_FAIL_TIMEOUT_S}s after ITEMS_RELOAD_FAIL "
                    f"(old config must stay effective); diag={_diag(drivers)}")
        elif self.state == "wait_reload_3b":
            reload_ok = any(_RELOAD_3_RE.search(ln) for ln in lines)
            room_ok = any(_room_update_re(self.room_key, 3).search(ln) for ln in lines)
            if reload_ok and room_ok:
                assert self._rx_all_advanced(drivers), "snapshots stalled during final restore wait"
                self.recover_ms = elapsed * 1000.0
                self.state = "done"
            elif elapsed > RELOAD_TIMEOUT_S:
                raise AssertionError(
                    f"final ITEMS_RELOAD 3.0 not observed in {RELOAD_TIMEOUT_S}s; new_lines={lines[-6:]}")
        else:
            raise AssertionError(f"unknown hot reload state: {self.state}")


def validate_events(evs):
    """校验事件序列：seq 从 1 起 prev%65535+1 连续、分类型字段合法；返回 (计数, last_seq)。"""
    assert len(evs) > 0, "no KCP events received"
    prev_seq = 0
    counts = {"item_get": 0, "item_use": 0, "hit": 0}
    for i, (et, eseq, etick, eslot, a, b, c) in enumerate(evs):
        if i == 0:
            assert eseq == 1, ("first event seq must be 1", eseq, et)
        else:
            assert eseq == (prev_seq % 65535 + 1), ("event seq gap/dup", i, prev_seq, eseq)
        prev_seq = eseq
        assert et in (EV_GET, EV_USE, EV_HIT), ("event type", et, eseq)
        assert 0 <= eslot <= 3, ("event slot", eslot, et, eseq)
        assert etick > 0, ("event tick", etick, et, eseq)
        if et == EV_GET:
            assert 1 <= a <= 16, ("item_get box", a, eseq)
            assert 1 <= b <= 3, ("item_get item", b, eseq)
            assert c == 0, ("item_get c", c, eseq)
            counts["item_get"] += 1
        elif et == EV_USE:
            assert 1 <= a <= 3, ("item_use item", a, eseq)
            if a == 1:
                assert b == 0, ("item_use boost entity must be 0", b, eseq)
                assert c == 0, ("item_use boost c must be 0", c, eseq)
            elif a == 2:
                assert 1 <= b <= 255, ("item_use entity", b, eseq)
                # 导弹 item_use 的 c = 锁定目标 slot + 1（0=无目标），供客户端红边预警
                assert 0 <= c <= 4, ("item_use missile target", c, eseq)
            else:
                assert 1 <= b <= 255, ("item_use entity", b, eseq)
                assert c == 0, ("item_use banana c must be 0", c, eseq)
            counts["item_use"] += 1
        else:
            assert a in (2, 3), ("hit source", a, eseq)
            assert b != eslot, ("hit self", b, eslot, eseq)
            assert c >= 1, ("hit entity", c, eseq)
            counts["hit"] += 1
    return counts, prev_seq


def count_room_events(lines):
    c = {"item_get": 0, "item_use": 0, "hit": 0}
    for ln in lines:
        if "ROOM_EVENT item_get " in ln:
            c["item_get"] += 1
        elif "ROOM_EVENT item_use " in ln:
            c["item_use"] += 1
        elif "ROOM_EVENT hit " in ln:
            c["hit"] += 1
    return c


def resolve_items_path():
    p = ITEMS_LUA_PATH
    if os.path.isabs(p) or os.path.exists(p):
        return p
    here = os.path.dirname(os.path.abspath(__file__))
    alt = os.path.normpath(os.path.join(here, "..", "..", p))
    if os.path.exists(alt):
        return alt
    raise FileNotFoundError(f"items.lua not found: {p}")


def test_full(items_path, orig, log):
    tr = load_track()
    key = f"s3_dod_{int(time.time() * 1000)}"
    drivers = [Driver(f"s3_{i}") for i in range(1, 5)]
    try:
        start_race_session(drivers, key)
        for d in drivers:
            d.auto = Autopilot(tr, lane=(-1.5 if d.slot % 2 == 0 else 1.5))
        hr = HotReload(items_path, orig)
        hr.log = log
        hr.room_key = key

        obs = {
            "last_tick": None,
            "prev_items": {},
            "item_cleared": False,
            "flags_0x30": False,
            "missiles": False,
            "bananas": False,
            "bad_karts": 0,
        }

        def on_tick(ds, now):
            hr.on_tick(ds, now)
            if hr.done and not hr.gap_stopped:
                hr.gap_stopped = True
                for d in ds:
                    if d.u is not None:
                        d.u.gap_tracking = False
            d0 = ds[0]
            last = d0.u.last if d0.u is not None else None
            if last is None:
                return
            if obs["last_tick"] == last["tick"]:
                return
            obs["last_tick"] = last["tick"]
            ks = last["karts"]
            if len(ks) != 4 or sorted(k["id"] for k in ks) != [0, 1, 2, 3]:
                obs["bad_karts"] += 1
                return
            assert sorted(k["rank"] for k in ks) == [1, 2, 3, 4], ks
            for k in ks:
                kk = k["id"]
                prev = obs["prev_items"].get(kk)
                if prev is not None and prev != 0 and k["item"] == 0:
                    obs["item_cleared"] = True
                obs["prev_items"][kk] = k["item"]
                if (k["flags"] & (TC_FLAG_SPIN | TC_FLAG_SLOW | TC_FLAG_STUN)) != 0:
                    obs["flags_0x30"] = True
            if last["missiles"]:
                obs["missiles"] = True
            if last["bananas"]:
                obs["bananas"] = True
            hr.box.feed(last["box_mask"], last["tick"])

        drive_race(drivers, 250.0,
                   lambda ds: all(d.events.get("race_end") for d in ds) and hr.done,
                   on_tick=on_tick)
        t_end = time.time()
        assert hr.done, f"hot reload scenario incomplete: state={hr.state}"
        time.sleep(0.25)
        for d in drivers:
            drain_into(d)

        # 1) 全体 2 圈完赛 / 圈 / finish / race_end 断言
        pids = {d.pid for d in drivers}
        re_by = {}
        for d in drivers:
            res = d.events.get("race_end", [])
            assert len(res) == 1, (d.name, len(res), res)
            re = res[0]
            assert re.get("reason") == "all_finished", (d.name, re)
            assert re.get("coast_s") == 5, (d.name, re)
            assert isinstance(re.get("race_time_ms"), int) and re["race_time_ms"] > 0, re
            results = re.get("results")
            assert isinstance(results, list) and len(results) == 4, (d.name, results)
            assert [r["rank"] for r in results] == [1, 2, 3, 4], results
            assert {r["id"] for r in results} == pids, results
            for r in results:
                assert r.get("finished") is True and r["laps"] == TOTAL_LAPS, r
                assert isinstance(r.get("time_ms"), int) and r["time_ms"] > 0, r
            times = [r["time_ms"] for r in results]
            assert times == sorted(times), times
            assert re["race_time_ms"] == max(times), re
            re_by[d.name] = re
        base_results = re_by[drivers[0].name]["results"]
        for d in drivers[1:]:
            assert re_by[d.name]["results"] == base_results, (d.name, re_by[d.name]["results"])
        res_by_id = {r["id"]: r for r in base_results}

        for d in drivers:
            laps = d.events.get("lap", [])
            assert len(laps) == 4 * TOTAL_LAPS, (d.name, len(laps), laps)
            by_pid = {}
            for ev in laps:
                assert ev.get("id") in pids, ev
                by_pid.setdefault(ev["id"], []).append(ev)
            assert set(by_pid) == pids, (d.name, sorted(by_pid))
            for pid, evs in by_pid.items():
                assert [e.get("laps_done") for e in evs] == list(range(1, TOTAL_LAPS + 1)), \
                    (d.name, pid, evs)
                assert all(isinstance(e.get("lap_ms"), int) and e["lap_ms"] > 0 for e in evs), evs
        a = drivers[0]
        fins = a.events.get("finish", [])
        assert len(fins) == 4, (len(fins), fins)
        assert {e["id"] for e in fins} == pids, fins
        assert sorted(e["rank"] for e in fins) == [1, 2, 3, 4], fins
        for e in fins:
            r = res_by_id[e["id"]]
            assert e["rank"] == r["rank"] and e["time_ms"] == r["time_ms"], (e, r)

        # 2) KCP 事件：4 客户端序列完全一致、seq 连续、字段合法、per-type > 0
        base_events = list(drivers[0].u.events)
        for d in drivers:
            assert d.u.events == base_events, \
                (d.name, "event sequence mismatch", len(d.u.events), len(base_events))
            assert d.u.bad == 0, (d.name, "bad packets", d.u.bad)
            assert d.u.tick_nonmono == 0, (d.name, "snapshot tick not monotonic", d.u.tick_nonmono)
            assert d.u.kcp_bad == 0, (d.name, "bad kcp packets", d.u.kcp_bad)
            assert d.u.rcv_nxt == len(d.u.events), (d.name, d.u.rcv_nxt, len(d.u.events))
        ev_counts, last_seq = validate_events(base_events)
        assert ev_counts["item_get"] > 0 and ev_counts["item_use"] > 0 and ev_counts["hit"] > 0, \
            ev_counts

        # 3) 与 SERVER_LOG 新增窗口内 ROOM_EVENT item_get/item_use/hit 行数一致
        log.poll()
        log_counts = count_room_events(log.lines)
        assert log_counts == ev_counts, (log_counts, ev_counts, log.lines[-8:])
        assert sum(ev_counts.values()) == len(base_events), (ev_counts, len(base_events))

        # 4) 快照观测与热重载断言
        assert obs["bad_karts"] == 0, ("snapshot kart count/ids invalid", obs["bad_karts"])
        assert obs["item_cleared"], "never observed kart item nonzero -> 0 in snapshots"
        assert obs["missiles"], "never observed non-empty missiles in snapshots"
        assert obs["bananas"], "never observed non-empty bananas in snapshots"
        assert obs["flags_0x30"], "never observed any kart flags & 0x30 != 0 in snapshots"
        assert hr.box_respawn_observed_s is not None and \
            hr.box_respawn_observed_s <= BOX_RESPAWN_MAX_S, hr.box_respawn_observed_s
        for d in drivers:
            assert d.u.max_snap_gap <= SNAP_CONTINUITY_MAX_GAP_S, \
                (d.name, "snapshot gap during hot reload", d.u.max_snap_gap)

        # 冻结事件收集，后续 Results→Ready→再开一局不应污染整局事件序列
        for d in drivers:
            d.u.collect_events = False

        # 4.5) 最后完赛者提前发送 finish_action continue：服务端立即广播 results_show，
        # 全员应各收恰好 1 条且远早于 coast 展示期结束（提前同时出成绩面板）
        last_row = max(base_results, key=lambda r: r["rank"])
        last_d = next(d for d in drivers if d.pid == last_row["id"])
        t_continue = time.time()
        last_d.c.send({"type": "finish_action", "action": "continue"})
        results_show_at = {}

        # 5) Results 约 5s 后回 Ready（含 coast_s 滑行展示期）
        coast_s = re_by[drivers[0].name]["coast_s"]
        results_ws = {}
        ready_ws = {}
        dt_ready = None
        deadline = time.time() + 8.0 + coast_s
        while time.time() < deadline:
            pump_keepalive(drivers)
            for d in drivers:
                if d.events.get("results_show") and d.name not in results_show_at:
                    results_show_at[d.name] = time.time() - t_continue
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
        assert len(results_show_at) == len(drivers), (sorted(results_show_at), _diag(drivers))
        for d in drivers:
            rshows = d.events.get("results_show", [])
            assert len(rshows) == 1, (d.name, len(rshows), rshows)
            assert results_show_at[d.name] <= 1.5, \
                (d.name, "results_show after continue too slow", round(results_show_at[d.name], 3))
            assert results_show_at[d.name] < coast_s - 1.0, \
                (d.name, "results_show not early vs coast end", round(results_show_at[d.name], 3), coast_s)
        assert 4.0 + coast_s <= dt_ready <= 7.5 + coast_s, \
            f"Results duration unexpected: {dt_ready:.2f}s (coast_s={coast_s})"
        assert len(results_ws) == len(drivers), (sorted(results_ws), _diag(drivers))
        for d in drivers:
            for m in (results_ws[d.name], ready_ws[d.name]):
                assert {x["id"] for x in m.get("members", [])} == pids, (d.name, m)
            assert all("ready" in x and not x.get("ready") for x in ready_ws[d.name]["members"]), \
                (d.name, ready_ws[d.name])

        # 6) 再 ready 可收到新 race_start（slot 0..3 重排）
        for d in drivers:
            d.c.ready(True)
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
                if d.u is not None:
                    d.u.pump()
                    if d.u.last is None and time.time() >= d.next_hello:
                        d.u.hello()
                        d.next_hello = time.time() + 0.3
                    d.u.input(0.0, 0.0, 0.0, 0)
            time.sleep(0.01)
        assert len(new_slots) == len(drivers), f"no race_start after re-ready; got={new_slots}"
        new_slots_list = [new_slots[d.name] for d in drivers]
        assert sorted(new_slots_list) == [0, 1, 2, 3], new_slots_list

        total_snaps = sum(d.u.rx for d in drivers)
        return {
            "events": len(base_events),
            "item_get": ev_counts["item_get"],
            "item_use": ev_counts["item_use"],
            "hit": ev_counts["hit"],
            "last_seq": last_seq,
            "box_respawn_ms": round(hr.box_respawn_observed_s * 1000.0, 1),
            "reload_ms": round(hr.reload_ms, 1),
            "snapshots": total_snaps,
            "kcp_clients": len(drivers),
            "results_to_ready_s": round(dt_ready, 2),
            "results_show_early_s": round(max(results_show_at.values()), 3),
            "next_slots": new_slots_list,
        }
    finally:
        for d in drivers:
            if d.u is not None:
                d.u.close()
            if d.c is not None:
                d.c.close()


def run():
    log = LogTail(SERVER_LOG)
    items_path = resolve_items_path()
    orig = read_items_file(items_path)
    try:
        result = test_full(items_path, orig, log)
    finally:
        restore_items_file(items_path, orig)
    print("DOD_S3_OK", result)


def main():
    if not SERVER_LOG:
        print("DOD_S3_NEED_SERVER_LOG")
        sys.exit(2)
    try:
        run()
    except SystemExit:
        raise
    except Exception as e:
        traceback.print_exc()
        print("DOD_S3_FAIL", f"{type(e).__name__}: {e}")
        sys.exit(1)


if __name__ == "__main__":
    main()
