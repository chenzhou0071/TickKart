-- 默认玩法数值表（唯一数值来源；每 tick 由 room.lua 打包为 27×f32=108B 传给 sim_core）。
-- 字段声明顺序必须与 simcore/include/simcore/sim.h 的 Tuning 结构体完全一致：
-- MAX_SPEED, ACCEL, BRAKE, DRAG, REVERSE_MAX_SPEED, REVERSE_ACCEL, OVERSPEED_DECEL,
-- TURN_RATE, GRIP_MIN, DRIFT_CHARGE_TIME, DRIFT_MIN_SPEED, DRIFT_MIN_STEER,
-- DRIFT_DECEL_START, DRIFT_DECEL_END, DRIFT_TURN_GAIN, BOOST_TIME,
-- BOOST_MAX_SPEED_FACTOR, BOOST_ACCEL, WALL_LOSS, WALL_COOLDOWN, CAR_RADIUS, CAR_LOSS,
-- TURN_SPEED_FACTOR, DRIFT_SLIP_MAX, DRIFT_SLIP_BUILD, DRIFT_SLIP_RECOVER, DRIFT_COUNTER_GAIN
-- 校验规则（rules/race.lua validate_tuning / hotfix.lua 共用）：全部为有限正数；
-- 仅 DRIFT_MIN_STEER 允许为 0；DRIFT_DECEL_END >= DRIFT_DECEL_START。
return {
    MAX_SPEED = 30.0,             -- m/s 基础极速
    ACCEL = 12.0,                 -- m/s^2 油门加速度
    BRAKE = 20.0,                 -- m/s^2 刹车减速度
    DRAG = 1.5,                   -- m/s^2 松油阻力
    REVERSE_MAX_SPEED = 6.0,      -- m/s 倒车极速
    REVERSE_ACCEL = 6.0,          -- m/s^2 倒车加速度
    OVERSPEED_DECEL = 12.0,       -- m/s^2 超速回落减速度
    TURN_RATE = 2.3,              -- rad/s 满抓地转向角速度（满速瞬间≈132°/s；普通满舵稳态 22 m/s 时≈111°/s、半径约 11.4m）
    GRIP_MIN = 0.4,               -- 静止时转向效率下限
    DRIFT_CHARGE_TIME = 1.2,      -- s 集气槽满槽所需蓄力时间（单次蓄满或 2~3 次短漂移累计攒满，满槽松手自动大喷）
    DRIFT_MIN_SPEED = 5.0,        -- m/s 可进入漂移的最低速度
    DRIFT_MIN_STEER = 0.2,        -- 可进入漂移的最小转向输入（唯一允许 0 的字段）
    DRIFT_DECEL_START = 8.0,      -- m/s^2 起漂减速度（全油门净加速 +2.5 m/s²；按本次漂移蓄力递增；跨漂移进度存入集气槽不清零）
    DRIFT_DECEL_END = 15.0,       -- m/s^2 满蓄减速度（全油门净加速 -4.5 m/s²；蓄满 1.2s 速度约 30→28.1 m/s，持续漂移每秒再掉 4.5 m/s）
    DRIFT_TURN_GAIN = 1.2,        -- 漂移转向倍率（满速 ω≈2.76 rad/s≈158°/s、半径约 10.9m）
    BOOST_TIME = 1.5,             -- s Boost 持续时间
    BOOST_MAX_SPEED_FACTOR = 1.3, -- Boost 极速倍率
    BOOST_ACCEL = 15.0,           -- m/s^2 Boost 推力
    WALL_LOSS = 0.75,             -- 撞墙切向速度保留系数（按撞击角缩放：擦墙几乎不掉速，正撞大幅掉速）
    WALL_COOLDOWN = 0.25,         -- s 撞墙冲击损失冷却兼车头平滑对齐墙切线的窗口
    CAR_RADIUS = 1.2,             -- m 车车碰撞半径
    CAR_LOSS = 0.85,              -- 车车碰撞速度保留系数（满撞击时；按法线接近速度缩放，轻碰几乎不掉速）
    TURN_SPEED_FACTOR = 22.0 / 30.0, -- 普通态满打转向极速倍率（30→22 m/s；漂移蓄力/Boost 不减上限）
    DRIFT_SLIP_MAX = 0.70,        -- rad 漂移最大侧滑角上限（约 40°；当前数值稳态约 0.46 rad≈26°）
    DRIFT_SLIP_BUILD = 6.0,       -- 1/s 侧滑角建立速率（约 0.17s 甩到稳态）
    DRIFT_SLIP_RECOVER = 18.0,    -- 1/s 非漂移态侧滑角回正速率（约 0.15s 回正）
    DRIFT_COUNTER_GAIN = 0.4,     -- 漂移中反打方向转向倍率系数（全反打=基础漂移转向的 40%，拉宽弧线）
}
