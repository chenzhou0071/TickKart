#include "simcore/replay.h"
#include <limits.h>
#include <string.h>

namespace {

void set_err(char* err, int err_cap, const char* msg) {
    if (!err || err_cap <= 0) return;
    int i = 0;
    if (msg) {
        while (msg[i] && i < err_cap - 1) {
            err[i] = msg[i];
            ++i;
        }
    }
    err[i] = '\0';
}

inline void put_u8(uint8_t* p, uint8_t v) { p[0] = v; }

inline void put_u16(uint8_t* p, uint16_t v) {
    p[0] = (uint8_t)(v & 0xff);
    p[1] = (uint8_t)((v >> 8) & 0xff);
}

inline void put_u32(uint8_t* p, uint32_t v) {
    p[0] = (uint8_t)(v & 0xff);
    p[1] = (uint8_t)((v >> 8) & 0xff);
    p[2] = (uint8_t)((v >> 16) & 0xff);
    p[3] = (uint8_t)((v >> 24) & 0xff);
}

inline void put_u64(uint8_t* p, uint64_t v) {
    for (int i = 0; i < 8; ++i) p[i] = (uint8_t)((v >> (8 * i)) & 0xff);
}

inline uint16_t get_u16(const uint8_t* p) {
    return (uint16_t)((uint16_t)p[0] | ((uint16_t)p[1] << 8));
}

inline uint32_t get_u32(const uint8_t* p) {
    return (uint32_t)p[0] | ((uint32_t)p[1] << 8) | ((uint32_t)p[2] << 16) | ((uint32_t)p[3] << 24);
}

inline uint64_t get_u64(const uint8_t* p) {
    uint64_t v = 0;
    for (int i = 7; i >= 0; --i) v = (v << 8) | (uint64_t)p[i];
    return v;
}

struct PayloadInfo {
    uint32_t tick;
    uint8_t n;
    uint16_t box_mask;
    uint8_t n_missiles;
    uint8_t n_bananas;
    int need;
};

/* 读取 v4 快照 payload 字段并自算精确长度 need = 9 + 31n + 14nm + 10nb；
 * 任一字段读取越出 plen 或 nm/nb 超上限返回 false。need <= plen 才返回 true，
 * 调用方仍需检查 need == plen 以拒绝尾部多余字节。 */
bool inspect_payload(const uint8_t* p, int plen, PayloadInfo* out) {
    if (!p || plen < 5) return false;
    const uint32_t tick = get_u32(p);
    const uint8_t n = p[4];
    const long long pos = 5LL + (long long)n * TC_KART_WIRE_SIZE;
    if (pos + 3 > (long long)plen) return false;  /* box_mask(2) + n_missiles(1) */
    const uint16_t box_mask = get_u16(p + pos);
    const uint8_t nm = p[pos + 2];
    if (nm > TC_ITEM_MAX_MISSILES) return false;
    const long long pos_b = pos + 3 + (long long)nm * TC_MISSILE_WIRE_SIZE;
    if (pos_b + 1 > (long long)plen) return false;  /* n_bananas(1) */
    const uint8_t nb = p[pos_b];
    if (nb > TC_ITEM_MAX_BANANAS) return false;
    const long long need = pos_b + 1 + (long long)nb * TC_BANANA_WIRE_SIZE;
    if (need > (long long)plen || need > INT_MAX) return false;
    if (out) {
        out->tick = tick;
        out->n = n;
        out->box_mask = box_mask;
        out->n_missiles = nm;
        out->n_bananas = nb;
        out->need = (int)need;
    }
    return true;
}

}  // namespace

uint64_t replay_fnv1a64(const uint8_t* data, int len) {
    uint64_t h = 0xcbf29ce484222325ULL;
    if (!data || len <= 0) return h;
    for (int i = 0; i < len; ++i) {
        h ^= (uint64_t)data[i];
        h *= 0x100000001b3ULL;
    }
    return h;
}

uint64_t replay_track_hash(const uint8_t* blob, int len) {
    return replay_fnv1a64(blob, len);
}

