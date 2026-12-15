using NUnit.Framework;
using TickKart.Interp;
using TickKart.Net;

namespace TickKart.EditModeTests
{
    public class SnapshotBufferTests
    {
        private static Protocol.KartState Kart(byte id, float x, float z, float yaw, float speed)
        {
            return new Protocol.KartState { Id = id, X = x, Y = 0f, Z = z, Yaw = yaw, Speed = speed, LastInputTick = 1 };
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
            Assert.IsTrue(buf.Push(5, new[] { Kart(0, 1f, 2f, 0f, 0f) }, 1.0, 0.04f));
            Assert.IsFalse(buf.Push(5, new[] { Kart(0, 9f, 9f, 0f, 0f) }, 1.0, 0.04f));
            Assert.IsFalse(buf.Push(4, new[] { Kart(0, 9f, 9f, 0f, 0f) }, 1.0, 0.04f));
            Assert.AreEqual(2, buf.Rejected);
            Assert.AreEqual(1, buf.Count);

            var sampled = new SnapshotBuffer.SampledKart[4];
            int n = buf.Sample(1.0, sampled); // 刚开赛渲染时间早于首帧
            Assert.AreEqual(1, n);
            Assert.AreEqual(1f, sampled[0].X, 1e-4f);
            Assert.AreEqual(2f, sampled[0].Z, 1e-4f);
        }
    }
}
