#include <gtest/gtest.h>
#include <fstream>
#include <sstream>
#include <string>
#include <vector>
#include <cstring>
#include "simcore/protocol.h"
#include "simcore/sim.h"

#ifndef GOLDEN_JSON
#error "GOLDEN_JSON not defined (由 CMake 注入 golden.json 绝对路径)"
#endif

static std::string slurp(const char* path) {
    std::ifstream f(path, std::ios::binary);
    if (!f) { ADD_FAILURE() << "cannot open " << path; return {}; }
    std::ostringstream ss; ss << f.rdbuf();
    return ss.str();
}

// 从 golden.json 中取 section（header/input/snapshot/event）下的 "hex" 字符串，转成字节数组（忽略空白）
static std::vector<uint8_t> golden_hex(const std::string& json, const std::string& section) {
    auto sec = json.find("\"" + section + "\"");
    EXPECT_NE(sec, std::string::npos) << "section " << section;
    auto hexkey = json.find("\"hex\"", sec);
    EXPECT_NE(hexkey, std::string::npos) << "hex key in " << section;
    auto q1 = json.find('"', hexkey + 5);
    auto q2 = json.find('"', q1 + 1);
    EXPECT_TRUE(q1 != std::string::npos && q2 != std::string::npos) << section;
    std::string h = json.substr(q1 + 1, q2 - q1 - 1);
    std::vector<uint8_t> out;
    auto nib = [](char c) -> int {
        if (c >= '0' && c <= '9') return c - '0';
        if (c >= 'a' && c <= 'f') return c - 'a' + 10;
        if (c >= 'A' && c <= 'F') return c - 'A' + 10;
        return -1;
    };
    int hi = -1;
    for (char c : h) {
        if (c == ' ' || c == '\n' || c == '\r' || c == '\t') continue;
        int v = nib(c);
        if (v < 0) { ADD_FAILURE() << "bad hex char"; return {}; }
        if (hi < 0) hi = v;
        else { out.push_back((uint8_t)((hi << 4) | v)); hi = -1; }
    }
    EXPECT_EQ(hi, -1) << "odd hex digits";
    return out;
}

static void expect_bytes(const std::vector<uint8_t>& expect, const uint8_t* got, int got_len) {
    ASSERT_GE(got_len, 0);
    ASSERT_EQ((int)expect.size(), got_len);
    for (size_t i = 0; i < expect.size(); ++i) {
        SCOPED_TRACE(::testing::Message() << "byte " << i);
        EXPECT_EQ((int)expect[i], (int)got[i]);
    }
}

TEST(Protocol, HeaderGolden) {
    const std::string json = slurp(GOLDEN_JSON);
    ASSERT_FALSE(json.empty());
    ASSERT_EQ(4, TC_VERSION);

    uint8_t buf[64] = {};
    int n = tc_encode_header(buf, (int)sizeof buf, TC_CH_UNRELIABLE, 1, 0, 0xDEADBEEFu);
    expect_bytes(golden_hex(json, "header"), buf, n);

    uint8_t ch = 9;
    uint32_t seq = 0, ack = 1, tok = 0;
    ASSERT_EQ(16, tc_decode_header(buf, n, &ch, &seq, &ack, &tok));
    EXPECT_EQ(TC_CH_UNRELIABLE, ch);
    EXPECT_EQ(1u, seq);
    EXPECT_EQ(0u, ack);
    EXPECT_EQ(0xDEADBEEFu, tok);

    buf[0] ^= 0xFF;  // 破坏 magic，应拒绝
    EXPECT_EQ(-1, tc_decode_header(buf, n, &ch, &seq, &ack, &tok));
    EXPECT_EQ(-1, tc_encode_header(buf, 15, 0, 0, 0, 0));  // 缓冲不足

    // 旧版本包头（ver=TC_VERSION-1）应被拒绝
    buf[0] ^= 0xFF;
    buf[2] = TC_VERSION - 1;
    EXPECT_EQ(-1, tc_decode_header(buf, n, &ch, &seq, &ack, &tok));
}

