using System;

namespace TickKart.Net
{
    /// <summary>
    /// S4：客户端时钟/lead/漂移估计（纯 C#，无 Unity 依赖，主线程单线程调用）。
    /// 每收到一帧服务端快照调用 OnSnapshot(tick, localNow, rttSec)：
    ///   - offset = localNow - 0.5*rttSec - tick*TickDt（首帧直接吸收，之后 |Δ|≤1s 用 EMA 0.1 平滑，>1s 不吸收）；
    ///   - lead = clamp(floor(0.5*rttSec/TickDt)+2, 2, 8)（升立即生效，降需连续 1s 低于当前值；RTT<66.7ms 时保持最低 2）；
    ///   - 约 60s 采样环估计时钟漂移（ticks/min）。
    /// </summary>
    public sealed class NetClock
    {
        public const double TickDt = 1.0 / 30.0;
        public const float TickDtF = 1f / 30f;

        public const float OffsetEmaAlpha = 0.1f;
        public const double OffsetMaxJumpSec = 1.0;
        public const int LeadMin = 2;
        public const int LeadMax = 8;
        public const double LeadDropHoldSec = 1.0;
        public const double DriftWindowSec = 60.0;

        private const int DriftCapacity = 61;
        private const double DriftSampleIntervalSec = 1.0;

        private bool _hasOffset;
        private double _serverOffset;
        private float _rttSec;
        private int _leadTicks = LeadMin;
        private bool _pendingLower;
        private double _pendingSince;

        private readonly double[] _sampleTime = new double[DriftCapacity];
        private readonly double[] _sampleOffset = new double[DriftCapacity];
        private int _sampleHead;
        private int _sampleCount;

        public NetClock()
        {
            Reset();
        }

        /// <summary>清全部状态（重连/换局时调用）。</summary>
        public void Reset()
        {
            _hasOffset = false;
            _serverOffset = 0.0;
            _rttSec = 0f;
            _leadTicks = LeadMin;
            _pendingLower = false;
            _pendingSince = 0.0;
            _sampleHead = 0;
            _sampleCount = 0;
        }

        /// <summary>是否已完成首帧时钟同步。</summary>
        public bool Synced => _hasOffset;

        /// <summary>本地时钟相对服务器时钟的偏移（秒）：serverTime = localNow - OffsetSec。</summary>
        public double OffsetSec => _serverOffset;

        /// <summary>当前 RTT 估计（秒，取最近一次传入并 clamp ≥0）。</summary>
        public float RttSec => _rttSec;

        /// <summary>当前输入提前量（tick，2..8）。</summary>
        public int LeadTicks => _leadTicks;

        /// <summary>按本地时刻估算的服务器时间（秒）。</summary>
        public double EstimatedServerTime(double now) => now - _serverOffset;

        /// <summary>按本地时刻估算的服务器当前 tick（floor，下限 0）。</summary>
        public uint EstimatedServerTick(double now)
        {
            double t = EstimatedServerTime(now) / TickDt;
            if (t <= 0.0) return 0;
            return (uint)Math.Floor(t);
        }

        /// <summary>预测目标 tick = 估算服务器 tick + lead。</summary>
        public uint TargetPredTick(double now) => EstimatedServerTick(now) + (uint)_leadTicks;

        /// <summary>时钟漂移（ticks/min），基于最近约 60s 采样环的 offset 线性变化估算。</summary>
        public float DriftTicksPerMin
        {
            get
            {
                if (_sampleCount < 2) return 0f;
                int newestIdx = (_sampleHead + _sampleCount - 1) % DriftCapacity;
                double dt = _sampleTime[newestIdx] - _sampleTime[_sampleHead];
                if (dt <= 0.0) return 0f;
                double ticks = (_sampleOffset[newestIdx] - _sampleOffset[_sampleHead]) / TickDt * 60.0 / dt;
                return (float)ticks;
            }
        }

        /// <summary>
        /// 喂入一帧服务端快照：tick=快照 tick，localNow=本地到达时刻（秒），rttSec=UdpRt.RttSec。
        /// </summary>
        public void OnSnapshot(uint tick, double localNow, float rttSec)
        {
            double sample = localNow - 0.5 * rttSec - tick * TickDt;
            bool offsetUpdated = false;
            if (!_hasOffset)
            {
                // 首样本直接吸收，不受 ±1s 限制
                _serverOffset = sample;
                _hasOffset = true;
                offsetUpdated = true;
            }
            else if (Math.Abs(sample - _serverOffset) <= OffsetMaxJumpSec)
            {
                _serverOffset += OffsetEmaAlpha * (sample - _serverOffset);
                offsetUpdated = true;
            }
            // else：大跳（>1s）不吸收，offset 保持不变

            _rttSec = rttSec > 0f ? rttSec : 0f;
            UpdateLeadTarget(localNow);

            if (offsetUpdated)
                AppendDriftSample(localNow);
        }

        private void UpdateLeadTarget(double localNow)
        {
            // 加 1e-6 抵消 float RTT 的表示误差（如 0.2f → 3.0000000447 帧），
            // 恰好落在整数帧边界（半 RTT 为整 tick）时仍按更高一档计 lead，保证余量 ≥ 1 tick。
            // 余量 = target - 半 RTT 帧数 ∈ (0, 2]（floor 后加 2）：低 RTT（如 22/43ms）取最低 2。
            double halfRttTicks = 0.5 * _rttSec / TickDt;
            int target = (int)Math.Floor(halfRttTicks + 1e-6) + 2;
            if (target < LeadMin) target = LeadMin;
            else if (target > LeadMax) target = LeadMax;

            if (target > _leadTicks)
            {
                // 升立即生效
                _leadTicks = target;
                _pendingLower = false;
            }
            else if (target < _leadTicks)
            {
                // 降防抖：连续低于当前 lead 满 1s 才降，到时生效的是当前 target
                if (!_pendingLower)
                {
                    _pendingLower = true;
                    _pendingSince = localNow;
                }
                else if (localNow - _pendingSince >= LeadDropHoldSec)
                {
                    _leadTicks = target;
                    _pendingLower = false;
                }
            }
            else
            {
                _pendingLower = false;
            }
        }

        private void AppendDriftSample(double localNow)
        {
            if (_sampleCount == 0)
            {
                _sampleTime[0] = localNow;
                _sampleOffset[0] = _serverOffset;
                _sampleHead = 0;
                _sampleCount = 1;
                return;
            }

            int newestIdx = (_sampleHead + _sampleCount - 1) % DriftCapacity;
            double newestTime = _sampleTime[newestIdx];
            if (localNow - newestTime >= DriftSampleIntervalSec)
            {
                if (_sampleCount == DriftCapacity)
                {
                    _sampleHead = (_sampleHead + 1) % DriftCapacity;
                    _sampleCount--;
                }
                int insertIdx = (_sampleHead + _sampleCount) % DriftCapacity;
                _sampleTime[insertIdx] = localNow;
                _sampleOffset[insertIdx] = _serverOffset;
                _sampleCount++;
                newestTime = localNow;
            }

            // 只保留最近 60s 窗口（time >= newestTime - 60）
            while (_sampleCount > 1 && _sampleTime[_sampleHead] < newestTime - DriftWindowSec)
            {
                _sampleHead = (_sampleHead + 1) % DriftCapacity;
                _sampleCount--;
            }
        }
    }
}
