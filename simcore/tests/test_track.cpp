#include <gtest/gtest.h>
#include "simcore/track.h"
#include <cmath>
#include <cstring>
#include <vector>

namespace {

struct RectTrack {
    std::vector<uint8_t> blob;
};

TrackHeader& Hdr(std::vector<uint8_t>& b) { return *reinterpret_cast<TrackHeader*>(b.data()); }
TrackPoint* Pts(std::vector<uint8_t>& b) { return reinterpret_cast<TrackPoint*>(b.data() + TC_TRACK_HEADER_SIZE); }
int BlobLen(const RectTrack& rt) { return (int)rt.blob.size(); }

// 4m x 6m 矩形： (0,0)→(0,6)→(4,6)→(4,0)→(0,0)，周长 20m，N=40，步长 0.5m
RectTrack MakeRectTrack(float road_width) {
    const float dx[4] = {0.f, 1.f, 0.f, -1.f};
    const float dz[4] = {1.f, 0.f, -1.f, 0.f};
    const float edge_len[4] = {6.f, 4.f, 6.f, 4.f};
    const int n = 40;
    RectTrack rt;
    rt.blob.assign(TC_TRACK_HEADER_SIZE + n * TC_TRACK_POINT_SIZE, 0);
    TrackHeader h{};
    h.magic = TC_TRACK_MAGIC;
    h.version = TC_TRACK_VERSION;
    h.reserved = 0;
    h.point_count = (uint32_t)n;
    h.checkpoint_count = TC_TRACK_CHECKPOINTS;
    h.length = 20.f;
    h.road_width = road_width;
    std::memcpy(rt.blob.data(), &h, sizeof(h));
    TrackPoint* pts = reinterpret_cast<TrackPoint*>(rt.blob.data() + TC_TRACK_HEADER_SIZE);
    float px = 0.f, pz = 0.f, s = 0.f;
    int e = 0;
    float et = 0.f;
    for (int i = 0; i < n; ++i) {
        pts[i].x = px;
        pts[i].z = pz;
        pts[i].s = s;
        float remain = 0.5f;
        while (remain > 1e-6f) {
            float left = edge_len[e] - et;
            float step = remain < left ? remain : left;
            px += dx[e] * step;
            pz += dz[e] * step;
            et += step;
            s += step;
            remain -= step;
            if (et >= edge_len[e] - 1e-6f) {
                et = 0.f;
                e = (e + 1) % 4;
            }
        }
    }
    return rt;
}

void PointAt(float s_m, float* x, float* z) {
    if (s_m < 6.f) { *x = 0.f; *z = s_m; }
    else if (s_m < 10.f) { *x = s_m - 6.f; *z = 6.f; }
    else if (s_m < 16.f) { *x = 4.f; *z = 6.f - (s_m - 10.f); }
    else { *x = 4.f - (s_m - 16.f); *z = 0.f; }
}

tc_track_step Step(const RectTrack& rt, float prev_x, float prev_z, float new_x, float new_z,
                   float prev_s, int prev_seg, uint8_t next_cp, uint8_t laps) {
    tc_track_step out{};
    int rc = tc_track_advance(rt.blob.data(), BlobLen(rt), 1.f / 30.f, 30.f, 1.3f,
                              prev_x, prev_z, new_x, new_z, prev_s, prev_seg, next_cp, laps, &out);
    EXPECT_EQ(rc, 0);
    return out;
}

}  // namespace

