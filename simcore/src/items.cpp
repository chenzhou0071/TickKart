#include "simcore/items.h"

#include <cmath>

namespace {

const int kMaxKarts = 8;
const float kPi = 3.14159265358979323846f;
const float kTwoPi = 6.28318530717958647692f;

static_assert(sizeof(ItemConfig) == 64, "ItemConfig must be 64 bytes");
static_assert(sizeof(ItemBox) == 16, "ItemBox must be 16 bytes");
static_assert(sizeof(ItemMissile) == 20, "ItemMissile must be 20 bytes");
static_assert(sizeof(ItemBanana) == 16, "ItemBanana must be 16 bytes");
static_assert(sizeof(ItemPick) == 2, "ItemPick must be 2 bytes");
static_assert(sizeof(ItemHit) == 4, "ItemHit must be 4 bytes");

bool valid_kart_n(int n) { return n >= 0 && n <= kMaxKarts; }

bool valid_dt(float dt) { return std::isfinite(dt) && dt > 0.f; }

/* active_mask 内排除 owner 后进度 (laps_done + s) 最大的车；平局取小下标；无候选 -1 */
int pick_front_other(const KartState* karts, int kart_n, uint8_t active_mask, int owner) {
    int best = -1;
    float best_prog = 0.f;
    for (int i = 0; i < kart_n; ++i) {
        if (i == owner) continue;
        if (!(active_mask & (1u << i))) continue;
        const float prog = (float)karts[i].laps_done + karts[i].s;
        if (best < 0 || prog > best_prog) {
            best = i;
            best_prog = prog;
        }
    }
    return best;
}

}  // namespace

int tc_items_config_valid(const ItemConfig* cfg) {
    if (!cfg) return 0;
    auto pos = [](float v) { return std::isfinite(v) && v > 0.f; };
    auto factor = [](float v) { return std::isfinite(v) && v > 0.f && v <= 1.f; };
    if (!pos(cfg->PICKUP_RADIUS) || !pos(cfg->BOX_RESPAWN_S) || !pos(cfg->MISSILE_SPEED) ||
        !pos(cfg->MISSILE_TURN_RATE) || !pos(cfg->MISSILE_HIT_RADIUS) ||
        !pos(cfg->MISSILE_SPIN_S) || !pos(cfg->MISSILE_SLOW_S) ||
        !factor(cfg->MISSILE_SLOW_FACTOR) || !pos(cfg->MISSILE_LAUNCH_FORWARD_M)) {
        return 0;
    }
    const float max_banana = cfg->BANANA_MAX_PER_OWNER;
    if (!std::isfinite(max_banana) || !(max_banana >= 1.f) || !(max_banana <= 8.f) ||
        max_banana != std::floor(max_banana)) {
        return 0;
    }
    if (!pos(cfg->BANANA_HIT_RADIUS) || !pos(cfg->BANANA_SPIN_S) || !pos(cfg->BANANA_SLOW_S) ||
        !factor(cfg->BANANA_SLOW_FACTOR) || !pos(cfg->BANANA_DROP_BACK_M) ||
        !pos(cfg->SPIN_TURNS)) {
        return 0;
    }
    return 1;
}

int tc_items_boxes_step(ItemBox* boxes, int box_n, const KartState* karts, int kart_n,
                        uint8_t active_mask, const ItemConfig* cfg, float dt,
                        ItemPick* out, int out_cap, int* out_n) {
    if (!boxes || !karts || !cfg || !out || !out_n) return -1;
    if (box_n < 0 || box_n > TC_ITEM_MAX_BOXES) return -2;
    if (!valid_kart_n(kart_n)) return -2;
    if (out_cap < 0) return -2;
    if (!valid_dt(dt)) return -2;
    if (!tc_items_config_valid(cfg)) return -3;
    *out_n = 0;

    // 第 1 步：冷却推进，到点重生
    for (int b = 0; b < box_n; ++b) {
        if (boxes[b].active != 0) continue;
        boxes[b].respawn_t -= dt;
        if (boxes[b].respawn_t <= 1e-4f) {  // 吸收 30Hz 浮点累计误差（与 sim 计时器同容差）
            boxes[b].active = 1;
            boxes[b].respawn_t = 0.f;
        }
    }
    // 第 2 步：按箱下标升序拾取（每车每次调用最多拾一箱）
    const float r2 = cfg->PICKUP_RADIUS * cfg->PICKUP_RADIUS;
    bool picked[kMaxKarts] = {};
    for (int b = 0; b < box_n; ++b) {
        if (boxes[b].active == 0) continue;
        int best = -1;
        float best_d2 = 0.f;
        for (int i = 0; i < kart_n; ++i) {
            if (!(active_mask & (1u << i))) continue;
            if (picked[i]) continue;
            if (karts[i].item != 0) continue;
            const float dx = karts[i].x - boxes[b].x;
            const float dz = karts[i].z - boxes[b].z;
            const float d2 = dx * dx + dz * dz;
            if (d2 <= r2 && (best < 0 || d2 < best_d2)) {
                best = i;
                best_d2 = d2;
            }
        }
        if (best < 0) continue;
        picked[best] = true;
        boxes[b].active = 0;
        boxes[b].respawn_t = cfg->BOX_RESPAWN_S;
        if (*out_n < out_cap) {
            out[*out_n].kart = (uint8_t)best;
            out[*out_n].box = (uint8_t)b;
            ++(*out_n);
        }
    }
    return 0;
}

