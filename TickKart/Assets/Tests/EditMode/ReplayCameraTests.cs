using NUnit.Framework;
using TickKart.Replay;
using UnityEngine;

namespace TickKart.Tests
{
    /// <summary>回放镜头控制器（跟车/自由视角状态机、反解 yaw/pitch、WASD 移动、鼠标转视角、跟车平滑）EditMode 测试。</summary>
    public class ReplayCameraTests
    {
        private static void AssertVec(Vector3 expected, Vector3 actual, float tol, string what)
        {
            Assert.AreEqual(expected.x, actual.x, tol, what + ".x");
            Assert.AreEqual(expected.y, actual.y, tol, what + ".y");
            Assert.AreEqual(expected.z, actual.z, tol, what + ".z");
        }

        [Test]
        public void ConstructorDefaults()
        {
            var cam = new ReplayCameraController(4, 60f);
            Assert.AreEqual(ReplayCameraMode.Follow, cam.Mode);
            Assert.AreEqual(0, cam.FollowSlot);
            Assert.AreEqual(0, cam.FreeReturnSlot);
            Assert.AreEqual(4, cam.KartCount);
            Assert.AreEqual(60f, cam.BaseFov);
            Assert.AreEqual(60f, cam.CurrentFov);
            Assert.AreEqual(ReplayCameraController.FollowDist, cam.CurrentDist);
            Assert.AreEqual(ReplayCameraController.FollowDist, 10f);
            Assert.AreEqual(ReplayCameraController.FollowBoostDist, 11.5f);
            Assert.AreEqual(ReplayCameraController.FollowHeight, 4.6f);
            Assert.AreEqual(ReplayCameraController.FreeMoveSpeed, 20f);
            Assert.AreEqual(ReplayCameraController.MouseSensitivity, 0.12f);
            Assert.AreEqual(ReplayCameraController.PitchLimit, 85f);
            Assert.AreEqual(ReplayCameraController.MinY, 0.5f);

            // kartCount < 1 统一为 1（StepFollow 防除零）
            var one = new ReplayCameraController(0, 60f);
            Assert.AreEqual(1, one.KartCount);
            one.StepFollow(1);
            Assert.AreEqual(0, one.FollowSlot);
            one.StepFollow(-1);
            Assert.AreEqual(0, one.FollowSlot);
        }

        [Test]
        public void StepFollowWrapsAndIgnoresZero()
        {
            var cam = new ReplayCameraController(4, 60f);
            cam.StepFollow(1);
            Assert.AreEqual(1, cam.FollowSlot);
            cam.StepFollow(1);
            Assert.AreEqual(2, cam.FollowSlot);
            cam.StepFollow(1);
            Assert.AreEqual(3, cam.FollowSlot);
            cam.StepFollow(1); // 3 → 0 回绕
            Assert.AreEqual(0, cam.FollowSlot);
            cam.StepFollow(-1); // 0 → 3 回绕（左键上一辆）
            Assert.AreEqual(3, cam.FollowSlot);
            cam.StepFollow(0); // 忽略
            Assert.AreEqual(3, cam.FollowSlot);
            cam.StepFollow(-1);
            Assert.AreEqual(2, cam.FollowSlot);
        }

