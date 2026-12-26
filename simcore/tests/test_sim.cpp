#include <gtest/gtest.h>
#include "simcore/sim.h"
#include "simcore/track.h"
#include <cmath>
#include <cstddef>
#include <cstring>
#include <vector>

namespace {

std::vector<uint8_t> MakeSquareTrack(float road_width, float edge = 200.f) {
    const float dx[4] = {0.f, 1.f, 0.f, -1.f};
    const float dz[4] = {1.f, 0.f, -1.f, 0.f};
    const int per_side = (int)std::lround(edge / 0.5f);
    const int n = per_side * 4;
    std::vector<uint8_t> blob(TC_TRACK_HEADER_SIZE + n * TC_TRACK_POINT_SIZE, 0);
    TrackHeader h{};
    h.magic = TC_TRACK_MAGIC;
    h.version = TC_TRACK_VERSION;
    h.point_count = (uint32_t)n;
    h.checkpoint_count = TC_TRACK_CHECKPOINTS;
    h.length = edge * 4.f;
    h.road_width = road_width;
    std::memcpy(blob.data(), &h, sizeof(h));
    TrackPoint* pts = reinterpret_cast<TrackPoint*>(blob.data() + TC_TRACK_HEADER_SIZE);
    float px = 0.f, pz = 0.f;
    int side = 0, k = 0;
    for (int i = 0; i < n; ++i) {
        pts[i].x = px;
        pts[i].z = pz;
        pts[i].s = i * 0.5f;
        px += dx[side] * 0.5f;
        pz += dz[side] * 0.5f;
        k++;
        if (k == per_side) {
            k = 0;
            side++;
            if (side == 1) { px = 0.f; pz = edge; }
            else if (side == 2) { px = edge; pz = edge; }
            else if (side == 3) { px = edge; pz = 0.f; }
            else { px = 0.f; pz = 0.f; }
        }
    }
    return blob;
}

Tuning MakeTuning() {
    Tuning t{};
    t.MAX_SPEED = 30.f;
    t.ACCEL = 12.f;
    t.BRAKE = 20.f;
    t.DRAG = 1.5f;
    t.REVERSE_MAX_SPEED = 6.f;
    t.REVERSE_ACCEL = 6.f;
    t.OVERSPEED_DECEL = 12.f;
    t.TURN_RATE = 2.3f;
    t.GRIP_MIN = 0.4f;
    t.DRIFT_CHARGE_TIME = 1.2f;
    t.DRIFT_MIN_SPEED = 5.f;
    t.DRIFT_MIN_STEER = 0.2f;
    t.DRIFT_DECEL_START = 8.f;
    t.DRIFT_DECEL_END = 15.f;
    t.DRIFT_TURN_GAIN = 1.2f;
    t.BOOST_TIME = 1.5f;
    t.BOOST_MAX_SPEED_FACTOR = 1.3f;
    t.BOOST_ACCEL = 15.f;
    t.WALL_LOSS = 0.75f;
    t.WALL_COOLDOWN = 0.25f;
    t.CAR_RADIUS = 1.2f;
    t.CAR_LOSS = 0.85f;
    t.TURN_SPEED_FACTOR = 22.f / 30.f;
    t.DRIFT_SLIP_MAX = 0.70f;
    t.DRIFT_SLIP_BUILD = 6.f;
    t.DRIFT_SLIP_RECOVER = 18.f;
    t.DRIFT_COUNTER_GAIN = 0.4f;
    return t;
}

KartState MakeKart(float x, float z, float yaw, float speed, uint8_t id = 0) {
    KartState k{};
    k.id = id;
    k.x = x;
    k.y = 0.f;
    k.z = z;
    k.yaw = yaw;
    k.speed = speed;
    k.s = 0.f;
    k.laps_done = 0;
    k.next_cp = 1;
    k.rank = (uint8_t)(id + 1);
    k.drift_state = 0;
    k.flags = 0;
    k.seg = TC_TRACK_NO_SEG;
    k.item = 0;
    k.spin_t = 0.f;
    k.spin_rate = 0.f;
    k.slow_t = 0.f;
    k.slow_factor = 1.f;
    return k;
}

struct Sim1 {
    std::vector<uint8_t> track;
    Tuning tuning;
    KartState k;
    KartInput in;
    Sim1(const std::vector<uint8_t>& tr, KartState kart)
        : track(tr), tuning(MakeTuning()), k(kart), in{0.f, 0.f, 0.f, 0} {}
    void Step(int n = 1) {
        for (int i = 0; i < n; ++i) {
            ASSERT_EQ(sim_step(&k, 1, &in, track.data(), (int)track.size(), &tuning, 1.f / 30.f), 0);
        }
    }
};

}  // namespace

TEST(Vehicle, ThrottleAcceleratesAndCapsAt30) {
    auto track = MakeSquareTrack(500.f);
    Sim1 s(track, MakeKart(0.f, 0.f, 0.f, 0.f));
    s.in.throttle = 1.f;
    s.Step(30);
    EXPECT_NEAR(s.k.speed, 10.5f, 0.02f);  // 净加速 (12-1.5) m/s² × 1s
    EXPECT_GT(s.k.z, 5.0f);
    EXPECT_LT(s.k.z, 5.9f);
    EXPECT_NEAR(s.k.x, 0.f, 1e-4f);
    s.Step(90);  // 共 4s
    EXPECT_NEAR(s.k.speed, 30.f, 0.01f);
    EXPECT_EQ((int)s.k.drift_state, 0);
}

TEST(Vehicle, BrakeStopsThenReversesAndDragReturnsToZero) {
    auto track = MakeSquareTrack(500.f);
    // 刹车不倒退穿 0：speed=0.3 单 tick 刹车 → 0
    {
        Sim1 s(track, MakeKart(0.f, 0.f, 0.f, 0.3f));
        s.in.brake = 1.f;
        s.Step();
        EXPECT_FLOAT_EQ(s.k.speed, 0.f);
    }
    // 停稳后继续刹车进入倒车，极速 -6；松键 DRAG 回 0
    Sim1 s(track, MakeKart(0.f, 0.f, 0.f, 10.f));
    s.in.brake = 1.f;
    for (int i = 0; i < 60; ++i) {
        s.Step();
        EXPECT_GE(s.k.speed, -6.0001f);
    }
    EXPECT_NEAR(s.k.speed, -6.f, 0.01f);  // 倒车极速 = 前进的 20%
    EXPECT_LT(s.k.z, 0.f);                // yaw=0 前进 +z，倒车向 -z
    EXPECT_NE(s.k.flags & 4, 0);          // flags bit2 倒车
    s.in.brake = 0.f;
    s.Step(150);  // 松键 5s 自然阻力回 0 不穿 0
    EXPECT_FLOAT_EQ(s.k.speed, 0.f);
    EXPECT_EQ(s.k.flags & 4, 0);
    // 油门+刹车同按且 speed<=0：速度不变（不前进不倒车）
    {
        Sim1 b(track, MakeKart(0.f, 0.f, 0.f, 0.f));
        b.in.throttle = 1.f;
        b.in.brake = 1.f;
        b.Step(10);
        EXPECT_FLOAT_EQ(b.k.speed, 0.f);
    }
}

TEST(Vehicle, ReverseSteerSameDirection) {
    auto track = MakeSquareTrack(500.f);
    Sim1 s(track, MakeKart(0.f, 0.f, 0.f, -6.f));
    s.in.brake = 1.f;
    s.in.steer = 1.f;
    s.Step(15);
    EXPECT_GT(s.k.yaw, 0.05f);  // 倒车转向与前进同向（yaw 正向）
    EXPECT_NEAR(s.k.speed, -6.f, 0.01f);
    // 倒车不能进入漂移
    s.in.buttons = 1;
    s.Step(5);
    EXPECT_EQ((int)s.k.drift_state, 0);
    EXPECT_EQ(s.k.flags & 2, 0);
}

TEST(Vehicle, SteeringGripScalesWithSpeed) {
    auto track = MakeSquareTrack(500.f);
    // 高速不转向：speed=30 全油门保持 30
    {
        Sim1 s(track, MakeKart(0.f, 0.f, 0.f, 30.f));
        s.in.throttle = 1.f;
        s.Step();
        EXPECT_NEAR(s.k.speed, 30.f, 0.001f);
        EXPECT_NEAR(s.k.yaw, 0.f, 1e-6f);
    }
    // 低速：grip=GRIP_MIN=0.4 → yaw += 2.3*0.4/30
    {
        Sim1 s(track, MakeKart(0.f, 0.f, 0.f, 0.f));
        s.in.steer = 1.f;
        s.Step();
        EXPECT_NEAR(s.k.speed, 0.f, 1e-5f);
        EXPECT_NEAR(s.k.yaw, 2.3f * 0.4f / 30.f, 1e-4f);
    }
}

