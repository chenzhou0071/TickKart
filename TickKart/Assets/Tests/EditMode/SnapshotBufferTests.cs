using NUnit.Framework;
using TickKart.Interp;
using TickKart.Net;

namespace TickKart.EditModeTests
{
    public class SnapshotBufferTests
    {
        private static Protocol.KartState Kart(byte id, float x, float z, float yaw, float speed, byte item = 0)
        {
            return new Protocol.KartState
            {
                Id = id, X = x, Y = 0f, Z = z, Yaw = yaw, Speed = speed, LastInputTick = 1, Item = item,
            };
        }

        // 两帧之间按渲染时间（服务器估计 − 100ms）线性插值
        [Test]
        public void SampleLerpsPositionAndShortestArcYaw()
        {
            var buf = new SnapshotBuffer();
            const float rtt = 0.04f;
            // tick 1: serverTime = 1/30；tick 4: serverTime = 4/30（间隔 0.1s）
            buf.Push(1, new[] { Kart(0, 0f, 0f, 0f, 30f) }, 1.0, rtt);
            // yaw 350° 与 0° 等价，测试最短弧（0° → 350° 应走 −10° 而不是 +350°）
            buf.Push(4, new[] { Kart(0, 3f, 0f, 350f * UnityEngine.Mathf.Deg2Rad, 30f) }, 1.1, rtt);

            var sampled = new SnapshotBuffer.SampledKart[4];
            // 本地 1.15s：sample offset = 1.0 - 0.02 - 1/30；中间第二帧样本相等 → offset 不变
            // renderTime = 1.15 - (1.0 - 0.02 - 1/30) - 0.1 = 0.103333 = tick1 + 0.7 * 0.1
            int n = buf.Sample(1.15, sampled);
            Assert.AreEqual(1, n);
            Assert.AreEqual(2.1f, sampled[0].X, 1e-4f);
            Assert.AreEqual(0f, sampled[0].Z, 1e-4f);
            // 0° → 350° 最短弧 = −10°，t=0.7 → −7°（而不是 +245°）
            Assert.AreEqual(-7f, sampled[0].Yaw * UnityEngine.Mathf.Rad2Deg, 1e-2f);
            Assert.IsFalse(sampled[0].Extrapolated);
            Assert.IsFalse(buf.NetworkWarning);
        }

        // 超出最新帧 ≤100ms 按速度/朝向线性外推
        [Test]
        public void SampleExtrapolatesWithin100ms()
        {
            var buf = new SnapshotBuffer();
            const float rtt = 0.04f;
            buf.Push(10, new[] { Kart(0, 0f, 0f, 0f, 30f) }, 1.0, rtt);
            // offset = 1.0 - 0.02 - 10/30 = 0.646667；renderTime(1.1) = 1.1 - offset - 0.1 = 0.353333
            // gap = 0.353333 - 0.333333 = 0.02s → z = 30 * 0.02 = 0.6
            var sampled = new SnapshotBuffer.SampledKart[4];
            int n = buf.Sample(1.1, sampled);
            Assert.AreEqual(1, n);
            Assert.AreEqual(0.6f, sampled[0].Z, 1e-3f);
            Assert.IsTrue(sampled[0].Extrapolated);
            Assert.IsFalse(buf.NetworkWarning);
        }

        // 缺口 >100ms：定格在最后快照并置网络警告
        [Test]
        public void SampleFreezesAndWarnsBeyond100ms()
        {
            var buf = new SnapshotBuffer();
            buf.Push(10, new[] { Kart(0, 5f, 7f, 0f, 30f) }, 1.0, 0.04f);
            var sampled = new SnapshotBuffer.SampledKart[4];
            // renderTime(1.25) 缺口 0.17s > 0.1s
            buf.Sample(1.25, sampled);
            Assert.AreEqual(5f, sampled[0].X, 1e-4f);
            Assert.AreEqual(7f, sampled[0].Z, 1e-4f);
            Assert.IsTrue(sampled[0].Extrapolated);
            Assert.IsTrue(buf.NetworkWarning);
        }