TEST(Protocol, InputGolden) {
    const std::string json = slurp(GOLDEN_JSON);
    ASSERT_FALSE(json.empty());

    uint32_t ticks[1] = {10};
    int8_t steer[1] = {-127};
    uint8_t throttle[1] = {255}, brake[1] = {0}, buttons[1] = {1};
    uint8_t buf[64] = {};
    int n = tc_encode_input(buf, (int)sizeof buf, ticks, steer, throttle, brake, buttons, 1);
    expect_bytes(golden_hex(json, "input"), buf, n);

    uint32_t dticks[1] = {};
    int8_t dsteer[1] = {};
    uint8_t dthr[1] = {}, dbrk[1] = {}, dbtn[1] = {};
    int cnt = 0;
    ASSERT_EQ(n, tc_decode_input(buf, n, dticks, dsteer, dthr, dbrk, dbtn, &cnt));
    EXPECT_EQ(1, cnt);
    EXPECT_EQ(10u, dticks[0]);
    EXPECT_EQ(-127, (int)dsteer[0]);
    EXPECT_EQ(255, (int)dthr[0]);
    EXPECT_EQ(0, (int)dbrk[0]);
    EXPECT_EQ(1, (int)dbtn[0]);
}

TEST(Protocol, SnapshotGolden) {
    const std::string json = slurp(GOLDEN_JSON);
    ASSERT_FALSE(json.empty());
    ASSERT_EQ(72, (int)sizeof(KartState));     // 模拟态 72B（S3 增道具槽/打转/减速），不上线
    ASSERT_EQ(13, (int)sizeof(KartInput));
    ASSERT_EQ(108, (int)sizeof(Tuning));       // 27 × f32
    ASSERT_EQ(31, (int)sizeof(SnapshotKart));  // v3 快照单车线宽（S2 30B + item）
    ASSERT_EQ(14, (int)sizeof(SnapshotMissile));
    ASSERT_EQ(10, (int)sizeof(SnapshotBanana));
    ASSERT_EQ(12, (int)sizeof(TcEvent));
    ASSERT_EQ(31, TC_KART_WIRE_SIZE);
    ASSERT_EQ(14, TC_MISSILE_WIRE_SIZE);
    ASSERT_EQ(10, TC_BANANA_WIRE_SIZE);
    ASSERT_EQ(12, TC_EVENT_SIZE);
    ASSERT_EQ(1, TC_EVT_ITEM_GET);
    ASSERT_EQ(2, TC_EVT_ITEM_USE);
    ASSERT_EQ(3, TC_EVT_HIT);
    ASSERT_EQ(16, TC_ITEM_MAX_BOXES);
    ASSERT_EQ(8, TC_ITEM_MAX_MISSILES);
    ASSERT_EQ(8, TC_ITEM_MAX_BANANAS);

    SnapshotKart k = {};
    k.id = 1; k.x = 1.5f; k.y = 0.f; k.z = -2.0f; k.yaw = 0.5f; k.speed = 3.0f; k.last_input_tick = 6;
    k.laps_done = 1; k.rank = 2; k.drift_state = 1; k.flags = 1; k.drift_charge = 128; k.item = 2;
    SnapshotMissile m = {};
    m.id = 7; m.owner = 0; m.x = 4.0f; m.z = 5.0f; m.yaw = 1.25f;
    SnapshotBanana b = {};
    b.id = 8; b.owner = 1; b.x = -3.0f; b.z = 2.5f;

    uint8_t buf[128] = {};
    int n = tc_encode_snapshot(buf, (int)sizeof buf, 7, &k, 1, 5, &m, 1, &b, 1);
    ASSERT_EQ(64, n);  // 5 + 31 + 2 + 1 + 14 + 1 + 10
    expect_bytes(golden_hex(json, "snapshot"), buf, n);

    uint32_t tick = 0;
    int cnt = 4, nm = 8, nb = 8;
    SnapshotKart out = {};
    SnapshotMissile om = {};
    SnapshotBanana ob = {};
    uint16_t mask = 0;
    ASSERT_EQ(n, tc_decode_snapshot(buf, n, &tick, &out, &cnt, &mask, &om, &nm, &ob, &nb));
    EXPECT_EQ(7u, tick);
    EXPECT_EQ(1, cnt);
    EXPECT_EQ(5, (int)mask);
    EXPECT_EQ(1, nm);
    EXPECT_EQ(1, nb);
    EXPECT_EQ(1, (int)out.id);
    EXPECT_FLOAT_EQ(1.5f, out.x);
    EXPECT_FLOAT_EQ(0.f, out.y);
    EXPECT_FLOAT_EQ(-2.0f, out.z);
    EXPECT_FLOAT_EQ(0.5f, out.yaw);
    EXPECT_FLOAT_EQ(3.0f, out.speed);
    EXPECT_EQ(6u, out.last_input_tick);
    EXPECT_EQ(1, (int)out.laps_done);
    EXPECT_EQ(2, (int)out.rank);
    EXPECT_EQ(1, (int)out.drift_state);
    EXPECT_EQ(1, (int)out.flags);
    EXPECT_EQ(128, (int)out.drift_charge);
    EXPECT_EQ(2, (int)out.item);
    EXPECT_EQ(7, (int)om.id);
    EXPECT_EQ(0, (int)om.owner);
    EXPECT_FLOAT_EQ(4.0f, om.x);
    EXPECT_FLOAT_EQ(5.0f, om.z);
    EXPECT_FLOAT_EQ(1.25f, om.yaw);
    EXPECT_EQ(8, (int)ob.id);
    EXPECT_EQ(1, (int)ob.owner);
    EXPECT_FLOAT_EQ(-3.0f, ob.x);
    EXPECT_FLOAT_EQ(2.5f, ob.z);

    // len > need 也接受，返回消耗的 need
    uint8_t big[80] = {};
    std::memcpy(big, buf, n);
    cnt = 4; nm = 8; nb = 8;
    ASSERT_EQ(n, tc_decode_snapshot(big, n + 5, &tick, &out, &cnt, &mask, &om, &nm, &ob, &nb));
    EXPECT_EQ(7u, tick);

    // 长度不足
    cnt = 4; nm = 8; nb = 8;
    EXPECT_EQ(-1, tc_decode_snapshot(buf, n - 1, &tick, &out, &cnt, &mask, &om, &nm, &ob, &nb));
    // 缓冲不足
    EXPECT_EQ(-1, tc_encode_snapshot(buf, n - 1, 7, &k, 1, 5, &m, 1, &b, 1));
}