TEST(Vehicle, TurnSpeedCapOnlyReducesInNormalState) {
    auto track = MakeSquareTrack(500.f);
    // 普通态满打转向：极速上限 30→22（单 tick 29.6，继而落到 22）
    {
        Sim1 s(track, MakeKart(0.f, 0.f, 0.f, 30.f));
        s.in.throttle = 1.f;
        s.in.steer = 1.f;
        s.Step();
        EXPECT_NEAR(s.k.speed, 30.f - 12.f / 30.f, 0.001f);
        EXPECT_NEAR(s.k.yaw, 2.3f * (0.4f + 0.6f * (29.6f / 30.f)) / 30.f, 1e-4f);
        s.Step(60);
        EXPECT_NEAR(s.k.speed, 22.f, 0.01f);
        EXPECT_EQ((int)s.k.drift_state, 0);
    }
    // 部分转向线性插值：steer=0.5 → 26；回正恢复 30
    {
        Sim1 s(track, MakeKart(0.f, 0.f, 0.f, 30.f));
        s.in.throttle = 1.f;
        s.in.steer = 0.5f;
        s.Step(30);
        EXPECT_NEAR(s.k.speed, 26.f, 0.02f);
        s.in.steer = 0.f;
        s.Step(30);
        EXPECT_NEAR(s.k.speed, 30.f, 0.01f);
    }
    // 漂移蓄力态不降上限：满打 + 漂移键不触发 22 封顶（手刹减速置近 0 隔离，仅验证 vmax）
    {
        Sim1 s(track, MakeKart(0.f, 0.f, 0.f, 30.f));
        s.tuning.DRIFT_DECEL_START = 0.01f;
        s.tuning.DRIFT_DECEL_END = 0.01f;
        s.in.throttle = 1.f;
        s.in.steer = 1.f;
        s.in.buttons = 1;
        s.Step();
        EXPECT_EQ((int)s.k.drift_state, 1);
        EXPECT_NEAR(s.k.speed, 30.f - 0.01f / 30.f, 0.005f);
        s.Step(10);
        EXPECT_EQ((int)s.k.drift_state, 1);
        EXPECT_GT(s.k.speed, 29.5f);
        EXPECT_LE(s.k.speed, 30.01f);
    }
    // Boost 态不降上限：蓄满松手后保持满打，仍能到 39
    {
        Sim1 s(track, MakeKart(0.f, 0.f, 0.f, 30.f));
        s.in.throttle = 1.f;
        s.in.steer = 0.3f;
        s.in.buttons = 1;
        s.Step(37);  // 蓄满
        EXPECT_EQ((int)s.k.drift_state, 1);
        s.in.buttons = 0;
        s.in.steer = 1.f;
        s.Step();  // 进入 Boost
        EXPECT_EQ((int)s.k.drift_state, 2);
        s.Step(40);
        EXPECT_EQ((int)s.k.drift_state, 2);
        EXPECT_GT(s.k.speed, 38.9f);
        EXPECT_LE(s.k.speed, 39.0001f);
    }
}

TEST(Vehicle, DriftEntryConditions) {
    auto track = MakeSquareTrack(500.f);
    {
        Sim1 s(track, MakeKart(0, 0, 0, 4.9f));
        s.in.throttle = 1.f; s.in.steer = 1.f; s.in.buttons = 1;
        s.Step();
        EXPECT_EQ((int)s.k.drift_state, 0);  // 速度 < 5
    }
    {
        Sim1 s(track, MakeKart(0, 0, 0, 10.f));
        s.in.throttle = 1.f; s.in.steer = 0.1f; s.in.buttons = 1;
        s.Step();
        EXPECT_EQ((int)s.k.drift_state, 0);  // |steer| < 0.2
    }
    {
        Sim1 s(track, MakeKart(0, 0, 0, 10.f));
        s.in.throttle = 1.f; s.in.steer = 1.f; s.in.buttons = 0;
        s.Step();
        EXPECT_EQ((int)s.k.drift_state, 0);  // 未按漂移键
    }
    {
        Sim1 s(track, MakeKart(0, 0, 0, 10.f));
        s.in.throttle = 1.f; s.in.steer = 0.2f; s.in.buttons = 1;
        s.Step();
        EXPECT_EQ((int)s.k.drift_state, 1);  // 进入 DriftCharging
        EXPECT_FLOAT_EQ(s.k.drift_t, 0.f);   // 进入当 tick 不计 drift_t
        EXPECT_EQ((int)s.k.drift_dir, 1);    // 锁定甩尾方向
        EXPECT_NE(s.k.flags & 1, 0);         // bit0 漂移键
        EXPECT_EQ(s.k.flags & 2, 0);
    }
}

TEST(Vehicle, DriftCharge36TicksAndDecelRamp) {
    auto track = MakeSquareTrack(500.f);
    Sim1 s(track, MakeKart(0.f, 0.f, 0.f, 30.f));
    s.in.throttle = 1.f;
    s.in.steer = 0.3f;
    s.in.buttons = 1;
    // 第 1 tick 进入：drift_t=0，手刹 8 m/s² → 30 - 8/30 ≈ 29.733
    s.Step();
    EXPECT_EQ((int)s.k.drift_state, 1);
    EXPECT_FLOAT_EQ(s.k.drift_t, 0.f);
    EXPECT_NEAR(s.k.speed, 30.f - 8.f / 30.f, 0.01f);
    // 再 35 tick：drift_t=35/30 未满；手刹 8→~14.83 m/s² 线性递增，全油门净加速 +2.5→-4.33；
    // 前 ~0.43s 贴 30 上限，之后转负掉到约 28.21
    s.Step(35);
    EXPECT_EQ((int)s.k.drift_state, 1);
    EXPECT_NEAR(s.k.drift_t, 35.f / 30.f, 1e-3f);
    EXPECT_NEAR(s.k.speed, 28.21f, 0.05f);
    // 第 37 tick：累计 36 次 → 1.2s 满蓄（容差判定），满蓄手刹 15 m/s² → 约 28.06
    s.Step();
    EXPECT_NEAR(s.k.drift_t, 1.2f, 1e-4f);
    EXPECT_NEAR(s.k.speed, 28.06f, 0.05f);
    // 满蓄后继续全油门按住：手刹 15 m/s² > 全油门净加速 10.5 → 净 -4.5 m/s²，1s 掉 4.5 → 约 23.56
    s.Step(30);
    EXPECT_EQ((int)s.k.drift_state, 1);
    EXPECT_NEAR(s.k.speed, 23.56f, 0.05f);
    EXPECT_NEAR(s.k.drift_t, 1.2f, 1e-4f);
    // 松开油门仍按住漂移键：DRAG 1.5 + 手刹 15 = 16.5 m/s² → 0.5s 掉 8.25
    s.in.throttle = 0.f;
    float v0 = s.k.speed;
    s.Step(15);
    EXPECT_NEAR(s.k.speed, v0 - 8.25f, 0.05f);
    s.Step(63);  // 约 2.1s 拖到 0
    EXPECT_FLOAT_EQ(s.k.speed, 0.f);
    EXPECT_EQ((int)s.k.drift_state, 1);
    EXPECT_NEAR(s.k.drift_t, 1.2f, 1e-4f);
    // 满蓄一直按住：保持 0 速蓄力态
    s.Step(30);
    EXPECT_FLOAT_EQ(s.k.speed, 0.f);
    EXPECT_EQ((int)s.k.drift_state, 1);
    EXPECT_NEAR(s.k.drift_t, 1.2f, 1e-4f);
}

TEST(Vehicle, DriftSlipBuildsLockedDirectionCounterSteerAndRecovery) {
    auto track = MakeSquareTrack(500.f);
    Sim1 s(track, MakeKart(0.f, 0.f, 0.f, 30.f));
    s.in.throttle = 1.f;
    s.in.steer = 1.f;
    s.in.buttons = 1;
    // 0.5s 漂移：方向锁定 +1，侧滑角建立到接近稳态（约 yaw_rate/BUILD ≈ 2.76/6 ≈ 0.46，当前速度下约 0.44）
    s.Step(15);
    EXPECT_EQ((int)s.k.drift_state, 1);
    EXPECT_EQ((int)s.k.drift_dir, 1);
    EXPECT_GT(s.k.slip, 0.4f);
    EXPECT_LE(s.k.slip, s.tuning.DRIFT_SLIP_MAX + 1e-4f);
    EXPECT_GT(s.k.yaw, 0.f);
    // 方向锁定：松开方向键（steer=0）仍按锁定方向继续甩尾，yaw 继续增加
    s.in.steer = 0.f;
    float yaw0 = s.k.yaw;
    s.Step(3);
    EXPECT_EQ((int)s.k.drift_dir, 1);
    EXPECT_GT(s.k.yaw, yaw0 + 0.2f);
    EXPECT_GT(s.k.slip, 0.4f);
    // 反打方向：转向倍率收窄到 DRIFT_COUNTER_GAIN=0.4（弧线拉宽）
    s.in.steer = 1.f;
    float y1 = s.k.yaw;
    s.Step();
    float dy_grip = s.k.yaw - y1;
    s.in.steer = -1.f;
    float y2 = s.k.yaw;
    s.Step();
    float dy_counter = s.k.yaw - y2;
    EXPECT_GT(dy_grip, 0.f);
    EXPECT_GT(dy_counter, 0.f);
    EXPECT_NEAR(dy_counter / dy_grip, s.tuning.DRIFT_COUNTER_GAIN, 0.05f);
    // 松开漂移键（未满蓄）：回 Normal，方向锁解除，侧滑角快速回正
    s.in.buttons = 0;
    s.Step();
    EXPECT_EQ((int)s.k.drift_state, 0);
    EXPECT_EQ((int)s.k.drift_dir, 0);
    s.Step(15);  // 0.5s
    EXPECT_NEAR(s.k.slip, 0.f, 1e-3f);
    // 左漂：锁定 -1，侧滑角为负，yaw 减小
    Sim1 l(track, MakeKart(0.f, 0.f, 0.f, 30.f));
    l.in.throttle = 1.f;
    l.in.steer = -1.f;
    l.in.buttons = 1;
    l.Step(10);
    EXPECT_EQ((int)l.k.drift_dir, -1);
    EXPECT_LT(l.k.slip, -0.3f);
    EXPECT_LT(l.k.yaw, 0.f);
    // 低速漂移侧滑角更小（grip 随速度下降）
    Sim1 slow(track, MakeKart(0.f, 0.f, 0.f, 10.f));
    slow.in.throttle = 1.f;
    slow.in.steer = 1.f;
    slow.in.buttons = 1;
    slow.Step(10);
    EXPECT_EQ((int)slow.k.drift_state, 1);
    EXPECT_LT(slow.k.slip, l.k.slip * -1.f + 0.01f);
}

