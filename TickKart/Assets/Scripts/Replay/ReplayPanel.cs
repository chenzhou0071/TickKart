using System;
using System.Globalization;
using TickKart.Game;
using UnityEngine;

namespace TickKart.Replay
{
    /// <summary>
    /// 回放画面 IMGUI 面板（仅 Model.Visible 时绘制）：
    /// 顶部控制条（播放/暂停、进度 Slider、时间 mm:ss、倍速 x1/x2/x4、退出回放、操作提示）+ 左下角车辆列表（名次 + 昵称 + 道具名，点击切车，聚焦高亮，不显示动物/颜色；已完赛车灰显不可点）+ 自由视角中心准星（FPS 式）；
    /// IsPointerOverUi 供相机/点击判定复用同一组 BarRect()/ListRect()。
    /// </summary>
    public sealed class ReplayPanel : MonoBehaviour
    {
        public ReplayPanelModel Model = new ReplayPanelModel();
        public Action OnTogglePlay;
        public Action<float> OnSeek;
        public Action OnCycleSpeed;
        public Action OnExitReplay;
        public Action<int> OnSelectSlot;

        /// <summary>Slider 拖动中（供 NetworkRunner.UpdateReplay 跳过 Advance，时间只由 Slider 回调驱动）。</summary>
        public bool Dragging { get; private set; }

        private Font _font;
        private Texture2D _bgTex;
        private bool _built;
        private GUIStyle _title, _listTitle, _small, _hint, _button, _carButton;

        private Rect BarRect()
        {
            float barW = Mathf.Min(760f, Screen.width - 32f);
            const float barH = 56f;
            return new Rect((Screen.width - barW) * 0.5f, 12f, barW, barH);
        }

        private Rect ListRect()
        {
            int rows = Model != null && Model.Cars != null ? Model.Cars.Count : 0;
            float h = 34f + rows * 26f + 10f;
            return new Rect(16f, Screen.height - h - 16f, 300f, h);
        }

        /// <summary>Input System 屏幕坐标（左下原点）是否落在控制条/车辆列表内或正被 IMGUI 控件占用。</summary>
        public bool IsPointerOverUi(Vector2 screenPos)
        {
            if (Model == null || !Model.Visible) return false;
            var gui = new Vector2(screenPos.x, Screen.height - screenPos.y);
            if (GUIUtility.hotControl != 0) return true;
            return BarRect().Contains(gui) || ListRect().Contains(gui);
        }

        /// <summary>秒 → mm:ss（向下取整补零）。</summary>
        public static string FormatMmSs(float sec)
        {
            int total = Mathf.Max(0, Mathf.FloorToInt(sec));
            return (total / 60).ToString("00", CultureInfo.InvariantCulture) + ":"
                + (total % 60).ToString("00", CultureInfo.InvariantCulture);
        }

        private void OnGUI()
        {
            if (Model == null || !Model.Visible) return;
            EnsureBuilt();
            DrawBar();
            DrawCarList();
            if (Model.FreeMode) DrawCrosshair();
        }

        private void DrawBar()
        {
            Rect bar = BarRect();
            DrawPanel(bar, new Color(0.05f, 0.06f, 0.09f, 0.78f));
            float rowY = bar.y + 8f;
            const float ctrlH = 34f;
            const float gap = 8f;
            float x = bar.x + 10f;

            // ① 播放/暂停
            if (GUI.Button(new Rect(x, rowY, 84f, ctrlH), Model.Playing ? "暂停" : "播放", _button))
            {
                if (OnTogglePlay != null) OnTogglePlay();
            }
            x += 84f + gap;

            // ② 进度 Slider（③ 时间 112 + ④ 倍速 56 + ⑤ 退出 92 占右侧）
            float rightW = 112f + gap + 56f + gap + 92f;
            float sliderW = Mathf.Max(40f, bar.x + bar.width - 10f - rightW - x);
            var sliderRect = new Rect(x, rowY + 4f, sliderW, ctrlH - 8f);
            float dur = Mathf.Max(0.0001f, Model.Duration);
            float v = GUI.HorizontalSlider(sliderRect, Mathf.Clamp(Model.Time, 0f, dur), 0f, dur);
            if (!Mathf.Approximately(v, Model.Time))
            {
                float seekTo = Mathf.Clamp(v, 0f, Model.Duration);
                Model.Time = seekTo;
                if (OnSeek != null) OnSeek(seekTo);
            }
            Event ev = Event.current;
            if (ev != null)
            {
                if (ev.type == EventType.MouseDown || ev.type == EventType.MouseDrag)
                {
                    if (sliderRect.Contains(ev.mousePosition)
                        || (GUIUtility.hotControl != 0 && bar.Contains(ev.mousePosition)))
                    {
                        Dragging = true;
                    }
                }
                else if (ev.type == EventType.MouseUp
                    || (ev.type == EventType.Repaint && GUIUtility.hotControl == 0))
                {
                    Dragging = false;
                }
            }
            x += sliderW + gap;

            // ③ 时间 mm:ss / mm:ss
            _small.normal.textColor = new Color(0.9f, 0.92f, 0.96f);
            GUI.Label(new Rect(x, rowY, 112f, ctrlH),
                FormatMmSs(Model.Time) + " / " + FormatMmSs(Model.Duration), _small);
            x += 112f + gap;

            // ④ 倍速 x1/x2/x4
            if (GUI.Button(new Rect(x, rowY, 56f, ctrlH), "x" + Model.Speed, _button))
            {
                if (OnCycleSpeed != null) OnCycleSpeed();
            }
            x += 56f + gap;

            // ⑤ 退出回放
            if (GUI.Button(new Rect(x, rowY, 92f, ctrlH), "退出回放", _button))
            {
                if (OnExitReplay != null) OnExitReplay();
            }

            // 第二行小字操作提示
            string hint = Model.FreeMode
                ? "按 W 朝视角方向移动 · S 后退 · A/D 平移 · 空格 上升 · 左 Shift 下降 · 鼠标转视角 · 左键/右键 回原车 · 按 · 显示鼠标"
                : "左键 上一辆 · 右键 下一辆 · 按 WASD 进入自由视角 · 点击列表切车 · 灰显为已完赛车";
            _hint.normal.textColor = new Color(0.75f, 0.80f, 0.88f);
            GUI.Label(new Rect(bar.x + 12f, bar.y + 36f, bar.width - 24f, 18f), hint, _hint);
        }