TEST(Protocol, SnapshotEmptyAndZeroCounts) {
    SnapshotKart dummyK = {};
    SnapshotMissile dummyM = {};
    SnapshotBanana dummyB = {};
    uint8_t buf[64] = {};
    int n = tc_encode_snapshot(buf, (int)sizeof buf, 123, &dummyK, 0, 0xABCD, &dummyM, 0, &dummyB, 0);
    ASSERT_EQ(9, n);  // 5 + 2 + 1 + 1
    const uint8_t expect[9] = {0x7b, 0, 0, 0, 0, 0xcd, 0xab, 0, 0};
    for (int i = 0; i < n; ++i) EXPECT_EQ((int)expect[i], (int)buf[i]) << "byte " << i;

    uint32_t tick = 0;
    int cnt = 0, nm = 0, nb = 0;
    SnapshotKart out = {};
    SnapshotMissile om = {};
    SnapshotBanana ob = {};
    uint16_t mask = 0;
    ASSERT_EQ(n, tc_decode_snapshot(buf, n, &tick, &out, &cnt, &mask, &om, &nm, &ob, &nb));
    EXPECT_EQ(123u, tick);
    EXPECT_EQ(0, cnt);
    EXPECT_EQ(0, nm);
    EXPECT_EQ(0, nb);
    EXPECT_EQ(0xABCD, (int)mask);

    // 解码：n_missiles > 8 / n_bananas > 8 拒绝
    uint8_t bad_m[16] = {};
    std::memcpy(bad_m, buf, 7);
    bad_m[7] = 9;
    EXPECT_EQ(-1, tc_decode_snapshot(bad_m, 9, &tick, &out, &cnt, &mask, &om, &nm, &ob, &nb));
    uint8_t bad_b[16] = {};
    std::memcpy(bad_b, buf, 8);
    bad_b[8] = 9;
    EXPECT_EQ(-1, tc_decode_snapshot(bad_b, 9, &tick, &out, &cnt, &mask, &om, &nm, &ob, &nb));
}

