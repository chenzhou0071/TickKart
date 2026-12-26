using System;
using NUnit.Framework;
using TickKart.Game;
using TickKart.Interp;
using TickKart.Net;
using TickKart.Sim;

namespace TickKart.Tests
{
    /// <summary>
    /// S4 Task 6：Predictor（状态/输入 64 槽环、回滚重放、误差平滑、Follow 模式、覆盖表）。
    /// 使用 20m×20m 方形 TKT1 测试赛道（BuiltBlob 生成，周长 80m，路宽 10）与
    /// TuningConfig.DefaultBlob()；SimNative 原生插件在 EditMode 可直接调用。
    /// </summary>
    public class PredictorTests
    {
        private const int StateSize = 72;
        private const int InputSize = 13;
        private const int OffX = 1, OffY = 5, OffZ = 9, OffYaw = 13, OffSpeed = 17, OffLastInput = 21,
            OffS = 25, OffDriftT = 29, OffBoostT = 33, OffWallCd = 37, OffLaps = 41, OffNextCp = 42,
            OffRank = 43, OffDriftState = 44, OffFlags = 45, OffSeg = 46, OffDriftCharge = 48,
            OffSlip = 50, OffDriftDir = 54, OffItem = 55, OffSpinT = 56, OffSpinRate = 60,
            OffSlowT = 64, OffSlowFactor = 68;

        private const float DefaultChargeTime = 1.2f;
        private const float DefaultBoostTime = 1.5f;
        private const int TuningChargeTimeOff = 9 * 4;
        private const int TuningBoostTimeOff = 15 * 4;

        private static byte[] _trackBlob;
        private static byte[] _tuning;
        private static TrackData.TrackSpawn Spawn;

        [OneTimeSetUp]
        public void OneTimeInit()
        {
            _trackBlob = MakeTrackBlob();
            _tuning = TuningConfig.DefaultBlob();
            // 起点放在边 0 中心线 (0,5) 朝 +z，S=5 → 归一化进度 5/80
            Spawn = new TrackData.TrackSpawn { X = 0f, Z = 5f, Yaw = 0f, S = 5f };
        }

        // ---------- 辅助 ----------

        private static byte[] MakeTrackBlob()
        {
            // 20m×20m 方形 (0,0)→(0,20)→(20,20)→(20,0)→(0,0)，周长 80m，160 点，步长 0.5m
            var t = new TrackData
            {
                Id = "test",
                Name = "Test",
                Length = 80f,
                RoadWidth = 10f,
                CheckpointCount = 8,
            };
            for (int k = 0; k < 160; k++)
            {
                float s = k * 0.5f;
                int e = (int)(s / 20f);
                float u = s - e * 20f;
                float x, z;
                switch (e)
                {
                    case 0: x = 0f; z = u; break;
                    case 1: x = u; z = 20f; break;
                    case 2: x = 20f; z = 20f - u; break;
                    default: x = 20f - u; z = 0f; break;
                }
                t.Points.Add(new TrackData.TrackPoint { X = x, Z = z, S = s });
            }
            return t.BuildBlob();
        }

        private static Predictor NewPredictor(int slot = 0, byte[] tuning = null)
        {
            var p = new Predictor();
            p.Init(_trackBlob, tuning ?? _tuning, Spawn, 80f, slot);
            return p;
        }

        private static Predictor.PackedInput In(sbyte steer = 0, byte throttle = 0, byte brake = 0, byte buttons = 0)
        {
            return new Predictor.PackedInput { Steer = steer, Throttle = throttle, Brake = brake, Buttons = buttons };
        }

        private static Protocol.KartState MakeSnap(uint lastInputTick, float x = 0f, float z = 5f, float yaw = 0f,
            float speed = 0f, byte driftState = 0, byte driftCharge = 0, byte flags = 0, byte rank = 1,
            byte laps = 0, byte item = 0, byte id = 0)
        {
            return new Protocol.KartState
            {
                Id = id,
                X = x,
                Y = 0f,
                Z = z,
                Yaw = yaw,
                Speed = speed,
                LastInputTick = lastInputTick,
                LapsDone = laps,
                Rank = rank,
                DriftState = driftState,
                Flags = flags,
                DriftCharge = driftCharge,
                Item = item,
            };
        }

        /// <summary>用预测器当前公开状态构造本机快照（LastInputTick=tick）。</summary>
        private static Protocol.KartState SnapOf(Predictor p, uint tick, float dx = 0f, float dz = 0f,
            byte flags = 0, byte rank = 1, byte laps = 0, byte item = 0,
            int driftState = -1, int driftCharge = -1)
        {
            return new Protocol.KartState
            {
                Id = (byte)p.Slot,
                X = p.X + dx,
                Y = p.Y,
                Z = p.Z + dz,
                Yaw = p.Yaw,
                Speed = p.Speed,
                LastInputTick = tick,
                LapsDone = laps,
                Rank = rank,
                DriftState = driftState < 0 ? p.DriftState : (byte)driftState,
                Flags = flags,
                DriftCharge = driftCharge < 0 ? p.DriftCharge : (byte)driftCharge,
                Item = item,
            };
        }

        private static void WriteF32(byte[] b, int off, float v)
        {
            Buffer.BlockCopy(BitConverter.GetBytes(v), 0, b, off, 4);
        }

        private static float ReadF32(byte[] b, int off)
        {
            return BitConverter.ToSingle(b, off);
        }

        private static void WriteU16(byte[] b, int off, int v)
        {
            b[off] = (byte)v;
            b[off + 1] = (byte)(v >> 8);
        }

        private static int ReadU16(byte[] b, int off)
        {
            return b[off] | (b[off + 1] << 8);
        }

        private static void WriteU32(byte[] b, int off, uint v)
        {
            b[off] = (byte)v;
            b[off + 1] = (byte)(v >> 8);
            b[off + 2] = (byte)(v >> 16);
            b[off + 3] = (byte)(v >> 24);
        }

        // ---------- Init / Resync ----------

        [Test]
        public void InitResetsStateButKeepsLifetimeStats()
        {
            var p = new Predictor();
            Assert.AreEqual(PredictorMode.Off, p.Mode);
            Assert.IsFalse(p.Synced);
            Assert.AreEqual(0u, p.CurTick);
            Assert.AreEqual(0L, p.ReplayCount);
            Assert.AreEqual(0L, p.ReplayFramesTotal);
            Assert.AreEqual(0L, p.SmallCorrections);
            Assert.AreEqual(0L, p.HardCorrections);
            Assert.AreEqual(0f, p.MaxCorrectionMeters);
            Assert.AreEqual(0L, p.SimErrors);

            p.Init(_trackBlob, _tuning, Spawn, 80f, 1);
            Assert.AreEqual(PredictorMode.Off, p.Mode);
            Assert.IsFalse(p.Synced);
            Assert.AreEqual(1, p.Slot);
            Assert.AreEqual(0u, p.CurTick);

            // 制造一次对账统计 + 小误差 VisOff
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 0f), 100);
            Assert.IsTrue(p.Advance(In(throttle: 255)));
            Assert.IsTrue(p.Advance(In(throttle: 255)));
            var snap101 = SnapOf(p, 101, dx: 0.05f);
            Assert.AreEqual(Predictor.SnapshotResult.SmallCorrection, p.OnSnapshotSelf(snap101, 101));
            Assert.AreEqual(1L, p.ReplayCount);
            Assert.AreNotEqual(0f, p.VisOffX);

