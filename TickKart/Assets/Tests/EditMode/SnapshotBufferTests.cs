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
    }
}
