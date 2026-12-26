using System;
using TickKart.Net;
using UnityEngine;

namespace TickKart.Interp
{
    /// <summary>
    /// 1s+ 快照环形缓冲 + 服务器时间估计 + 100ms 延迟插值（规格 §5.4）。
    /// 时间口径：serverTime = tick × TickDt（服务器 30Hz tick）；
    /// offset 样本 = 本地到达时间 − RTT/2 − serverTime，EMA 平滑；
    /// 渲染时间 = 服务器时间估计 − 100ms。
    /// 两帧间位置 lerp、yaw 最短弧插值；超出最新帧 ≤100ms 外推，
    /// >100ms 定格并置 NetworkWarning（规格：定格并显示网络警告）。
    /// 运动学：Push 时按前后两帧差分估计每车世界速度 Vx/Vz 与角速度 YawRate（含漂移滑角）；
    /// 间隔过大/隐藏/异常位移回退朝向×速度。预测/Follow 统一呈现时间轴路径通过 SampleServerTime
    /// 传 PredictionExtrapolateSec（0.4s）放宽外推上限，与 Predictor 对手外推上限一致。
    /// </summary>
    public sealed class SnapshotBuffer
    {
        public const int Capacity = 64; // 30Hz × ~2s
        public const float TickDt = 1f / 30f;
        public const double RenderDelaySec = 0.100;
        public const double MaxExtrapolateSec = 0.100;
        public const double PredictionExtrapolateSec = 0.4; // 预测/Follow 统一时间轴路径外推上限（与 Predictor.MaxOppExtrapSec 对齐）
        public const float OffsetEmaAlpha = 0.1f;
        public const int MaxKarts = 8;
        public const int KinMaxGapTicks = 6;    // 相邻快照间隔超过该 tick 数（200ms）不做差分，回退朝向×速度
        public const float KinMaxSpeed = 60f;   // 差分速度合理上限（m/s，覆盖 Boost 极速余量）
        public const float KinMaxYawRate = 15f; // 差分角速度上限（rad/s）
        private const byte FlagHidden = 0x08;

        /// <summary>单车运动学估计（世界速度 m/s + 角速度 rad/s）；Valid=该 id 在本帧存在估计。</summary>
        public struct KartKin
        {
            public float Vx, Vz;
            public float YawRate;
            public bool Valid;
        }

        public struct SampledKart
        {
            public byte Id;
            public float X, Y, Z, Yaw, Speed;
            public uint LastInputTick;
            public byte LapsDone, Rank, DriftState, Flags, DriftCharge;
            public byte Item;
            public bool Extrapolated;
            public float Vx, Vz, YawRate;
        }

        private struct Entry
        {
            public uint Tick;
            public double ServerTime;
            public Protocol.KartState[] Karts;
        }

        private readonly Entry[] _ring = new Entry[Capacity];
        // 与 _ring 同槽位的每车运动学（索引 = ring槽 × MaxKarts + id）
        private readonly KartKin[] _kinRing = new KartKin[Capacity * MaxKarts];
        private int _head;
        private int _count;
        private bool _hasOffset;
        private double _serverOffset; // localNow − serverNow
        private uint _newestTick;
        private float _lastRttSec;

        /// <summary>快照缺口 >100ms（已定格）或尚无快照时为 true，用于网络警告。</summary>
        public bool NetworkWarning { get; private set; }
        public float LastRttSec => _lastRttSec;
        public int Count => _count;
        public long Rejected { get; private set; }
        public double LastRenderTime { get; private set; }

        /// <summary>当前服务器时间估计（不修改状态的小工具，便于诊断）。</summary>
        public double EstimateServerTime(double localNow)
        {
            return localNow - _serverOffset;
        }

