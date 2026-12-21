using System.Collections.Generic;
using UnityEngine;

namespace TickKart.Game
{
    /// <summary>
    /// 道具槽 3D 预览（纯视觉，只读道具 id，不引用 NetworkRunner）：
    /// 专用层 + 离屏正交相机把真实道具模型渲染到 128×128 RenderTexture，模型在槽内缓慢自转。
    /// 相机始终禁用、每帧在 <see cref="Update"/> 中手动 Render 一次；灯光仅渲染瞬间启用，避免影响主场景。
    /// 主相机 cullingMask 临时排除预览层，Dispose 时恢复并释放 RT。
    /// </summary>
    public sealed class ItemSlotPreview
    {
        public const int PreviewLayer = 30;
        public const int TextureSize = 128;
        public const float SpinDegPerSec = 70f;
        public const float ModelMaxExtent = 1.0f;
        public const float OrthoSize = 0.62f;
        public const float CamHeight = 0.85f;
        public const float CamDistance = 2.8f;
        public const float MissileInitialYawDeg = 55f; // 导弹长轴沿 Z，初始偏航错开正对镜头，先看到弹体

        private static readonly Vector3 RootPosition = new Vector3(0f, -500f, 0f);

        /// <summary>最近一次渲染的预览贴图（未构建时为 null）。</summary>
        public RenderTexture Texture { get; private set; }

        private GameObject _root;
        private Transform _pivot;
        private Camera _camera;
        private Light[] _lights;
        private readonly GameObject[] _models = new GameObject[4]; // 1=加速 2=追踪导弹 3=香蕉
        private readonly Dictionary<Camera, int> _restoreMasks = new Dictionary<Camera, int>();
        private byte _shownItem;
        private float _spinDeg;
        private bool _built;

        /// <summary>道具 id → Resources 模型路径（1=BoostItem 2=Missile 3=BananaPeel）。</summary>
        public static string ModelResourcePath(byte item)
        {
            switch (item)
            {
                case 1: return "Props/BoostItem";
                case 2: return "Props/Missile";
                case 3: return "Props/BananaPeel";
                default: return null;
            }
        }

        /// <summary>切到该道具时的初始旋转角（度），避免导弹长轴正对镜头看不清轮廓。</summary>
        public static float InitialSpinDeg(byte item)
        {
            return item == 2 ? MissileInitialYawDeg : 0f;
        }

        /// <summary>
        /// 切换到指定道具（0=隐藏）并渲染一帧预览。返回该道具是否有可渲染模型（false 时 HUD 回退色块）。
        /// </summary>
        public bool Update(byte item, float dt)
        {
            if (item == 0)
            {
                Hide();
                return false;
            }
            EnsureBuilt();
            if (_camera == null) return false;

            if (_shownItem != item)
            {
                _shownItem = item;
                _spinDeg = InitialSpinDeg(item);
                for (int i = 1; i < _models.Length; i++)
                {
                    if (_models[i] != null) _models[i].SetActive(i == item);
                }
            }
            bool ready = item < _models.Length && _models[item] != null;
            if (!ready) return false;

            if (dt > 0f) _spinDeg = Mathf.Repeat(_spinDeg + SpinDegPerSec * dt, 360f);
            if (_pivot != null) _pivot.localRotation = Quaternion.Euler(0f, _spinDeg, 0f);

            // 灯光只在同步渲染期间启用，避免影响主相机场景光照
            SetLightsEnabled(true);
            _camera.Render();
            SetLightsEnabled(false);
            return true;
        }

        /// <summary>隐藏预览（槽不可见或空槽）。</summary>
        public void Hide()
        {
            if (_shownItem != 0)
            {
                _shownItem = 0;
                _spinDeg = 0f;
                for (int i = 1; i < _models.Length; i++)
                {
                    if (_models[i] != null) _models[i].SetActive(false);
                }
            }
        }

        /// <summary>销毁预览场景、释放 RT 并恢复被排除层的主相机 cullingMask。</summary>
        public void Dispose()
        {
            foreach (KeyValuePair<Camera, int> kv in _restoreMasks)
            {
                if (kv.Key != null) kv.Key.cullingMask = kv.Value;
            }
            _restoreMasks.Clear();
            if (_camera != null) _camera.targetTexture = null;
            if (_root != null) DestroyObj(_root);
            if (Texture != null)
            {
                Texture.Release();
                DestroyObj(Texture);
            }
            Texture = null;
            _root = null;
            _pivot = null;
            _camera = null;
            _lights = null;
            for (int i = 0; i < _models.Length; i++) _models[i] = null;
            _shownItem = 0;
            _spinDeg = 0f;
            _built = false;
        }

        // ---------- 内部实现 ----------