        [Test]
        public void FinishedAwareFollowHelpersSkipAndAutoSwitch()
        {
            // StepFollowSkipping：跳过已完赛车循环，全部完赛保持原车，finished==null 等价 StepFollow
            var cam = new ReplayCameraController(4, 60f);
            bool[] finished = { false, true, false, true };
            cam.SelectSlot(0);
            cam.StepFollowSkipping(1, finished); // 0 → 1(完赛) → 2
            Assert.AreEqual(2, cam.FollowSlot);
            cam.StepFollowSkipping(1, finished); // 2 → 3(完赛) → 0
            Assert.AreEqual(0, cam.FollowSlot);
            cam.StepFollowSkipping(-1, finished); // 0 → 3(完赛) → 2
            Assert.AreEqual(2, cam.FollowSlot);
            cam.StepFollowSkipping(0, finished); // dir=0 忽略
            Assert.AreEqual(2, cam.FollowSlot);
            bool[] allFinished = { true, true, true, true };
            cam.StepFollowSkipping(1, allFinished);
            Assert.AreEqual(2, cam.FollowSlot);
            cam.StepFollowSkipping(1, null);
            Assert.AreEqual(3, cam.FollowSlot);

            // TrySelectSlot：越界/已完赛忽略；未完赛车正常选（自由视角下退出自由并跟随）
            Assert.IsFalse(cam.TrySelectSlot(1, finished));
            Assert.AreEqual(3, cam.FollowSlot);
            Assert.IsFalse(cam.TrySelectSlot(-1, finished));
            Assert.IsFalse(cam.TrySelectSlot(4, finished));
            cam.EnterFree(Vector3.zero, Vector3.forward);
            Assert.IsFalse(cam.TrySelectSlot(1, finished)); // 完赛车不可点，保持自由
            Assert.AreEqual(ReplayCameraMode.Free, cam.Mode);
            Assert.IsTrue(cam.TrySelectSlot(2, finished));
            Assert.AreEqual(ReplayCameraMode.Follow, cam.Mode);
            Assert.AreEqual(2, cam.FollowSlot);

            // EnsureFollowUnfinished：当前车完赛 → 切到名次最靠前的未完赛车（rank 小优先，0 视为最末）
            var cam2 = new ReplayCameraController(4, 60f);
            bool[] fin2 = { true, false, false, true };
            byte[] ranks = { 1, 3, 2, 4 };
            cam2.SelectSlot(0);
            Assert.IsTrue(cam2.EnsureFollowUnfinished(fin2, ranks));
            Assert.AreEqual(2, cam2.FollowSlot);
            Assert.IsFalse(cam2.EnsureFollowUnfinished(fin2, ranks)); // 已未完赛：不动
            Assert.AreEqual(2, cam2.FollowSlot);
            byte[] ranksZero = { 1, 0, 2, 4 }; // slot1 rank=0 视为最末，仍选 rank=2 的 slot2
            cam2.SelectSlot(1);
            bool[] fin3 = { true, true, false, true };
            Assert.IsTrue(cam2.EnsureFollowUnfinished(fin3, ranksZero));
            Assert.AreEqual(2, cam2.FollowSlot);
            // 全部完赛：保持不变并返回 false
            cam2.SelectSlot(0);
            Assert.IsFalse(cam2.EnsureFollowUnfinished(allFinished, ranks));
            Assert.AreEqual(0, cam2.FollowSlot);
            // 自由视角下不触发
            var cam3 = new ReplayCameraController(4, 60f);
            cam3.SelectSlot(0);
            cam3.EnterFree(Vector3.zero, Vector3.forward);
            Assert.IsFalse(cam3.EnsureFollowUnfinished(fin2, ranks));
            Assert.AreEqual(0, cam3.FollowSlot);
        }