        /// <summary>
        /// 推入一帧快照。只接受 tick 严格递增的帧（乱序/重复返回 false）。
        /// karts 数组所有权转移给缓冲（调用方不要再改）。
        /// </summary>
        public bool Push(uint tick, Protocol.KartState[] karts, double localNow, float rttSec)
        {
            if (karts == null || karts.Length == 0) return false;
            if (_count > 0 && tick <= _newestTick)
            {
                Rejected++;
                return false;
            }
            if (rttSec < 0f) rttSec = 0f;
            double serverTime = tick * (double)TickDt;
            double sample = localNow - 0.5 * rttSec - serverTime;
            if (!_hasOffset)
            {
                _serverOffset = sample;
                _hasOffset = true;
            }
            else if (Math.Abs(sample - _serverOffset) <= 1.0)
            {
                // 异常大跳变（卡顿/时钟异常）本帧不吸收，避免渲染时间被一次带偏
                _serverOffset += OffsetEmaAlpha * (sample - _serverOffset);
            }
            _lastRttSec = rttSec;

            // 覆盖前先取上一帧（最新帧）用于差分运动学
            bool hasPrev = _count > 0;
            Entry prev = hasPrev ? _ring[(_head + _count - 1) % Capacity] : default;
            int pos;
            if (_count == Capacity)
            {
                pos = _head;
                _head = (_head + 1) % Capacity;
            }
            else
            {
                pos = (_head + _count) % Capacity;
                _count++;
            }
            var e = new Entry { Tick = tick, ServerTime = serverTime, Karts = karts };
            _ring[pos] = e;
            FillKinematics(pos, prev, hasPrev, tick, karts);
            _newestTick = tick;
            return true;
        }

        private void FillKinematics(int pos, Entry prev, bool hasPrev, uint tick, Protocol.KartState[] karts)
        {
            int kinBase = pos * MaxKarts;
            Array.Clear(_kinRing, kinBase, MaxKarts);
            for (int i = 0; i < karts.Length; i++)
            {
                Protocol.KartState k = karts[i];
                if (k.Id >= MaxKarts) continue;
                KartKin kin;
                if (!TryDiffKin(prev, hasPrev, tick, k, out kin))
                {
                    float sinY = Mathf.Sin(k.Yaw);
                    float cosY = Mathf.Cos(k.Yaw);
                    kin.Vx = sinY * k.Speed;
                    kin.Vz = cosY * k.Speed;
                    kin.YawRate = 0f;
                }
                kin.Valid = true;
                _kinRing[kinBase + k.Id] = kin;
            }
        }

        private static bool TryDiffKin(Entry prev, bool hasPrev, uint tick, Protocol.KartState cur, out KartKin kin)
        {
            kin = default;
            if (!hasPrev || tick <= prev.Tick) return false;
            uint dtTicks = tick - prev.Tick;
            if (dtTicks > (uint)KinMaxGapTicks) return false;
            if ((cur.Flags & FlagHidden) != 0) return false;
            Protocol.KartState pk = default;
            bool found = false;
            for (int i = 0; i < prev.Karts.Length; i++)
            {
                if (prev.Karts[i].Id == cur.Id)
                {
                    pk = prev.Karts[i];
                    found = true;
                    break;
                }
            }
            if (!found || (pk.Flags & FlagHidden) != 0) return false;
            float dt = dtTicks * TickDt;
            float vx = (cur.X - pk.X) / dt;
            float vz = (cur.Z - pk.Z) / dt;
            if (float.IsNaN(vx) || float.IsNaN(vz)) return false;
            if (vx * vx + vz * vz > KinMaxSpeed * KinMaxSpeed) return false;
            float yawRate = YawDelta(pk.Yaw, cur.Yaw) / dt;
            if (float.IsNaN(yawRate)) return false;
            if (yawRate > KinMaxYawRate) yawRate = KinMaxYawRate;
            else if (yawRate < -KinMaxYawRate) yawRate = -KinMaxYawRate;
            kin.Vx = vx;
            kin.Vz = vz;
            kin.YawRate = yawRate;
            return true;
        }

