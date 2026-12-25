using System;
using TickKart.Game;
using TickKart.Net;

namespace TickKart.Sim
{
    /// <summary>Predictor 公开模式：Off 停用 / Predict 本地预测 / Follow 受击跟服。</summary>
    public enum PredictorMode
    {
        Off = 0,
        Predict = 1,
        Follow = 2,
    }

    /// <summary>
    /// S4 本地预测器（spec §5）：状态/输入 64 槽环、快照回滚重放、误差平滑校正与受击 Follow。
    /// 构造时一次性分配全部缓冲，运行期热路径零分配；纯 C# 类，模拟只经 SimNative.SimStep。
    /// 注意：C# 不允许嵌套枚举与同名属性共存（CS0102），故模式枚举为同命名空间顶层 PredictorMode，
    /// 属性仍为 Mode。
    /// </summary>
    public sealed class Predictor
    {
        public struct PackedInput
        {
            public sbyte Steer;
            public byte Throttle;
            public byte Brake;
            public byte Buttons;
        }

        public enum SnapshotResult
        {
            Ignored = 0,
            None = 1,
            SmallCorrection = 2,
            HardCorrection = 3,
            EnterFollow = 4,
            ExitFollow = 5,
            Finished = 6,
            Resync = 7,
        }

        public const int Capacity = 64;
        public const float SmoothThreshold = 0.5f;
        public const float CorrectionEpsilon = 0.001f;
        public const float SmoothTau = 0.08f;
        public const float HitSmoothTau = 0.15f;

        private const int StateSize = 72;
        private const int InputSize = 13;

        // KartState 72B（pack 1）字段偏移，见 simcore/include/simcore/sim.h。
        private const int OffId = 0;
        private const int OffX = 1;
        private const int OffY = 5;
        private const int OffZ = 9;
        private const int OffYaw = 13;
        private const int OffSpeed = 17;
        private const int OffLastInputTick = 21;
        private const int OffS = 25;
        private const int OffDriftT = 29;
        private const int OffBoostT = 33;
        private const int OffWallCd = 37;
        private const int OffLaps = 41;
        private const int OffNextCp = 42;
        private const int OffRank = 43;
        private const int OffDriftState = 44;
        private const int OffFlags = 45;
        private const int OffSeg = 46;
        private const int OffDriftCharge = 48;
        private const int OffSlip = 50;
        private const int OffDriftDir = 54;
        private const int OffItem = 55;
        private const int OffSpinT = 56;
        private const int OffSpinRate = 60;
        private const int OffSlowT = 64;
        private const int OffSlowFactor = 68;

        // Tuning 27×f32：DRIFT_CHARGE_TIME 字段序号 9 → 偏移 36；BOOST_TIME 序号 15 → 偏移 60。
        private const int TuningChargeTimeOff = 9 * 4;
        private const int TuningBoostTimeOff = 15 * 4;

        private const byte FlagHidden = 0x08;
        private const byte FlagHitMask = 0x70;

        private readonly byte[] _state = new byte[StateSize];
        private readonly byte[] _stateRing = new byte[Capacity * StateSize];
        private readonly byte[] _localR = new byte[StateSize];
        private readonly uint[] _stateTick = new uint[Capacity];
        private readonly bool[] _stateValid = new bool[Capacity];
        private readonly byte[] _inputRing = new byte[Capacity * 4];
        private readonly uint[] _inputTick = new uint[Capacity];
        private readonly bool[] _inputValid = new bool[Capacity];
        private readonly byte[] _scratchInput = new byte[InputSize];

        private byte[] _trackBlob;
        private byte[] _tuningBlob;
        private TrackData.TrackSpawn _spawn;
        private float _trackLength;
        private bool _pendingTuningResync;
        private bool _hasLocalState;

        // ---------- 公开状态 ----------
        public PredictorMode Mode { get; private set; }
        public bool Synced { get; private set; }
        public uint CurTick { get; private set; }
        public int Slot { get; private set; }

