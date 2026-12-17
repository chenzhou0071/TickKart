using UnityEngine;

namespace TickKart.Game
{
    /// <summary>
    /// S1 占位赛车（每个 slot 一个方块，颜色区分；本地玩家略提亮）。
    /// 根节点位于仿真坐标（y=0 地面），车体网格抬高 0.35m 可视化；车头 +z 与 sim forward 约定一致。
    /// 位姿由 NetworkRunner 每帧从 SnapshotBuffer 插值结果写入。
    /// </summary>
    public sealed class PlaceholderRacer : MonoBehaviour
    {
        public byte Slot;
        public bool IsLocal;
        public float LastSpeed;
        public bool Extrapolated;

        public void Apply(float x, float y, float z, float yaw, float speed, bool extrapolated)
        {
            transform.position = new Vector3(x, y, z);
            transform.rotation = Quaternion.Euler(0f, yaw * Mathf.Rad2Deg, 0f);
            LastSpeed = speed;
            Extrapolated = extrapolated;
        }

        public static PlaceholderRacer Create(byte slot, bool isLocal, Color color)
        {
            var root = new GameObject($"Racer_slot{slot}{(isLocal ? "_local" : "")}");
            var racer = root.AddComponent<PlaceholderRacer>();
            racer.Slot = slot;
            racer.IsLocal = isLocal;
            Color bodyColor = isLocal ? Color.Lerp(color, Color.white, 0.2f) : color;
            CreatePart(root.transform, "Body", new Vector3(0f, 0.35f, 0f), new Vector3(1.6f, 0.6f, 2.6f), bodyColor);
            CreatePart(root.transform, "Nose", new Vector3(0f, 0.42f, 1.25f), new Vector3(0.9f, 0.35f, 0.5f), new Color(0.95f, 0.95f, 0.95f));
            return racer;
        }

        /// <summary>运行时创建一个无碰撞的彩色方块视觉件（供场地与车辆共用）。</summary>
        public static GameObject CreatePart(Transform parent, string name, Vector3 localPos, Vector3 localScale, Color color)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = name;
            var col = go.GetComponent<Collider>();
            if (col != null)
            {
                if (Application.isPlaying) Destroy(col);
                else DestroyImmediate(col);
            }
            go.transform.SetParent(parent, false);
            go.transform.localPosition = localPos;
            go.transform.localScale = localScale;
            var mr = go.GetComponent<MeshRenderer>();
            Material mat = null;
            // 优先用 Resources 里的模板材质：保证 URP/Lit 及其变体被打进包（运行时 Shader.Find 在打包后会被裁剪）
            Material template = Resources.Load<Material>("PlaceholderLit");
            if (template != null) mat = new Material(template);
            else
            {
                Shader shader = LitShader();
                if (shader != null) mat = new Material(shader);
            }
            if (mat != null)
            {
                if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", color);
                mat.color = color;
                mr.sharedMaterial = mat;
            }
            return go;
        }

        public static Shader LitShader()
        {
            Shader s = Shader.Find("Universal Render Pipeline/Lit");
            if (s == null) s = Shader.Find("Standard");
            return s;
        }
    }
}
