#include <gtest/gtest.h>
#include <cstring>
#include <string>
#include <vector>
#include "simcore/replay.h"
#include "simcore/protocol.h"

namespace {

const char kTrackId[] = "track01";
const char kRoomKey[] = "k1";
const char kName4[] = "\xE5\xB0\x8F" "\xE5\x9B\x9B";  /* "小四" UTF-8 6B */
const char* const kAnimals[TKR_MAX_KARTS] = {"fika", "mimi", "mochi", "pudding"};
const char* const kNames[TKR_MAX_KARTS] = {"A", "B", "C", kName4};

struct FrameExpect {
    uint32_t tick;
    std::vector<SnapshotKart> karts;
    uint16_t box_mask;
    std::vector<SnapshotMissile> missiles;
    std::vector<SnapshotBanana> bananas;
};

struct ReplayInputs {
    std::vector<std::vector<uint8_t>> payloads;
    std::vector<uint16_t> lens;
    std::vector<const uint8_t*> ptrs;
    ReplayRosterEntry roster[TKR_MAX_KARTS];
    TcEvent events[3];
    ReplayString track_id;
    ReplayString room_key;
    ReplayBuildInput in;
    std::vector<FrameExpect> expects;
};

uint16_t GetU16(const std::vector<uint8_t>& b, size_t off) {
    return (uint16_t)((uint16_t)b[off] | ((uint16_t)b[off + 1] << 8));
}

uint32_t GetU32(const std::vector<uint8_t>& b, size_t off) {
    return (uint32_t)b[off] | ((uint32_t)b[off + 1] << 8) |
           ((uint32_t)b[off + 2] << 16) | ((uint32_t)b[off + 3] << 24);
}

void PutU16(std::vector<uint8_t>& b, size_t off, uint16_t v) {
    b[off] = (uint8_t)(v & 0xff);
    b[off + 1] = (uint8_t)((v >> 8) & 0xff);
}

void PutU32(std::vector<uint8_t>& b, size_t off, uint32_t v) {
    b[off] = (uint8_t)(v & 0xff);
    b[off + 1] = (uint8_t)((v >> 8) & 0xff);
    b[off + 2] = (uint8_t)((v >> 16) & 0xff);
    b[off + 3] = (uint8_t)((v >> 24) & 0xff);
}

std::vector<SnapshotKart> MakeKarts(int frame) {
    std::vector<SnapshotKart> karts(TKR_MAX_KARTS);
    for (int i = 0; i < TKR_MAX_KARTS; ++i) {
        SnapshotKart k = {};
        k.id = (uint8_t)i;
        k.x = (float)(i * 10 + frame) + 0.25f;
        k.y = 0.5f * (float)(i + 1);
        k.z = -(float)(i * 3 + frame) - 1.5f;
        k.yaw = 0.25f * (float)(i + frame);
        k.speed = 12.5f + (float)(i * 2 + frame);
        k.last_input_tick = 100u + (uint32_t)frame + (uint32_t)i;
        k.laps_done = (uint8_t)(frame / 2);
        k.rank = (uint8_t)(i + 1);
        k.drift_state = (uint8_t)((i + frame) % 3);
        k.flags = (uint8_t)((i == 3 && frame == 3) ? 0x08 : (i & 1));
        k.drift_charge = (uint8_t)(i * 40 + frame * 5);
        k.item = (uint8_t)((i + frame) % 4);
        karts[i] = k;
    }
    return karts;
}

std::vector<uint8_t> MakePayload(uint32_t tick, const std::vector<SnapshotKart>& karts,
                                 uint16_t box_mask,
                                 const std::vector<SnapshotMissile>& missiles,
                                 const std::vector<SnapshotBanana>& bananas) {
    SnapshotKart dummy_kart = {};
    SnapshotMissile dummy_missile = {};
    SnapshotBanana dummy_banana = {};
    uint8_t buf[1024];
    const SnapshotKart* kptr = karts.empty() ? &dummy_kart : karts.data();
    const SnapshotMissile* mptr = missiles.empty() ? &dummy_missile : missiles.data();
    const SnapshotBanana* bptr = bananas.empty() ? &dummy_banana : bananas.data();
    int n = tc_encode_snapshot(buf, (int)sizeof buf, tick, kptr, (int)karts.size(), box_mask,
                               mptr, (int)missiles.size(), bptr, (int)bananas.size());
    EXPECT_GT(n, 0);
    if (n <= 0) return {};
    return std::vector<uint8_t>(buf, buf + n);
}

void InitInputs(ReplayInputs& x) {
    x.payloads.clear();
    x.lens.clear();
    x.ptrs.clear();
    x.expects.clear();
    x.in = ReplayBuildInput{};
    for (int f = 0; f < 4; ++f) {
        FrameExpect fe;
        fe.tick = 100u + (uint32_t)f;
        fe.karts = MakeKarts(f);
        fe.box_mask = 0;
        if (f == 0) {
            fe.box_mask = 0x0005;
            SnapshotMissile m0 = {};
            m0.id = 7; m0.owner = 0; m0.x = 4.0f; m0.z = 5.0f; m0.yaw = 1.25f;
            SnapshotMissile m1 = {};
            m1.id = 8; m1.owner = 2; m1.x = -4.5f; m1.z = 2.25f; m1.yaw = -0.5f;
            fe.missiles.push_back(m0);
            fe.missiles.push_back(m1);
            SnapshotBanana b0 = {};
            b0.id = 9; b0.owner = 1; b0.x = -3.0f; b0.z = 2.5f;
            fe.bananas.push_back(b0);
        } else if (f == 2) {
            fe.box_mask = 0x0100;
            SnapshotBanana b0 = {};
            b0.id = 10; b0.owner = 3; b0.x = 1.5f; b0.z = -6.5f;
            fe.bananas.push_back(b0);
        } else if (f == 3) {
            fe.box_mask = 0x8000;
            SnapshotMissile m0 = {};
            m0.id = 11; m0.owner = 1; m0.x = 9.25f; m0.z = -1.75f; m0.yaw = 2.0f;
            fe.missiles.push_back(m0);
            SnapshotBanana b0 = {};
            b0.id = 12; b0.owner = 0; b0.x = 3.0f; b0.z = 3.0f;
            SnapshotBanana b1 = {};
            b1.id = 13; b1.owner = 2; b1.x = -1.0f; b1.z = -2.0f;
            fe.bananas.push_back(b0);
            fe.bananas.push_back(b1);
        }
        x.payloads.push_back(MakePayload(fe.tick, fe.karts, fe.box_mask, fe.missiles, fe.bananas));
        x.expects.push_back(fe);
    }
    for (size_t i = 0; i < x.payloads.size(); ++i) {
        x.lens.push_back((uint16_t)x.payloads[i].size());
    }
    for (size_t i = 0; i < x.payloads.size(); ++i) {
        x.ptrs.push_back(x.payloads[i].data());
    }
    for (int i = 0; i < TKR_MAX_KARTS; ++i) {
        x.roster[i].animal.ptr = kAnimals[i];
        x.roster[i].animal.len = (uint16_t)strlen(kAnimals[i]);
        x.roster[i].name.ptr = kNames[i];
        x.roster[i].name.len = (uint16_t)strlen(kNames[i]);
    }
    TcEvent e0 = {TC_EVT_ITEM_GET, 0, 1, 0, 1, 100, 0, 0};
    TcEvent e1 = {TC_EVT_ITEM_USE, 1, 0, 0, 2, 101, 0, 0};
    TcEvent e2 = {TC_EVT_HIT, 2, 1, 7, 3, 102, 3, 0};
    x.events[0] = e0;
    x.events[1] = e1;
    x.events[2] = e2;
    x.track_id.ptr = kTrackId;
    x.track_id.len = (uint16_t)strlen(kTrackId);
    x.room_key.ptr = kRoomKey;
    x.room_key.len = (uint16_t)strlen(kRoomKey);
    x.in.n_karts = TKR_MAX_KARTS;
    x.in.total_laps = 2;
    x.in.start_tick = 100;
    x.in.track_hash = 0xdeadbeefcafebabeULL;
    x.in.seed = 0x0102030405060708ULL;
    x.in.timeout_s = 240;
    x.in.track_id = x.track_id;
    x.in.room_key = x.room_key;
    x.in.roster = x.roster;
    x.in.frames = x.ptrs.data();
    x.in.frame_lens = x.lens.data();
    x.in.frame_count = (uint32_t)x.payloads.size();
    x.in.events = x.events;
    x.in.event_count = 3;
}

std::vector<uint8_t> BuildFromInputs(ReplayInputs& x) {
    std::vector<uint8_t> buf(4096, 0);
    char err[128] = {};
    int n = replay_build(&x.in, buf.data(), (int)buf.size(), err, sizeof err);
    EXPECT_GT(n, 0) << err;
    if (n <= 0) return {};
    buf.resize((size_t)n);
    return buf;
}

size_t FrameOffset(const std::vector<uint8_t>& b, uint32_t index) {
    ReplayMeta meta;
    char err[128] = {};
    EXPECT_EQ(1, replay_parse(b.data(), (int)b.size(), &meta, err, sizeof err)) << err;
    size_t pos = meta.header_size;
    for (uint32_t i = 0; i < index; ++i) {
        uint16_t plen = GetU16(b, pos);
        pos += 2 + plen;
    }
    return pos;  /* offset of u16 payload_len */
}

void ExpectFrameMatches(const std::vector<uint8_t>& replay, uint32_t index, const FrameExpect& exp) {
    uint32_t tick = 0;
    SnapshotKart karts[TKR_MAX_KARTS] = {};
    int n = 0;
    uint16_t mask = 0;
    SnapshotMissile missiles[TC_ITEM_MAX_MISSILES] = {};
    int nm = 0;
    SnapshotBanana bananas[TC_ITEM_MAX_BANANAS] = {};
    int nb = 0;
    ASSERT_EQ(1, replay_read_frame(replay.data(), (int)replay.size(), index, &tick,
                                   karts, &n, &mask, missiles, &nm, bananas, &nb))
        << "index=" << index;
    EXPECT_EQ(exp.tick, tick);
    ASSERT_EQ((int)exp.karts.size(), n);
    EXPECT_EQ(exp.box_mask, mask);
    ASSERT_EQ((int)exp.missiles.size(), nm);
    ASSERT_EQ((int)exp.bananas.size(), nb);
    for (int i = 0; i < n; ++i) {
        EXPECT_EQ(exp.karts[i].id, karts[i].id) << "kart " << i;
        EXPECT_FLOAT_EQ(exp.karts[i].x, karts[i].x) << "kart " << i;
        EXPECT_FLOAT_EQ(exp.karts[i].y, karts[i].y) << "kart " << i;
        EXPECT_FLOAT_EQ(exp.karts[i].z, karts[i].z) << "kart " << i;
        EXPECT_FLOAT_EQ(exp.karts[i].yaw, karts[i].yaw) << "kart " << i;
        EXPECT_FLOAT_EQ(exp.karts[i].speed, karts[i].speed) << "kart " << i;
        EXPECT_EQ(exp.karts[i].last_input_tick, karts[i].last_input_tick) << "kart " << i;
        EXPECT_EQ(exp.karts[i].laps_done, karts[i].laps_done) << "kart " << i;
        EXPECT_EQ(exp.karts[i].rank, karts[i].rank) << "kart " << i;
        EXPECT_EQ(exp.karts[i].drift_state, karts[i].drift_state) << "kart " << i;
        EXPECT_EQ(exp.karts[i].flags, karts[i].flags) << "kart " << i;
        EXPECT_EQ(exp.karts[i].drift_charge, karts[i].drift_charge) << "kart " << i;
        EXPECT_EQ(exp.karts[i].item, karts[i].item) << "kart " << i;
    }
    for (int i = 0; i < nm; ++i) {
        EXPECT_EQ(exp.missiles[i].id, missiles[i].id) << "missile " << i;
        EXPECT_EQ(exp.missiles[i].owner, missiles[i].owner) << "missile " << i;
        EXPECT_FLOAT_EQ(exp.missiles[i].x, missiles[i].x) << "missile " << i;
        EXPECT_FLOAT_EQ(exp.missiles[i].z, missiles[i].z) << "missile " << i;
        EXPECT_FLOAT_EQ(exp.missiles[i].yaw, missiles[i].yaw) << "missile " << i;
    }
    for (int i = 0; i < nb; ++i) {
        EXPECT_EQ(exp.bananas[i].id, bananas[i].id) << "banana " << i;
        EXPECT_EQ(exp.bananas[i].owner, bananas[i].owner) << "banana " << i;
        EXPECT_FLOAT_EQ(exp.bananas[i].x, bananas[i].x) << "banana " << i;
        EXPECT_FLOAT_EQ(exp.bananas[i].z, bananas[i].z) << "banana " << i;
    }
}

void ExpectParseReject(const std::vector<uint8_t>& data, int len, const char* label) {
    ReplayMeta before;
    memset(&before, 0xAB, sizeof before);
    ReplayMeta meta = before;
    char err[128] = {};
    int rc = replay_parse(data.empty() ? nullptr : data.data(), len, &meta, err, sizeof err);
    EXPECT_EQ(0, rc) << label;
    EXPECT_NE('\0', err[0]) << label;
    EXPECT_EQ(0, memcmp(&before, &meta, sizeof before)) << label;
}

void ExpectBuildReject(const ReplayBuildInput& in, const char* label) {
    uint8_t buf[4096];
    memset(buf, 0xCC, sizeof buf);
    char err[128] = {};
    int rc = replay_build(&in, buf, (int)sizeof buf, err, sizeof err);
    EXPECT_EQ(-1, rc) << label;
    EXPECT_NE('\0', err[0]) << label;
}

}  // namespace