TEST(Vehicle, DriftCounterSteerHoldFlipsDirectionKeepingCharge) {
    auto track = MakeSquareTrack(500.f);
    const float dt = 1.f / 30.f;
    // 右漂中持续反打 4 tick（约 0.1s）：前 3 tick 按 DRIFT_COUNTER_GAIN 收弧（方向不变），
    // 第 4 tick 甩尾方向自动翻转为左，蓄力进度 drift_t 全程保留不重置。
    Sim1 s(track, MakeKart(0.f, 0.f, 0.f, 30.f));
    s.in.throttle = 1.f;
    s.in.steer = 1.f;
    s.in.buttons = 1;
    s.Step(10);  // 进入 + 9 tick 蓄力
    EXPECT_EQ((int)s.k.drift_state, 1);
    EXPECT_EQ((int)s.k.drift_dir, 1);
    EXPECT_GT(s.k.slip, 0.3f);
    float t0 = s.k.drift_t;
    EXPECT_NEAR(t0, 9.f * dt, 1e-4f);
    s.in.steer = -1.f;
    float yawPrev = s.k.yaw;
    for (int i = 1; i <= 3; ++i) {
        s.Step();
        EXPECT_EQ((int)s.k.drift_dir, 1 + i);  // +2/+3/+4：反打计时中，甩尾方向仍为右
        EXPECT_GT(s.k.yaw, yawPrev);           // 收弧但仍朝原方向转
        yawPrev = s.k.yaw;
        EXPECT_NEAR(s.k.drift_t, t0 + i * dt, 1e-4f);  // 蓄力继续累计
    }
    s.Step();  // 第 4 个连续反打 tick：翻转
    EXPECT_EQ((int)s.k.drift_dir, -1);
    EXPECT_LT(s.k.yaw, yawPrev - 0.05f);  // 转向立即反向
    EXPECT_NEAR(s.k.drift_t, t0 + 4.f * dt, 1e-4f);
    float yawFlip = s.k.yaw;
    s.Step(15);  // 保持反打：左漂稳定，侧滑角由正渐变到负
    EXPECT_EQ((int)s.k.drift_dir, -1);
    EXPECT_LT(s.k.slip, -0.2f);
    EXPECT_LT(s.k.yaw, yawFlip - 0.9f);
    // 新方向上的短反打计满 2 tick 后松开方向键：计时清零回到 -1（未翻转）
    s.in.steer = 1.f;
    s.Step(2);
    EXPECT_EQ((int)s.k.drift_dir, -3);
    s.in.steer = 0.f;
    s.Step();
    EXPECT_EQ((int)s.k.drift_dir, -1);
    // 松开空格：累计 31 tick（9 + 4 + 15 + 2 + 1）未满 1.2s，进度折算存入集气槽并回 Normal
    s.in.buttons = 0;
    s.Step();
    EXPECT_EQ((int)s.k.drift_state, 0);
    EXPECT_EQ((int)s.k.drift_dir, 0);
    EXPECT_FLOAT_EQ(s.k.boost_t, 0.f);
    EXPECT_NEAR((float)s.k.drift_charge / 65535.f, (31.f * dt) / 1.2f, 5e-4f);
    // 对称：左漂持续反打 4 tick 翻转为右漂
    Sim1 l(track, MakeKart(0.f, 0.f, 0.f, 30.f));
    l.in.throttle = 1.f;
    l.in.steer = -1.f;
    l.in.buttons = 1;
    l.Step(10);
    EXPECT_EQ((int)l.k.drift_dir, -1);
    EXPECT_LT(l.k.slip, -0.3f);
    float tL = l.k.drift_t;
    l.in.steer = 1.f;
    yawPrev = l.k.yaw;
    for (int i = 1; i <= 3; ++i) {
        l.Step();
        EXPECT_EQ((int)l.k.drift_dir, -(1 + i));  // -2/-3/-4
        EXPECT_LT(l.k.yaw, yawPrev);
        yawPrev = l.k.yaw;
    }
    l.Step();
    EXPECT_EQ((int)l.k.drift_dir, 1);
    EXPECT_GT(l.k.yaw, yawPrev + 0.05f);
    EXPECT_NEAR(l.k.drift_t, tL + 4.f * dt, 1e-4f);
    float yawFlipL = l.k.yaw;
    l.Step(10);
    EXPECT_EQ((int)l.k.drift_dir, 1);
    EXPECT_GT(l.k.slip, 0.2f);
    EXPECT_GT(l.k.yaw, yawFlipL + 0.6f);
}

TEST(Vehicle, DriftReleaseNotChargedNoBoost) {
    auto track = MakeSquareTrack(500.f);
    Sim1 s(track, MakeKart(0.f, 0.f, 0.f, 30.f));
    s.in.throttle = 1.f;
    s.in.steer = 0.3f;
    s.in.buttons = 1;
    s.Step(20);  // 蓄力未满
    EXPECT_EQ((int)s.k.drift_state, 1);
    float before = s.k.speed;
    s.in.buttons = 0;
    s.Step();
    EXPECT_EQ((int)s.k.drift_state, 0);  // 回 Normal
    EXPECT_FLOAT_EQ(s.k.boost_t, 0.f);   // 无 Boost
    EXPECT_EQ(s.k.flags & 2, 0);
    EXPECT_EQ((int)s.k.drift_dir, 0);    // 方向锁解除
    // 未满松手：本次蓄力折算存入集气槽（19 tick = 0.6333s → 0.5278）
    EXPECT_NEAR((float)s.k.drift_charge / 65535.f, (19.f / 30.f) / 1.2f, 5e-4f);
    EXPECT_LE(s.k.speed, before + (12.f - 1.5f) / 30.f + 0.01f);  // 仅正常油门，无 Boost 突增
    s.Step(10);
    EXPECT_EQ((int)s.k.drift_state, 0);
    EXPECT_LT(s.k.speed, 30.01f);
}

TEST(Vehicle, DriftFullyChargedReleaseBoosts) {
    auto track = MakeSquareTrack(500.f);
    Sim1 s(track, MakeKart(0.f, 0.f, 0.f, 30.f));
    s.in.throttle = 1.f;
    s.in.steer = 0.3f;
    s.in.buttons = 1;
    s.Step(37);  // 进入 + 36 tick 蓄满
    EXPECT_EQ((int)s.k.drift_state, 1);
    EXPECT_NEAR(s.k.drift_t, 1.2f, 1e-4f);
    float charged = s.k.speed;  // 漂移摩擦掉速：30 → 约 28.06（满蓄手刹 15 m/s²）
    EXPECT_GT(charged, 27.9f);
    EXPECT_LT(charged, 28.2f);
    // 松手立即 Boost：进入当 tick 不扣 boost_t，当 tick 即享受 Boost 推力 +0.85
    s.in.buttons = 0;
    s.in.steer = 0.f;
    s.Step();
    EXPECT_EQ((int)s.k.drift_state, 2);
    EXPECT_FLOAT_EQ(s.k.boost_t, 1.5f);
    EXPECT_NE(s.k.flags & 2, 0);
    EXPECT_EQ((int)s.k.drift_charge, 0);  // 满槽喷射后清空集气槽
    EXPECT_NEAR(s.k.speed, charged + (15.f + 12.f - 1.5f) / 30.f, 0.02f);
    // Boost 期间侧滑角快速回正
    s.Step(15);
    EXPECT_NEAR(s.k.slip, 0.f, 1e-3f);
    // 共 45 tick Boost（含进入 tick），封顶 39
    for (int i = 0; i < 28; ++i) {
        s.Step();
        EXPECT_EQ((int)s.k.drift_state, 2);
        EXPECT_LE(s.k.speed, 39.0001f);
    }
    s.Step();  // 第 45 个 Boost tick
    EXPECT_EQ((int)s.k.drift_state, 2);
    EXPECT_NEAR(s.k.speed, 39.f, 0.001f);
    // 第 46 tick：回 Normal，flags bit1 清除，超速回落 -12 m/s²（-0.4/tick）
    s.Step();
    EXPECT_EQ((int)s.k.drift_state, 0);
    EXPECT_FLOAT_EQ(s.k.boost_t, 0.f);
    EXPECT_EQ(s.k.flags & 2, 0);
    EXPECT_NEAR(s.k.speed, 38.6f, 0.01f);
    // 约 0.75s 回落到 30
    s.Step(22);
    EXPECT_NEAR(s.k.speed, 30.f, 0.01f);
}

