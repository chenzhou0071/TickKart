#include <gtest/gtest.h>
#include "simcore/items.h"
#include "simcore/sim.h"
#include <cmath>
#include <cstddef>
#include <cstring>

namespace {

const float kDt = 1.f / 30.f;
const float kPi = 3.14159265358979323846f;
const float kTwoPi = 6.28318530717958647692f;

ItemConfig MakeConfig() {
    ItemConfig c = {};
    c.PICKUP_RADIUS = 2.5f;
    c.BOX_RESPAWN_S = 3.0f;
    c.MISSILE_SPEED = 40.0f;
    c.MISSILE_TURN_RATE = 2.2f;
    c.MISSILE_HIT_RADIUS = 1.8f;
    c.MISSILE_SPIN_S = 1.35f;
    c.MISSILE_SLOW_S = 1.5f;
    c.MISSILE_SLOW_FACTOR = 0.4f;
    c.MISSILE_LAUNCH_FORWARD_M = 1.5f;
    c.BANANA_MAX_PER_OWNER = 2.0f;
    c.BANANA_HIT_RADIUS = 1.6f;
    c.BANANA_SPIN_S = 1.2f;
    c.BANANA_SLOW_S = 1.4f;
    c.BANANA_SLOW_FACTOR = 0.3f;
    c.BANANA_DROP_BACK_M = 1.5f;
    c.SPIN_TURNS = 2.0f;
    return c;
}

KartState MakeKart(float x, float z, float yaw = 0.f, uint8_t id = 0) {
    KartState k = {};
    k.id = id;
    k.x = x;
    k.z = z;
    k.yaw = yaw;
    k.speed = 20.f;
    k.next_cp = 1;
    k.seg = 0xFFFF;
    k.laps_done = 0;
    k.rank = (uint8_t)(id + 1);
    k.slow_factor = 1.f;
    return k;
}

ItemBox MakeBox(float x, float z, uint8_t active = 1, float respawn_t = 0.f) {
    ItemBox b = {};
    b.x = x;
    b.z = z;
    b.active = active;
    b.respawn_t = respawn_t;
    return b;
}

ItemMissile MakeMissile(uint8_t id, uint8_t owner, uint8_t active, float x, float z, float yaw,
                        int8_t target) {
    ItemMissile m = {};
    m.id = id;
    m.owner = owner;
    m.active = active;
    m.x = x;
    m.z = z;
    m.yaw = yaw;
    m.target = target;
    return m;
}

ItemBanana MakeBanana(uint8_t id, uint8_t owner, uint8_t active, float x, float z, float age) {
    ItemBanana b = {};
    b.id = id;
    b.owner = owner;
    b.active = active;
    b.x = x;
    b.z = z;
    b.age = age;
    return b;
}

}  // namespace

TEST(ItemsSize, StructSizesOffsetsAndConstants) {
    EXPECT_EQ(64, (int)sizeof(ItemConfig));
    EXPECT_EQ(16, (int)sizeof(ItemBox));
    EXPECT_EQ(20, (int)sizeof(ItemMissile));
    EXPECT_EQ(16, (int)sizeof(ItemBanana));
    EXPECT_EQ(2, (int)sizeof(ItemPick));
    EXPECT_EQ(4, (int)sizeof(ItemHit));

    EXPECT_EQ(0, (int)offsetof(ItemBox, x));
    EXPECT_EQ(4, (int)offsetof(ItemBox, z));
    EXPECT_EQ(8, (int)offsetof(ItemBox, respawn_t));
    EXPECT_EQ(12, (int)offsetof(ItemBox, active));
    EXPECT_EQ(0, (int)offsetof(ItemMissile, id));
    EXPECT_EQ(1, (int)offsetof(ItemMissile, owner));
    EXPECT_EQ(2, (int)offsetof(ItemMissile, active));
    EXPECT_EQ(4, (int)offsetof(ItemMissile, x));
    EXPECT_EQ(8, (int)offsetof(ItemMissile, z));
    EXPECT_EQ(12, (int)offsetof(ItemMissile, yaw));
    EXPECT_EQ(16, (int)offsetof(ItemMissile, target));
    EXPECT_EQ(0, (int)offsetof(ItemBanana, id));
    EXPECT_EQ(1, (int)offsetof(ItemBanana, owner));
    EXPECT_EQ(2, (int)offsetof(ItemBanana, active));
    EXPECT_EQ(4, (int)offsetof(ItemBanana, x));
    EXPECT_EQ(8, (int)offsetof(ItemBanana, z));
    EXPECT_EQ(12, (int)offsetof(ItemBanana, age));
    EXPECT_EQ(0, (int)offsetof(ItemPick, kart));
    EXPECT_EQ(1, (int)offsetof(ItemPick, box));
    EXPECT_EQ(0, (int)offsetof(ItemHit, source));
    EXPECT_EQ(1, (int)offsetof(ItemHit, attacker));
    EXPECT_EQ(2, (int)offsetof(ItemHit, target));
    EXPECT_EQ(3, (int)offsetof(ItemHit, entity_id));

    EXPECT_EQ(0, TC_ITEM_NONE);
    EXPECT_EQ(1, TC_ITEM_BOOST);
    EXPECT_EQ(2, TC_ITEM_MISSILE);
    EXPECT_EQ(3, TC_ITEM_BANANA);
    EXPECT_EQ(16, TC_ITEM_MAX_BOXES);
    EXPECT_EQ(8, TC_ITEM_MAX_MISSILES);
    EXPECT_EQ(8, TC_ITEM_MAX_BANANAS);
    EXPECT_EQ(0x10, TC_FLAG_SPIN);
    EXPECT_EQ(0x20, TC_FLAG_SLOW);
    EXPECT_EQ(0x40, TC_FLAG_STUN);
}

TEST(ItemsConfig, ValidAndInvalidFields) {
    ItemConfig cfg = MakeConfig();
    EXPECT_EQ(1, tc_items_config_valid(&cfg));
    EXPECT_EQ(0, tc_items_config_valid(nullptr));

    auto valid_with = [](int idx, float v) {
        ItemConfig c = MakeConfig();
        float tmp[16];
        std::memcpy(tmp, &c, sizeof tmp);
        tmp[idx] = v;
        std::memcpy(&c, tmp, sizeof c);
        return tc_items_config_valid(&c);
    };
    for (int i = 0; i < 16; ++i) {
        EXPECT_EQ(0, valid_with(i, NAN)) << "field " << i;
        EXPECT_EQ(0, valid_with(i, INFINITY)) << "field " << i;
        EXPECT_EQ(0, valid_with(i, -INFINITY)) << "field " << i;
        if (i == 7 || i == 13) {
            // 两个 SLOW_FACTOR ∈ (0, 1]
            EXPECT_EQ(1, valid_with(i, 1.0f)) << "field " << i;
            EXPECT_EQ(1, valid_with(i, 0.01f)) << "field " << i;
            EXPECT_EQ(0, valid_with(i, 0.0f)) << "field " << i;
            EXPECT_EQ(0, valid_with(i, -0.5f)) << "field " << i;
            EXPECT_EQ(0, valid_with(i, 1.0001f)) << "field " << i;
        } else if (i == 9) {
            // BANANA_MAX_PER_OWNER 整数且 ∈ [1, 8]
            EXPECT_EQ(1, valid_with(i, 1.0f)) << "field " << i;
            EXPECT_EQ(1, valid_with(i, 8.0f)) << "field " << i;
            EXPECT_EQ(0, valid_with(i, 0.0f)) << "field " << i;
            EXPECT_EQ(0, valid_with(i, 9.0f)) << "field " << i;
            EXPECT_EQ(0, valid_with(i, 2.5f)) << "field " << i;
        } else {
            EXPECT_EQ(1, valid_with(i, 0.01f)) << "field " << i;
            EXPECT_EQ(0, valid_with(i, 0.0f)) << "field " << i;
            EXPECT_EQ(0, valid_with(i, -1.0f)) << "field " << i;
        }
    }
}

