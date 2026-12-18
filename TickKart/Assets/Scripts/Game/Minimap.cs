using System.Collections.Generic;
using UnityEngine;

namespace TickKart.Game
{
    /// <summary>
    /// S2 基础小地图（IMGUI，S6 再优化 UI）：
    /// 位于右上角「剩余时间」面板正下方（x=Screen.width-236, y=70，220×220）；
    /// 预渲染赛道中心线轮廓（起点白点）；按插值快照位置画所有车辆圆点，
    /// 当前观察目标（本机或观战目标）用带朝向的箭头高亮。
    /// </summary>
    public sealed class Minimap : MonoBehaviour
    {
        public MinimapModel Model = new MinimapModel();

        private const float Size = 220f;
        private const float Margin = 16f;
        private const float Top = 70f; // 16(顶边距) + 46(剩余时间面板高) + 8(间距)
        private const float Padding = 14f;
        private const int MarkerSize = 10;
        private const int ArrowSize = 16;

        private Font _font;
        private Texture2D _bgTex;
        private Texture2D _dotTex;
        private Texture2D _arrowTex;
        private Texture2D _mapTex;
        private bool _built;
        private TrackData _renderedTrack;
        private float _minX, _maxX, _minZ, _maxZ;
        private GUIStyle _title;

        private void OnGUI()
        {
            if (Model == null || !Model.Visible || Model.Track == null || Model.Track.Points.Count == 0) return;
            EnsureBuilt();
            if (_renderedTrack != Model.Track) BuildMapTexture(Model.Track);
            var panel = new Rect(Screen.width - Size - Margin, Top, Size, Size);

            Color old = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, 0.42f);
            GUI.DrawTexture(panel, _bgTex);
            GUI.color = old;
            GUI.DrawTexture(panel, _mapTex);
            GUI.Label(new Rect(panel.x + 8f, panel.y + 6f, 120f, 20f), "小地图", _title);

            // 其他车先画成小圆点，当前观察目标最后画箭头以覆盖在最上层
            for (int i = 0; i < Model.Karts.Count; i++)
            {
                MinimapKart k = Model.Karts[i];
                if (k.Slot == Model.ViewSlot) continue;
                Vector2 p = HudMath.WorldToMap(k.X, k.Z, _minX, _maxX, _minZ, _maxZ, panel, Padding);
                Color oldColor = GUI.color;
                GUI.color = new Color(0.82f, 0.86f, 0.92f, 0.85f);
                GUI.DrawTexture(new Rect(p.x - MarkerSize * 0.5f, p.y - MarkerSize * 0.5f, MarkerSize, MarkerSize), _dotTex);
                GUI.color = oldColor;
            }
            for (int i = 0; i < Model.Karts.Count; i++)
            {
                MinimapKart k = Model.Karts[i];
                if (k.Slot != Model.ViewSlot) continue;
                Vector2 p = HudMath.WorldToMap(k.X, k.Z, _minX, _maxX, _minZ, _maxZ, panel, Padding);
                Matrix4x4 oldMatrix = GUI.matrix;
                GUIUtility.RotateAroundPivot(k.Yaw * Mathf.Rad2Deg, p);
                Color oldColor = GUI.color;
                GUI.color = Model.Spectating
                    ? new Color(1f, 0.88f, 0.25f, 1f)   // 观战目标：黄色箭头
                    : new Color(0.30f, 0.85f, 1f, 1f);  // 本机：青色箭头（箭头指向 = 朝向）
                GUI.DrawTexture(new Rect(p.x - ArrowSize * 0.5f, p.y - ArrowSize * 0.5f, ArrowSize, ArrowSize), _arrowTex);
                GUI.color = oldColor;
                GUI.matrix = oldMatrix;
            }
        }

        /// <summary>把赛道中心线预渲染到 220×220 透明贴图（每步抽样约 250 段，含闭环与起点白点）。</summary>
        private void BuildMapTexture(TrackData track)
        {
            _renderedTrack = track;
            int w = (int)Size, h = (int)Size;
            if (_mapTex == null)
            {
                _mapTex = new Texture2D(w, h, TextureFormat.RGBA32, false);
                _mapTex.wrapMode = TextureWrapMode.Clamp;
                _mapTex.filterMode = FilterMode.Bilinear;
            }
            List<TrackData.TrackPoint> pts = track.Points;
            _minX = _maxX = pts[0].X;
            _minZ = _maxZ = pts[0].Z;
            for (int i = 1; i < pts.Count; i++)
            {
                if (pts[i].X < _minX) _minX = pts[i].X;
                if (pts[i].X > _maxX) _maxX = pts[i].X;
                if (pts[i].Z < _minZ) _minZ = pts[i].Z;
                if (pts[i].Z > _maxZ) _maxZ = pts[i].Z;
            }

            var px = new Color32[w * h];
            var clear = new Color32(0, 0, 0, 0);
            for (int i = 0; i < px.Length; i++) px[i] = clear;
            var road = new Color32(165, 180, 200, 235);
            var start = new Color32(245, 248, 255, 255);

            var panel = new Rect(0f, 0f, Size, Size);
            int step = Mathf.Max(1, pts.Count / 256);
            Vector2 prev = default;
            bool hasPrev = false;
            for (int i = 0; i < pts.Count; i += step)
            {
                Vector2 s = HudMath.WorldToMap(pts[i].X, pts[i].Z, _minX, _maxX, _minZ, _maxZ, panel, Padding);
                Vector2 cur = new Vector2(s.x, h - 1f - s.y); // 纹理原点在左下，翻转 Y
                if (hasPrev) StampSegment(px, w, h, prev, cur, 1.8f, road);
                prev = cur;
                hasPrev = true;
            }
            Vector2 startScreen = HudMath.WorldToMap(pts[0].X, pts[0].Z, _minX, _maxX, _minZ, _maxZ, panel, Padding);
            Vector2 first = new Vector2(startScreen.x, h - 1f - startScreen.y);
            if (hasPrev) StampSegment(px, w, h, prev, first, 1.8f, road);
            StampDisc(px, w, h, first, 3.2f, start);

            _mapTex.SetPixels32(px);
            _mapTex.Apply();
        }