TEST(Vehicle, DriftChargeStoresAcrossDriftsAndAutoBoostsWhenFull) {
    auto track = MakeSquareTrack(500.f);
    // hold_ticks：第 1 tick 进入蓄力（drift_t=0），其后 hold_ticks-1 tick 累计；再松手 1 tick
    auto drift_round = [&](Sim1& s, int hold_ticks) {
        s.in.throttle = 1.f;
        s.in.steer = 0.3f;
        s.in.buttons = 1;
        s.Step(hold_ticks);
        EXPECT_EQ((int)s.k.drift_state, 1);
        s.in.buttons = 0;
        s.Step();
    };
    // 两次 0.6s 短漂移（每次存 0.5）：累计 2/3 仍不喷；第二次攒满松手自动大喷并清槽
    {
        Sim1 s(track, MakeKart(0.f, 0.f, 0.f, 30.f));
        drift_round(s, 19);
        EXPECT_EQ((int)s.k.drift_state, 0);
        EXPECT_FLOAT_EQ(s.k.boost_t, 0.f);
        EXPECT_EQ(s.k.flags & 2, 0);
        EXPECT_NEAR((float)s.k.drift_charge / 65535.f, 0.5f, 1e-3f);
        drift_round(s, 19);
        EXPECT_EQ((int)s.k.drift_state, 2);
        EXPECT_FLOAT_EQ(s.k.boost_t, 1.5f);
        EXPECT_EQ((int)s.k.drift_charge, 0);
        EXPECT_NE(s.k.flags & 2, 0);
        EXPECT_EQ((int)s.k.drift_dir, 0);
    }
    // 三次 0.4s 小漂移（每次存 1/3）：前两次不喷，第三次松手攒满自动大喷
    {
        Sim1 s(track, MakeKart(0.f, 0.f, 0.f, 30.f));
        drift_round(s, 13);
        EXPECT_EQ((int)s.k.drift_state, 0);
        EXPECT_FLOAT_EQ(s.k.boost_t, 0.f);
        EXPECT_NEAR((float)s.k.drift_charge / 65535.f, 1.f / 3.f, 1e-3f);
        drift_round(s, 13);
        EXPECT_EQ((int)s.k.drift_state, 0);
        EXPECT_FLOAT_EQ(s.k.boost_t, 0.f);
        EXPECT_NEAR((float)s.k.drift_charge / 65535.f, 2.f / 3.f, 1e-3f);
        drift_round(s, 13);
        EXPECT_EQ((int)s.k.drift_state, 2);
        EXPECT_FLOAT_EQ(s.k.boost_t, 1.5f);
        EXPECT_EQ((int)s.k.drift_charge, 0);
        EXPECT_NE(s.k.flags & 2, 0);
    }
}

TEST(Vehicle, WallClampSoftAlignsAndScalesLossByAngle) {
    auto track = MakeSquareTrack(10.f);  // 半宽 5；边 0 中心线 x=0, z∈[0,200]
    // 垂直正撞：x=4.9 朝 +x（yaw=π/2），speed=20 → 夹回 x=5；法向速度轻弹离墙（x0.15 倒车编码），
    // 车头不硬掰/不清 slip：按 WALL_ALIGN_RATE=2 rad/s 限速只转一 tick（≈0.067 rad）
    Sim1 s(track, MakeKart(4.9f, 10.f, 1.5707964f, 20.f));
    s.Step();
    EXPECT_NEAR(s.k.x, 5.f, 1e-3f);
    EXPECT_NEAR(s.k.z, 10.f, 0.05f);
    EXPECT_NEAR(s.k.speed, -2.9925f, 0.02f);
    EXPECT_NE(s.k.flags & 4, 0);  // 倒车 flags bit2
    EXPECT_NEAR(s.k.yaw, 1.50413f, 1e-3f);
    EXPECT_NEAR(s.k.slip, -0.06667f, 1e-3f);
    EXPECT_NEAR(s.k.wall_cd, 0.25f, 1e-4f);
    // 给油后继续平滑顺墙：冷却窗口内每 tick 限速 2/30 rad 收敛；正撞 90° 在 0.25s 内只转约 0.5 rad（约 29°），
    // 冷却结束后车头仍偏墙，后续再贴墙继续限速对齐
    s.in.throttle = 1.f;
    float prev_yaw = s.k.yaw;
    for (int i = 0; i < 6; ++i) {
        s.Step();
        EXPECT_LE(std::fabs(s.k.yaw - prev_yaw), 2.f / 30.f + 1e-4f);
        prev_yaw = s.k.yaw;
    }
    EXPECT_NEAR(s.k.yaw, 1.10413f, 1e-3f);  // π/2 - 7×2/30（撞墙 tick + 冷却 6 tick）
    EXPECT_LT(s.k.speed, 0.f);              // 轻弹倒车编码仍在回升
    // 第二轮贴墙对齐后车头收敛到墙切线 +z，速度回升并沿墙前进（不卡死）
    float z0 = s.k.z;
    s.Step(30);
    EXPECT_NEAR(s.k.yaw, 0.f, 1e-3f);
    EXPECT_GT(s.k.speed, 0.f);
    EXPECT_GT(s.k.z, z0 + 1.2f);
    EXPECT_LE(s.k.x, 5.001f);
    // 斜 45° 撞墙：切向按撞击角缩放（保留 1-(1-WALL_LOSS)*sin45≈0.823 再叠擦墙摩擦 0.6×0.707/30≈1.4%），
    // 车头同样只转一 tick，slip 保留大偏角并在后续自然回正
    {
        Sim1 a(track, MakeKart(4.9f, 10.f, 0.7853982f, 20.f));
        a.Step();
        EXPECT_NEAR(a.k.x, 5.f, 1e-3f);
        EXPECT_NEAR(a.k.speed, 11.64f, 0.05f);
        EXPECT_NEAR(a.k.yaw, 0.71873f, 1e-3f);
        EXPECT_GT(a.k.slip, 0.7f);
        EXPECT_GT(a.k.wall_cd, 0.24f);
        // 冷却期内贴墙滑行：只有自然阻力与轻擦墙摩擦，不再周期性硬扣 25%；
        // 车头仍按 2 rad/s 缓慢回正（5 tick 再转 5×2/30≈0.333 rad），slip 自然回正
        float z1 = a.k.z;
        float v1 = a.k.speed;
        float y1 = a.k.yaw;
        a.Step(5);
        EXPECT_LE(a.k.x, 5.001f);
        EXPECT_GT(a.k.z, z1 + 1.5f);
        EXPECT_LT(a.k.speed, v1);
        EXPECT_GT(a.k.speed, v1 * 0.8f);
        EXPECT_NEAR(a.k.yaw, y1 - 5.f * 2.f / 30.f, 1e-3f);
        EXPECT_LT(std::fabs(a.k.slip), 0.45f);
    }
    // 沿墙平行擦墙：x=5.3 平行 +z（yaw=0）→ 夹回 x=5，几乎不掉速（仅自然阻力）继续沿 +z 滑行
    Sim1 w(track, MakeKart(5.3f, 10.f, 0.f, 20.f));
    w.Step();
    EXPECT_NEAR(w.k.x, 5.f, 1e-3f);
    EXPECT_NEAR(w.k.speed, 20.f - 1.5f / 30.f, 0.01f);
    EXPECT_FLOAT_EQ(w.k.slip, 0.f);
    EXPECT_NEAR(w.k.yaw, 0.f, 1e-4f);
    float z1 = w.k.z;
    w.Step(4);
    EXPECT_LE(w.k.x, 5.001f);
    EXPECT_GT(w.k.z, z1 + 2.0f);
    // 持续朝墙打方向贴墙研磨：无周期性 25% 硬扣，仅按撞击角轻微掉速
    Sim1 g(track, MakeKart(5.3f, 10.f, 0.f, 20.f));
    g.Step();
    g.in.steer = 1.f;  // 右转压向右侧墙
    float max_drop = 0.f;
    for (int i = 0; i < 30; ++i) {
        float before = g.k.speed;
        g.Step();
        float drop = before > 0.f ? (before - g.k.speed) / before : 0.f;
        if (drop > max_drop) max_drop = drop;
        EXPECT_LE(g.k.x, 5.001f);
    }
    EXPECT_LT(max_drop, 0.10f);
    EXPECT_GT(g.k.speed, 10.f);
    EXPECT_GT(g.k.z, z1 + 8.f);
}

