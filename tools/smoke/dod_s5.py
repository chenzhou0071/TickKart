"""S5 快照回放端到端验收脚本（跑在 WSL 内，连本机 skynet 服务端）。

流程：
  1. 两个 autopilot 客户端进同一房间跑完 2 圈（服务端 all_ready 要求房内至少 2 人；
     约 2–3 分钟），局结束服务端自动落盘回放，race_end 消息带 replay_id（形如 r<epoch>_<seq>）；
  2. 另起探针客户端（只 login，不进房、不发 ready）发 replay_list，校验列表条目字段
     与本局一致（id/time/room/track/players/duration_ms/size/frames/events）；
  3. 探针发 replay_download，按 32768B 分块收 replay_chunk：校验 seq 从 0 连续、
     eof 仅末块为真、base64 可解、块长正确，重组为完整 .tkr 字节并确认无多发块；
  4. 按 shared/replay_format.md 逐字节校验：固定头（38B）、变长头（track_id/room_key/
     roster）、帧区（payload 精确长度公式 / tick 连续 / 首末帧）、FNV-1a 64 赛道 hash、
     事件区（12B 事件）、Footer（16B），并与 replay_list 条目交叉核对；
  5. 未知 id 下载应返回 error REPLAY_NOT_FOUND；
  6. 可选：若设置了 SERVER_LOG 且文件存在，校验本局新增日志含 ROOM_REPLAY_SAVED id=<rid>。

环境变量（沿用 dod_s2/dod_s3，默认回环）：
  TCP_HOST=127.0.0.1  TCP_PORT=9001  UDP_HOST=127.0.0.1  UDP_PORT=9002
  TRACK_PATH=shared/tracks/track01.json
  SERVER_LOG（可选，仅用于日志核对；缺失/不存在不报错，只跳过该检查）

用法：
  SERVER_LOG=<服务端日志> python3 tools/smoke/dod_s5.py
成功：stdout 最后一行 DOD_S5_OK id=<id> size=<n> frames=<n> events=<n>，退出码 0；
失败：打印 traceback 与 DOD_S5_FAIL <Type>: <msg>，退出码 1。
"""
import base64
import json
import math
import os
import re
import struct
import sys
import time
import traceback

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import dod_s3

SERVER_LOG = os.environ.get("SERVER_LOG", "")

CHUNK_SIZE = 32768
TRACK_MAGIC = 0x31544B54
# 固定头 38B（shared/replay_format.md §2.1）：
# magic(4s) version(H) header_size(H) tick_hz(B) n_karts(B) total_laps(B) reserved(B)
# start_tick(I) track_hash(Q) seed(Q) timeout_s(H) track_id_len(H) room_key_len(H)
HEADER_STRUCT = struct.Struct("<4sHHBBBBIQQHHH")
assert HEADER_STRUCT.size == 38
# Footer 16B：frame_count(I) event_count(I) end_tick(I) magic(4s)
FOOTER_STRUCT = struct.Struct("<III4s")
assert FOOTER_STRUCT.size == 16

KART_WIRE_SIZE = 31
MISSILE_WIRE_SIZE = 14
BANANA_WIRE_SIZE = 10
REPLAY_ID_RE = re.compile(r"r\d+_\d+")


def fnv1a64(data):
    h = 0xCBF29CE484222325
    for b in data:
        h ^= b
        h = (h * 0x100000001B3) & 0xFFFFFFFFFFFFFFFF
    return h


def build_track_blob():
    """按与 dod_s3.load_track 相同的候选路径读 track01.json，生成 TKT1 赛道 blob（与 TrackData.BuildBlob 一致）。"""
    here = os.path.dirname(os.path.abspath(__file__))
    cands = [dod_s3.TRACK_PATH, os.path.normpath(os.path.join(here, "..", "..", dod_s3.TRACK_PATH))]
    path = next((p for p in cands if os.path.exists(p)), None)
    if path is None:
        raise FileNotFoundError(f"track not found: {cands}")
    with open(path, "r", encoding="utf-8") as f:
        raw = json.load(f)
    pts = raw["points"]
    head = struct.pack(
        "<IHHIIff",
        TRACK_MAGIC, 1, 0, len(pts),
        int(raw.get("checkpoint_count", 8)),
        float(raw["length"]), float(raw["road_width"]),
    )
    body = b"".join(struct.pack("<fff", float(p["x"]), float(p["z"]), float(p["s"])) for p in pts)
    blob = head + body
    assert len(blob) == 24 + 12 * len(pts), len(blob)
    return blob