            // 换参数 Init：状态清空、统计跨局保留
            p.Init(_trackBlob, _tuning, Spawn, 80f, 3);
            Assert.AreEqual(PredictorMode.Off, p.Mode);
            Assert.IsFalse(p.Synced);
            Assert.AreEqual(0u, p.CurTick);
            Assert.AreEqual(3, p.Slot);
            Assert.AreEqual(0f, p.VisOffX);
            Assert.AreEqual(0f, p.VisOffZ);
            Assert.AreEqual(0f, p.FollowOffX);
            Assert.AreEqual(0f, p.FollowOffZ);
            Assert.AreEqual(1L, p.ReplayCount);
            Assert.AreEqual(1L, p.SmallCorrections);
            // Off 状态下快照被忽略、Advance 返回 false
            Assert.AreEqual(Predictor.SnapshotResult.Ignored, p.OnSnapshotSelf(MakeSnap(101), 101));
            Assert.IsFalse(p.Advance(In(throttle: 255)));
        }

        [Test]
        public void ResyncBuildsBaselineAndSetsModeFromFlags()
        {
            var p = NewPredictor(1);
            var snap = MakeSnap(7, 2f, 8f, 0.3f, 4f, flags: 0, rank: 2, laps: 1, item: 2, id: 1);
            p.Resync(snap, 7);

            Assert.IsTrue(p.Synced);
            Assert.AreEqual(PredictorMode.Predict, p.Mode);
            Assert.AreEqual(7u, p.CurTick);
            Assert.AreEqual(1, p.Slot);
            Assert.AreEqual(2f, p.X, 1e-6f);
            Assert.AreEqual(0f, p.Y, 1e-6f);
            Assert.AreEqual(8f, p.Z, 1e-6f);
            Assert.AreEqual(0.3f, p.Yaw, 1e-6f);
            Assert.AreEqual(4f, p.Speed, 1e-6f);
            Assert.AreEqual((byte)0, p.DriftState);
            Assert.AreEqual((byte)0, p.Flags);
            Assert.AreEqual((byte)0, p.DriftCharge);
            Assert.AreEqual(0f, p.ChargeRatio, 1e-6f);
            Assert.AreEqual(0f, p.VisOffX);
            Assert.AreEqual(0f, p.VisOffZ);
            Assert.AreEqual(0f, p.FollowOffX);
            Assert.AreEqual(0f, p.FollowOffZ);

            // flags: bit0/1/2（非受击非完赛）不参与 Mode 判定，输出 Flags 只保 bit3
            p.Resync(MakeSnap(8, flags: 0x07), 8);
            Assert.AreEqual(PredictorMode.Predict, p.Mode);
            Assert.AreEqual((byte)0, p.Flags);

            // 受击位 0x10 / 0x20 / 0x40 → Follow
            foreach (byte hit in new byte[] { 0x10, 0x20, 0x40 })
            {
                var ph = NewPredictor();
                ph.Resync(MakeSnap(100, flags: hit), 100);
                Assert.AreEqual(PredictorMode.Follow, ph.Mode, "flags=0x" + hit.ToString("X2"));
                Assert.IsTrue(ph.Synced);
            }

            // 完赛隐藏位 0x08（即使同时有 0x10）→ Off
            var pf = NewPredictor();
            pf.Resync(MakeSnap(100, flags: 0x18), 100);
            Assert.AreEqual(PredictorMode.Off, pf.Mode);
            Assert.IsTrue(pf.Synced);
        }

        [Test]
        public void ResyncClearsStateRingAndZeroesOffsets()
        {
            var p = NewPredictor();
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 0f), 100);
            Assert.IsTrue(p.Advance(In(throttle: 255)));
            Assert.IsTrue(p.Advance(In(throttle: 255)));
            Assert.IsTrue(p.Advance(In(throttle: 255))); // 101..103

            // 对账同 tick 小误差 → VisOff 非零
            var r = p.OnSnapshotSelf(SnapOf(p, 103, dx: 0.05f), 103);
            Assert.AreEqual(Predictor.SnapshotResult.SmallCorrection, r);
            Assert.AreEqual(-0.05f, p.VisOffX, 1e-3f);
            // 手动制造 FollowOff 非零（同时 VisOff 被清零）
            p.OnEnterFollowHandoff(p.X - 0.2f, p.Z, p.X, p.Z);
            Assert.AreEqual(-0.2f, p.FollowOffX, 1e-3f);
            Assert.AreEqual(0f, p.VisOffX);

            // Resync 到 200 → 偏移归零、状态环只剩 200 槽
            p.Resync(MakeSnap(200, 0f, 5f, 0f, 0f), 200);
            Assert.AreEqual(200u, p.CurTick);
            Assert.AreEqual(0f, p.VisOffX);
            Assert.AreEqual(0f, p.VisOffZ);
            Assert.AreEqual(0f, p.FollowOffX);
            Assert.AreEqual(0f, p.FollowOffZ);

            // 旧状态环槽已清空：snapTick=199（diff=1<64）但槽 199%64 无效 → Resync
            var rr = p.OnSnapshotSelf(MakeSnap(199, 0f, 5f, 0f, 0f), 199);
            Assert.AreEqual(Predictor.SnapshotResult.Resync, rr);
            Assert.AreEqual(199u, p.CurTick);
            Assert.AreEqual(1L, p.ReplayCount); // 对账 103 计数 1 次；Resync 未走对账统计
        }

        // ---------- Advance 量化与确定性 ----------

        [Test]
        public void AdvanceMatchesDirectSimStepAndQuantizesInput()
        {
            var p = NewPredictor();
            p.Resync(MakeSnap(10, 0f, 5f, 0f, 0f), 10);

            // 手工构造与 Resync 模板 + 覆盖表一致的 72B 基线
            var m = new byte[StateSize];
            m[0] = 0;
            WriteF32(m, OffX, 0f);
            WriteF32(m, OffY, 0f);
            WriteF32(m, OffZ, 5f);
            WriteF32(m, OffYaw, 0f);
            WriteF32(m, OffSpeed, 0f);
            WriteU32(m, OffLastInput, 10u);
            WriteF32(m, OffS, 5f / 80f);
            WriteF32(m, OffDriftT, 0f);
            WriteF32(m, OffBoostT, 0f);
            WriteF32(m, OffWallCd, 0f);
            m[OffLaps] = 0;
            m[OffNextCp] = 1;
            m[OffRank] = 1;
            m[OffDriftState] = 0;
            m[OffFlags] = 0;
            WriteU16(m, OffSeg, 0xFFFF);
            WriteU16(m, OffDriftCharge, 0);
            WriteF32(m, OffSlip, 0f);
            m[OffDriftDir] = 0;
            m[OffItem] = 0;
            WriteF32(m, OffSpinT, 0f);
            WriteF32(m, OffSpinRate, 0f);
            WriteF32(m, OffSlowT, 0f);
            WriteF32(m, OffSlowFactor, 1f);

            var inp = new byte[InputSize];
            uint tick = 10;
            for (int i = 0; i < 40; i++)
            {
                sbyte steer = (sbyte)(i % 3 == 0 ? 127 : (i % 3 == 1 ? -128 : (i * 5 % 100) - 50));
                byte thr = (byte)(i < 25 ? 255 : 128);
                byte brk = (byte)(i == 30 ? 255 : 0);
                byte btn = (byte)(i > 10 && i < 20 ? 1 : 0);
                var q = In(steer, thr, brk, btn);
                Assert.IsTrue(p.Advance(q), "advance step " + i);
                tick++;

                float sf = steer / 127f;
                if (sf < -1f) sf = -1f; else if (sf > 1f) sf = 1f;
                WriteF32(inp, 0, sf);
                WriteF32(inp, 4, thr / 255f);
                WriteF32(inp, 8, brk / 255f);
                inp[12] = btn;
                WriteU32(m, OffLastInput, tick);
                SimNative.SimStep(m, inp, 1, _trackBlob, _tuning);

                Assert.AreEqual(ReadF32(m, OffX), p.X, 1e-6f, "x@" + i);
                Assert.AreEqual(ReadF32(m, OffY), p.Y, 1e-6f, "y@" + i);
                Assert.AreEqual(ReadF32(m, OffZ), p.Z, 1e-6f, "z@" + i);
                Assert.AreEqual(ReadF32(m, OffYaw), p.Yaw, 1e-6f, "yaw@" + i);
                Assert.AreEqual(ReadF32(m, OffSpeed), p.Speed, 1e-6f, "speed@" + i);
                Assert.AreEqual(m[OffDriftState], p.DriftState, "drift@" + i);
                Assert.AreEqual(m[OffFlags], p.Flags, "flags@" + i);
                Assert.AreEqual(tick, p.CurTick);

                if (m[OffDriftState] == 2)
                {
                    Assert.AreEqual(0f, p.ChargeRatio, 1e-6f, "boost ratio@" + i);
                    Assert.AreEqual((byte)0, p.DriftCharge, "boost charge@" + i);
                }
                else
                {
                    float ratio = ReadU16(m, OffDriftCharge) / 65535f;
                    if (m[OffDriftState] == 1) ratio += ReadF32(m, OffDriftT) / DefaultChargeTime;
                    if (ratio > 1f) ratio = 1f;
                    Assert.AreEqual(ratio, p.ChargeRatio, 1e-4f, "ratio@" + i);
                    int expectByte = (int)Math.Floor(ratio * 255f + 0.5f);
                    Assert.AreEqual((byte)expectByte, p.DriftCharge, "charge@" + i);
                }
            }

            // 量化边界：Steer=127 → 1.0、Throttle=255 → 1.0 与直接输入 steer=1.0/throttle=1.0 相同
            var p2 = NewPredictor();
            p2.Resync(MakeSnap(10, 0f, 5f, 0f, 0f), 10);
            Assert.IsTrue(p2.Advance(In(127, 255, 0, 0)));

            // 独立对拍量化：手工基线 + steer=1.0 / throttle=1.0
            var m2 = new byte[StateSize];
            m2[0] = 0;
            WriteF32(m2, OffZ, 5f);
            WriteF32(m2, OffS, 5f / 80f);
            m2[OffNextCp] = 1;
            m2[OffRank] = 1;
            WriteU16(m2, OffSeg, 0xFFFF);
            WriteF32(m2, OffSlowFactor, 1f);
            WriteF32(inp, 0, 1f);
            WriteF32(inp, 4, 1f);
            WriteF32(inp, 8, 0f);
            inp[12] = 0;
            WriteU32(m2, OffLastInput, 11u);
            SimNative.SimStep(m2, inp, 1, _trackBlob, _tuning);
            Assert.AreEqual(ReadF32(m2, OffYaw), p2.Yaw, 1e-6f);
            Assert.AreEqual(ReadF32(m2, OffSpeed), p2.Speed, 1e-6f);
            Assert.AreEqual(ReadF32(m2, OffX), p2.X, 1e-6f);
            Assert.AreEqual(ReadF32(m2, OffZ), p2.Z, 1e-6f);

            // AdvanceIdle 在 Predict 模式返回 false 且不推进
            uint cur = p2.CurTick;
            float px = p2.X, pz = p2.Z;
            Assert.IsFalse(p2.AdvanceIdle(In(throttle: 255)));
            Assert.AreEqual(cur, p2.CurTick);
            Assert.AreEqual(px, p2.X);
            Assert.AreEqual(pz, p2.Z);
        }

        [Test]
        public void TwoPredictorsWithSameInputsAreBitIdentical()
        {
            var a = NewPredictor();
            var b = NewPredictor();
            a.Resync(MakeSnap(50, 0f, 5f, 0f, 0f), 50);
            b.Resync(MakeSnap(50, 0f, 5f, 0f, 0f), 50);
            for (int i = 0; i < 30; i++)
            {
                var q = In((sbyte)((i * 7) % 200 - 100), (byte)(i < 20 ? 255 : 0), 0, (byte)(i > 5 && i < 15 ? 1 : 0));
                Assert.IsTrue(a.Advance(q));
                Assert.IsTrue(b.Advance(q));
                Assert.AreEqual(a.X, b.X);
                Assert.AreEqual(a.Y, b.Y);
                Assert.AreEqual(a.Z, b.Z);
                Assert.AreEqual(a.Yaw, b.Yaw);
                Assert.AreEqual(a.Speed, b.Speed);
                Assert.AreEqual(a.DriftState, b.DriftState);
                Assert.AreEqual(a.Flags, b.Flags);
                Assert.AreEqual(a.DriftCharge, b.DriftCharge);
                Assert.AreEqual(a.ChargeRatio, b.ChargeRatio);
            }
        }

        // ---------- 对账：无误差 / 小误差 / 硬校正 ----------

        [Test]
        public void SnapshotNoErrorReturnsNoneAndUpdatesStats()
        {
            var p = NewPredictor();
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 0f), 100);
            Protocol.KartState snap103 = default, snap104 = default;
            for (int i = 0; i < 5; i++)
            {
                Assert.IsTrue(p.Advance(In(throttle: 255)));
                if (p.CurTick == 103) snap103 = SnapOf(p, 103);
                if (p.CurTick == 104) snap104 = SnapOf(p, 104);
            }
            Assert.AreEqual(105u, p.CurTick);
            float xBefore = p.X, zBefore = p.Z;

            var r = p.OnSnapshotSelf(snap103, 103);
            Assert.AreEqual(Predictor.SnapshotResult.None, r);
            Assert.AreEqual(1L, p.ReplayCount);
            Assert.AreEqual(2L, p.ReplayFramesTotal);
            Assert.AreEqual(2, p.LastReplayFrames);
            Assert.Less(p.LastCorrectionMeters, 0.001f);
            Assert.AreEqual(0L, p.SmallCorrections);
            Assert.AreEqual(0L, p.HardCorrections);
            Assert.AreEqual(0f, p.VisOffX);
            Assert.AreEqual(0f, p.VisOffZ);
            Assert.AreEqual(105u, p.CurTick);
            Assert.AreEqual(xBefore, p.X, 1e-6f);
            Assert.AreEqual(zBefore, p.Z, 1e-6f);

            var r2 = p.OnSnapshotSelf(snap104, 104);
            Assert.AreEqual(Predictor.SnapshotResult.None, r2);
            Assert.AreEqual(2L, p.ReplayCount);
            Assert.AreEqual(3L, p.ReplayFramesTotal);
            Assert.AreEqual(1, p.LastReplayFrames);
            Assert.Less(p.LastCorrectionMeters, 0.001f);
        }

        [Test]
        public void SmallErrorSetsVisualOffsetAndDecays()
        {
            var p = NewPredictor();
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 0f), 100);
            Protocol.KartState snap103 = default;
            for (int i = 0; i < 5; i++)
            {
                Assert.IsTrue(p.Advance(In(throttle: 255)));
                if (p.CurTick == 103) snap103 = SnapOf(p, 103, dx: 0.05f);
            }
            float oldX = p.X, oldZ = p.Z;

            var r = p.OnSnapshotSelf(snap103, 103);
            Assert.AreEqual(Predictor.SnapshotResult.SmallCorrection, r);
            Assert.AreEqual(1L, p.SmallCorrections);
            Assert.AreEqual(0L, p.HardCorrections);
            Assert.AreEqual(1L, p.ReplayCount);
            Assert.AreEqual(2, p.LastReplayFrames);
            Assert.AreEqual(0.05f, p.LastCorrectionMeters, 1e-3f);
            Assert.AreEqual(0.05f, p.MaxCorrectionMeters, 1e-3f);
            // VisOff = -e（显示坐标保持不跳）
            Assert.AreEqual(-0.05f, p.VisOffX, 1e-3f);
            Assert.AreEqual(0f, p.VisOffZ, 1e-3f);
            Assert.AreEqual(oldX, p.X + p.VisOffX, 1e-4f);
            Assert.AreEqual(oldZ, p.Z + p.VisOffZ, 1e-4f);

            // dt <= 0 不衰减
            p.TickVisualOffset(0f);
            Assert.AreEqual(-0.05f, p.VisOffX, 1e-3f);
            p.TickVisualOffset(-0.1f);
            Assert.AreEqual(-0.05f, p.VisOffX, 1e-3f);

            // dt = SmoothTau → 衰减 e^-1
            p.TickVisualOffset(Predictor.SmoothTau);
            Assert.AreEqual(-0.05f * (float)Math.Exp(-1.0), p.VisOffX, 1e-4f);
            Assert.AreEqual(0f, p.VisOffZ, 1e-4f);

            // 多次衰减后幅度 < 0.01 归零
            for (int i = 0; i < 60; i++) p.TickVisualOffset(Predictor.SmoothTau);
            Assert.AreEqual(0f, p.VisOffX);
            Assert.AreEqual(0f, p.VisOffZ);
        }

        [Test]
        public void HardErrorAbsorbsVisualOffsetWithinDirectSnapThreshold()
        {
            var p = NewPredictor();
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 0f), 100);
            Protocol.KartState snap103 = default;
            for (int i = 0; i < 5; i++)
            {
                Assert.IsTrue(p.Advance(In(throttle: 255)));
                if (p.CurTick == 103) snap103 = SnapOf(p, 103, dx: 1.5f);
            }
            float oldX = p.X, oldZ = p.Z;

            // 1.5m 硬校正（< DirectSnapThreshold=5m）：误差吸收到 VisOff，显示坐标连续不跳
            var r = p.OnSnapshotSelf(snap103, 103);
            Assert.AreEqual(Predictor.SnapshotResult.HardCorrection, r);
            Assert.AreEqual(1L, p.HardCorrections);
            Assert.AreEqual(0L, p.SmallCorrections);
            Assert.AreEqual(-1.5f, p.VisOffX, 1e-3f);
            Assert.AreEqual(0f, p.VisOffZ, 1e-3f);
            Assert.AreEqual(oldX, p.X + p.VisOffX, 1e-4f);
            Assert.AreEqual(oldZ, p.Z + p.VisOffZ, 1e-4f);
            Assert.AreEqual(1.5f, p.LastCorrectionMeters, 1e-3f);
            Assert.AreEqual(1.5f, p.MaxCorrectionMeters, 1e-3f);
            Assert.GreaterOrEqual(p.MaxCorrectionMeters, p.LastCorrectionMeters);

            // 随后小误差继续叠加到同一 VisOff；MaxCorrectionMeters 保持较大值
            var snap105 = SnapOf(p, 105, dx: 0.05f);
            var r2 = p.OnSnapshotSelf(snap105, 105);
            Assert.AreEqual(Predictor.SnapshotResult.SmallCorrection, r2);
            Assert.AreEqual(1L, p.SmallCorrections);
            Assert.AreEqual(0.05f, p.LastCorrectionMeters, 1e-3f);
            Assert.GreaterOrEqual(p.MaxCorrectionMeters, 1.49f);
            Assert.AreEqual(-1.55f, p.VisOffX, 5e-3f);

            // TickVisualOffset 衰减后 VisOff 归零
            for (int i = 0; i < 60; i++) p.TickVisualOffset(Predictor.SmoothTau);
            Assert.AreEqual(0f, p.VisOffX);
            Assert.AreEqual(0f, p.VisOffZ);

            // 误差 >= DirectSnapThreshold(5m) 直接对齐（VisOff 归零）
            var p2 = NewPredictor();
            p2.Resync(MakeSnap(100, 0f, 5f, 0f, 0f), 100);
            Protocol.KartState snapFar = default;
            for (int i = 0; i < 5; i++)
            {
                Assert.IsTrue(p2.Advance(In(throttle: 255)));
                if (p2.CurTick == 103) snapFar = SnapOf(p2, 103, dz: 6f);
            }
            var rf = p2.OnSnapshotSelf(snapFar, 103);
            Assert.AreEqual(Predictor.SnapshotResult.HardCorrection, rf);
            Assert.AreEqual(1L, p2.HardCorrections);
            Assert.AreEqual(0f, p2.VisOffX);
            Assert.AreEqual(0f, p2.VisOffZ);
            Assert.GreaterOrEqual(p2.LastCorrectionMeters, Predictor.DirectSnapThreshold);
            Assert.AreEqual(p2.LastCorrectionMeters, p2.MaxCorrectionMeters, 1e-3f);
        }

        // ---------- 环回绕与 Resync 条件 ----------

        [Test]
        public void RingWraparoundReplaysCorrectlyAndOldSnapshotsResync()
        {
            var p = NewPredictor();
            p.Resync(MakeSnap(1000, 0f, 5f, 0f, 0f), 1000);
            var q = In(throttle: 255);
            Protocol.KartState snap1060 = default;
            for (int i = 0; i < 60; i++)
            {
                Assert.IsTrue(p.Advance(q));
                if (p.CurTick == 1060) snap1060 = SnapOf(p, 1060);
            }
            Assert.AreEqual(1060u, p.CurTick);
            for (int i = 0; i < 2; i++) Assert.IsTrue(p.Advance(q));
            Assert.AreEqual(1062u, p.CurTick);

            // 60+ 帧后环回绕仍能对账
            var r = p.OnSnapshotSelf(snap1060, 1060);
            Assert.AreEqual(Predictor.SnapshotResult.None, r);
            Assert.AreEqual(1L, p.ReplayCount);
            Assert.AreEqual(2L, p.ReplayFramesTotal);
            Assert.AreEqual(2, p.LastReplayFrames);
            Assert.Less(p.LastCorrectionMeters, 0.001f);
            Assert.AreEqual(1062u, p.CurTick);

            // 继续推进到 1150（总 150 帧，多次覆盖 64 槽）
            for (int i = 0; i < 88; i++) Assert.IsTrue(p.Advance(q));
            Assert.AreEqual(1150u, p.CurTick);

            // diff >= 64 → Resync
            var rOld = p.OnSnapshotSelf(MakeSnap(1086, 0f, 5f, 0f, 0f), 1086);
            Assert.AreEqual(Predictor.SnapshotResult.Resync, rOld);
            Assert.AreEqual(1086u, p.CurTick);
            Assert.AreEqual(1L, p.ReplayCount);

            // snapTick > CurTick → Resync
            var rFuture = p.OnSnapshotSelf(MakeSnap(1200, 0f, 5f, 0f, 0f), 1200);
            Assert.AreEqual(Predictor.SnapshotResult.Resync, rFuture);
            Assert.AreEqual(1200u, p.CurTick);

            // LastInputTick != snapTick → Resync
            Assert.IsTrue(p.Advance(q));
            Assert.IsTrue(p.Advance(q)); // 1201, 1202
            var rMismatch = p.OnSnapshotSelf(MakeSnap(1201, 0f, 5f, 0f, 0f), 1202);
            Assert.AreEqual(Predictor.SnapshotResult.Resync, rMismatch);
            Assert.AreEqual(1202u, p.CurTick);
        }

        // ---------- SetTuning ----------

        [Test]
        public void SetTuningForcesResyncOnNextSnapshotAndAppliesChargeTime()
        {
            var p = NewPredictor();
            // 漂移蓄力中：DriftCharge=64（frac≈0.251）→ 基线 drift_t = frac * charge_time
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 20f, driftState: 1, driftCharge: 64), 100);
            Assert.AreEqual((byte)1, p.DriftState);
            Assert.AreEqual(64f / 255f, p.ChargeRatio, 1e-4f);
            Assert.AreEqual((byte)64, p.DriftCharge);

            // 热更新 tuning：把 DRIFT_CHARGE_TIME（偏移 36）改为 2.4
            byte[] t2 = TuningConfig.DefaultBlob();
            WriteF32(t2, TuningChargeTimeOff, 2.4f);
            p.SetTuning(t2);

            // 下一次同 tick 快照：先 Resync（返回 Resync，计数不加）
            var snap100 = MakeSnap(100, 0f, 5f, 0f, 20f, driftState: 1, driftCharge: 64);
            var r1 = p.OnSnapshotSelf(snap100, 100);
            Assert.AreEqual(Predictor.SnapshotResult.Resync, r1);
            Assert.AreEqual(0L, p.ReplayCount);
            Assert.AreEqual(100u, p.CurTick);
            Assert.AreEqual(PredictorMode.Predict, p.Mode);
            Assert.AreEqual(64f / 255f, p.ChargeRatio, 1e-4f); // 新基线 drift_t = frac * 2.4

            // Advance 1 步（保持漂移）：ratio 增量 = (1/30) / 2.4（若用默认 1.2 增量翻倍）
            Assert.IsTrue(p.Advance(In(127, 255, 0, 1)));
            Assert.AreEqual((byte)1, p.DriftState);
            Assert.AreEqual(64f / 255f + (1f / 30f) / 2.4f, p.ChargeRatio, 1e-4f);

            // 再下一次快照正常对账（pending 已清）；快照取当前 101 状态 → None
            var snap101 = SnapOf(p, 101);
            var r2 = p.OnSnapshotSelf(snap101, 101);
            Assert.AreEqual(Predictor.SnapshotResult.None, r2);
            Assert.AreEqual(1L, p.ReplayCount);
            Assert.AreEqual(0, p.LastReplayFrames);
        }

        [Test]
        public void BoostTimeReadFromTuningOffset60()
        {
            // 把 BOOST_TIME（偏移 60）改为 3.0：Boost 应持续约 90 tick（默认 1.5→45 tick）
            byte[] t3 = TuningConfig.DefaultBlob();
            WriteF32(t3, TuningBoostTimeOff, 3.0f);
            var p = NewPredictor(tuning: t3);
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 20f, driftState: 2, driftCharge: 77), 100);
            Assert.AreEqual((byte)2, p.DriftState);
            Assert.AreEqual(0f, p.ChargeRatio, 1e-6f);
            Assert.AreEqual((byte)0, p.DriftCharge);

            var q = In(throttle: 255);
            Assert.IsTrue(p.Advance(q));
            Assert.AreEqual((byte)2, p.DriftState);
            Assert.AreNotEqual(0, p.Flags & 2); // bit1 Boost

            for (int i = 0; i < 49; i++) Assert.IsTrue(p.Advance(q)); // 总 50 步 < 90
            Assert.AreEqual(50u, p.CurTick - 100u);
            Assert.AreEqual((byte)2, p.DriftState);

            for (int i = 0; i < 50; i++) Assert.IsTrue(p.Advance(q)); // 总 100 步 > 90
            Assert.AreEqual((byte)0, p.DriftState);
        }

        // ---------- 覆盖表分支：drift_state 0 / 1 / 2 ----------

        [Test]
        public void OverlayDriftState0StoresCharge()
        {
            var p = NewPredictor();
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 10f, driftState: 0, driftCharge: 255), 100);
            Assert.AreEqual(1f, p.ChargeRatio, 1e-6f);
            Assert.AreEqual((byte)255, p.DriftCharge);
            Assert.IsTrue(p.Advance(In(throttle: 255)));
            Assert.AreEqual((byte)0, p.DriftState);
            Assert.AreEqual(1f, p.ChargeRatio, 1e-6f);
            Assert.AreEqual((byte)255, p.DriftCharge);

            var p2 = NewPredictor();
            p2.Resync(MakeSnap(100, 0f, 5f, 0f, 10f, driftState: 0, driftCharge: 128), 100);
            Assert.AreEqual(128f / 255f, p2.ChargeRatio, 1e-5f);
            Assert.AreEqual((byte)128, p2.DriftCharge);
        }

        [Test]
        public void OverlayDriftState1BaselineRebuildsCharge()
        {
            var p = NewPredictor();
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 20f, driftState: 1, driftCharge: 128), 100);
            Assert.AreEqual((byte)1, p.DriftState);
            Assert.AreEqual(128f / 255f, p.ChargeRatio, 1e-4f);
            Assert.AreEqual((byte)128, p.DriftCharge);

            // 保持漂移：drift_t 每 tick +1/30 → ratio 增量 = (1/30)/charge_time
            Assert.IsTrue(p.Advance(In(127, 255, 0, 1)));
            Assert.AreEqual((byte)1, p.DriftState);
            Assert.AreEqual(128f / 255f + (1f / 30f) / DefaultChargeTime, p.ChargeRatio, 1e-4f);
        }

        [Test]
        public void OverlayDriftState1RollbackConsistentKeepsLocalDrift()
        {
            var p = NewPredictor();
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 20f), 100);
            var qDrift = In(127, 255, 0, 1);
            Protocol.KartState snap103 = default;
            for (int i = 0; i < 5; i++)
            {
                Assert.IsTrue(p.Advance(qDrift)); // 101 进入漂移，102/103 蓄力
                if (p.CurTick == 103)
                {
                    Assert.AreEqual((byte)1, p.DriftState);
                    snap103 = SnapOf(p, 103, flags: 0, driftState: 1, driftCharge: 14);
                }
            }

            // 回滚点 103 本地 drift_state==1 → 一致分支：保留 drift_t/slip/drift_dir，
            // 重放 104/105 与本地原轨迹完全一致 → e≈0 → None
            var r = p.OnSnapshotSelf(snap103, 103);
            Assert.AreEqual(Predictor.SnapshotResult.None, r);
            Assert.AreEqual(1L, p.ReplayCount);
            Assert.AreEqual(2, p.LastReplayFrames);
            Assert.Less(p.LastCorrectionMeters, 0.001f);
            Assert.AreEqual(105u, p.CurTick);
            Assert.AreEqual((byte)1, p.DriftState);
            // 原轨迹 105 的 drift_t = 4/30（101 进入 0，102 +1/30，103 +1/30，104 +1/30，105 +1/30）
            Assert.AreEqual((4f / 30f) / DefaultChargeTime, p.ChargeRatio, 1e-4f);

            // 可继续 Advance
            Assert.IsTrue(p.Advance(qDrift));
            Assert.AreEqual(106u, p.CurTick);
            Assert.AreEqual((5f / 30f) / DefaultChargeTime, p.ChargeRatio, 1e-4f);
        }

        [Test]
        public void OverlayDriftState1RollbackInconsistentRebuildsFromSnapshot()
        {
            var p = NewPredictor();
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 20f), 100);
            Assert.IsTrue(p.Advance(In(throttle: 255))); // 101：本地回滚点 100 为普通态
            Assert.AreEqual((byte)0, p.DriftState);

            // 快照 snapTick=100 声称 DriftState=1, DriftCharge=128（本地回滚点 drift_state=0 不一致）
            var snap = MakeSnap(100, 0f, 5f, 0f, 20f, driftState: 1, driftCharge: 128);
            var r = p.OnSnapshotSelf(snap, 100);
            // 位置/速度与本地回滚点一致，仅隐藏的漂移字段按快照重建 → 重放轨迹不变，无位移误差
            Assert.AreEqual(Predictor.SnapshotResult.None, r);
            Assert.Less(p.LastCorrectionMeters, 0.001f);
            Assert.AreEqual(0L, p.SmallCorrections);
            Assert.AreEqual(0L, p.HardCorrections);
            Assert.AreEqual(1L, p.ReplayCount);
            Assert.AreEqual(1, p.LastReplayFrames);
            Assert.AreEqual(101u, p.CurTick);
            // 重放 101（未按漂移键）→ 松手结算存槽：drift_state 回 0，存 128/255
            Assert.AreEqual((byte)0, p.DriftState);
            Assert.AreEqual(128f / 255f, p.ChargeRatio, 1e-3f);
            Assert.AreEqual((byte)128, p.DriftCharge);

            // 可继续 Advance
            Assert.IsTrue(p.Advance(In(throttle: 255)));
            Assert.AreEqual(102u, p.CurTick);
            Assert.AreEqual((byte)0, p.DriftState);
        }

        [Test]
        public void OverlayDriftState2BaselineSetsBoostTime()
        {
            var p = NewPredictor();
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 20f, driftState: 2, driftCharge: 123), 100);
            Assert.AreEqual((byte)2, p.DriftState);
            Assert.AreEqual(0f, p.ChargeRatio, 1e-6f);
            Assert.AreEqual((byte)0, p.DriftCharge);

            var q = In(throttle: 255);
            Assert.IsTrue(p.Advance(q));
            Assert.AreEqual((byte)2, p.DriftState); // boost_t = BOOST_TIME(1.5) - dt > 0
            Assert.AreNotEqual(0, p.Flags & 2);

            // 默认 BOOST_TIME=1.5 → 第 45 步退出 Boost
            for (int i = 0; i < 43; i++) Assert.IsTrue(p.Advance(q)); // 累计 44 步
            Assert.AreEqual(144u, p.CurTick);
            Assert.AreEqual((byte)2, p.DriftState);
            Assert.IsTrue(p.Advance(q)); // 第 45 步
            Assert.AreEqual(145u, p.CurTick);
            Assert.AreEqual((byte)0, p.DriftState);
        }

        [Test]
        public void OverlayDriftState2RollbackConsistentKeepsLocalBoostTime()
        {
            var p = NewPredictor();
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 20f, driftState: 2), 100);
            var q = In(throttle: 255);
            Protocol.KartState snap105 = default;
            for (int i = 0; i < 10; i++)
            {
                Assert.IsTrue(p.Advance(q)); // 101..110
                if (p.CurTick == 105)
                {
                    Assert.AreEqual((byte)2, p.DriftState);
                    snap105 = SnapOf(p, 105, flags: 0, driftState: 2, driftCharge: 0);
                }
            }
            Assert.AreEqual(110u, p.CurTick);
            Assert.AreEqual((byte)2, p.DriftState);

            // 回滚点 105 本地 drift_state==2（与快照一致）→ 保留 localR.boost_t（1.5-5/30）
            var r = p.OnSnapshotSelf(snap105, 105);
            Assert.AreEqual(Predictor.SnapshotResult.None, r); // 与本地原轨迹一致
            Assert.AreEqual(1L, p.ReplayCount);
            Assert.AreEqual(5, p.LastReplayFrames);
            Assert.Less(p.LastCorrectionMeters, 0.001f);
            Assert.AreEqual(110u, p.CurTick);
            Assert.AreEqual((byte)2, p.DriftState);

            // 若错误重置 boost_t=BOOST_TIME，退出会延迟 5 步（到 150）；正确应在 T0+45 = 145 退出
            for (int i = 0; i < 34; i++) Assert.IsTrue(p.Advance(q)); // 111..144
            Assert.AreEqual(144u, p.CurTick);
            Assert.AreEqual((byte)2, p.DriftState);
            Assert.IsTrue(p.Advance(q)); // 145
            Assert.AreEqual(145u, p.CurTick);
            Assert.AreEqual((byte)0, p.DriftState);
        }

        // ---------- Follow / ExitFollow / Handoff ----------

        [Test]
        public void FollowEnterIdleAndExitReplayMatchesReference()
        {
            var p = NewPredictor();
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 0f), 100);
            var q = In(throttle: 255);
            Protocol.KartState snap102 = default;
            for (int i = 0; i < 3; i++)
            {
                Assert.IsTrue(p.Advance(q)); // 101..103
                if (p.CurTick == 102) snap102 = SnapOf(p, 102);
            }
            Assert.AreEqual(103u, p.CurTick);

            // 受击快照 → EnterFollow
            var rHit = p.OnSnapshotSelf(MakeSnap(103, flags: 0x10), 103);
            Assert.AreEqual(Predictor.SnapshotResult.EnterFollow, rHit);
            Assert.AreEqual(PredictorMode.Follow, p.Mode);
            Assert.AreEqual(103u, p.CurTick);
            Assert.AreEqual(0f, p.VisOffX);
            Assert.AreEqual(0f, p.VisOffZ);
            Assert.AreEqual(0f, p.FollowOffX);
            Assert.AreEqual(0f, p.FollowOffZ);
            float holdX = p.X, holdZ = p.Z, holdYaw = p.Yaw;

            // Follow 中 Advance 返回 false；AdvanceIdle 只记输入/推进 CurTick、不改状态
            Assert.IsFalse(p.Advance(q));
            Assert.IsTrue(p.AdvanceIdle(q)); // 104
            Assert.AreEqual(104u, p.CurTick);
            Assert.AreEqual(holdX, p.X);
            Assert.AreEqual(holdZ, p.Z);
            Assert.AreEqual(holdYaw, p.Yaw);

            // 再次受击（其他受击位）→ None，不做事
            Assert.AreEqual(Predictor.SnapshotResult.None, p.OnSnapshotSelf(MakeSnap(104, flags: 0x20), 104));
            Assert.AreEqual(PredictorMode.Follow, p.Mode);
            Assert.AreEqual(104u, p.CurTick);

            Assert.IsTrue(p.AdvanceIdle(q)); // 105
            Assert.IsTrue(p.AdvanceIdle(q)); // 106
            Assert.AreEqual(106u, p.CurTick);
            Assert.AreEqual(holdX, p.X);
            Assert.AreEqual(holdZ, p.Z);

            // 非受击快照（snapTick=102, L=102）→ ExitFollow，重放 103..106
            var rExit = p.OnSnapshotSelf(snap102, 102);
            Assert.AreEqual(Predictor.SnapshotResult.ExitFollow, rExit);
            Assert.AreEqual(PredictorMode.Predict, p.Mode);
            Assert.AreEqual(106u, p.CurTick);
            Assert.AreEqual(0f, p.VisOffX);
            Assert.AreEqual(0f, p.VisOffZ);
            Assert.AreEqual(0f, p.FollowOffX);
            Assert.AreEqual(0f, p.FollowOffZ);

            // 与独立参照（从 102 基线直接推进 4 步）对比
            var refP = NewPredictor();
            refP.Resync(snap102, 102);
            for (int i = 0; i < 4; i++) Assert.IsTrue(refP.Advance(q));
            Assert.AreEqual(106u, refP.CurTick);
            Assert.AreEqual(refP.X, p.X, 1e-5f);
            Assert.AreEqual(refP.Z, p.Z, 1e-5f);
            Assert.AreEqual(refP.Yaw, p.Yaw, 1e-5f);
            Assert.AreEqual(refP.Speed, p.Speed, 1e-5f);
            Assert.AreEqual(refP.DriftState, p.DriftState);
            Assert.AreEqual(refP.DriftCharge, p.DriftCharge);
            Assert.AreEqual(refP.ChargeRatio, p.ChargeRatio, 1e-5f);

            // 退出后可正常继续预测与对账
            Assert.IsTrue(p.Advance(q)); // 107
            Assert.AreEqual(107u, p.CurTick);
        }

        [Test]
        public void ExitFollowStopsWhenInputsAreMissing()
        {
            var p = NewPredictor();
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 0f), 100);
            var q = In(throttle: 255);
            for (int i = 0; i < 3; i++) Assert.IsTrue(p.Advance(q)); // 101..103
            Assert.AreEqual(Predictor.SnapshotResult.EnterFollow,
                p.OnSnapshotSelf(MakeSnap(103, flags: 0x10), 103));

            // Follow 中推进 70 帧（输入环覆盖最近 64 帧：110..173）
            for (int i = 0; i < 70; i++) Assert.IsTrue(p.AdvanceIdle(q));
            Assert.AreEqual(173u, p.CurTick);

            // 退出快照 snapTick=100：T=101 的输入环槽已被更晚 tick 覆盖 → 不重放、停在 100
            var rExit = p.OnSnapshotSelf(MakeSnap(100, 0f, 5f, 0f, 0f), 100);
            Assert.AreEqual(Predictor.SnapshotResult.ExitFollow, rExit);
            Assert.AreEqual(PredictorMode.Predict, p.Mode);
            Assert.AreEqual(100u, p.CurTick);
        }

        [Test]
        public void FollowHandoffOffsetsAlwaysCarryOver()
        {
            var p = NewPredictor();
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 0f), 100);

            // 准备一个非零 VisOff
            p.OnExitFollowHandoff(p.X - 0.2f, p.Z + 0.1f);
            Assert.AreEqual(-0.2f, p.VisOffX, 1e-5f);
            Assert.AreEqual(0.1f, p.VisOffZ, 1e-5f);
            Assert.AreEqual(0f, p.FollowOffX);

            // 进入 Follow 交接：偏差全量记入 FollowOff，VisOff 清零
            p.OnEnterFollowHandoff(10.1f, 20.2f, 9.9f, 20.1f);
            Assert.AreEqual(0.2f, p.FollowOffX, 1e-5f);
            Assert.AreEqual(0.1f, p.FollowOffZ, 1e-5f);
            Assert.AreEqual(0f, p.VisOffX);
            Assert.AreEqual(0f, p.VisOffZ);

            // FollowOff 用 HitSmoothTau 衰减
            p.TickVisualOffset(Predictor.HitSmoothTau);
            Assert.AreEqual(0.2f * (float)Math.Exp(-1.0), p.FollowOffX, 1e-4f);
            Assert.AreEqual(0.1f * (float)Math.Exp(-1.0), p.FollowOffZ, 1e-4f);
            for (int i = 0; i < 60; i++) p.TickVisualOffset(Predictor.HitSmoothTau);
            Assert.AreEqual(0f, p.FollowOffX);
            Assert.AreEqual(0f, p.FollowOffZ);

            // 取消 0.5m 硬阈值：大偏差（0.6m）同样记入 FollowOff，平滑衰减不瞬移
            p.OnEnterFollowHandoff(10.6f, 20.0f, 10.0f, 20.0f);
            Assert.AreEqual(0.6f, p.FollowOffX, 1e-5f);
            Assert.AreEqual(0f, p.FollowOffZ, 1e-5f);

            // 退出 Follow 交接：以当前预测位置 X/Z 为基准；先进入 Follow 制造非零 FollowOff
            float curX = p.X, curZ = p.Z;
            p.OnEnterFollowHandoff(1.1f, 1.0f, 1.0f, 1.0f);
            Assert.AreEqual(0.1f, p.FollowOffX, 1e-5f);
            p.OnExitFollowHandoff(curX + 0.2f, curZ - 0.1f);
            Assert.AreEqual(0.2f, p.VisOffX, 1e-5f);
            Assert.AreEqual(-0.1f, p.VisOffZ, 1e-5f);
            Assert.AreEqual(0f, p.FollowOffX);
            Assert.AreEqual(0f, p.FollowOffZ);

            // 取消 0.5m 硬阈值：大偏差（0.6m）同样记入 VisOff，平滑衰减不瞬移
            p.OnExitFollowHandoff(curX + 0.6f, curZ);
            Assert.AreEqual(0.6f, p.VisOffX, 1e-5f);
            Assert.AreEqual(0f, p.VisOffZ, 1e-5f);
        }

        // ---------- 方案3：本地接近 Follow 原因位 ----------

        [Test]
        public void ProximityFollowEntersWaitsForReleaseAndExitsByReplay()
        {
            var p = NewPredictor();
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 0f), 100);
            var q = In(throttle: 255);
            Protocol.KartState snap102 = default;
            for (int i = 0; i < 3; i++)
            {
                Assert.IsTrue(p.Advance(q)); // 101..103
                if (p.CurTick == 102) snap102 = SnapOf(p, 102);
            }
            Assert.AreEqual(103u, p.CurTick);
            // 准备非零 VisOff，验证进入 Follow 时清零
            p.OnExitFollowHandoff(p.X - 0.2f, p.Z);
            Assert.AreEqual(-0.2f, p.VisOffX, 1e-3f);
            Assert.IsFalse(p.ProximityFollow);

            // 本地威胁 → Predict 切入 Follow（原因位仅激活一次）
            Assert.IsTrue(p.SetProximityThreat(true));
            Assert.AreEqual(PredictorMode.Follow, p.Mode);
            Assert.IsTrue(p.ProximityFollow);
            Assert.AreEqual(103u, p.CurTick);
            Assert.AreEqual(0f, p.VisOffX);
            Assert.AreEqual(0f, p.VisOffZ);
            Assert.AreEqual(0f, p.FollowOffX);
            Assert.AreEqual(0f, p.FollowOffZ);
            Assert.IsFalse(p.SetProximityThreat(true)); // 已在 Follow 不重复进入
            float holdX = p.X, holdZ = p.Z, holdYaw = p.Yaw;

            // Follow 中 Advance 拒绝；AdvanceIdle 只记输入/推进 CurTick、不改状态
            Assert.IsFalse(p.Advance(q));
            Assert.IsTrue(p.AdvanceIdle(q)); // 104
            Assert.IsTrue(p.AdvanceIdle(q)); // 105
            Assert.AreEqual(105u, p.CurTick);
            Assert.AreEqual(holdX, p.X);
            Assert.AreEqual(holdZ, p.Z);
            Assert.AreEqual(holdYaw, p.Yaw);

            // 原因位仍激活：无受击位快照不退出、不做 Predict 对账
            Assert.AreEqual(Predictor.SnapshotResult.None, p.OnSnapshotSelf(MakeSnap(105), 105));
            Assert.AreEqual(PredictorMode.Follow, p.Mode);
            Assert.AreEqual(105u, p.CurTick);
            Assert.IsTrue(p.ProximityFollow);

            // 释放原因位：仅清标志，实际退出等下一帧无受击位快照
            Assert.IsFalse(p.SetProximityThreat(false));
            Assert.IsFalse(p.ProximityFollow);
            Assert.AreEqual(PredictorMode.Follow, p.Mode);
            var rExit = p.OnSnapshotSelf(snap102, 102);
            Assert.AreEqual(Predictor.SnapshotResult.ExitFollow, rExit);
            Assert.AreEqual(PredictorMode.Predict, p.Mode);
            Assert.AreEqual(105u, p.CurTick);

            // 重放 103..105 与独立参照（snap102 基线推进 3 步）一致
            var refP = NewPredictor();
            refP.Resync(snap102, 102);
            for (int i = 0; i < 3; i++) Assert.IsTrue(refP.Advance(q));
            Assert.AreEqual(105u, refP.CurTick);
            Assert.AreEqual(refP.X, p.X, 1e-5f);
            Assert.AreEqual(refP.Z, p.Z, 1e-5f);
            Assert.AreEqual(refP.Yaw, p.Yaw, 1e-5f);
            Assert.AreEqual(refP.Speed, p.Speed, 1e-5f);

            // 退出后可继续预测
            Assert.IsTrue(p.Advance(q)); // 106
            Assert.AreEqual(106u, p.CurTick);
        }

        [Test]
        public void HitFollowKeepsPriorityOverProximityReason()
        {
            // 先接近 Follow，再收到受击位快照：保持 Follow 且原因位不被覆盖
            var p = NewPredictor();
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 0f), 100);
            var q = In(throttle: 255);
            Assert.IsTrue(p.Advance(q)); // 101
            Assert.IsTrue(p.SetProximityThreat(true));
            Assert.AreEqual(Predictor.SnapshotResult.None, p.OnSnapshotSelf(MakeSnap(101, flags: 0x10), 101));
            Assert.AreEqual(PredictorMode.Follow, p.Mode);
            Assert.IsTrue(p.ProximityFollow);

            // 接近原因位释放但服务器受击位仍在 → 仍 Follow
            p.SetProximityThreat(false);
            Assert.IsFalse(p.ProximityFollow);
            Assert.IsTrue(p.AdvanceIdle(q)); // 102
            Assert.AreEqual(Predictor.SnapshotResult.None, p.OnSnapshotSelf(MakeSnap(102, flags: 0x20), 102));
            Assert.AreEqual(PredictorMode.Follow, p.Mode);
            Assert.IsTrue(p.AdvanceIdle(q)); // 103

            // 受击位消失 → ExitFollow
            Assert.AreEqual(Predictor.SnapshotResult.ExitFollow, p.OnSnapshotSelf(MakeSnap(103), 103));
            Assert.AreEqual(PredictorMode.Predict, p.Mode);

            // 先受击 Follow，再叠加接近原因位：受击结束但接近原因位仍在 → 保持 Follow；释放后才退出
            var p2 = NewPredictor();
            p2.Resync(MakeSnap(100, 0f, 5f, 0f, 0f), 100);
            Assert.IsTrue(p2.Advance(q)); // 101
            Assert.AreEqual(Predictor.SnapshotResult.EnterFollow, p2.OnSnapshotSelf(MakeSnap(101, flags: 0x10), 101));
            Assert.IsFalse(p2.ProximityFollow);
            Assert.IsFalse(p2.SetProximityThreat(true)); // 已在 Follow 仅置原因位
            Assert.IsTrue(p2.ProximityFollow);
            Assert.AreEqual(PredictorMode.Follow, p2.Mode);
            // 无受击位快照但接近原因位仍激活 → None
            Assert.AreEqual(Predictor.SnapshotResult.None, p2.OnSnapshotSelf(MakeSnap(101), 101));
            Assert.AreEqual(PredictorMode.Follow, p2.Mode);
            p2.SetProximityThreat(false);
            Assert.AreEqual(Predictor.SnapshotResult.ExitFollow, p2.OnSnapshotSelf(MakeSnap(101), 101));
            Assert.AreEqual(PredictorMode.Predict, p2.Mode);
        }

        [Test]
        public void ProximityReasonClearedByFinishedMarkOffAndInit()
        {
            // 完赛隐藏位 → Off 并清原因位；Off 时 SetProximityThreat(true) 被忽略
            var p = NewPredictor();
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 0f), 100);
            Assert.IsTrue(p.SetProximityThreat(true));
            Assert.AreEqual(PredictorMode.Follow, p.Mode);
            Assert.AreEqual(Predictor.SnapshotResult.Finished, p.OnSnapshotSelf(MakeSnap(101, flags: 0x08), 101));
            Assert.AreEqual(PredictorMode.Off, p.Mode);
            Assert.IsFalse(p.ProximityFollow);
            Assert.IsFalse(p.SetProximityThreat(true));
            Assert.IsFalse(p.ProximityFollow);

            // MarkOff 清原因位
            var p2 = NewPredictor();
            p2.Resync(MakeSnap(100, 0f, 5f, 0f, 0f), 100);
            Assert.IsTrue(p2.SetProximityThreat(true));
            p2.MarkOff();
            Assert.AreEqual(PredictorMode.Off, p2.Mode);
            Assert.IsFalse(p2.ProximityFollow);

            // Init 清原因位
            var p3 = NewPredictor();
            p3.Resync(MakeSnap(100, 0f, 5f, 0f, 0f), 100);
            Assert.IsTrue(p3.SetProximityThreat(true));
            p3.Init(_trackBlob, _tuning, Spawn, 80f, 0);
            Assert.AreEqual(PredictorMode.Off, p3.Mode);
            Assert.IsFalse(p3.ProximityFollow);

            // Resync（如 tuning 热更新）保留接近原因位：无受击位仍保持 Follow
            var p4 = NewPredictor();
            p4.Resync(MakeSnap(100, 0f, 5f, 0f, 0f), 100);
            Assert.IsTrue(p4.SetProximityThreat(true));
            p4.Resync(MakeSnap(100, 0f, 5f, 0f, 0f), 100);
            Assert.AreEqual(PredictorMode.Follow, p4.Mode);
            Assert.IsTrue(p4.ProximityFollow);
            p4.SetProximityThreat(false);
            Assert.AreEqual(Predictor.SnapshotResult.ExitFollow, p4.OnSnapshotSelf(MakeSnap(100, 0f, 5f, 0f, 0f), 100));
            Assert.AreEqual(PredictorMode.Predict, p4.Mode);
        }

        [Test]
        public void GetVelocityUsesStateRingDiffOrHeadingFallback()
        {
            var p = NewPredictor();
            p.Resync(MakeSnap(100, 0f, 5f, 0.5f, 10f), 100);
            // 刚 Resync 无上一 tick 状态：退化为朝向速度
            p.GetVelocity(out float vx, out float vz);
            Assert.AreEqual((float)Math.Sin(0.5f) * 10f, vx, 1e-3f);
            Assert.AreEqual((float)Math.Cos(0.5f) * 10f, vz, 1e-3f);

            // Advance 后状态环 CurTick-1→CurTick 差分
            Assert.IsTrue(p.Advance(In(throttle: 255))); // 101
            p.GetVelocity(out vx, out vz);
            p.SampleDisplay(0f, out float px, out float pz, out _); // CurTick-1（tick 100）状态
            Assert.AreEqual((p.X - px) * 30f, vx, 1e-3f);
            Assert.AreEqual((p.Z - pz) * 30f, vz, 1e-3f);
            Assert.Greater(vx, 0f);
            Assert.Greater(vz, 0f);
        }

        // ---------- Finished / MarkOff / SimErrors ----------

        [Test]
        public void FinishedAndMarkOffTurnOffPredictor()
        {
            var p = NewPredictor();
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 0f), 100);
            Assert.IsTrue(p.Advance(In(throttle: 255)));

            // 完赛隐藏位 0x08（同时带受击位也优先 Finished）
            var r = p.OnSnapshotSelf(MakeSnap(101, flags: 0x18), 101);
            Assert.AreEqual(Predictor.SnapshotResult.Finished, r);
            Assert.AreEqual(PredictorMode.Off, p.Mode);
            Assert.AreEqual(Predictor.SnapshotResult.Ignored, p.OnSnapshotSelf(MakeSnap(102), 102));
            Assert.IsFalse(p.Advance(In(throttle: 255)));
            Assert.AreEqual(101u, p.CurTick);

            var p2 = NewPredictor();
            p2.Resync(MakeSnap(100, 0f, 5f, 0f, 0f), 100);
            p2.MarkOff();
            Assert.AreEqual(PredictorMode.Off, p2.Mode);
            Assert.AreEqual(Predictor.SnapshotResult.Ignored, p2.OnSnapshotSelf(MakeSnap(101), 101));
            Assert.IsFalse(p2.Advance(In(throttle: 255)));
            Assert.IsFalse(p2.AdvanceIdle(In(throttle: 255)));
        }

        [Test]
        public void SimErrorsDisablePredictor()
        {
            // 108B 全 0 tuning：sim_step 校验失败 rc=-3 → SimErrors++、Mode=Off
            var bad = new byte[108];
            var p = new Predictor();
            p.Init(_trackBlob, bad, Spawn, 80f, 0);
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 0f), 100);
            Assert.AreEqual(PredictorMode.Predict, p.Mode);
            Assert.IsFalse(p.Advance(In(throttle: 255)));
            Assert.AreEqual(1L, p.SimErrors);
            Assert.AreEqual(PredictorMode.Off, p.Mode);
            Assert.IsFalse(p.Advance(In(throttle: 255))); // Off 后不再尝试
            Assert.AreEqual(1L, p.SimErrors);

            // SetTuning 非法长度（8B）→ 下一次 OnSnapshotSelf 先 Resync，再 Advance 触发 ArgumentException
            var p2 = NewPredictor();
            p2.Resync(MakeSnap(100, 0f, 5f, 0f, 0f), 100);
            Assert.IsTrue(p2.Advance(In(throttle: 255))); // 101
            p2.SetTuning(new byte[8]);
            var r = p2.OnSnapshotSelf(MakeSnap(101, 0f, 5f, 0f, 0f), 101);
            Assert.AreEqual(Predictor.SnapshotResult.Resync, r);
            Assert.AreEqual(0L, p2.SimErrors);
            Assert.IsFalse(p2.Advance(In(throttle: 255)));
            Assert.AreEqual(1L, p2.SimErrors);
            Assert.AreEqual(PredictorMode.Off, p2.Mode);
        }

        // ---------- 显示插值（渲染帧间平滑） ----------

        [Test]
        public void SampleDisplayInterpolatesPrevToCurTick()
        {
            var p = NewPredictor();
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 0f), 100);

            // 刚 Resync：没有上一 tick 状态 → 任意 alpha 都退化为当前输出
            p.SampleDisplay(0.5f, out float rx, out float rz, out float ry);
            Assert.AreEqual(p.X, rx, 1e-6f);
            Assert.AreEqual(p.Z, rz, 1e-6f);
            Assert.AreEqual(p.Yaw, ry, 1e-6f);

            var q = In(steer: 40, throttle: 255);
            float x0 = p.X, z0 = p.Z, y0 = p.Yaw;
            Assert.IsTrue(p.Advance(q)); // 101
            float x1 = p.X, z1 = p.Z, y1 = p.Yaw;
            Assert.Greater(Math.Abs(x1 - x0) + Math.Abs(z1 - z0), 1e-4f);

            // alpha=0 → 上一 tick；0.5 → 中点；1 → 当前
            p.SampleDisplay(0f, out rx, out rz, out ry);
            Assert.AreEqual(x0, rx, 1e-5f);
            Assert.AreEqual(z0, rz, 1e-5f);
            Assert.AreEqual(y0, ry, 1e-5f);

            p.SampleDisplay(0.5f, out rx, out rz, out ry);
            Assert.AreEqual((x0 + x1) * 0.5f, rx, 1e-5f);
            Assert.AreEqual((z0 + z1) * 0.5f, rz, 1e-5f);
            Assert.AreEqual(y0 + Predictor.YawDelta(y0, y1) * 0.5f, ry, 1e-5f);

            p.SampleDisplay(1f, out rx, out rz, out ry);
            Assert.AreEqual(x1, rx, 1e-5f);
            Assert.AreEqual(z1, rz, 1e-5f);
            Assert.AreEqual(y1, ry, 1e-5f);

            // 越界/负数/NaN 退化：>1 clamp 到当前；<0 或 NaN 返回当前输出
            p.SampleDisplay(3f, out rx, out rz, out ry);
            Assert.AreEqual(x1, rx, 1e-5f);
            p.SampleDisplay(-0.5f, out rx, out rz, out ry);
            Assert.AreEqual(x1, rx, 1e-5f);
            p.SampleDisplay(float.NaN, out rx, out rz, out ry);
            Assert.AreEqual(x1, rx, 1e-5f);

            // 连续推进多 tick 后仍取紧邻上一 tick（状态环最新两项），且 0→1 采样沿段单调前进
            float prevX = p.X, prevZ = p.Z;
            for (int i = 0; i < 5; i++)
            {
                Assert.IsTrue(p.Advance(q));
                p.SampleDisplay(0f, out rx, out rz, out _);
                Assert.AreEqual(prevX, rx, 1e-5f);
                Assert.AreEqual(prevZ, rz, 1e-5f);
                float curX = p.X, curZ = p.Z;
                float lastAlong = float.NegativeInfinity;
                for (int k = 0; k <= 4; k++)
                {
                    p.SampleDisplay(k * 0.25f, out rx, out rz, out _);
                    float along = (rx - prevX) * (curX - prevX) + (rz - prevZ) * (curZ - prevZ);
                    Assert.GreaterOrEqual(along, lastAlong);
                    lastAlong = along;
                }
                prevX = curX;
                prevZ = curZ;
            }
        }

        [Test]
        public void YawDeltaTakesShortestPathAcrossPi()
        {
            float d = Predictor.YawDelta(3.1f, -3.1f);
            Assert.AreEqual(0.0831853f, d, 1e-4f);
            Assert.AreEqual(-d, Predictor.YawDelta(-3.1f, 3.1f), 1e-5f);
            Assert.AreEqual(0f, Predictor.YawDelta(0.5f, 0.5f), 1e-6f);
        }

        [Test]
        public void SampleDisplayAtInterpolatesArbitraryTicksAndHandlesEdges()
        {
            var p = NewPredictor();
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 0f), 100);

            const int N = 4;
            var px = new float[N + 1];
            var pz = new float[N + 1];
            var py = new float[N + 1];
            px[0] = p.X;
            pz[0] = p.Z;
            py[0] = p.Yaw;
            var q = In(steer: 40, throttle: 255);
            for (int i = 1; i <= N; i++)
            {
                Assert.IsTrue(p.Advance(q)); // 101..104
                px[i] = p.X;
                pz[i] = p.Z;
                py[i] = p.Yaw;
            }
            Assert.AreEqual(104u, p.CurTick);

            float x, z, y;

            // 任意连续 tick：102.25 = lerp(状态 102, 状态 103, 0.25)，yaw 最短角差
            p.SampleDisplayAt(102.25, out x, out z, out y);
            Assert.AreEqual(px[2] + (px[3] - px[2]) * 0.25f, x, 1e-5f);
            Assert.AreEqual(pz[2] + (pz[3] - pz[2]) * 0.25f, z, 1e-5f);
            Assert.AreEqual(py[2] + Predictor.YawDelta(py[2], py[3]) * 0.25f, y, 1e-5f);

            // 更早区间（lead 翻转偏置过渡时的显示位置）与贴近当前 tick 的区间
            p.SampleDisplayAt(102.5, out x, out z, out y);
            Assert.AreEqual((px[2] + px[3]) * 0.5f, x, 1e-5f);
            Assert.AreEqual((pz[2] + pz[3]) * 0.5f, z, 1e-5f);
            p.SampleDisplayAt(103.75, out x, out z, out y);
            Assert.AreEqual(px[3] + (px[4] - px[3]) * 0.75f, x, 1e-5f);
            Assert.AreEqual(pz[3] + (pz[4] - pz[3]) * 0.75f, z, 1e-5f);

            // >= CurTick、NaN、负值、超出状态环覆盖范围 → 退化为当前输出
            foreach (double bad in new[] { 104.0, 104.5, 120.0, double.NaN, -0.5, -100.0, 104.0 - Predictor.Capacity - 5.0 })
            {
                p.SampleDisplayAt(bad, out x, out z, out y);
                Assert.AreEqual(p.X, x, 1e-6f);
                Assert.AreEqual(p.Z, z, 1e-6f);
                Assert.AreEqual(p.Yaw, y, 1e-6f);
            }

            // 仅 t1 帧有效（更早 tick 不在状态环）：取该有效帧（上一 tick）而非当前
            p.SampleDisplayAt(99.25, out x, out z, out y);
            Assert.AreEqual(px[0], x, 1e-5f);
            Assert.AreEqual(pz[0], z, 1e-5f);

            // SampleDisplay(alpha) 与 SampleDisplayAt(CurTick - 1 + alpha) 等价
            for (int k = 0; k <= 4; k++)
            {
                float a = k * 0.25f;
                p.SampleDisplay(a, out float ax, out float az, out float ay);
                p.SampleDisplayAt((double)(p.CurTick - 1) + a, out float bx, out float bz, out float by);
                Assert.AreEqual(bx, ax, 1e-5f);
                Assert.AreEqual(bz, az, 1e-5f);
                Assert.AreEqual(by, ay, 1e-5f);
            }
        }

        // ---------- 预测端车车碰撞（对手外推 + 服务端同款响应） ----------

        [Test]
        public void PredictorCollisionTracksMovingOpponentExtrapolation()
        {
            var p = NewPredictor();
            var opps = new[] { MakeSnap(0, 0f, 9.5f, 0f, 10f, id: 1) };
            p.SetOpponentSnapshot(opps, 100);
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 25f), 100);
            var q = In(throttle: 255);

            // 同向追尾：对手 10m/s 按基线外推；本机与含残差的对手间距始终 >= 2.4m
            for (int i = 1; i <= 4; i++)
            {
                Assert.IsTrue(p.Advance(q));
                float oppZ = 9.5f + 10f * i / 30f;
                p.GetOpponentBlendOffset(1, out _, out float bz);
                Assert.LessOrEqual(p.Z, oppZ + bz - 2.4f + 2e-3f, "tick " + (100 + i));
            }
            // 第 4 tick（104）步末间距 2.383 < 2.4：双边各推一半（本机 0.0083、对手残差 +0.0083），
            // 接近 16.4 ≥ 15 满撞击：速度 = 26.4*0.85 - 0.5*16.4*(0.85+0.2) = 13.83（柔和推挤不弹成倒车）
            Assert.AreEqual(104u, p.CurTick);
            Assert.AreEqual(8.4417f, p.Z, 2e-3f);
            Assert.AreEqual(13.83f, p.Speed, 0.02f);
            p.GetOpponentBlendOffset(1, out float bx, out float bzz);
            Assert.AreEqual(0f, bx, 1e-5f);
            Assert.AreEqual(0.008333f, bzz, 2e-4f);
            // 被挡后继续前进仍不穿模（间距按含残差的对手位置判定）
            for (int i = 5; i <= 8; i++)
            {
                Assert.IsTrue(p.Advance(q));
                float oppZ = 9.5f + 10f * i / 30f;
                p.GetOpponentBlendOffset(1, out _, out float bz);
                Assert.LessOrEqual(p.Z, oppZ + bz - 2.4f + 2e-3f, "tick " + (100 + i));
            }
        }

        [Test]
        public void PredictorCollisionUsesOpponentKinematicsVelocityOverYawSpeed()
        {
            var p = NewPredictor();
            // 对手朝向 -z（yaw=π）但差分运动学实际沿 +z 10m/s：碰撞外推必须用 kin 而不是 yaw×speed
            var opps = new[] { MakeSnap(0, 0f, 9.5f, (float)Math.PI, 10f, id: 1) };
            var kin = new SnapshotBuffer.KartKin[SnapshotBuffer.MaxKarts];
            kin[1] = new SnapshotBuffer.KartKin { Vx = 0f, Vz = 10f, YawRate = 0f, Valid = true };
            p.SetOpponentSnapshot(opps, 100, kin);
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 25f), 100);
            var q = In(throttle: 255);

            for (int i = 1; i <= 4; i++)
            {
                Assert.IsTrue(p.Advance(q));
                float oppZ = 9.5f + 10f * i / 30f;
                p.GetOpponentBlendOffset(1, out _, out float bz);
                Assert.LessOrEqual(p.Z, oppZ + bz - 2.4f + 2e-3f, "tick " + (100 + i));
            }
            Assert.AreEqual(104u, p.CurTick);
            Assert.AreEqual(8.4417f, p.Z, 2e-3f);
            Assert.AreEqual(13.83f, p.Speed, 0.02f);

            // 无运动学/无效 kin：回退 yaw×speed（朝 -z 迎面而来）→ 第 2 tick 即推离并大幅减速
            var p2 = NewPredictor();
            p2.SetOpponentSnapshot(opps, 100, new SnapshotBuffer.KartKin[SnapshotBuffer.MaxKarts]);
            p2.Resync(MakeSnap(100, 0f, 5f, 0f, 25f), 100);
            Assert.IsTrue(p2.Advance(q));
            Assert.IsTrue(p2.Advance(q));
            // 步末间距 2.132：双边各推一半 → 本机 6.7017-0.1342=6.5675，对手残差 +0.1342
            Assert.AreEqual(6.5675f, p2.Z, 2e-3f);
            p2.GetOpponentBlendOffset(1, out float bx2, out float bz2);
            Assert.AreEqual(0.1342f, bz2, 2e-3f);
            Assert.AreEqual(2.4f, 8.8333f + bz2 - p2.Z, 2e-3f);
            // 接近 35.7 满撞击：25.7*0.85 - 0.5*35.7*(0.85+0.2) = 3.1025（不再弹成倒车）
            Assert.AreEqual(3.1025f, p2.Speed, 0.05f);
        }

        [Test]
        public void PredictorCollisionBlocksRearEndSoftlyNoBounceBack()
        {
            var p = NewPredictor();
            p.SetOpponentSnapshot(new[] { MakeSnap(0, 0f, 8.5f, 0f, 0f, id: 1) }, 100);
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 25f), 100);
            var q = In(throttle: 255);

            Assert.IsTrue(p.Advance(q)); // 101：步末间距 2.655 > 2.4 不碰撞
            Assert.Greater(p.Z, 5.8f);
            Assert.AreEqual(25.35f, p.Speed, 0.01f);
            Assert.IsTrue(p.Advance(q)); // 102：重叠 sep=0.602 → 双边各推一半（本机 0.3008），按接近速度缩放掉速
            Assert.AreEqual(6.4008f, p.Z, 2e-3f);
            p.GetOpponentBlendOffset(1, out float bx, out float bz);
            Assert.AreEqual(0f, bx, 1e-5f);
            Assert.AreEqual(0.3008f, bz, 2e-3f);
            Assert.AreEqual(2.4f, 8.5f + bz - p.Z, 2e-3f);
            // 接近 25.7 ≥ 15 满撞击：L=0.85，速度 = 25.7*0.85 - 0.5*25.7*(0.85+0.2) = 8.3525（仍正向减速，不弹成倒车）
            Assert.AreEqual(8.3525f, p.Speed, 0.02f);
            Assert.AreEqual((byte)0, (byte)(p.Flags & 4));
            // 继续顶油：持续柔和推挤保持在间距 2.4 外，速度逐 tick 平滑衰减
            Assert.IsTrue(p.Advance(q)); // 103
            p.GetOpponentBlendOffset(1, out _, out bz);
            Assert.AreEqual(2.4f, 8.5f + bz - p.Z, 2e-3f);
            Assert.Less(p.Speed, 8.3525f);
            Assert.Greater(p.Speed, 2f);
            Assert.Greater(p.Z, 6.4008f);
        }

        [Test]
        public void PredictorCollisionSkipsHiddenSpinStunButNotSlow()
        {
            var q = In();
            var refP = NewPredictor();
            refP.Resync(MakeSnap(100, 0f, 5f, 0f, 25f), 100);
            for (int i = 0; i < 3; i++) Assert.IsTrue(refP.Advance(q));

            foreach (byte skip in new byte[] { 0x08, 0x10, 0x40, 0x50 })
            {
                var p = NewPredictor();
                var opp = MakeSnap(0, 0f, 8.5f, 0f, 0f, flags: skip, id: 1);
                p.SetOpponentSnapshot(new[] { opp }, 100);
                p.Resync(MakeSnap(100, 0f, 5f, 0f, 25f), 100);
                for (int i = 0; i < 3; i++) Assert.IsTrue(p.Advance(q));
                Assert.AreEqual(refP.X, p.X, 1e-5f, "flags=0x" + skip.ToString("X2"));
                Assert.AreEqual(refP.Z, p.Z, 1e-5f, "flags=0x" + skip.ToString("X2"));
                Assert.AreEqual(refP.Speed, p.Speed, 1e-5f, "flags=0x" + skip.ToString("X2"));
            }

            // 减速（0x20）仍参与服务端车车碰撞 → 预测端同样被挡在 2.4m 外
            var slowP = NewPredictor();
            var slowOpp = MakeSnap(0, 0f, 8.5f, 0f, 0f, flags: 0x20, id: 1);
            slowP.SetOpponentSnapshot(new[] { slowOpp }, 100);
            slowP.Resync(MakeSnap(100, 0f, 5f, 0f, 25f), 100);
            for (int i = 0; i < 2; i++) Assert.IsTrue(slowP.Advance(q));
            Assert.AreEqual(6.3808f, slowP.Z, 2e-3f);
            slowP.GetOpponentBlendOffset(1, out _, out float slowBz);
            Assert.AreEqual(2.4f, 8.5f + slowBz - slowP.Z, 2e-3f);
            Assert.Less(slowP.Z, refP.Z - 0.5f);
        }

        [Test]
        public void PredictorCollisionUsesTuningCarRadiusAndLoss()
        {
            byte[] t2 = TuningConfig.DefaultBlob();
            WriteF32(t2, 20 * 4, 1.5f); // CAR_RADIUS=1.5 → 碰撞间距 3.0
            WriteF32(t2, 21 * 4, 0.5f); // CAR_LOSS=0.5
            var p = NewPredictor(tuning: t2);
            p.SetOpponentSnapshot(new[] { MakeSnap(0, 0f, 7.2f, 0f, 0f, id: 1) }, 100);
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 10f), 100);
            Assert.IsTrue(p.Advance(In())); // 步末距 7.2 为 1.868 < 3.0

            Assert.AreEqual(4.7658f, p.Z, 2e-3f); // 双边各推一半：本机 5.3317-0.5658
            p.GetOpponentBlendOffset(1, out _, out float bz);
            Assert.AreEqual(0.5658f, bz, 2e-3f);
            Assert.AreEqual(3.0f, 7.2f + bz - p.Z, 2e-3f);
            // 速度按接近速度比例缩放：L=1-(1-0.5)*(9.95/15)=0.668333，
            // 9.95*L - 0.5*9.95*(L+0.2*9.95/15) ≈ 2.665（柔和推挤不弹成倒车）
            Assert.AreEqual(2.665f, p.Speed, 0.02f);
        }

        [Test]
        public void PredictorCollisionSideImpactDeflectsAndSeparates()
        {
            var p = NewPredictor();
            // 左侧本机朝 +x（yaw=π/2）20m/s；右侧对手朝 +z 10m/s（起点 (-1,10)，距本机 2.0 < 2.4）
            p.SetOpponentSnapshot(new[] { MakeSnap(0, -1f, 10f, 0f, 10f, id: 1) }, 100);
            p.Resync(MakeSnap(100, -3f, 10f, 1.5707964f, 20f), 100);

            Assert.IsTrue(p.Advance(In())); // 101
            float ox = -1f;
            float oz = 10f + 10f / 30f;
            p.GetOpponentBlendOffset(1, out float bx, out float bz);
            Assert.Greater(bx, 0f);
            Assert.Greater(bz, 0f);
            ox += bx;
            oz += bz;
            float gap = (float)Math.Sqrt((ox - p.X) * (ox - p.X) + (oz - p.Z) * (oz - p.Z));
            Assert.GreaterOrEqual(gap, 2.4f - 1e-3f);
            Assert.Less(p.X, ox); // 被推回左侧，未穿过对手
            Assert.Less(p.Speed, 10f); // CAR_LOSS + 冲量大幅降速
            float zAfterHit = p.Z;
            // 侧向冲量转为 slip：下一 tick 速度方向偏向 -z（远离对手），Z 明显下降
            Assert.IsTrue(p.Advance(In()));
            Assert.Less(p.Z, zAfterHit - 0.01f);
        }

        [Test]
        public void PredictorCollisionReplaysIdenticallyOnRollback()
        {
            var p = NewPredictor();
            var opps = new[] { MakeSnap(0, 0f, 8.5f, 0f, 0f, id: 1) };
            p.SetOpponentSnapshot(opps, 100);
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 25f), 100);
            var q = In(throttle: 255);

            Assert.IsTrue(p.Advance(q)); // 101
            var snap101 = SnapOf(p, 101);
            Assert.IsTrue(p.Advance(q)); // 102 碰撞
            Assert.IsTrue(p.Advance(q)); // 103
            Assert.IsTrue(p.Advance(q)); // 104
            Assert.IsTrue(p.Advance(q)); // 105
            float zBefore = p.Z;
            float spBefore = p.Speed;
            p.GetOpponentBlendOffset(1, out float bxBefore, out float bzBefore);
            Assert.AreEqual(105u, p.CurTick);

            // 回滚到碰撞前 101：重放 102..105 时必须再次施加同款碰撞（对手外推基线=101）
            p.SetOpponentSnapshot(opps, 101);
            var r = p.OnSnapshotSelf(snap101, 101);
            Assert.AreEqual(Predictor.SnapshotResult.None, r);
            Assert.AreEqual(1L, p.ReplayCount);
            Assert.AreEqual(4, p.LastReplayFrames);
            Assert.Less(p.LastCorrectionMeters, 0.001f);
            Assert.AreEqual(105u, p.CurTick);
            Assert.AreEqual(zBefore, p.Z, 1e-4f);
            Assert.AreEqual(spBefore, p.Speed, 1e-4f);
            p.GetOpponentBlendOffset(1, out float bxAfter, out float bzAfter);
            Assert.AreEqual(bxBefore, bxAfter, 1e-4f);
            Assert.AreEqual(bzBefore, bzAfter, 1e-4f);
            Assert.Greater(bzAfter, 0.1f);
        }

        [Test]
        public void PredictorOpponentBlendOffsetDecaysWithTickVisualOffsetAndClearsOnResync()
        {
            var p = NewPredictor();
            p.SetOpponentSnapshot(new[] { MakeSnap(0, 0f, 8.5f, 0f, 0f, id: 1) }, 100);
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 25f), 100);
            p.GetOpponentBlendOffset(1, out float ox, out float oz);
            Assert.AreEqual(0f, ox);
            Assert.AreEqual(0f, oz);
            var q = In(throttle: 255);
            Assert.IsTrue(p.Advance(q)); // 101
            Assert.IsTrue(p.Advance(q)); // 102 碰撞：对手残差偏移 +z 半份分离
            p.GetOpponentBlendOffset(1, out ox, out oz);
            Assert.Greater(oz, 0.1f);
            Assert.AreEqual(0f, ox, 1e-5f);
            // 非法 id 返回 0
            p.GetOpponentBlendOffset(200, out float badX, out float badZ);
            Assert.AreEqual(0f, badX);
            Assert.AreEqual(0f, badZ);
            // TickVisualOffset 指数衰减（τ=OppBlendTau）：一个时间常数后约 0.368 倍
            float oz0 = oz;
            p.TickVisualOffset(Predictor.OppBlendTau);
            p.GetOpponentBlendOffset(1, out ox, out oz);
            Assert.Greater(oz, oz0 * 0.3f);
            Assert.Less(oz, oz0 * 0.45f);
            for (int i = 0; i < 60; i++) p.TickVisualOffset(1f / 60f);
            p.GetOpponentBlendOffset(1, out ox, out oz);
            Assert.Less(oz, 0.01f);
            // Resync 清空全部对手残差
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 25f), 100);
            p.GetOpponentBlendOffset(1, out ox, out oz);
            Assert.AreEqual(0f, ox, 1e-6f);
            Assert.AreEqual(0f, oz, 1e-6f);
        }
    }

    /// <summary>方案3：ProximityDetector 接近威胁扫掠圆检测纯逻辑测试（低速门槛覆盖追尾/并排侧擦）。</summary>
    public class ProximityDetectorTests
    {
        private static Protocol.KartState Kart(byte id, float x, float z, float yaw, float speed, byte flags = 0)
        {
            return new Protocol.KartState
            {
                Id = id,
                X = x,
                Y = 0f,
                Z = z,
                Yaw = yaw,
                Speed = speed,
                Flags = flags,
            };
        }

        [Test]
        public void HighSpeedHeadOnTriggersAndReportsClosing()
        {
            // 自己在 (0,0) 朝 +z 30m/s；对方在 (0.5,8) 朝 -z 30m/s
            var karts = new[] { Kart(0, 0f, 0f, 0f, 30f), Kart(1, 0.5f, 8f, (float)Math.PI, 30f) };
            var t = ProximityDetector.Evaluate(0f, 0f, 0f, 30f, 100.0, 100, karts, 0);
            Assert.IsTrue(t.Active);
            Assert.AreEqual((byte)1, t.OppId);
            Assert.Greater(t.ClosingSpeed, 50f);
            Assert.GreaterOrEqual(t.Ttc, 0f);
            Assert.LessOrEqual(t.Ttc, ProximityDetector.HorizonSec);
            Assert.AreEqual(Math.Sqrt(0.25 + 64.0), t.Distance, 1e-3f);
        }

        [Test]
        public void ClosingSpeedThresholdFiltersNearParallelContact()
        {
            // 静止对方在正前方 2.8m（检测半径 2.65）：0.25s 窗口内 1m/s 即可接触，但接近速度 1 < 1.5 → 不触发
            var karts = new[] { Kart(0, 0f, 0f, 0f, 0f), Kart(1, 0f, 2.8f, 0f, 0f) };
            Assert.IsFalse(ProximityDetector.Evaluate(0f, 0f, 0f, 1f, 100.0, 100, karts, 0).Active);
            // 2m/s → 接近速度 2 >= 1.5 且 0.075s 进入半径 → 触发
            var t = ProximityDetector.Evaluate(0f, 0f, 0f, 2f, 100.0, 100, karts, 0);
            Assert.IsTrue(t.Active);
            Assert.AreEqual(2f, t.ClosingSpeed, 0.1f);
            Assert.AreEqual(0.075f, t.Ttc, 0.01f);
        }

        [Test]
        public void LateralGapOutsideRadiusDoesNotTrigger()
        {
            // 横向 3.0m > 半径 2.65m 对向 30m/s 错车 → 不触发
            var karts = new[] { Kart(0, 0f, 0f, 0f, 30f), Kart(1, 3.0f, 10f, (float)Math.PI, 30f) };
            Assert.IsFalse(ProximityDetector.Evaluate(0f, 0f, 0f, 30f, 100.0, 100, karts, 0).Active);
            // 横向 2.0m < 2.65m（每 tick 相对位移 2m 可能离散漏检的浅擦边）→ 扫掠命中
            var karts2 = new[] { Kart(0, 0f, 0f, 0f, 30f), Kart(1, 2.0f, 10f, (float)Math.PI, 30f) };
            var t = ProximityDetector.Evaluate(0f, 0f, 0f, 30f, 100.0, 100, karts2, 0);
            Assert.IsTrue(t.Active);
            Assert.Greater(t.ClosingSpeed, 30f);
        }

        [Test]
        public void ExtrapolatesOpponentToTargetTickWithClamp()
        {
            // 对方最新快照 tick=100 在 (0,20) 朝 -z 30m/s：targetTick=106（+0.2s）外推 6m → z=14m，
            // 0.25s 窗口内可命中（ttc≈0.189s）
            var karts = new[] { Kart(0, 0f, 0f, 0f, 30f), Kart(1, 0f, 20f, (float)Math.PI, 30f) };
            Assert.IsTrue(ProximityDetector.Evaluate(0f, 0f, 0f, 30f, 106.0, 100, karts, 0).Active);
            // 不对齐（targetTick=latestTick）距离 20m，0.25s 窗口最多相对走 15m → 不命中（ttc≈0.289s）
            Assert.IsFalse(ProximityDetector.Evaluate(0f, 0f, 0f, 30f, 100.0, 100, karts, 0).Active);
            // targetTick 早于 latestTick 按 0 对齐
            Assert.IsFalse(ProximityDetector.Evaluate(0f, 0f, 0f, 30f, 99.0, 100, karts, 0).Active);
            // tick 差 5s → 外推封顶 MaxExtrapSec=0.4s（12m）→ z=8m，0.25s 窗口内可命中
            var t = ProximityDetector.Evaluate(0f, 0f, 0f, 30f, 250.0, 100, karts, 0);
            Assert.IsTrue(t.Active);
            Assert.AreEqual(8f, t.Distance, 0.05f);
        }

        [Test]
        public void SkipsHiddenSpinStunOpponentsButNotSlow()
        {
            var opp = Kart(1, 0f, 8f, (float)Math.PI, 30f);
            foreach (byte skip in new byte[] { 0x08, 0x10, 0x40, 0x18, 0x50 })
            {
                opp.Flags = skip;
                var karts = new[] { Kart(0, 0f, 0f, 0f, 30f), opp };
                Assert.IsFalse(ProximityDetector.Evaluate(0f, 0f, 0f, 30f, 100.0, 100, karts, 0).Active,
                    "flags=0x" + skip.ToString("X2"));
            }
            // 减速（0x20）仍参与服务端车车碰撞 → 仍检测
            opp.Flags = 0x20;
            var kartsSlow = new[] { Kart(0, 0f, 0f, 0f, 30f), opp };
            Assert.IsTrue(ProximityDetector.Evaluate(0f, 0f, 0f, 30f, 100.0, 100, kartsSlow, 0).Active);
            // 自己 id 不参与候选
            var kartsSelf = new[] { Kart(1, 0f, 8f, (float)Math.PI, 30f) };
            Assert.IsTrue(ProximityDetector.Evaluate(0f, 0f, 0f, 30f, 100.0, 100, kartsSelf, 0).Active);
        }

        [Test]
        public void RearEndClosingTriggersEarlierWithExtendedHorizon()
        {
            // 同向追尾：本机 25m/s，前车 4.5m 处 17m/s（接近 8m/s）；到检测半径 0.231s <= 0.25s → 触发（旧 0.15s 窗口会漏）
            var karts = new[] { Kart(0, 0f, 0f, 0f, 25f), Kart(1, 0f, 4.5f, 0f, 17f) };
            var t = ProximityDetector.Evaluate(0f, 0f, 0f, 25f, 100.0, 100, karts, 0);
            Assert.IsTrue(t.Active);
            Assert.AreEqual((byte)1, t.OppId);
            Assert.AreEqual(8f, t.ClosingSpeed, 0.1f);
            Assert.AreEqual(0.23125f, t.Ttc, 0.01f);
            // 更近但接近速度更小（3m/s）：0.117s 内接触仍触发（不再要求 12m/s 高速）
            var karts2 = new[] { Kart(0, 0f, 0f, 0f, 20f), Kart(1, 0f, 3.0f, 0f, 17f) };
            var t2 = ProximityDetector.Evaluate(0f, 0f, 0f, 20f, 100.0, 100, karts2, 0);
            Assert.IsTrue(t2.Active);
            Assert.AreEqual(3f, t2.ClosingSpeed, 0.1f);
        }

        [Test]
        public void SideSwipeLowClosingSpeedTriggers()
        {
            // 并排侧擦：对手在右侧 2.0m 内以 2m/s 横向逼近（速度 (-2,20)，自身 (0,20)）→ 接近速度 2 >= 1.5 触发
            float speed = (float)Math.Sqrt(404.0);
            float yaw = (float)Math.Atan2(-2.0, 20.0);
            var sideInside = new[] { Kart(0, 0f, 0f, 0f, 20f), Kart(1, 2.0f, 0f, yaw, speed) };
            var t = ProximityDetector.Evaluate(0f, 0f, 0f, 20f, 100.0, 100, sideInside, 0);
            Assert.IsTrue(t.Active);
            Assert.AreEqual(2f, t.ClosingSpeed, 0.1f);
            Assert.AreEqual(0f, t.Ttc, 1e-4f);

            // 横向 3.0m（半径外 0.35m）以 2m/s 侧擦：0.175s 进入半径 <= 0.25s → 提前触发
            var sideOut = new[] { Kart(0, 0f, 0f, 0f, 20f), Kart(1, 3.0f, 0f, yaw, speed) };
            var t2 = ProximityDetector.Evaluate(0f, 0f, 0f, 20f, 100.0, 100, sideOut, 0);
            Assert.IsTrue(t2.Active);
            Assert.Greater(t2.Ttc, 0f);
            Assert.LessOrEqual(t2.Ttc, ProximityDetector.HorizonSec);

            // 横向接近仅 1m/s（速度 (-1,20)）：低于门槛 1.5 → 不触发
            float speedSlow = (float)Math.Sqrt(401.0);
            float yawSlow = (float)Math.Atan2(-1.0, 20.0);
            var sideSlow = new[] { Kart(0, 0f, 0f, 0f, 20f), Kart(1, 2.0f, 0f, yawSlow, speedSlow) };
            Assert.IsFalse(ProximityDetector.Evaluate(0f, 0f, 0f, 20f, 100.0, 100, sideSlow, 0).Active);
        }

        [Test]
        public void MovingApartInsideRadiusDoesNotTrigger()
        {
            // 已在半径内但相对远离（对方更快同向）→ closing < 0 不触发
            var karts = new[] { Kart(0, 0f, 0f, 0f, 10f), Kart(1, 0f, 2f, 0f, 20f) };
            Assert.IsFalse(ProximityDetector.Evaluate(0f, 0f, 0f, 10f, 100.0, 100, karts, 0).Active);
            // 同心兜底：重合且相对速度 60m/s → 触发
            var overlap = new[] { Kart(0, 0f, 0f, 0f, 30f), Kart(1, 0f, 0f, (float)Math.PI, 30f) };
            var t = ProximityDetector.Evaluate(0f, 0f, 0f, 30f, 100.0, 100, overlap, 0);
            Assert.IsTrue(t.Active);
            Assert.AreEqual(60f, t.ClosingSpeed, 0.1f);
        }

        [Test]
        public void UsesProvidedKinematicsVelocityOverYawSpeed()
        {
            // 对手 yaw 朝 +x（yaw×speed 会沿 +x 离开），差分运动学实际沿 -z 迎面 30m/s
            var karts = new[] { Kart(0, 0f, 0f, 0f, 30f), Kart(1, 0.5f, 8f, (float)(Math.PI * 0.5), 30f) };
            var kin = new SnapshotBuffer.KartKin[SnapshotBuffer.MaxKarts];
            kin[1] = new SnapshotBuffer.KartKin { Vx = 0f, Vz = -30f, YawRate = 0f, Valid = true };
            var t = ProximityDetector.Evaluate(0f, 0f, 0f, 30f, 100.0, 100, karts, 0, kin);
            Assert.IsTrue(t.Active);
            Assert.AreEqual((byte)1, t.OppId);
            Assert.Greater(t.ClosingSpeed, 50f);

            // 未传运动学 / kin 无效：回退 yaw×speed（沿 +x 横向错开）→ 不触发
            Assert.IsFalse(ProximityDetector.Evaluate(0f, 0f, 0f, 30f, 100.0, 100, karts, 0).Active);
            var kinInvalid = new SnapshotBuffer.KartKin[SnapshotBuffer.MaxKarts];
            Assert.IsFalse(ProximityDetector.Evaluate(0f, 0f, 0f, 30f, 100.0, 100, karts, 0, kinInvalid).Active);
        }
    }
}
