using UnityEngine;

namespace TickKart.Game
{
    /// <summary>
    /// S2 车辆视图：使用 BlueFlash 卡丁车模型（Assets/Art/Karts/BlueFlash/*.fbx，经 Resources/Karts 预制体加载）。
    /// 根节点位于仿真坐标（y=0 地面），车头 +Z；按 slot 选配色（slot0 红/slot1 蓝/slot2 绿/slot3 黄）。
    /// 车轮由本地 speed 按无滑动公式驱动：Δangle = speed / rolling_radius × Δt，绕各轮本地 X 轴旋转
    /// （前轮半径 0.25 m、后轮 0.285 m；前进 +X 正转，倒车反转）。
    /// 街机漂移表现：按帧间 yaw 变化率估算车身外倾（绕本地 Z 轴 roll，上限 ±12°）、
    /// 漂移时前轮反打，后轮漂移火花随蓄力变色/满蓄闪烁，Boost 时车尾喷焰。
    /// 模型缺失时回退 S1 方块占位（PlaceholderRacer.CreatePart）。
    /// </summary>
    public sealed class KartView : MonoBehaviour
    {
        public const float FrontWheelRadius = 0.25f;
        public const float RearWheelRadius = 0.285f;
        public const float MaxTiltDeg = 12f;
        public const float CounterSteerDeg = 18f;

        public byte Slot;
        public bool IsLocal;
        public float LastSpeed;
        public bool Extrapolated;
        public bool UsingModel;
        public byte LastDriftState;
        public byte LastFlags;
        public byte LastDriftCharge;

        private Transform _wheelFL;
        private Transform _wheelFR;
        private Transform _wheelRL;
        private Transform _wheelRR;

        private float _frontSpinDeg;
        private float _rearSpinDeg;
        private float _frontSteerDeg;
        private float _yawRate;       // rad/s，帧间 yaw 差估算
        private float _lastYawDeg;
        private bool _hasLastYaw;
        private float _tiltDeg;

        private GameObject _sparkL, _sparkR, _flameL, _flameR;
        private Material _sparkMat, _flameMat;

        public void Apply(float x, float y, float z, float yaw, float speed, bool extrapolated,
            byte driftState = 0, byte flags = 0, byte charge = 0)
        {
            float yawDeg = yaw * Mathf.Rad2Deg;
            float dt = Time.deltaTime;
            if (_hasLastYaw && dt > 1e-5f)
            {
                float instRate = Mathf.DeltaAngle(_lastYawDeg, yawDeg) * Mathf.Deg2Rad / dt;
                _yawRate = Mathf.Lerp(_yawRate, instRate, 0.35f);
            }
            _lastYawDeg = yawDeg;
            _hasLastYaw = true;

            // 街机外倾：右转（yaw 增）→ roll 正（右侧抬起、顶部向弯外倾），漂移 yaw 率大时接近上限
            float wantTilt = Mathf.Clamp(_yawRate * Mathf.Rad2Deg * 0.05f, -MaxTiltDeg, MaxTiltDeg);
            _tiltDeg = dt > 1e-5f ? Mathf.Lerp(_tiltDeg, wantTilt, 1f - Mathf.Exp(-10f * dt)) : _tiltDeg;

            transform.position = new Vector3(x, y, z);
            transform.rotation = Quaternion.Euler(0f, yawDeg, _tiltDeg);
            LastSpeed = speed;
            Extrapolated = extrapolated;
            LastDriftState = driftState;
            LastFlags = flags;
            LastDriftCharge = charge;

            // 前轮打角：漂移时反打（朝弯外），平时顺着 yaw 率微转
            float wantSteer;
            if (driftState == 1)
            {
                wantSteer = (_yawRate >= 0f ? -1f : 1f) * CounterSteerDeg;
            }
            else
            {
                wantSteer = Mathf.Clamp(_yawRate * 12f, -14f, 14f);
            }
            _frontSteerDeg = dt > 1e-5f ? Mathf.Lerp(_frontSteerDeg, wantSteer, 1f - Mathf.Exp(-12f * dt)) : wantSteer;

            ApplyWheelRotations();
            UpdateDriftEffects();
            AdvanceWheels(speed, dt);
        }

        /// <summary>按无滑动滚动驱动 4 个车轮绕各自本地 X 轴旋转（speed 前进为正、倒车为负）。</summary>
        public void AdvanceWheels(float speed, float dt)
        {
            if (!UsingModel || dt <= 0f) return;
            _frontSpinDeg = Mathf.Repeat(_frontSpinDeg + speed / FrontWheelRadius * Mathf.Rad2Deg * dt, 360f);
            _rearSpinDeg = Mathf.Repeat(_rearSpinDeg + speed / RearWheelRadius * Mathf.Rad2Deg * dt, 360f);
            ApplyWheelRotations();
        }

