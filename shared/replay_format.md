# TickKart 回放文件格式 v1（`.tkr`）

- 日期：2026-12-27
- 适用范围：S5 快照回放（服务端录制/存储/分块下载、客户端解析/播放）；三端（C++ `simcore` 参考实现、Lua `server/service/rules/replay.lua`、C# `TickKart/Assets/Scripts/Replay/ReplayFile.cs`）与验收脚本 `tools/smoke/dod_s5.py` 均按本文件对齐，字节完全一致。
- 关联：`docs/superpowers/specs/2026-12-27-tickkart-s5-replay-design.md` §2；协议快照 v4 见 `simcore/include/simcore/protocol.h`（`TC_VERSION = 4` 不变）；参考实现 `simcore/include/simcore/replay.h`、`simcore/src/replay.cpp`。

## 1. 总体布局

所有整数与浮点均为**小端**、`pack(1)`（无对齐填充）。文件 = Header（固定 38 B + 变长）→ 帧区（`frame_count` 帧）→ 事件区（`event_count × 12 B`）→ Footer（16 B）。

```
+--------------------------------------------------------------+
| Header 固定部分 38 B                                          |
|   magic(4) version(2) header_size(2) tick_hz(1) n_karts(1)    |
|   total_laps(1) reserved(1) start_tick(4) track_hash(8)       |
|   seed(8) timeout_s(2) track_id_len(2) room_key_len(2)        |
+--------------------------------------------------------------+
| 变长头：track_id (track_id_len B) + room_key (room_key_len B) |
|         + roster × n_karts（animal + name）                   |
|         名册结束偏移必须恰好 == header_size                    |
+--------------------------------------------------------------+
| 帧区（frame_count 帧，顺序排列）：                             |
|   每帧 u16 payload_len + payload(payload_len B)               |
|   payload = v4 快照 blob（room.send_snapshot 产出，原样复用）  |
+--------------------------------------------------------------+
| 事件区：event_count × 12 B（TcEvent 线宽，按发生顺序）        |
+--------------------------------------------------------------+
| Footer 16 B：frame_count(4) event_count(4) end_tick(4)        |
|              magic "TKRE"(4)                                  |
+--------------------------------------------------------------+
```

文件大小公式：`size = header_size + Σ_i (2 + payload_len_i) + event_count × 12 + 16`。

## 2. Header

### 2.1 固定部分（38 B）

Lua pack 格式：`<c4HHBBBBI4I8I8HHH>`（4+2+2+1+1+1+1+4+8+8+2+2+2 = 38）。Python 等价：`<4sHHBBBBIQQHHH>`（38）。

| 偏移 | 类型 | 字段 | 说明 |
|---|---|---|---|
| 0 | char[4] | magic | 固定 `"TKR1"` |
| 4 | u16 | version | 固定 `1` |
| 6 | u16 | header_size | 整个 Header（含变长部分）字节数，也是帧区起始偏移 |
| 8 | u8 | tick_hz | 固定 `30`（回放录制 30Hz，每 tick 一帧） |
| 9 | u8 | n_karts | 本局车辆/玩家数，`1..4` |
| 10 | u8 | total_laps | 本局圈数（当前为 2，合法值 `>= 1`） |
| 11 | u8 | reserved | 写 `0`；解析端记录但不强制拒绝非 0 |
| 12 | u32 | start_tick | 首帧快照 tick（录制起点） |
| 16 | u64 | track_hash | 赛道 blob 的 FNV-1a 64（见 §6） |
| 24 | u64 | seed | 信息性字段，当前写 `0` |
| 32 | u16 | timeout_s | 本局超时秒数（`RACE_TIMEOUT_S`，当前 240） |
| 34 | u16 | track_id_len | `track_id` 字节数，`>= 1` |
| 36 | u16 | room_key_len | `room_key` 字节数（可为 0） |
| 38 | — | 变长头起点 | `track_id` → `room_key` → `roster` |

### 2.2 变长头

按顺序紧接在偏移 38 之后：