TEST(ItemsBoxes, PickupRadiusBoundary) {
    ItemConfig cfg = MakeConfig();
    ItemPick picks[4] = {};
    int n = 0;

    // 距离恰好 = PICKUP_RADIUS 命中
    ItemBox box = MakeBox(10.f, 0.f);
    KartState k = MakeKart(7.5f, 0.f);
    ASSERT_EQ(0, tc_items_boxes_step(&box, 1, &k, 1, 0x1, &cfg, kDt, picks, 4, &n));
    ASSERT_EQ(1, n);
    EXPECT_EQ(0, (int)picks[0].kart);
    EXPECT_EQ(0, (int)picks[0].box);
    EXPECT_EQ(0, (int)box.active);
    EXPECT_FLOAT_EQ(3.0f, box.respawn_t);
    EXPECT_EQ(0, (int)k.item);  // karts 只读，物品槽由规则层写入

    // 略大于半径不命中
    ItemBox box2 = MakeBox(10.f, 0.f);
    KartState k2 = MakeKart(7.49f, 0.f);
    n = 99;
    ASSERT_EQ(0, tc_items_boxes_step(&box2, 1, &k2, 1, 0x1, &cfg, kDt, picks, 4, &n));
    EXPECT_EQ(0, n);
    EXPECT_EQ(1, (int)box2.active);
    EXPECT_FLOAT_EQ(0.f, box2.respawn_t);
}

TEST(ItemsBoxes, ActiveMaskAndOccupiedSlot) {
    ItemConfig cfg = MakeConfig();
    ItemPick picks[2] = {};
    int n = 0;

    // 不在 active_mask 不拾取
    ItemBox box = MakeBox(0.f, 0.f);
    KartState k = MakeKart(0.f, 0.f);
    ASSERT_EQ(0, tc_items_boxes_step(&box, 1, &k, 1, 0x0, &cfg, kDt, picks, 2, &n));
    EXPECT_EQ(0, n);
    EXPECT_EQ(1, (int)box.active);

    // 物品槽非空不拾取，箱不进冷却
    k.item = 2;
    n = 99;
    ASSERT_EQ(0, tc_items_boxes_step(&box, 1, &k, 1, 0x1, &cfg, kDt, picks, 2, &n));
    EXPECT_EQ(0, n);
    EXPECT_EQ(1, (int)box.active);
    EXPECT_FLOAT_EQ(0.f, box.respawn_t);
    EXPECT_EQ(2, (int)k.item);
}

TEST(ItemsBoxes, ContentionNearestAndTieLowerIndex) {
    ItemConfig cfg = MakeConfig();
    ItemPick picks[2] = {};
    int n = 0;

    // 两车争一箱取最近
    ItemBox box = MakeBox(0.f, 0.f);
    KartState karts[2] = {MakeKart(2.f, 0.f, 0.f, 1), MakeKart(1.f, 0.f, 0.f, 2)};
    ASSERT_EQ(0, tc_items_boxes_step(&box, 1, karts, 2, 0x3, &cfg, kDt, picks, 2, &n));
    ASSERT_EQ(1, n);
    EXPECT_EQ(1, (int)picks[0].kart);

    // 平局取小下标（0 号在 +1，1 号在 -1，距离相同）
    ItemBox box2 = MakeBox(0.f, 0.f);
    KartState karts2[2] = {MakeKart(1.f, 0.f), MakeKart(-1.f, 0.f)};
    n = 0;
    ASSERT_EQ(0, tc_items_boxes_step(&box2, 1, karts2, 2, 0x3, &cfg, kDt, picks, 2, &n));
    ASSERT_EQ(1, n);
    EXPECT_EQ(0, (int)picks[0].kart);
}

TEST(ItemsBoxes, OnePickPerKartPerCallBoxIndexAscending) {
    ItemConfig cfg = MakeConfig();
    ItemPick picks[2] = {};
    int n = 0;

    // 一车两箱：每次调用只拾一箱，箱下标升序
    ItemBox boxes[2] = {MakeBox(0.f, 0.f), MakeBox(0.f, 1.f)};
    KartState k = MakeKart(0.f, 0.f);
    ASSERT_EQ(0, tc_items_boxes_step(boxes, 2, &k, 1, 0x1, &cfg, kDt, picks, 2, &n));
    ASSERT_EQ(1, n);
    EXPECT_EQ(0, (int)picks[0].box);
    EXPECT_EQ(0, (int)boxes[0].active);
    EXPECT_EQ(1, (int)boxes[1].active);
    n = 0;
    ASSERT_EQ(0, tc_items_boxes_step(boxes, 2, &k, 1, 0x1, &cfg, kDt, picks, 2, &n));
    ASSERT_EQ(1, n);
    EXPECT_EQ(1, (int)picks[0].box);

    // 两车两箱：各拾一个，按箱下标升序记录
    ItemBox boxes2[2] = {MakeBox(0.f, 0.f), MakeBox(0.f, 0.5f)};
    KartState karts[2] = {MakeKart(0.f, 0.f), MakeKart(0.f, 0.5f)};
    n = 0;
    ASSERT_EQ(0, tc_items_boxes_step(boxes2, 2, karts, 2, 0x3, &cfg, kDt, picks, 2, &n));
    ASSERT_EQ(2, n);
    EXPECT_EQ(0, (int)picks[0].kart);
    EXPECT_EQ(0, (int)picks[0].box);
    EXPECT_EQ(1, (int)picks[1].kart);
    EXPECT_EQ(1, (int)picks[1].box);
}

TEST(ItemsBoxes, RespawnExactTimingAndPickupOnRespawnTick) {
    ItemConfig cfg = MakeConfig();
    ItemPick picks[2] = {};
    int n = 0;

    // 0.1 s ≈ 3 tick；active 箱的 respawn_t 不递减
    ItemBox two[2] = {MakeBox(10.f, 10.f, 0, 0.1f), MakeBox(20.f, 20.f, 1, 0.5f)};
    KartState k = MakeKart(0.f, 0.f);
    ASSERT_EQ(0, tc_items_boxes_step(two, 2, &k, 1, 0x1, &cfg, kDt, picks, 2, &n));
    EXPECT_EQ(0, n);
    EXPECT_NEAR(0.1f - kDt, two[0].respawn_t, 1e-5f);
    EXPECT_EQ(0, (int)two[0].active);
    EXPECT_FLOAT_EQ(0.5f, two[1].respawn_t);
    ASSERT_EQ(0, tc_items_boxes_step(two, 2, &k, 1, 0x1, &cfg, kDt, picks, 2, &n));
    EXPECT_EQ(0, (int)two[0].active);
    EXPECT_GT(two[0].respawn_t, 0.f);
    ASSERT_EQ(0, tc_items_boxes_step(two, 2, &k, 1, 0x1, &cfg, kDt, picks, 2, &n));
    EXPECT_EQ(1, (int)two[0].active);
    EXPECT_FLOAT_EQ(0.f, two[0].respawn_t);

    // BOX_RESPAWN_S = 3.0 s：第 89 tick 仍未重生，第 90 tick 重生
    ItemBox rb = MakeBox(10.f, 10.f, 0, cfg.BOX_RESPAWN_S);
    for (int i = 0; i < 89; ++i) {
        n = 0;
        ASSERT_EQ(0, tc_items_boxes_step(&rb, 1, &k, 1, 0x1, &cfg, kDt, picks, 2, &n));
        ASSERT_EQ(0, n);
        ASSERT_EQ(0, (int)rb.active) << "tick " << i;
    }
    EXPECT_GT(rb.respawn_t, 0.f);
    n = 0;
    ASSERT_EQ(0, tc_items_boxes_step(&rb, 1, &k, 1, 0x1, &cfg, kDt, picks, 2, &n));
    EXPECT_EQ(1, (int)rb.active);
    EXPECT_FLOAT_EQ(0.f, rb.respawn_t);

    // 重生当 tick 可被拾取：0.05 s 第 2 tick 重生并立刻被站在箱上的车拾取
    ItemBox box3 = MakeBox(0.f, 0.f, 0, 0.05f);
    KartState k3 = MakeKart(0.f, 0.f);
    n = 0;
    ASSERT_EQ(0, tc_items_boxes_step(&box3, 1, &k3, 1, 0x1, &cfg, kDt, picks, 2, &n));
    EXPECT_EQ(0, n);
    EXPECT_EQ(0, (int)box3.active);
    EXPECT_GT(box3.respawn_t, 0.f);
    n = 0;
    ASSERT_EQ(0, tc_items_boxes_step(&box3, 1, &k3, 1, 0x1, &cfg, kDt, picks, 2, &n));
    ASSERT_EQ(1, n);
    EXPECT_EQ(0, (int)picks[0].kart);
    EXPECT_EQ(0, (int)picks[0].box);
    EXPECT_EQ(0, (int)box3.active);
    EXPECT_FLOAT_EQ(3.0f, box3.respawn_t);
}