        [Test]
        public void EnterFreeRecordsReturnSlotAndInverseRotation()
        {
            var cam = new ReplayCameraController(4, 60f);
            cam.SelectSlot(1);
            Vector3 camPos = new Vector3(5f, 6f, -10f);
            Vector3 camForward = Quaternion.Euler(-30f, 45f, 0f) * Vector3.forward;
            cam.EnterFree(camPos, camForward);
            Assert.AreEqual(ReplayCameraMode.Free, cam.Mode);
            Assert.AreEqual(1, cam.FreeReturnSlot);
            AssertVec(camPos, cam.FreePosition, 1e-4f, "FreePosition");
            Assert.AreEqual(45f, cam.FreeYaw, 1e-2f);
            // Unity Euler(pitch,yaw,0)*forward 的 y = -sin(pitch)；Euler(-30,45,0) 前向 y=+0.5 → 反解 FreePitch=-30
            Assert.AreEqual(-30f, cam.FreePitch, 1e-2f);
            Vector3 restored = cam.FreeRotation * Vector3.forward;
            Assert.Less(Vector3.Angle(restored, camForward.normalized), 0.01f, "无缝还原前向");

            // 已在 Free 时再次 EnterFree 忽略
            cam.EnterFree(new Vector3(99f, 99f, 99f), Vector3.right);
            Assert.AreEqual(1, cam.FreeReturnSlot);
            AssertVec(camPos, cam.FreePosition, 1e-4f, "FreePosition unchanged");
            Assert.AreEqual(45f, cam.FreeYaw, 1e-2f);
            Assert.AreEqual(-30f, cam.FreePitch, 1e-2f);

            // 零前向回退 Vector3.forward → yaw=0/pitch=0
            cam.ExitFreeToReturn();
            cam.EnterFree(Vector3.zero, Vector3.zero);
            Assert.AreEqual(ReplayCameraMode.Free, cam.Mode);
            Assert.AreEqual(0f, cam.FreeYaw, 1e-4f);
            Assert.AreEqual(0f, cam.FreePitch, 1e-4f);
            Assert.Less(Vector3.Angle(cam.FreeRotation * Vector3.forward, Vector3.forward), 0.01f);

            // 向上前向：f.y > 0 → FreePitch < 0；FreeRotation * forward 的 y 分量 > 0
            cam.ExitFreeToReturn();
            Vector3 upForward = new Vector3(0f, 1f, 1f).normalized;
            cam.EnterFree(Vector3.zero, upForward);
            Assert.Less(cam.FreePitch, 0f);
            Assert.AreEqual(-45f, cam.FreePitch, 1e-2f);
            Assert.Greater((cam.FreeRotation * Vector3.forward).y, 0f);
            Assert.Less(Vector3.Angle(cam.FreeRotation * Vector3.forward, upForward), 0.01f);
        }

        [Test]
        public void ExitFreeToReturnGoesBackToReturnSlot()
        {
            var cam = new ReplayCameraController(4, 60f);
            cam.SelectSlot(1);
            cam.EnterFree(Vector3.zero, Vector3.forward);
            Assert.AreEqual(ReplayCameraMode.Free, cam.Mode);
            cam.ExitFreeToReturn(); // 模拟左键
            Assert.AreEqual(ReplayCameraMode.Follow, cam.Mode);
            Assert.AreEqual(1, cam.FollowSlot);

            cam.EnterFree(Vector3.zero, Vector3.forward);
            cam.ExitFreeToReturn(); // 模拟右键：同一入口也回原车
            Assert.AreEqual(ReplayCameraMode.Follow, cam.Mode);
            Assert.AreEqual(1, cam.FollowSlot);

            // Follow 模式调用无副作用
            cam.SelectSlot(3);
            cam.ExitFreeToReturn();
            Assert.AreEqual(ReplayCameraMode.Follow, cam.Mode);
            Assert.AreEqual(3, cam.FollowSlot);
        }

        [Test]
        public void SelectSlotWorksInBothModesAndIgnoresOutOfRange()
        {
            var cam = new ReplayCameraController(4, 60f);
            cam.SelectSlot(2);
            Assert.AreEqual(2, cam.FollowSlot);
            cam.SelectSlot(-1);
            Assert.AreEqual(2, cam.FollowSlot);
            cam.SelectSlot(4);
            Assert.AreEqual(2, cam.FollowSlot);

            cam.EnterFree(Vector3.zero, Vector3.forward); // FreeReturnSlot=2
            cam.SelectSlot(3); // 自由视角下点列表：退出自由并直接跟随 3（不是回 2）
            Assert.AreEqual(ReplayCameraMode.Follow, cam.Mode);
            Assert.AreEqual(3, cam.FollowSlot);

            cam.EnterFree(Vector3.zero, Vector3.forward);
            cam.SelectSlot(99); // 越界忽略，仍保持 Free
            Assert.AreEqual(ReplayCameraMode.Free, cam.Mode);
            Assert.AreEqual(3, cam.FreeReturnSlot);
            cam.ExitFreeToReturn();
            Assert.AreEqual(3, cam.FollowSlot);
        }

