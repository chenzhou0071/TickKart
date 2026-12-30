using System;
using UnityEngine;

namespace TickKart.Game
{
    /// <summary>
    /// S2 迷你大厅/准备面板（IMGUI；S6 替换为正式大厅）：
    /// 未进房且手动模式（autoJoin=false）：昵称 + 房间 key 输入框、动物 4 选 1、「进入房间」按钮与连接/重连状态；
    /// 自动模式不显示输入控件（仅底部状态行，不影响无人值守验收）；
    /// 进房后（左下角面板）：房间 key、room_state 状态、动物 4 选 1、成员列表（昵称 + 动物名/已准备/离线/本机 ▶）、
    /// 「准备/取消准备」按钮（Countdown 中取消可触发服务端取消倒计时；Racing/Finished/Results 禁用）。
    /// 观战提示由 Hud 顶部统一显示，房间面板不重复绘制。
    /// </summary>
    public sealed class LobbyPanel : MonoBehaviour
    {
        public LobbyModel Model = new LobbyModel();
        public Action<string, string> OnJoin;
        public Action<bool> OnReady;
        public Action<string> OnAnimalChanged;
        public Action OnReplayDownload;
        public Action OnReplayPlay;

        private Font _font;
        private Texture2D _bgTex;
        private bool _built;
        private GUIStyle _title, _small, _member, _hint, _button, _input, _animalButton;

        private void OnGUI()
        {
            if (Model == null || !Model.Visible) return;
            EnsureBuilt();
            if (!Model.InRoom)
            {
                DrawNotInRoom();
            }
            else
            {
                DrawInRoom();
            }
        }

        private void DrawNotInRoom()
        {
            if (!Model.ShowJoinInputs)
            {
                // 自动模式：仅底部状态行（连接/重连/被踢提示）
                if (!string.IsNullOrEmpty(Model.StatusText))
                {
                    var sr = new Rect(16f, Screen.height - 62f, 640f, 34f);
                    DrawPanel(sr, new Color(0f, 0f, 0f, 0.45f));
                    _small.normal.textColor = new Color(0.85f, 0.90f, 0.95f);
                    GUI.Label(new Rect(sr.x + 10f, sr.y + 4f, sr.width - 20f, 26f), Model.StatusText, _small);
                }
                return;
            }

            const float w = 440f;
            const float h = 300f;
            const float fieldX = 104f;
            const float fieldW = w - fieldX - 24f;
            var panel = new Rect((Screen.width - w) * 0.5f, Mathf.Max(40f, (Screen.height - h) * 0.35f), w, h);
            DrawPanel(panel, new Color(0.05f, 0.06f, 0.09f, 0.88f));
            _title.normal.textColor = Color.white;
            GUI.Label(new Rect(panel.x + 20f, panel.y + 14f, w - 40f, 34f), "TickKart · 进入房间", _title);

            _small.normal.textColor = new Color(0.82f, 0.86f, 0.92f);
            GUI.Label(new Rect(panel.x + 24f, panel.y + 64f, 80f, 28f), "昵称", _small);
            Model.NameInput = GUI.TextField(new Rect(panel.x + fieldX, panel.y + 64f, fieldW, 30f), Model.NameInput ?? "", 20, _input);
            GUI.Label(new Rect(panel.x + 24f, panel.y + 106f, 80f, 28f), "房间 key", _small);
            Model.RoomKeyInput = GUI.TextField(new Rect(panel.x + fieldX, panel.y + 106f, fieldW, 30f), Model.RoomKeyInput ?? "", 32, _input);

            GUI.Label(new Rect(panel.x + 24f, panel.y + 146f, 80f, 28f), "动物", _small);
            DrawAnimalButtons(panel.x + fieldX, panel.y + 146f, fieldW, 28f);

            string name = (Model.NameInput ?? "").Trim();
            string key = (Model.RoomKeyInput ?? "").Trim();
            bool oldEnabled = GUI.enabled;
            GUI.enabled = name.Length > 0 && key.Length > 0;
            if (GUI.Button(new Rect(panel.x + 80f, panel.y + 192f, w - 160f, 38f), "进入房间", _button))
            {
                if (OnJoin != null) OnJoin(name, key);
            }
            GUI.enabled = oldEnabled;

            if (!string.IsNullOrEmpty(Model.StatusText))
            {
                _hint.normal.textColor = new Color(1f, 0.85f, 0.45f);
                GUI.Label(new Rect(panel.x + 20f, panel.y + 240f, w - 40f, 44f), Model.StatusText, _hint);
            }
        }

