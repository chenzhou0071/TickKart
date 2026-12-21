using System.Collections.Generic;
using TickKart.Net;
using UnityEngine;

namespace TickKart.Game
{
    /// <summary>
    /// S3 道具可视化（纯客户端视觉，只渲染服务端快照状态，不做道具本地预测）：
    /// 道具箱按 box_mask 显隐并自转浮动；追踪导弹按 id 复用最多 8 个池并在本地推进梯形高度
    /// （发射低处 -> 巡航平顶 -> 接近非 owner 车俯冲 -> 被甩开后重新爬升，协议仍为 2D 不含 y/target）；
    /// 香蕉皮按 id 复用最多 8 个池；模型缺失时回退程序化占位方块。
    /// </summary>
    public sealed class ItemVisual : MonoBehaviour
    {
        public const int MaxMissiles = 8;
        public const int MaxBananas = 8;

        // 导弹高度梯形曲线（纯客户端视觉常量，服务端/协议不受影响）
        public const float MissileCruiseAltitude = 2.2f; // 巡航高度，明显高于车顶约 0.65 m
        public const float MissileLowAltitude = 0.8f;    // 发射/俯冲低高度，离地悬空不贴地
        public const float MissileClimbSpeed = 5.0f;     // m/s 爬升
        public const float MissileDiveSpeed = 20.0f;     // m/s 俯冲
        public const float MissileDiveDist = 8.0f;       // 距非 owner 车 XZ 距离 <= 此值开始俯冲
        public const float MissileDiveReleaseDist = 12.0f; // 距离拉开 > 此值解除俯冲（迟滞）
        public const float MissileYawOffsetDeg = 0f;     // 模型前向 +Z；导入轴向不同时在此修正

        // 道具箱纯视觉动画参数
        public const float ItemBoxHoverHeight = 1.0f;
        public const float ItemBoxFloatAmplitude = 0.12f;
        public const float ItemBoxFloatSpeed = 2.0f;
        public const float ItemBoxSpinDegPerSec = 90f;

        private sealed class BoxView
        {
            public int Id;
            public GameObject Go;
            public Vector3 BasePos;
            public bool Active;
        }

        private sealed class MissileView
        {
            public GameObject Go;
            public bool Active;
            public bool Seen;
            public byte Id;
            public byte Owner;
            public float X, Z, Yaw;
            public float Alt;
            public bool Diving;
        }

        private sealed class BananaView
        {
            public GameObject Go;
            public bool Active;
            public bool Seen;
            public byte Id;
            public float X, Z;
        }

        private struct KartPos
        {
            public byte Id;
            public float X, Z;
        }

        private readonly List<BoxView> _boxes = new List<BoxView>();
        private readonly List<MissileView> _missiles = new List<MissileView>();
        private readonly List<BananaView> _bananas = new List<BananaView>();
        private readonly List<KartPos> _karts = new List<KartPos>();

        private GameObject _boxPrefab, _missilePrefab, _bananaPrefab;
        private bool _prefabsLoaded;
        private ushort _boxMask;

        /// <summary>按 track.ItemBoxes 为每箱创建实例（初始隐藏，等快照 box_mask 激活）；可重复调用重建。</summary>
        public void Init(TrackData track)
        {
            ClearBoxes();
            _boxMask = 0;
            if (track == null) return;
            EnsurePrefabs();
            Transform boxRoot = EnsureRoot("ItemBoxes");
            for (int k = 0; k < track.ItemBoxes.Count; k++)
            {
                TrackData.TrackItemBox b = track.ItemBoxes[k];
                GameObject go = Spawn(_boxPrefab, "ItemBox_" + b.Id, boxRoot);
                if (go == null) go = CreateFallback("ItemBox_" + b.Id, new Vector3(0.75f, 0.75f, 0.75f), new Color(1f, 0.82f, 0.25f), boxRoot);
                var box = new BoxView
                {
                    Id = b.Id,
                    Go = go,
                    BasePos = new Vector3(b.X, ItemBoxHoverHeight, b.Z),
                    Active = false,
                };
                go.transform.position = box.BasePos;
                go.transform.rotation = Quaternion.identity;
                SetActive(go, false);
                _boxes.Add(box);
            }
        }