        private static float YawDelta(float fromYaw, float toYaw)
        {
            double d = (double)toYaw - fromYaw;
            d -= Math.Round(d / (2.0 * Math.PI)) * (2.0 * Math.PI);
            return (float)d;
        }

        /// <summary>
        /// 按渲染时间（localNow − 服务器估计 − 100ms）采样所有车，按 Protocol.KartState.Id 写入 outKarts。
        /// 返回有效车辆数（服务器 slot 为 0..n-1 连续，读取 outKarts[0..n-1]）。
        /// </summary>
        public int Sample(double localNow, SampledKart[] outKarts)
        {
            if (outKarts == null) throw new ArgumentNullException(nameof(outKarts));
            int cap = Math.Min(outKarts.Length, MaxKarts);
            if (!_hasOffset || _count == 0)
            {
                NetworkWarning = true;
                LastRenderTime = 0;
                return 0;
            }
            double renderTime = localNow - _serverOffset - RenderDelaySec;
            LastRenderTime = renderTime;
            bool freezeBeyond;
            int n = SampleAt(renderTime, outKarts, cap, MaxExtrapolateSec, out freezeBeyond);
            NetworkWarning = freezeBeyond;
            return n;
        }

        /// <summary>
        /// 按绝对服务器时间采样所有车（delay 0，供 Follow 模式与交接使用）；默认外推上限 MaxExtrapolateSec（0.1s），
        /// 与 Sample 共用插值/外推/定格逻辑，但不依赖 offset，且不修改 NetworkWarning 与 LastRenderTime。
        /// 空缓冲返回 0 且不改任何状态。
        /// </summary>
        public int SampleServerTime(double serverTime, SampledKart[] outKarts)
        {
            return SampleServerTime(serverTime, outKarts, MaxExtrapolateSec, out _);
        }

        /// <summary>按绝对服务器时间采样，可指定外推上限（预测/Follow 统一时间轴传 PredictionExtrapolateSec）；不改状态。</summary>
        public int SampleServerTime(double serverTime, SampledKart[] outKarts, double maxExtrapSec)
        {
            return SampleServerTime(serverTime, outKarts, maxExtrapSec, out _);
        }

        /// <summary>按绝对服务器时间采样并返回是否因超出外推上限而冻结（freezeBeyond）；空缓冲返回 0 且 freezeBeyond=false。</summary>
        public int SampleServerTime(double serverTime, SampledKart[] outKarts, double maxExtrapSec, out bool freezeBeyond)
        {
            if (outKarts == null) throw new ArgumentNullException(nameof(outKarts));
            freezeBeyond = false;
            int cap = Math.Min(outKarts.Length, MaxKarts);
            if (_count == 0) return 0;
            return SampleAt(serverTime, outKarts, cap, maxExtrapSec, out freezeBeyond);
        }

        // 按帧 ServerTime 采样核心：早于最早定格最早；晚于最新 ≤maxExtrapSec 外推、>maxExtrapSec 定格最新并置 freezeBeyond。
        private int SampleAt(double sampleTime, SampledKart[] outKarts, int cap, double maxExtrapSec, out bool freezeBeyond)
        {
            freezeBeyond = false;
            int firstIdx = _head;
            int lastIdx = (_head + _count - 1) % Capacity;
            Entry first = _ring[firstIdx];
            Entry last = _ring[lastIdx];

            if (sampleTime <= first.ServerTime)
            {
                // 缓冲尚未覆盖采样时刻（刚开赛）：用最早帧定格
                FillSingle(first, firstIdx, outKarts, cap, false);
                return Math.Min(first.Karts.Length, cap);
            }
            if (sampleTime >= last.ServerTime)
            {
                double gap = sampleTime - last.ServerTime;
                if (gap > maxExtrapSec)
                {
                    freezeBeyond = true;
                    FillSingle(last, lastIdx, outKarts, cap, true);
                }
                else
                {
                    FillExtrapolated(last, lastIdx, (float)gap, outKarts, cap);
                }
                return Math.Min(last.Karts.Length, cap);
            }

            int aIdx = firstIdx;
            int bIdx = lastIdx;
            Entry a = first, b = last;
            for (int i = 0; i + 1 < _count; i++)
            {
                int ci = (_head + i) % Capacity;
                int ni = (_head + i + 1) % Capacity;
                Entry cur = _ring[ci];
                Entry nxt = _ring[ni];
                if (cur.ServerTime <= sampleTime && sampleTime < nxt.ServerTime)
                {
                    a = cur;
                    b = nxt;
                    aIdx = ci;
                    bIdx = ni;
                    break;
                }
            }
            double span = b.ServerTime - a.ServerTime;
            float t = span > 1e-9 ? (float)((sampleTime - a.ServerTime) / span) : 1f;
            FillInterpolated(a, aIdx, b, bIdx, t, outKarts, cap);
            return Math.Min(a.Karts.Length, cap);
        }