1. `track_id`：`track_id_len` 字节 UTF-8（无终止 `\0`），当前 `"track01"`。
2. `room_key`：`room_key_len` 字节 UTF-8（无终止 `\0`）。
3. `roster`：`n_karts` 条，按 slot `0 .. n_karts-1` 顺序，每条：
   - `u8 animal_len`（`1..32`）+ `animal`（`animal_len` 字节 UTF-8，动物名，如 `fika`/`mimi`/`mochi`/`pudding`）；
   - `u16 name_len`（`0..64`）+ `name`（`name_len` 字节 UTF-8，玩家昵称，可为空，按原始字节保存，如 `"小四"` 为 `E5 B0 8F E5 9B 9B` 6 字节）。

约束：

- `header_size = 38 + track_id_len + room_key_len + Σ_i (1 + animal_len_i + 2 + name_len_i)`；
- 名册解析完成后的偏移必须**恰好等于** `header_size`（不允许多余或不足字节）；
- 所有长度字段在读取其内容前必须先做边界检查，防止越出 `header_size`。

## 3. 帧区（v4 快照 payload）

帧区从 `header_size` 开始，顺序排列 `frame_count` 帧，每帧：

- `u16 payload_len`（小端）+ `payload_len` 字节 payload；
- payload 为服务端 `room.send_snapshot()` 产出的 v4 快照 blob，客户端 `Protocol.DecodeSnapshot` 可直接解码：
  - `u32 tick`（偏移 0）
  - `u8 n`（偏移 4，车辆数，必须 `== header.n_karts`）
  - `n × 31 B` `SnapshotKart`（`id, x, y, z, yaw, speed, last_input_tick, laps_done, rank, drift_state, flags, drift_charge, item`，见 `protocol.h`）
  - `u16 box_mask`
  - `u8 n_missiles`（`0..8`）
  - `n_missiles × 14 B` `SnapshotMissile`（`id, owner, x, z, yaw`）
  - `u8 n_bananas`（`0..8`）
  - `n_bananas × 10 B` `SnapshotBanana`（`id, owner, x, z`）

精确长度公式（**payload 本身**）：

```
need(n, nm, nb) = 5 + 31*n + 2 + 1 + 14*nm + 1 + 10*nb
                = 9 + 31*n + 14*nm + 10*nb
```

- `n = 4`、`nm = nb = 0`（无实体）：payload `133 B`；加上帧首 2 B `payload_len` 的整帧为 `135 B`。
- `n = 4`、`nm = nb = 8`（最大 8 导弹 + 8 香蕉）：payload `325 B`；整帧 `327 B`。
- 校验必须用公式自算 `need` 后要求 `payload_len == need`（精确相等，不能只判 `>=`；`tc_decode_snapshot` 只要求 `len >= need`，调用方负责精确长度校验）。
- 每帧 `tick` 必须 `== start_tick + i`（`i` 从 0 开始），即严格递增、连续、每 tick 一帧；首帧 tick `== header.start_tick`，末帧 tick `== footer.end_tick`。
- `last_input_tick` 原样透传，不解释、不消费。
- 帧内所有字段读取前必须做边界检查；`nm`、`nb` 超过 `8` 视为非法。

## 4. 事件区

- 紧接帧区之后，`event_count × 12 B`，每条与服务端 `race.pack_event` / KCP 下发字节完全一致：
  - Lua pack：`<BBBBHI4BB>`（等价 C/pack `<BBBBHIBB>`，共 12 B）
  - 字段（小端）：`type u8, a u8, b u8, c u8, seq u16, tick u32, slot u8, pad u8`（`pad` 写 0；`type`：1 拾取 / 2 使用 / 3 命中，定义见 `protocol.h` `TC_EVT_*`）。
- 按录制发生时序排列；`event_count` 可为 0。

## 5. Footer（16 B）

Lua pack 格式：`<I4I4I4c4>`（Python `<III4s>`）。

| 偏移（相对 Footer 起点） | 类型 | 字段 | 说明 |
|---|---|---|---|
| 0 | u32 | frame_count | 帧区帧数，`>= 1` |
| 4 | u32 | event_count | 事件条数（`>= 0`） |
| 8 | u32 | end_tick | 末帧 tick；合法文件满足 `end_tick == start_tick + frame_count - 1` |
| 12 | char[4] | magic | 固定 `"TKRE"` |

