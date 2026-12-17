using UnityEngine;
using UnityEngine.Rendering;

namespace TickKart.Game
{
    /// <summary>
    /// S2 赛道占位渲染（纯代码生成，无 Collider；物理全在服务端）：
    /// 大地面（覆盖赛道包围盒 + 200m 边距）+ 按中心线生成的路面带（宽 road_width，深灰）
    /// + 两侧亮色边界窄带（宽 EdgeWidth）+ 起终点白色横线。
    /// 路面/边界为闭合带状 Mesh：N 段首尾各多 1 环（N+1 环 × 2 顶点），三角面 6N。
    /// </summary>
    public static class TrackVisual
    {
        public const float RoadY = 0.02f;
        public const float EdgeY = 0.025f;
        public const float StartLineY = 0.04f;
        public const float EdgeWidth = 0.45f;

        private static readonly Color GroundColor = new Color(0.13f, 0.16f, 0.14f);
        private static readonly Color RoadColor = new Color(0.22f, 0.23f, 0.25f);
        private static readonly Color EdgeColor = new Color(0.95f, 0.80f, 0.18f);
        private static readonly Color StartLineColor = new Color(0.95f, 0.95f, 0.95f);

        public static GameObject Build(TrackData track, Transform parent = null)
        {
            var root = new GameObject("TrackVisual");
            if (parent != null) root.transform.SetParent(parent, false);

            BuildGround(track, root.transform);
            float half = track.RoadWidth * 0.5f;
            BuildStrip(track, root.transform, "Road", -half, half, RoadY, RoadColor);
            BuildStrip(track, root.transform, "EdgeLeft", -(half + EdgeWidth), -half, EdgeY, EdgeColor);
            BuildStrip(track, root.transform, "EdgeRight", half, half + EdgeWidth, EdgeY, EdgeColor);
            BuildStartLine(track, root.transform);
            return root;
        }

        private static void BuildGround(TrackData track, Transform parent)
        {
            float minX = float.MaxValue, maxX = float.MinValue;
            float minZ = float.MaxValue, maxZ = float.MinValue;
            for (int i = 0; i < track.Points.Count; i++)
            {
                TrackData.TrackPoint p = track.Points[i];
                if (p.X < minX) minX = p.X;
                if (p.X > maxX) maxX = p.X;
                if (p.Z < minZ) minZ = p.Z;
                if (p.Z > maxZ) maxZ = p.Z;
            }
            const float Margin = 200f;
            float cx = (minX + maxX) * 0.5f;
            float cz = (minZ + maxZ) * 0.5f;
            float sx = (maxX - minX) + Margin * 2f;
            float sz = (maxZ - minZ) + Margin * 2f;
            PlaceholderRacer.CreatePart(parent, "Ground", new Vector3(cx, -0.25f, cz), new Vector3(sx, 0.5f, sz), GroundColor);
        }

        /// <summary>沿闭合中心线生成带状网格：innerOffset/outerOffset 为横向偏移（右正，米）。</summary>
        private static void BuildStrip(TrackData track, Transform parent, string name,
            float innerOffset, float outerOffset, float y, Color color)
        {
            int n = track.Points.Count;
            var verts = new Vector3[(n + 1) * 2];
            var tris = new int[n * 6];
            for (int i = 0; i <= n; i++)
            {
                TrackData.TrackPoint p = track.Points[i % n];
                TrackData.TrackPoint nxt = track.Points[(i + 1) % n];
                float tx = nxt.X - p.X;
                float tz = nxt.Z - p.Z;
                float tl = Mathf.Sqrt(tx * tx + tz * tz);
                if (tl > 1e-9f) { tx /= tl; tz /= tl; }
                else { tx = 0f; tz = 1f; }
                float rx = tz;   // 右侧法线 (tz, -tx)
                float rz = -tx;
                verts[i * 2] = new Vector3(p.X + rx * innerOffset, y, p.Z + rz * innerOffset);
                verts[i * 2 + 1] = new Vector3(p.X + rx * outerOffset, y, p.Z + rz * outerOffset);
            }
            for (int i = 0; i < n; i++)
            {
                int a = i * 2;             // inner_i
                int b = i * 2 + 1;         // outer_i
                int c = (i + 1) * 2;       // inner_{i+1}
                int d = (i + 1) * 2 + 1;   // outer_{i+1}
                int t = i * 6;
                // Unity 左手系：从上方俯视为顺时针正面（法线 +Y）
                tris[t] = a; tris[t + 1] = c; tris[t + 2] = b;
                tris[t + 3] = b; tris[t + 4] = c; tris[t + 5] = d;
            }
            var mesh = new Mesh { name = name };
            if (verts.Length > 65000) mesh.indexFormat = IndexFormat.UInt32;
            mesh.vertices = verts;
            mesh.triangles = tris;
            var normals = new Vector3[verts.Length];
            for (int i = 0; i < normals.Length; i++) normals[i] = Vector3.up;
            mesh.normals = normals;
            mesh.RecalculateBounds();

            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = CreateMaterial(color);
            mr.shadowCastingMode = ShadowCastingMode.Off;
            mr.receiveShadows = false;
        }

        private static void BuildStartLine(TrackData track, Transform parent)
        {
            TrackData.TrackPoint p0 = track.Points[0];
            TrackData.TrackPoint p1 = track.Points[1 % track.Points.Count];
            float yawDeg = Mathf.Atan2(p1.X - p0.X, p1.Z - p0.Z) * Mathf.Rad2Deg;
            GameObject go = PlaceholderRacer.CreatePart(parent, "StartLine",
                new Vector3(p0.X, StartLineY, p0.Z),
                new Vector3(track.RoadWidth, 0.06f, 1.2f), StartLineColor);
            go.transform.localRotation = Quaternion.Euler(0f, yawDeg, 0f);
        }

        private static Material CreateMaterial(Color color)
        {
            Material template = Resources.Load<Material>("PlaceholderLit");
            Material mat = template != null ? new Material(template) : null;
            if (mat == null)
            {
                Shader shader = PlaceholderRacer.LitShader();
                if (shader != null) mat = new Material(shader);
            }
            if (mat != null)
            {
                if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", color);
                mat.color = color;
            }
            return mat;
        }
    }
}