TEST(Protocol, SnapshotInvalidAndLimits) {
    SnapshotKart k = {};
    SnapshotMissile m = {};
    SnapshotBanana b = {};
    uint8_t buf[128] = {};

    EXPECT_EQ(-1, tc_encode_snapshot(nullptr, 64, 1, &k, 1, 0, &m, 0, &b, 0));
    EXPECT_EQ(-1, tc_encode_snapshot(buf, 64, 1, nullptr, 1, 0, &m, 0, &b, 0));
    EXPECT_EQ(-1, tc_encode_snapshot(buf, 64, 1, &k, 1, 0, nullptr, 0, &b, 0));
    EXPECT_EQ(-1, tc_encode_snapshot(buf, 64, 1, &k, 1, 0, &m, 0, nullptr, 0));
    EXPECT_EQ(-1, tc_encode_snapshot(buf, 64, 1, &k, -1, 0, &m, 0, &b, 0));
    EXPECT_EQ(-1, tc_encode_snapshot(buf, 64, 1, &k, 1, 0, &m, TC_ITEM_MAX_MISSILES + 1, &b, 0));
    EXPECT_EQ(-1, tc_encode_snapshot(buf, 64, 1, &k, 1, 0, &m, 0, &b, TC_ITEM_MAX_BANANAS + 1));

    int n = tc_encode_snapshot(buf, (int)sizeof buf, 7, &k, 1, 5, &m, 1, &b, 1);
    ASSERT_GT(n, 0);
    uint32_t tick = 0;
    SnapshotKart out = {};
    SnapshotMissile om = {};
    SnapshotBanana ob = {};
    uint16_t mask = 0;

    // 空指针
    int cnt = 1, nm = 1, nb = 1;
    EXPECT_EQ(-1, tc_decode_snapshot(nullptr, n, &tick, &out, &cnt, &mask, &om, &nm, &ob, &nb));
    EXPECT_EQ(-1, tc_decode_snapshot(buf, n, &tick, nullptr, &cnt, &mask, &om, &nm, &ob, &nb));
    EXPECT_EQ(-1, tc_decode_snapshot(buf, n, &tick, &out, nullptr, &mask, &om, &nm, &ob, &nb));
    EXPECT_EQ(-1, tc_decode_snapshot(buf, n, &tick, &out, &cnt, nullptr, &om, &nm, &ob, &nb));
    EXPECT_EQ(-1, tc_decode_snapshot(buf, n, &tick, &out, &cnt, &mask, nullptr, &nm, &ob, &nb));
    EXPECT_EQ(-1, tc_decode_snapshot(buf, n, &tick, &out, &cnt, &mask, &om, nullptr, &ob, &nb));
    EXPECT_EQ(-1, tc_decode_snapshot(buf, n, &tick, &out, &cnt, &mask, &om, &nm, nullptr, &nb));
    EXPECT_EQ(-1, tc_decode_snapshot(buf, n, &tick, &out, &cnt, &mask, &om, &nm, &ob, nullptr));
    // 容量不足（入口容量 < 实际数量）
    cnt = 0; nm = 1; nb = 1;
    EXPECT_EQ(-1, tc_decode_snapshot(buf, n, &tick, &out, &cnt, &mask, &om, &nm, &ob, &nb));
    cnt = 1; nm = 0; nb = 1;
    EXPECT_EQ(-1, tc_decode_snapshot(buf, n, &tick, &out, &cnt, &mask, &om, &nm, &ob, &nb));
    cnt = 1; nm = 1; nb = 0;
    EXPECT_EQ(-1, tc_decode_snapshot(buf, n, &tick, &out, &cnt, &mask, &om, &nm, &ob, &nb));
    // 入口容量 > 8 非法
    cnt = 1; nm = 9; nb = 1;
    EXPECT_EQ(-1, tc_decode_snapshot(buf, n, &tick, &out, &cnt, &mask, &om, &nm, &ob, &nb));
    cnt = 1; nm = 1; nb = 9;
    EXPECT_EQ(-1, tc_decode_snapshot(buf, n, &tick, &out, &cnt, &mask, &om, &nm, &ob, &nb));
    // 长度不足 5
    cnt = 1; nm = 1; nb = 1;
    EXPECT_EQ(-1, tc_decode_snapshot(buf, 4, &tick, &out, &cnt, &mask, &om, &nm, &ob, &nb));
}