        /// <summary>
        /// 应用最新服务端快照：更新箱掩码显隐、缓存非 owner 车辆位置、按 id 池化导弹/香蕉并隐藏未出现实体。
        /// 导弹高度动画由 Tick 持续推进；此处只刷新位置/朝向/显隐并回收消失实体状态。
        /// </summary>
        public void ApplySnapshot(ushort boxMask, Protocol.SnapshotMissile[] missiles, Protocol.SnapshotBanana[] bananas,
            Protocol.KartState[] karts, float timeSec)
        {
            EnsurePrefabs();
            _boxMask = boxMask;

            // 缓存最新快照车辆 XZ（俯冲判定用：按 owner 排除发射者）
            _karts.Clear();
            if (karts != null)
            {
                for (int i = 0; i < karts.Length; i++)
                {
                    Protocol.KartState k = karts[i];
                    _karts.Add(new KartPos { Id = k.Id, X = k.X, Z = k.Z });
                }
            }

            // 道具箱：active[k] = (boxMask & (1<<k)) != 0
            for (int k = 0; k < _boxes.Count; k++)
            {
                BoxView box = _boxes[k];
                bool active = k < Protocol.MaxBoxes && (boxMask & (1 << k)) != 0;
                box.Active = active;
                SetActive(box.Go, active);
            }
            AnimateBoxes(timeSec);

            // 导弹：按 id 复用池，最多 8 个
            for (int i = 0; i < _missiles.Count; i++)
            {
                if (_missiles[i].Active) _missiles[i].Seen = false;
            }
            if (missiles != null)
            {
                for (int i = 0; i < missiles.Length; i++)
                {
                    Protocol.SnapshotMissile m = missiles[i];
                    MissileView v = AcquireMissile(m.Id);
                    v.Owner = m.Owner;
                    v.X = m.X;
                    v.Z = m.Z;
                    v.Yaw = m.Yaw;
                    v.Seen = true;
                    ApplyMissileTransform(v);
                }
            }
            for (int i = 0; i < _missiles.Count; i++)
            {
                MissileView v = _missiles[i];
                if (v.Active && !v.Seen)
                {
                    // 导弹命中/消失：隐藏并回收高度状态（再次出现从低高度重新开始）
                    v.Active = false;
                    v.Diving = false;
                    v.Alt = MissileLowAltitude;
                    SetActive(v.Go, false);
                }
            }

            // 香蕉：按 id 复用池，最多 8 个
            for (int i = 0; i < _bananas.Count; i++)
            {
                if (_bananas[i].Active) _bananas[i].Seen = false;
            }
            if (bananas != null)
            {
                for (int i = 0; i < bananas.Length; i++)
                {
                    Protocol.SnapshotBanana b = bananas[i];
                    BananaView v = AcquireBanana(b.Id);
                    v.X = b.X;
                    v.Z = b.Z;
                    v.Seen = true;
                    ApplyBananaTransform(v);
                }
            }
            for (int i = 0; i < _bananas.Count; i++)
            {
                BananaView v = _bananas[i];
                if (v.Active && !v.Seen)
                {
                    v.Active = false;
                    SetActive(v.Go, false);
                }
            }
        }