def verify_replay(full, rid, room_key, player_names, list_item):
    """按 shared/replay_format.md 逐字节校验完整 .tkr 并与 replay_list 条目交叉核对。返回元信息 dict。"""
    size = len(full)
    assert size >= 54, f"replay too short: {size}"
    (magic, version, header_size, tick_hz, n_karts, total_laps, reserved,
     start_tick, track_hash, seed, timeout_s, track_id_len, room_key_len) = HEADER_STRUCT.unpack_from(full, 0)
    assert magic == b"TKR1", f"bad magic: {magic!r}"
    assert version == 1, f"bad version: {version}"
    assert 38 <= header_size <= size - 16, f"bad header_size: {header_size} size={size}"
    assert tick_hz == 30, f"bad tick_hz: {tick_hz}"
    assert n_karts == len(player_names), f"bad n_karts: {n_karts} want {len(player_names)}"
    assert total_laps == dod_s3.TOTAL_LAPS, f"bad total_laps: {total_laps}"
    assert reserved == 0, f"bad reserved: {reserved}"
    assert start_tick > 0, f"bad start_tick: {start_tick}"
    assert timeout_s == 240, f"bad timeout_s: {timeout_s}"
    assert track_id_len >= 1, f"bad track_id_len: {track_id_len}"
    assert room_key_len >= 1, f"bad room_key_len: {room_key_len}"

    # 变长头：track_id → room_key → roster（n_karts 条），结束偏移必须恰等于 header_size
    off = 38
    track_id = full[off:off + track_id_len].decode("utf-8")
    off += track_id_len
    rk = full[off:off + room_key_len].decode("utf-8")
    off += room_key_len
    assert track_id == "track01", f"bad track_id: {track_id!r}"
    assert rk == room_key, f"bad room_key: {rk!r} want {room_key!r}"

    names = []
    for i in range(n_karts):
        assert off + 1 <= header_size, f"roster[{i}] overflow"
        animal_len = full[off]
        off += 1
        assert 1 <= animal_len <= 32, f"bad animal_len: {animal_len}"
        animal = full[off:off + animal_len].decode("utf-8")
        off += animal_len
        assert animal != "", f"empty animal at roster[{i}]"
        assert off + 2 <= header_size, f"roster[{i}] overflow"
        (name_len,) = struct.unpack_from("<H", full, off)
        off += 2
        assert 0 <= name_len <= 64, f"bad name_len: {name_len}"
        name = full[off:off + name_len].decode("utf-8")
        off += name_len
        names.append(name)
    assert off == header_size, f"roster end {off} != header_size {header_size}"
    assert len(names) == len(player_names) and sorted(names) == sorted(player_names), (
        f"bad roster names: {names!r} want {player_names!r}")

    # FNV-1a 64 黄金向量 + 赛道 blob hash
    assert fnv1a64(b"") == 0xCBF29CE484222325, "fnv1a64 empty vector mismatch"
    assert fnv1a64(b"123456789") == 0x06D5573923C6CDFC, "fnv1a64 123456789 vector mismatch"
    blob = build_track_blob()
    assert track_hash == fnv1a64(blob), f"track_hash {track_hash:016x} != {fnv1a64(blob):016x}"

    # Footer 16B
    frame_count, event_count, end_tick, fmagic = FOOTER_STRUCT.unpack_from(full, size - 16)
    assert fmagic == b"TKRE", f"bad footer magic: {fmagic!r}"
    assert frame_count >= 1, f"bad frame_count: {frame_count}"
    assert end_tick >= start_tick, f"end_tick {end_tick} < start_tick {start_tick}"
    region_end = size - 16 - event_count * 12
    assert region_end >= header_size, f"region_end {region_end} < header_size {header_size}"

    # 帧区：u16 payload_len + v4 快照 payload；payload 精确长 need = 9 + 31n + 14nm + 10nb
    pos = header_size
    first_tick = None
    last_tick = None
    for i in range(frame_count):
        assert pos + 2 <= region_end, f"frame {i} length truncated"
        (plen,) = struct.unpack_from("<H", full, pos)
        pos += 2
        assert pos + plen <= region_end, f"frame {i} payload overflow"
        payload = full[pos:pos + plen]
        assert plen >= 5, f"frame {i} plen too small: {plen}"
        (tick,) = struct.unpack_from("<I", payload, 0)
        n = payload[4]
        nm_off = 5 + KART_WIRE_SIZE * n + 2
        assert nm_off + 1 <= plen, f"frame {i} n_missiles offset overflow"
        nm = payload[nm_off]
        nb_off = nm_off + 1 + MISSILE_WIRE_SIZE * nm
        assert nb_off + 1 <= plen, f"frame {i} n_bananas offset overflow"
        nb = payload[nb_off]
        assert n == n_karts, f"frame {i} n={n} != n_karts={n_karts}"
        assert nm <= 8, f"frame {i} n_missiles={nm}"
        assert nb <= 8, f"frame {i} n_bananas={nb}"
        assert plen == 9 + 31 * n + 14 * nm + 10 * nb, f"frame {i} plen={plen} n={n} nm={nm} nb={nb}"
        assert tick == start_tick + i, f"frame {i} tick={tick} != start_tick+i={start_tick + i}"
        if i == 0:
            first_tick = tick
        last_tick = tick
        pos += plen
    assert pos == region_end, f"frames end {pos} != region_end {region_end}"
    assert frame_count == end_tick - start_tick + 1, (
        f"frame_count {frame_count} != end_tick-start_tick+1 {end_tick - start_tick + 1}")
    assert first_tick == start_tick, f"first_tick {first_tick} != start_tick {start_tick}"
    assert last_tick == end_tick, f"last_tick {last_tick} != end_tick {end_tick}"

    # 事件区：event_count × 12B（type,a,b,c,seq,tick,slot,pad）
    pos = region_end
    for j in range(event_count):
        assert pos + 12 <= size - 16, f"event {j} overflow"
        et, a, b, c, eseq, etick, eslot, pad = dod_s3.EVENT_STRUCT.unpack_from(full, pos)
        assert et in (dod_s3.EV_GET, dod_s3.EV_USE, dod_s3.EV_HIT), f"event {j} bad type: {et}"
        assert pad == 0, f"event {j} pad={pad}"
        assert start_tick <= etick <= end_tick, f"event {j} tick={etick} out of [{start_tick},{end_tick}]"
        assert eseq >= 1, f"event {j} seq={eseq}"
        assert eslot < n_karts, f"event {j} slot={eslot} >= n_karts={n_karts}"
        pos += 12
    assert pos == size - 16, f"events end {pos} != size-16 {size - 16}"

    # 与 replay_list 条目交叉核对
    assert list_item["id"] == rid, (list_item.get("id"), rid)
    assert list_item["size"] == size, (list_item.get("size"), size)
    assert list_item["frames"] == frame_count, (list_item.get("frames"), frame_count)
    assert list_item["events"] == event_count, (list_item.get("events"), event_count)
    want_ms = math.floor((end_tick - start_tick + 1) * 1000 / 30 + 0.5)
    assert list_item["duration_ms"] == want_ms, (list_item.get("duration_ms"), want_ms)
    assert list_item["track"] == track_id, (list_item.get("track"), track_id)
    assert list_item["room"] == rk, (list_item.get("room"), rk)
    assert list_item["players"] == names, (list_item.get("players"), names)

    return {
        "size": size,
        "frames": frame_count,
        "events": event_count,
        "start_tick": start_tick,
        "end_tick": end_tick,
        "track_hash": track_hash,
    }