        // ---------- 公开输出（每次 Advance/AdvanceIdle/Resync/OnSnapshotSelf 后刷新） ----------
        public float X { get; private set; }
        public float Y { get; private set; }
        public float Z { get; private set; }
        public float Yaw { get; private set; }
        public float Speed { get; private set; }
        public byte DriftState { get; private set; }
        public byte Flags { get; private set; }
        public byte DriftCharge { get; private set; }
        public float ChargeRatio { get; private set; }
        public float VisOffX { get; private set; }
        public float VisOffZ { get; private set; }
        public float FollowOffX { get; private set; }
        public float FollowOffZ { get; private set; }

        // ---------- 统计（构造初始为 0；Init 不清零，跨局保留） ----------
        public long ReplayCount { get; private set; }
        public long ReplayFramesTotal { get; private set; }
        public int LastReplayFrames { get; private set; }
        public long SmallCorrections { get; private set; }
        public long HardCorrections { get; private set; }
        public float LastCorrectionMeters { get; private set; }
        public float MaxCorrectionMeters { get; private set; }
        public long SimErrors { get; private set; }

        // ---------- Init / Resync / 配置 ----------

        /// <summary>新局初始化：保存赛道/tuning/出生点，模式置 Off、清空状态环与输入环（累计统计保留）。</summary>
        public void Init(byte[] trackBlob, byte[] tuningBlob, TrackData.TrackSpawn spawn, float trackLength, int slot)
        {
            _trackBlob = trackBlob;
            _tuningBlob = tuningBlob;
            _spawn = spawn;
            _trackLength = trackLength;
            Slot = slot;

            Mode = PredictorMode.Off;
            Synced = false;
            CurTick = 0;

            Array.Clear(_state, 0, StateSize);
            Array.Clear(_stateValid, 0, Capacity);
            Array.Clear(_inputValid, 0, Capacity);
            _pendingTuningResync = false;
            _hasLocalState = false;

            VisOffX = 0f;
            VisOffZ = 0f;
            FollowOffX = 0f;
            FollowOffZ = 0f;
            RefreshOutputs();
        }

        /// <summary>用快照重建基线：清状态环（保留输入环供 Follow 退出重放）、清偏移、按 flags 设模式。</summary>
        public void Resync(Protocol.KartState snap, uint snapTick)
        {
            float s;
            byte nextCp;
            if (_hasLocalState)
            {
                s = GetF32(_state, OffS);
                nextCp = _state[OffNextCp];
            }
            else
            {
                s = _trackLength > 0f ? _spawn.S / _trackLength : 0f;
                nextCp = 1;
            }

            // make_karts 同款默认模板
            Array.Clear(_state, 0, StateSize);
            _state[OffId] = unchecked((byte)Slot);
            PutF32(_state, OffX, _spawn.X);
            PutF32(_state, OffY, 0f);
            PutF32(_state, OffZ, _spawn.Z);
            PutF32(_state, OffYaw, _spawn.Yaw);
            PutF32(_state, OffSpeed, 0f);
            PutU32(_state, OffLastInputTick, 0u);
            PutF32(_state, OffS, s);
            PutF32(_state, OffDriftT, 0f);
            PutF32(_state, OffBoostT, 0f);
            PutF32(_state, OffWallCd, 0f);
            _state[OffLaps] = 0;
            _state[OffNextCp] = nextCp;
            _state[OffRank] = unchecked((byte)(Slot + 1));
            _state[OffDriftState] = 0;
            _state[OffFlags] = 0;
            PutU16(_state, OffSeg, 0xFFFF);
            PutU16(_state, OffDriftCharge, 0);
            PutF32(_state, OffSlip, 0f);
            _state[OffDriftDir] = 0;
            _state[OffItem] = 0;
            PutF32(_state, OffSpinT, 0f);
            PutF32(_state, OffSpinRate, 0f);
            PutF32(_state, OffSlowT, 0f);
            PutF32(_state, OffSlowFactor, 1f);

            // 覆盖表「基线重建」分支
            ApplySnapshotOverlay(_state, snap, false, false);

            Array.Clear(_stateValid, 0, Capacity);
            StoreStateToRing(snapTick);
            CurTick = snapTick;
            _pendingTuningResync = false;
            VisOffX = 0f;
            VisOffZ = 0f;
            FollowOffX = 0f;
            FollowOffZ = 0f;
            _hasLocalState = true;
            Synced = true;
            if ((snap.Flags & FlagHidden) != 0)
            {
                Mode = PredictorMode.Off;
            }
            else if ((snap.Flags & FlagHitMask) != 0)
            {
                Mode = PredictorMode.Follow;
            }
            else
            {
                Mode = PredictorMode.Predict;
            }
            RefreshOutputs();
        }