        private void ApplyWheelRotations()
        {
            if (!UsingModel) return;
            if (_wheelFL != null) _wheelFL.localRotation = Quaternion.Euler(_frontSpinDeg, _frontSteerDeg, 0f);
            if (_wheelFR != null) _wheelFR.localRotation = Quaternion.Euler(_frontSpinDeg, _frontSteerDeg, 0f);
            if (_wheelRL != null) _wheelRL.localRotation = Quaternion.Euler(_rearSpinDeg, 0f, 0f);
            if (_wheelRR != null) _wheelRR.localRotation = Quaternion.Euler(_rearSpinDeg, 0f, 0f);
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
                view.SetupEffects(root.transform);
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
            fallback.SetupEffects(fallbackRoot.transform);
            return fallback;
        }

        // ---------- 漂移/喷射特效（无碰撞方块视觉件，挂根节点下） ----------

        private void SetupEffects(Transform root)
        {
            Color sparkColor = new Color(1f, 0.85f, 0.30f);
            Color flameColor = new Color(1f, 0.55f, 0.15f);
            _sparkL = PlaceholderRacer.CreatePart(root, "DriftSpark_L", new Vector3(-0.62f, 0.10f, -0.85f), new Vector3(0.20f, 0.06f, 0.70f), sparkColor);
            _sparkR = PlaceholderRacer.CreatePart(root, "DriftSpark_R", new Vector3(0.62f, 0.10f, -0.85f), new Vector3(0.20f, 0.06f, 0.70f), sparkColor);
            _flameL = PlaceholderRacer.CreatePart(root, "BoostFlame_L", new Vector3(-0.42f, 0.46f, -1.42f), new Vector3(0.22f, 0.22f, 0.85f), flameColor);
            _flameR = PlaceholderRacer.CreatePart(root, "BoostFlame_R", new Vector3(0.42f, 0.46f, -1.42f), new Vector3(0.22f, 0.22f, 0.85f), flameColor);
            _sparkMat = PartMaterial(_sparkL);
            ShareMaterial(_sparkL, _sparkR);
            _flameMat = PartMaterial(_flameL);
            ShareMaterial(_flameL, _flameR);
            SetActive(_sparkL, false);
            SetActive(_sparkR, false);
            SetActive(_flameL, false);
            SetActive(_flameR, false);
        }

        private void UpdateDriftEffects()
        {
            bool charging = LastDriftState == 1;
            // 集气满自动喷射（driftState==2）或服务端 flags bit1（道具加速）均显示橙色尾焰
            bool boosting = LastDriftState == 2 || (LastFlags & 2) != 0;
            SetActive(_sparkL, charging);
            SetActive(_sparkR, charging);
            SetActive(_flameL, boosting);
            SetActive(_flameR, boosting);

            if (charging)
            {
                float ratio = Mathf.Clamp01(LastDriftCharge / 255f);
                Color c;
                if (ratio < 0.5f) c = Color.Lerp(new Color(0.45f, 1f, 0.55f), new Color(1f, 0.85f, 0.25f), ratio * 2f);
                else c = Color.Lerp(new Color(1f, 0.85f, 0.25f), new Color(1f, 0.35f, 0.18f), (ratio - 0.5f) * 2f);
                if (ratio >= 0.995f)
                {
                    float blink = Mathf.PingPong(Time.unscaledTime * 6f, 1f);
                    c = Color.Lerp(c, Color.white, 0.4f + 0.6f * blink);
                }
                SetMaterialColor(_sparkMat, c);
                float len = 0.55f + 0.55f * ratio;
                SetLocalScale(_sparkL, new Vector3(0.20f, 0.06f, len));
                SetLocalScale(_sparkR, new Vector3(0.20f, 0.06f, len));
            }
            if (boosting)
            {
                float blink = 0.5f + 0.5f * Mathf.PingPong(Time.unscaledTime * 14f, 1f);
                Color fc = Color.Lerp(new Color(1f, 0.35f, 0.10f), new Color(1f, 0.92f, 0.45f), blink);
                SetMaterialColor(_flameMat, fc);
                float fl = 0.85f + 0.45f * blink;
                SetLocalScale(_flameL, new Vector3(0.22f, 0.22f, fl));
                SetLocalScale(_flameR, new Vector3(0.22f, 0.22f, fl));
            }
        }

        private static Material PartMaterial(GameObject go)
        {
            if (go == null) return null;
            MeshRenderer mr = go.GetComponent<MeshRenderer>();
            return mr != null ? mr.sharedMaterial : null;
        }

        private static void ShareMaterial(GameObject from, GameObject to)
        {
            if (from == null || to == null) return;
            MeshRenderer a = from.GetComponent<MeshRenderer>();
            MeshRenderer b = to.GetComponent<MeshRenderer>();
            if (a != null && b != null) b.sharedMaterial = a.sharedMaterial;
        }

        private static void SetMaterialColor(Material mat, Color c)
        {
            if (mat == null) return;
            if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", c);
            mat.color = c;
        }

        private static void SetActive(GameObject go, bool active)
        {
            if (go != null && go.activeSelf != active) go.SetActive(active);
        }

        private static void SetLocalScale(GameObject go, Vector3 scale)
        {
            if (go != null) go.transform.localScale = scale;
        }
    }
}
