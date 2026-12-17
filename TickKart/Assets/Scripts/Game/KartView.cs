using UnityEngine;

namespace TickKart.Game
{
    /// <summary>
    /// S2 车辆视图：使用 BlueFlash 卡丁车模型（Assets/Art/Karts/BlueFlash/*.fbx，经 Resources/Karts 预制体加载）。
    /// 根节点位于仿真坐标（y=0 地面），车头 +Z；按 slot 选配色（slot0 红/slot1 蓝/slot2 绿/slot3 黄）。
    /// 车轮由本地 speed 按无滑动公式驱动：Δangle = speed / rolling_radius × Δt，绕各轮本地 X 轴旋转
    /// （前轮半径 0.25 m、后轮 0.285 m；前进 +X 正转，倒车反转）。
    /// 模型缺失时回退 S1 方块占位（PlaceholderRacer.CreatePart）。
    /// </summary>
    public sealed class KartView : MonoBehaviour
    {
        public const float FrontWheelRadius = 0.25f;
        public const float RearWheelRadius = 0.285f;

        public byte Slot;
        public bool IsLocal;
        public float LastSpeed;
        public bool Extrapolated;
        public bool UsingModel;

        private Transform _wheelFL;
        private Transform _wheelFR;
        private Transform _wheelRL;
        private Transform _wheelRR;

        public void Apply(float x, float y, float z, float yaw, float speed, bool extrapolated)
        {
            transform.position = new Vector3(x, y, z);
            transform.rotation = Quaternion.Euler(0f, yaw * Mathf.Rad2Deg, 0f);
            LastSpeed = speed;
            Extrapolated = extrapolated;
            AdvanceWheels(speed, Time.deltaTime);
        }

        /// <summary>按无滑动滚动驱动 4 个车轮绕各自本地 X 轴旋转（speed 前进为正、倒车为负）。</summary>
        public void AdvanceWheels(float speed, float dt)
        {
            if (!UsingModel || dt <= 0f) return;
            float frontDeg = speed / FrontWheelRadius * Mathf.Rad2Deg * dt;
            float rearDeg = speed / RearWheelRadius * Mathf.Rad2Deg * dt;
            if (_wheelFL != null) _wheelFL.localRotation = _wheelFL.localRotation * Quaternion.AngleAxis(frontDeg, Vector3.right);
            if (_wheelFR != null) _wheelFR.localRotation = _wheelFR.localRotation * Quaternion.AngleAxis(frontDeg, Vector3.right);
            if (_wheelRL != null) _wheelRL.localRotation = _wheelRL.localRotation * Quaternion.AngleAxis(rearDeg, Vector3.right);
            if (_wheelRR != null) _wheelRR.localRotation = _wheelRR.localRotation * Quaternion.AngleAxis(rearDeg, Vector3.right);
        }

        /// <summary>slot → Resources 预制体名（slot0 红、slot1 蓝、slot2 绿、slot3 黄）。</summary>
        public static string PrefabName(byte slot)
        {
            switch (slot % 4)
            {
                case 0: return "Kart_Red";
                case 1: return "Kart_Blue";
                case 2: return "Kart_Green";
                default: return "Kart_Yellow";
            }
        }

        public static KartView Create(byte slot, bool isLocal, Color slotColor)
        {
            GameObject prefab = Resources.Load<GameObject>("Karts/" + PrefabName(slot));
            if (prefab != null)
            {
                GameObject root = Object.Instantiate(prefab);
                root.name = "Racer_slot" + slot + (isLocal ? "_local" : "");
                KartView view = root.AddComponent<KartView>();
                view.Slot = slot;
                view.IsLocal = isLocal;
                view.UsingModel = true;
                view._wheelFL = root.transform.Find("Wheel_FL");
                view._wheelFR = root.transform.Find("Wheel_FR");
                view._wheelRL = root.transform.Find("Wheel_RL");
                view._wheelRR = root.transform.Find("Wheel_RR");
                return view;
            }

            // 兜底：模型资源缺失时退回 S1 方块占位（不影响比赛逻辑）
            var fallbackRoot = new GameObject("Racer_slot" + slot + (isLocal ? "_local" : ""));
            KartView fallback = fallbackRoot.AddComponent<KartView>();
            fallback.Slot = slot;
            fallback.IsLocal = isLocal;
            fallback.UsingModel = false;
            Color bodyColor = isLocal ? Color.Lerp(slotColor, Color.white, 0.2f) : slotColor;
            PlaceholderRacer.CreatePart(fallbackRoot.transform, "Body", new Vector3(0f, 0.35f, 0f), new Vector3(1.6f, 0.6f, 2.6f), bodyColor);
            PlaceholderRacer.CreatePart(fallbackRoot.transform, "Nose", new Vector3(0f, 0.42f, 1.25f), new Vector3(0.9f, 0.35f, 0.5f), new Color(0.95f, 0.95f, 0.95f));
            return fallback;
        }
    }
}
