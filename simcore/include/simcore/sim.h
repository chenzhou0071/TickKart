#pragma once
#include <stdint.h>
#ifdef __cplusplus
extern "C" {
#endif
/* pack(1)：内存布局即 blob 格式（KartState=72B / KartInput=13B / Tuning=108B） */
#pragma pack(push, 1)
typedef struct {
    uint8_t id;
    float x, y, z;
    float yaw;
    float speed;
    uint32_t last_input_tick;
    float s;         /* 归一化赛道进度 [0,1) */
    float drift_t;   /* 本次漂移已蓄力秒（0..DRIFT_CHARGE_TIME） */
    float boost_t;   /* Boost 剩余秒 */
    float wall_cd;   /* 撞墙减速冷却剩余秒 */
    uint8_t laps_done;
    uint8_t next_cp;     /* 下一个应通过检查点 1..8（8=终点线） */
    uint8_t rank;        /* 名次 1..4（规则层回填，sim 不改） */
    uint8_t drift_state; /* 0=Normal 1=DriftCharging 2=Boost */
    uint8_t flags;       /* bit0 漂移键；bit1 Boost；bit2 倒车；bit3 完赛隐藏（不参与车车碰撞）；bit4 打转中；bit5 减速中；bit6-7 预留 */
    uint16_t seg;        /* 投影缓存段索引；0xFFFF=无缓存 */
    uint16_t drift_charge; /* 已存集气槽进度 0..65535（=0..1，不含本次 drift_t；满槽松手自动喷后清 0） */
    float slip;          /* 侧滑角 rad：速度方向 = yaw - slip（漂移时车头指向弯内） */
    int8_t drift_dir;    /* 漂移方向：符号=甩尾方向（-1 左 / +1 右），绝对值 1=未反打，2..4=连续反打计时中；0 未锁定 */
    uint8_t item;        /* 道具槽：0 无 / 1 加速 / 2 追踪导弹 / 3 香蕉（规则层写，sim 只透传） */
    float spin_t;        /* 打转剩余秒；>0 表示打转中 */
    float spin_rate;     /* 打转角速度 rad/s（命中时写入，打转期间恒定） */
    float slow_t;        /* 减速剩余秒 */
    float slow_factor;   /* 减速倍率（0<f<=1；无减速状态时应为 1.0） */
} KartState;
typedef struct { float steer; float throttle; float brake; uint8_t buttons; } KartInput;
typedef struct {
    float MAX_SPEED;
    float ACCEL;
    float BRAKE;
    float DRAG;
    float REVERSE_MAX_SPEED;
    float REVERSE_ACCEL;
    float OVERSPEED_DECEL;
    float TURN_RATE;
    float GRIP_MIN;
    float DRIFT_CHARGE_TIME;
    float DRIFT_MIN_SPEED;
    float DRIFT_MIN_STEER;
    float DRIFT_DECEL_START;
    float DRIFT_DECEL_END;
    float DRIFT_TURN_GAIN;
    float BOOST_TIME;
    float BOOST_MAX_SPEED_FACTOR;
    float BOOST_ACCEL;
    float WALL_LOSS;
    float WALL_COOLDOWN;
    float CAR_RADIUS;
    float CAR_LOSS;
    float TURN_SPEED_FACTOR; /* 普通态满打转向时极速倍率（漂移蓄力/Boost 不减上限） */
    float DRIFT_SLIP_MAX;    /* 漂移最大侧滑角 rad（车头与速度方向最大夹角） */
    float DRIFT_SLIP_BUILD;  /* 侧滑角建立速率 1/s（越大甩尾越快） */
    float DRIFT_SLIP_RECOVER;/* 非漂移态侧滑角回正速率 1/s */
    float DRIFT_COUNTER_GAIN;/* 漂移中反打方向时的转向倍率系数（1=不减速，0=完全拉直） */
} Tuning;
#pragma pack(pop)
/* 返回 0=OK；-1 空指针/数量；-2 dt 非法；-3 tuning 非法；-4 track 非法 */
int sim_step(KartState* karts, int count, const KartInput* inputs,
             const uint8_t* track_blob, int track_len,
             const Tuning* tuning, float dt);
#ifdef __cplusplus
}
#endif
