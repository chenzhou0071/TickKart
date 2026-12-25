using System;
using NUnit.Framework;
using TickKart.Net;

namespace TickKart.Tests
{
    /// <summary>
    /// S4 Task 5：NetClock（纯 C#）EditMode 测试。
    /// 覆盖：首样本同步与默认 lead、EMA 收敛、&gt;1s 大跳不吸收、
    /// 线性推进/漂移估计（60s 满窗与不足 60s 折算）、lead 边界与下降防抖、Reset。
    /// </summary>
    public class NetClockTests
    {
        private const double TickDt = NetClock.TickDt;

        private static void RunFrames(NetClock c, int frames, double t0, uint tick0, float rtt,
            double extraPerFrameTotal = 0.0)
        {
            for (int k = 0; k <= frames; k++)
            {
                double extra = extraPerFrameTotal * ((double)k / frames);
                double now = t0 + k * TickDt + extra;
                c.OnSnapshot(tick0 + (uint)k, now, rtt);
            }
        }

        [Test]
        public void FirstSnapshotSyncsClockAndDefaultsLead()
        {
            var c = new NetClock();
            c.OnSnapshot(100, 10.0, 0f);

            Assert.IsTrue(c.Synced);
            Assert.AreEqual(10.0 - 100.0 / 30.0, c.OffsetSec, 1e-9);
            Assert.AreEqual(100.0 / 30.0, c.EstimatedServerTime(10.0), 1e-9);
            Assert.AreEqual(100u, c.EstimatedServerTick(10.0));
            Assert.AreEqual(0f, c.RttSec, 1e-9f);
            Assert.AreEqual(NetClock.LeadMin, c.LeadTicks);
            Assert.AreEqual(2, c.LeadTicks);
            Assert.AreEqual(102u, c.TargetPredTick(10.0));
            Assert.AreEqual(0f, c.DriftTicksPerMin, 1e-9f);
        }

        [Test]
        public void EmaConvergesTowardSteadyOffsetBias()
        {
            var c = new NetClock();
            c.OnSnapshot(100, 10.0, 0f);
            double offset0 = c.OffsetSec;

            // 同一 offset 目标 +0.2s：sample 相对当前 offset 的初始偏差都是 0.2s（≤1.0s 全程吸收）
            const double bias0 = 0.2;
            double now = 10.0 + bias0;
            double alpha = NetClock.OffsetEmaAlpha;
            double expectedBias = bias0;
            for (int n = 1; n <= 100; n++)
            {
                c.OnSnapshot(100, now, 0f);
                expectedBias *= 1.0 - alpha;
                Assert.AreEqual(offset0 + bias0 - expectedBias, c.OffsetSec, 1e-9, "iter " + n);
            }
            Assert.Less(Math.Abs(offset0 + bias0 - c.OffsetSec), 1e-5);
        }

        [Test]
        public void LargeOffsetJumpOverOneSecondIsNotAbsorbed()
        {
            var c = new NetClock();
            c.OnSnapshot(100, 10.0, 0f);
            double offset0 = c.OffsetSec;
            Assert.AreEqual(2, c.LeadTicks);

            // sample 比当前 offset 大 1.4s > 1.0s：本帧不吸收，但 RTT 与 lead 仍更新
            c.OnSnapshot(101, 10.0 + 1.5, 0.1f);
            Assert.AreEqual(offset0, c.OffsetSec, 1e-12);
            Assert.AreEqual(0.1f, c.RttSec, 1e-7f);
            Assert.AreEqual(3, c.LeadTicks);
        }

        [Test]
        public void ZeroDriftLinearSnapshotSequenceStaysAccurate()
        {
            var c = new NetClock();
            const double t0 = 100.0;
            const uint tick0 = 100;
            // 加 0.5ms 微小正向抖动，避免 60s 末 localNow 恰好落在整 tick 边界（浮点误差导致 floor 少 1）
            const double jitter = 0.0005;
            RunFrames(c, 1800, t0, tick0, 0f, jitter);

            double endNow = t0 + 1800.0 * TickDt + jitter;
            const uint expectedTick = tick0 + 1800;
            Assert.IsTrue(c.Synced);
            Assert.Less(Math.Abs(c.DriftTicksPerMin), 1f);
            Assert.Less(Math.Abs((double)c.EstimatedServerTick(endNow) - expectedTick), 1.0);
            Assert.AreEqual(2, c.LeadTicks);
            Assert.AreEqual(expectedTick + 2u, c.TargetPredTick(endNow));
        }

        [Test]
        public void LinearDriftOver60sIsEstimated()
        {
            var c = new NetClock();
            // 60s 内 offset 线性变化 D=0.01s → D / TickDt ≈ 0.3 ticks/min
            RunFrames(c, 1800, 100.0, 100, 0f, 0.01);
            Assert.AreEqual(0.3f, c.DriftTicksPerMin, 0.05f);
        }

        [Test]
        public void DriftShorterThan60sIsScaledToPerMinute()
        {
            var c = new NetClock();
            // 30s 内 offset 变化 0.005s → 0.005 / TickDt * 60 / 30 = 0.3 ticks/min
            RunFrames(c, 900, 100.0, 100, 0f, 0.005);
            Assert.AreEqual(0.3f, c.DriftTicksPerMin, 0.05f);
        }

