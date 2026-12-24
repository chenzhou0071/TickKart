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
    /// 两帧间位置 lerp、yaw 最短弧插值；超出最新帧 ≤100ms 按速度/朝向线性外推，
    /// >100ms 定格并置 NetworkWarning（规格：定格并显示网络警告）。
    /// </summary>
    public sealed class SnapshotBuffer
    {
        public const int Capacity = 64; // 30Hz × ~2s
        public const float TickDt = 1f / 30f;
        public const double RenderDelaySec = 0.100;
        public const double MaxExtrapolateSec = 0.100;
        public const float OffsetEmaAlpha = 0.1f;
        public const int MaxKarts = 8;

        public struct SampledKart
        {
            public byte Id;
            public float X, Y, Z, Yaw, Speed;
            public uint LastInputTick;
            public byte LapsDone, Rank, DriftState, Flags, DriftCharge;
            public byte Item;
            public bool Extrapolated;
        }

        private struct Entry
        {
            public uint Tick;
            public double ServerTime;
            public Protocol.KartState[] Karts;
        }

        private readonly Entry[] _ring = new Entry[Capacity];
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

            var e = new Entry { Tick = tick, ServerTime = serverTime, Karts = karts };
            if (_count == Capacity)
            {
                _ring[_head] = e;
                _head = (_head + 1) % Capacity;
            }
            else
            {
                _ring[(_head + _count) % Capacity] = e;
                _count++;
            }
            _newestTick = tick;
            return true;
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
            int n = SampleAt(renderTime, outKarts, cap, out freezeBeyond);
            NetworkWarning = freezeBeyond;
            return n;
        }

        /// <summary>
        /// 按绝对服务器时间采样所有车（delay 0，供 Follow 模式与交接使用）；
        /// 与 Sample 共用插值/≤100ms 外推/>100ms 定格逻辑，但不依赖 offset，
        /// 且不修改 NetworkWarning 与 LastRenderTime。空缓冲返回 0 且不改任何状态。
        /// </summary>
        public int SampleServerTime(double serverTime, SampledKart[] outKarts)
        {
            if (outKarts == null) throw new ArgumentNullException(nameof(outKarts));
            int cap = Math.Min(outKarts.Length, MaxKarts);
            if (_count == 0) return 0;
            bool freezeBeyond;
            return SampleAt(serverTime, outKarts, cap, out freezeBeyond);
        }

        // 按帧 ServerTime 采样核心：早于最早定格最早；晚于最新 ≤0.1s 外推、>0.1s 定格最新并置 freezeBeyond。
        private int SampleAt(double sampleTime, SampledKart[] outKarts, int cap, out bool freezeBeyond)
        {
            freezeBeyond = false;
            Entry first = _ring[_head];
            Entry last = _ring[(_head + _count - 1) % Capacity];

            if (sampleTime <= first.ServerTime)
            {
                // 缓冲尚未覆盖采样时刻（刚开赛）：用最早帧定格
                FillSingle(first, outKarts, cap, false);
                return Math.Min(first.Karts.Length, cap);
            }
            if (sampleTime >= last.ServerTime)
            {
                double gap = sampleTime - last.ServerTime;
                if (gap > MaxExtrapolateSec)
                {
                    freezeBeyond = true;
                    FillSingle(last, outKarts, cap, true);
                }
                else
                {
                    FillExtrapolated(last, (float)gap, outKarts, cap);
                }
                return Math.Min(last.Karts.Length, cap);
            }

            Entry a = first, b = last;
            for (int i = 0; i + 1 < _count; i++)
            {
                Entry cur = _ring[(_head + i) % Capacity];
                Entry nxt = _ring[(_head + i + 1) % Capacity];
                if (cur.ServerTime <= sampleTime && sampleTime < nxt.ServerTime)
                {
                    a = cur;
                    b = nxt;
                    break;
                }
            }
            double span = b.ServerTime - a.ServerTime;
            float t = span > 1e-9 ? (float)((sampleTime - a.ServerTime) / span) : 1f;
            FillInterpolated(a, b, t, outKarts, cap);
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
            NetworkWarning = false;
            LastRenderTime = 0;
        }

        private static void FillInterpolated(Entry a, Entry b, float t, SampledKart[] outKarts, int cap)
        {
            for (int i = 0; i < a.Karts.Length; i++)
            {
                Protocol.KartState ka = a.Karts[i];
                if (ka.Id >= cap) continue;
                Protocol.KartState kb = FindKart(b, ka.Id, ka);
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
                };
            }
        }

        private static void FillExtrapolated(Entry last, float gap, SampledKart[] outKarts, int cap)
        {
            for (int i = 0; i < last.Karts.Length; i++)
            {
                Protocol.KartState k = last.Karts[i];
                if (k.Id >= cap) continue;
                // forward = (sin yaw, cos yaw)，与 simcore 约定一致
                float dx = Mathf.Sin(k.Yaw) * k.Speed * gap;
                float dz = Mathf.Cos(k.Yaw) * k.Speed * gap;
                outKarts[k.Id] = new SampledKart
                {
                    Id = k.Id,
                    X = k.X + dx,
                    Y = k.Y,
                    Z = k.Z + dz,
                    Yaw = k.Yaw,
                    Speed = k.Speed,
                    LastInputTick = k.LastInputTick,
                    LapsDone = k.LapsDone,
                    Rank = k.Rank,
                    DriftState = k.DriftState,
                    Flags = k.Flags,
                    DriftCharge = k.DriftCharge,
                    Item = k.Item,
                    Extrapolated = true,
                };
            }
        }

        private static void FillSingle(Entry e, SampledKart[] outKarts, int cap, bool extrapolated)
        {
            for (int i = 0; i < e.Karts.Length; i++)
            {
                Protocol.KartState k = e.Karts[i];
                if (k.Id >= cap) continue;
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