TEST(Protocol, EventGolden) {
    const std::string json = slurp(GOLDEN_JSON);
    ASSERT_FALSE(json.empty());

    TcEvent ev = {};
    ev.type = 2; ev.a = 2; ev.b = 7; ev.c = 0; ev.seq = 9; ev.tick = 42; ev.slot = 1; ev.pad = 0;
    uint8_t buf[32] = {};
    int n = tc_encode_event(buf, (int)sizeof buf, &ev);
    ASSERT_EQ(12, n);
    expect_bytes(golden_hex(json, "event"), buf, n);

    TcEvent out = {};
    ASSERT_EQ(12, tc_decode_event(buf, n, &out));
    EXPECT_EQ(2, (int)out.type);
    EXPECT_EQ(2, (int)out.a);
    EXPECT_EQ(7, (int)out.b);
    EXPECT_EQ(0, (int)out.c);
    EXPECT_EQ(9, (int)out.seq);
    EXPECT_EQ(42u, out.tick);
    EXPECT_EQ(1, (int)out.slot);
    EXPECT_EQ(0, (int)out.pad);

    // 长度不足/缓冲不足/空指针
    EXPECT_EQ(-1, tc_decode_event(buf, 11, &out));
    EXPECT_EQ(-1, tc_decode_event(nullptr, 12, &out));
    EXPECT_EQ(-1, tc_decode_event(buf, 12, nullptr));
    EXPECT_EQ(-1, tc_encode_event(buf, 11, &ev));
    EXPECT_EQ(-1, tc_encode_event(nullptr, 12, &ev));
    EXPECT_EQ(-1, tc_encode_event(buf, 12, nullptr));

    // len > 12 返回 12
    uint8_t big[20] = {};
    std::memcpy(big, buf, 12);
    out = {};
    ASSERT_EQ(12, tc_decode_event(big, 20, &out));
    EXPECT_EQ(9, (int)out.seq);

    // 小端字段多字节往返（seq u16 / tick u32）
    TcEvent ev2 = {3, 2, 1, 9, 0x1234, 0x11223344u, 3, 0};
    n = tc_encode_event(buf, (int)sizeof buf, &ev2);
    ASSERT_EQ(12, n);
    EXPECT_EQ(0x34, (int)buf[4]);
    EXPECT_EQ(0x12, (int)buf[5]);
    EXPECT_EQ(0x44, (int)buf[6]);
    EXPECT_EQ(0x11, (int)buf[9]);
    out = {};
    ASSERT_EQ(12, tc_decode_event(buf, n, &out));
    EXPECT_EQ(3, (int)out.type);
    EXPECT_EQ(2, (int)out.a);
    EXPECT_EQ(1, (int)out.b);
    EXPECT_EQ(9, (int)out.c);
    EXPECT_EQ(0x1234, (int)out.seq);
    EXPECT_EQ(0x11223344u, out.tick);
    EXPECT_EQ(3, (int)out.slot);
    EXPECT_EQ(0, (int)out.pad);
}
