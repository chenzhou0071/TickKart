#include "simcore/sim.h"
#include "simcore/track.h"

#include <cmath>
#include <cstring>

static_assert(sizeof(KartState) == 72, "KartState must be packed 72B");
static_assert(sizeof(KartInput) == 13, "KartInput must be packed 13B");
static_assert(sizeof(Tuning) == 108, "Tuning must be 27 x f32 = 108B");

namespace {

constexpr uint8_t DRIFT_NORMAL = 0;
constexpr uint8_t DRIFT_CHARGING = 1;
constexpr uint8_t DRIFT_BOOST = 2;
constexpr uint8_t FLAG_HIDDEN = 8u;  // bit3：完赛隐藏（不参与车车碰撞）
constexpr uint8_t FLAG_SPIN = 0x10u; // bit4：香蕉失控中（spin_t > 0）
constexpr uint8_t FLAG_SLOW = 0x20u; // bit5：减速中（slow_t > 0）
constexpr uint8_t FLAG_STUN = 0x40u; // bit6：导弹晕眩中（spin_t < 0）
constexpr int MAX_SWEEP_KARTS = 16;  // 扫掠检测需保存每车 tick 起点；超出则退化为静态判定
constexpr int DRIFT_COUNTER_FLIP_TICKS = 4;  // 漂移中反打连续保持 4 tick（30Hz 约 0.1s）自动翻转甩尾方向
constexpr float PI_F = 3.14159265358979323846f;
// 撞墙 A（按角度软贴墙）：法向轻回弹 + 限速平滑对齐墙切线 + 按撞击角缩放掉速/连续擦墙摩擦
constexpr float WALL_BOUNCE = 0.15f;       // 朝墙法向速度反弹比例（仅少量弹离）
constexpr float WALL_ALIGN_RATE = 2.0f;    // rad/s 车头向墙切线平滑对齐最大角速度（冷却 0.25s 内最多转约 29°）
constexpr float WALL_SCRAPE_LOSS = 0.60f;  // 1/s 贴墙接触时按撞击角比例的连续擦墙摩擦
// 碰车 A（柔和推挤）：损失/回弹按接近速度缩放 + 侧滑偏转限幅
constexpr float CAR_IMPACT_REF_SPEED = 15.0f;  // m/s 达到满撞击（CAR_LOSS/满回弹）的接近速度
constexpr float CAR_BOUNCE = 0.20f;            // 满撞击法向恢复系数（低速轻碰趋近 0 不弹开）
constexpr float CAR_SLIP_DEFLECT_MAX = 0.25f;  // rad 单次车车碰撞侧滑偏转限幅（约 14°）

inline float clampf(float v, float lo, float hi) { return v < lo ? lo : (v > hi ? hi : v); }

inline float wrap_pi(float a) {
    while (a > PI_F) a -= 2.f * PI_F;
    while (a < -PI_F) a += 2.f * PI_F;
    return a;
}

bool tuning_valid(const Tuning* t) {
    float f[27];
    std::memcpy(f, t, sizeof(f));
    for (int i = 0; i < 27; ++i) {
        if (!std::isfinite(f[i])) return false;
        if (i == 11) {  // DRIFT_MIN_STEER 唯一允许为 0
            if (!(f[i] >= 0.f)) return false;
        } else if (!(f[i] > 0.f)) {
            return false;
        }
    }
    return t->DRIFT_DECEL_END >= t->DRIFT_DECEL_START;
}

void step_one(KartState& k, const KartInput& raw_in, const uint8_t* blob, int blob_len,
              float half_width, const Tuning& t, float dt) {
    const float steer = clampf(raw_in.steer, -1.f, 1.f);
    const float throttle = clampf(raw_in.throttle, 0.f, 1.f);
    const float brake = clampf(raw_in.brake, 0.f, 1.f);
    const bool drift_key = (raw_in.buttons & 1u) != 0;
    // 受击状态（spin_t 符号编码）：>0 香蕉失控、<0 导弹晕眩
    // 受影响期间左右转向输入无效
    const bool spinning = k.spin_t > 0.f;
    const bool stunned = k.spin_t < 0.f;
    const bool slowed = k.slow_t > 0.f;
    const float steer_eff = (spinning || stunned || slowed) ? 0.f : steer;

    // 入口快照：瞬移回拉与首帧判断
    const float prev_x = k.x, prev_z = k.z;
    const float prev_s = k.s;
    const int prev_seg = (int)k.seg;
    const uint8_t prev_next_cp = k.next_cp;
    const uint8_t prev_laps = k.laps_done;

    // 1) 漂移/Boost 状态机（用进入该步时的 speed）
    if (spinning || stunned) {
        // 失控/晕眩中：打断漂移/Boost，跳过漂移进入/松手喷射判定（漂移键无效果）
        k.drift_state = DRIFT_NORMAL;
        k.drift_t = 0.f;
        k.boost_t = 0.f;
        k.drift_dir = 0;
    } else if (slowed) {
        // 减速中：禁止进入漂移蓄力；异常处于蓄力态强制回 Normal 不喷射；Boost 照常计时
        if (k.drift_state == DRIFT_NORMAL) {
            // 停留普通态
        } else if (k.drift_state == DRIFT_CHARGING) {
            k.drift_state = DRIFT_NORMAL;
            k.drift_t = 0.f;
            k.drift_dir = 0;
        } else if (k.drift_state == DRIFT_BOOST) {
            k.drift_dir = 0;
            k.boost_t -= dt;
            if (k.boost_t <= 1e-4f) {
                k.drift_state = DRIFT_NORMAL;
                k.boost_t = 0.f;
            }
        } else {
            k.drift_state = DRIFT_NORMAL;
            k.drift_t = 0.f;
            k.boost_t = 0.f;
            k.drift_dir = 0;
        }
    } else if (k.drift_state == DRIFT_NORMAL) {
        if (drift_key && std::fabs(steer) >= t.DRIFT_MIN_STEER && k.speed >= t.DRIFT_MIN_SPEED) {
            k.drift_state = DRIFT_CHARGING;
            k.drift_t = 0.f;  // 进入当 tick 不计入 drift_t
            k.drift_dir = steer < 0.f ? -1 : 1;  // 锁定甩尾方向，之后只按方向反打调弧线
        }
    } else if (k.drift_state == DRIFT_CHARGING) {
        if (k.drift_dir == 0) k.drift_dir = steer < 0.f ? -1 : 1;  // 兜底：直接构造的蓄力态
        if (!drift_key) {
            // 集气槽：已存进度 + 本次蓄力累计；攒满自动喷射并清槽，未满则把进度存入槽（跨漂移不清零）
            const float stored = (float)k.drift_charge / 65535.f;
            const float cur = clampf(k.drift_t / t.DRIFT_CHARGE_TIME, 0.f, 1.f);
            const float total = stored + cur;
            k.drift_t = 0.f;
            if (total >= 1.f - 1e-3f) {
                k.drift_state = DRIFT_BOOST;
                k.boost_t = t.BOOST_TIME;  // 进入当 tick 不扣减 boost_t
                k.drift_charge = 0;
            } else {
                k.drift_state = DRIFT_NORMAL;
                k.drift_charge = (uint16_t)(clampf(total, 0.f, 1.f) * 65535.f + 0.5f);
            }
            k.drift_dir = 0;
        } else {
            // 连续摆尾：drift_dir 符号=当前甩尾方向，绝对值=1+连续反打 tick 数（1=未反打，2..4=计时中）。
            // 反打方向持续 DRIFT_COUNTER_FLIP_TICKS tick 自动翻转甩尾方向，drift_t 蓄力进度保留；
            // 反打中断（松开或回同向）则计时清零。
            const int dir = k.drift_dir > 0 ? 1 : -1;
            const int mag = k.drift_dir > 0 ? (int)k.drift_dir : -(int)k.drift_dir;
            const int hold = mag > 1 ? mag - 1 : 0;
            const bool counter = steer * (float)dir < 0.f && std::fabs(steer) >= t.DRIFT_MIN_STEER;
            if (counter) {
                if (hold + 1 >= DRIFT_COUNTER_FLIP_TICKS) {
                    k.drift_dir = (int8_t)(-dir);  // 翻转甩尾方向（计时清零）
                } else {
                    k.drift_dir = (int8_t)(dir * (hold + 2));  // 连续反打计数 +1
                }
            } else if (mag != 1) {
                k.drift_dir = (int8_t)dir;  // 反打中断，清零计时
            }
            float nt = k.drift_t + dt;
            k.drift_t = nt < t.DRIFT_CHARGE_TIME ? nt : t.DRIFT_CHARGE_TIME;
        }
    } else if (k.drift_state == DRIFT_BOOST) {
        k.drift_dir = 0;
        k.boost_t -= dt;
        if (k.boost_t <= 1e-4f) {
            k.drift_state = DRIFT_NORMAL;
            k.boost_t = 0.f;
        }
    } else {
        k.drift_state = DRIFT_NORMAL;
        k.drift_t = 0.f;
        k.boost_t = 0.f;
        k.drift_dir = 0;
    }

    // 2) 纵向输入分支（导弹晕眩：原地静止，忽略油门/刹车，速度强制 0）
    const bool boosting = (k.drift_state == DRIFT_BOOST);
    float vmax = boosting ? (t.MAX_SPEED * t.BOOST_MAX_SPEED_FACTOR) : t.MAX_SPEED;
    // 仅普通态转弯降极速上限：按 |steer_eff| 从 MAX_SPEED 线性降到 MAX_SPEED*TURN_SPEED_FACTOR；
    // 漂移蓄力（DRIFT_CHARGING）与 Boost 不减上限；失控/晕眩/减速中 steer_eff=0 无转弯降速。
    if (k.drift_state == DRIFT_NORMAL) {
        vmax *= 1.f - (1.f - t.TURN_SPEED_FACTOR) * std::fabs(steer_eff);
    }
    // 减速中：极速上限压到 MAX_SPEED*slow_factor（只压上限，Boost 推力照旧、超速按 OVERSPEED_DECEL 回落）
    if (slowed) {
        vmax = std::fmin(vmax, t.MAX_SPEED * k.slow_factor);
    }
    if (stunned) {
        k.speed = 0.f;
    } else {
        if (brake > 0.f) {
            if (k.speed > 0.f) {
                k.speed = std::fmax(0.f, k.speed - brake * t.BRAKE * dt);
            } else if (throttle == 0.f) {
                k.speed = std::fmax(-t.REVERSE_MAX_SPEED, k.speed - brake * t.REVERSE_ACCEL * dt);
            }
            // throttle > 0 且 speed <= 0：速度不变
        } else if (throttle > 0.f) {
            if (k.speed < vmax) {
                k.speed += (throttle * t.ACCEL - t.DRAG) * dt;
            }
        } else if (k.speed > 0.f) {
            k.speed = std::fmax(0.f, k.speed - t.DRAG * dt);
        } else if (k.speed < 0.f) {
            k.speed = std::fmin(0.f, k.speed + t.DRAG * dt);
        }

        // 漂移手刹减速（用状态机步更新后的 drift_t；只减到 0）
        if (k.drift_state == DRIFT_CHARGING) {
            float p = clampf(k.drift_t / t.DRIFT_CHARGE_TIME, 0.f, 1.f);
            float decel = t.DRIFT_DECEL_START + (t.DRIFT_DECEL_END - t.DRIFT_DECEL_START) * p;
            k.speed = std::fmax(0.f, k.speed - decel * dt);
        }
        // Boost 推力（不依赖油门，封顶 Boost 极速）
        if (k.drift_state == DRIFT_BOOST) {
            k.speed = std::fmin(vmax, k.speed + t.BOOST_ACCEL * dt);
        }
        // 超速回落 + 倒车下限
        if (k.speed > vmax) {
            k.speed = std::fmax(vmax, k.speed - t.OVERSPEED_DECEL * dt);
        }
        if (k.speed < -t.REVERSE_MAX_SPEED) {
            k.speed = -t.REVERSE_MAX_SPEED;
        }
    }

    // 3) 转向与位置积分（倒车转向同向）
    // 漂移蓄力：按锁定的 drift_dir 转向（不依赖当前 steer 方向），反打只按比例收窄转向倍率拉宽弧线；
    // 车头 yaw 甩向弯内，速度方向 vel_yaw = yaw - slip 滞后，形成夸张街机侧滑姿态。
    float grip = t.GRIP_MIN + (1.f - t.GRIP_MIN) * std::fmin(std::fabs(k.speed) / t.MAX_SPEED, 1.f);
    float yaw_rate;
    if (spinning || stunned) {
        yaw_rate = 0.f;          // 失控/晕眩：逻辑朝向不变（香蕉模型旋转为纯视觉表现）
    } else if (slowed) {
        yaw_rate = 0.f;          // 减速：左右移动失效，车头朝向不变（忽略 steer/grip）
    } else if (k.drift_state == DRIFT_CHARGING) {
        // 甩尾方向取 drift_dir 符号（绝对值是反打计时）；反打但尚未翻转时按比例收窄转向倍率拉宽弧线
        const float dir = k.drift_dir > 0 ? 1.f : -1.f;
        float mod = 1.f;
        if (steer * dir < 0.f) {
            mod = 1.f - (1.f - t.DRIFT_COUNTER_GAIN) * std::fabs(steer);
        }
        yaw_rate = dir * t.TURN_RATE * grip * t.DRIFT_TURN_GAIN * mod;
    } else {
        yaw_rate = steer_eff * t.TURN_RATE * grip;
    }
    k.yaw += yaw_rate * dt;
    if (k.drift_state == DRIFT_CHARGING) {
        // 一阶惯性建立（精确离散解，稳态 = yaw_rate / DRIFT_SLIP_BUILD）并限制最大侧滑角
        const float decay = std::exp(-t.DRIFT_SLIP_BUILD * dt);
        const float target = yaw_rate / t.DRIFT_SLIP_BUILD;
        k.slip = clampf(k.slip * decay + target * (1.f - decay),
                        -t.DRIFT_SLIP_MAX, t.DRIFT_SLIP_MAX);
    } else {
        k.slip *= std::exp(-t.DRIFT_SLIP_RECOVER * dt);
        if (std::fabs(k.slip) < 1e-4f) k.slip = 0.f;
    }
    const float vel_yaw = k.yaw - k.slip;
    k.x += std::sin(vel_yaw) * k.speed * dt;
    k.z += std::cos(vel_yaw) * k.speed * dt;

    // 4) 投影 / 瞬移防线 / 检查点圈数（tc_track_advance）
    if (k.wall_cd > 0.f) {
        k.wall_cd -= dt;
        if (k.wall_cd < 0.f) k.wall_cd = 0.f;
    }
    tc_track_step st;
    int rc = tc_track_advance(blob, blob_len, dt, t.MAX_SPEED, t.BOOST_MAX_SPEED_FACTOR,
                              prev_x, prev_z, k.x, k.z, prev_s, prev_seg, prev_next_cp, prev_laps, &st);
    if (rc != 0) {
        // track 已在 sim_step 入口校验，此处不应失败；保护性退回
        k.drift_state = DRIFT_NORMAL;
        return;
    }
    k.x = st.x;
    k.z = st.z;
    k.s = st.s;
    k.seg = (uint16_t)st.seg;
    k.next_cp = st.next_cp;
    k.laps_done = st.laps_done;

    // 撞墙响应（按角度软贴墙）：瞬移回拉 tick 不做。
    // 越界仅夹回边界，车头不再瞬间对齐、slip 不硬清零；速度分解为切向 vt 与朝内法向 vn，
    // 切向按撞击角缩放掉速并叠轻微连续擦墙摩擦，朝墙法向按 WALL_BOUNCE 轻弹离墙；
    // 车头限速平滑转向最近墙切线，撞后冷却窗口内继续收敛（即使轻弹后本 tick 已不越界）。
    if (!st.teleported) {
        tc_projection p = tc_track_project(blob, blob_len, k.x, k.z, st.seg);
        const bool outside = std::fabs(p.lateral) > half_width;
        int wall_side = 0;
        float tx = 0.f, tz = 1.f;
        float nvx = 0.f, nvz = 0.f, nv_mag = 0.f;
        if (outside) {
            wall_side = p.lateral > 0.f ? 1 : -1;
            tc_track_tangent(blob, blob_len, p.seg, &tx, &tz);
            const float cl = wall_side > 0 ? half_width : -half_width;
            k.x = p.cx + tz * cl;
            k.z = p.cz - tx * cl;

            // 朝赛道内侧法线：右墙（lateral>0）为 (-tz,tx)，左墙取反
            const float nix = -wall_side * tz;
            const float niz = wall_side * tx;
            const float vel_yaw0 = k.yaw - k.slip;
            const float vx = std::sin(vel_yaw0) * k.speed;
            const float vz = std::cos(vel_yaw0) * k.speed;
            const float vt0 = vx * tx + vz * tz;
            const float vn0 = vx * nix + vz * niz;
            const float vmag = std::sqrt(vx * vx + vz * vz);
            // 撞击角比例 ang：0=平行擦墙，1=垂直正撞
            const float ang = (vn0 < 0.f && vmag > 1e-4f) ? clampf(-vn0 / vmag, 0.f, 1.f) : 0.f;
            float vt = vt0;
            if (k.wall_cd <= 0.f && ang > 1e-3f) {
                vt *= 1.f - (1.f - t.WALL_LOSS) * ang;
                k.wall_cd = t.WALL_COOLDOWN;
            }
            vt *= 1.f - WALL_SCRAPE_LOSS * ang * dt;
            const float vn = vn0 < 0.f ? -WALL_BOUNCE * vn0 : vn0;
            nvx = tx * vt + nix * vn;
            nvz = tz * vt + niz * vn;
            nv_mag = std::sqrt(nvx * nvx + nvz * nvz);
        } else if (k.wall_cd > 0.f && std::fabs(p.lateral) > 1e-3f) {
            // 撞墙冷却窗口内继续平滑收敛车头（即使轻弹后本 tick 已不越界）
            wall_side = p.lateral > 0.f ? 1 : -1;
            tc_track_tangent(blob, blob_len, p.seg, &tx, &tz);
        }

        if (wall_side != 0) {
            // 车头仍指向墙外时，向与当前朝向最近的墙切线限速对齐
            const float nox = wall_side * tz;   // 朝墙外法线 = -n_in
            const float noz = -wall_side * tx;
            const float hx = std::sin(k.yaw), hz = std::cos(k.yaw);
            float align_step = 0.f;
            if (hx * nox + hz * noz > 0.f) {
                // 垂直正撞时朝向与切线点积为 0（浮点误差可达 ±1e-7）：阈值内优先取赛道前进方向 +T
                const float sgn = (hx * tx + hz * tz) >= -1e-4f ? 1.f : -1.f;
                const float target = std::atan2(sgn * tx, sgn * tz);
                const float err = wrap_pi(target - k.yaw);
                const float max_step = WALL_ALIGN_RATE * dt;
                align_step = clampf(err, -max_step, max_step);
                k.yaw += align_step;
            }
            if (outside) {
                if (nv_mag > 1e-4f) {
                    const float vang = std::atan2(nvx, nvz);
                    const float nhx = std::sin(k.yaw), nhz = std::cos(k.yaw);
                    if (nvx * nhx + nvz * nhz >= 0.f) {
                        // 速度与车头同向：正向速度 + slip 表示相对车头的偏角（允许瞬时较大侧滑，随后自然回正）
                        k.speed = nv_mag;
                        k.slip = wrap_pi(k.yaw - vang);
                    } else {
                        // 速度与车头反向（如正撞法向回弹）：倒车编码
                        k.speed = -nv_mag;
                        k.slip = wrap_pi(k.yaw - vang + PI_F);
                    }
                    const float max_fwd = t.MAX_SPEED * t.BOOST_MAX_SPEED_FACTOR;
                    if (k.speed > max_fwd) k.speed = max_fwd;
                    if (k.speed < -t.REVERSE_MAX_SPEED) k.speed = -t.REVERSE_MAX_SPEED;
                } else {
                    k.speed = 0.f;
                    k.slip = 0.f;
                }
            } else if (align_step != 0.f) {
                // 非接触窗口内对齐：同步调整 slip 保持速度方向连续
                k.slip = wrap_pi(k.slip + align_step);
            }
        }
    }

    // 5) 失控/晕眩/减速计时递减（步末）；≤1e-4 归 0，slow_t 归 0 时 slow_factor 回 1.0
    //    spin_t > 0：香蕉失控倒计时；spin_t < 0：导弹晕眩倒计时（绝对值，向 0 递增）
    if (k.spin_t > 0.f) {
        k.spin_t -= dt;
        if (k.spin_t <= 1e-4f) k.spin_t = 0.f;
    } else if (k.spin_t < 0.f) {
        k.spin_t += dt;
        if (k.spin_t >= -1e-4f) k.spin_t = 0.f;
    }
    k.slow_t -= dt;
    if (k.slow_t <= 1e-4f) {
        k.slow_t = 0.f;
        k.slow_factor = 1.f;
    }
}

// 车车碰撞推挤/弹开冲量：把二维冲量 dv=(dvx,dvz) 施加到 k，
// 前向分量改写速度标量，侧向分量转成 slip 偏转（单次限幅 CAR_SLIP_DEFLECT_MAX 平滑过渡，随后按正常回正衰减）。
void apply_car_impulse(KartState& k, float dvx, float dvz, const Tuning& t) {
    const float vel_yaw = k.yaw - k.slip;
    const float fx = std::sin(vel_yaw), fz = std::cos(vel_yaw);
    k.speed += dvx * fx + dvz * fz;
    // 速度方向偏转 dtheta = dv_right / speed（倒车带符号仍成立）⇒ Δslip = -dtheta，限幅避免瞬间大滑角
    const float rx = std::cos(vel_yaw), rz = -std::sin(vel_yaw);
    const float dv_right = dvx * rx + dvz * rz;
    if (std::fabs(k.speed) > 1.f) {
        const float ds = clampf(-dv_right / k.speed, -CAR_SLIP_DEFLECT_MAX, CAR_SLIP_DEFLECT_MAX);
        k.slip = clampf(k.slip + ds, -t.DRIFT_SLIP_MAX, t.DRIFT_SLIP_MAX);
    }
    const float max_fwd = t.MAX_SPEED * t.BOOST_MAX_SPEED_FACTOR;
    if (k.speed > max_fwd) k.speed = max_fwd;
    if (k.speed < -t.REVERSE_MAX_SPEED) k.speed = -t.REVERSE_MAX_SPEED;
}

}  // namespace