        // 乱序/重复 tick 被拒绝；渲染时间早于最早帧时用最早帧定格
        [Test]
        public void RejectsOldTicksAndClampsBeforeFirst()
        {
            var buf = new SnapshotBuffer();
            Assert.IsTrue(buf.Push(5, new[] { Kart(0, 1f, 2f, 0f, 0f, 7) }, 1.0, 0.04f));
            Assert.IsFalse(buf.Push(5, new[] { Kart(0, 9f, 9f, 0f, 0f) }, 1.0, 0.04f));
            Assert.IsFalse(buf.Push(4, new[] { Kart(0, 9f, 9f, 0f, 0f) }, 1.0, 0.04f));
            Assert.AreEqual(2, buf.Rejected);
            Assert.AreEqual(1, buf.Count);

            var sampled = new SnapshotBuffer.SampledKart[4];
            int n = buf.Sample(1.0, sampled); // 刚开赛渲染时间早于首帧
            Assert.AreEqual(1, n);
            Assert.AreEqual(1f, sampled[0].X, 1e-4f);
            Assert.AreEqual(2f, sampled[0].Z, 1e-4f);
            Assert.AreEqual(7, sampled[0].Item); // 单帧定格分支取该帧 Item
        }

        // S2：插值帧的离散字段取较早帧 a（避免名次/圈数随插值跳变）
        [Test]
        public void SampleCarriesDiscreteFieldsFromEarlierFrame()
        {
            var buf = new SnapshotBuffer();
            const float rtt = 0.04f;
            buf.Push(1, new[]
            {
                new Protocol.KartState
                {
                    Id = 0, X = 0f, Y = 0f, Z = 0f, Yaw = 0f, Speed = 30f, LastInputTick = 11,
                    LapsDone = 1, Rank = 2, DriftState = 1, Flags = 5, DriftCharge = 96, Item = 2,
                }
            }, 1.0, rtt);
            buf.Push(4, new[]
            {
                new Protocol.KartState
                {
                    Id = 0, X = 3f, Y = 0f, Z = 0f, Yaw = 0f, Speed = 30f, LastInputTick = 14,
                    LapsDone = 2, Rank = 1, DriftState = 2, Flags = 6, DriftCharge = 200, Item = 0,
                }
            }, 1.1, rtt);

            var sampled = new SnapshotBuffer.SampledKart[4];
            int n = buf.Sample(1.15, sampled); // 与 SampleLerpsPositionAndShortestArcYaw 同一渲染时刻，t=0.7
            Assert.AreEqual(1, n);
            Assert.AreEqual(2.1f, sampled[0].X, 1e-4f);
            Assert.AreEqual(11u, sampled[0].LastInputTick);
            Assert.AreEqual(1, sampled[0].LapsDone);
            Assert.AreEqual(2, sampled[0].Rank);
            Assert.AreEqual(1, sampled[0].DriftState);
            Assert.AreEqual(5, sampled[0].Flags);
            Assert.AreEqual(96, sampled[0].DriftCharge);
            Assert.AreEqual(2, sampled[0].Item);
        }

        // S2：外推与定格帧取最新帧的离散字段
        [Test]
        public void ExtrapolatedAndFrozenKeepLatestDiscreteFields()
        {
            var buf = new SnapshotBuffer();
            buf.Push(10, new[]
            {
                new Protocol.KartState
                {
                    Id = 0, X = 5f, Y = 0f, Z = 7f, Yaw = 0f, Speed = 30f, LastInputTick = 40,
                    LapsDone = 2, Rank = 1, DriftState = 2, Flags = 3, DriftCharge = 77, Item = 3,
                }
            }, 1.0, 0.04f);

            var sampled = new SnapshotBuffer.SampledKart[4];
            buf.Sample(1.1, sampled); // ≤100ms 外推
            Assert.IsTrue(sampled[0].Extrapolated);
            Assert.AreEqual(40u, sampled[0].LastInputTick);
            Assert.AreEqual(2, sampled[0].LapsDone);
            Assert.AreEqual(1, sampled[0].Rank);
            Assert.AreEqual(2, sampled[0].DriftState);
            Assert.AreEqual(3, sampled[0].Flags);
            Assert.AreEqual(77, sampled[0].DriftCharge);
            Assert.AreEqual(3, sampled[0].Item);

            buf.Sample(1.25, sampled); // >100ms 定格
            Assert.IsTrue(buf.NetworkWarning);
            Assert.AreEqual(5f, sampled[0].X, 1e-4f);
            Assert.AreEqual(7f, sampled[0].Z, 1e-4f);
            Assert.AreEqual(2, sampled[0].LapsDone);
            Assert.AreEqual(3, sampled[0].Flags);
            Assert.AreEqual(77, sampled[0].DriftCharge);
            Assert.AreEqual(3, sampled[0].Item);
        }

