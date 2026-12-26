using System;
using TickKart.Interp;
using TickKart.Net;

namespace TickKart.Sim
{
    /// <summary>
    /// 方案3：接近威胁短暂 Follow 的兜底检测（无 Unity 依赖，EditMode 可测）。
    /// 把对方最新快照从 latestTick 外推到 targetTick（优先用 SnapshotBuffer 差分运动学 Vx/Vz，
    /// 缺失时回退 yaw/speed 直线外推），与本机给定状态在相对位移空间
    /// 做半径 R = 2*CAR_RADIUS + Margin 的扫掠圆接触检测（不区分方向，对撞/追尾/并排侧擦统一处理）；
    /// 接触法线接近速度 >= MinClosingSpeed（低速门槛覆盖并排侧擦与同向追尾）即判威胁。
    /// </summary>
    public static class ProximityDetector
    {
        public const float TickDt = NetClock.TickDtF;
        public const float KartRadiusSum = 2.4f; // 两车碰撞半径和（服务端 CAR_RADIUS*2）
        public const float Margin = 0.25f;
        public const float Radius = KartRadiusSum + Margin;
        public const float HorizonSec = 0.25f;   // 相对当前时刻向前看的接触窗口（提前切换，避免贴脸才切）
        public const float MinClosingSpeed = 1.5f; // 低速接近门槛（m/s）：覆盖追尾/并排侧擦，忽略几乎平行的静止贴近
        public const float MaxExtrapSec = 0.4f;   // 对方外推上限，防异常 tick 差

        public const byte FlagHidden = 0x08;      // 完赛隐藏：服务端不参与碰撞
        public const byte FlagHitSkip = 0x50;     // spin(0x10)|stun(0x40)：服务端 spin_t!=0 跳过车车碰撞

        public struct Threat
        {
            public bool Active;
            public byte OppId;
            public float ClosingSpeed;
            public float Ttc;
            public float Distance; // 对齐时刻（targetTick）的当前间距
        }

        /// <summary>
        /// 在统一时间轴 targetTick 上评估一次威胁（多次调用零分配）。
        /// self 已处于 targetTick 的位置/速度；对方位置按 (targetTick - latestTick)*TickDt 外推（clamp 0..MaxExtrapSec）。
        /// </summary>
        public static Threat Evaluate(float selfX, float selfZ, float selfVx, float selfVz,
            double targetTick, uint latestTick, Protocol.KartState[] karts, int selfId)
        {
            return Evaluate(selfX, selfZ, selfVx, selfVz, targetTick, latestTick, karts, selfId, null);
        }

        /// <summary>
        /// 带运动学重载：kin 按 id 索引（SnapshotBuffer.CopyLatestKinematics）；有效时用差分速度（含漂移滑角），
        /// 缺失/无效时逐车回退 yaw/speed。
        /// </summary>
        public static Threat Evaluate(float selfX, float selfZ, float selfVx, float selfVz,
            double targetTick, uint latestTick, Protocol.KartState[] karts, int selfId, SnapshotBuffer.KartKin[] kin)
        {
            Threat best = default;
            best.OppId = 0xFF;
            if (karts == null) return best;

            double alignTicks = targetTick - (double)latestTick;
            if (alignTicks < 0.0) alignTicks = 0.0;
            double alignSec = alignTicks * TickDt;
            if (alignSec > MaxExtrapSec) alignSec = MaxExtrapSec;
            float align = (float)alignSec;

            float r2 = Radius * Radius;
            double bestTtc = double.MaxValue;
            for (int i = 0; i < karts.Length; i++)
            {
                Protocol.KartState k = karts[i];
                if (k.Id == (byte)selfId) continue;
                if ((k.Flags & (FlagHidden | FlagHitSkip)) != 0) continue;

                float ovx, ovz;
                if (kin != null && k.Id < kin.Length && kin[k.Id].Valid)
                {
                    ovx = kin[k.Id].Vx;
                    ovz = kin[k.Id].Vz;
                }
                else
                {
                    float sinY = (float)Math.Sin(k.Yaw);
                    float cosY = (float)Math.Cos(k.Yaw);
                    ovx = sinY * k.Speed;
                    ovz = cosY * k.Speed;
                }
                float ox = k.X + ovx * align;
                float oz = k.Z + ovz * align;

                float dx = ox - selfX;
                float dz = oz - selfZ;
                float dvx = ovx - selfVx;
                float dvz = ovz - selfVz;
                float a = dvx * dvx + dvz * dvz;
                if (a < 1e-6f) continue;

                float b = dx * dvx + dz * dvz;
                float c = dx * dx + dz * dz - r2;
                float tEnter;
                if (c <= 0f)
                {
                    // 对齐时刻已在检测半径内：立即判定（法线取当前相对位置方向）
                    tEnter = 0f;
                }
                else
                {
                    if (b >= 0f) continue; // 相对距离未在缩小
                    float disc = b * b - a * c;
                    if (disc < 0f) continue; // 最近距离仍大于半径（未接触）
                    tEnter = (-b - (float)Math.Sqrt(disc)) / a;
                    if (tEnter < 0f) tEnter = 0f;
                }
                if (tEnter > HorizonSec) continue;

                float cx = dx + dvx * tEnter;
                float cz = dz + dvz * tEnter;
                float cl = (float)Math.Sqrt(cx * cx + cz * cz);
                float nx, nz;
                if (cl > 1e-4f)
                {
                    nx = cx / cl;
                    nz = cz / cl;
                }
                else
                {
                    // 同心兜底：沿相对速度反方向取法线，使接近速度为正
                    float al = (float)Math.Sqrt(a);
                    nx = -dvx / al;
                    nz = -dvz / al;
                }
                float closing = -(dvx * nx + dvz * nz);
                if (closing < MinClosingSpeed) continue;

                if (!best.Active || tEnter < bestTtc || (tEnter == bestTtc && closing > best.ClosingSpeed))
                {
                    best.Active = true;
                    best.OppId = k.Id;
                    best.ClosingSpeed = closing;
                    best.Ttc = tEnter;
                    best.Distance = (float)Math.Sqrt(dx * dx + dz * dz);
                    bestTtc = tEnter;
                }
            }
            return best;
        }
    }
}