extern "C" int sim_step(KartState* karts, int count, const KartInput* inputs,
                        const uint8_t* track_blob, int track_len,
                        const Tuning* tuning, float dt) {
    if (!karts || !inputs || count <= 0) return -1;
    if (!std::isfinite(dt) || !(dt > 0.f)) return -2;
    if (!tuning) return -3;
    if (!tuning_valid(tuning)) return -3;
    if (!track_blob) return -4;
    int terr = tc_track_validate(track_blob, track_len);
    if (terr != 0) return -4;

    const TrackHeader* th = reinterpret_cast<const TrackHeader*>(track_blob);
    const float half_width = th->road_width * 0.5f;

    // 扫掠圆需要每车本 tick 的起点位置（step_one 前）
    const bool can_sweep = count <= MAX_SWEEP_KARTS;
    float prev_x[MAX_SWEEP_KARTS] = {};
    float prev_z[MAX_SWEEP_KARTS] = {};
    if (can_sweep) {
        for (int i = 0; i < count; ++i) {
            prev_x[i] = karts[i].x;
            prev_z[i] = karts[i].z;
        }
    }

    for (int i = 0; i < count; ++i) {
        step_one(karts[i], inputs[i], track_blob, track_len, half_width, *tuning, dt);
    }

    // 5) 车车碰撞：i<j 按槽位升序两两配对，每对一次；
    //    flags bit3（完赛隐藏）的车不参与碰撞，套圈时不会挡住仍在比赛的其他车。
    //    步末重叠时沿法线等量分离；速度损失与回弹按法线接近速度缩放（低速轻碰近乎只分离不掉速不弹开，
    //    高速/明显接近才按 CAR_LOSS 掉速并少量弹开）；侧撞偏转量限幅经 slip 平滑过渡（随后按正常回正衰减）。
    //    连续检测（扫掠圆）：步末不重叠时，再用本 tick 起点→终点的相对位移线段与半径 min_d 的圆求交；
    //    高速浅擦边前后两个采样点都可能落在圆外（30Hz 离散隧穿），命中则按进入点法线分离并施加同一套响应。
    const float min_d = 2.f * tuning->CAR_RADIUS;
    const float min_d2 = min_d * min_d;
    float sweep_enter_r = min_d - 0.02f;  // 擦入余量：相切/极浅擦过不触发
    if (sweep_enter_r < 0.f) sweep_enter_r = 0.f;
    const float sweep_enter_r2 = sweep_enter_r * sweep_enter_r;
    for (int i = 0; i < count; ++i) {
        if (karts[i].flags & FLAG_HIDDEN) continue;
        if (karts[i].spin_t != 0.f) continue;  // 受击窗口（香蕉失控/导弹晕眩）无碰撞
        for (int j = i + 1; j < count; ++j) {
            if (karts[j].flags & FLAG_HIDDEN) continue;
            if (karts[j].spin_t != 0.f) continue;
            float dx = karts[j].x - karts[i].x;
            float dz = karts[j].z - karts[i].z;
            float d2 = dx * dx + dz * dz;
            const float yi = karts[i].yaw - karts[i].slip;
            const float yj = karts[j].yaw - karts[j].slip;
            const float vix = std::sin(yi) * karts[i].speed;
            const float viz = std::cos(yi) * karts[i].speed;
            const float vjx = std::sin(yj) * karts[j].speed;
            const float vjz = std::cos(yj) * karts[j].speed;
            bool hit = false;
            float nx = 1.f, nz = 0.f;
            if (d2 < min_d2) {
                // 步末重叠：沿步末连线法线分离（完全重叠时优先沿相对速度方向，相对速度为 0 退回 (1,0)）
                hit = true;
                float d = std::sqrt(d2);
                if (d > 1e-6f) {
                    nx = dx / d;
                    nz = dz / d;
                } else {
                    float rvx = vix - vjx, rvz = viz - vjz;
                    float rv = std::sqrt(rvx * rvx + rvz * rvz);
                    if (rv > 1e-6f) {
                        nx = rvx / rv;
                        nz = rvz / rv;
                    }
                }
            } else if (can_sweep) {
                // 步末不重叠：扫掠圆检查帧内隧穿；步初已重叠（上一 tick 处理过/正在分离）不再重复扫掠
                float p0x = prev_x[j] - prev_x[i];
                float p0z = prev_z[j] - prev_z[i];
                float d02 = p0x * p0x + p0z * p0z;
                if (d02 >= min_d2) {
                    float vx = dx - p0x;
                    float vz = dz - p0z;
                    float a = vx * vx + vz * vz;
                    float b = p0x * vx + p0z * vz;
                    if (a > 1e-8f && b < 0.f) {  // b<0：相对距离正在缩小
                        // 统一以进入半径 sweep_enter_r 求交：a·t² + 2b·t + c = 0，
                        // c = |p0|² - r²；d02 >= min_d2 > r² 保证步初在圆外（c > 0）。
                        float c = d02 - sweep_enter_r2;
                        float disc = b * b - a * c;
                        if (disc >= 0.f) {  // 最近距离 <= 进入半径
                            float t = (-b - std::sqrt(disc)) / a;  // 进入圆的最早参数
                            if (t >= 0.f && t < 1.f) {
                                float cxp = p0x + t * vx;
                                float czp = p0z + t * vz;
                                float cl = std::sqrt(cxp * cxp + czp * czp);
                                if (cl > 1e-6f) {
                                    nx = cxp / cl;
                                    nz = czp / cl;
                                    hit = true;
                                }
                            }
                        }
                    }
                }
            }
            if (!hit) continue;
            // 统一分离：把步末相对位置在法线上的投影推到 min_d。
            // 静态重叠时 proj=d、sep=min_d-d，与原「重叠量各推一半」等价；扫掠时按进入点法线分离。
            float proj = dx * nx + dz * nz;
            float sep = min_d - proj;
            if (sep > 1e-6f) {
                float push = sep * 0.5f;
                karts[i].x -= nx * push;
                karts[i].z -= nz * push;
                karts[j].x += nx * push;
                karts[j].z += nz * push;
            }
            // 法线接近速度（>0 表示相互靠近）；冲量与损失按接近速度比例缩放（碰车 A 柔和推挤）：
            // 轻碰/等速重叠 ratio≈0 → 仅位置分离几乎不掉速不弹开；满撞击按 CAR_LOSS 掉速 + CAR_BOUNCE 回弹。
            const float closing = (vix - vjx) * nx + (viz - vjz) * nz;
            const float ratio = closing > 0.f ? clampf(closing / CAR_IMPACT_REF_SPEED, 0.f, 1.f) : 0.f;
            const float loss_factor = 1.f - (1.f - tuning->CAR_LOSS) * ratio;
            karts[i].speed *= loss_factor;
            karts[j].speed *= loss_factor;
            if (closing > 0.05f) {
                // 等质量非弹性推挤项 + 少量回弹项：碰后相对法向速度 = -CAR_BOUNCE*ratio*closing
                const float jimp = 0.5f * closing * (loss_factor + CAR_BOUNCE * ratio);
                apply_car_impulse(karts[i], -jimp * nx, -jimp * nz, *tuning);
                apply_car_impulse(karts[j], jimp * nx, jimp * nz, *tuning);
            }
        }
    }

    // 6) 碰撞后仅边界夹取（不扣速）
    for (int i = 0; i < count; ++i) {
        KartState& k = karts[i];
        tc_projection p = tc_track_project(track_blob, track_len, k.x, k.z, (int)k.seg);
        if (std::fabs(p.lateral) > half_width) {
            float tx = 0.f, tz = 1.f;
            tc_track_tangent(track_blob, track_len, p.seg, &tx, &tz);
            float cl = p.lateral > 0.f ? half_width : -half_width;
            k.x = p.cx + tz * cl;
            k.z = p.cz - tx * cl;
        }
    }

    // 7) flags / 固定字段
    for (int i = 0; i < count; ++i) {
        KartState& k = karts[i];
        uint8_t flags = k.flags & FLAG_HIDDEN;  // 保留隐藏位（由规则层写入，sim 不清除）
        if (inputs[i].buttons & 1u) flags |= 1u;
        if (k.drift_state == DRIFT_BOOST) flags |= 2u;
        if (k.speed < 0.f) flags |= 4u;
        if (k.spin_t > 0.f) flags |= FLAG_SPIN;
        if (k.slow_t > 0.f) flags |= FLAG_SLOW;
        if (k.spin_t < 0.f) flags |= FLAG_STUN;
        k.flags = flags;
        k.y = 0.f;
        if (k.drift_state != DRIFT_CHARGING) k.drift_dir = 0;
    }
    return 0;
}