TEST(Replay, Fnv1a64Golden) {
    EXPECT_EQ(0xcbf29ce484222325ULL, replay_fnv1a64(nullptr, 0));
    EXPECT_EQ(0xcbf29ce484222325ULL, replay_fnv1a64((const uint8_t*)"", 0));

    const char* s = "123456789";
    const uint8_t* su = (const uint8_t*)s;
    EXPECT_EQ(0x06d5573923c6cdfcULL, replay_fnv1a64(su, 9));
    uint64_t ref = 0xcbf29ce484222325ULL;
    for (int i = 0; i < 9; ++i) {
        ref ^= su[i];
        ref *= 0x100000001b3ULL;
    }
    EXPECT_EQ(ref, replay_fnv1a64(su, 9));

    const uint8_t seq[] = {0x00, 0x7f, 0x80, 0xff, 0x12, 0x34, 0x56, 0x78, 0x9a, 0xbc, 0xde, 0xf0};
    for (int len = 0; len <= (int)sizeof(seq); ++len) {
        uint64_t want = 0xcbf29ce484222325ULL;
        for (int i = 0; i < len; ++i) {
            want ^= seq[i];
            want *= 0x100000001b3ULL;
        }
        EXPECT_EQ(want, replay_fnv1a64(seq, len)) << "len=" << len;
        EXPECT_EQ(want, replay_track_hash(seq, len)) << "len=" << len;
    }
    EXPECT_EQ(replay_fnv1a64(su, 9), replay_track_hash(su, 9));
}