TEST(ItemsBoxes, OutCapStopsRecordingWithoutRollback) {
    ItemConfig cfg = MakeConfig();
    ItemBox boxes[2] = {MakeBox(0.f, 0.f), MakeBox(0.f, 10.f)};
    KartState karts[2] = {MakeKart(0.f, 0.f), MakeKart(0.f, 10.f)};
    ItemPick picks[1] = {};
    int n = 0;
    ASSERT_EQ(0, tc_items_boxes_step(boxes, 2, karts, 2, 0x3, &cfg, kDt, picks, 1, &n));
    EXPECT_EQ(1, n);
    EXPECT_EQ(0, (int)picks[0].box);
    EXPECT_EQ(0, (int)boxes[0].active);
    EXPECT_EQ(0, (int)boxes[1].active);
    EXPECT_FLOAT_EQ(3.0f, boxes[0].respawn_t);
    EXPECT_FLOAT_EQ(3.0f, boxes[1].respawn_t);
}

TEST(ItemsBoxes, InvalidArgsReturnNegativeAndNoModify) {
    ItemConfig cfg = MakeConfig();
    ItemBox box = MakeBox(0.f, 0.f);
    KartState k = MakeKart(0.f, 0.f);
    ItemPick picks[2] = {};
    int n = 77;
    const ItemBox box_before = box;

    EXPECT_LT(tc_items_boxes_step(nullptr, 1, &k, 1, 0x1, &cfg, kDt, picks, 2, &n), 0);
    EXPECT_LT(tc_items_boxes_step(&box, 1, nullptr, 1, 0x1, &cfg, kDt, picks, 2, &n), 0);
    EXPECT_LT(tc_items_boxes_step(&box, 1, &k, 1, 0x1, nullptr, kDt, picks, 2, &n), 0);
    EXPECT_LT(tc_items_boxes_step(&box, 1, &k, 1, 0x1, &cfg, kDt, nullptr, 2, &n), 0);
    EXPECT_LT(tc_items_boxes_step(&box, 1, &k, 1, 0x1, &cfg, kDt, picks, 2, nullptr), 0);
    EXPECT_EQ(77, n);

    EXPECT_LT(tc_items_boxes_step(&box, -1, &k, 1, 0x1, &cfg, kDt, picks, 2, &n), 0);
    EXPECT_LT(tc_items_boxes_step(&box, TC_ITEM_MAX_BOXES + 1, &k, 1, 0x1, &cfg, kDt, picks, 2, &n), 0);
    EXPECT_LT(tc_items_boxes_step(&box, 1, &k, -1, 0x1, &cfg, kDt, picks, 2, &n), 0);
    EXPECT_LT(tc_items_boxes_step(&box, 1, &k, 9, 0x1, &cfg, kDt, picks, 2, &n), 0);
    EXPECT_LT(tc_items_boxes_step(&box, 1, &k, 1, 0x1, &cfg, kDt, picks, -1, &n), 0);

    EXPECT_LT(tc_items_boxes_step(&box, 1, &k, 1, 0x1, &cfg, 0.f, picks, 2, &n), 0);
    EXPECT_LT(tc_items_boxes_step(&box, 1, &k, 1, 0x1, &cfg, -kDt, picks, 2, &n), 0);
    EXPECT_LT(tc_items_boxes_step(&box, 1, &k, 1, 0x1, &cfg, NAN, picks, 2, &n), 0);
    EXPECT_LT(tc_items_boxes_step(&box, 1, &k, 1, 0x1, &cfg, INFINITY, picks, 2, &n), 0);

    ItemConfig bad = MakeConfig();
    bad.PICKUP_RADIUS = -1.f;
    EXPECT_LT(tc_items_boxes_step(&box, 1, &k, 1, 0x1, &bad, kDt, picks, 2, &n), 0);

    EXPECT_EQ(77, n);
    EXPECT_EQ(0, std::memcmp(&box, &box_before, sizeof box));
}

TEST(ItemsMissile, FirePositionSlotAndFull) {
    ItemConfig cfg = MakeConfig();
    KartState karts[2] = {MakeKart(10.f, 20.f, kPi * 0.5f, 1), MakeKart(0.f, 0.f, 0.f, 2)};
    karts[0].s = 0.8f;  // owner 第 1，锁第 2
    karts[1].s = 0.5f;
    ItemMissile missiles[8] = {};

    ASSERT_EQ(1, tc_items_fire_missile(missiles, 8, 7, 0, karts, 2, 0x3, &cfg));
    ASSERT_EQ(1, (int)missiles[0].active);
    EXPECT_EQ(7, (int)missiles[0].id);
    EXPECT_EQ(0, (int)missiles[0].owner);
    EXPECT_NEAR(11.5f, missiles[0].x, 1e-4f);  // 10 + sin(π/2)*1.5
    EXPECT_NEAR(20.f, missiles[0].z, 1e-4f);
    // 发射即在车头朝锁定目标 kart1(0,0)
    EXPECT_NEAR(std::atan2(-11.5f, -20.f), missiles[0].yaw, 1e-5f);
    EXPECT_EQ(1, (int)missiles[0].target);
    EXPECT_EQ(0, (int)missiles[0].pad);
    EXPECT_EQ(0, (int)missiles[0].pad2[0]);
    for (int i = 1; i < 8; ++i) EXPECT_EQ(0, (int)missiles[i].active);

    // 第二发写下一个空槽（owner1 进度 0.5，锁最前 kart0）
    ASSERT_EQ(1, tc_items_fire_missile(missiles, 8, 8, 1, karts, 2, 0x3, &cfg));
    ASSERT_EQ(1, (int)missiles[1].active);
    EXPECT_EQ(8, (int)missiles[1].id);
    EXPECT_EQ(1, (int)missiles[1].owner);
    EXPECT_EQ(0, (int)missiles[1].target);
    EXPECT_NEAR(0.f, missiles[1].x, 1e-5f);
    EXPECT_NEAR(1.5f, missiles[1].z, 1e-5f);  // yaw=0 → z+1.5
    EXPECT_NEAR(std::atan2(10.f, 18.5f), missiles[1].yaw, 1e-5f);  // 朝锁定目标 kart0(10,20)

    // 满槽返回 0 且不修改
    ItemMissile full[8];
    for (int i = 0; i < 8; ++i) {
        full[i] = MakeMissile((uint8_t)(i + 1), 0, 1, (float)i, 0.f, 0.f, -1);
    }
    ItemMissile snapshot[8];
    std::memcpy(snapshot, full, sizeof full);
    EXPECT_EQ(0, tc_items_fire_missile(full, 8, 9, 0, karts, 2, 0x3, &cfg));
    EXPECT_EQ(0, std::memcmp(snapshot, full, sizeof full));
}

TEST(ItemsMissile, FireTargetSelectionRules) {
    ItemConfig cfg = MakeConfig();
    ItemMissile m[8] = {};

    // 跨圈进度 laps_done + s：kart2 = 1.5 最前
    KartState karts[4] = {MakeKart(0, 0, 0, 1), MakeKart(1, 0, 0, 2),
                          MakeKart(2, 0, 0, 3), MakeKart(3, 0, 0, 4)};
    karts[0].laps_done = 0; karts[0].s = 0.95f;
    karts[1].laps_done = 1; karts[1].s = 0.2f;
    karts[2].laps_done = 1; karts[2].s = 0.5f;
    karts[3].laps_done = 0; karts[3].s = 0.9f;
    ASSERT_EQ(1, tc_items_fire_missile(m, 8, 1, 0, karts, 4, 0xF, &cfg));
    EXPECT_EQ(2, (int)m[0].target);

    // 自己第 1 名：锁第 2 名
    karts[0].laps_done = 1; karts[0].s = 0.5f;  // 1.5 第一
    karts[1].laps_done = 1; karts[1].s = 0.4f;  // 1.4 第二
    karts[2].laps_done = 0; karts[2].s = 0.9f;
    karts[3].laps_done = 0; karts[3].s = 0.1f;
    ASSERT_EQ(1, tc_items_fire_missile(m, 8, 2, 0, karts, 4, 0xF, &cfg));
    EXPECT_EQ(1, (int)m[1].target);

    // 平局取小下标 + 排除非活跃（kart3 进度最大但 mask 0x7 不含）
    karts[0].laps_done = 0; karts[0].s = 0.1f;
    karts[1].laps_done = 1; karts[1].s = 0.2f;
    karts[2].laps_done = 1; karts[2].s = 0.2f;
    karts[3].laps_done = 2; karts[3].s = 0.5f;
    ASSERT_EQ(1, tc_items_fire_missile(m, 8, 3, 0, karts, 4, 0x7, &cfg));
    EXPECT_EQ(1, (int)m[2].target);

    // 无候选（除自己外无活跃车）→ target=-1，yaw 保持 owner 朝向直线飞行
    ASSERT_EQ(1, tc_items_fire_missile(m, 8, 4, 0, karts, 4, 0x1, &cfg));
    EXPECT_EQ(-1, (int)m[3].target);
    EXPECT_FLOAT_EQ(0.f, m[3].yaw);

    // owner 自己不在 mask、其余活跃车也不在 mask → -1
    ASSERT_EQ(1, tc_items_fire_missile(m, 8, 5, 2, karts, 4, 0x4, &cfg));
    EXPECT_EQ(-1, (int)m[4].target);
    EXPECT_FLOAT_EQ(0.f, m[4].yaw);
}