        /// <summary>每帧推进：箱子自转/浮动 + 活跃导弹的梯形高度动画（无新快照时也持续）。</summary>
        public void Tick(float timeSec, float dt)
        {
            AnimateBoxes(timeSec);
            for (int i = 0; i < _missiles.Count; i++)
            {
                MissileView v = _missiles[i];
                if (!v.Active) continue;
                float d = NearestKartDistance(v.Owner, v.X, v.Z);
                if (!v.Diving && d <= MissileDiveDist) v.Diving = true;
                else if (v.Diving && d > MissileDiveReleaseDist) v.Diving = false;
                float target = v.Diving ? MissileLowAltitude : MissileCruiseAltitude;
                float speed = target > v.Alt ? MissileClimbSpeed : MissileDiveSpeed;
                if (dt > 0f) v.Alt = Mathf.MoveTowards(v.Alt, target, speed * dt);
                ApplyMissileTransform(v);
            }
        }

        /// <summary>隐藏全部箱子/导弹/香蕉并清池与高度状态（race_start/race_end/回 Ready/断线清理）。</summary>
        public void Clear()
        {
            _boxMask = 0;
            for (int k = 0; k < _boxes.Count; k++)
            {
                BoxView box = _boxes[k];
                box.Active = false;
                if (box.Go != null)
                {
                    SetActive(box.Go, false);
                    box.Go.transform.position = box.BasePos;
                    box.Go.transform.rotation = Quaternion.identity;
                }
            }
            for (int i = 0; i < _missiles.Count; i++)
            {
                MissileView v = _missiles[i];
                v.Active = false;
                v.Seen = false;
                v.Diving = false;
                v.Alt = MissileLowAltitude;
                v.Id = 0;
                v.Owner = 0;
                v.X = v.Z = v.Yaw = 0f;
                SetActive(v.Go, false);
            }
            for (int i = 0; i < _bananas.Count; i++)
            {
                BananaView v = _bananas[i];
                v.Active = false;
                v.Seen = false;
                v.Id = 0;
                v.X = v.Z = 0f;
                SetActive(v.Go, false);
            }
            _karts.Clear();
        }

        /// <summary>当前最近非 owner 车的 XZ 距离（无候选时返回正无穷）。</summary>
        public float NearestKartDistance(byte owner, float x, float z)
        {
            float best = float.PositiveInfinity;
            for (int i = 0; i < _karts.Count; i++)
            {
                KartPos k = _karts[i];
                if (k.Id == owner) continue;
                float dx = k.X - x;
                float dz = k.Z - z;
                float d = dx * dx + dz * dz;
                if (d < best) best = d;
            }
            return float.IsPositiveInfinity(best) ? best : Mathf.Sqrt(best);
        }

        // ---------- 内部实现 ----------

        private void AnimateBoxes(float timeSec)
        {
            for (int k = 0; k < _boxes.Count; k++)
            {
                BoxView box = _boxes[k];
                if (!box.Active || box.Go == null) continue;
                float bob = Mathf.Sin(timeSec * ItemBoxFloatSpeed + k * 0.7f) * ItemBoxFloatAmplitude;
                box.Go.transform.position = new Vector3(box.BasePos.x, box.BasePos.y + bob, box.BasePos.z);
                box.Go.transform.rotation = Quaternion.Euler(0f, timeSec * ItemBoxSpinDegPerSec + k * 22.5f, 0f);
            }
        }

        private MissileView AcquireMissile(byte id)
        {
            for (int i = 0; i < _missiles.Count; i++)
            {
                MissileView m = _missiles[i];
                if (m.Active && m.Id == id) return m;
            }
            MissileView slot = null;
            for (int i = 0; i < _missiles.Count; i++)
            {
                if (!_missiles[i].Active) { slot = _missiles[i]; break; }
            }
            if (slot == null && _missiles.Count < MaxMissiles)
            {
                Transform root = EnsureRoot("Missiles");
                GameObject go = Spawn(_missilePrefab, "Missile", root);
                if (go == null) go = CreateFallback("Missile", new Vector3(0.35f, 0.35f, 1.2f), new Color(0.95f, 0.25f, 0.22f), root);
                slot = new MissileView { Go = go };
                _missiles.Add(slot);
            }
            if (slot == null) slot = _missiles[0]; // 服务端全局上限 8；理论不会超额，兜底复用 0 号防泄漏
            slot.Active = true;
            slot.Seen = true;
            slot.Id = id;
            slot.Alt = MissileLowAltitude;
            slot.Diving = false;
            if (slot.Go != null)
            {
                slot.Go.name = "Missile_" + id;
                SetActive(slot.Go, true);
            }
            return slot;
        }