        [Test]
        public void SingleSampleHasZeroDrift()
        {
            var c = new NetClock();
            c.OnSnapshot(100, 10.0, 0f);
            Assert.AreEqual(0f, c.DriftTicksPerMin);
        }

        [TestCase(0f, 2)]
        [TestCase(0.022f, 2)]
        [TestCase(0.043f, 2)]
        [TestCase(0.05f, 2)]
        [TestCase(0.0666f, 2)]
        [TestCase(0.0667f, 3)]
        [TestCase(0.08f, 3)]
        [TestCase(0.1f, 3)]
        [TestCase(0.15f, 4)]
        [TestCase(0.2f, 5)]
        [TestCase(0.25f, 5)]
        [TestCase(0.3f, 6)]
        [TestCase(0.35f, 7)]
        [TestCase(0.4f, 8)]
        [TestCase(1.0f, 8)]
        public void LeadMatchesRttBands(float rtt, int expectedLead)
        {
            var c = new NetClock();
            c.OnSnapshot(100, 10.0, rtt);
            Assert.AreEqual(rtt, c.RttSec, 1e-7f);
            Assert.AreEqual(expectedLead, c.LeadTicks);
        }

        [Test]
        public void LeadRisesImmediatelyAndDropsAfterOneSecondHold()
        {
            var c = new NetClock();
            c.OnSnapshot(100, 10.0, 0f);
            Assert.AreEqual(2, c.LeadTicks);

            c.OnSnapshot(101, 10.0 + TickDt, 0.1f);
            Assert.AreEqual(3, c.LeadTicks, "rise immediately");

            c.OnSnapshot(102, 10.5, 0f);   // target 2 < 3，开始计时
            Assert.AreEqual(3, c.LeadTicks);
            c.OnSnapshot(103, 10.9, 0f);   // 0.4s
            Assert.AreEqual(3, c.LeadTicks);
            c.OnSnapshot(104, 11.49, 0f);  // 0.99s
            Assert.AreEqual(3, c.LeadTicks);
            c.OnSnapshot(105, 11.5, 0f);   // 满 1.0s → 降到当前 target
            Assert.AreEqual(2, c.LeadTicks);
        }

        [Test]
        public void LeadDropTimerResetsWhenTargetRecovers()
        {
            var c = new NetClock();
            c.OnSnapshot(100, 10.0, 0.1f);
            Assert.AreEqual(3, c.LeadTicks);

            c.OnSnapshot(101, 10.5, 0f);   // 开始下降计时
            Assert.AreEqual(3, c.LeadTicks);
            c.OnSnapshot(102, 11.0, 0.1f); // target 回到当前 lead → 清计时
            Assert.AreEqual(3, c.LeadTicks);

            c.OnSnapshot(103, 11.6, 0f);   // 重新计时
            Assert.AreEqual(3, c.LeadTicks);
            c.OnSnapshot(104, 12.5, 0f);   // 0.9s
            Assert.AreEqual(3, c.LeadTicks);
            c.OnSnapshot(105, 12.65, 0f);  // 1.05s → 降
            Assert.AreEqual(2, c.LeadTicks);
        }

        [Test]
        public void LeadDropDuringPendingUsesCurrentTargetAtHoldExpiry()
        {
            var c = new NetClock();
            c.OnSnapshot(100, 10.0, 1.0f);
            Assert.AreEqual(8, c.LeadTicks);

            c.OnSnapshot(101, 10.5, 0.1f); // target 变为 3，仍 < 8
            Assert.AreEqual(8, c.LeadTicks);
            c.OnSnapshot(102, 11.6, 0.1f); // 满 1.0s → 生效的是当前 target 3（不是最早目标的 2）
            Assert.AreEqual(3, c.LeadTicks);
        }

        [Test]
        public void ResetClearsAllState()
        {
            var c = new NetClock();
            c.OnSnapshot(100, 10.0, 0.1f);
            c.OnSnapshot(101, 10.0 + TickDt + 0.006, 0.1f);
            Assert.IsTrue(c.Synced);
            Assert.AreNotEqual(0.0, c.OffsetSec);
            Assert.AreEqual(3, c.LeadTicks);

            c.Reset();
            Assert.IsFalse(c.Synced);
            Assert.AreEqual(0.0, c.OffsetSec);
            Assert.AreEqual(0f, c.RttSec);
            Assert.AreEqual(NetClock.LeadMin, c.LeadTicks);
            Assert.AreEqual(0f, c.DriftTicksPerMin);
            Assert.AreEqual(20.0, c.EstimatedServerTime(20.0), 1e-12);

            // Reset 后重新同步：首帧仍走直接吸收（不会与旧 offset 做 EMA）
            c.OnSnapshot(102, 30.0, 0f);
            Assert.IsTrue(c.Synced);
            Assert.AreEqual(30.0 - 102 * TickDt, c.OffsetSec, 1e-12);
        }
    }
}