        private void DrawInRoom()
        {
            const float w = 360f;
            int rows = Model.Members.Count;
            bool hasStatus = !string.IsNullOrEmpty(Model.StatusText);
            float h = 162f + rows * 26f + 42f + (hasStatus ? 28f : 0f);
            var panel = new Rect(16f, Mathf.Max(16f, Screen.height - h - 16f), w, h);
            DrawPanel(panel, new Color(0.05f, 0.06f, 0.09f, 0.82f));
            _title.normal.textColor = Color.white;
            GUI.Label(new Rect(panel.x + 14f, panel.y + 10f, w - 28f, 28f), "房间 " + Model.RoomKey, _title);
            _small.normal.textColor = new Color(0.82f, 0.86f, 0.92f);
            string state = string.IsNullOrEmpty(Model.RoomState) ? "?" : Model.RoomState;
            GUI.Label(new Rect(panel.x + 14f, panel.y + 42f, w - 28f, 24f), "状态：" + state + "   成员 " + rows, _small);

            float y = panel.y + 68f;
            bool oldEnabled = GUI.enabled;
            GUI.enabled = Model.CanToggleReady;
            DrawAnimalButtons(panel.x + 14f, y, w - 28f, 26f);
            GUI.enabled = oldEnabled;
            y += 34f;

            for (int i = 0; i < rows; i++)
            {
                MemberRow m = Model.Members[i];
                string line = (m.Id == Model.LocalPid ? "▶ " : "   ") + m.Name
                    + "  " + AnimalDisplay(m.Animal)
                    + (m.Ready ? "  [已准备]" : "  [未准备]") + (m.Offline ? "  (离线)" : "");
                _member.normal.textColor = m.Offline
                    ? new Color(1f, 0.55f, 0.50f)
                    : (m.Ready ? new Color(0.55f, 0.95f, 0.60f) : new Color(0.90f, 0.92f, 0.96f));
                GUI.Label(new Rect(panel.x + 18f, y, w - 32f, 24f), line, _member);
                y += 26f;
            }

            oldEnabled = GUI.enabled;
            GUI.enabled = Model.CanToggleReady;
            string label = Model.LocalReady ? "取消准备" : "准备";
            if (GUI.Button(new Rect(panel.x + 60f, y + 8f, w - 120f, 34f), label, _button))
            {
                if (OnReady != null) OnReady(!Model.LocalReady);
            }
            GUI.enabled = oldEnabled;
            y += 52f;

            // 回放按钮行（下载回放 / 播放回放）：比赛中/回放中禁用
            float bw = (w - 28f - 8f) * 0.5f;
            oldEnabled = GUI.enabled;
            GUI.enabled = Model.CanReplay;
            if (GUI.Button(new Rect(panel.x + 14f, y, bw, 34f), "下载回放", _button))
            {
                if (OnReplayDownload != null) OnReplayDownload();
            }
            if (GUI.Button(new Rect(panel.x + 14f + bw + 8f, y, bw, 34f), "播放回放", _button))
            {
                if (OnReplayPlay != null) OnReplayPlay();
            }
            GUI.enabled = oldEnabled;
            y += 42f;

            if (hasStatus)
            {
                _hint.normal.textColor = new Color(1f, 0.85f, 0.45f);
                GUI.Label(new Rect(panel.x + 14f, y, w - 28f, 28f), Model.StatusText, _hint);
            }
        }

        /// <summary>动物 4 选 1 按钮（fika/mimi/mochi/pudding，选中高亮）；点击未选中项回调 OnAnimalChanged。</summary>
        private void DrawAnimalButtons(float x, float y, float width, float height)
        {
            string[] choices = LobbyModel.AnimalChoices;
            const float gap = 6f;
            float bw = (width - gap * (choices.Length - 1)) / choices.Length;
            Color oldBg = GUI.backgroundColor;
            for (int i = 0; i < choices.Length; i++)
            {
                string animal = choices[i];
                bool selected = animal == Model.SelectedAnimal;
                GUI.backgroundColor = selected ? new Color(1f, 0.82f, 0.25f) : Color.white;
                if (GUI.Button(new Rect(x + i * (bw + gap), y, bw, height), AnimalDisplay(animal), _animalButton))
                {
                    if (!selected && OnAnimalChanged != null) OnAnimalChanged(animal);
                }
            }
            GUI.backgroundColor = oldBg;
        }

        private static string AnimalDisplay(string animal)
        {
            if (string.IsNullOrEmpty(animal)) return "Fika";
            return char.ToUpperInvariant(animal[0]) + animal.Substring(1);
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
            _small = MakeLabelStyle(15, FontStyle.Normal, TextAnchor.MiddleLeft);
            _member = MakeLabelStyle(15, FontStyle.Normal, TextAnchor.MiddleLeft);
            _hint = MakeLabelStyle(14, FontStyle.Bold, TextAnchor.MiddleLeft);
            _hint.wordWrap = true;

            _button = new GUIStyle(GUI.skin.button);
            if (_font != null) _button.font = _font;
            _button.fontSize = 18;
            _button.fontStyle = FontStyle.Bold;
            _input = new GUIStyle(GUI.skin.textField);
            if (_font != null) _input.font = _font;
            _input.fontSize = 16;
            _input.alignment = TextAnchor.MiddleLeft;
            _animalButton = new GUIStyle(GUI.skin.button);
            if (_font != null) _animalButton.font = _font;
            _animalButton.fontSize = 14;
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