        // ---------- Task 4：SampleServerTime（按绝对服务器时间采样，不改状态） ----------

        private static Protocol.KartState FullKart(byte id, float x, float z, float yaw, float speed,
            uint lastInputTick, byte laps, byte rank, byte driftState, byte flags, byte driftCharge, byte item)
        {
            return new Protocol.KartState
            {
                Id = id, X = x, Y = 0f, Z = z, Yaw = yaw, Speed = speed, LastInputTick = lastInputTick,
                LapsDone = laps, Rank = rank, DriftState = driftState, Flags = flags, DriftCharge = driftCharge,
                Item = item,
            };
        }

        [Test]
        public void SampleServerTimeInterpolatesMidpointAndUsesEarlierDiscreteFields()
        {
            var buf = new SnapshotBuffer();
            const float rtt = 0.04f;
            // tick 1 serverTime = 1/30；tick 4 serverTime = 4/30
            buf.Push(1, new[]
            {
                FullKart(0, 0f, 0f, 0f, 30f, 11, 1, 2, 1, 5, 96, 2),
            }, 1.0, rtt);
            buf.Push(4, new[]
            {
                FullKart(0, 3f, 0f, 350f * UnityEngine.Mathf.Deg2Rad, 30f, 14, 2, 1, 2, 6, 200, 0),
            }, 1.1, rtt);

            var sampled = new SnapshotBuffer.SampledKart[4];
            int n = buf.SampleServerTime(2.5 / 30.0, sampled); // 两帧中点，t = 0.5
            Assert.AreEqual(1, n);
            Assert.AreEqual(1.5f, sampled[0].X, 1e-4f);
            Assert.AreEqual(0f, sampled[0].Z, 1e-4f);
            Assert.AreEqual(-5f, sampled[0].Yaw * UnityEngine.Mathf.Rad2Deg, 1e-2f); // 0°→350° 最短弧 -10° 的一半
            Assert.IsFalse(sampled[0].Extrapolated);
            Assert.AreEqual(11u, sampled[0].LastInputTick);
            Assert.AreEqual(1, sampled[0].LapsDone);
            Assert.AreEqual(2, sampled[0].Rank);
            Assert.AreEqual(1, sampled[0].DriftState);
            Assert.AreEqual(5, sampled[0].Flags);
            Assert.AreEqual(96, sampled[0].DriftCharge);
            Assert.AreEqual(2, sampled[0].Item);
        }

        [Test]
        public void SampleServerTimeClampsBeforeEarliest()
        {
            var buf = new SnapshotBuffer();
            buf.Push(5, new[]
            {
                FullKart(0, 1f, 2f, 0.5f, 10f, 7, 0, 1, 0, 0, 0, 7),
            }, 1.0, 0.04f);

            var sampled = new SnapshotBuffer.SampledKart[4];
            int n = buf.SampleServerTime(0.0, sampled); // 早于 5/30
            Assert.AreEqual(1, n);
            Assert.AreEqual(1f, sampled[0].X, 1e-4f);
            Assert.AreEqual(2f, sampled[0].Z, 1e-4f);
            Assert.AreEqual(0.5f, sampled[0].Yaw, 1e-6f);
            Assert.AreEqual(10f, sampled[0].Speed, 1e-6f);
            Assert.AreEqual(7, sampled[0].Item);
            Assert.IsFalse(sampled[0].Extrapolated);
        }