- 无正确 Footer（magic 不符、缺失、截断）即视为不完整文件，拒绝。
- `event_count` 过大导致帧区/事件区越界（`region_end < header_size`）必须拒绝。

## 6. 解析与校验规则（顺序）

解析入口收到完整字节数组后按如下顺序校验，任一步失败返回错误字符串并整体拒绝（不抛异常、不部分接受，调用方输出结构保持不变）：

1. 指针有效、长度 `len >= 38 + 16`（54）；
2. `magic == "TKR1"`、`version == 1`；
3. `header_size ∈ [38, len - 16]`；
4. 校验 `n_karts ∈ [1, 4]`、`track_id_len >= 1`；`track_id_len + room_key_len <= header_size - 38`；按 `n_karts` 逐条读名册：`animal_len ∈ [1, 32]`、`name_len <= 64`，任一步不得越过 `header_size`；名册结束偏移必须 `== header_size`；
5. 取末尾 16 B 为 Footer：`magic == "TKRE"`、`frame_count >= 1`、`end_tick >= start_tick`、`tick_hz == 30`、`total_laps >= 1`；并要求 `end_tick == start_tick + frame_count - 1`（保证末帧 tick 与 Footer 一致，防 32 位回绕）；
6. `region_end = len - 16 - event_count × 12`（用 64 位计算防溢出），必须 `region_end >= header_size`；
7. 从 `header_size` 顺序走 `frame_count` 帧：每帧读 `u16 payload_len`，检查 `pos + 2 + payload_len <= region_end`；走完后偏移必须**恰好等于** `region_end`；
8. 逐帧校验 payload：先按 §3 结构自算 `need` 并做边界检查后要求 `payload_len == need` 精确相等；payload 内 `n == header.n_karts`；帧 `tick == start_tick + i`（从而首帧 `== start_tick`、末帧 `== end_tick`）；再按 v4 快照布局解码校验（C++ 调用 `tc_decode_snapshot(payload, payload_len, ...)` 且返回长度必须 `== payload_len`）；
9. 全部通过才视为有效文件；事件区按 `event_count × 12` 长度检查，逐条解码时使用 12 B 事件结构。

## 7. 状态码与错误约定（参考实现 API）

`simcore/include/simcore/replay.h`：

| 函数 | 成功 | 失败 |
|---|---|---|
| `replay_fnv1a64(data, len)` | 返回 64 位 hash；空串/`NULL`+0 返回 offset basis | — |
| `replay_track_hash(blob, len)` | 等价 `replay_fnv1a64` | — |
| `replay_build(in, out, cap, err, err_cap)` | 返回写入字节数 `> 0` | 返回 `-1`，`err` 写空终止错误文本（截断到 `err_cap`）；`cap` 不足时 `err = "buffer too small"` |
| `replay_parse(data, len, out, err, err_cap)` | 返回 `1`，`*out` 填全部元数据（`ReplayString`/名册指针指向 `data` 内部，不分配） | 返回 `0`，`err` 写空终止错误文本，`*out` 不被修改 |
| `replay_read_frame(data, len, index0, ...)` | 返回 `1`；入口将 `*out_n/*out_missiles/*out_bananas` 置容量 `4/8/8`，出口为实际数量；先全量校验文件 | 返回 `0`（越界/解析失败/长度不符/快照非法） |
| `replay_read_event(data, len, index0, out)` | 返回 `1`，填 `TcEvent` | 返回 `0` |

`replay_build` 输入校验：`n_karts ∈ [1,4]`、`total_laps >= 1`、`track_id.len >= 1`、`room_key.len == 0 || room_key.ptr != NULL`、`roster != NULL` 且每槽 `animal.len ∈ [1,32]`、`name.len ∈ [0,64]`、`frames/frame_lens != NULL` 且 `frame_count >= 1`、`events == NULL` 时 `event_count` 必须为 `0`；逐帧校验 `frame_lens[i] == need`、payload `n == n_karts`、`tick == start_tick + i`；`start_tick + frame_count - 1` 不得溢出 u32；事件逐条用 12 B 编码校验。

