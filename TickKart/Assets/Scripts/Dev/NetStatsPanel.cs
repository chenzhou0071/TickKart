using System.Globalization;
using UnityEngine;

namespace TickKart.Dev
{
    /// <summary>
    /// S4 网络调试面板数据模型（纯数据；NetworkRunner 每帧填充，NetStatsPanel 只读）。
    /// </summary>
    public sealed class NetStatsModel
    {
        // 注入/网络
        public int InjectDelayMs;
        public float InjectLossPct;
        public float RttMs;
        public float UplinkLossPct;
        public float DownlinkGapPct;
        public int SnapshotLagTicks;

        // 时钟
        public bool ClockSynced;
        public uint EstServerTick;
        public uint TargetPredTick;
        public int LeadTicks;
        public float DriftTicksPerMin;

        // 预测
        public string Mode = "OFF";
        public uint CurPredTick;
        public int UnconfirmedTicks;
        public long Replays;
        public float ReplaysPerSec;
        public float LastReplayFrames;
        public float AvgReplayFrames;

        // 校正
        public long SmallCorr;
        public long HardCorr;
        public float LastCorrM;
        public float MaxCorrM;
        public float HardPerMin;
        public float VisOffM;

        // 面板
        public bool Visible;
    }

    /// <summary>
    /// S4 网络调试面板（IMGUI，仿 Minimap/Hud 风格）：左上（圈数/名次 HUD 正下方）半透明底框 + 三行文本；
    /// 仅当 Model.Visible 时绘制（F1 开关由 NetworkRunner 控制 Model.Visible）；
    /// 只读 Model，不参与玩法，无 Editor-only 依赖。
    /// </summary>
    public sealed class NetStatsPanel : MonoBehaviour
    {
        public NetStatsModel Model;

        // 与 Hud 左缘对齐，位于左上「圈数/名次」HUD（16..104）与居中告警行（112..146）之下，避免互相遮挡
        private const float PosX = 16f;
        private const float PosY = 152f;
        private const float PanelWidth = 760f;
        private const float RowHeight = 22f;
        private const float PaddingX = 10f;
        private const float PaddingY = 9f;

        private Font _font;
        private Texture2D _bgTex;
        private GUIStyle _lineStyle;
        private bool _built;

        private void OnGUI()
        {
            if (Model == null || !Model.Visible) return;
            EnsureBuilt();

            float w = Mathf.Max(200f, Mathf.Min(PanelWidth, Screen.width - 2f * PosX));
            float h = PaddingY * 2f + RowHeight * 3f;
            var panel = new Rect(PosX, PosY, w, h);

            Color old = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, 0.42f);
            GUI.DrawTexture(panel, _bgTex);
            GUI.color = old;

            string line1 = string.Format(CultureInfo.InvariantCulture,
                "S4 STATS [F1] delay={0}ms loss={1:0.#}% rtt={2:0}ms upLoss={3:0.0}% downGap={4:0.0}%",
                Model.InjectDelayMs, Model.InjectLossPct, Model.RttMs, Model.UplinkLossPct, Model.DownlinkGapPct);
            string line2 = string.Format(CultureInfo.InvariantCulture,
                "tick est={0} pred={1} lead={2} snapLag={3} drift={4:0.0}/min",
                Model.EstServerTick, Model.TargetPredTick, Model.LeadTicks, Model.SnapshotLagTicks, Model.DriftTicksPerMin);
            string line3 = string.Format(CultureInfo.InvariantCulture,
                "mode={0} predTick={1} unconf={2} replays={3:0.0}/s avgReplay={4:0.0} small={5} hard={6} ({7:0.0}/min) last={8:0.00}m max={9:0.00}m visOff={10:0.00}m",
                Model.Mode ?? "OFF", Model.CurPredTick, Model.UnconfirmedTicks, Model.ReplaysPerSec, Model.AvgReplayFrames,
                Model.SmallCorr, Model.HardCorr, Model.HardPerMin, Model.LastCorrM, Model.MaxCorrM, Model.VisOffM);

            float lx = panel.x + PaddingX;
            float lw = panel.width - 2f * PaddingX;
            float ly = panel.y + PaddingY;
            GUI.Label(new Rect(lx, ly, lw, RowHeight), line1, _lineStyle);
            GUI.Label(new Rect(lx, ly + RowHeight, lw, RowHeight), line2, _lineStyle);
            GUI.Label(new Rect(lx, ly + RowHeight * 2f, lw, RowHeight), line3, _lineStyle);
        }

        private void EnsureBuilt()
        {
            if (_built) return;
            _built = true;
            _font = Font.CreateDynamicFontFromOSFont(new[] { "Consolas", "Microsoft YaHei", "SimHei", "Noto Sans CJK SC", "Arial" }, 14);
            _bgTex = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            _bgTex.SetPixel(0, 0, Color.white);
            _bgTex.Apply();

            _lineStyle = new GUIStyle(GUI.skin.label);
            if (_font != null) _lineStyle.font = _font;
            _lineStyle.fontSize = 14;
            _lineStyle.fontStyle = FontStyle.Normal;
            _lineStyle.alignment = TextAnchor.MiddleLeft;
            _lineStyle.wordWrap = false;
            _lineStyle.clipping = TextClipping.Clip;
            _lineStyle.normal.textColor = new Color(0.88f, 0.93f, 0.98f);
        }

        private void OnDestroy()
        {
            if (_bgTex != null) Destroy(_bgTex);
            if (_font != null) Destroy(_font);
        }
    }
}