TEST(Track, ValidateRectOkAndErrors) {
    RectTrack rt = MakeRectTrack(4.f);
    EXPECT_EQ(tc_track_validate(rt.blob.data(), BlobLen(rt)), 0);
    EXPECT_EQ(tc_track_validate(nullptr, 100), -1);
    EXPECT_EQ(tc_track_validate(rt.blob.data(), 12), -1);

    { auto b = rt.blob; Hdr(b).magic = 0x12345678u; EXPECT_EQ(tc_track_validate(b.data(), (int)b.size()), -2); }
    { auto b = rt.blob; Hdr(b).version = 2; EXPECT_EQ(tc_track_validate(b.data(), (int)b.size()), -2); }
    { auto b = rt.blob; Hdr(b).checkpoint_count = 4; EXPECT_EQ(tc_track_validate(b.data(), (int)b.size()), -2); }
    { auto b = rt.blob; Hdr(b).point_count = 39; EXPECT_EQ(tc_track_validate(b.data(), (int)b.size()), -3); }
    { auto b = rt.blob; b.resize(TC_TRACK_HEADER_SIZE + 8 * TC_TRACK_POINT_SIZE); Hdr(b).point_count = 8; EXPECT_EQ(tc_track_validate(b.data(), (int)b.size()), -3); }
    { auto b = rt.blob; Pts(b)[5].s = Pts(b)[4].s; EXPECT_EQ(tc_track_validate(b.data(), (int)b.size()), -4); }
    { auto b = rt.blob; Pts(b)[0].s = 0.1f; EXPECT_EQ(tc_track_validate(b.data(), (int)b.size()), -4); }
    { auto b = rt.blob; Pts(b)[10].z += 0.03f; EXPECT_EQ(tc_track_validate(b.data(), (int)b.size()), -5); }
    { auto b = rt.blob; Hdr(b).length = 20.15f; EXPECT_EQ(tc_track_validate(b.data(), (int)b.size()), -6); }
}

TEST(Track, Tangent) {
    RectTrack rt = MakeRectTrack(4.f);
    float tx = 0.f, tz = 0.f;
    EXPECT_EQ(tc_track_tangent(rt.blob.data(), BlobLen(rt), 0, &tx, &tz), 0);
    EXPECT_NEAR(tx, 0.f, 1e-5f);
    EXPECT_NEAR(tz, 1.f, 1e-5f);
    EXPECT_EQ(tc_track_tangent(rt.blob.data(), BlobLen(rt), 32, &tx, &tz), 0);
    EXPECT_NEAR(tx, -1.f, 1e-5f);
    EXPECT_NEAR(tz, 0.f, 1e-5f);
    EXPECT_LT(tc_track_tangent(rt.blob.data(), BlobLen(rt), 40, &tx, &tz), 0);
    EXPECT_LT(tc_track_tangent(rt.blob.data(), BlobLen(rt), -1, &tx, &tz), 0);
}

TEST(Track, ProjectLateralAndArc) {
    RectTrack rt = MakeRectTrack(4.f);
    // 边 0 上 (1,1)：中心线 (0,1)=pts[2]，seg1 末与 seg2 首等距 → 取靠前段 1，s=1/20=0.05
    tc_projection p = tc_track_project(rt.blob.data(), BlobLen(rt), 1.f, 1.f, TC_TRACK_NO_SEG);
    EXPECT_EQ(p.seg, 1);
    EXPECT_NEAR(p.s, 0.05f, 1e-4f);
    EXPECT_NEAR(p.lateral, 1.f, 1e-4f);
    EXPECT_NEAR(p.cx, 0.f, 1e-4f);
    EXPECT_NEAR(p.cz, 1.f, 1e-4f);

    // 左侧(-x)偏 1m → lateral=-1；带 hint 局部窗口（等距同样取靠前段 1）
    tc_projection pl = tc_track_project(rt.blob.data(), BlobLen(rt), -1.f, 1.f, 2);
    EXPECT_EQ(pl.seg, 1);
    EXPECT_NEAR(pl.lateral, -1.f, 1e-4f);

    // 边 1 上 (2.2,5)：中心线 (2.2,6) 在 seg16，下方为右正 lateral=+1，s=8.2/20=0.41
    tc_projection p2 = tc_track_project(rt.blob.data(), BlobLen(rt), 2.2f, 5.f, 15);
    EXPECT_EQ(p2.seg, 16);
    EXPECT_NEAR(p2.s, 0.41f, 1e-4f);
    EXPECT_NEAR(p2.lateral, 1.f, 1e-4f);
    EXPECT_NEAR(p2.cx, 2.2f, 1e-4f);
    EXPECT_NEAR(p2.cz, 6.f, 1e-4f);

    // 顶点 (0,6)：seg11 末与 seg12 首等距 → 取靠前段 11，s=6/20=0.3
    tc_projection pv = tc_track_project(rt.blob.data(), BlobLen(rt), 0.f, 6.f, TC_TRACK_NO_SEG);
    EXPECT_EQ(pv.seg, 11);
    EXPECT_NEAR(pv.s, 0.3f, 1e-4f);
    EXPECT_NEAR(pv.lateral, 0.f, 1e-4f);
}