## 8. FNV-1a 64（赛道 hash）

- offset basis：`0xcbf29ce484222325`（十进制 `14695981039346656037`）
- prime：`0x100000001b3`（十进制 `1099511628211`）
- 算法：`h = offset_basis; for byte in data: h ^= byte; h = (h * prime) mod 2^64`（C++ `uint64_t`；C# `ulong` 配合 `unchecked`；Lua 5.4 整数溢出按二补码回绕）。空串（长度 0 或指针为空）返回 offset basis。
- 黄金向量（三端统一单测）：
  - 空串 → `0xcbf29ce484222325`
  - `"123456789"`（ASCII 9 字节）→ `0x06d5573923c6cdfc`
- 赛道 blob 来源：
  - 服务端：`rules/track.lua` 加载 `track01.json` 生成的 `track.blob`；
  - 客户端：`TrackData.BuildBlob()`；
  - 布局：24 B 头 `<I4I2I2I4I4ff>`（magic `0x31544B54`、version 1、reserved 0、point_count、checkpoint_count 8、length f32、road_width f32）+ 每点 12 B `<fff>`（x、z、s，小端）。`track01` 共 3207 点 → blob `24 + 3207×12 = 38508 B`。
  - `track_hash = FNV-1a64(blob 全部字节)`；录制时服务端算一次并写入回放 Header，客户端播放前用当前赛道 blob 重新计算比对，不一致则拒绝播放。

## 9. 命名与存储约定（文件层）

- 服务端回放 id：`"r" .. os.time() .. "_" .. seq`（`seq` 服务内自增/冲突递增），字符集仅 `[a-z0-9_]`；`replay_download` 的 id 必须匹配 `^[%w_]+$` 白名单防路径穿越。
- 文件名：`<id>.tkr`；服务端写入先写 `<id>.tkr.tmp` 再改名为 `<id>.tkr`（不留半截文件）；客户端下载同样先写 `.tmp` 再覆盖目标。
- 客户端本地目录解析：`runtime-data/replays/`（`runtime-data/` 不入库）。

## 10. 三端实现对照

| 端 | 文件 | 说明 |
|---|---|---|
| C++（参考实现，Task 1） | `simcore/include/simcore/replay.h`、`simcore/src/replay.cpp`、`simcore/tests/test_replay.cpp` | `replay_fnv1a64` / `replay_track_hash` / `replay_build` / `replay_parse` / `replay_read_frame` / `replay_read_event` |
| Lua（服务端，Task 2） | `server/service/rules/replay.lua`（纯格式模块） | `fnv1a64` / `build` / `parse_meta` |
| C#（客户端，Task 4） | `TickKart/Assets/Scripts/Replay/ReplayFile.cs` | `Parse` / `TryGetFrame` / `ReadMeta` / `ComputeTrackHash`（spec 中 `TrackHash(byte[])` 与同名字段冲突，统一改名 `ComputeTrackHash`） |
| Python（端到端校验，Task 10） | `tools/smoke/dod_s5.py` | 按本文件独立实现 FNV-1a 64 与结构校验 |

> **大白话**：`.tkr` 文件就是「一个头 + 一串 30Hz 的车辆快照 + 一串道具事件 + 一个结尾标记」。头里记着版本、30Hz、几辆车、几圈、第一帧编号、赛道指纹（用赛道数据算的哈希，换图/改图就对不上直接拒绝播放）、超时、赛道和房间名，以及每辆车用的动物和玩家昵称；每一帧就是当时服务器发给客户端的那包快照原样抄下来，前面加 2 字节长度；道具事件也是原样 12 字节一条；结尾 16 字节写总帧数、事件数、最后一帧编号和 `TKRE` 标记，用来判断文件有没有下完整。解析时从头到尾每一步都先检查长度够不够、数值合不合法，任何一项不对就整体拒绝，绝不半截接受。