int replay_build(const ReplayBuildInput* in, uint8_t* out, int cap, char* err, int err_cap) {
    auto fail = [&](const char* msg) -> int {
        set_err(err, err_cap, msg);
        return -1;
    };

    if (!in || !out) return fail("invalid args");
    if (in->n_karts < 1 || in->n_karts > TKR_MAX_KARTS) return fail("bad n_karts");
    if (in->total_laps < 1) return fail("bad total_laps");
    if (in->track_id.len < 1 || !in->track_id.ptr) return fail("bad track_id");
    if (in->room_key.len > 0 && !in->room_key.ptr) return fail("bad room_key");
    if (!in->roster) return fail("bad roster");

    long long header_size = TKR_HEADER_FIXED_SIZE + (long long)in->track_id.len + (long long)in->room_key.len;
    for (int i = 0; i < in->n_karts; ++i) {
        const ReplayRosterEntry& re = in->roster[i];
        if (re.animal.len < 1 || re.animal.len > TKR_MAX_ANIMAL_LEN || !re.animal.ptr)
            return fail("bad roster animal");
        if (re.name.len > TKR_MAX_NAME_LEN || (re.name.len > 0 && !re.name.ptr))
            return fail("bad roster name");
        header_size += 1 + (long long)re.animal.len + 2 + (long long)re.name.len;
    }
    if (header_size > 0xFFFFLL) return fail("header too large");

    if (in->frame_count < 1 || !in->frames || !in->frame_lens) return fail("bad frames");
    const uint64_t end64 = (uint64_t)in->start_tick + (uint64_t)in->frame_count - 1;
    if (end64 > 0xFFFFFFFFULL) return fail("frame tick overflow");
    long long frames_bytes = 0;
    for (uint32_t i = 0; i < in->frame_count; ++i) {
        if (!in->frames[i]) return fail("bad frame pointer");
        const uint16_t plen = in->frame_lens[i];
        PayloadInfo info;
        if (!inspect_payload(in->frames[i], (int)plen, &info) || info.need != (int)plen)
            return fail("bad frame payload");
        if (info.n != in->n_karts) return fail("frame n != n_karts");
        const uint64_t expect_tick = (uint64_t)in->start_tick + (uint64_t)i;
        if (expect_tick > 0xFFFFFFFFULL || (uint64_t)info.tick != expect_tick)
            return fail("frame tick mismatch");
        frames_bytes += 2 + (long long)plen;
    }

    if (in->event_count > 0 && !in->events) return fail("bad events");
    for (uint32_t i = 0; i < in->event_count; ++i) {
        uint8_t tmp[TC_EVENT_SIZE];
        if (tc_encode_event(tmp, TC_EVENT_SIZE, &in->events[i]) != TC_EVENT_SIZE)
            return fail("bad event");
    }

    const long long total = header_size + frames_bytes +
                            (long long)in->event_count * (long long)TC_EVENT_SIZE + TKR_FOOTER_SIZE;
    if (cap < 0 || total > (long long)cap) return fail("buffer too small");

    uint8_t* p = out;
    memcpy(p, TKR_MAGIC, 4);
    p += 4;
    put_u16(p, (uint16_t)TKR_VERSION);
    p += 2;
    put_u16(p, (uint16_t)header_size);
    p += 2;
    put_u8(p++, (uint8_t)TKR_TICK_HZ);
    put_u8(p++, in->n_karts);
    put_u8(p++, in->total_laps);
    put_u8(p++, 0);  /* reserved */
    put_u32(p, in->start_tick);
    p += 4;
    put_u64(p, in->track_hash);
    p += 8;
    put_u64(p, in->seed);
    p += 8;
    put_u16(p, in->timeout_s);
    p += 2;
    put_u16(p, in->track_id.len);
    p += 2;
    put_u16(p, in->room_key.len);
    p += 2;
    if (in->track_id.len > 0) {
        memcpy(p, in->track_id.ptr, in->track_id.len);
        p += in->track_id.len;
    }
    if (in->room_key.len > 0) {
        memcpy(p, in->room_key.ptr, in->room_key.len);
        p += in->room_key.len;
    }
    for (int i = 0; i < in->n_karts; ++i) {
        const ReplayRosterEntry& re = in->roster[i];
        put_u8(p++, (uint8_t)re.animal.len);
        memcpy(p, re.animal.ptr, re.animal.len);
        p += re.animal.len;
        put_u16(p, re.name.len);
        p += 2;
        if (re.name.len > 0) {
            memcpy(p, re.name.ptr, re.name.len);
            p += re.name.len;
        }
    }
    for (uint32_t i = 0; i < in->frame_count; ++i) {
        const uint16_t plen = in->frame_lens[i];
        put_u16(p, plen);
        p += 2;
        memcpy(p, in->frames[i], plen);
        p += plen;
    }
    for (uint32_t i = 0; i < in->event_count; ++i) {
        if (tc_encode_event(p, TC_EVENT_SIZE, &in->events[i]) != TC_EVENT_SIZE)
            return fail("bad event");
        p += TC_EVENT_SIZE;
    }
    put_u32(p, in->frame_count);
    p += 4;
    put_u32(p, in->event_count);
    p += 4;
    put_u32(p, (uint32_t)end64);
    p += 4;
    memcpy(p, TKR_FOOTER_MAGIC, 4);
    p += 4;

    if (err && err_cap > 0) err[0] = '\0';
    return (int)(p - out);
}