        public void Clear()
        {
            _head = 0;
            _count = 0;
            _hasOffset = false;
            _serverOffset = 0;
            _newestTick = 0;
            _lastRttSec = 0f;
            Array.Clear(_kinRing, 0, _kinRing.Length);
            NetworkWarning = false;
            LastRenderTime = 0;
        }

        /// <summary>复制最新帧每车运动学（按 id 索引，缺失槽位 Valid=false），供 Predictor/ProximityDetector 与呈现路径共用同一估计。</summary>
        public bool CopyLatestKinematics(KartKin[] outKin)
        {
            if (outKin == null) throw new ArgumentNullException(nameof(outKin));
            if (_count == 0) return false;
            int cap = Math.Min(outKin.Length, MaxKarts);
            Array.Clear(outKin, 0, cap);
            int idx = (_head + _count - 1) % Capacity;
            Entry last = _ring[idx];
            int baseOff = idx * MaxKarts;
            for (int i = 0; i < last.Karts.Length; i++)
            {
                byte id = last.Karts[i].Id;
                if (id >= cap) continue;
                outKin[id] = _kinRing[baseOff + id];
            }
            return true;
        }

        private KartKin KinAt(int entryIdx, byte id)
        {
            if (id >= MaxKarts) return default;
            return _kinRing[entryIdx * MaxKarts + id];
        }

        private static KartKin FallbackKin(Protocol.KartState k)
        {
            float sinY = Mathf.Sin(k.Yaw);
            float cosY = Mathf.Cos(k.Yaw);
            return new KartKin
            {
                Vx = sinY * k.Speed,
                Vz = cosY * k.Speed,
                YawRate = 0f,
                Valid = true,
            };
        }

        private void FillInterpolated(Entry a, int aIdx, Entry b, int bIdx, float t, SampledKart[] outKarts, int cap)
        {
            for (int i = 0; i < a.Karts.Length; i++)
            {
                Protocol.KartState ka = a.Karts[i];
                if (ka.Id >= cap) continue;
                Protocol.KartState kb = FindKart(b, ka.Id, ka);
                KartKin kka = KinAt(aIdx, ka.Id);
                if (!kka.Valid) kka = FallbackKin(ka);
                KartKin kkb = KinAt(bIdx, ka.Id);
                if (!kkb.Valid) kkb = kka;
                float yawDelta = Mathf.DeltaAngle(ka.Yaw * Mathf.Rad2Deg, kb.Yaw * Mathf.Rad2Deg) * Mathf.Deg2Rad;
                outKarts[ka.Id] = new SampledKart
                {
                    Id = ka.Id,
                    X = ka.X + (kb.X - ka.X) * t,
                    Y = ka.Y + (kb.Y - ka.Y) * t,
                    Z = ka.Z + (kb.Z - ka.Z) * t,
                    Yaw = ka.Yaw + yawDelta * t,
                    Speed = ka.Speed + (kb.Speed - ka.Speed) * t,
                    // 离散字段取较早帧 a，避免名次/圈数/状态/道具槽随插值抖动
                    LastInputTick = ka.LastInputTick,
                    LapsDone = ka.LapsDone,
                    Rank = ka.Rank,
                    DriftState = ka.DriftState,
                    Flags = ka.Flags,
                    DriftCharge = ka.DriftCharge,
                    Item = ka.Item,
                    Extrapolated = false,
                    Vx = kka.Vx + (kkb.Vx - kka.Vx) * t,
                    Vz = kka.Vz + (kkb.Vz - kka.Vz) * t,
                    YawRate = kka.YawRate + (kkb.YawRate - kka.YawRate) * t,
                };
            }
        }

