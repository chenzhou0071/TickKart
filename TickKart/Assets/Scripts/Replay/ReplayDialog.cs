using System;
using System.Globalization;
using TickKart.Game;
using UnityEngine;

namespace TickKart.Replay
{
    /// <summary>
    /// 回放列表弹窗（IMGUI；Model.Visible 时绘制）：
    /// 全屏半透明遮罩 + 居中面板；下载模式列服务端回放（下载/下载中/已下载/重试），
    /// 播放模式列本地 *.tkr（合法可播放、损坏红字不可点），底部刷新/关闭。
    /// DefaultExecutionOrder(-100) 保证 OnGUI 先于 LobbyPanel 执行：末尾的全屏透明按钮先占 hotControl，
    /// 拦住面板外点击穿透到大厅按钮，同时面板内控件先绘制所以自身可点。
    /// </summary>
    [DefaultExecutionOrder(-100)]
    public sealed class ReplayDialog : MonoBehaviour
    {
        public ReplayDialogModel Model = new ReplayDialogModel();
        public Action<string> OnReplayDownloadPick;
        public Action<string> OnReplayPlayPick;
        public Action OnReplayDialogRefresh;
        public Action OnReplayDialogClose;

        private Vector2 _scroll;
        private Font _font;
        private Texture2D _bgTex;
        private bool _built;
        private GUIStyle _title, _small, _row, _yellow, _red, _button, _buttonSmall;

        private void OnGUI()
        {
            if (Model == null || !Model.Visible) return;
            EnsureBuilt();
            var full = new Rect(0f, 0f, Screen.width, Screen.height);
            DrawPanel(full, new Color(0f, 0f, 0f, 0.55f));

            float w = Mathf.Min(720f, Screen.width - 32f);
            float h = Mathf.Min(460f, Screen.height - 32f);
            var panel = new Rect((Screen.width - w) * 0.5f, (Screen.height - h) * 0.5f, w, h);
            DrawPanel(panel, new Color(0.05f, 0.06f, 0.09f, 0.94f));

            bool download = Model.Mode == ReplayDialogMode.Download;
            _title.normal.textColor = Color.white;
            GUI.Label(new Rect(panel.x + 18f, panel.y + 10f, w - 36f, 32f),
                download ? "下载回放" : "播放回放", _title);
            if (!string.IsNullOrEmpty(Model.StatusText))
            {
                _yellow.normal.textColor = new Color(1f, 0.85f, 0.45f);
                GUI.Label(new Rect(panel.x + 18f, panel.y + 44f, w - 36f, 22f), Model.StatusText, _yellow);
            }

            var view = new Rect(panel.x + 14f, panel.y + 70f, w - 28f, Mathf.Max(60f, h - 124f));
            if (download) DrawDownloadList(view);
            else DrawPlayList(view);

            float by = panel.y + h - 44f;
            if (GUI.Button(new Rect(panel.x + 18f, by, 96f, 32f), "刷新", _button))
            {
                if (OnReplayDialogRefresh != null) OnReplayDialogRefresh();
            }
            if (GUI.Button(new Rect(panel.x + w - 18f - 96f, by, 96f, 32f), "关闭", _button))
            {
                if (OnReplayDialogClose != null) OnReplayDialogClose();
            }

            // 最后铺全屏无样式按钮：面板外点击在此拿到 hotControl（本组件先于 LobbyPanel 执行），拦住穿透
            if (GUI.Button(full, GUIContent.none, GUIStyle.none)) { }
        }

        private void DrawDownloadList(Rect view)
        {
            if (Model.ServerRows.Count == 0)
            {
                _small.normal.textColor = new Color(0.85f, 0.88f, 0.93f);
                GUI.Label(new Rect(view.x + 12f, view.y + 12f, view.width - 24f, 26f), "暂无可用回放", _small);
                return;
            }
            const float rowH = 46f;
            float contentW = view.width - 20f;
            float contentH = Mathf.Max(view.height, Model.ServerRows.Count * rowH);
            _scroll = GUI.BeginScrollView(view, _scroll, new Rect(0f, 0f, contentW, contentH));
            for (int i = 0; i < Model.ServerRows.Count; ++i)
            {
                ReplayServerRow row = Model.ServerRows[i];
                float y = i * rowH;
                string info = FormatTime(row.Time) + "  " + row.Room + "  " + row.Track + "  "
                    + row.Players + "  " + FormatDurationMs(row.DurationMs) + "  " + FormatSize(row.Size);
                _row.normal.textColor = new Color(0.9f, 0.92f, 0.96f);
                GUI.Label(new Rect(8f, y + 4f, contentW - 136f, 24f), info, _row);

                if (row.State == ReplayRowState.None || row.State == ReplayRowState.Failed)
                {
                    string label = row.State == ReplayRowState.Failed ? "重试" : "下载";
                    if (GUI.Button(new Rect(contentW - 100f, y + 6f, 84f, 30f), label, _buttonSmall))
                    {
                        if (OnReplayDownloadPick != null) OnReplayDownloadPick(row.Id);
                    }
                    if (row.State == ReplayRowState.Failed && !string.IsNullOrEmpty(row.Error))
                    {
                        _red.normal.textColor = new Color(1f, 0.45f, 0.42f);
                        GUI.Label(new Rect(8f, y + 26f, contentW - 120f, 16f), row.Error, _red);
                    }
                }
                else if (row.State == ReplayRowState.Downloading)
                {
                    _small.normal.textColor = new Color(0.75f, 0.85f, 1f);
                    GUI.Label(new Rect(contentW - 124f, y + 10f, 116f, 24f),
                        "下载中 " + Mathf.RoundToInt(Mathf.Clamp01(row.Progress) * 100f) + "%", _small);
                }
                else
                {
                    _small.normal.textColor = new Color(0.55f, 0.95f, 0.60f);
                    GUI.Label(new Rect(contentW - 100f, y + 10f, 92f, 24f), "已下载", _small);
                }
            }
            GUI.EndScrollView();
        }

