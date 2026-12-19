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

// 从 golden.json 中取 section（header/input/snapshot）下的 "hex" 字符串，转成字节数组（忽略空白）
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
    ASSERT_EQ(30, (int)sizeof(SnapshotKart));  // v2 快照单车线宽
    ASSERT_EQ(2, TC_VERSION);

    SnapshotKart k = {};
    k.id = 1; k.x = 1.5f; k.y = 0.f; k.z = -2.0f; k.yaw = 0.5f; k.speed = 3.0f; k.last_input_tick = 6;
    k.laps_done = 1; k.rank = 2; k.drift_state = 1; k.flags = 1; k.drift_charge = 128;
    uint8_t buf[64] = {};
    int n = tc_encode_snapshot(buf, (int)sizeof buf, 7, &k, 1);
    ASSERT_EQ(35, n);  // 5 + 30
    expect_bytes(golden_hex(json, "snapshot"), buf, n);

    uint32_t tick = 0;
    int cnt = 0;
    SnapshotKart out = {};
    ASSERT_EQ(n, tc_decode_snapshot(buf, n, &tick, &out, &cnt));
    EXPECT_EQ(7u, tick);
    EXPECT_EQ(1, cnt);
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

    EXPECT_EQ(-1, tc_encode_snapshot(buf, 34, 7, &k, 1));  // 缓冲不足
}