int tc_items_fire_missile(ItemMissile* missiles, int cap, uint8_t id, uint8_t owner,
                          const KartState* karts, int kart_n, uint8_t active_mask,
                          const ItemConfig* cfg) {
    if (!missiles || !karts || !cfg) return -1;
    if (cap < 1 || cap > TC_ITEM_MAX_MISSILES) return -2;
    if (!valid_kart_n(kart_n)) return -2;
    if (id == 0) return -2;
    if ((int)owner >= kart_n) return -2;
    if (!tc_items_config_valid(cfg)) return -3;

    int slot = -1;
    for (int i = 0; i < cap; ++i) {
        if (missiles[i].active == 0) {
            slot = i;
            break;
        }
    }
    if (slot < 0) return 0;

    const KartState& k = karts[owner];
    ItemMissile& m = missiles[slot];
    m.id = id;
    m.owner = owner;
    m.active = 1;
    m.pad = 0;
    m.x = k.x + std::sin(k.yaw) * cfg->MISSILE_LAUNCH_FORWARD_M;
    m.z = k.z + std::cos(k.yaw) * cfg->MISSILE_LAUNCH_FORWARD_M;
    const int target = pick_front_other(karts, kart_n, active_mask, (int)owner);
    m.target = (int8_t)target;
    // 车头发射后立即朝锁定目标飞行（目标在身后时直接越过自车射向目标）；无候选沿车头朝向直线飞
    m.yaw = k.yaw;
    if (target >= 0) {
        const KartState& t = karts[target];
        m.yaw = std::atan2(t.x - m.x, t.z - m.z);
    }
    m.pad2[0] = 0;
    m.pad2[1] = 0;
    m.pad2[2] = 0;
    return 1;
}

int tc_items_drop_banana(ItemBanana* bananas, int cap, uint8_t id, uint8_t owner,
                         const KartState* karts, int kart_n, const ItemConfig* cfg) {
    if (!bananas || !karts || !cfg) return -1;
    if (cap < 1 || cap > TC_ITEM_MAX_BANANAS) return -2;
    if (!valid_kart_n(kart_n)) return -2;
    if (id == 0) return -2;
    if ((int)owner >= kart_n) return -2;
    if (!tc_items_config_valid(cfg)) return -3;

    const int max_owner = (int)cfg->BANANA_MAX_PER_OWNER;
    int owner_n = 0;
    int owner_oldest = -1;
    for (int i = 0; i < cap; ++i) {
        if (bananas[i].active == 0 || bananas[i].owner != owner) continue;
        ++owner_n;
        if (owner_oldest < 0 || bananas[i].age > bananas[owner_oldest].age) owner_oldest = i;
    }
    int slot = -1;
    if (owner_n >= max_owner) {
        slot = owner_oldest;
    } else {
        for (int i = 0; i < cap; ++i) {
            if (bananas[i].active == 0) {
                slot = i;
                break;
            }
        }
        if (slot < 0) {
            int oldest = -1;
            for (int i = 0; i < cap; ++i) {
                if (bananas[i].active == 0) continue;
                if (oldest < 0 || bananas[i].age > bananas[oldest].age) oldest = i;
            }
            slot = oldest;
        }
    }

    const KartState& k = karts[owner];
    ItemBanana& b = bananas[slot];
    b.id = id;
    b.owner = owner;
    b.active = 1;
    b.pad = 0;
    b.x = k.x - std::sin(k.yaw) * cfg->BANANA_DROP_BACK_M;
    b.z = k.z - std::cos(k.yaw) * cfg->BANANA_DROP_BACK_M;
    b.age = 0.f;
    return 1;
}