TEST(Vehicle, WallSlideAlignsAlongCornerInsteadOfSticking) {
    auto track = MakeSquareTrack(10.f);  // 边 0: (0,0)→(0,200) 朝 +z；拐角后边 1: (0,200)→(200,200) 朝 +x
    // 冲过 90° 弯外侧墙：z>205 处切线 +x，速度 +z 为纯法向 → 限速平滑转向 +x（不瞬间掰车头）并法向轻弹，
    // 给油后速度由倒车回升并沿弯道继续前进不卡死
    Sim1 s(track, MakeKart(0.5f, 190.f, 0.f, 30.f));
    s.in.throttle = 1.f;
    s.Step(16);
    EXPECT_NEAR(s.k.z, 205.f, 1e-3f);          // 被外侧边界挡住，未穿出
    EXPECT_NEAR(s.k.x, 0.5f, 1e-3f);
    EXPECT_NEAR(s.k.yaw, 2.f / 30.f, 1e-3f);   // 仅转一 tick（≈0.067 rad），未硬掰到 π/2
    EXPECT_NEAR(s.k.speed, -4.5f, 0.02f);      // 30 m/s 正撞法向 ×0.15 轻弹（倒车编码）
    EXPECT_NEAR(s.k.wall_cd, 0.25f, 1e-4f);
    // 冷却窗口内继续平滑对齐到墙切线 +x；每 tick 限速 2/30，6 tick 后约 0.467 rad（90° 未完）
    float prev_yaw = s.k.yaw;
    for (int i = 0; i < 6; ++i) {
        s.Step();
        EXPECT_GE(s.k.yaw - prev_yaw, -1e-4f);
        EXPECT_LE(s.k.yaw - prev_yaw, 2.f / 30.f + 1e-4f);
        prev_yaw = s.k.yaw;
    }
    EXPECT_NEAR(s.k.yaw, 0.46667f, 1e-3f);
    // 车头仍偏弯外，倒车回正后给油再贴外侧墙触发第二轮对齐；2 rad/s 较慢，约 57 tick 才转到墙切线 +x
    float x0 = s.k.x;
    s.Step(40);
    EXPECT_NEAR(s.k.yaw, 1.5707964f, 1e-3f);
    EXPECT_GT(s.k.x, x0 + 0.5f);
    EXPECT_LE(s.k.z, 205.001f);
}

TEST(Vehicle, CarCollisionSeparatesAndSlows) {
    auto track = MakeSquareTrack(500.f);
    Tuning t = MakeTuning();
    KartInput in[2] = {{0.f, 0.f, 0.f, 0}, {0.f, 0.f, 0.f, 0}};
    // 等速同向重叠（closing=0）：仅沿连线各推开 0.7，几乎不掉速（碰车 A：损失按接近速度缩放）
    KartState k[2] = {MakeKart(0.f, 0.f, 0.f, 20.f, 0), MakeKart(0.f, 1.f, 0.f, 20.f, 1)};
    ASSERT_EQ(sim_step(k, 2, in, track.data(), (int)track.size(), &t, 1.f / 30.f), 0);
    float d = std::hypot(k[1].x - k[0].x, k[1].z - k[0].z);
    EXPECT_NEAR(d, 2.4f, 1e-3f);
    float expect_speed = 20.f - 1.5f / 30.f;
    EXPECT_NEAR(k[0].speed, expect_speed, 0.01f);
    EXPECT_NEAR(k[1].speed, expect_speed, 0.01f);
    // 完全重叠 d≈0：固定方向 (1,0)，各推开 1.2，速度同样不受损
    KartState k2[2] = {MakeKart(0.f, 0.f, 0.f, 10.f, 0), MakeKart(0.f, 0.f, 0.f, 10.f, 1)};
    ASSERT_EQ(sim_step(k2, 2, in, track.data(), (int)track.size(), &t, 1.f / 30.f), 0);
    EXPECT_NEAR(k2[1].x - k2[0].x, 2.4f, 1e-3f);
    EXPECT_NEAR(k2[1].z - k2[0].z, 0.f, 1e-3f);
    EXPECT_NEAR(k2[0].speed, 10.f - 1.5f / 30.f, 0.01f);
    EXPECT_NEAR(k2[1].speed, 10.f - 1.5f / 30.f, 0.01f);
    // 轻碰：后车 16 追前车 15（接近仅 ~1 m/s）→ 只分离与微小推挤，不弹开不倒车
    KartState b[2] = {MakeKart(0.f, 0.f, 0.f, 16.f, 0), MakeKart(0.f, 2.2f, 0.f, 15.f, 1)};
    ASSERT_EQ(sim_step(b, 2, in, track.data(), (int)track.size(), &t, 1.f / 30.f), 0);
    EXPECT_NEAR(std::hypot(b[1].x - b[0].x, b[1].z - b[0].z), 2.4f, 1e-3f);
    EXPECT_GT(b[0].speed, 14.5f);
    EXPECT_GT(b[1].speed, 15.f);
    EXPECT_GT(b[0].speed, 0.f);
    EXPECT_LT(b[0].speed, 16.f);
}

TEST(Vehicle, CarCollisionBouncesFrontRearAndHeadOn) {
    auto track = MakeSquareTrack(500.f);
    Tuning t = MakeTuning();
    KartInput in[2] = {{0.f, 0.f, 0.f, 0}, {0.f, 0.f, 0.f, 0}};
    // 追尾：后车 28 撞前车 15（同向 +z，间距 2.0 < 2r）→ 后车减速、前车被顶快，间距拉回 2.4 并继续拉开
    KartState r[2] = {MakeKart(0.f, 0.f, 0.f, 28.f, 0), MakeKart(0.f, 2.0f, 0.f, 15.f, 1)};
    ASSERT_EQ(sim_step(r, 2, in, track.data(), (int)track.size(), &t, 1.f / 30.f), 0);
    float gap = std::hypot(r[1].x - r[0].x, r[1].z - r[0].z);
    EXPECT_NEAR(gap, 2.4f, 1e-3f);
    EXPECT_LT(r[0].speed, 20.f);  // 后车明显减速
    EXPECT_GT(r[1].speed, 15.f);  // 前车被顶快
    EXPECT_GT(r[1].speed, r[0].speed);
    ASSERT_EQ(sim_step(r, 2, in, track.data(), (int)track.size(), &t, 1.f / 30.f), 0);
    EXPECT_GT(std::hypot(r[1].x - r[0].x, r[1].z - r[0].z), gap + 0.05f);
    // 对撞：两车 30 对开（间距 2.2）→ 双方反弹为倒车速度（≤0 且不低于 -REVERSE_MAX_SPEED），随后间距拉大
    KartState h[2] = {MakeKart(0.f, 0.f, 0.f, 30.f, 0), MakeKart(0.f, 2.2f, 3.14159265f, 30.f, 1)};
    ASSERT_EQ(sim_step(h, 2, in, track.data(), (int)track.size(), &t, 1.f / 30.f), 0);
    EXPECT_LT(h[0].speed, 0.f);
    EXPECT_LT(h[1].speed, 0.f);
    EXPECT_GE(h[0].speed, -t.REVERSE_MAX_SPEED - 1e-4f);
    EXPECT_GE(h[1].speed, -t.REVERSE_MAX_SPEED - 1e-4f);
    EXPECT_NE(h[0].flags & 4, 0);  // 倒车 flags bit2
    float gap1 = std::hypot(h[1].x - h[0].x, h[1].z - h[0].z);
    ASSERT_EQ(sim_step(h, 2, in, track.data(), (int)track.size(), &t, 1.f / 30.f), 0);
    EXPECT_GT(std::hypot(h[1].x - h[0].x, h[1].z - h[0].z), gap1);
}

TEST(Vehicle, CarCollisionSideImpactDeflectsApart) {
    auto track = MakeSquareTrack(500.f);
    Tuning t = MakeTuning();
    KartInput in[2] = {{0.f, 0.f, 0.f, 0}, {0.f, 0.f, 0.f, 0}};
    // 侧撞：左车 yaw=+90° 以 20 m/s 向 +x 撞右侧 10 m/s 向 +z 的车（间距 2.0 < 2r）
    // → 冲量前向分量推慢左车，侧向分量转 slip 偏转并限幅 CAR_SLIP_DEFLECT_MAX=0.25（不瞬间 40° 滑角）
    KartState k[2] = {MakeKart(0.f, 0.f, 1.5707964f, 20.f, 0), MakeKart(2.0f, 0.f, 0.f, 10.f, 1)};
    ASSERT_EQ(sim_step(k, 2, in, track.data(), (int)track.size(), &t, 1.f / 30.f), 0);
    float gap = std::hypot(k[1].x - k[0].x, k[1].z - k[0].z);
    EXPECT_NEAR(gap, 2.4f, 1e-3f);
    EXPECT_LT(k[0].speed, 10.f);            // 撞人车纵向被推慢
    EXPECT_NEAR(k[0].slip, -0.25f, 1e-4f);  // 左车 vel_yaw 向 +90°+ 偏转（-z 远离右车），限幅
    EXPECT_NEAR(k[1].slip, -0.25f, 1e-4f);  // 右车 vel_yaw 向 +14° 偏转（+x 远离左车），限幅
    float z0 = k[1].z - k[0].z;
    for (int i = 0; i < 4; ++i) {
        ASSERT_EQ(sim_step(k, 2, in, track.data(), (int)track.size(), &t, 1.f / 30.f), 0);
    }
    EXPECT_GT(k[1].z - k[0].z, z0 + 0.5f);   // 沿 +z 侧向拉开
    EXPECT_GT(std::hypot(k[1].x - k[0].x, k[1].z - k[0].z), gap + 0.1f);
    EXPECT_LT(std::fabs(k[0].slip), 0.1f);   // 侧滑偏转自然回正衰减
    EXPECT_LT(std::fabs(k[1].slip), 0.1f);
}

