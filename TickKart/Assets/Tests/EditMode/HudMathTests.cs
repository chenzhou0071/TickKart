using NUnit.Framework;
using TickKart.Game;
using UnityEngine;

namespace TickKart.EditModeTests
{
    /// <summary>S2 HUD 纯计算/格式化（倒计时/剩余时间/圈数/速度表指针/用时/小地图坐标映射）EditMode 测试。</summary>
    public class HudMathTests
    {
        [Test]
        public void Countdown_RoundsUpAndShowsGo()
        {
            Assert.AreEqual("3", HudMath.FormatCountdown(2.4f));
            Assert.AreEqual("3", HudMath.FormatCountdown(3f));
            Assert.AreEqual("2", HudMath.FormatCountdown(1.9f));
            Assert.AreEqual("1", HudMath.FormatCountdown(0.1f));
            Assert.AreEqual("GO!", HudMath.FormatCountdown(0f));
            Assert.AreEqual("GO!", HudMath.FormatCountdown(-1f));
        }

        [Test]
        public void RemainingTime_UsesLatestSnapshotTickAndFormatsMmSs()
        {
            Assert.AreEqual(230f, HudMath.RemainingSeconds(300, 240f), 1e-4f);
            Assert.AreEqual(0f, HudMath.RemainingSeconds(100000, 240f), 1e-4f);
            Assert.AreEqual("03:50", HudMath.FormatRemaining(230f));
            Assert.AreEqual("00:10", HudMath.FormatRemaining(9.2f));
            Assert.AreEqual("00:00", HudMath.FormatRemaining(0f));
            Assert.AreEqual("00:00", HudMath.FormatRemaining(-3f));
        }

        [Test]
        public void LapDisplay_ClampsToTotalLaps()
        {
            Assert.AreEqual(1, HudMath.LapDisplay(0));
            Assert.AreEqual(2, HudMath.LapDisplay(1));
            Assert.AreEqual(2, HudMath.LapDisplay(2));
            Assert.AreEqual(2, HudMath.LapDisplay(9));
        }

        [Test]
        public void SpeedAndReverse_MapToNeedleAngle()
        {
            Assert.AreEqual(21.6f, HudMath.SpeedKmh(-6f), 1e-3f);
            Assert.IsTrue(HudMath.IsReverse(-6f));
            Assert.IsFalse(HudMath.IsReverse(0f));
            Assert.AreEqual(-135f, HudMath.NeedleAngleDeg(0f), 1e-3f);
            Assert.AreEqual(59.4f, HudMath.NeedleAngleDeg(30f), 1e-2f); // 108 km/h → -135 + 270*0.72
            Assert.AreEqual(135f, HudMath.NeedleAngleDeg(50f), 1e-3f);  // 180 km/h 封顶 150
            Assert.AreEqual(-135f, HudMath.NeedleAngleDeg(-5f), 1e-3f); // 倒车指 0
        }

        [Test]
        public void ChargeRatio_MapsDriftChargeByteToUnitRange()
        {
            Assert.AreEqual(0f, HudMath.ChargeRatio(0), 1e-5f);
            Assert.AreEqual(128f / 255f, HudMath.ChargeRatio(128), 1e-5f);
            Assert.AreEqual(1f, HudMath.ChargeRatio(255), 1e-5f);
        }

        [Test]
        public void RaceTime_FormatsTenthsTruncated()
        {
            Assert.AreEqual("00:00.0", HudMath.FormatRaceTime(0));
            Assert.AreEqual("01:23.4", HudMath.FormatRaceTime(83450));
            Assert.AreEqual("01:00.0", HudMath.FormatRaceTime(60000));
            Assert.AreEqual("00:59.9", HudMath.FormatRaceTime(59999));
            Assert.AreEqual("00:00.0", HudMath.FormatRaceTime(-5));
        }

        [Test]
        public void ItemDisplayName_MapsKnownItemsAndDefaultsToEmpty()
        {
            Assert.AreEqual("", HudMath.ItemDisplayName(0));
            Assert.AreEqual("加速", HudMath.ItemDisplayName(1));
            Assert.AreEqual("追踪导弹", HudMath.ItemDisplayName(2));
            Assert.AreEqual("香蕉", HudMath.ItemDisplayName(3));
            Assert.AreEqual("", HudMath.ItemDisplayName(4));
            Assert.AreEqual("", HudMath.ItemDisplayName(255));
        }

        [Test]
        public void WorldToMap_CentersAndPreservesAspect()
        {
            var panel = new Rect(0f, 0f, 200f, 200f);
            // 正方形范围：X 向右、Z 向上（屏幕 Y 向下），四周留白 10px
            Vector2 a = HudMath.WorldToMap(0f, 0f, 0f, 100f, 0f, 100f, panel, 10f);
            Assert.AreEqual(10f, a.x, 1e-3f);
            Assert.AreEqual(190f, a.y, 1e-3f);
            Vector2 b = HudMath.WorldToMap(50f, 50f, 0f, 100f, 0f, 100f, panel, 10f);
            Assert.AreEqual(100f, b.x, 1e-3f);
            Assert.AreEqual(100f, b.y, 1e-3f);

            // 非正方形范围（200×100）按较小比例等比缩放并居中，不拉伸变形
            Vector2 c = HudMath.WorldToMap(200f, 100f, 0f, 200f, 0f, 100f, panel, 10f);
            Assert.AreEqual(190f, c.x, 1e-3f);
            Assert.AreEqual(55f, c.y, 1e-3f);
            Vector2 d = HudMath.WorldToMap(0f, 0f, 0f, 200f, 0f, 100f, panel, 10f);
            Assert.AreEqual(10f, d.x, 1e-3f);
            Assert.AreEqual(145f, d.y, 1e-3f);
        }
    }
}