TEST(Track, ProjectLocalWindowFallbackToGlobal) {
    // road_width=1：hint=2 局部窗口最近点距离 2.2m > 2*1 → 回退全局找到 seg16
    RectTrack rt = MakeRectTrack(1.f);
    tc_projection p = tc_track_project(rt.blob.data(), BlobLen(rt), 2.2f, 5.f, 2);
    EXPECT_EQ(p.seg, 16);
    EXPECT_NEAR(p.s, 0.41f, 1e-4f);
    EXPECT_NEAR(p.lateral, 1.f, 1e-4f);

    // road_width=4：阈值 8m 不触发兜底，结果停在局部窗口内 seg9（证明窗口生效）
    RectTrack wide = MakeRectTrack(4.f);
    tc_projection pw = tc_track_project(wide.blob.data(), BlobLen(wide), 2.2f, 5.f, 2);
    EXPECT_EQ(pw.seg, 9);

    // 0xFFFF 等价全局搜索
    tc_projection pg = tc_track_project(rt.blob.data(), BlobLen(rt), 2.2f, 5.f, TC_TRACK_NO_SEG);
    EXPECT_EQ(pg.seg, 16);
    EXPECT_NEAR(pg.s, 0.41f, 1e-4f);
}

TEST(Track, AdvanceLapsAndCheckpointsInOrder) {
    RectTrack rt = MakeRectTrack(4.f);
    // 首帧 prev_seg=0xFFFF：只初始化投影
    tc_track_step st = Step(rt, 0.f, 0.f, 0.f, 0.f, 0.f, TC_TRACK_NO_SEG, 1, 0);
    EXPECT_EQ(st.teleported, 0);
    EXPECT_EQ(st.lap_completed, 0);
    EXPECT_EQ(st.seg, 0);
    EXPECT_NEAR(st.s, 0.f, 1e-5f);
    EXPECT_EQ((int)st.next_cp, 1);
    EXPECT_EQ((int)st.laps_done, 0);

    // 沿中心线每步 0.25m 前进 2 圈（80 步/圈）；检查点 1..8 均分 1/8
    float px = 0.f, pz = 0.f;
    for (int lap = 0; lap < 2; ++lap) {
        for (int i = 1; i <= 80; ++i) {
            float s_new_m = i * 0.25f;
            bool wrap = (i == 80);
            float nx = 0.f, nz = 0.f;
            if (!wrap) PointAt(s_new_m, &nx, &nz);
            st = Step(rt, px, pz, nx, nz, st.s, st.seg, st.next_cp, st.laps_done);
            px = nx;
            pz = nz;
            EXPECT_EQ(st.teleported, 0);
            if (wrap) {
                EXPECT_EQ(st.lap_completed, 1);
                EXPECT_EQ((int)st.laps_done, lap + 1);
                EXPECT_EQ((int)st.next_cp, 1);
            } else {
                EXPECT_EQ(st.lap_completed, 0);
                EXPECT_EQ((int)st.laps_done, lap);
                int expect_cp = (int)std::floor((s_new_m / 20.f) * 8.f) + 1;
                if (expect_cp > 8) expect_cp = 8;
                EXPECT_EQ((int)st.next_cp, expect_cp) << "s_m=" << s_new_m;
            }
        }
    }
}