TEST(Vehicle, CarCollisionSweptCatchesHighSpeedGlancing) {
    auto track = MakeSquareTrack(500.f);
    Tuning t = MakeTuning();
    KartInput in[2] = {{0.f, 0.f, 0.f, 0}, {0.f, 0.f, 0.f, 0}};
    // 高速浅擦边隧穿：两车 30 m/s 对向，相对步长 2.0m，擦边距 b=2.3m。
    // 弦长 2*sqrt(2.4²-2.3²)≈1.37m < 2.0m，步初/步末距圆心均 ≈2.508m > 2.4m，
    // 旧静态重叠判定会漏检；扫掠圆应在帧内接触并减速/分离。
    KartState k[2] = {MakeKart(0.f, 0.f, -1.5707964f, 30.f, 0), MakeKart(-1.0f, 2.3f, 1.5707964f, 30.f, 1)};
    ASSERT_EQ(sim_step(k, 2, in, track.data(), (int)track.size(), &t, 1.f / 30.f), 0);
    float gap = std::hypot(k[1].x - k[0].x, k[1].z - k[0].z);
    EXPECT_GE(gap, 2.4f - 1e-3f);
    EXPECT_GT(k[1].x - k[0].x, 0.f);             // 未互换左右（无隧穿）
    EXPECT_LT(k[0].speed, 30.f * 0.85f + 0.1f);  // 双方 ×CAR_LOSS 并受回弹冲量
    EXPECT_LT(k[1].speed, 30.f * 0.85f + 0.1f);
    // 后续 tick 两车分开且不再重叠
    float gap0 = gap;
    ASSERT_EQ(sim_step(k, 2, in, track.data(), (int)track.size(), &t, 1.f / 30.f), 0);
    EXPECT_GE(std::hypot(k[1].x - k[0].x, k[1].z - k[0].z), gap0 - 1e-3f);
    EXPECT_GE(std::hypot(k[1].x - k[0].x, k[1].z - k[0].z), 2.4f - 1e-3f);
}

TEST(Vehicle, CarCollisionSweptRadiusConsistentNoGhostHit) {
    auto track = MakeSquareTrack(500.f);
    Tuning t = MakeTuning();
    KartInput in[2] = {{0.f, 0.f, 0.f, 0}, {0.f, 0.f, 0.f, 0}};
    KartInput in0{0.f, 0.f, 0.f, 0};
    // 最近距离 2.9m：大于 min_d=2.4 而小于旧口径混用时的判定半径 ~3.38m → 不应触发幽灵碰撞
    {
        KartState k[2] = {MakeKart(0.f, 0.f, -1.5707964f, 30.f, 0), MakeKart(-1.0f, 2.9f, 1.5707964f, 30.f, 1)};
        KartState ref0 = k[0], ref1 = k[1];
        ASSERT_EQ(sim_step(&ref0, 1, &in0, track.data(), (int)track.size(), &t, 1.f / 30.f), 0);
        ASSERT_EQ(sim_step(&ref1, 1, &in0, track.data(), (int)track.size(), &t, 1.f / 30.f), 0);
        ASSERT_EQ(sim_step(k, 2, in, track.data(), (int)track.size(), &t, 1.f / 30.f), 0);
        EXPECT_NEAR(k[0].x, ref0.x, 1e-5f);
        EXPECT_NEAR(k[0].z, ref0.z, 1e-5f);
        EXPECT_NEAR(k[1].x, ref1.x, 1e-5f);
        EXPECT_NEAR(k[1].z, ref1.z, 1e-5f);
        EXPECT_NEAR(k[0].speed, ref0.speed, 1e-6f);
        EXPECT_NEAR(k[1].speed, ref1.speed, 1e-6f);
        EXPECT_NEAR(k[0].speed, 30.f - 1.5f / 30.f, 1e-4f);
    }
    // 最近距离 2.45m：大于 min_d=2.4（步末不重叠），且大于扫掠进入半径 2.38 → 不触发
    {
        KartState k[2] = {MakeKart(0.f, 0.f, -1.5707964f, 30.f, 0), MakeKart(-1.0f, 2.45f, 1.5707964f, 30.f, 1)};
        ASSERT_EQ(sim_step(k, 2, in, track.data(), (int)track.size(), &t, 1.f / 30.f), 0);
        EXPECT_GT(k[0].speed, 29.9f);
        EXPECT_GT(k[1].speed, 29.9f);
    }
    // 最近距离 2.35m：介于 sweep_enter_r=2.38 与 min_d=2.4 之间，步末不重叠但扫掠命中
    {
        KartState k[2] = {MakeKart(0.f, 0.f, -1.5707964f, 30.f, 0), MakeKart(-1.0f, 2.35f, 1.5707964f, 30.f, 1)};
        ASSERT_EQ(sim_step(k, 2, in, track.data(), (int)track.size(), &t, 1.f / 30.f), 0);
        EXPECT_GE(std::hypot(k[1].x - k[0].x, k[1].z - k[0].z), 2.4f - 1e-3f);
        EXPECT_LT(k[0].speed, 28.f);  // 浅擦角接近速度小：按比例轻掉速（不再固定 ×0.85）
        EXPECT_LT(k[1].speed, 28.f);
        EXPECT_GT(k[0].speed, 25.f);
        EXPECT_NEAR(k[0].speed, k[1].speed, 0.05f);
    }
}

TEST(Vehicle, HiddenKartSkipsCollisionAndKeepsFlag) {
    auto track = MakeSquareTrack(500.f);
    Tuning t = MakeTuning();
    KartInput in[2] = {{0.f, 0.f, 0.f, 0}, {0.f, 0.f, 0.f, 0}};
    // 完赛观战隐藏车（flags bit3=8）与行驶车重叠：不推开、不减速，位置/速度与单车对照一致
    KartState k[2] = {MakeKart(0.f, 0.f, 0.f, 0.f, 0), MakeKart(0.f, 1.f, 0.f, 20.f, 1)};
    k[0].flags = 8;
    ASSERT_EQ(sim_step(k, 2, in, track.data(), (int)track.size(), &t, 1.f / 30.f), 0);
    KartState ref = MakeKart(0.f, 1.f, 0.f, 20.f, 1);
    ASSERT_EQ(sim_step(&ref, 1, &in[1], track.data(), (int)track.size(), &t, 1.f / 30.f), 0);
    EXPECT_NEAR(k[1].x, ref.x, 1e-5f);
    EXPECT_NEAR(k[1].z, ref.z, 1e-5f);
    EXPECT_NEAR(k[1].speed, ref.speed, 1e-6f);
    // 隐藏车位保留 bit3，速度保持 0；继续步进仍保留
    EXPECT_EQ((int)k[0].flags, 8);
    EXPECT_NEAR(k[0].speed, 0.f, 1e-6f);
    ASSERT_EQ(sim_step(k, 2, in, track.data(), (int)track.size(), &t, 1.f / 30.f), 0);
    EXPECT_EQ((int)k[0].flags, 8);
    // 回归：无隐藏标记时仍按间距 < 2r 推开
    KartState n[2] = {MakeKart(0.f, 0.f, 0.f, 0.f, 0), MakeKart(0.f, 1.f, 0.f, 0.f, 1)};
    ASSERT_EQ(sim_step(n, 2, in, track.data(), (int)track.size(), &t, 1.f / 30.f), 0);
    EXPECT_NEAR(std::hypot(n[1].x - n[0].x, n[1].z - n[0].z), 2.4f, 1e-3f);
}

TEST(ItemPhysics, KartStateLayout72B) {
    EXPECT_EQ(72, (int)sizeof(KartState));
    EXPECT_EQ(55, (int)offsetof(KartState, item));
    EXPECT_EQ(56, (int)offsetof(KartState, spin_t));
    EXPECT_EQ(60, (int)offsetof(KartState, spin_rate));
    EXPECT_EQ(64, (int)offsetof(KartState, slow_t));
    EXPECT_EQ(68, (int)offsetof(KartState, slow_factor));
}