        [Test]
        public void SampleServerTimeExtrapolatesWithin100msThenFreezes()
        {
            var buf = new SnapshotBuffer();
            buf.Push(10, new[] { Kart(0, 5f, 7f, 0f, 30f) }, 1.0, 0.04f);
            double latest = 10.0 / 30.0;
            var sampled = new SnapshotBuffer.SampledKart[4];

            int n = buf.SampleServerTime(latest + 0.02, sampled); // ≤0.1s 外推
            Assert.AreEqual(1, n);
            Assert.AreEqual(5f, sampled[0].X, 1e-4f);
            Assert.AreEqual(7f + 30f * 0.02f, sampled[0].Z, 1e-3f);
            Assert.IsTrue(sampled[0].Extrapolated);
            Assert.IsFalse(buf.NetworkWarning);
            Assert.AreEqual(0.0, buf.LastRenderTime);

            n = buf.SampleServerTime(latest + 0.17, sampled); // >0.1s 定格最新（不置 warning）
            Assert.AreEqual(1, n);
            Assert.AreEqual(5f, sampled[0].X, 1e-4f);
            Assert.AreEqual(7f, sampled[0].Z, 1e-4f);
            Assert.IsTrue(sampled[0].Extrapolated);
            Assert.IsFalse(buf.NetworkWarning);
            Assert.AreEqual(0.0, buf.LastRenderTime);
        }

        [Test]
        public void SampleServerTimeLeavesStateUntouchedWhenEmptyOrSampling()
        {
            var sampled = new SnapshotBuffer.SampledKart[4];

            // 空缓冲：返回 0，不置 warning、不改 LastRenderTime
            var empty = new SnapshotBuffer();
            Assert.AreEqual(0, empty.SampleServerTime(1.0, sampled));
            Assert.IsFalse(empty.NetworkWarning);
            Assert.AreEqual(0.0, empty.LastRenderTime);

            // 空缓冲已带 warning：SampleServerTime 不清除也不改动
            empty.Sample(1.0, sampled);
            Assert.IsTrue(empty.NetworkWarning);
            Assert.AreEqual(0.0, empty.LastRenderTime);
            Assert.AreEqual(0, empty.SampleServerTime(1.0, sampled));
            Assert.IsTrue(empty.NetworkWarning);
            Assert.AreEqual(0.0, empty.LastRenderTime);

            // 有数据：Sample 写入 LastRenderTime/NetworkWarning 后，SampleServerTime 不改它们
            var buf = new SnapshotBuffer();
            buf.Push(10, new[] { Kart(0, 0f, 0f, 0f, 30f) }, 1.0, 0.04f);
            buf.Sample(1.2, sampled); // renderTime 超出最新帧 >0.1s → NetworkWarning=true
            double lastRender = buf.LastRenderTime;
            bool warning = buf.NetworkWarning;
            Assert.IsTrue(warning);
            Assert.Greater(lastRender, 0.0);

            Assert.AreEqual(1, buf.SampleServerTime(10.0 / 30.0 + 0.5, sampled));
            Assert.AreEqual(warning, buf.NetworkWarning);
            Assert.AreEqual(lastRender, buf.LastRenderTime);
        }

        // ---------- 运动学差分 / 外推上限 / CopyLatestKinematics ----------

        // 两帧差分估计世界速度与角速度（含漂移滑角）；外推用差分速度并按角速度做圆弧近似
        [Test]
        public void ExtrapolatesWithDifferentialKinematicsAndYawRate()
        {
            var buf = new SnapshotBuffer();
            const float rtt = 0.04f;
            buf.Push(10, new[] { Kart(0, 0f, 0f, 0f, 30f) }, 1.0, rtt);
            // dt = 1/30s：Vx = 1/(1/30) = 30，Vz = 0.5/(1/30) = 15，YawRate = 0.1/(1/30) = 3
            buf.Push(11, new[] { Kart(0, 1f, 0.5f, 0.1f, 30f) }, 1.0 + 1f / 30f, rtt);

            var sampled = new SnapshotBuffer.SampledKart[4];
            int n = buf.SampleServerTime(11.0 / 30.0 + 0.05, sampled,
                SnapshotBuffer.PredictionExtrapolateSec, out bool freezeBeyond);
            Assert.AreEqual(1, n);
            Assert.IsFalse(freezeBeyond);
            Assert.IsTrue(sampled[0].Extrapolated);
            float c = UnityEngine.Mathf.Cos(0.075f);
            float s = UnityEngine.Mathf.Sin(0.075f);
            Assert.AreEqual(1f + (30f * c + 15f * s) * 0.05f, sampled[0].X, 1e-3f);
            Assert.AreEqual(0.5f + (15f * c - 30f * s) * 0.05f, sampled[0].Z, 1e-3f);
            Assert.AreEqual(0.25f, sampled[0].Yaw, 1e-4f);
            Assert.AreEqual(30f, sampled[0].Vx, 1e-3f);
            Assert.AreEqual(15f, sampled[0].Vz, 1e-3f);
            Assert.AreEqual(3f, sampled[0].YawRate, 1e-3f);

            // 插值帧携带两帧运动学的线性插值（首帧无前帧 → 回退 yaw×speed = (0,30,0)）
            n = buf.SampleServerTime(10.5 / 30.0, sampled);
            Assert.AreEqual(1, n);
            Assert.IsFalse(sampled[0].Extrapolated);
            Assert.AreEqual(15f, sampled[0].Vx, 1e-3f);
            Assert.AreEqual(22.5f, sampled[0].Vz, 1e-3f);
            Assert.AreEqual(1.5f, sampled[0].YawRate, 1e-3f);
        }

