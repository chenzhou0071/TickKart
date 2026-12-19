#pragma once
#include <stdint.h>
#include "simcore/sim.h"
#ifdef __cplusplus
extern "C" {
#endif
#define TC_ITEM_NONE 0
#define TC_ITEM_BOOST 1
#define TC_ITEM_MISSILE 2
#define TC_ITEM_BANANA 3
#define TC_ITEM_MAX_BOXES 16
#define TC_ITEM_MAX_MISSILES 8
#define TC_ITEM_MAX_BANANAS 8
#define TC_FLAG_SPIN 0x10
#define TC_FLAG_SLOW 0x20

/* pack(1)：内存布局即 blob 格式（字段顺序与 items.lua 打包一致） */
#pragma pack(push, 1)
typedef struct {
    float PICKUP_RADIUS;
    float BOX_RESPAWN_S;
    float MISSILE_SPEED;
    float MISSILE_TURN_RATE;
    float MISSILE_HIT_RADIUS;
    float MISSILE_SPIN_S;
    float MISSILE_SLOW_S;
    float MISSILE_SLOW_FACTOR;
    float MISSILE_LAUNCH_FORWARD_M;
    float BANANA_MAX_PER_OWNER;   /* 整数 1..8，float 存储 */
    float BANANA_HIT_RADIUS;
    float BANANA_SPIN_S;
    float BANANA_SLOW_S;
    float BANANA_SLOW_FACTOR;
    float BANANA_DROP_BACK_M;
    float SPIN_TURNS;
} ItemConfig;

typedef struct {
    float x, z, respawn_t;
    uint8_t active, pad[3];
} ItemBox;

typedef struct {
    uint8_t id, owner, active, pad;
    float x, z, yaw;
    int8_t target;
    uint8_t pad2[3];
} ItemMissile;

typedef struct {
    uint8_t id, owner, active, pad;
    float x, z, age;
} ItemBanana;

typedef struct {
    uint8_t kart, box;  /* 0 基槽下标 / 0 基箱下标 */
} ItemPick;

typedef struct {
    uint8_t source, attacker, target, entity_id;  /* source: 2=导弹 3=香蕉 */
} ItemHit;
#pragma pack(pop)

/* 配置校验：1=合法，0=非法 */
int tc_items_config_valid(const ItemConfig* cfg);
/* 箱子冷却与拾取：返回 0；非法参数返回负值且不修改输入 */
int tc_items_boxes_step(ItemBox* boxes, int box_n, const KartState* karts, int kart_n,
                        uint8_t active_mask, const ItemConfig* cfg, float dt,
                        ItemPick* out, int out_cap, int* out_n);
/* 发射导弹：成功 1 / 无空槽 0；非法参数返回负值且不修改输入 */
int tc_items_fire_missile(ItemMissile* missiles, int cap, uint8_t id, uint8_t owner,
                          const KartState* karts, int kart_n, uint8_t active_mask,
                          const ItemConfig* cfg);
/* 放置香蕉：成功 1；非法参数返回负值且不修改输入 */
int tc_items_drop_banana(ItemBanana* bananas, int cap, uint8_t id, uint8_t owner,
                         const KartState* karts, int kart_n, const ItemConfig* cfg);
/* 推进导弹/香蕉并结算命中：返回 0；非法参数返回负值且不修改输入 */
int tc_items_advance(ItemMissile* missiles, int mcap, ItemBanana* bananas, int bcap,
                     KartState* karts, int kart_n, uint8_t active_mask,
                     const ItemConfig* cfg, float dt,
                     ItemHit* out, int out_cap, int* out_n);
/* 命中效果：掉速/打断漂移/打转与减速计时叠加 */
void tc_items_apply_hit(KartState* k, float spin_s, float slow_s, float slow_factor, float spin_rate);
#ifdef __cplusplus
}
#endif