TEST(ItemPhysics, SpinningYawRateDriftKeyInvalidAndInterrupts) {
    auto track = MakeSquareTrack(500.f);
    const float spin_rate = 4.f * 3.14159265f;
    const float dt = 1.f / 30.f;
    // 香蕉失控中逻辑朝向不变（spin_rate 不再驱动 yaw），车仍按减速前进；漂移键无效；flags bit4/bit5
    {
        Sim1 s(track, MakeKart(0.f, 0.f, 0.f, 20.f));
        s.k.spin_t = 0.5f;
        s.k.spin_rate = spin_rate;
        s.k.slow_t = 0.5f;
        s.k.slow_factor = 0.4f;
        s.in.throttle = 1.f;
        s.in.steer = 1.f;
        s.in.buttons = 1;
        s.Step();
        EXPECT_FLOAT_EQ(s.k.yaw, 0.f);
        EXPECT_EQ((int)s.k.drift_state, 0);
        EXPECT_NE(s.k.flags & 0x10, 0);
        EXPECT_NE(s.k.flags & 0x20, 0);
        EXPECT_GT(s.k.speed, 0.f);
        EXPECT_GT(s.k.z, 0.f);
        float yaw1 = s.k.yaw;
        s.Step();
        EXPECT_FLOAT_EQ(s.k.yaw, yaw1);
        EXPECT_EQ((int)s.k.drift_state, 0);
    }
    // 漂移蓄力被打断：即使按住漂移键+转向也不进入蓄力
    {
        Sim1 s(track, MakeKart(0.f, 0.f, 0.f, 30.f));
        s.k.drift_state = 1;
        s.k.drift_t = 0.6f;
        s.k.drift_dir = 1;
        s.k.spin_t = 0.5f;
        s.k.spin_rate = spin_rate;
        s.in.throttle = 1.f;
        s.in.steer = 1.f;
        s.in.buttons = 1;
        s.Step();
        EXPECT_EQ((int)s.k.drift_state, 0);
        EXPECT_FLOAT_EQ(s.k.drift_t, 0.f);
        EXPECT_EQ((int)s.k.drift_dir, 0);
    }
    // Boost 被打断：清 boost_t / 无 Boost flag
    {
        Sim1 s(track, MakeKart(0.f, 0.f, 0.f, 20.f));
        s.k.drift_state = 2;
        s.k.boost_t = 1.f;
        s.k.spin_t = 0.5f;
        s.k.spin_rate = spin_rate;
        s.in.throttle = 1.f;
        s.Step();
        EXPECT_EQ((int)s.k.drift_state, 0);
        EXPECT_FLOAT_EQ(s.k.boost_t, 0.f);
        EXPECT_EQ(s.k.flags & 2, 0);
        EXPECT_NE(s.k.flags & 0x10, 0);
    }
}

TEST(ItemPhysics, SlowCapsMaxSpeedAndDisablesSteering) {
    auto track = MakeSquareTrack(500.f);
    // 减速期间：极速上限 = MAX_SPEED*slow_factor；任意 steer 不改变 yaw；不能进入漂移蓄力
    {
        Sim1 s(track, MakeKart(0.f, 0.f, 0.f, 30.f));
        s.k.slow_t = 2.f;
        s.k.slow_factor = 0.4f;
        s.in.throttle = 1.f;
        s.in.steer = 1.f;
        s.in.buttons = 1;
        for (int i = 0; i < 50; ++i) {
            s.Step();
            EXPECT_LE(s.k.speed, 30.0001f);  // 只压上限，超速按 OVERSPEED_DECEL 回落
            EXPECT_FLOAT_EQ(s.k.yaw, 0.f);
            EXPECT_EQ((int)s.k.drift_state, 0);
            EXPECT_NE(s.k.flags & 0x20, 0);
        }
        EXPECT_NEAR(s.k.speed, 12.f, 0.01f);
        // 反向打方向同样无效
        s.in.steer = -1.f;
        s.Step();
        EXPECT_FLOAT_EQ(s.k.yaw, 0.f);
    }
    // 减速但倍率较高（0.9）时也不叠加普通态转弯降速：vmax = 27 而非 22
    {
        Sim1 s(track, MakeKart(0.f, 0.f, 0.f, 30.f));
        s.k.slow_t = 1.f;
        s.k.slow_factor = 0.9f;
        s.in.throttle = 1.f;
        s.in.steer = 1.f;
        s.Step(15);
        EXPECT_NEAR(s.k.speed, 27.f, 0.01f);
        EXPECT_FLOAT_EQ(s.k.yaw, 0.f);
    }
    // 异常处于 DRIFT_CHARGING：强制回 Normal 且不喷射（即便已蓄满）
    {
        Sim1 s(track, MakeKart(0.f, 0.f, 0.f, 20.f));
        s.k.slow_t = 0.5f;
        s.k.slow_factor = 0.4f;
        s.k.drift_state = 1;
        s.k.drift_t = 1.2f;
        s.k.drift_dir = 1;
        s.in.throttle = 1.f;
        s.in.steer = 1.f;
        s.Step();
        EXPECT_EQ((int)s.k.drift_state, 0);
        EXPECT_FLOAT_EQ(s.k.drift_t, 0.f);
        EXPECT_FLOAT_EQ(s.k.boost_t, 0.f);
        EXPECT_EQ((int)s.k.drift_dir, 0);
        EXPECT_EQ(s.k.flags & 2, 0);
    }
    // DRIFT_BOOST 照常但受 slow 上限约束（与 Boost 极速 39 取较小 → 12）；到期后恢复加速
    {
        Sim1 s(track, MakeKart(0.f, 0.f, 0.f, 12.f));
        s.k.slow_t = 1.f;
        s.k.slow_factor = 0.4f;
        s.k.drift_state = 2;
        s.k.boost_t = 1.5f;
        s.in.throttle = 1.f;
        for (int i = 0; i < 30; ++i) {
            s.Step();
            EXPECT_LE(s.k.speed, 12.0001f);
            EXPECT_NE(s.k.flags & 2, 0);
        }
        EXPECT_FLOAT_EQ(s.k.slow_t, 0.f);
        EXPECT_FLOAT_EQ(s.k.slow_factor, 1.f);
        EXPECT_EQ(s.k.flags & 0x20, 0);
        EXPECT_NE(s.k.flags & 2, 0);
        s.Step(10);
        EXPECT_GT(s.k.speed, 20.f);
    }
}

TEST(ItemPhysics, SpinAndSlowTimersExpireAndResetFlags) {
    auto track = MakeSquareTrack(500.f);
    const float dt = 1.f / 30.f;
    const float spin_rate = 4.f * 3.14159265f;
    // spin_t / slow_t 到期归 0，slow_factor 回 1.0，flags bit4/bit5 清除；失控期间 yaw 不变
    {
        Sim1 s(track, MakeKart(0.f, 0.f, 0.f, 12.f));
        s.k.spin_t = 0.1f;
        s.k.spin_rate = spin_rate;
        s.k.slow_t = 0.1f;
        s.k.slow_factor = 0.4f;
        s.in.throttle = 1.f;
        s.Step();
        EXPECT_NE(s.k.flags & 0x10, 0);
        EXPECT_NE(s.k.flags & 0x20, 0);
        EXPECT_NEAR(s.k.spin_t, 0.1f - dt, 1e-5f);
        EXPECT_NEAR(s.k.slow_t, 0.1f - dt, 1e-5f);
        EXPECT_FLOAT_EQ(s.k.slow_factor, 0.4f);
        s.Step();
        EXPECT_NE(s.k.flags & 0x10, 0);
        s.Step();  // 第 3 tick 到期
        EXPECT_FLOAT_EQ(s.k.spin_t, 0.f);
        EXPECT_FLOAT_EQ(s.k.slow_t, 0.f);
        EXPECT_FLOAT_EQ(s.k.slow_factor, 1.f);
        EXPECT_EQ(s.k.flags & 0x10, 0);
        EXPECT_EQ(s.k.flags & 0x20, 0);
        EXPECT_FLOAT_EQ(s.k.yaw, 0.f);
        float sp_done = s.k.speed;
        s.Step(2);
        EXPECT_FLOAT_EQ(s.k.yaw, 0.f);
        EXPECT_GT(s.k.speed, sp_done);
    }
    // 到期后转向恢复：slow_t 仅覆盖前 2 tick，第 3 tick 起 steer 生效
    {
        Sim1 s(track, MakeKart(0.f, 0.f, 0.f, 10.f));
        s.k.slow_t = 0.05f;
        s.k.slow_factor = 0.4f;
        s.in.steer = 1.f;
        s.Step(2);
        EXPECT_FLOAT_EQ(s.k.yaw, 0.f);
        EXPECT_FLOAT_EQ(s.k.slow_t, 0.f);
        EXPECT_FLOAT_EQ(s.k.slow_factor, 1.f);
        EXPECT_EQ(s.k.flags & 0x20, 0);
        s.Step();
        EXPECT_GT(s.k.yaw, 0.01f);
    }
    // flags 保留 bit3（完赛隐藏）与 bit0（漂移键），并输出 bit4/bit5
    {
        Sim1 s(track, MakeKart(0.f, 0.f, 0.f, 10.f));
        s.k.flags = 8;
        s.k.spin_t = 0.5f;
        s.k.spin_rate = spin_rate;
        s.k.slow_t = 0.5f;
        s.k.slow_factor = 0.9f;
        s.in.buttons = 1;
        s.Step();
        EXPECT_EQ((int)s.k.flags, (8 | 1 | 0x10 | 0x20));
    }
    // 导弹晕眩（spin_t < 0）：flags bit6，不置 bit4
    {
        Sim1 s(track, MakeKart(0.f, 0.f, 0.f, 10.f));
        s.k.flags = 8;
        s.k.spin_t = -0.5f;
        s.k.slow_t = 0.5f;
        s.k.slow_factor = 0.9f;
        s.in.buttons = 1;
        s.Step();
        EXPECT_EQ((int)s.k.flags, (8 | 1 | 0x20 | 0x40));
        EXPECT_EQ(s.k.flags & 0x10, 0);
    }
}

