using System;
using NUnit.Framework;
using TickKart.Game;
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
        public void HardErrorResetsVisualOffsetAndTracksMax()
        {
            var p = NewPredictor();
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 0f), 100);
            Protocol.KartState snap103 = default;
            for (int i = 0; i < 5; i++)
            {
                Assert.IsTrue(p.Advance(In(throttle: 255)));
                if (p.CurTick == 103) snap103 = SnapOf(p, 103, dx: 1.5f);
            }

            var r = p.OnSnapshotSelf(snap103, 103);
            Assert.AreEqual(Predictor.SnapshotResult.HardCorrection, r);
            Assert.AreEqual(1L, p.HardCorrections);
            Assert.AreEqual(0L, p.SmallCorrections);
            Assert.AreEqual(0f, p.VisOffX);
            Assert.AreEqual(0f, p.VisOffZ);
            Assert.AreEqual(1.5f, p.LastCorrectionMeters, 1e-3f);
            Assert.AreEqual(1.5f, p.MaxCorrectionMeters, 1e-3f);
            Assert.GreaterOrEqual(p.MaxCorrectionMeters, p.LastCorrectionMeters);

            // 随后小误差：MaxCorrectionMeters 保持较大值
            var snap105 = SnapOf(p, 105, dx: 0.05f);
            var r2 = p.OnSnapshotSelf(snap105, 105);
            Assert.AreEqual(Predictor.SnapshotResult.SmallCorrection, r2);
            Assert.AreEqual(1L, p.SmallCorrections);
            Assert.AreEqual(0.05f, p.LastCorrectionMeters, 1e-3f);
            Assert.GreaterOrEqual(p.MaxCorrectionMeters, 1.49f);
            Assert.AreEqual(-0.05f, p.VisOffX, 1e-3f);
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
        public void FollowHandoffOffsetsClampAtHalfMeter()
        {
            var p = NewPredictor();
            p.Resync(MakeSnap(100, 0f, 5f, 0f, 0f), 100);

            // 准备一个非零 VisOff
            p.OnExitFollowHandoff(p.X - 0.2f, p.Z + 0.1f);
            Assert.AreEqual(-0.2f, p.VisOffX, 1e-5f);
            Assert.AreEqual(0.1f, p.VisOffZ, 1e-5f);
            Assert.AreEqual(0f, p.FollowOffX);

            // 进入 Follow 交接：|old-new| = 0.3 < 0.5 → FollowOff 保留，VisOff 清零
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

            // |old-new| >= 0.5 → FollowOff 归零
            p.OnEnterFollowHandoff(10.6f, 20.0f, 10.0f, 20.0f);
            Assert.AreEqual(0f, p.FollowOffX);
            Assert.AreEqual(0f, p.FollowOffZ);

            // 退出 Follow 交接：以当前预测位置 X/Z 为基准；先进入 Follow 制造非零 FollowOff
            float curX = p.X, curZ = p.Z;
            p.OnEnterFollowHandoff(1.1f, 1.0f, 1.0f, 1.0f);
            Assert.AreEqual(0.1f, p.FollowOffX, 1e-5f);
            p.OnExitFollowHandoff(curX + 0.2f, curZ - 0.1f);
            Assert.AreEqual(0.2f, p.VisOffX, 1e-5f);
            Assert.AreEqual(-0.1f, p.VisOffZ, 1e-5f);
            Assert.AreEqual(0f, p.FollowOffX);
            Assert.AreEqual(0f, p.FollowOffZ);

            // |oldDisplay - 当前预测| >= 0.5 → VisOff 归零
            p.OnExitFollowHandoff(curX + 0.6f, curZ);
            Assert.AreEqual(0f, p.VisOffX);
            Assert.AreEqual(0f, p.VisOffZ);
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
    }
}
