using NUnit.Framework;
using TickKart.Game;
using UnityEngine;

namespace TickKart.EditModeTests
{
    /// <summary>S2 LocalInput.SetDrive / QuantizeByte 量化与截断测试（与键盘轮询同一公式）。</summary>
    public class LocalInputTests
    {
        [Test]
        public void SetDrive_QuantizesAndClamps()
        {
            var inp = new LocalInput();
            inp.SetDrive(-1f, 0.2f, 0.4f, 3);
            Assert.AreEqual(-127, inp.Steer);
            Assert.AreEqual(51, inp.Throttle);
            Assert.AreEqual(102, inp.Brake);
            Assert.AreEqual(3, inp.Buttons);

            inp.SetDrive(2f, -1f, 2f);
            Assert.AreEqual(127, inp.Steer);
            Assert.AreEqual(0, inp.Throttle);
            Assert.AreEqual(255, inp.Brake);
            Assert.AreEqual(0, inp.Buttons);

            inp.Reset();
            Assert.AreEqual(0, inp.Steer);
            Assert.AreEqual(0, inp.Throttle);
            Assert.AreEqual(0, inp.Brake);
            Assert.AreEqual(0, inp.Buttons);
        }

        [Test]
        public void SetDrive_MatchesKeyboardQuantizationFormula()
        {
            var inp = new LocalInput();
            inp.SetDrive(0.5f, 0.5f, 0.25f, 2);
            Assert.AreEqual(LocalInput.QuantizeSteer(0.5f), inp.Steer);
            Assert.AreEqual((byte)Mathf.Clamp(Mathf.RoundToInt(0.5f * 255f), 0, 255), inp.Throttle);
            Assert.AreEqual((byte)Mathf.Clamp(Mathf.RoundToInt(0.25f * 255f), 0, 255), inp.Brake);
            Assert.AreEqual(2, inp.Buttons);
            Assert.AreEqual(128, inp.Throttle); // 0.5*255=127.5 → RoundToInt=128
            Assert.AreEqual(64, inp.Brake);     // 0.25*255=63.75 → 64

            Assert.AreEqual(0, LocalInput.QuantizeByte(-0.5f));
            Assert.AreEqual(255, LocalInput.QuantizeByte(1.5f));
            Assert.AreEqual(128, LocalInput.QuantizeByte(0.5f));
        }
    }
}