TEST(ItemsMissile, FireAimsAtTargetBehindFromNose) {
    ItemConfig cfg = MakeConfig();
    // owner 第 1 名朝 +z，第 2 名在正后方 (0,-10)：导弹从车头 (0,1.5) 直接朝身后目标
    KartState karts[2] = {MakeKart(0.f, 0.f, 0.f, 1), MakeKart(0.f, -10.f, 0.f, 2)};
    karts[0].s = 0.8f;
    karts[1].s = 0.5f;
    ItemMissile m[1] = {};
    ASSERT_EQ(1, tc_items_fire_missile(m, 1, 1, 0, karts, 2, 0x3, &cfg));
    EXPECT_EQ(1, (int)m[0].target);
    EXPECT_NEAR(0.f, m[0].x, 1e-5f);
    EXPECT_NEAR(1.5f, m[0].z, 1e-5f);
    EXPECT_NEAR(std::atan2(0.f, -11.5f), m[0].yaw, 1e-5f);  // ≈ π 朝 -z

    // 下一 tick 沿该朝向朝目标飞行（往 -z），尚未进入命中距离
    ItemBanana none[1] = {};
    ItemHit hits[1] = {};
    int n = 0;
    ASSERT_EQ(0, tc_items_advance(m, 1, none, 0, karts, 2, 0x3, &cfg, kDt, hits, 1, &n));
    EXPECT_EQ(0, n);
    EXPECT_EQ(1, (int)m[0].active);
    EXPECT_NEAR(0.f, m[0].x, 1e-5f);
    EXPECT_NEAR(1.5f - cfg.MISSILE_SPEED * kDt, m[0].z, 1e-4f);
}

TEST(ItemsMissile, FireInvalidArgs) {
    ItemConfig cfg = MakeConfig();
    KartState karts[2] = {MakeKart(0, 0), MakeKart(5, 0)};
    ItemMissile m0[2] = {};
    ItemMissile before[2];
    std::memcpy(before, m0, sizeof before);

    EXPECT_LT(tc_items_fire_missile(nullptr, 8, 1, 0, karts, 2, 0x3, &cfg), 0);
    EXPECT_LT(tc_items_fire_missile(m0, 2, 1, 0, nullptr, 2, 0x3, &cfg), 0);
    EXPECT_LT(tc_items_fire_missile(m0, 2, 1, 0, karts, 2, 0x3, nullptr), 0);
    EXPECT_LT(tc_items_fire_missile(m0, 0, 1, 0, karts, 2, 0x3, &cfg), 0);
    EXPECT_LT(tc_items_fire_missile(m0, 9, 1, 0, karts, 2, 0x3, &cfg), 0);
    EXPECT_LT(tc_items_fire_missile(m0, 2, 0, 0, karts, 2, 0x3, &cfg), 0);  // id==0
    EXPECT_LT(tc_items_fire_missile(m0, 2, 1, 2, karts, 2, 0x3, &cfg), 0);  // owner 越界
    EXPECT_LT(tc_items_fire_missile(m0, 2, 1, 0, karts, -1, 0x3, &cfg), 0);
    EXPECT_LT(tc_items_fire_missile(m0, 2, 1, 0, karts, 9, 0x3, &cfg), 0);
    ItemConfig bad = MakeConfig();
    bad.SPIN_TURNS = 0.f;
    EXPECT_LT(tc_items_fire_missile(m0, 2, 1, 0, karts, 2, 0x3, &bad), 0);
    EXPECT_EQ(0, std::memcmp(before, m0, sizeof before));
}

TEST(ItemsMissile, AdvanceStraightHitsTargetWithExactValues) {
    ItemConfig cfg = MakeConfig();
    KartState karts[2] = {MakeKart(0.f, 0.f, 0.f, 1), MakeKart(0.f, 10.f, 0.f, 2)};
    karts[1].speed = 20.f;
    karts[1].drift_state = 2;
    karts[1].drift_t = 0.7f;
    karts[1].boost_t = 0.9f;
    karts[1].drift_dir = 1;
    karts[1].drift_charge = 40000;
    karts[1].slip = 0.5f;
    karts[1].item = 2;
    ItemMissile m[1] = {MakeMissile(1, 0, 1, 0.f, 0.f, 0.f, 1)};
    ItemBanana none[1] = {};
    ItemHit hits[4] = {};
    const float step = cfg.MISSILE_SPEED * kDt;
    int n = 0;

    // tick 1..6 无命中（第 6 tick z=8.0，距目标 2.0 > 1.8）
    for (int i = 0; i < 6; ++i) {
        n = 99;
        ASSERT_EQ(0, tc_items_advance(m, 1, none, 0, karts, 2, 0x3, &cfg, kDt, hits, 4, &n));
        EXPECT_EQ(0, n) << "tick " << i;
        EXPECT_EQ(1, (int)m[0].active) << "tick " << i;
        EXPECT_FLOAT_EQ(0.f, karts[1].spin_t) << "tick " << i;
        EXPECT_FLOAT_EQ(20.f, karts[1].speed) << "tick " << i;
        EXPECT_EQ(2, (int)karts[1].drift_state) << "tick " << i;
    }
    EXPECT_NEAR(0.f, m[0].x, 1e-5f);
    EXPECT_NEAR(6.f * step, m[0].z, 1e-4f);
    EXPECT_FLOAT_EQ(0.f, m[0].yaw);

    // tick 7：z=9.3333，距目标 0.6667 ≤ 1.8 命中
    n = 0;
    ASSERT_EQ(0, tc_items_advance(m, 1, none, 0, karts, 2, 0x3, &cfg, kDt, hits, 4, &n));
    ASSERT_EQ(1, n);
    EXPECT_EQ(2, (int)hits[0].source);
    EXPECT_EQ(0, (int)hits[0].attacker);
    EXPECT_EQ(1, (int)hits[0].target);
    EXPECT_EQ(1, (int)hits[0].entity_id);
    EXPECT_EQ(0, (int)m[0].active);
    EXPECT_NEAR(7.f * step, m[0].z, 1e-4f);

    const KartState& k = karts[1];
    EXPECT_FLOAT_EQ(0.f, k.speed);  // 导弹：原地晕眩，速度清零且不再减速
    EXPECT_FLOAT_EQ(-1.35f, k.spin_t);
    EXPECT_FLOAT_EQ(0.f, k.spin_rate);
    EXPECT_FLOAT_EQ(0.f, k.slow_t);
    EXPECT_FLOAT_EQ(1.f, k.slow_factor);
    EXPECT_EQ(0, (int)k.drift_state);
    EXPECT_FLOAT_EQ(0.f, k.drift_t);
    EXPECT_FLOAT_EQ(0.f, k.boost_t);
    EXPECT_EQ(0, (int)k.drift_dir);
    EXPECT_EQ(0, (int)k.drift_charge);
    EXPECT_FLOAT_EQ(0.f, k.slip);
    EXPECT_EQ(2, (int)k.item);
    // owner 不受影响
    EXPECT_FLOAT_EQ(20.f, karts[0].speed);
    EXPECT_FLOAT_EQ(0.f, karts[0].spin_t);
}

