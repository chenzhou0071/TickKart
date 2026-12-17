using NUnit.Framework;
using TickKart.Game;
using UnityEngine;

namespace TickKart.EditModeTests
{
    /// <summary>
    /// S2 车辆视图（BlueFlash 卡丁车模型）EditMode 测试：
    /// 4 个 slot 均加载对应配色模型且含 4 个独立车轮；车轮按 speed / 滚动半径绕本地 X 轴旋转。
    /// </summary>
    public class KartViewTests
    {
        [Test]
        public void Create_LoadsBlueFlashModelWithFourWheelsForAllSlots()
        {
            for (byte slot = 0; slot < 4; slot++)
            {
                KartView v = KartView.Create(slot, slot == 1, Color.white);
                try
                {
                    Assert.IsTrue(v.UsingModel, "slot " + slot + " should load BlueFlash model");
                    Assert.IsNotNull(v.transform.Find("Wheel_FL"), "slot " + slot + " Wheel_FL");
                    Assert.IsNotNull(v.transform.Find("Wheel_FR"), "slot " + slot + " Wheel_FR");
                    Assert.IsNotNull(v.transform.Find("Wheel_RL"), "slot " + slot + " Wheel_RL");
                    Assert.IsNotNull(v.transform.Find("Wheel_RR"), "slot " + slot + " Wheel_RR");
                    // Unity 左手系导入后左前轮在 -X、前轮在 +Z（车头朝 +Z）
                    Assert.Less(v.transform.Find("Wheel_FL").localPosition.x, 0f, "Wheel_FL at -X");
                    Assert.Greater(v.transform.Find("Wheel_FL").localPosition.z, 0f, "front wheel at +Z");
                    Assert.AreEqual(0, v.GetComponentsInChildren<Collider>(true).Length, "model must have no colliders");
                }
                finally
                {
                    Object.DestroyImmediate(v.gameObject);
                }
            }
            Assert.AreEqual("Kart_Red", KartView.PrefabName(0));
            Assert.AreEqual("Kart_Blue", KartView.PrefabName(1));
            Assert.AreEqual("Kart_Green", KartView.PrefabName(2));
            Assert.AreEqual("Kart_Yellow", KartView.PrefabName(3));
            Assert.AreEqual("Kart_Red", KartView.PrefabName(4));
        }

        [Test]
        public void AdvanceWheels_RotatesAroundLocalXBySpeedOverRadius()
        {
            KartView v = KartView.Create(0, true, Color.white);
            try
            {
                Assert.IsTrue(v.UsingModel, "slot 0 should load BlueFlash model");
                Transform fl = v.transform.Find("Wheel_FL");
                Transform rl = v.transform.Find("Wheel_RL");

                // 前进：绕本地 +X 正转（轮顶向 +Z 车头方向滚动）
                v.AdvanceWheels(10f, 0.01f);
                float frontDeg = 10f * 0.01f / KartView.FrontWheelRadius * Mathf.Rad2Deg;
                float rearDeg = 10f * 0.01f / KartView.RearWheelRadius * Mathf.Rad2Deg;
                Assert.AreEqual(frontDeg, fl.localEulerAngles.x, 0.05f, "front wheel angle");
                Assert.AreEqual(rearDeg, rl.localEulerAngles.x, 0.05f, "rear wheel angle");

                // 倒车：speed < 0 反转（累乘后回到 0 附近）
                v.AdvanceWheels(-10f, 0.01f);
                Assert.AreEqual(0f, Mathf.DeltaAngle(0f, fl.localEulerAngles.x), 0.05f, "reverse spin returns to 0");

                // Apply 同步位姿/朝向与速度字段（EditMode 下 Time.deltaTime=0，不驱动轮子）
                v.Apply(1f, 0f, 2f, 0.5f, 10f, true);
                Assert.AreEqual(1f, v.transform.position.x, 1e-4f);
                Assert.AreEqual(2f, v.transform.position.z, 1e-4f);
                Assert.AreEqual(0.5f * Mathf.Rad2Deg, v.transform.eulerAngles.y, 1e-2f);
                Assert.AreEqual(10f, v.LastSpeed, 1e-4f);
                Assert.IsTrue(v.Extrapolated);
            }
            finally
            {
                Object.DestroyImmediate(v.gameObject);
            }
        }
    }
}