TEST(Replay, BuildParseRoundTrip) {
    ReplayInputs x;
    InitInputs(x);
    std::vector<uint8_t> out(4096, 0xAA);
    char err[128] = {};
    int built = replay_build(&x.in, out.data(), (int)out.size(), err, sizeof err);
    ASSERT_GT(built, 0) << err;
    out.resize((size_t)built);

    std::vector<uint8_t> out2(4096, 0x55);
    char err2[128] = {};
    int built2 = replay_build(&x.in, out2.data(), (int)out2.size(), err2, sizeof err2);
    ASSERT_EQ(built, built2) << err2;
    EXPECT_EQ(out, std::vector<uint8_t>(out2.begin(), out2.begin() + built2));

    /* Header / Footer raw bytes */
    ASSERT_GE(out.size(), (size_t)(TKR_HEADER_FIXED_SIZE + TKR_FOOTER_SIZE));
    EXPECT_EQ(0, memcmp(out.data(), "TKR1", 4));
    EXPECT_EQ(1, GetU16(out, 4));
    EXPECT_EQ((uint16_t)88, GetU16(out, 6));
    EXPECT_EQ(30, out[8]);
    EXPECT_EQ(4, out[9]);
    EXPECT_EQ(2, out[10]);
    EXPECT_EQ(0, out[11]);
    EXPECT_EQ(100u, GetU32(out, 12));
    const size_t footer = out.size() - TKR_FOOTER_SIZE;
    EXPECT_EQ(4u, GetU32(out, footer));
    EXPECT_EQ(3u, GetU32(out, footer + 4));
    EXPECT_EQ(103u, GetU32(out, footer + 8));
    EXPECT_EQ(0, memcmp(out.data() + footer + 12, "TKRE", 4));

    ReplayMeta meta = {};
    ASSERT_EQ(1, replay_parse(out.data(), (int)out.size(), &meta, err, sizeof err)) << err;
    EXPECT_EQ((uint16_t)1, meta.version);
    EXPECT_EQ((uint16_t)88, meta.header_size);
    EXPECT_EQ((uint8_t)30, meta.tick_hz);
    EXPECT_EQ((uint8_t)4, meta.n_karts);
    EXPECT_EQ((uint8_t)2, meta.total_laps);
    EXPECT_EQ((uint8_t)0, meta.reserved);
    EXPECT_EQ(100u, meta.start_tick);
    EXPECT_EQ(0xdeadbeefcafebabeULL, meta.track_hash);
    EXPECT_EQ(0x0102030405060708ULL, meta.seed);
    EXPECT_EQ((uint16_t)240, meta.timeout_s);
    EXPECT_EQ(4u, meta.frame_count);
    EXPECT_EQ(3u, meta.event_count);
    EXPECT_EQ(103u, meta.end_tick);
    EXPECT_EQ((uint32_t)out.size(), meta.size);

    ASSERT_EQ((uint16_t)7, meta.track_id.len);
    EXPECT_EQ(0, memcmp(meta.track_id.ptr, "track01", 7));
    ASSERT_EQ((uint16_t)2, meta.room_key.len);
    EXPECT_EQ(0, memcmp(meta.room_key.ptr, "k1", 2));
    for (int i = 0; i < TKR_MAX_KARTS; ++i) {
        EXPECT_EQ((uint16_t)strlen(kAnimals[i]), meta.roster[i].animal.len) << i;
        EXPECT_EQ(0, memcmp(meta.roster[i].animal.ptr, kAnimals[i], strlen(kAnimals[i]))) << i;
        EXPECT_EQ((uint16_t)strlen(kNames[i]), meta.roster[i].name.len) << i;
        EXPECT_EQ(0, memcmp(meta.roster[i].name.ptr, kNames[i], strlen(kNames[i]))) << i;
    }
    ASSERT_EQ((uint16_t)6, meta.roster[3].name.len);
    EXPECT_EQ(0, memcmp(meta.roster[3].name.ptr, kName4, 6));

    /* parse 产出的指针必须指向输入 data 内部 */
    const uintptr_t base = (uintptr_t)out.data();
    const uintptr_t end = base + out.size();
    const uintptr_t tid = (uintptr_t)meta.track_id.ptr;
    const uintptr_t rk = (uintptr_t)meta.room_key.ptr;
    EXPECT_GE(tid, base);
    EXPECT_LT(tid, end);
    EXPECT_GE(rk, base);
    EXPECT_LT(rk, end);
}