def run():
    # 1. 日志窗口（可选）：必须在任何比赛动作之前建立，才能覆盖本局新增日志
    log = dod_s3.LogTail(SERVER_LOG) if SERVER_LOG and os.path.exists(SERVER_LOG) else None

    # 2. 两个 autopilot 同房打完一局（服务端 all_ready 要求房内至少 2 人）
    stamp = str(int(time.time()))
    key = "s5_" + stamp
    drivers = [dod_s3.Driver("s5_" + str(os.getpid()) + "_" + stamp + "_" + str(i)) for i in range(2)]
    player_names = [x.name for x in drivers]
    for x in drivers:
        x.delay = 0.0
    try:
        dod_s3.start_race_session(drivers, key)
        track = dod_s3.load_track()
        for x in drivers:
            # 与 dod_s3 相同的分道规则，避免两车抢中线互撞
            x.auto = dod_s3.Autopilot(track, lane=(-1.5 if x.slot % 2 == 0 else 1.5))
        dod_s3.drive_race(
            drivers,
            timeout_s=240.0,
            stop_fn=lambda ds: all(len(x.events.get("race_end", [])) > 0 for x in ds),
            on_tick=lambda ds, now: None,
        )
    finally:
        for x in drivers:
            if x.u is not None:
                x.u.close()
            if x.c is not None:
                x.c.close()

    # 3. race_end.replay_id
    re_msg = next(x.events["race_end"][0] for x in drivers if x.events.get("race_end"))
    rid = re_msg.get("replay_id")
    assert isinstance(rid, str) and REPLAY_ID_RE.fullmatch(rid), (
        f"bad replay_id: reason={re_msg.get('reason')} "
        f"race_time_ms={re_msg.get('race_time_ms')} replay_id={rid!r}")

    # 4. 探针客户端取 replay_list（只 login，不进房、不发 ready）
    probe = dod_s3.Client("s5_probe")
    try:
        probe.login()
        probe.send({"type": "replay_list"})
        rl = probe.wait("replay_list", timeout=10.0)
        items = rl.get("items")
        assert isinstance(items, list), f"replay_list.items is not list: {rl!r}"
        list_item = next((it for it in items if isinstance(it, dict) and it.get("id") == rid), None)
        assert list_item is not None, (
            f"replay {rid} not found in replay_list: "
            f"ids={[it.get('id') for it in items if isinstance(it, dict)]}")
        assert list_item["id"] == rid, list_item
        assert isinstance(list_item["time"], int) and list_item["time"] > 0, list_item
        assert list_item["room"] == key, (list_item.get("room"), key)
        assert list_item["track"] == "track01", list_item.get("track")
        assert isinstance(list_item["players"], list) and all(isinstance(p, str) for p in list_item["players"]), list_item
        players = list_item["players"]
        assert len(players) == len(player_names), (players, player_names)
        for nm in player_names:
            assert nm in players, (nm, players)
        assert isinstance(list_item["duration_ms"], int) and list_item["duration_ms"] > 0, list_item
        assert isinstance(list_item["size"], int) and list_item["size"] >= 54, list_item
        assert isinstance(list_item["frames"], int) and list_item["frames"] >= 1, list_item
        assert isinstance(list_item["events"], int) and list_item["events"] >= 0, list_item

        # 5. 分块下载并重组
        probe.send({"type": "replay_download", "id": rid})
        deadline = time.time() + 120.0
        chunks = {}
        total = None
        size = None
        seq_expected = 0
        while total is None or seq_expected < total:
            m = probe.wait(
                "replay_chunk",
                timeout=max(0.1, deadline - time.time()),
                pred=lambda x: x.get("id") == rid,
            )
            if total is None:
                assert isinstance(m.get("size"), int), m
                assert isinstance(m.get("total"), int), m
                size = m["size"]
                total = m["total"]
                assert size == list_item["size"], (size, list_item["size"])
                assert total == math.ceil(size / CHUNK_SIZE), (total, size)
                assert total >= 1, total
            assert m["seq"] == seq_expected, f"chunk seq {m.get('seq')} != expected {seq_expected}"
            assert m["total"] == total, (m.get("total"), total)
            assert m["size"] == size, (m.get("size"), size)
            assert m["eof"] == (m["seq"] == total - 1), (m.get("seq"), m.get("eof"), total)
            assert isinstance(m.get("data"), str), m.get("data")
            raw = base64.b64decode(m["data"], validate=True)
            if m["seq"] != total - 1:
                assert len(raw) == CHUNK_SIZE, (m["seq"], len(raw))
            else:
                assert len(raw) == size - (total - 1) * CHUNK_SIZE, (len(raw), size, total)
                assert 1 <= len(raw) <= CHUNK_SIZE, len(raw)
            chunks[m["seq"]] = raw
            seq_expected += 1
        assert seq_expected == total, (seq_expected, total)
        full = b"".join(chunks[i] for i in range(total))
        assert len(full) == size, (len(full), size)
        probe.pump()
        extra = [x for x in probe.msgs if x.get("type") == "replay_chunk" and x.get("id") == rid]
        assert not extra, f"extra replay_chunk after last: {len(extra)}"

        # 6. 字节校验
        info = verify_replay(full, rid, key, player_names, list_item)

        # 7. 未知 id 错误码
        probe.send({"type": "replay_download", "id": "nope"})
        err = probe.wait("error", timeout=10.0)
        assert err.get("code") == "REPLAY_NOT_FOUND", err
        assert err.get("id") == "nope", err
    finally:
        probe.close()

    # 8. 可选日志核对
    if log is not None:
        lines = log.poll()
        mark = f"ROOM_REPLAY_SAVED id={rid}"
        assert any(mark in ln for ln in lines), (
            f"server log missing {mark!r}; "
            f"save_fail={any('ROOM_REPLAY_SAVE_FAIL' in ln for ln in lines)} "
            f"tail={lines[-10:]}")

    # 9. 输出
    print("DOD_S5_OK", f"id={rid} size={info['size']} frames={info['frames']} events={info['events']}")
    return {
        "id": rid,
        "size": info["size"],
        "frames": info["frames"],
        "events": info["events"],
        "start_tick": info["start_tick"],
        "end_tick": info["end_tick"],
        "track_hash": info["track_hash"],
    }


def main():
    try:
        run()
    except SystemExit:
        raise
    except Exception as e:
        traceback.print_exc()
        print("DOD_S5_FAIL", f"{type(e).__name__}: {e}")
        sys.exit(1)


if __name__ == "__main__":
    main()