        private void EnsureBuilt()
        {
            if (_built) return;
            _built = true;

            Texture = new RenderTexture(TextureSize, TextureSize, 16, RenderTextureFormat.ARGB32);
            Texture.name = "ItemSlotPreviewRT";
            Texture.antiAliasing = 1;
            Texture.useMipMap = false;
            Texture.wrapMode = TextureWrapMode.Clamp;
            Texture.filterMode = FilterMode.Bilinear;
            Texture.Create();

            _root = new GameObject("ItemSlotPreview");
            _root.transform.position = RootPosition;

            var camGo = new GameObject("PreviewCamera");
            camGo.transform.SetParent(_root.transform, false);
            camGo.transform.localPosition = new Vector3(0f, CamHeight, CamDistance);
            camGo.transform.localRotation = Quaternion.LookRotation(new Vector3(0f, -CamHeight, -CamDistance));
            _camera = camGo.AddComponent<Camera>();
            _camera.enabled = false;
            _camera.targetTexture = Texture;
            _camera.clearFlags = CameraClearFlags.SolidColor;
            _camera.backgroundColor = new Color(0.07f, 0.08f, 0.11f, 1f);
            _camera.orthographic = true;
            _camera.orthographicSize = OrthoSize;
            _camera.nearClipPlane = 0.05f;
            _camera.farClipPlane = 20f;
            _camera.cullingMask = 1 << PreviewLayer;
            _camera.depth = -20f;
            _camera.allowHDR = false;
            _camera.allowMSAA = false;
            _camera.useOcclusionCulling = false;

            _lights = new Light[]
            {
                CreateLight("PreviewKeyLight", new Vector3(30f, 200f, 0f), 1.25f),
                CreateLight("PreviewFillLight", new Vector3(20f, 40f, 0f), 0.45f),
            };

            var pivotGo = new GameObject("Pivot");
            pivotGo.transform.SetParent(_root.transform, false);
            _pivot = pivotGo.transform;

            for (byte item = 1; item <= 3; item++) CreatePreviewModel(item);

            SetLayerRecursive(_root.transform, PreviewLayer);
            ExcludePreviewLayerFromCameras();
        }

        private Light CreateLight(string name, Vector3 localEuler, float intensity)
        {
            var go = new GameObject(name);
            go.transform.SetParent(_root.transform, false);
            go.transform.localRotation = Quaternion.Euler(localEuler);
            Light l = go.AddComponent<Light>();
            l.type = LightType.Directional;
            l.color = Color.white;
            l.intensity = intensity;
            l.shadows = LightShadows.None;
            l.cullingMask = 1 << PreviewLayer;
            l.enabled = false;
            return l;
        }

        private void CreatePreviewModel(byte item)
        {
            string path = ModelResourcePath(item);
            if (string.IsNullOrEmpty(path)) return;
            GameObject prefab = Resources.Load<GameObject>(path);
            if (prefab == null) return;

            var holder = new GameObject("PreviewModel_" + item);
            holder.transform.SetParent(_pivot, false);
            GameObject inst = Object.Instantiate(prefab, holder.transform);
            inst.name = prefab.name;
            inst.transform.localPosition = Vector3.zero;
            inst.transform.localRotation = Quaternion.identity;
            inst.transform.localScale = Vector3.one;

            Renderer[] renderers = inst.GetComponentsInChildren<Renderer>(true);
            if (renderers.Length == 0)
            {
                DestroyObj(holder);
                return;
            }
            Bounds b = renderers[0].bounds;
            for (int i = 1; i < renderers.Length; i++) b.Encapsulate(renderers[i].bounds);
            Vector3 centerLocal = b.center - holder.transform.position;
            float maxDim = Mathf.Max(b.size.x, Mathf.Max(b.size.y, b.size.z));
            float scale = maxDim > 1e-4f ? ModelMaxExtent / maxDim : 1f;
            inst.transform.localScale = Vector3.one * scale;
            inst.transform.localPosition = -centerLocal * scale;

            holder.SetActive(false);
            _models[item] = holder;
        }

        private void SetLightsEnabled(bool enabled)
        {
            if (_lights == null) return;
            for (int i = 0; i < _lights.Length; i++)
            {
                if (_lights[i] != null) _lights[i].enabled = enabled;
            }
        }

        private void ExcludePreviewLayerFromCameras()
        {
            int bit = 1 << PreviewLayer;
            ExcludeCamera(Camera.main, bit);
            Camera[] all = Camera.allCameras;
            for (int i = 0; i < all.Length; i++) ExcludeCamera(all[i], bit);
        }

        private void ExcludeCamera(Camera cam, int bit)
        {
            if (cam == null || cam == _camera) return;
            if ((cam.cullingMask & bit) == 0) return;
            if (!_restoreMasks.ContainsKey(cam)) _restoreMasks[cam] = cam.cullingMask;
            cam.cullingMask &= ~bit;
        }

        private static void SetLayerRecursive(Transform t, int layer)
        {
            t.gameObject.layer = layer;
            for (int i = 0; i < t.childCount; i++) SetLayerRecursive(t.GetChild(i), layer);
        }

        private static void DestroyObj(Object obj)
        {
            if (obj == null) return;
            if (Application.isPlaying) Object.Destroy(obj);
            else Object.DestroyImmediate(obj);
        }
    }
}