TEST(ItemPhysics, MissileStunHoldsPositionYawAndZeroesSpeed) {
    auto track = MakeSquareTrack(500.f);
    const float dt = 1.f / 30.f;
    Sim1 s(track, MakeKart(10.f, 20.f, 0.3f, 20.f));
    s.k.spin_t = -1.35f;
    s.k.spin_rate = 7.f;
    s.in.throttle = 1.f;
    s.in.steer = 1.f;
    s.in.buttons = 1;
    s.Step();
    // 晕眩中：原地静止，位置/朝向不变，速度清零
    EXPECT_FLOAT_EQ(0.f, s.k.speed);
    EXPECT_NEAR(10.f, s.k.x, 1e-6f);
    EXPECT_NEAR(20.f, s.k.z, 1e-6f);
    EXPECT_FLOAT_EQ(0.3f, s.k.yaw);
    EXPECT_EQ(0, (int)s.k.drift_state);
    EXPECT_NE(s.k.flags & 0x40, 0);
    EXPECT_EQ(s.k.flags & 0x10, 0);
    // 持续按住油门也无法移动/转向
    for (int i = 0; i < 39; ++i) {
        s.Step();
        EXPECT_FLOAT_EQ(0.f, s.k.speed);
        EXPECT_NEAR(10.f, s.k.x, 1e-6f);
        EXPECT_NEAR(20.f, s.k.z, 1e-6f);
        EXPECT_FLOAT_EQ(0.3f, s.k.yaw);
    }
    // 第 40 tick 末仍差一点（spin_t≈-0.0167），第 41 tick 结束归 0（1.35s 在 30Hz 下向上取整 41 tick）
    EXPECT_LT(s.k.spin_t, 0.f);
    s.Step();
    EXPECT_FLOAT_EQ(0.f, s.k.spin_t);
    EXPECT_EQ(s.k.flags & 0x40, 0);
    EXPECT_FLOAT_EQ(0.f, s.k.speed);
    EXPECT_EQ(s.k.flags & 0x40, 0);
    // 下一 tick 正常起步（晕眩当中已结束）
    s.Step();
    EXPECT_GT(s.k.speed, 0.f);
    EXPECT_GT(s.k.z, 20.f);
    EXPECT_NEAR(dt, 1.f / 30.f, 1e-7f);
}

TEST(ItemPhysics, HitKartSkipsCarCollisionDuringSpinAndStun) {
    auto track = MakeSquareTrack(500.f);
    Tuning t = MakeTuning();
    KartInput in[2] = {{0.f, 0.f, 0.f, 0}, {0.f, 0.f, 0.f, 0}};
    // 香蕉失控窗口（spin_t > 0）：重叠不推开
    {
        KartState k[2] = {MakeKart(0.f, 0.f, 0.f, 0.f, 0), MakeKart(0.f, 1.f, 0.f, 0.f, 1)};
        k[0].spin_t = 0.5f;
        ASSERT_EQ(sim_step(k, 2, in, track.data(), (int)track.size(), &t, 1.f / 30.f), 0);
        EXPECT_NEAR(1.f, std::hypot(k[1].x - k[0].x, k[1].z - k[0].z), 1e-5f);
        EXPECT_NEAR(k[0].x, 0.f, 1e-6f);
        EXPECT_NEAR(k[1].z, 1.f, 1e-6f);
        // 窗口结束后恢复碰撞
        k[0].spin_t = 0.f;
        ASSERT_EQ(sim_step(k, 2, in, track.data(), (int)track.size(), &t, 1.f / 30.f), 0);
        EXPECT_NEAR(2.4f, std::hypot(k[1].x - k[0].x, k[1].z - k[0].z), 1e-3f);
    }
    // 导弹晕眩窗口（spin_t < 0）：重叠不推开
    {
        KartState k[2] = {MakeKart(0.f, 0.f, 0.f, 0.f, 0), MakeKart(0.f, 1.f, 0.f, 0.f, 1)};
        k[1].spin_t = -1.35f;
        ASSERT_EQ(sim_step(k, 2, in, track.data(), (int)track.size(), &t, 1.f / 30.f), 0);
        EXPECT_NEAR(1.f, std::hypot(k[1].x - k[0].x, k[1].z - k[0].z), 1e-5f);
        EXPECT_NEAR(k[0].z, 0.f, 1e-6f);
        EXPECT_NEAR(k[1].z, 1.f, 1e-6f);
    }
    // 扫掠路径同样跳过受击窗口：高速擦边布局（同 CarCollisionSweptCatchesHighSpeedGlancing）不触发
    {
        KartState k[2] = {MakeKart(0.f, 0.f, -1.5707964f, 30.f, 0), MakeKart(-1.0f, 2.3f, 1.5707964f, 30.f, 1)};
        k[1].spin_t = 0.5f;
        ASSERT_EQ(sim_step(k, 2, in, track.data(), (int)track.size(), &t, 1.f / 30.f), 0);
        EXPECT_GT(k[0].speed, 29.5f);
        EXPECT_GT(k[1].speed, 29.5f);
    }
}

TEST(Vehicle, FixedDtConsistent) {
    auto track = MakeSquareTrack(500.f);
    Tuning t = MakeTuning();
    KartInput in{0.f, 1.f, 0.f, 0};
    KartState a = MakeKart(0.f, 0.f, 0.f, 0.f);
    for (int i = 0; i < 30; ++i) ASSERT_EQ(sim_step(&a, 1, &in, track.data(), (int)track.size(), &t, 1.f / 30.f), 0);
    KartState b = MakeKart(0.f, 0.f, 0.f, 0.f);
    for (int i = 0; i < 60; ++i) ASSERT_EQ(sim_step(&b, 1, &in, track.data(), (int)track.size(), &t, 1.f / 60.f), 0);
    EXPECT_NEAR(a.speed, b.speed, 1e-3f);
    EXPECT_NEAR(a.speed, 10.5f, 0.02f);
    EXPECT_NEAR(a.z, b.z, 0.12f);
}

TEST(Sim, StepRejectsInvalidArgsAndTracksProgress) {
    auto track = MakeSquareTrack(500.f);
    Tuning t = MakeTuning();
    KartState k = MakeKart(0.f, 0.f, 0.f, 10.f);
    KartInput in{0.f, 1.f, 0.f, 0};
    EXPECT_EQ(sim_step(nullptr, 1, &in, track.data(), (int)track.size(), &t, 1.f / 30.f), -1);
    EXPECT_EQ(sim_step(&k, 0, &in, track.data(), (int)track.size(), &t, 1.f / 30.f), -1);
    EXPECT_EQ(sim_step(&k, 1, &in, track.data(), (int)track.size(), &t, 0.f), -2);
    Tuning bad = MakeTuning();
    bad.MAX_SPEED = 0.f;
    EXPECT_EQ(sim_step(&k, 1, &in, track.data(), (int)track.size(), &bad, 1.f / 30.f), -3);
    bad = MakeTuning();
    bad.TURN_SPEED_FACTOR = 0.f;
    EXPECT_EQ(sim_step(&k, 1, &in, track.data(), (int)track.size(), &bad, 1.f / 30.f), -3);
    bad = MakeTuning();
    bad.DRIFT_MIN_STEER = 0.f;  // 唯一允许为 0 的字段
    EXPECT_EQ(sim_step(&k, 1, &in, track.data(), (int)track.size(), &bad, 1.f / 30.f), 0);
    bad = MakeTuning();
    bad.DRIFT_SLIP_MAX = 0.f;
    EXPECT_EQ(sim_step(&k, 1, &in, track.data(), (int)track.size(), &bad, 1.f / 30.f), -3);
    EXPECT_EQ(sim_step(&k, 1, &in, nullptr, 0, &t, 1.f / 30.f), -4);
    // 正常 tick 后写入投影进度与 flags
    KartState p = MakeKart(0.f, 0.f, 0.f, 10.f);
    ASSERT_EQ(sim_step(&p, 1, &in, track.data(), (int)track.size(), &t, 1.f / 30.f), 0);
    EXPECT_NE(p.seg, (uint16_t)TC_TRACK_NO_SEG);
    EXPECT_GT(p.s, 0.f);
    EXPECT_GT(p.z, 0.f);
    EXPECT_EQ((int)p.laps_done, 0);
    EXPECT_EQ((int)p.next_cp, 1);
    EXPECT_EQ((int)p.rank, 1);  // rank 由规则层回填，sim 不动
    EXPECT_EQ((int)p.drift_charge, 0);
    EXPECT_FLOAT_EQ(p.y, 0.f);
    EXPECT_EQ((int)p.flags, 0);
    EXPECT_FLOAT_EQ(p.slip, 0.f);
    EXPECT_EQ((int)p.drift_dir, 0);
    // 倒车 flags bit2
    KartState r = MakeKart(0.f, 50.f, 0.f, -2.f);
    KartInput br{0.f, 0.f, 1.f, 0};
    ASSERT_EQ(sim_step(&r, 1, &br, track.data(), (int)track.size(), &t, 1.f / 30.f), 0);
    EXPECT_LT(r.speed, 0.f);
    EXPECT_NE(r.flags & 4, 0);
}