TEST(ItemsMissile, AdvanceTurnRateClampAndAngleNormalize) {
    ItemConfig cfg = MakeConfig();
    const float max_turn = cfg.MISSILE_TURN_RATE * kDt;
    const float step = cfg.MISSILE_SPEED * kDt;
    ItemBanana none[1] = {};
    ItemHit hits[2] = {};
    int n = 0;

    // 目标在右前方 (+x,+z)：desired=π/4，限幅 +max_turn，位置用新 yaw 积分
    {
        KartState karts[2] = {MakeKart(0.f, 0.f), MakeKart(10.f, 10.f)};
        ItemMissile m[1] = {MakeMissile(1, 0, 1, 0.f, 0.f, 0.f, 1)};
        ASSERT_EQ(0, tc_items_advance(m, 1, none, 0, karts, 2, 0x3, &cfg, kDt, hits, 2, &n));
        ASSERT_EQ(0, n);
        EXPECT_NEAR(max_turn, m[0].yaw, 1e-5f);
        EXPECT_NEAR(std::sin(max_turn) * step, m[0].x, 1e-5f);
        EXPECT_NEAR(std::cos(max_turn) * step, m[0].z, 1e-5f);
    }
    // 目标在左前方 (-x,+z)：desired=-π/4 → -max_turn
    {
        KartState karts[2] = {MakeKart(0.f, 0.f), MakeKart(-10.f, 10.f)};
        ItemMissile m[1] = {MakeMissile(1, 0, 1, 0.f, 0.f, 0.f, 1)};
        ASSERT_EQ(0, tc_items_advance(m, 1, none, 0, karts, 2, 0x3, &cfg, kDt, hits, 2, &n));
        EXPECT_NEAR(-max_turn, m[0].yaw, 1e-5f);
    }
    // 角度归一 (-π, π]：yaw=-3.0、目标在正后方 (0,-10) desired=π
    // diff=π-(-3.0)=6.1416 → 归一 -0.1416 → 限幅 -max_turn
    {
        KartState karts[2] = {MakeKart(0.f, 0.f), MakeKart(0.f, -10.f)};
        ItemMissile m[1] = {MakeMissile(1, 0, 1, 0.f, 0.f, -3.0f, 1)};
        ASSERT_EQ(0, tc_items_advance(m, 1, none, 0, karts, 2, 0x3, &cfg, kDt, hits, 2, &n));
        EXPECT_NEAR(-3.0f - max_turn, m[0].yaw, 1e-5f);
    }
    // 小角不截断：yaw 直接等于 desired
    {
        KartState karts[2] = {MakeKart(0.f, 0.f), MakeKart(0.5f, 50.f)};
        const float desired = std::atan2(0.5f, 50.f);
        ASSERT_LT(std::fabs(desired), max_turn);
        ItemMissile m[1] = {MakeMissile(1, 0, 1, 0.f, 0.f, 0.f, 1)};
        ASSERT_EQ(0, tc_items_advance(m, 1, none, 0, karts, 2, 0x3, &cfg, kDt, hits, 2, &n));
        EXPECT_NEAR(desired, m[0].yaw, 1e-6f);
    }
}

TEST(ItemsMissile, AdvanceRelocksWhenTargetInvalidOrInactive) {
    ItemConfig cfg = MakeConfig();
    ItemBanana none[1] = {};
    ItemHit hits[2] = {};
    int n = 0;

    // target 越界 (7) → 按进度最大重锁：kart1 laps=1,s=0.2 (1.2) > kart2 s=0.9
    {
        KartState karts[3] = {MakeKart(0.f, 0.f), MakeKart(10.f, 10.f), MakeKart(-10.f, 10.f)};
        karts[1].laps_done = 1; karts[1].s = 0.2f;
        karts[2].laps_done = 0; karts[2].s = 0.9f;
        ItemMissile m[1] = {MakeMissile(1, 0, 1, 0.f, 0.f, 0.f, 7)};
        ASSERT_EQ(0, tc_items_advance(m, 1, none, 0, karts, 3, 0x7, &cfg, kDt, hits, 2, &n));
        EXPECT_EQ(1, (int)m[0].target);
        EXPECT_EQ(1, (int)m[0].active);
    }
    // target 不在 active_mask → 重锁当前最前其他活跃车
    {
        KartState karts[3] = {MakeKart(0.f, 0.f), MakeKart(10.f, 10.f), MakeKart(-10.f, 10.f)};
        karts[1].laps_done = 0; karts[1].s = 0.3f;
        karts[2].laps_done = 0; karts[2].s = 0.9f;
        ItemMissile m[1] = {MakeMissile(1, 0, 1, 0.f, 0.f, 0.f, 1)};
        ASSERT_EQ(0, tc_items_advance(m, 1, none, 0, karts, 3, 0x5, &cfg, kDt, hits, 2, &n));
        EXPECT_EQ(2, (int)m[0].target);
    }
    // 无候选 → target=-1，直线飞行（yaw 不变），不消失
    {
        KartState karts[2] = {MakeKart(5.f, 5.f), MakeKart(10.f, 10.f)};
        ItemMissile m[1] = {MakeMissile(1, 0, 1, 0.f, 0.f, 0.5f, 1)};
        ASSERT_EQ(0, tc_items_advance(m, 1, none, 0, karts, 2, 0x1, &cfg, kDt, hits, 2, &n));
        EXPECT_EQ(-1, (int)m[0].target);
        EXPECT_EQ(1, (int)m[0].active);
        EXPECT_FLOAT_EQ(0.5f, m[0].yaw);
        EXPECT_NEAR(std::sin(0.5f) * cfg.MISSILE_SPEED * kDt, m[0].x, 1e-5f);
        EXPECT_NEAR(std::cos(0.5f) * cfg.MISSILE_SPEED * kDt, m[0].z, 1e-5f);
        EXPECT_EQ(0, n);
    }
}

TEST(ItemsMissile, AdvanceHitsOnlyLockedTarget) {
    ItemConfig cfg = MakeConfig();
    // kart2 挡在路径上 (0,5)，但锁定的是 kart1 (0,10)
    KartState karts[3] = {MakeKart(0.f, 0.f), MakeKart(0.f, 10.f), MakeKart(0.f, 5.f)};
    ItemMissile m[1] = {MakeMissile(1, 0, 1, 0.f, 0.f, 0.f, 1)};
    ItemBanana none[1] = {};
    ItemHit hits[2] = {};
    int n = 0;
    for (int i = 0; i < 4; ++i) {
        ASSERT_EQ(0, tc_items_advance(m, 1, none, 0, karts, 3, 0x7, &cfg, kDt, hits, 2, &n));
        ASSERT_EQ(0, n) << "tick " << i;
        ASSERT_EQ(1, (int)m[0].active) << "tick " << i;
    }
    // 第 4 tick 导弹 z=5.3333，距 kart2 0.3333 但不触发
    EXPECT_FLOAT_EQ(0.f, karts[2].spin_t);
    EXPECT_FLOAT_EQ(20.f, karts[2].speed);
    // 第 7 tick 命中 kart1
    for (int i = 4; i < 7; ++i) {
        ASSERT_EQ(0, tc_items_advance(m, 1, none, 0, karts, 3, 0x7, &cfg, kDt, hits, 2, &n));
    }
    ASSERT_EQ(1, n);
    EXPECT_EQ(1, (int)hits[0].target);
    EXPECT_EQ(0, (int)karts[2].spin_t);
    EXPECT_FLOAT_EQ(0.f, karts[1].speed);
    EXPECT_FLOAT_EQ(-1.35f, karts[1].spin_t);
}

TEST(ItemsMissile, AdvanceCanBeOutrunInSharpTurnButPersistsWithoutRangeLimit) {
    ItemConfig cfg = MakeConfig();
    KartState karts[2] = {MakeKart(0.f, 0.f), MakeKart(20.f, 0.f)};
    ItemMissile m[1] = {MakeMissile(1, 0, 1, 0.f, 0.f, 0.f, 1)};
    ItemBanana none[1] = {};
    ItemHit hits[2] = {};
    int n = 0;
    int total_hits = 0;
    for (int tick = 0; tick < 300; ++tick) {
        // 目标每 tick 绕导弹当前位置半径 20 m 跳 0.5 rad（15 rad/s，远超导弹 2.2 rad/s）
        const float ang = 0.5f * (float)(tick + 1);
        karts[1].x = m[0].x + std::cos(ang) * 20.f;
        karts[1].z = m[0].z + std::sin(ang) * 20.f;
        ASSERT_EQ(0, tc_items_advance(m, 1, none, 0, karts, 2, 0x3, &cfg, kDt, hits, 2, &n));
        total_hits += n;
        ASSERT_EQ(1, (int)m[0].active) << "tick " << tick;
        ASSERT_EQ(0, (int)karts[1].spin_t) << "tick " << tick;
    }
    EXPECT_EQ(0, total_hits);
    EXPECT_EQ(1, (int)m[0].active);  // 10 秒后仍存在（无射程/超时失效）
    EXPECT_EQ(1, (int)m[0].target);  // 仍持续追踪
    EXPECT_FLOAT_EQ(20.f, karts[1].speed);
}