        // 间隔过大或隐藏帧不做差分，回退朝向×速度（YawRate=0）
        [Test]
        public void FallsBackToYawSpeedWhenGapTooLargeOrHidden()
        {
            var buf = new SnapshotBuffer();
            const float rtt = 0.04f;
            buf.Push(10, new[] { Kart(0, 0f, 0f, 0f, 30f) }, 1.0, rtt);
            // 间隔 10 tick > KinMaxGapTicks(6) → 回退 yaw×speed
            buf.Push(20, new[] { Kart(0, 1f, 1f, 0.5f, 20f) }, 1.5, rtt);
            var sampled = new SnapshotBuffer.SampledKart[4];
            buf.SampleServerTime(20.0 / 30.0 + 0.1, sampled, SnapshotBuffer.PredictionExtrapolateSec);
            float vx = UnityEngine.Mathf.Sin(0.5f) * 20f;
            float vz = UnityEngine.Mathf.Cos(0.5f) * 20f;
            Assert.AreEqual(vx, sampled[0].Vx, 1e-3f);
            Assert.AreEqual(vz, sampled[0].Vz, 1e-3f);
            Assert.AreEqual(0f, sampled[0].YawRate);
            Assert.AreEqual(1f + vx * 0.1f, sampled[0].X, 1e-3f);
            Assert.AreEqual(1f + vz * 0.1f, sampled[0].Z, 1e-3f);
            Assert.AreEqual(0.5f, sampled[0].Yaw, 1e-5f);

            // 当前帧隐藏（0x08）→ 回退
            var hidden = Kart(0, 2f, 2f, 1f, 10f);
            hidden.Flags = 0x08;
            buf.Push(21, new[] { hidden }, 1.5333, rtt);
            buf.SampleServerTime(21.0 / 30.0 + 0.05, sampled, SnapshotBuffer.PredictionExtrapolateSec);
            float hvx = UnityEngine.Mathf.Sin(1f) * 10f;
            float hvz = UnityEngine.Mathf.Cos(1f) * 10f;
            Assert.AreEqual(hvx, sampled[0].Vx, 1e-3f);
            Assert.AreEqual(hvz, sampled[0].Vz, 1e-3f);
            Assert.AreEqual(0f, sampled[0].YawRate);
            Assert.AreEqual(2f + hvx * 0.05f, sampled[0].X, 1e-3f);
            Assert.AreEqual(2f + hvz * 0.05f, sampled[0].Z, 1e-3f);

            // 前一帧隐藏 → 同样回退
            var visible = Kart(0, 3f, 3f, 1.2f, 10f);
            buf.Push(22, new[] { visible }, 1.5667, rtt);
            buf.SampleServerTime(22.0 / 30.0 + 0.05, sampled, SnapshotBuffer.PredictionExtrapolateSec);
            Assert.AreEqual(UnityEngine.Mathf.Sin(1.2f) * 10f, sampled[0].Vx, 1e-3f);
            Assert.AreEqual(UnityEngine.Mathf.Cos(1.2f) * 10f, sampled[0].Vz, 1e-3f);
            Assert.AreEqual(0f, sampled[0].YawRate);
        }