TEST(Track, AdvanceCrossLineNeedsAllCheckpoints) {
    RectTrack rt = MakeRectTrack(4.f);
    // (1,0) 在 s=19m → 0.95；正向跨线到 (0,0.25) s=0.0125（|ds|*20=1.25m 未触发瞬移）
    tc_projection p = tc_track_project(rt.blob.data(), BlobLen(rt), 1.f, 0.f, TC_TRACK_NO_SEG);
    EXPECT_NEAR(p.s, 0.95f, 1e-4f);

    // next_cp=3（缺检查点）跨线：不加圈，next_cp 重置 1
    tc_track_step miss = Step(rt, 1.f, 0.f, 0.f, 0.25f, p.s, p.seg, 3, 1);
    EXPECT_EQ(miss.teleported, 0);
    EXPECT_EQ(miss.lap_completed, 0);
    EXPECT_EQ((int)miss.laps_done, 1);
    EXPECT_EQ((int)miss.next_cp, 1);
    EXPECT_NEAR(miss.s, 0.0125f, 1e-4f);

    // next_cp=8（1..7 均已通过）跨线：加圈，next_cp 回到 1
    tc_track_step ok = Step(rt, 1.f, 0.f, 0.f, 0.25f, p.s, p.seg, 8, 1);
    EXPECT_EQ(ok.lap_completed, 1);
    EXPECT_EQ((int)ok.laps_done, 2);
    EXPECT_EQ((int)ok.next_cp, 1);
    EXPECT_NEAR(ok.s, 0.0125f, 1e-4f);
}

TEST(Track, AdvanceReverseCrossLineNoLap) {
    RectTrack rt = MakeRectTrack(4.f);
    // 从 s=0.0125 (0,0.25) 倒退跨线到 s=0.9875 (0.25,0)：ds<0 不加圈、不推进/不撤销检查点
    tc_projection p = tc_track_project(rt.blob.data(), BlobLen(rt), 0.f, 0.25f, TC_TRACK_NO_SEG);
    EXPECT_NEAR(p.s, 0.0125f, 1e-4f);
    tc_track_step st = Step(rt, 0.f, 0.25f, 0.25f, 0.f, p.s, p.seg, 1, 0);
    EXPECT_EQ(st.teleported, 0);
    EXPECT_EQ(st.lap_completed, 0);
    EXPECT_EQ((int)st.laps_done, 0);
    EXPECT_EQ((int)st.next_cp, 1);
    EXPECT_NEAR(st.s, 0.9875f, 1e-4f);
}

TEST(Track, AdvanceTeleportPullsBack) {
    RectTrack rt = MakeRectTrack(4.f);
    // 上一 tick 在 (0,2)（pts[4] 顶点，seg3 末/seg4 首等距取靠前段 seg3）s=0.1；
    // 本 tick 出现在 (4,6) s=0.5 → |ds|*20=8m > 1.95m → 回拉
    tc_projection p = tc_track_project(rt.blob.data(), BlobLen(rt), 0.f, 2.f, TC_TRACK_NO_SEG);
    EXPECT_NEAR(p.s, 0.1f, 1e-4f);
    EXPECT_EQ(p.seg, 3);
    tc_track_step st = Step(rt, 0.f, 2.f, 4.f, 6.f, p.s, p.seg, 5, 2);
    EXPECT_EQ(st.teleported, 1);
    EXPECT_EQ(st.lap_completed, 0);
    EXPECT_FLOAT_EQ(st.x, 0.f);
    EXPECT_FLOAT_EQ(st.z, 2.f);
    EXPECT_FLOAT_EQ(st.s, p.s);
    EXPECT_EQ(st.seg, 3);
    EXPECT_EQ((int)st.next_cp, 5);
    EXPECT_EQ((int)st.laps_done, 2);

    // 正常小步移动不回拉
    tc_track_step ok = Step(rt, 0.f, 2.f, 0.f, 2.25f, p.s, p.seg, 5, 2);
    EXPECT_EQ(ok.teleported, 0);
    EXPECT_FLOAT_EQ(ok.x, 0.f);
    EXPECT_FLOAT_EQ(ok.z, 2.25f);
    EXPECT_NEAR(ok.s, 0.1125f, 1e-4f);

    // 首帧 seg=0xFFFF 跳过瞬移：直接出现在 (4,6) 也只初始化（s=10/20=0.5）
    tc_track_step first = Step(rt, 0.f, 0.f, 4.f, 6.f, 0.f, TC_TRACK_NO_SEG, 1, 0);
    EXPECT_EQ(first.teleported, 0);
    EXPECT_NEAR(first.s, 0.5f, 1e-4f);
    EXPECT_FLOAT_EQ(first.x, 4.f);
    EXPECT_FLOAT_EQ(first.z, 6.f);
}