        /// <summary>热更新 tuning 引用；下一次快照首步先 Resync 再返回 Resync。</summary>
        public void SetTuning(byte[] tuningBlob)
        {
            _tuningBlob = tuningBlob;
            _pendingTuningResync = true;
        }

        /// <summary>停用预测（观战/断线/完赛）。</summary>
        public void MarkOff()
        {
            Mode = PredictorMode.Off;
        }

        // ---------- 推进 ----------

        /// <summary>Predict 模式推进一帧：记录输入、SimStep、写状态环并刷新输出。</summary>
        public bool Advance(PackedInput q)
        {
            if (Mode != PredictorMode.Predict) return false;

            uint t = unchecked(CurTick + 1);
            RecordInput(t, q);
            FillScratchInput(q.Steer, q.Throttle, q.Brake, q.Buttons);
            PutU32(_state, OffLastInputTick, t);
            try
            {
                SimNative.SimStep(_state, _scratchInput, 1, _trackBlob, _tuningBlob);
            }
            catch (Exception)
            {
                SimErrors++;
                Mode = PredictorMode.Off;
                RefreshOutputs();
                return false;
            }
            StoreStateToRing(t);
            CurTick = t;
            RefreshOutputs();
            return true;
        }

        /// <summary>Follow 模式推进一帧：只记录输入环并推进 CurTick，不模拟、不改状态。</summary>
        public bool AdvanceIdle(PackedInput q)
        {
            if (Mode != PredictorMode.Follow) return false;

            uint t = unchecked(CurTick + 1);
            RecordInput(t, q);
            CurTick = t;
            RefreshOutputs();
            return true;
        }

        // ---------- 快照对账 ----------

        /// <summary>本机快照对账（spec §5.5 判定顺序）。</summary>
        public SnapshotResult OnSnapshotSelf(Protocol.KartState snap, uint snapTick)
        {
            if (Mode == PredictorMode.Off) return SnapshotResult.Ignored;

            // 1) tuning 热更新后强制重建基线
            if (_pendingTuningResync)
            {
                Resync(snap, snapTick);
                return SnapshotResult.Resync;
            }

            // 2) 完赛隐藏位
            if ((snap.Flags & FlagHidden) != 0)
            {
                Mode = PredictorMode.Off;
                return SnapshotResult.Finished;
            }

            // 3) 受击位（spin/slow/stun）
            if ((snap.Flags & FlagHitMask) != 0)
            {
                if (Mode == PredictorMode.Follow) return SnapshotResult.None;
                Mode = PredictorMode.Follow;
                VisOffX = 0f;
                VisOffZ = 0f;
                FollowOffX = 0f;
                FollowOffZ = 0f;
                return SnapshotResult.EnterFollow;
            }

            // 4a) Follow 恢复：重建基线后从输入环重放
            if (Mode == PredictorMode.Follow)
            {
                return ExitFollow(snap, snapTick);
            }

            // 4b) Predict 对账
            if (snapTick > CurTick) return DoResync(snap, snapTick);
            uint diff = CurTick - snapTick;
            if (diff >= Capacity) return DoResync(snap, snapTick);
            int sidx = (int)(snapTick % Capacity);
            if (!_stateValid[sidx] || _stateTick[sidx] != snapTick) return DoResync(snap, snapTick);
            if (snap.LastInputTick != snapTick) return DoResync(snap, snapTick);

            float oldX = GetF32(_state, OffX);
            float oldZ = GetF32(_state, OffZ);

            // 回滚点本地状态副本 + 快照可观测字段覆盖
            Buffer.BlockCopy(_stateRing, sidx * StateSize, _localR, 0, StateSize);
            bool sameDrift = _localR[OffDriftState] == snap.DriftState;
            ApplySnapshotOverlay(_localR, snap, true, sameDrift);

            // 重放前校验：区间内每个 tick 的输入都必须在输入环中
            for (uint i = 0; i < diff; i++)
            {
                uint t = snapTick + i + 1;
                int idx = (int)(t % Capacity);
                if (!_inputValid[idx] || _inputTick[idx] != t)
                {
                    return DoResync(snap, snapTick);
                }
            }

            Buffer.BlockCopy(_localR, 0, _state, 0, StateSize);
            Buffer.BlockCopy(_localR, 0, _stateRing, sidx * StateSize, StateSize);
            _stateTick[sidx] = snapTick;
            _stateValid[sidx] = true;

            for (uint i = 0; i < diff; i++)
            {
                uint t = snapTick + i + 1;
                if (!ReplayOne(t))
                {
                    return SnapshotResult.Resync;
                }
            }

            float newX = GetF32(_state, OffX);
            float newZ = GetF32(_state, OffZ);
            float ex = newX - oldX;
            float ez = newZ - oldZ;
            float absE = (float)Math.Sqrt((double)ex * ex + (double)ez * ez);

            LastReplayFrames = (int)diff;
            ReplayCount++;
            ReplayFramesTotal += diff;
            LastCorrectionMeters = absE;
            if (absE > MaxCorrectionMeters) MaxCorrectionMeters = absE;

            SnapshotResult result;
            if (absE < CorrectionEpsilon)
            {
                result = SnapshotResult.None;
            }
            else if (absE < SmoothThreshold)
            {
                VisOffX -= ex;
                VisOffZ -= ez;
                SmallCorrections++;
                result = SnapshotResult.SmallCorrection;
            }
            else
            {
                VisOffX = 0f;
                VisOffZ = 0f;
                HardCorrections++;
                result = SnapshotResult.HardCorrection;
            }
            RefreshOutputs();
            return result;
        }