        // CopyLatestKinematics：按 id 复制最新帧运动学，缺失槽位 Valid=false 并清旧值
        [Test]
        public void CopyLatestKinematicsCopiesByIdAndClearsStaleSlots()
        {
            var buf = new SnapshotBuffer();
            const float rtt = 0.04f;
            buf.Push(10, new[] { Kart(0, 0f, 0f, 0f, 30f) }, 1.0, rtt);
            buf.Push(11, new[]
            {
                Kart(0, 1f, 0.5f, 0.1f, 30f),
                Kart(2, 3f, 3f, 0.2f, 10f),
            }, 1.0 + 1f / 30f, rtt);

            var kin = new SnapshotBuffer.KartKin[SnapshotBuffer.MaxKarts];
            kin[5] = new SnapshotBuffer.KartKin { Vx = 99f, Vz = 99f, YawRate = 9f, Valid = true };
            Assert.IsTrue(buf.CopyLatestKinematics(kin));
            // id0：与上一帧差分 → Vx=30, Vz=15, YawRate=3
            Assert.IsTrue(kin[0].Valid);
            Assert.AreEqual(30f, kin[0].Vx, 1e-3f);
            Assert.AreEqual(15f, kin[0].Vz, 1e-3f);
            Assert.AreEqual(3f, kin[0].YawRate, 1e-3f);
            // id1：最新帧不存在 → 无效
            Assert.IsFalse(kin[1].Valid);
            // id2：上一帧不存在 → 回退 yaw×speed（Valid=true）
            Assert.IsTrue(kin[2].Valid);
            Assert.AreEqual(UnityEngine.Mathf.Sin(0.2f) * 10f, kin[2].Vx, 1e-3f);
            Assert.AreEqual(UnityEngine.Mathf.Cos(0.2f) * 10f, kin[2].Vz, 1e-3f);
            Assert.AreEqual(0f, kin[2].YawRate, 1e-5f);
            // 旧值被清除
            Assert.IsFalse(kin[5].Valid);
            Assert.AreEqual(0f, kin[5].Vx);

            // 空缓冲返回 false
            var empty = new SnapshotBuffer();
            Assert.IsFalse(empty.CopyLatestKinematics(kin));
        }

        // 自定义外推上限与 freezeBeyond（预测/Follow 路径传 PredictionExtrapolateSec=0.4s）
        [Test]
        public void SampleServerTimeRespectsCustomExtrapolationCapAndReportsFreeze()
        {
            var buf = new SnapshotBuffer();
            buf.Push(10, new[] { Kart(0, 0f, 0f, 0f, 30f) }, 1.0, 0.04f);
            double latest = 10.0 / 30.0;
            var sampled = new SnapshotBuffer.SampledKart[4];

            // gap 0.2s：默认 0.1s 上限 → 定格（freezeBeyond=true，位置=最新帧）
            int n = buf.SampleServerTime(latest + 0.2, sampled, SnapshotBuffer.MaxExtrapolateSec, out bool freeze);
            Assert.AreEqual(1, n);
            Assert.IsTrue(freeze);
            Assert.AreEqual(0f, sampled[0].Z, 1e-4f);
            Assert.IsTrue(sampled[0].Extrapolated);
            Assert.IsFalse(buf.NetworkWarning);

            // 放宽到 0.4s → 正常外推 30*0.2=6m（freezeBeyond=false）
            n = buf.SampleServerTime(latest + 0.2, sampled, SnapshotBuffer.PredictionExtrapolateSec, out freeze);
            Assert.AreEqual(1, n);
            Assert.IsFalse(freeze);
            Assert.AreEqual(6f, sampled[0].Z, 1e-3f);
            Assert.IsTrue(sampled[0].Extrapolated);

            // gap 0.5s > 0.4s → 定格并置 freezeBeyond=true
            n = buf.SampleServerTime(latest + 0.5, sampled, SnapshotBuffer.PredictionExtrapolateSec, out freeze);
            Assert.AreEqual(1, n);
            Assert.IsTrue(freeze);
            Assert.AreEqual(0f, sampled[0].Z, 1e-4f);
            Assert.IsTrue(sampled[0].Extrapolated);

            // 空缓冲：返回 0 且 freezeBeyond=false
            var empty = new SnapshotBuffer();
            Assert.AreEqual(0, empty.SampleServerTime(latest + 0.2, sampled,
                SnapshotBuffer.PredictionExtrapolateSec, out freeze));
            Assert.IsFalse(freeze);
        }
    }
}
