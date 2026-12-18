#!/usr/bin/env python3
"""校验 shared/tracks/track01.json 符合 S2 schema v1 与弧长/闭合规则。"""
import json, math, os, sys

DEFAULT = os.path.join(os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__)))),
                       "shared", "tracks", "track01.json")


def check(path):
    with open(path, "r", encoding="utf-8") as f:
        doc = json.load(f)
    assert doc.get("version") == 1, "version"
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
    assert doc.get("item_boxes") == [] and isinstance(doc.get("visual"), dict)
    print(f"TRACK_OK points={n} length={length:.3f} closure={closure:.5f}")


if __name__ == "__main__":
    check(sys.argv[1] if len(sys.argv) > 1 else DEFAULT)