        // ---------- 视觉偏移与 Follow 交接 ----------

        /// <summary>每渲染帧衰减交接/校正偏移；向量幅度 &lt; 0.01m 归零。</summary>
        public void TickVisualOffset(float dt)
        {
            if (!(dt > 0f)) return;

            float kVis = (float)Math.Exp(-dt / SmoothTau);
            VisOffX *= kVis;
            VisOffZ *= kVis;
            if (Math.Sqrt((double)VisOffX * VisOffX + (double)VisOffZ * VisOffZ) < 0.01)
            {
                VisOffX = 0f;
                VisOffZ = 0f;
            }

            float kHit = (float)Math.Exp(-dt / HitSmoothTau);
            FollowOffX *= kHit;
            FollowOffZ *= kHit;
            if (Math.Sqrt((double)FollowOffX * FollowOffX + (double)FollowOffZ * FollowOffZ) < 0.01)
            {
                FollowOffX = 0f;
                FollowOffZ = 0f;
            }
        }

        /// <summary>进入 Follow 一次性交接：|old-new| &lt; 0.5m 取作 FollowOff，否则 0；清 VisOff。</summary>
        public void OnEnterFollowHandoff(float oldDisplayX, float oldDisplayZ, float newDisplayX, float newDisplayZ)
        {
            float ox = oldDisplayX - newDisplayX;
            float oz = oldDisplayZ - newDisplayZ;
            float len = (float)Math.Sqrt((double)ox * ox + (double)oz * oz);
            if (len < 0.5f)
            {
                FollowOffX = ox;
                FollowOffZ = oz;
            }
            else
            {
                FollowOffX = 0f;
                FollowOffZ = 0f;
            }
            VisOffX = 0f;
            VisOffZ = 0f;
        }

        /// <summary>退出 Follow 一次性交接：|oldDisplay - 当前预测位置| &lt; 0.5m 取作 VisOff，否则 0；清 FollowOff。</summary>
        public void OnExitFollowHandoff(float oldDisplayX, float oldDisplayZ)
        {
            float ox = oldDisplayX - X;
            float oz = oldDisplayZ - Z;
            float len = (float)Math.Sqrt((double)ox * ox + (double)oz * oz);
            if (len < 0.5f)
            {
                VisOffX = ox;
                VisOffZ = oz;
            }
            else
            {
                VisOffX = 0f;
                VisOffZ = 0f;
            }
            FollowOffX = 0f;
            FollowOffZ = 0f;
        }

        // ---------- 显示插值（渲染帧间平滑，不改模拟状态） ----------