        private void DrawPlayList(Rect view)
        {
            if (Model.LocalRows.Count == 0)
            {
                _small.normal.textColor = new Color(0.85f, 0.88f, 0.93f);
                GUI.Label(new Rect(view.x + 12f, view.y + 12f, view.width - 24f, 26f), "本地还没有下载的回放", _small);
                return;
            }
            const float rowH = 38f;
            float contentW = view.width - 20f;
            float contentH = Mathf.Max(view.height, Model.LocalRows.Count * rowH);
            _scroll = GUI.BeginScrollView(view, _scroll, new Rect(0f, 0f, contentW, contentH));
            for (int i = 0; i < Model.LocalRows.Count; ++i)
            {
                ReplayLocalRow row = Model.LocalRows[i];
                float y = i * rowH;
                if (!row.Valid)
                {
                    _red.normal.textColor = new Color(1f, 0.45f, 0.42f);
                    string bad = FormatTime(row.Time) + "  " + row.Id + "  损坏：" + row.Error;
                    GUI.Label(new Rect(8f, y + 6f, contentW - 16f, 24f), bad, _red);
                    continue;
                }
                string info = FormatTime(row.Time) + "  " + row.Room + "  " + row.Players + "  "
                    + FormatDurationMs(row.DurationMs) + "  " + FormatSize(row.Size);
                _row.normal.textColor = new Color(0.9f, 0.92f, 0.96f);
                GUI.Label(new Rect(8f, y + 6f, contentW - 112f, 24f), info, _row);
                if (GUI.Button(new Rect(contentW - 96f, y + 4f, 84f, 30f), "播放", _buttonSmall))
                {
                    if (OnReplayPlayPick != null) OnReplayPlayPick(row.Path);
                }
            }
            GUI.EndScrollView();
        }

        private static string FormatTime(long unixSec)
        {
            try
            {
                return DateTimeOffset.FromUnixTimeSeconds(unixSec).ToLocalTime()
                    .ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            }
            catch (ArgumentOutOfRangeException)
            {
                return "-";
            }
        }

        private static string FormatDurationMs(int durationMs)
        {
            int total = (int)Mathf.Max(0L, ((long)durationMs + 500L) / 1000L);
            return (total / 60).ToString("00", CultureInfo.InvariantCulture) + ":"
                + (total % 60).ToString("00", CultureInfo.InvariantCulture);
        }

        private static string FormatSize(long size)
        {
            if (size < 0L) size = 0L;
            if (size < 1024L) return size.ToString(CultureInfo.InvariantCulture) + " B";
            if (size < 1024L * 1024L)
                return (size / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " KB";
            return (size / (1024.0 * 1024.0)).ToString("0.00", CultureInfo.InvariantCulture) + " MB";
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
            _small = MakeLabelStyle(14, FontStyle.Normal, TextAnchor.MiddleLeft);
            _small.clipping = TextClipping.Clip;
            _row = MakeLabelStyle(14, FontStyle.Normal, TextAnchor.MiddleLeft);
            _row.clipping = TextClipping.Clip;
            _yellow = MakeLabelStyle(14, FontStyle.Bold, TextAnchor.MiddleLeft);
            _yellow.clipping = TextClipping.Clip;
            _red = MakeLabelStyle(14, FontStyle.Normal, TextAnchor.MiddleLeft);
            _red.clipping = TextClipping.Clip;

            _button = new GUIStyle(GUI.skin.button);
            if (_font != null) _button.font = _font;
            _button.fontSize = 16;
            _button.fontStyle = FontStyle.Bold;
            _buttonSmall = new GUIStyle(GUI.skin.button);
            if (_font != null) _buttonSmall.font = _font;
            _buttonSmall.fontSize = 14;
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