        private static void StampSegment(Color32[] px, int w, int h, Vector2 a, Vector2 b, float radius, Color32 col)
        {
            int steps = Mathf.Max(1, Mathf.CeilToInt(Vector2.Distance(a, b) * 1.5f));
            for (int s = 0; s <= steps; s++)
            {
                Vector2 q = Vector2.Lerp(a, b, s / (float)steps);
                StampDisc(px, w, h, q, radius, col);
            }
        }

        private static void StampDisc(Color32[] px, int w, int h, Vector2 center, float radius, Color32 col)
        {
            int r = Mathf.CeilToInt(radius);
            int cx = Mathf.RoundToInt(center.x);
            int cy = Mathf.RoundToInt(center.y);
            float r2 = radius * radius;
            for (int dy = -r; dy <= r; dy++)
            {
                int y = cy + dy;
                if (y < 0 || y >= h) continue;
                for (int dx = -r; dx <= r; dx++)
                {
                    if (dx * dx + dy * dy > r2) continue;
                    int x = cx + dx;
                    if (x < 0 || x >= w) continue;
                    px[y * w + x] = col;
                }
            }
        }

        private void EnsureBuilt()
        {
            if (_built) return;
            _built = true;
            _font = Font.CreateDynamicFontFromOSFont(new[] { "Microsoft YaHei", "SimHei", "Noto Sans CJK SC", "Arial" }, 12);
            _bgTex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            _bgTex.SetPixel(0, 0, Color.white);
            _bgTex.Apply();
            _dotTex = BuildDiscTexture(MarkerSize);
            _arrowTex = BuildArrowTexture(ArrowSize);
            _title = new GUIStyle(GUI.skin.label);
            if (_font != null) _title.font = _font;
            _title.fontSize = 12;
            _title.fontStyle = FontStyle.Bold;
            _title.alignment = TextAnchor.UpperLeft;
            _title.normal.textColor = new Color(0.85f, 0.90f, 0.96f);
        }

        private static Texture2D BuildDiscTexture(int size)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            var px = new Color32[size * size];
            var clear = new Color32(0, 0, 0, 0);
            float c = (size - 1) * 0.5f;
            float radius = size * 0.42f;
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dx = x - c;
                    float dy = y - c;
                    float d = Mathf.Sqrt(dx * dx + dy * dy);
                    if (d <= radius) px[y * size + x] = new Color32(255, 255, 255, 255);
                    else if (d <= radius + 1f)
                    {
                        byte a = (byte)Mathf.RoundToInt(255f * (radius + 1f - d));
                        px[y * size + x] = new Color32(255, 255, 255, a);
                    }
                    else px[y * size + x] = clear;
                }
            }
            tex.SetPixels32(px);
            tex.Apply();
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            return tex;
        }

        /// <summary>箭头贴图：尖端朝上（对应 yaw=0 朝 +z），尾部窄矩形。</summary>
        private static Texture2D BuildArrowTexture(int size)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            var px = new Color32[size * size];
            var clear = new Color32(0, 0, 0, 0);
            var white = new Color32(255, 255, 255, 255);
            float half = size * 0.5f;
            for (int y = 0; y < size; y++)
            {
                float v = (y + 0.5f) / size; // 0 底 .. 1 顶
                float halfW = v >= 0.28f ? half * 0.85f * (1f - v) / 0.72f : half * 0.25f;
                for (int x = 0; x < size; x++)
                {
                    float dx = Mathf.Abs(x + 0.5f - half);
                    px[y * size + x] = dx <= halfW ? white : clear;
                }
            }
            tex.SetPixels32(px);
            tex.Apply();
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            return tex;
        }

        private void OnDestroy()
        {
            if (_bgTex != null) Destroy(_bgTex);
            if (_dotTex != null) Destroy(_dotTex);
            if (_arrowTex != null) Destroy(_arrowTex);
            if (_mapTex != null) Destroy(_mapTex);
            if (_font != null) Destroy(_font);
        }
    }
}