        /// <summary>
        /// 两个 yaw 间的最短角差（弧度，结果落在 (-π, π]）。
        /// </summary>
        public static float YawDelta(float fromYaw, float toYaw)
        {
            double d = (double)toYaw - fromYaw;
            d -= Math.Round(d / (2.0 * Math.PI)) * (2.0 * Math.PI);
            return (float)d;
        }

        /// <summary>
        /// Predict 模式显示采样：按任意连续显示 tick（可落在 CurTick 之前若干 tick，供 lead 阶跃时
        /// 偏置平滑过渡）在状态环相邻两个 tick 状态之间插值 X/Z/Yaw，消除 30Hz 离散步进与 lead 翻转抖动。
        /// displayTick ≥ CurTick、NaN、负值或超出状态环覆盖范围时退化为当前输出；两帧有效线性插值
        /// （yaw 用最短角差），仅一帧有效取该帧，都无效退化为当前输出；零分配、只读。
        /// </summary>
        public void SampleDisplayAt(double displayTick, out float x, out float z, out float yaw)
        {
            x = X;
            z = Z;
            yaw = Yaw;
            if (double.IsNaN(displayTick) || displayTick < 0.0 || displayTick >= CurTick) return;
            long minTick = (long)CurTick - (Capacity - 1);
            if (minTick < 0) minTick = 0;
            double floorD = Math.Floor(displayTick);
            if (floorD < minTick) return;
            uint t0 = (uint)(long)floorD;
            uint t1 = t0 + 1;
            float frac = (float)(displayTick - floorD);
            bool v0 = TryReadRingPose(t0, out float x0, out float z0, out float yaw0);
            bool v1 = TryReadRingPose(t1, out float x1, out float z1, out float yaw1);
            if (v0 && v1)
            {
                x = x0 + (x1 - x0) * frac;
                z = z0 + (z1 - z0) * frac;
                yaw = yaw0 + YawDelta(yaw0, yaw1) * frac;
            }
            else if (v0)
            {
                x = x0;
                z = z0;
                yaw = yaw0;
            }
            else if (v1)
            {
                x = x1;
                z = z1;
                yaw = yaw1;
            }
        }

        /// <summary>
        /// Predict 模式显示采样：按连续 tick 相位 alpha∈[0,1]（= 估算连续预测 tick − CurTick）在上一 tick 状态
        /// （状态环 CurTick-1）与当前 tick 状态（X/Z/Yaw）之间插值，等价于 SampleDisplayAt(CurTick - 1 + alpha)。
        /// alpha=0 取上一 tick、∈(0,1) 线性插值、≥1 取当前 tick（clamp）；alpha&lt;0（预测器领先估算时刻）或 NaN、
        /// 上一 tick 状态无效（刚 Resync/Follow 退出无重放）时退化为当前输出；零分配、只读。
        /// </summary>
        public void SampleDisplay(float alpha, out float x, out float z, out float yaw)
        {
            if (float.IsNaN(alpha) || alpha < 0f)
            {
                x = X;
                z = Z;
                yaw = Yaw;
                return;
            }
            if (alpha > 1f) alpha = 1f;
            SampleDisplayAt((double)unchecked(CurTick - 1) + alpha, out x, out z, out yaw);
        }

        private bool TryReadRingPose(uint tick, out float x, out float z, out float yaw)
        {
            x = 0f;
            z = 0f;
            yaw = 0f;
            int idx = (int)(tick % Capacity);
            if (!_stateValid[idx] || _stateTick[idx] != tick) return false;
            int off = idx * StateSize;
            x = GetF32(_stateRing, off + OffX);
            z = GetF32(_stateRing, off + OffZ);
            yaw = GetF32(_stateRing, off + OffYaw);
            return true;
        }

        // ---------- 内部实现 ----------

        private SnapshotResult DoResync(Protocol.KartState snap, uint snapTick)
        {
            Resync(snap, snapTick);
            return SnapshotResult.Resync;
        }