int replay_parse(const uint8_t* data, int len, ReplayMeta* out, char* err, int err_cap) {
    auto fail = [&](const char* msg) -> int {
        set_err(err, err_cap, msg);
        return 0;
    };

    if (!data || !out) return fail("invalid args");
    if (len < TKR_HEADER_FIXED_SIZE + TKR_FOOTER_SIZE) return fail("too short");

    /* 1-3: magic/version/header_size */
    if (memcmp(data, TKR_MAGIC, 4) != 0) return fail("bad magic");
    const uint16_t version = get_u16(data + 4);
    if (version != TKR_VERSION) return fail("bad version");
    const uint16_t header_size = get_u16(data + 6);
    if (header_size < TKR_HEADER_FIXED_SIZE || (int)header_size > len - TKR_FOOTER_SIZE)
        return fail("bad header_size");

    const uint8_t tick_hz = data[8];
    const uint8_t n_karts = data[9];
    const uint8_t total_laps = data[10];
    const uint8_t reserved = data[11];
    const uint32_t start_tick = get_u32(data + 12);
    const uint64_t track_hash = get_u64(data + 16);
    const uint64_t seed = get_u64(data + 24);
    const uint16_t timeout_s = get_u16(data + 32);
    const uint16_t track_id_len = get_u16(data + 34);
    const uint16_t room_key_len = get_u16(data + 36);
    if (n_karts < 1 || n_karts > TKR_MAX_KARTS) return fail("bad n_karts");
    if (track_id_len < 1) return fail("bad track_id_len");

    /* 4: variable header */
    if ((long long)header_size - TKR_HEADER_FIXED_SIZE <
        (long long)track_id_len + (long long)room_key_len)
        return fail("var header overflow");

    ReplayMeta meta;
    memset(&meta, 0, sizeof meta);
    meta.version = version;
    meta.header_size = header_size;
    meta.tick_hz = tick_hz;
    meta.n_karts = n_karts;
    meta.total_laps = total_laps;
    meta.reserved = reserved;
    meta.start_tick = start_tick;
    meta.track_hash = track_hash;
    meta.seed = seed;
    meta.timeout_s = timeout_s;

    size_t pos = TKR_HEADER_FIXED_SIZE;
    meta.track_id.ptr = (const char*)(data + pos);
    meta.track_id.len = track_id_len;
    pos += track_id_len;
    meta.room_key.ptr = (const char*)(data + pos);
    meta.room_key.len = room_key_len;
    pos += room_key_len;
    for (int i = 0; i < (int)n_karts; ++i) {
        if (pos + 1 > (size_t)header_size) return fail("roster overflow");
        const uint8_t animal_len = data[pos++];
        if (animal_len < 1 || animal_len > TKR_MAX_ANIMAL_LEN) return fail("bad animal_len");
        if (pos + animal_len > (size_t)header_size) return fail("roster animal overflow");
        meta.roster[i].animal.ptr = (const char*)(data + pos);
        meta.roster[i].animal.len = animal_len;
        pos += animal_len;
        if (pos + 2 > (size_t)header_size) return fail("roster overflow");
        const uint16_t name_len = get_u16(data + pos);
        pos += 2;
        if (name_len > TKR_MAX_NAME_LEN) return fail("bad name_len");
        if (pos + name_len > (size_t)header_size) return fail("roster name overflow");
        meta.roster[i].name.ptr = (const char*)(data + pos);
        meta.roster[i].name.len = name_len;
        pos += name_len;
    }
    if (pos != (size_t)header_size) return fail("roster end != header_size");

    /* 5: footer */
    const uint8_t* footer = data + len - TKR_FOOTER_SIZE;
    if (memcmp(footer + 12, TKR_FOOTER_MAGIC, 4) != 0) return fail("bad footer magic");
    const uint32_t frame_count = get_u32(footer);
    const uint32_t event_count = get_u32(footer + 4);
    const uint32_t end_tick = get_u32(footer + 8);
    if (frame_count < 1) return fail("frame_count == 0");
    if (end_tick < start_tick) return fail("end_tick < start_tick");
    if (tick_hz != TKR_TICK_HZ) return fail("bad tick_hz");
    if (total_laps < 1) return fail("bad total_laps");
    {
        const uint64_t end_expect = (uint64_t)start_tick + (uint64_t)frame_count - 1;
        if (end_expect > 0xFFFFFFFFULL || (uint64_t)end_tick != end_expect)
            return fail("end_tick mismatch");
    }

    /* 6: regions */
    const long long region_end = (long long)len - TKR_FOOTER_SIZE - (long long)event_count * TC_EVENT_SIZE;
    if (region_end < (long long)header_size) return fail("event region overflow");

    /* 7-8: frames */
    long long fpos = (long long)header_size;
    for (uint32_t i = 0; i < frame_count; ++i) {
        if (fpos + 2 > region_end) return fail("frame length truncated");
        const uint16_t plen = get_u16(data + fpos);
        fpos += 2;
        if (fpos + (long long)plen > region_end) return fail("frame payload overflow");
        PayloadInfo info;
        if (!inspect_payload(data + fpos, (int)plen, &info)) return fail("bad frame payload");
        if (info.need != (int)plen) return fail("payload_len != need");
        if (info.n != n_karts) return fail("payload n != n_karts");
        const uint64_t expect_tick = (uint64_t)start_tick + (uint64_t)i;
        if (expect_tick > 0xFFFFFFFFULL || (uint64_t)info.tick != expect_tick)
            return fail("frame tick mismatch");
        SnapshotKart karts[TKR_MAX_KARTS];
        int n = TKR_MAX_KARTS;
        uint16_t mask = 0;
        SnapshotMissile missiles[TC_ITEM_MAX_MISSILES];
        int nm = TC_ITEM_MAX_MISSILES;
        SnapshotBanana bananas[TC_ITEM_MAX_BANANAS];
        int nb = TC_ITEM_MAX_BANANAS;
        uint32_t tk = 0;
        const int dec = tc_decode_snapshot(data + fpos, (int)plen, &tk, karts, &n, &mask,
                                           missiles, &nm, bananas, &nb);
        if (dec != (int)plen || tk != info.tick || n != (int)n_karts)
            return fail("bad snapshot payload");
        fpos += plen;
    }
    if (fpos != region_end) return fail("frame region end mismatch");

    /* 9: output */
    meta.frame_count = frame_count;
    meta.event_count = event_count;
    meta.end_tick = end_tick;
    meta.size = (uint32_t)len;
    *out = meta;
    if (err && err_cap > 0) err[0] = '\0';
    return 1;
}