        private static void ApplyMissileTransform(MissileView v)
        {
            if (v.Go == null) return;
            v.Go.transform.position = new Vector3(v.X, v.Alt, v.Z);
            v.Go.transform.rotation = Quaternion.Euler(0f, v.Yaw * Mathf.Rad2Deg + MissileYawOffsetDeg, 0f);
        }

        private BananaView AcquireBanana(byte id)
        {
            for (int i = 0; i < _bananas.Count; i++)
            {
                BananaView b = _bananas[i];
                if (b.Active && b.Id == id) return b;
            }
            BananaView slot = null;
            for (int i = 0; i < _bananas.Count; i++)
            {
                if (!_bananas[i].Active) { slot = _bananas[i]; break; }
            }
            if (slot == null && _bananas.Count < MaxBananas)
            {
                Transform root = EnsureRoot("Bananas");
                GameObject go = Spawn(_bananaPrefab, "Banana", root);
                if (go == null) go = CreateFallback("Banana", new Vector3(0.5f, 0.22f, 0.5f), new Color(1f, 0.88f, 0.25f), root);
                slot = new BananaView { Go = go };
                _bananas.Add(slot);
            }
            if (slot == null) slot = _bananas[0];
            slot.Active = true;
            slot.Seen = true;
            slot.Id = id;
            if (slot.Go != null)
            {
                slot.Go.name = "Banana_" + id;
                SetActive(slot.Go, true);
            }
            return slot;
        }

        private static void ApplyBananaTransform(BananaView v)
        {
            if (v.Go == null) return;
            v.Go.transform.position = new Vector3(v.X, 0f, v.Z);
            v.Go.transform.rotation = Quaternion.identity;
        }

        private void EnsurePrefabs()
        {
            if (_prefabsLoaded) return;
            _prefabsLoaded = true;
            _boxPrefab = Resources.Load<GameObject>("Props/ItemBox");
            _missilePrefab = Resources.Load<GameObject>("Props/Missile");
            _bananaPrefab = Resources.Load<GameObject>("Props/BananaPeel");
        }

        private Transform EnsureRoot(string name)
        {
            Transform t = transform.Find(name);
            if (t != null) return t;
            var go = new GameObject(name);
            go.transform.SetParent(transform, false);
            return go.transform;
        }

        private static GameObject Spawn(GameObject prefab, string name, Transform parent)
        {
            if (prefab == null) return null;
            GameObject go = Instantiate(prefab, parent);
            go.name = name;
            go.transform.localPosition = Vector3.zero;
            go.transform.localRotation = Quaternion.identity;
            Collider[] cols = go.GetComponentsInChildren<Collider>(true);
            for (int i = 0; i < cols.Length; i++)
            {
                if (Application.isPlaying) Destroy(cols[i]);
                else DestroyImmediate(cols[i]);
            }
            return go;
        }

        private static GameObject CreateFallback(string name, Vector3 scale, Color color, Transform parent)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            PlaceholderRacer.CreatePart(go.transform, "Body", Vector3.zero, scale, color);
            return go;
        }

        private void ClearBoxes()
        {
            for (int i = 0; i < _boxes.Count; i++)
            {
                GameObject go = _boxes[i].Go;
                if (go == null) continue;
                if (Application.isPlaying) Destroy(go);
                else DestroyImmediate(go);
            }
            _boxes.Clear();
        }

        private static void SetActive(GameObject go, bool active)
        {
            if (go != null && go.activeSelf != active) go.SetActive(active);
        }
    }
}