        /// <summary>Follow 受击结束：Resync 重建基线（Mode→Predict）后从输入环重放 snapTick+1..oldCurTick。</summary>
        private SnapshotResult ExitFollow(Protocol.KartState snap, uint snapTick)
        {
            uint oldCurTick = CurTick;
            Resync(snap, snapTick);

            uint t = snapTick;
            int steps = 0;
            while ((long)t < (long)oldCurTick && steps < Capacity)
            {
                uint next = unchecked(t + 1);
                int idx = (int)(next % Capacity);
                if (!_inputValid[idx] || _inputTick[idx] != next) break;
                if (!ReplayOne(next)) return SnapshotResult.Resync;
                t = next;
                CurTick = t;
                steps++;
            }
            RefreshOutputs();
            return SnapshotResult.ExitFollow;
        }

        /// <summary>从输入环取 tick 的量化输入推进一帧并覆盖状态环；不修改 CurTick。</summary>
        private bool ReplayOne(uint tick)
        {
            int idx = (int)(tick % Capacity);
            int ioff = idx * 4;
            FillScratchInput(unchecked((sbyte)_inputRing[ioff]), _inputRing[ioff + 1],
                _inputRing[ioff + 2], _inputRing[ioff + 3]);
            PutU32(_state, OffLastInputTick, tick);
            try
            {
                SimNative.SimStep(_state, _scratchInput, 1, _trackBlob, _tuningBlob);
            }
            catch (Exception)
            {
                SimErrors++;
                Mode = PredictorMode.Off;
                RefreshOutputs();
                return false;
            }
            StoreStateToRing(tick);
            return true;
        }

        /// <summary>快照可观测字段覆盖表（基线重建 rollback=false 与回滚 rollback=true 共用）。</summary>
        private void ApplySnapshotOverlay(byte[] dst, Protocol.KartState snap, bool rollback, bool sameDriftState)
        {
            bool keepLocal = rollback && sameDriftState;
            float ct = ChargeTimeSafe();
            float frac = snap.DriftCharge / 255f;
            if (!(frac > 0f)) frac = 0f;
            else if (frac > 1f) frac = 1f;

            PutF32(dst, OffX, snap.X);
            PutF32(dst, OffY, snap.Y);
            PutF32(dst, OffZ, snap.Z);
            PutF32(dst, OffYaw, snap.Yaw);
            PutF32(dst, OffSpeed, snap.Speed);
            PutU32(dst, OffLastInputTick, snap.LastInputTick);
            dst[OffLaps] = snap.LapsDone;
            dst[OffRank] = snap.Rank;
            dst[OffItem] = snap.Item;
            dst[OffDriftState] = snap.DriftState;
            dst[OffFlags] = (byte)(snap.Flags & FlagHidden);

            switch (snap.DriftState)
            {
                case 0:
                    PutU16(dst, OffDriftCharge, RoundChargeFrac(frac));
                    PutF32(dst, OffDriftT, 0f);
                    if (!keepLocal) ClearTransient(dst);
                    break;
                case 1:
                    if (keepLocal)
                    {
                        float localT = GetF32(dst, OffDriftT);
                        float stored = frac - localT / ct;
                        if (!(stored > 0f)) stored = 0f;
                        else if (stored > 1f) stored = 1f;
                        PutU16(dst, OffDriftCharge, RoundChargeFrac(stored));
                    }
                    else
                    {
                        PutU16(dst, OffDriftCharge, 0);
                        PutF32(dst, OffDriftT, frac * ct);
                        ClearTransient(dst);
                    }
                    break;
                case 2:
                    PutU16(dst, OffDriftCharge, 0);
                    PutF32(dst, OffDriftT, 0f);
                    if (!keepLocal)
                    {
                        ClearTransient(dst);
                        PutF32(dst, OffBoostT, BoostTimeFromTuning());
                    }
                    break;
                default:
                    PutU16(dst, OffDriftCharge, 0);
                    PutF32(dst, OffDriftT, 0f);
                    if (!keepLocal) ClearTransient(dst);
                    break;
            }

            PutF32(dst, OffSpinT, 0f);
            PutF32(dst, OffSpinRate, 0f);
            PutF32(dst, OffSlowT, 0f);
            PutF32(dst, OffSlowFactor, 1f);
        }

        private static void ClearTransient(byte[] dst)
        {
            PutF32(dst, OffBoostT, 0f);
            PutF32(dst, OffWallCd, 0f);
            PutF32(dst, OffSlip, 0f);
            dst[OffDriftDir] = 0;
        }