        private void DrawCarList()
        {
            Rect list = ListRect();
            DrawPanel(list, new Color(0.05f, 0.06f, 0.09f, 0.72f));
            _listTitle.normal.textColor = Color.white;
            GUI.Label(new Rect(list.x + 12f, list.y + 4f, list.width - 24f, 26f), "车辆", _listTitle);
            float y = list.y + 34f;
            for (int i = 0; i < Model.Cars.Count; ++i)
            {
                ReplayCarRow row = Model.Cars[i];
                bool finished = row.Finished;
                bool focused = row.Slot == Model.FocusSlot && !finished;
                string itemText = HudMath.ItemDisplayName(row.Item);
                if (string.IsNullOrEmpty(itemText)) itemText = "—";
                string name = string.IsNullOrEmpty(row.Name) ? ("车 " + row.Slot) : row.Name;
                int rank = row.Rank > 0 ? row.Rank : row.Slot + 1;
                string line = (focused ? "▶ " : "  ") + rank + "  " + name + "  " + itemText;
                Color color = finished ? new Color(0.55f, 0.58f, 0.62f, 0.75f)
                    : (focused ? new Color(1f, 0.85f, 0.3f) : new Color(0.9f, 0.92f, 0.96f));
                _carButton.normal.textColor = color;
                _carButton.hover.textColor = color;
                _carButton.active.textColor = color;
                if (GUI.Button(new Rect(list.x + 8f, y, list.width - 16f, 24f), line, _carButton))
                {
                    if (!finished && OnSelectSlot != null) OnSelectSlot(row.Slot);
                }
                y += 26f;
            }
        }

        private void DrawCrosshair()
        {
            float cx = Screen.width * 0.5f;
            float cy = Screen.height * 0.5f;
            const float arm = 9f;
            const float gap = 4f;
            const float thick = 2f;
            Color old = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, 0.65f);
            DrawCrossArm(cx - gap - arm, cy - thick * 0.5f, arm, thick, 1f);
            DrawCrossArm(cx + gap, cy - thick * 0.5f, arm, thick, 1f);
            DrawCrossArm(cx - thick * 0.5f, cy - gap - arm, thick, arm, 1f);
            DrawCrossArm(cx - thick * 0.5f, cy + gap, thick, arm, 1f);
            GUI.color = new Color(1f, 1f, 1f, 0.95f);
            DrawCrossArm(cx - gap - arm, cy - thick * 0.5f, arm, thick, 0f);
            DrawCrossArm(cx + gap, cy - thick * 0.5f, arm, thick, 0f);
            DrawCrossArm(cx - thick * 0.5f, cy - gap - arm, thick, arm, 0f);
            DrawCrossArm(cx - thick * 0.5f, cy + gap, thick, arm, 0f);
            GUI.color = old;
        }

        private void DrawCrossArm(float x, float y, float w, float h, float pad)
        {
            GUI.DrawTexture(new Rect(x - pad, y - pad, w + pad * 2f, h + pad * 2f), _bgTex);
        }

        private void DrawPanel(Rect rect, Color color)
        {
            Color old = GUI.color;
            GUI.color = color;
            GUI.DrawTexture(rect, _bgTex);
            GUI.color = old;
        }

        private void EnsureBuilt()
        {
            if (_built) return;
            _built = true;
            _font = Font.CreateDynamicFontFromOSFont(new[] { "Microsoft YaHei", "SimHei", "Noto Sans CJK SC", "Arial" }, 16);
            _bgTex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            _bgTex.SetPixel(0, 0, Color.white);
            _bgTex.Apply();

            _title = MakeLabelStyle(20, FontStyle.Bold, TextAnchor.MiddleLeft);
            _listTitle = MakeLabelStyle(15, FontStyle.Bold, TextAnchor.MiddleLeft);
            _small = MakeLabelStyle(14, FontStyle.Normal, TextAnchor.MiddleLeft);
            _small.clipping = TextClipping.Clip;
            _hint = MakeLabelStyle(12, FontStyle.Normal, TextAnchor.MiddleLeft);
            _hint.clipping = TextClipping.Clip;

            _button = new GUIStyle(GUI.skin.button);
            if (_font != null) _button.font = _font;
            _button.fontSize = 15;
            _button.fontStyle = FontStyle.Bold;

            _carButton = new GUIStyle(GUI.skin.button);
            if (_font != null) _carButton.font = _font;
            _carButton.fontSize = 14;
            _carButton.alignment = TextAnchor.MiddleLeft;
        }

        private GUIStyle MakeLabelStyle(int size, FontStyle fs, TextAnchor anchor)
        {
            var st = new GUIStyle(GUI.skin.label);
            if (_font != null) st.font = _font;
            st.fontSize = size;
            st.fontStyle = fs;
            st.alignment = anchor;
            st.wordWrap = false;
            st.normal.textColor = Color.white;
            return st;
        }

        private void OnDestroy()
        {
            if (_bgTex != null) Destroy(_bgTex);
            if (_font != null) Destroy(_font);
        }
    }
}
