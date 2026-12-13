#include <gtest/gtest.h>
#include "simcore/sim.h"

TEST(Sim, ThrottleMovesForward) {
    // 约定 forward = (sin(yaw), cos(yaw))，yaw=0 朝 +z（与 Unity 一致）
    KartState k{1, 0, 0, 0, 0, 0, 0};
    KartInput in[1] = {{0.f, 1.f, 0.f, 0}};
    float half[2] = {50.f, 50.f};
    for (int i = 0; i < 30; ++i) sim_step(&k, 1, in, half, 1.f/30.f);
    EXPECT_FLOAT_EQ(k.x, 0.f);       // 直行 yaw=0 不偏航
    EXPECT_GT(k.z, 3.0f);            // 1s 加速后应前进超过 3m
    EXPECT_LT(k.z, 15.0f);
}

TEST(Sim, SteeringTurnsYaw) {
    KartState k{1, 0, 0, 0, 0, 10, 0};
    KartInput in[1] = {{1.f, 1.f, 0.f, 0}};
    float half[2] = {50.f, 50.f};
    for (int i = 0; i < 15; ++i) sim_step(&k, 1, in, half, 1.f/30.f);
    EXPECT_GT(k.yaw, 0.05f);
}

TEST(Sim, BrakeStopsAndClampsZero) {
    KartState k{1, 0, 0, 0, 0, 5, 0};
    KartInput in[1] = {{0.f, 0.f, 1.f, 0}};
    float half[2] = {50.f, 50.f};
    for (int i = 0; i < 60; ++i) sim_step(&k, 1, in, half, 1.f/30.f);
    EXPECT_FLOAT_EQ(k.speed, 0.f);
}

TEST(Sim, ArenaClampSlows) {
    // yaw = pi/2 朝 +x 方向，确保本步真的会撞到 x=50 的墙
    KartState k{1, 49.9f, 0, 0, 1.5707964f, 30, 0};
    KartInput in[1] = {{0.f, 1.f, 0.f, 0}};
    float half[2] = {50.f, 50.f};
    sim_step(&k, 1, in, half, 1.f/30.f);
    EXPECT_LE(k.x, 50.0f);
    EXPECT_LT(k.speed, 30.0f);
}