TEST(ItemsMissile, AdvanceInvalidArgs) {
    ItemConfig cfg = MakeConfig();
    KartState karts[2] = {MakeKart(0.f, 0.f), MakeKart(5.f, 0.f)};
    ItemMissile m[2] = {};
    ItemBanana b[2] = {};
    ItemHit hits[2] = {};
    int n = 42;

    EXPECT_LT(tc_items_advance(nullptr, 1, b, 1, karts, 2, 0x3, &cfg, kDt, hits, 2, &n), 0);
    EXPECT_LT(tc_items_advance(m, 1, nullptr, 1, karts, 2, 0x3, &cfg, kDt, hits, 2, &n), 0);
    EXPECT_LT(tc_items_advance(m, 1, b, 1, nullptr, 2, 0x3, &cfg, kDt, hits, 2, &n), 0);
    EXPECT_LT(tc_items_advance(m, 1, b, 1, karts, 2, 0x3, nullptr, kDt, hits, 2, &n), 0);
    EXPECT_LT(tc_items_advance(m, 1, b, 1, karts, 2, 0x3, &cfg, kDt, nullptr, 2, &n), 0);
    EXPECT_LT(tc_items_advance(m, 1, b, 1, karts, 2, 0x3, &cfg, kDt, hits, 2, nullptr), 0);
    EXPECT_LT(tc_items_advance(m, TC_ITEM_MAX_MISSILES + 1, b, 1, karts, 2, 0x3, &cfg, kDt, hits, 2, &n), 0);
    EXPECT_LT(tc_items_advance(m, -1, b, 1, karts, 2, 0x3, &cfg, kDt, hits, 2, &n), 0);
    EXPECT_LT(tc_items_advance(m, 1, b, TC_ITEM_MAX_BANANAS + 1, karts, 2, 0x3, &cfg, kDt, hits, 2, &n), 0);
    EXPECT_LT(tc_items_advance(m, 1, b, 1, karts, 9, 0x3, &cfg, kDt, hits, 2, &n), 0);
    EXPECT_LT(tc_items_advance(m, 1, b, 1, karts, -1, 0x3, &cfg, kDt, hits, 2, &n), 0);
    EXPECT_LT(tc_items_advance(m, 1, b, 1, karts, 2, 0x3, &cfg, kDt, hits, -1, &n), 0);
    EXPECT_LT(tc_items_advance(m, 1, b, 1, karts, 2, 0x3, &cfg, 0.f, hits, 2, &n), 0);
    EXPECT_LT(tc_items_advance(m, 1, b, 1, karts, 2, 0x3, &cfg, NAN, hits, 2, &n), 0);
    ItemConfig bad = MakeConfig();
    bad.BANANA_HIT_RADIUS = 0.f;
    EXPECT_LT(tc_items_advance(m, 1, b, 1, karts, 2, 0x3, &bad, kDt, hits, 2, &n), 0);
    EXPECT_EQ(42, n);  // 校验失败不改 out_n
}

TEST(ItemsBanana, DropPositionSlotAndValidation) {
    ItemConfig cfg = MakeConfig();
    KartState karts[2] = {MakeKart(10.f, 20.f, 0.f, 1), MakeKart(0.f, 0.f, 0.f, 2)};
    ItemBanana b[8] = {};

    ASSERT_EQ(1, tc_items_drop_banana(b, 8, 5, 0, karts, 2, &cfg));
    ASSERT_EQ(1, (int)b[0].active);
    EXPECT_EQ(5, (int)b[0].id);
    EXPECT_EQ(0, (int)b[0].owner);
    EXPECT_NEAR(10.f, b[0].x, 1e-5f);
    EXPECT_NEAR(18.5f, b[0].z, 1e-5f);  // yaw=0 后向 -z
    EXPECT_FLOAT_EQ(0.f, b[0].age);
    EXPECT_EQ(0, (int)b[0].pad);

    // yaw=π/2 后向 = -x
    KartState k90 = MakeKart(10.f, 20.f, kPi * 0.5f, 1);
    ItemBanana b2[8] = {};
    ASSERT_EQ(1, tc_items_drop_banana(b2, 8, 6, 0, &k90, 1, &cfg));
    EXPECT_NEAR(8.5f, b2[0].x, 1e-5f);
    EXPECT_NEAR(20.f, b2[0].z, 1e-5f);

    // 第一个空槽：slot0 被 owner1 占用，slot1 空 → 写 slot1
    b2[0] = MakeBanana(1, 1, 1, 0.f, 0.f, 1.0f);
    ASSERT_EQ(1, tc_items_drop_banana(b2, 8, 9, 0, &k90, 1, &cfg));
    EXPECT_EQ(1, (int)b2[1].active);
    EXPECT_EQ(9, (int)b2[1].id);
    EXPECT_EQ(0, (int)b2[1].owner);
    EXPECT_EQ(1, (int)b2[0].active);
    EXPECT_EQ(1, (int)b2[0].id);

    // 非法参数：返回负值且不修改
    ItemBanana ba[2] = {};
    ba[0] = MakeBanana(3, 1, 1, 1.f, 2.f, 0.5f);
    ItemBanana before[2];
    std::memcpy(before, ba, sizeof before);
    EXPECT_LT(tc_items_drop_banana(nullptr, 8, 1, 0, karts, 2, &cfg), 0);
    EXPECT_LT(tc_items_drop_banana(ba, 0, 1, 0, karts, 2, &cfg), 0);
    EXPECT_LT(tc_items_drop_banana(ba, 9, 1, 0, karts, 2, &cfg), 0);
    EXPECT_LT(tc_items_drop_banana(ba, 2, 0, 0, karts, 2, &cfg), 0);  // id==0
    EXPECT_LT(tc_items_drop_banana(ba, 2, 1, 2, karts, 2, &cfg), 0);  // owner 越界
    EXPECT_LT(tc_items_drop_banana(ba, 2, 1, 0, nullptr, 2, &cfg), 0);
    EXPECT_LT(tc_items_drop_banana(ba, 2, 1, 0, karts, 2, nullptr), 0);
    ItemConfig bad = MakeConfig();
    bad.BANANA_MAX_PER_OWNER = 2.5f;
    EXPECT_LT(tc_items_drop_banana(ba, 2, 1, 0, karts, 2, &bad), 0);
    EXPECT_EQ(0, std::memcmp(before, ba, sizeof before));
}

TEST(ItemsBanana, PerOwnerMaxEvictsOldestOfOwner) {
    ItemConfig cfg = MakeConfig();  // BANANA_MAX_PER_OWNER=2
    KartState karts[2] = {MakeKart(0.f, 0.f, 0.f, 1), MakeKart(100.f, 100.f, 0.f, 2)};
    ItemBanana b[4] = {};
    b[0] = MakeBanana(1, 0, 1, 1.f, 0.f, 2.0f);  // owner0 旧
    b[1] = MakeBanana(2, 0, 1, 2.f, 0.f, 0.5f);  // owner0 新
    b[2] = MakeBanana(0, 0, 0, 0.f, 0.f, 0.f);   // 空槽
    b[3] = MakeBanana(3, 1, 1, 3.f, 0.f, 9.0f);  // owner1 更旧但不同 owner

    ASSERT_EQ(1, tc_items_drop_banana(b, 4, 11, 0, karts, 2, &cfg));
    // 即使存在空槽 2，也先淘汰 owner0 最旧 slot0
    EXPECT_EQ(11, (int)b[0].id);
    EXPECT_EQ(0, (int)b[0].owner);
    EXPECT_EQ(1, (int)b[0].active);
    EXPECT_FLOAT_EQ(0.f, b[0].age);
    EXPECT_EQ(2, (int)b[1].id);
    EXPECT_EQ(1, (int)b[1].active);
    EXPECT_EQ(0, (int)b[2].active);
    EXPECT_EQ(3, (int)b[3].id);
    EXPECT_FLOAT_EQ(9.f, b[3].age);

    // 平局取小下标
    ItemBanana b2[2] = {MakeBanana(1, 0, 1, 1.f, 0.f, 3.0f), MakeBanana(2, 0, 1, 2.f, 0.f, 3.0f)};
    ASSERT_EQ(1, tc_items_drop_banana(b2, 2, 12, 0, karts, 2, &cfg));
    EXPECT_EQ(12, (int)b2[0].id);
    EXPECT_EQ(2, (int)b2[1].id);
    EXPECT_EQ(1, (int)b2[1].active);
}