        private void RecordInput(uint tick, PackedInput q)
        {
            int idx = (int)(tick % Capacity);
            int off = idx * 4;
            _inputRing[off] = unchecked((byte)q.Steer);
            _inputRing[off + 1] = q.Throttle;
            _inputRing[off + 2] = q.Brake;
            _inputRing[off + 3] = q.Buttons;
            _inputTick[idx] = tick;
            _inputValid[idx] = true;
        }

        /// <summary>PackedInput → 13B KartInput（&lt;fffB&gt;），与服务端 on_inputs 量化一致。</summary>
        private void FillScratchInput(sbyte steer, byte throttle, byte brake, byte buttons)
        {
            float sf = steer / 127f;
            if (sf < -1f) sf = -1f;
            else if (sf > 1f) sf = 1f;
            PutF32(_scratchInput, 0, sf);
            PutF32(_scratchInput, 4, throttle / 255f);
            PutF32(_scratchInput, 8, brake / 255f);
            _scratchInput[12] = buttons;
        }

        private void StoreStateToRing(uint tick)
        {
            int idx = (int)(tick % Capacity);
            Buffer.BlockCopy(_state, 0, _stateRing, idx * StateSize, StateSize);
            _stateTick[idx] = tick;
            _stateValid[idx] = true;
        }

        private void RefreshOutputs()
        {
            X = GetF32(_state, OffX);
            Y = GetF32(_state, OffY);
            Z = GetF32(_state, OffZ);
            Yaw = GetF32(_state, OffYaw);
            Speed = GetF32(_state, OffSpeed);

            byte ds = _state[OffDriftState];
            DriftState = ds;
            Flags = _state[OffFlags];

            float ratio;
            if (ds == 2)
            {
                ratio = 0f;
            }
            else
            {
                ratio = GetU16(_state, OffDriftCharge) / 65535f;
                if (ds == 1) ratio += GetF32(_state, OffDriftT) / ChargeTimeSafe();
                if (!(ratio > 0f)) ratio = 0f;
                else if (ratio > 1f) ratio = 1f;
            }
            ChargeRatio = ratio;

            int dc = (int)Math.Floor(ratio * 255f + 0.5f);
            if (dc < 0) dc = 0;
            else if (dc > 255) dc = 255;
            DriftCharge = (byte)dc;
        }

        private float ChargeTimeSafe()
        {
            byte[] t = _tuningBlob;
            if (t == null || t.Length < TuningChargeTimeOff + 4) return 1f;
            float ct = GetF32(t, TuningChargeTimeOff);
            return ct > 0f ? ct : 1f;
        }

        private float BoostTimeFromTuning()
        {
            byte[] t = _tuningBlob;
            if (t == null || t.Length < TuningBoostTimeOff + 4) return 0f;
            return GetF32(t, TuningBoostTimeOff);
        }

        private static ushort RoundChargeFrac(float frac)
        {
            float v = frac * 65535f + 0.5f;
            if (!(v > 0f)) return 0;
            if (v >= 65535f) return 65535;
            return (ushort)Math.Floor(v);
        }

        // 小端字节读写（零分配）
        private static float GetF32(byte[] buf, int off)
        {
            int bits = buf[off] | (buf[off + 1] << 8) | (buf[off + 2] << 16) | (buf[off + 3] << 24);
            return BitConverter.Int32BitsToSingle(bits);
        }

        private static void PutF32(byte[] buf, int off, float v)
        {
            int bits = BitConverter.SingleToInt32Bits(v);
            buf[off] = (byte)bits;
            buf[off + 1] = (byte)(bits >> 8);
            buf[off + 2] = (byte)(bits >> 16);
            buf[off + 3] = (byte)(bits >> 24);
        }

        private static ushort GetU16(byte[] buf, int off)
        {
            return (ushort)(buf[off] | (buf[off + 1] << 8));
        }

        private static void PutU16(byte[] buf, int off, ushort v)
        {
            buf[off] = (byte)v;
            buf[off + 1] = (byte)(v >> 8);
        }

        private static void PutU32(byte[] buf, int off, uint v)
        {
            buf[off] = (byte)v;
            buf[off + 1] = (byte)(v >> 8);
            buf[off + 2] = (byte)(v >> 16);
            buf[off + 3] = (byte)(v >> 24);
        }
    }
}