TEST(Replay, ReadFrameAndEvent) {
    ReplayInputs x;
    InitInputs(x);
    const std::vector<uint8_t> replay = BuildFromInputs(x);
    ASSERT_GT(replay.size(), 54u);
    for (uint32_t i = 0; i < 4; ++i) {
        ExpectFrameMatches(replay, i, x.expects[i]);
    }
    /* 越界/非法输入 */
    {
        uint32_t tick = 0;
        SnapshotKart karts[TKR_MAX_KARTS] = {};
        int n = 0;
        uint16_t mask = 0;
        SnapshotMissile missiles[TC_ITEM_MAX_MISSILES] = {};
        int nm = 0;
        SnapshotBanana bananas[TC_ITEM_MAX_BANANAS] = {};
        int nb = 0;
        EXPECT_EQ(0, replay_read_frame(replay.data(), (int)replay.size(), 4, &tick,
                                       karts, &n, &mask, missiles, &nm, bananas, &nb));
        EXPECT_EQ(0, replay_read_frame(replay.data(), (int)replay.size(), 0xFFFFFFFFu, &tick,
                                       karts, &n, &mask, missiles, &nm, bananas, &nb));
        EXPECT_EQ(0, replay_read_frame(nullptr, 0, 0, &tick,
                                       karts, &n, &mask, missiles, &nm, bananas, &nb));
    }
    for (uint32_t j = 0; j < 3; ++j) {
        TcEvent ev = {};
        ASSERT_EQ(1, replay_read_event(replay.data(), (int)replay.size(), j, &ev)) << j;
        EXPECT_EQ(x.events[j].type, ev.type) << j;
        EXPECT_EQ(x.events[j].a, ev.a) << j;
        EXPECT_EQ(x.events[j].b, ev.b) << j;
        EXPECT_EQ(x.events[j].c, ev.c) << j;
        EXPECT_EQ(x.events[j].seq, ev.seq) << j;
        EXPECT_EQ(x.events[j].tick, ev.tick) << j;
        EXPECT_EQ(x.events[j].slot, ev.slot) << j;
        EXPECT_EQ(x.events[j].pad, ev.pad) << j;
    }
    {
        TcEvent ev = {};
        EXPECT_EQ(0, replay_read_event(replay.data(), (int)replay.size(), 3, &ev));
        EXPECT_EQ(0, replay_read_event(nullptr, 0, 0, &ev));
    }
}