int tc_items_advance(ItemMissile* missiles, int mcap, ItemBanana* bananas, int bcap,
                     KartState* karts, int kart_n, uint8_t active_mask,
                     const ItemConfig* cfg, float dt,
                     ItemHit* out, int out_cap, int* out_n) {
    if (!missiles || !bananas || !karts || !cfg || !out || !out_n) return -1;
    if (mcap < 0 || mcap > TC_ITEM_MAX_MISSILES) return -2;
    if (bcap < 0 || bcap > TC_ITEM_MAX_BANANAS) return -2;
    if (!valid_kart_n(kart_n)) return -2;
    if (out_cap < 0) return -2;
    if (!valid_dt(dt)) return -2;
    if (!tc_items_config_valid(cfg)) return -3;
    *out_n = 0;

    const float m_step = cfg->MISSILE_SPEED * dt;
    const float max_turn = cfg->MISSILE_TURN_RATE * dt;
    const float m_r2 = cfg->MISSILE_HIT_RADIUS * cfg->MISSILE_HIT_RADIUS;
    const float b_r2 = cfg->BANANA_HIT_RADIUS * cfg->BANANA_HIT_RADIUS;

    // 先处理全部导弹
    for (int i = 0; i < mcap; ++i) {
        ItemMissile& m = missiles[i];
        if (m.active == 0) continue;
        int t = (int)m.target;
        const bool valid = t >= 0 && t < kart_n && t != (int)m.owner && (active_mask & (1u << t));
        if (!valid) {
            t = pick_front_other(karts, kart_n, active_mask, (int)m.owner);
            m.target = (int8_t)t;
        }
        if (t >= 0) {
            const float desired = std::atan2(karts[t].x - m.x, karts[t].z - m.z);
            float diff = std::fmod(desired - m.yaw, kTwoPi);
            if (diff > kPi) diff -= kTwoPi;
            else if (diff <= -kPi) diff += kTwoPi;
            if (diff > max_turn) diff = max_turn;
            else if (diff < -max_turn) diff = -max_turn;
            m.yaw += diff;
        }
        m.x += std::sin(m.yaw) * m_step;
        m.z += std::cos(m.yaw) * m_step;
        if (t >= 0) {
            const float dx = karts[t].x - m.x;
            const float dz = karts[t].z - m.z;
            if (dx * dx + dz * dz <= m_r2) {
                tc_items_apply_stun(&karts[t], cfg->MISSILE_SPIN_S);
                if (*out_n < out_cap) {
                    ItemHit& hit = out[*out_n];
                    hit.source = TC_ITEM_MISSILE;
                    hit.attacker = m.owner;
                    hit.target = (uint8_t)t;
                    hit.entity_id = m.id;
                    ++(*out_n);
                }
                m.active = 0;
            }
        }
    }

    // 再处理全部香蕉
    for (int i = 0; i < bcap; ++i) {
        ItemBanana& b = bananas[i];
        if (b.active == 0) continue;
        b.age += dt;
        for (int j = 0; j < kart_n; ++j) {
            if (!(active_mask & (1u << j))) continue;
            if (j == (int)b.owner) continue;  // 永久不伤放置者
            const float dx = karts[j].x - b.x;
            const float dz = karts[j].z - b.z;
            if (dx * dx + dz * dz <= b_r2) {
                tc_items_apply_banana(&karts[j], cfg->BANANA_SPIN_S, cfg->BANANA_SLOW_S,
                                      cfg->BANANA_SLOW_FACTOR);
                if (*out_n < out_cap) {
                    ItemHit& hit = out[*out_n];
                    hit.source = TC_ITEM_BANANA;
                    hit.attacker = b.owner;
                    hit.target = (uint8_t)j;
                    hit.entity_id = b.id;
                    ++(*out_n);
                }
                b.active = 0;
                break;  // 单枚只命中一辆
            }
        }
    }
    return 0;
}

void tc_items_apply_stun(KartState* k, float stun_s) {
    if (!k) return;
    k->speed = 0.f;
    k->drift_state = 0;
    k->drift_t = 0.f;
    k->boost_t = 0.f;
    k->drift_dir = 0;
    k->drift_charge = 0;
    k->slip = 0.f;
    // spin_t < 0 编码导弹晕眩剩余秒（绝对值）；已有晕眩取较长者，同时清掉香蕉失控与减速尾巴
    const float old_stun = k->spin_t < 0.f ? -k->spin_t : 0.f;
    k->spin_t = -std::fmax(old_stun, stun_s);
    k->spin_rate = 0.f;
    k->slow_t = 0.f;
    k->slow_factor = 1.f;
}

void tc_items_apply_banana(KartState* k, float spin_s, float slow_s, float slow_factor) {
    if (!k) return;
    k->speed *= slow_factor;
    k->drift_state = 0;
    k->drift_t = 0.f;
    k->boost_t = 0.f;
    k->drift_dir = 0;
    k->drift_charge = 0;
    k->slip = 0.f;
    // spin_t > 0 编码香蕉失控剩余秒（逻辑朝向不变，仅客户端模型旋转）；晕眩中不打断晕眩
    if (k->spin_t >= 0.f) {
        k->spin_t = std::fmax(k->spin_t, spin_s);
    }
    k->spin_rate = 0.f;
    const float old_factor = (k->slow_t > 0.f) ? k->slow_factor : 1.f;
    k->slow_factor = std::fmin(old_factor, slow_factor);
    k->slow_t = std::fmax(k->slow_t, slow_s);
}
