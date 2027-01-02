using UnityEngine;

namespace TickKart.Replay
{
    public enum ReplayCameraMode
    {
        Follow,
        Free,
    }

    /// <summary>
    /// 回放镜头控制器（跟车/自由视角状态机；纯 UnityEngine 数学，不触碰 Cursor 与主相机对象）。
    /// Follow：跟车平滑（距离/高度/FOV 随漂移状态变化，公式与实时跟车一致）；
    /// EnterFree：按当前相机前向反解 yaw/pitch 无缝接管；MoveFree/ApplyFreeMouse：WASD 飞行与鼠标转视角（俯仰 ±85°）；
    /// ExitFreeToReturn / SelectSlot：回飞出去前那辆车或切到指定车（自由视角下都会退回跟车）。
    /// </summary>
    public sealed class ReplayCameraController
    {
        public const float FreeMoveSpeed = 20f;
        public const float MouseSensitivity = 0.12f; // 度/像素
        public const float PitchLimit = 85f;
        public const float MinY = 0.5f;
        public const float FollowDist = 10f;
        public const float FollowBoostDist = 11.5f;
        public const float FollowHeight = 4.6f;
        public const float LookHeight = 1.1f;
        public const float LookForward = 3f;
        public const float FollowFovBoostDrift = 8f;
        public const float FollowFovBoostBoost = 14f;

        public int KartCount { get; }
        public float BaseFov { get; }
        public ReplayCameraMode Mode { get; private set; }
        public int FollowSlot { get; private set; }
        public int FreeReturnSlot { get; private set; }
        public Vector3 FreePosition { get; private set; }
        public float FreeYaw { get; private set; }
        public float FreePitch { get; private set; }
        public float CurrentDist { get; private set; }
        public float CurrentFov { get; private set; }
        public Quaternion FreeRotation => Quaternion.Euler(FreePitch, FreeYaw, 0f);

        public ReplayCameraController(int kartCount, float baseFov)
        {
            KartCount = kartCount < 1 ? 1 : kartCount;
            BaseFov = baseFov;
            Mode = ReplayCameraMode.Follow;
            FollowSlot = 0;
            FreeReturnSlot = 0;
            FreePosition = Vector3.zero;
            FreeYaw = 0f;
            FreePitch = 0f;
            CurrentDist = FollowDist;
            CurrentFov = baseFov;
        }

        /// <summary>选车：越界忽略；自由视角下先退出自由再直接跟随该车（不要求跟随 FreeReturnSlot）。</summary>
        public void SelectSlot(int slot)
        {
            if (slot < 0 || slot >= KartCount) return;
            if (Mode == ReplayCameraMode.Free) Mode = ReplayCameraMode.Follow;
            FollowSlot = slot;
        }

        /// <summary>跟车模式切上一辆/下一辆（dir=-1 上一辆、+1 下一辆），在 1..KartCount 循环；dir=0 忽略。</summary>
        public void StepFollow(int dir)
        {
            if (dir == 0) return;
            FollowSlot = ((FollowSlot + dir) % KartCount + KartCount) % KartCount;
        }

        /// <summary>跟车切车（跳过已完赛车）：在 1..KartCount 循环，跳过 finished 为 true 的槽位；全部完赛保持原车；finished==null 等价 StepFollow。</summary>
        public void StepFollowSkipping(int dir, bool[] finished)
        {
            if (dir == 0) return;
            if (finished == null)
            {
                StepFollow(dir);
                return;
            }
            int next = FollowSlot;
            for (int i = 0; i < KartCount; ++i)
            {
                next = ((next + dir) % KartCount + KartCount) % KartCount;
                if (next >= finished.Length || !finished[next])
                {
                    FollowSlot = next;
                    return;
                }
            }
        }

        /// <summary>选车（带已完赛过滤）：越界或已完赛（finished[slot]==true）忽略并返回 false；否则同 SelectSlot 并返回 true。</summary>
        public bool TrySelectSlot(int slot, bool[] finished)
        {
            if (slot < 0 || slot >= KartCount) return false;
            if (finished != null && slot < finished.Length && finished[slot]) return false;
            SelectSlot(slot);
            return true;
        }

        /// <summary>
        /// 跟车目标已完赛时自动切到名次最靠前的未完赛车（ranks 越小越靠前，0/越界视为最末）；
        /// 仅 Follow 模式生效；当前本就未完赛或没有未完赛车时返回 false 且不改变状态。
        /// </summary>
        public bool EnsureFollowUnfinished(bool[] finished, byte[] ranks)
        {
            if (Mode != ReplayCameraMode.Follow || finished == null) return false;
            if (FollowSlot < 0 || FollowSlot >= finished.Length || !finished[FollowSlot]) return false;
            int best = -1;
            int bestRank = int.MaxValue;
            for (int i = 0; i < KartCount; ++i)
            {
                if (i < finished.Length && finished[i]) continue;
                int r = ranks != null && i < ranks.Length ? ranks[i] : 0;
                if (r <= 0) r = int.MaxValue;
                if (r < bestRank)
                {
                    bestRank = r;
                    best = i;
                }
            }
            if (best < 0 || best == FollowSlot) return false;
            FollowSlot = best;
            return true;
        }