int replay_read_frame(const uint8_t* data, int len, uint32_t index0,
                      uint32_t* tick,
                      SnapshotKart* karts, int* out_n,
                      uint16_t* box_mask,
                      SnapshotMissile* missiles, int* out_missiles,
                      SnapshotBanana* bananas, int* out_bananas) {
    if (!data || !tick || !karts || !out_n || !box_mask || !missiles || !out_missiles ||
        !bananas || !out_bananas)
        return 0;
    ReplayMeta meta;
    char err[64] = {};
    if (replay_parse(data, len, &meta, err, sizeof err) != 1) return 0;
    if (index0 >= meta.frame_count) return 0;

    const long long region_end = (long long)len - TKR_FOOTER_SIZE - (long long)meta.event_count * TC_EVENT_SIZE;
    long long pos = (long long)meta.header_size;
    for (uint32_t i = 0; i < index0; ++i) {
        if (pos + 2 > region_end) return 0;
        const uint16_t plen = get_u16(data + pos);
        pos += 2 + (long long)plen;
        if (pos > region_end) return 0;
    }
    if (pos + 2 > region_end) return 0;
    const uint16_t plen = get_u16(data + pos);
    pos += 2;
    if (pos + (long long)plen > region_end) return 0;

    PayloadInfo info;
    if (!inspect_payload(data + pos, (int)plen, &info)) return 0;
    if (info.need != (int)plen || info.n != meta.n_karts) return 0;

    *out_n = TKR_MAX_KARTS;
    *out_missiles = TC_ITEM_MAX_MISSILES;
    *out_bananas = TC_ITEM_MAX_BANANAS;
    const int rc = tc_decode_snapshot(data + pos, (int)plen, tick, karts, out_n, box_mask,
                                      missiles, out_missiles, bananas, out_bananas);
    if (rc < 0 || rc != (int)plen) return 0;
    if (*out_n < 0 || *out_n > TKR_MAX_KARTS) return 0;
    if (*out_missiles < 0 || *out_missiles > TC_ITEM_MAX_MISSILES) return 0;
    if (*out_bananas < 0 || *out_bananas > TC_ITEM_MAX_BANANAS) return 0;
    return 1;
}

int replay_read_event(const uint8_t* data, int len, uint32_t index0, TcEvent* out) {
    if (!data || !out) return 0;
    ReplayMeta meta;
    char err[64] = {};
    if (replay_parse(data, len, &meta, err, sizeof err) != 1) return 0;
    if (index0 >= meta.event_count) return 0;
    const long long events_off = (long long)len - TKR_FOOTER_SIZE - (long long)meta.event_count * TC_EVENT_SIZE;
    const long long off = events_off + (long long)index0 * TC_EVENT_SIZE;
    if (off < 0 || off + TC_EVENT_SIZE > (long long)len - TKR_FOOTER_SIZE) return 0;
    if (tc_decode_event(data + off, TC_EVENT_SIZE, out) != TC_EVENT_SIZE) return 0;
    return 1;
}