        private void FillExtrapolated(Entry last, int lastIdx, float gap, SampledKart[] outKarts, int cap)
        {
            for (int i = 0; i < last.Karts.Length; i++)
            {
                Protocol.KartState k = last.Karts[i];
                if (k.Id >= cap) continue;
                KartKin kin = KinAt(lastIdx, k.Id);
                if (!kin.Valid) kin = FallbackKin(k);
                // 差分速度外推位置（含滑角）；角速度非零时取半程旋转后的平均速度方向（圆弧近似）
                float yaw = k.Yaw + kin.YawRate * gap;
                float half = kin.YawRate * gap * 0.5f;
                float dx, dz;
                if (Mathf.Abs(half) > 1e-5f)
                {
                    float c = Mathf.Cos(half);
                    float s = Mathf.Sin(half);
                    dx = (kin.Vx * c + kin.Vz * s) * gap;
                    dz = (kin.Vz * c - kin.Vx * s) * gap;
                }
                else
                {
                    dx = kin.Vx * gap;
                    dz = kin.Vz * gap;
                }
                outKarts[k.Id] = new SampledKart
                {
                    Id = k.Id,
                    X = k.X + dx,
                    Y = k.Y,
                    Z = k.Z + dz,
                    Yaw = yaw,
                    Speed = k.Speed,
                    LastInputTick = k.LastInputTick,
                    LapsDone = k.LapsDone,
                    Rank = k.Rank,
                    DriftState = k.DriftState,
                    Flags = k.Flags,
                    DriftCharge = k.DriftCharge,
                    Item = k.Item,
                    Extrapolated = true,
                    Vx = kin.Vx,
                    Vz = kin.Vz,
                    YawRate = kin.YawRate,
                };
            }
        }

        private void FillSingle(Entry e, int eIdx, SampledKart[] outKarts, int cap, bool extrapolated)
        {
            for (int i = 0; i < e.Karts.Length; i++)
            {
                Protocol.KartState k = e.Karts[i];
                if (k.Id >= cap) continue;
                KartKin kin = KinAt(eIdx, k.Id);
                if (!kin.Valid) kin = FallbackKin(k);
                outKarts[k.Id] = new SampledKart
                {
                    Id = k.Id,
                    X = k.X,
                    Y = k.Y,
                    Z = k.Z,
                    Yaw = k.Yaw,
                    Speed = k.Speed,
                    LastInputTick = k.LastInputTick,
                    LapsDone = k.LapsDone,
                    Rank = k.Rank,
                    DriftState = k.DriftState,
                    Flags = k.Flags,
                    DriftCharge = k.DriftCharge,
                    Item = k.Item,
                    Extrapolated = extrapolated,
                    Vx = kin.Vx,
                    Vz = kin.Vz,
                    YawRate = kin.YawRate,
                };
            }
        }

        private static Protocol.KartState FindKart(Entry e, byte id, Protocol.KartState fallback)
        {
            for (int i = 0; i < e.Karts.Length; i++)
            {
                if (e.Karts[i].Id == id) return e.Karts[i];
            }
            return fallback;
        }
    }
}