TEST(Replay, ParseRejectsMalformed) {
    ReplayInputs x;
    InitInputs(x);
    const std::vector<uint8_t> valid = BuildFromInputs(x);
    ASSERT_GT(valid.size(), 54u);
    {
        ReplayMeta m = {};
        char e[128] = {};
        ASSERT_EQ(1, replay_parse(valid.data(), (int)valid.size(), &m, e, sizeof e)) << e;
    }

    const size_t footer = valid.size() - TKR_FOOTER_SIZE;
    const size_t frame[4] = {FrameOffset(valid, 0), FrameOffset(valid, 1),
                             FrameOffset(valid, 2), FrameOffset(valid, 3)};
    const uint16_t plen[4] = {GetU16(valid, frame[0]), GetU16(valid, frame[1]),
                              GetU16(valid, frame[2]), GetU16(valid, frame[3])};
    const size_t payload[4] = {frame[0] + 2, frame[1] + 2, frame[2] + 2, frame[3] + 2};
    const size_t events_off = footer - 3u * 12u;
    ASSERT_EQ((size_t)171, (size_t)plen[0]);
    ASSERT_EQ((size_t)133, (size_t)plen[1]);
    ASSERT_EQ((size_t)143, (size_t)plen[2]);
    ASSERT_EQ((size_t)167, (size_t)plen[3]);
    ASSERT_EQ((size_t)710, events_off);
    ASSERT_EQ((size_t)762, valid.size());
    /* 4 车 payload 公式：133（无实体）/ 325（最大 8 导弹 + 8 香蕉） */
    EXPECT_EQ(133, 9 + 31 * 4);
    EXPECT_EQ(325, 9 + 31 * 4 + 14 * 8 + 10 * 8);

    /* nullptr / 长度不足 */
    {
        ReplayMeta before;
        memset(&before, 0xAB, sizeof before);
        ReplayMeta meta = before;
        char e[128] = {};
        EXPECT_EQ(0, replay_parse(nullptr, 100, &meta, e, sizeof e));
        EXPECT_NE('\0', e[0]);
        EXPECT_EQ(0, memcmp(&before, &meta, sizeof before));
    }
    ExpectParseReject(valid, 53, "len < 38+16");
    ExpectParseReject(valid, 0, "len == 0");
    ExpectParseReject(valid, 38 + 16 - 1, "len < header+footer");
    {
        auto b = valid;
        b[0] = 'X';
        ExpectParseReject(b, (int)b.size(), "magic");
    }
    {
        auto b = valid;
        PutU16(b, 4, 2);
        ExpectParseReject(b, (int)b.size(), "version");
    }
    {
        auto b = valid;
        PutU16(b, 6, 37);
        ExpectParseReject(b, (int)b.size(), "header_size < 38");
    }
    {
        auto b = valid;
        PutU16(b, 6, (uint16_t)(b.size() - TKR_FOOTER_SIZE + 1));
        ExpectParseReject(b, (int)b.size(), "header_size > len-16");
    }
    {
        auto b = valid;
        PutU16(b, 34, 0);
        ExpectParseReject(b, (int)b.size(), "track_id_len == 0");
    }
    {
        auto b = valid;
        b[9] = 0;
        ExpectParseReject(b, (int)b.size(), "n_karts == 0");
    }
    {
        auto b = valid;
        b[9] = 5;
        ExpectParseReject(b, (int)b.size(), "n_karts == 5");
    }
    const size_t roster0 = 38 + strlen(kTrackId) + strlen(kRoomKey);
    ASSERT_EQ((size_t)47, roster0);
    {
        auto b = valid;
        b[roster0] = 33;
        ExpectParseReject(b, (int)b.size(), "animal_len > 32");
    }
    {
        auto b = valid;
        b[roster0] = 0;
        ExpectParseReject(b, (int)b.size(), "animal_len == 0");
    }
    {
        auto b = valid;
        b[roster0] = 32;  /* 越过 header_size */
        ExpectParseReject(b, (int)b.size(), "animal truncated");
    }
    {
        auto b = valid;
        PutU16(b, roster0 + 1 + 4, 65);
        ExpectParseReject(b, (int)b.size(), "name_len > 64");
    }
    {
        auto b = valid;
        PutU16(b, 80, 20);  /* slot3 name_len 声称 20 字节但 header 只剩 6 */
        ExpectParseReject(b, (int)b.size(), "name truncated");
    }
    {
        auto b = valid;
        PutU16(b, 6, 89);  /* 名册结束 88 != header_size 89 */
        ExpectParseReject(b, (int)b.size(), "roster end < header_size");
    }
    {
        auto b = valid;
        PutU16(b, 6, 87);  /* 名册越过 header_size */
        ExpectParseReject(b, (int)b.size(), "roster end > header_size");
    }
    {
        auto b = valid;
        memcpy(b.data() + footer + 12, "TKRX", 4);
        ExpectParseReject(b, (int)b.size(), "footer magic");
    }
    {
        auto b = valid;
        PutU32(b, footer, 0);
        ExpectParseReject(b, (int)b.size(), "frame_count == 0");
    }
    {
        auto b = valid;
        PutU32(b, footer + 8, 99);
        ExpectParseReject(b, (int)b.size(), "end_tick < start_tick");
    }
    {
        auto b = valid;
        b[8] = 15;
        ExpectParseReject(b, (int)b.size(), "tick_hz == 15");
    }
    {
        auto b = valid;
        b[10] = 0;
        ExpectParseReject(b, (int)b.size(), "total_laps == 0");
    }
    {
        auto b = valid;
        PutU32(b, footer + 4, 1000);
        ExpectParseReject(b, (int)b.size(), "event_count huge -> region_end < header_size");
    }
    {
        auto b = valid;
        PutU32(b, footer + 4, 0);  /* 事件字节仍在但 event_count=0 -> 帧区走完 710 != region_end */
        ExpectParseReject(b, (int)b.size(), "frame region end mismatch (extra bytes)");
    }
    {
        auto b = valid;
        PutU32(b, footer + 4, 2);
        ExpectParseReject(b, (int)b.size(), "frame region end mismatch (event_count 2)");
    }
    {
        auto b = valid;
        b.erase(b.begin() + (long)(events_off - 1));  /* 截掉末帧 1 字节且 footer 顺移 */
        ExpectParseReject(b, (int)b.size(), "frame region truncated");
    }
    {
        auto b = valid;
        PutU16(b, frame[0], (uint16_t)(plen[0] + 1));
        ExpectParseReject(b, (int)b.size(), "plen too big");
    }
    {
        auto b = valid;
        PutU16(b, frame[0], (uint16_t)(plen[0] - 1));
        ExpectParseReject(b, (int)b.size(), "plen too small");
    }
    {
        auto b = valid;
        b[payload[1] + 4] = 3;
        ExpectParseReject(b, (int)b.size(), "payload n != n_karts");
    }
    {
        auto b = valid;
        PutU32(b, payload[1], 105);
        ExpectParseReject(b, (int)b.size(), "frame tick non-continuous");
    }
    {
        auto b = valid;
        PutU32(b, payload[2], 101);
        ExpectParseReject(b, (int)b.size(), "frame tick non-increasing");
    }
    {
        auto b = valid;
        PutU32(b, payload[0], 99);
        ExpectParseReject(b, (int)b.size(), "first frame tick != start_tick");
    }
    {
        auto b = valid;
        PutU32(b, payload[3], 104);
        ExpectParseReject(b, (int)b.size(), "last frame tick != expected");
    }
    {
        auto b = valid;
        PutU32(b, footer + 8, 104);  /* footer end_tick 与末帧 tick 不一致 */
        ExpectParseReject(b, (int)b.size(), "footer end_tick != last frame tick");
    }
    {
        auto b = valid;
        b.erase(b.begin() + (long)(footer - 1));  /* 事件区少 1 字节 */
        ExpectParseReject(b, (int)b.size(), "event region truncated");
    }
}