TEST(ItemsBanana, GlobalCapEvictsGlobalOldest) {
    ItemConfig cfg = MakeConfig();
    KartState karts[4] = {MakeKart(0.f, 0.f, 0.f, 1), MakeKart(10.f, 0.f), MakeKart(20.f, 0.f),
                          MakeKart(30.f, 0.f)};
    // 3 槽全满不同 owner，ages 1/5/3：owner0 只有 1 个（<2）、无空槽 → 淘汰全局最旧 slot1
    ItemBanana b[3] = {MakeBanana(1, 0, 1, 0.f, 0.f, 1.f), MakeBanana(2, 1, 1, 0.f, 0.f, 5.f),
                       MakeBanana(3, 2, 1, 0.f, 0.f, 3.f)};
    ASSERT_EQ(1, tc_items_drop_banana(b, 3, 20, 0, karts, 4, &cfg));
    EXPECT_EQ(20, (int)b[1].id);
    EXPECT_EQ(0, (int)b[1].owner);
    EXPECT_FLOAT_EQ(0.f, b[1].age);
    EXPECT_EQ(1, (int)b[0].id);
    EXPECT_EQ(3, (int)b[2].id);

    // 全局最大平局取小下标：ages 4/2/4 → 淘汰 slot0
    ItemBanana b2[3] = {MakeBanana(1, 1, 1, 0.f, 0.f, 4.f), MakeBanana(2, 2, 1, 0.f, 0.f, 2.f),
                        MakeBanana(3, 3, 1, 0.f, 0.f, 4.f)};
    ASSERT_EQ(1, tc_items_drop_banana(b2, 3, 21, 0, karts, 4, &cfg));
    EXPECT_EQ(21, (int)b2[0].id);
    EXPECT_EQ(3, (int)b2[2].id);

    // 满 8 槽（TC_ITEM_MAX_BANANAS）：淘汰全局最旧 slot7
    ItemBanana b3[TC_ITEM_MAX_BANANAS] = {};
    for (int i = 0; i < TC_ITEM_MAX_BANANAS; ++i) {
        b3[i] = MakeBanana((uint8_t)(i + 1), (uint8_t)(1 + (i % 3)), 1, 0.f, 0.f, (float)i);
    }
    ASSERT_EQ(1, tc_items_drop_banana(b3, TC_ITEM_MAX_BANANAS, 30, 0, karts, 4, &cfg));
    EXPECT_EQ(30, (int)b3[7].id);
    EXPECT_EQ(0, (int)b3[7].owner);
    EXPECT_FLOAT_EQ(0.f, b3[7].age);
    for (int i = 0; i < 7; ++i) EXPECT_EQ(i + 1, (int)b3[i].id);
}

TEST(ItemsBanana, AdvanceNeverHitsOwnerAndHitsOther) {
    ItemConfig cfg = MakeConfig();
    // owner0 站在自己香蕉上永不触发
    KartState karts[2] = {MakeKart(0.f, -1.5f, 0.f, 1), MakeKart(50.f, 50.f, 0.f, 2)};
    ItemBanana b[1] = {MakeBanana(7, 0, 1, 0.f, -1.5f, 0.f)};
    ItemMissile none[1] = {};
    ItemHit hits[2] = {};
    int n = 0;
    for (int i = 0; i < 100; ++i) {
        ASSERT_EQ(0, tc_items_advance(none, 0, b, 1, karts, 2, 0x3, &cfg, kDt, hits, 2, &n));
        ASSERT_EQ(0, n) << "tick " << i;
        ASSERT_EQ(1, (int)b[0].active) << "tick " << i;
    }
    EXPECT_NEAR(100.f * kDt, b[0].age, 1e-3f);
    EXPECT_FLOAT_EQ(20.f, karts[0].speed);
    EXPECT_FLOAT_EQ(0.f, karts[0].spin_t);

    // 其他活跃车进入半径 → 命中
    karts[1].x = 0.f;
    karts[1].z = -0.5f;  // 距香蕉 1.0 ≤ 1.6
    karts[1].speed = 20.f;
    n = 0;
    ASSERT_EQ(0, tc_items_advance(none, 0, b, 1, karts, 2, 0x3, &cfg, kDt, hits, 2, &n));
    ASSERT_EQ(1, n);
    EXPECT_EQ(3, (int)hits[0].source);
    EXPECT_EQ(0, (int)hits[0].attacker);
    EXPECT_EQ(1, (int)hits[0].target);
    EXPECT_EQ(7, (int)hits[0].entity_id);
    EXPECT_EQ(0, (int)b[0].active);
    EXPECT_NEAR(101.f * kDt, b[0].age, 1e-3f);  // 先 age+=dt 再判定
    EXPECT_NEAR(6.f, karts[1].speed, 1e-5f);   // 20 * 0.3
    EXPECT_FLOAT_EQ(1.2f, karts[1].spin_t);
    EXPECT_FLOAT_EQ(0.f, karts[1].spin_rate);
    EXPECT_FLOAT_EQ(1.4f, karts[1].slow_t);
    EXPECT_FLOAT_EQ(0.3f, karts[1].slow_factor);
}

TEST(ItemsBanana, AdvanceHitRadiusBoundaryAndSingleTarget) {
    ItemConfig cfg = MakeConfig();
    ItemMissile none[1] = {};
    ItemHit hits[4] = {};
    int n = 0;

    // 半径边界：1.6 命中，1.601 不命中
    {
        KartState karts[2] = {MakeKart(100.f, 100.f), MakeKart(1.6f, 0.f)};
        ItemBanana b[1] = {MakeBanana(1, 0, 1, 0.f, 0.f, 0.f)};
        ASSERT_EQ(0, tc_items_advance(none, 0, b, 1, karts, 2, 0x3, &cfg, kDt, hits, 4, &n));
        ASSERT_EQ(1, n);
        EXPECT_EQ(1, (int)hits[0].target);
        EXPECT_EQ(0, (int)b[0].active);
    }
    {
        KartState karts[2] = {MakeKart(100.f, 100.f), MakeKart(1.601f, 0.f)};
        ItemBanana b[1] = {MakeBanana(1, 0, 1, 0.f, 0.f, 0.f)};
        ASSERT_EQ(0, tc_items_advance(none, 0, b, 1, karts, 2, 0x3, &cfg, kDt, hits, 4, &n));
        EXPECT_EQ(0, n);
        EXPECT_EQ(1, (int)b[0].active);
    }

    // 单枚只命中一辆：车下标升序首个
    {
        KartState karts[3] = {MakeKart(100.f, 100.f), MakeKart(0.5f, 0.f), MakeKart(-0.5f, 0.f)};
        ItemBanana b[1] = {MakeBanana(1, 0, 1, 0.f, 0.f, 0.f)};
        ASSERT_EQ(0, tc_items_advance(none, 0, b, 1, karts, 3, 0x7, &cfg, kDt, hits, 4, &n));
        ASSERT_EQ(1, n);
        EXPECT_EQ(1, (int)hits[0].target);
        EXPECT_EQ(0, (int)b[0].active);
        EXPECT_FLOAT_EQ(6.f, karts[1].speed);
        EXPECT_FLOAT_EQ(20.f, karts[2].speed);
        EXPECT_FLOAT_EQ(0.f, karts[2].spin_t);
    }

    // 非活跃车不触发；inactive 香蕉 age 不变
    {
        KartState karts[2] = {MakeKart(100.f, 100.f), MakeKart(0.f, 0.f)};
        ItemBanana b[1] = {MakeBanana(1, 0, 1, 0.f, 0.f, 0.f)};
        ASSERT_EQ(0, tc_items_advance(none, 0, b, 1, karts, 2, 0x1, &cfg, kDt, hits, 4, &n));
        EXPECT_EQ(0, n);
        EXPECT_EQ(1, (int)b[0].active);
        EXPECT_FLOAT_EQ(kDt, b[0].age);

        ItemBanana dead[1] = {MakeBanana(2, 0, 0, 0.f, 0.f, 1.0f)};
        ASSERT_EQ(0, tc_items_advance(none, 0, dead, 1, karts, 2, 0x3, &cfg, kDt, hits, 4, &n));
        EXPECT_EQ(0, n);
        EXPECT_FLOAT_EQ(1.0f, dead[0].age);
        EXPECT_EQ(0, (int)dead[0].active);
    }
}