        [Test]
        public void FreeMovementFollowsYawPitchAndClampsMinY()
        {
            // yaw=0 pitch=0：W → Z +20，S 反向；D → X +20，A 反向（Y 设高避开 MinY 影响）
            var cam = new ReplayCameraController(4, 60f);
            cam.EnterFree(new Vector3(0f, 10f, 0f), Vector3.forward);
            cam.MoveFree(1f, 1f, 0f, false, false);
            AssertVec(new Vector3(0f, 10f, 20f), cam.FreePosition, 1e-3f, "W");
            cam.MoveFree(1f, -1f, 0f, false, false);
            AssertVec(new Vector3(0f, 10f, 0f), cam.FreePosition, 1e-3f, "S");
            cam.MoveFree(1f, 0f, 1f, false, false);
            AssertVec(new Vector3(20f, 10f, 0f), cam.FreePosition, 1e-3f, "D");
            cam.MoveFree(1f, 0f, -1f, false, false);
            AssertVec(new Vector3(0f, 10f, 0f), cam.FreePosition, 1e-3f, "A");

            // 仰视：W 沿镜头前向带上飞（Y 增加）
            var camUp = new ReplayCameraController(4, 60f);
            camUp.EnterFree(Vector3.zero, new Vector3(0f, 1f, 1f).normalized);
            Assert.Less(camUp.FreePitch, 0f);
            Assert.Greater((camUp.FreeRotation * Vector3.forward).y, 0f);
            camUp.MoveFree(1f, 1f, 0f, false, false);
            Assert.Greater(camUp.FreePosition.y, 1f, "仰视 W 使 Y 增加");
            Assert.AreEqual(0f, camUp.FreePosition.x, 1e-3f);
            Assert.AreEqual(Mathf.Cos(45f * Mathf.Deg2Rad) * 20f, camUp.FreePosition.z, 1e-2f);

            // 空格 +20*dt / Shift -20*dt / 同时按抵消
            var camY = new ReplayCameraController(4, 60f);
            camY.EnterFree(new Vector3(0f, 5f, 0f), Vector3.forward);
            camY.MoveFree(1f, 0f, 0f, true, false);
            Assert.AreEqual(25f, camY.FreePosition.y, 1e-3f);
            camY.MoveFree(1f, 0f, 0f, false, true);
            Assert.AreEqual(5f, camY.FreePosition.y, 1e-3f);
            camY.MoveFree(1f, 0f, 0f, true, true);
            Assert.AreEqual(5f, camY.FreePosition.y, 1e-3f);

            // 低于 MinY 钳制到 0.5
            var camLow = new ReplayCameraController(4, 60f);
            camLow.EnterFree(new Vector3(0f, 0.4f, 0f), Vector3.forward);
            camLow.MoveFree(0.1f, 0f, 0f, false, true);
            Assert.AreEqual(ReplayCameraController.MinY, camLow.FreePosition.y, 1e-4f);
            var camLow2 = new ReplayCameraController(4, 60f);
            camLow2.EnterFree(new Vector3(0f, 20f, 0f), Vector3.forward);
            camLow2.MoveFree(1f, 0f, 0f, false, true); // 20-20=0 → 钳 0.5
            Assert.AreEqual(ReplayCameraController.MinY, camLow2.FreePosition.y, 1e-4f);

            // dt<=0 不动
            camY.MoveFree(0f, 1f, 1f, true, true);
            camY.MoveFree(-1f, 1f, 1f, true, true);
            Assert.AreEqual(5f, camY.FreePosition.y, 1e-3f);
            Assert.AreEqual(0f, camY.FreePosition.x, 1e-3f);
            Assert.AreEqual(0f, camY.FreePosition.z, 1e-3f);

            // Follow 模式移动不修改自由状态
            var camF = new ReplayCameraController(4, 60f);
            camF.MoveFree(1f, 1f, 1f, true, true);
            AssertVec(Vector3.zero, camF.FreePosition, 1e-5f, "follow MoveFree no-op");
        }