TEST(Replay, BuildRejectsInvalidInput) {
    ReplayInputs x;
    InitInputs(x);
    std::vector<uint8_t> buf(4096, 0);
    char err[128] = {};
    const int ok = replay_build(&x.in, buf.data(), (int)buf.size(), err, sizeof err);
    ASSERT_GT(ok, 0) << err;

    /* cap 不足：err 精确 "buffer too small" 且不得越界写 */
    {
        std::vector<uint8_t> guarded((size_t)ok + 16, 0xEE);
        memset(err, 0, sizeof err);
        EXPECT_EQ(-1, replay_build(&x.in, guarded.data(), ok - 1, err, sizeof err));
        EXPECT_STREQ("buffer too small", err);
        for (int i = ok - 1; i < ok + 16; ++i) {
            EXPECT_EQ(0xEE, guarded[(size_t)i]) << "guard byte " << i;
        }
    }
    {
        ReplayBuildInput in = x.in;
        in.frame_count = 0;
        ExpectBuildReject(in, "frame_count == 0");
    }
    {
        ReplayBuildInput in = x.in;
        in.frames = nullptr;
        ExpectBuildReject(in, "frames == nullptr");
    }
    {
        ReplayBuildInput in = x.in;
        in.roster = nullptr;
        ExpectBuildReject(in, "roster == nullptr");
    }
    {
        ReplayBuildInput in = x.in;
        in.n_karts = 0;
        ExpectBuildReject(in, "n_karts == 0");
    }
    {
        ReplayBuildInput in = x.in;
        in.n_karts = 5;
        ExpectBuildReject(in, "n_karts == 5");
    }
    {
        ReplayBuildInput in = x.in;
        in.total_laps = 0;
        ExpectBuildReject(in, "total_laps == 0");
    }
    {
        ReplayBuildInput in = x.in;
        in.track_id.len = 0;
        ExpectBuildReject(in, "track_id_len == 0");
    }
    {
        std::vector<uint16_t> lens = x.lens;
        lens[0] = (uint16_t)(lens[0] - 1);
        ReplayBuildInput in = x.in;
        in.frame_lens = lens.data();
        ExpectBuildReject(in, "frame_len too small");
    }
    {
        std::vector<uint16_t> lens = x.lens;
        lens[0] = (uint16_t)(lens[0] + 1);
        ReplayBuildInput in = x.in;
        in.frame_lens = lens.data();
        ExpectBuildReject(in, "frame_len too big");
    }
    {
        std::vector<std::vector<uint8_t>> payloads = x.payloads;
        PutU32(payloads[1], 0, 105);
        std::vector<const uint8_t*> ptrs = x.ptrs;
        ptrs[1] = payloads[1].data();
        ReplayBuildInput in = x.in;
        in.frames = ptrs.data();
        ExpectBuildReject(in, "frame tick mismatch");
    }
    {
        std::vector<std::vector<uint8_t>> payloads = x.payloads;
        payloads[1][4] = 3;
        std::vector<const uint8_t*> ptrs = x.ptrs;
        ptrs[1] = payloads[1].data();
        ReplayBuildInput in = x.in;
        in.frames = ptrs.data();
        ExpectBuildReject(in, "frame payload n mismatch");
    }
    {
        ReplayBuildInput in = x.in;
        in.events = nullptr;
        ExpectBuildReject(in, "events == nullptr with event_count > 0");
    }
    {
        ReplayRosterEntry roster[TKR_MAX_KARTS];
        memcpy(roster, x.roster, sizeof roster);
        roster[0].animal.len = 0;
        ReplayBuildInput in = x.in;
        in.roster = roster;
        ExpectBuildReject(in, "roster animal_len == 0");
    }
    {
        ReplayRosterEntry roster[TKR_MAX_KARTS];
        memcpy(roster, x.roster, sizeof roster);
        roster[0].animal.len = 33;
        ReplayBuildInput in = x.in;
        in.roster = roster;
        ExpectBuildReject(in, "roster animal_len > 32");
    }
    {
        ReplayRosterEntry roster[TKR_MAX_KARTS];
        memcpy(roster, x.roster, sizeof roster);
        roster[0].name.len = 65;
        ReplayBuildInput in = x.in;
        in.roster = roster;
        ExpectBuildReject(in, "roster name_len > 64");
    }
    {
        /* events == NULL + event_count == 0 合法 */
        ReplayBuildInput in = x.in;
        in.events = nullptr;
        in.event_count = 0;
        memset(err, 0, sizeof err);
        int n = replay_build(&in, buf.data(), (int)buf.size(), err, sizeof err);
        ASSERT_GT(n, 0) << err;
        ReplayMeta meta = {};
        ASSERT_EQ(1, replay_parse(buf.data(), n, &meta, err, sizeof err)) << err;
        EXPECT_EQ(0u, meta.event_count);
        EXPECT_EQ(103u, meta.end_tick);
    }
}