        /// <summary>
        /// 进入自由视角（仅 Follow 时生效）：记录 FreeReturnSlot = FollowSlot、当前位置，
        /// 由当前相机前向反解 FreeYaw/FreePitch，保证 FreeRotation * forward ≈ camForward 无缝接管。
        /// </summary>
        public void EnterFree(Vector3 camPos, Vector3 camForward)
        {
            if (Mode != ReplayCameraMode.Follow) return;
            Vector3 f = camForward.sqrMagnitude < 1e-8f ? Vector3.forward : camForward.normalized;
            FreeReturnSlot = FollowSlot;
            FreePosition = camPos;
            FreeYaw = Mathf.Atan2(f.x, f.z) * Mathf.Rad2Deg;
            // Unity 中 Euler(pitch, yaw, 0) * forward 的 y 分量为 -sin(pitch) → 反解 pitch = -asin(f.y)
            FreePitch = -Mathf.Asin(Mathf.Clamp(f.y, -1f, 1f)) * Mathf.Rad2Deg;
            Mode = ReplayCameraMode.Free;
        }

        /// <summary>退出自由视角回到飞出去前的车（仅 Free 时生效；左键与右键都走这里）。</summary>
        public void ExitFreeToReturn()
        {
            if (Mode != ReplayCameraMode.Free) return;
            FollowSlot = Mathf.Clamp(FreeReturnSlot, 0, KartCount - 1);
            Mode = ReplayCameraMode.Follow;
        }

        /// <summary>自由视角鼠标转视角：dx 右移增大 Yaw、dy 下移减小 Pitch，俯仰限幅 ±85°；指针在 UI 上不转。</summary>
        public void ApplyFreeMouse(float dx, float dy, bool pointerOverUi = false)
        {
            if (Mode != ReplayCameraMode.Free || pointerOverUi) return;
            FreeYaw += dx * MouseSensitivity;
            FreePitch -= dy * MouseSensitivity;
            FreePitch = Mathf.Clamp(FreePitch, -PitchLimit, PitchLimit);
        }

        /// <summary>
        /// 自由视角移动：W/S 沿镜头前向（仰视时 W 带上飞）、A/D 水平平移、空格世界上升、左 Shift 世界下降；
        /// 速度 FreeMoveSpeed，最低高度 MinY。
        /// </summary>
        public void MoveFree(float dt, float forwardInput, float strafeInput, bool ascend, bool descend)
        {
            if (Mode != ReplayCameraMode.Free || dt <= 0f) return;
            Vector3 fwd = Quaternion.Euler(FreePitch, FreeYaw, 0f) * Vector3.forward;
            Vector3 right = Quaternion.Euler(0f, FreeYaw, 0f) * Vector3.right;
            Vector3 pos = FreePosition
                + fwd * (forwardInput * FreeMoveSpeed * dt)
                + right * (strafeInput * FreeMoveSpeed * dt);
            if (ascend) pos.y += FreeMoveSpeed * dt;
            if (descend) pos.y -= FreeMoveSpeed * dt;
            if (pos.y < MinY) pos.y = MinY;
            FreePosition = pos;
        }

        /// <summary>
        /// 跟车平滑：FOV/距离随 driftState（1 漂移 +8 / 2 加速 +14 与距离 11.5）指数趋近；
        /// 相机目标在车后上方（-forward*CurrentDist + up*4.6），看向车前方；不做完赛特写分支。
        /// </summary>
        public void UpdateFollowPose(float dt, Vector3 pos, Vector3 forward, byte driftState,
            ref Vector3 camPos, ref Quaternion camRot)
        {
            if (dt <= 0f) return;
            float wantFov = BaseFov + (driftState == 1 ? FollowFovBoostDrift
                : (driftState == 2 ? FollowFovBoostBoost : 0f));
            CurrentFov = Mathf.Lerp(CurrentFov, wantFov, 1f - Mathf.Exp(-5f * dt));
            CurrentDist = Mathf.Lerp(CurrentDist, driftState == 2 ? FollowBoostDist : FollowDist,
                1f - Mathf.Exp(-5f * dt));
            Vector3 desired = pos - forward * CurrentDist + Vector3.up * FollowHeight;
            camPos = Vector3.Lerp(camPos, desired, 1f - Mathf.Exp(-6f * dt));
            Vector3 look = pos + Vector3.up * LookHeight + forward * LookForward;
            Vector3 dirVec = look - camPos;
            if (dirVec.sqrMagnitude > 1e-8f)
            {
                Quaternion rot = Quaternion.LookRotation(dirVec, Vector3.up);
                camRot = Quaternion.Slerp(camRot, rot, 1f - Mathf.Exp(-8f * dt));
            }
        }
    }
}