        [Test]
        public void FreeMouseRotatesAndClampsPitchAndIgnoresUi()
        {
            var cam = new ReplayCameraController(4, 60f);
            cam.EnterFree(Vector3.zero, Vector3.forward);
            cam.ApplyFreeMouse(100f, 50f);
            Assert.AreEqual(12f, cam.FreeYaw, 1e-3f); // dx=100*0.12
            Assert.AreEqual(-6f, cam.FreePitch, 1e-3f); // dy=50 → -6

            cam.ApplyFreeMouse(100f, 50f, true); // 指针在 UI 上不旋转
            Assert.AreEqual(12f, cam.FreeYaw, 1e-3f);
            Assert.AreEqual(-6f, cam.FreePitch, 1e-3f);

            cam.ApplyFreeMouse(0f, 100000f); // 大幅向下俯仰 → 钳到 -85
            Assert.AreEqual(-ReplayCameraController.PitchLimit, cam.FreePitch, 1e-3f);
            cam.ApplyFreeMouse(0f, -100000f); // 大幅向上 → +85
            Assert.AreEqual(ReplayCameraController.PitchLimit, cam.FreePitch, 1e-3f);

            // Follow 模式鼠标不修改自由状态
            var camF = new ReplayCameraController(4, 60f);
            camF.ApplyFreeMouse(100f, 50f);
            Assert.AreEqual(0f, camF.FreeYaw, 1e-5f);
            Assert.AreEqual(0f, camF.FreePitch, 1e-5f);
        }

        [Test]
        public void UpdateFollowPoseConvergesAndTracksDriftFovAndDist()
        {
            var cam = new ReplayCameraController(4, 60f);
            Vector3 pos = Vector3.zero;
            Vector3 forward = Vector3.forward;
            Vector3 camPos = Vector3.zero;
            Quaternion camRot = Quaternion.identity;
            for (int i = 0; i < 300; ++i)
            {
                cam.UpdateFollowPose(0.05f, pos, forward, 0, ref camPos, ref camRot);
            }
            AssertVec(new Vector3(0f, 4.6f, -10f), camPos, 1e-2f, "follow camPos");
            Vector3 lookFwd = camRot * Vector3.forward;
            Assert.Greater(lookFwd.z, 0.9f, "前向约朝 +Z");
            Assert.AreEqual(60f, cam.CurrentFov, 1e-2f);
            Assert.AreEqual(10f, cam.CurrentDist, 1e-2f);

            // driftState=1 → FOV 趋近 baseFov+8
            for (int i = 0; i < 200; ++i)
            {
                cam.UpdateFollowPose(0.05f, pos, forward, 1, ref camPos, ref camRot);
            }
            Assert.AreEqual(68f, cam.CurrentFov, 1e-2f);
            Assert.AreEqual(10f, cam.CurrentDist, 1e-2f);

            // driftState=2 → FOV baseFov+14、距离 11.5
            for (int i = 0; i < 200; ++i)
            {
                cam.UpdateFollowPose(0.05f, pos, forward, 2, ref camPos, ref camRot);
            }
            Assert.AreEqual(74f, cam.CurrentFov, 1e-2f);
            Assert.AreEqual(11.5f, cam.CurrentDist, 1e-2f);
            for (int i = 0; i < 300; ++i)
            {
                cam.UpdateFollowPose(0.05f, pos, forward, 2, ref camPos, ref camRot);
            }
            AssertVec(new Vector3(0f, 4.6f, -11.5f), camPos, 2e-2f, "boost camPos");

            // driftState=0 → 回到 baseFov / 10
            for (int i = 0; i < 200; ++i)
            {
                cam.UpdateFollowPose(0.05f, pos, forward, 0, ref camPos, ref camRot);
            }
            Assert.AreEqual(60f, cam.CurrentFov, 1e-2f);
            Assert.AreEqual(10f, cam.CurrentDist, 1e-2f);

            // dt<=0 不修改状态
            Vector3 freezePos = camPos;
            Quaternion freezeRot = camRot;
            float freezeFov = cam.CurrentFov;
            float freezeDist = cam.CurrentDist;
            cam.UpdateFollowPose(0f, new Vector3(9f, 9f, 9f), Vector3.right, 2, ref camPos, ref camRot);
            cam.UpdateFollowPose(-1f, new Vector3(9f, 9f, 9f), Vector3.right, 2, ref camPos, ref camRot);
            AssertVec(freezePos, camPos, 1e-5f, "dt<=0 camPos");
            Assert.AreEqual(freezeRot, camRot, "dt<=0 camRot");
            Assert.AreEqual(freezeFov, cam.CurrentFov, 1e-5f);
            Assert.AreEqual(freezeDist, cam.CurrentDist, 1e-5f);
        }
    }
}