TEST(ItemsHit, AdvanceMissileThenBananaSameTickStacking) {
    ItemConfig cfg = MakeConfig();
    KartState karts[2] = {MakeKart(0.f, 0.f, 0.f, 1), MakeKart(0.f, 1.f, 0.f, 2)};
    // 导弹 1 tick 后到 (0,1.3333)，距 kart1 (0,1) 0.3333 ≤ 1.8 → 命中
    ItemMissile m[1] = {MakeMissile(5, 0, 1, 0.f, 0.f, 0.f, 1)};
    // 香蕉在 (0,1) 上，kart1 也在 → 同 tick 命中
    ItemBanana b[1] = {MakeBanana(6, 0, 1, 0.f, 1.f, 0.f)};
    ItemHit hits[4] = {};
    int n = 0;
    ASSERT_EQ(0, tc_items_advance(m, 1, b, 1, karts, 2, 0x3, &cfg, kDt, hits, 4, &n));
    ASSERT_EQ(2, n);
    // 顺序固定：先导弹后香蕉
    EXPECT_EQ(2, (int)hits[0].source);
    EXPECT_EQ(0, (int)hits[0].attacker);
    EXPECT_EQ(1, (int)hits[0].target);
    EXPECT_EQ(5, (int)hits[0].entity_id);
    EXPECT_EQ(3, (int)hits[1].source);
    EXPECT_EQ(0, (int)hits[1].attacker);
    EXPECT_EQ(1, (int)hits[1].target);
    EXPECT_EQ(6, (int)hits[1].entity_id);
    EXPECT_EQ(0, (int)m[0].active);
    EXPECT_EQ(0, (int)b[0].active);
    const KartState& k = karts[1];
    // 同 tick 先导弹后香蕉：导弹晕眩保留（不被香蕉打断），香蕉减速尾巴照常叠加
    EXPECT_FLOAT_EQ(0.f, k.speed);
    EXPECT_FLOAT_EQ(-1.35f, k.spin_t);
    EXPECT_FLOAT_EQ(0.f, k.spin_rate);
    EXPECT_FLOAT_EQ(1.4f, k.slow_t);
    EXPECT_FLOAT_EQ(0.3f, k.slow_factor);
}

TEST(ItemsHit, AdvanceOutCapTruncatesRecordButStateApplies) {
    ItemConfig cfg = MakeConfig();
    KartState karts[2] = {MakeKart(0.f, 0.f, 0.f, 1), MakeKart(0.f, 1.f, 0.f, 2)};
    ItemMissile m[1] = {MakeMissile(5, 0, 1, 0.f, 0.f, 0.f, 1)};
    ItemBanana b[1] = {MakeBanana(6, 0, 1, 0.f, 1.f, 0.f)};
    ItemHit hits[1] = {};
    int n = 0;
    ASSERT_EQ(0, tc_items_advance(m, 1, b, 1, karts, 2, 0x3, &cfg, kDt, hits, 1, &n));
    ASSERT_EQ(1, n);
    EXPECT_EQ(2, (int)hits[0].source);
    EXPECT_EQ(5, (int)hits[0].entity_id);
    EXPECT_EQ(0, (int)m[0].active);
    EXPECT_EQ(0, (int)b[0].active);
    EXPECT_FLOAT_EQ(0.f, karts[1].speed);
    EXPECT_FLOAT_EQ(-1.35f, karts[1].spin_t);
    EXPECT_FLOAT_EQ(1.4f, karts[1].slow_t);
    EXPECT_FLOAT_EQ(0.3f, karts[1].slow_factor);
}

TEST(ItemsHit, ApplyStunClearsDriftAndResetsSpeed) {
    KartState k = MakeKart(0.f, 0.f, 0.f, 1);
    k.speed = 20.f;
    k.drift_state = 2;
    k.drift_t = 0.7f;
    k.boost_t = 0.9f;
    k.drift_dir = 1;
    k.drift_charge = 40000;
    k.slip = 0.5f;
    k.item = 2;
    k.spin_t = 1.2f;  // 香蕉失控中被导弹命中：清香蕉失控
    k.spin_rate = 7.f;
    k.slow_t = 1.4f;
    k.slow_factor = 0.3f;
    tc_items_apply_stun(&k, 1.35f);
    EXPECT_FLOAT_EQ(0.f, k.speed);
    EXPECT_FLOAT_EQ(-1.35f, k.spin_t);
    EXPECT_FLOAT_EQ(0.f, k.spin_rate);
    EXPECT_FLOAT_EQ(0.f, k.slow_t);
    EXPECT_FLOAT_EQ(1.f, k.slow_factor);
    EXPECT_EQ(0, (int)k.drift_state);
    EXPECT_FLOAT_EQ(0.f, k.drift_t);
    EXPECT_FLOAT_EQ(0.f, k.boost_t);
    EXPECT_EQ(0, (int)k.drift_dir);
    EXPECT_EQ(0, (int)k.drift_charge);
    EXPECT_FLOAT_EQ(0.f, k.slip);
    EXPECT_EQ(2, (int)k.item);
    tc_items_apply_stun(nullptr, 1.f);
}

TEST(ItemsHit, ApplyBananaSetsSpinAndSlowAndClearsDrift) {
    KartState k = MakeKart(0.f, 0.f, 0.f, 1);
    k.speed = 20.f;
    k.drift_state = 1;
    k.drift_t = 0.5f;
    k.boost_t = 0.4f;
    k.drift_dir = -1;
    k.drift_charge = 1234;
    k.slip = 0.3f;
    k.item = 3;
    tc_items_apply_banana(&k, 1.2f, 1.4f, 0.3f);
    EXPECT_NEAR(6.f, k.speed, 1e-5f);
    EXPECT_FLOAT_EQ(1.2f, k.spin_t);
    EXPECT_FLOAT_EQ(0.f, k.spin_rate);
    EXPECT_FLOAT_EQ(1.4f, k.slow_t);
    EXPECT_FLOAT_EQ(0.3f, k.slow_factor);
    EXPECT_EQ(0, (int)k.drift_state);
    EXPECT_FLOAT_EQ(0.f, k.drift_t);
    EXPECT_FLOAT_EQ(0.f, k.boost_t);
    EXPECT_EQ(0, (int)k.drift_dir);
    EXPECT_EQ(0, (int)k.drift_charge);
    EXPECT_FLOAT_EQ(0.f, k.slip);
    EXPECT_EQ(3, (int)k.item);
    tc_items_apply_banana(nullptr, 1.f, 1.f, 0.5f);
}

TEST(ItemsHit, ApplyHitStackingMaxMinAndExpiredSlowIgnored) {
    // 先导弹后香蕉：晕眩不被香蕉打断；减速照常叠加
    KartState k = MakeKart(0.f, 0.f, 0.f, 1);
    k.speed = 20.f;
    tc_items_apply_stun(&k, 1.35f);
    ASSERT_NEAR(0.f, k.speed, 1e-5f);
    tc_items_apply_banana(&k, 1.2f, 1.4f, 0.3f);
    EXPECT_FLOAT_EQ(-1.35f, k.spin_t);
    EXPECT_FLOAT_EQ(0.f, k.spin_rate);
    EXPECT_FLOAT_EQ(1.4f, k.slow_t);
    EXPECT_FLOAT_EQ(0.3f, k.slow_factor);

    // 香蕉后导弹：晕眩覆盖香蕉失控并清掉减速尾巴
    KartState k2 = MakeKart(0.f, 0.f, 0.f, 1);
    k2.speed = 10.f;
    tc_items_apply_banana(&k2, 1.2f, 1.4f, 0.3f);
    ASSERT_NEAR(3.f, k2.speed, 1e-5f);
    tc_items_apply_stun(&k2, 1.35f);
    EXPECT_FLOAT_EQ(0.f, k2.speed);
    EXPECT_FLOAT_EQ(-1.35f, k2.spin_t);
    EXPECT_FLOAT_EQ(0.f, k2.slow_t);
    EXPECT_FLOAT_EQ(1.f, k2.slow_factor);

    // 旧减速已过期（slow_t==0，slow_factor 残留 0.3）→ 按 1.0 处理 → 新 0.4
    KartState k3 = MakeKart(0.f, 0.f, 0.f, 1);
    k3.slow_t = 0.f;
    k3.slow_factor = 0.3f;
    tc_items_apply_banana(&k3, 1.2f, 1.4f, 0.4f);
    EXPECT_FLOAT_EQ(0.4f, k3.slow_factor);
    EXPECT_FLOAT_EQ(1.4f, k3.slow_t);

    // 新命中更短不缩短已有计时；slow_factor 取更小值
    KartState k4 = MakeKart(0.f, 0.f, 0.f, 1);
    k4.spin_t = 1.2f;
    k4.slow_t = 2.0f;
    k4.slow_factor = 0.5f;
    tc_items_apply_banana(&k4, 0.2f, 1.4f, 0.3f);
    EXPECT_FLOAT_EQ(1.2f, k4.spin_t);
    EXPECT_FLOAT_EQ(2.0f, k4.slow_t);
    EXPECT_FLOAT_EQ(0.3f, k4.slow_factor);  // min(0.5, 0.3)

    // 已有晕眩取较长者；更短的导弹命中不缩短晕眩
    KartState k5 = MakeKart(0.f, 0.f, 0.f, 1);
    k5.spin_t = -1.35f;
    k5.speed = 12.f;
    tc_items_apply_stun(&k5, 0.5f);
    EXPECT_FLOAT_EQ(-1.35f, k5.spin_t);
    EXPECT_FLOAT_EQ(0.f, k5.speed);
}
