#!/usr/bin/env python3
"""校验 shared/tracks/track01.json 符合 S3 schema v2、弧长/闭合规则与道具箱点位约束。"""
import json, math, os, sys

DEFAULT = os.path.join(os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__)))),
                       "shared", "tracks", "track01.json")

MAX_ITEM_BOXES = 16
MIN_BOX_SPACING = 1.5
MIN_BOX_SPAWN_DIST = 3.0
EDGE_MARGIN = 1.0
EPS = 1e-6


def _is_finite_num(v):
    return isinstance(v, (int, float)) and not isinstance(v, bool) and math.isfinite(v)


def _seg_dist(px, pz, ax, az, bx, bz):
    dx, dz = bx - ax, bz - az
    l2 = dx * dx + dz * dz
    t = 0.0 if l2 <= 1e-12 else ((px - ax) * dx + (pz - az) * dz) / l2
    if t < 0.0:
        t = 0.0
    elif t > 1.0:
        t = 1.0
    cx, cz = ax + dx * t, az + dz * t
    return math.hypot(px - cx, pz - cz)


def _polyline_dist(px, pz, pts):
    n = len(pts)
    best = float("inf")
    for i in range(n):
        a, b = pts[i], pts[(i + 1) % n]
        d = _seg_dist(px, pz, a["x"], a["z"], b["x"], b["z"])
        if d < best:
            best = d
    return best


def check(path):
    with open(path, "r", encoding="utf-8") as f:
        doc = json.load(f)
    assert doc.get("version") == 2, "version must be 2"
    assert doc.get("id") == "track01", "id"
    assert doc.get("name"), "name"
    assert doc.get("checkpoint_count") == 8, "checkpoint_count"
    length, road_width = float(doc["length"]), float(doc["road_width"])
    assert length > 0 and road_width > 0, "length/road_width"
    pts = doc["points"]
    n = len(pts)
    assert n >= 16 and n == round(length / 0.5), f"points count {n}"
    assert abs(pts[0]["s"]) < 1e-9, "s[0] == 0"
    for i in range(1, n):
        assert pts[i]["s"] > pts[i - 1]["s"], f"s not increasing at {i}"
    for i in range(n):
        a, b = pts[i], pts[(i + 1) % n]
        ds = (length - a["s"]) if i == n - 1 else (b["s"] - a["s"])
        dist = math.hypot(b["x"] - a["x"], b["z"] - a["z"])
        assert abs(dist - ds) < 0.002 and 0.45 <= dist <= 0.55, f"seg {i}: dist={dist} ds={ds}"
    last, first = pts[-1], pts[0]
    closure = last["s"] + math.hypot(first["x"] - last["x"], first["z"] - last["z"]) - length
    assert abs(closure) < 0.1, f"closure error {closure}"
    cps = doc["checkpoints"]
    assert len(cps) == 8, "checkpoints must be 8"
    for k in range(8):
        assert cps[k]["id"] == k + 1
        assert abs(cps[k]["s"] - length * (k + 1) / 8.0) < 0.05
    assert abs(cps[-1]["s"] - length) < 0.05
    spawns = doc["spawns"]
    assert len(spawns) == 4
    for sp in spawns:
        assert sp["s"] > 0
        for key in ("x", "z", "yaw"):
            assert isinstance(sp[key], (int, float))
    assert len({round(sp["s"], 6) for sp in spawns}) == 1, "spawns must be in one row"
    for i in range(4):
        for j in range(i + 1, 4):
            d = math.hypot(spawns[i]["x"] - spawns[j]["x"], spawns[i]["z"] - spawns[j]["z"])
            assert d > 2.4, f"spawns {i},{j} overlap: d={d:.3f}"
    # 4 个发车格单排等距：按到 spawns[0] 的距离排序后相邻间距 = road_width/4（与赛道朝向无关）
    order = sorted(spawns, key=lambda sp: (sp["x"] - spawns[0]["x"]) ** 2 + (sp["z"] - spawns[0]["z"]) ** 2)
    for i in range(3):
        d = math.hypot(order[i + 1]["x"] - order[i]["x"], order[i + 1]["z"] - order[i]["z"])
        assert abs(d - road_width / 4) < 1e-3, f"spawns not evenly spaced: {d}"

    # S3 schema v2：item_boxes 1..16 项，id 连续 1..N，有限数，0 <= s < length
    boxes = doc.get("item_boxes")
    assert isinstance(boxes, list), "item_boxes must be array"
    nb = len(boxes)
    assert 1 <= nb <= MAX_ITEM_BOXES, f"item_boxes count {nb} out of [1,{MAX_ITEM_BOXES}]"
    seen_ids = set()
    for k, b in enumerate(boxes):
        assert isinstance(b, dict), f"item_box {k} must be object"
        bid = b.get("id")
        assert isinstance(bid, (int, float)) and not isinstance(bid, bool), f"item_box {k} id must be number"
        assert math.isfinite(bid) and bid == math.floor(bid), f"item_box {k} id must be integer"
        bid = int(bid)
        assert 1 <= bid <= nb, f"item_box {k} id {bid} out of range 1..{nb}"
        assert bid not in seen_ids, f"duplicate item_box id {bid}"
        seen_ids.add(bid)
        for key in ("x", "z", "s"):
            assert _is_finite_num(b.get(key)), f"item_box {k} {key} must be finite number"
        assert 0.0 <= b["s"] < length, f"item_box {bid} s={b['s']} out of [0,{length})"
    assert seen_ids == set(range(1, nb + 1)), "item_box ids must be 1..N contiguous"
    lat_limit = road_width / 2.0 - EDGE_MARGIN
    for b in boxes:
        d = _polyline_dist(b["x"], b["z"], pts)
        assert d <= lat_limit + EPS, f"item_box {b['id']} lateral dist {d:.3f} > {lat_limit:.3f}"
    for i in range(nb):
        for j in range(i + 1, nb):
            d = math.hypot(boxes[i]["x"] - boxes[j]["x"], boxes[i]["z"] - boxes[j]["z"])
            assert d >= MIN_BOX_SPACING - EPS, f"item_boxes {boxes[i]['id']},{boxes[j]['id']} too close: {d:.3f}"
    for b in boxes:
        for sp in spawns:
            d = math.hypot(b["x"] - sp["x"], b["z"] - sp["z"])
            assert d > MIN_BOX_SPAWN_DIST + EPS, f"item_box {b['id']} too close to spawn: {d:.3f}"

    assert isinstance(doc.get("visual"), dict), "visual"
    print(f"TRACK_OK points={n} length={length:.3f} closure={closure:.5f} item_boxes={nb}")


if __name__ == "__main__":
    check(sys.argv[1] if len(sys.argv) > 1 else DEFAULT)
