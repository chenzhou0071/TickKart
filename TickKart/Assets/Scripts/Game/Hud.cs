using System;
using UnityEngine;

namespace TickKart.Game
{
    /// <summary>
    /// S2 HUD（IMGUI，S6 再定稿）：
    /// 左上「圈数 1/2」「名次 r/n」；中央倒计时 3/2/1/GO!；右上剩余时间 mm:ss（≤10s 标红，仅 Racing）；
    /// 右下 200×200 圆形速度表（0..150 km/h，270° 扫角，倒车指 0 并显示 R，覆盖 Boost 140.4 km/h）；
    /// 速度表上方蓄力条：常驻显示集气槽总进度（平时也可见，集气 xx%），漂移蓄力中绿→黄→红渐增、「满蓄！松手喷射」闪烁，Boost 满条金色「BOOST!」；
    /// 观战中顶部提示「观战中：目标名（左键上一人/右键下一人）」，速度表显示观战目标速度；
    /// 本机跑完 2 圈后中央弹窗「完赛！」（第 N 名/用时 + 唯一按钮：还有未完赛者时「观战」，最后完赛者时「继续」立即看战绩，倒计时到自动看战绩；全员完赛后提前完赛者提示「比赛结束，等待结算…」无按钮；观战中（点击观战/赛中观战）弹窗提示「等待结算中…」无按钮；等 results_show 全员同时出战绩面板）；
    /// race_end 后中央结算面板（名次/玩家/圈数/用时或 DNF，本机行高亮，持续到 Model.RaceEnd 清空）；
    /// 无快照/网络告警显示「等待数据...」。
    /// 底部中央 96×96 道具槽（空槽暗框；持有高亮边框 + 框内旋转 3D 模型预览 + 框下方中文名 + [Z] 角标，观战不显 [Z]）；
    /// Spinning/Slowed/Stunned 在槽上方提示「失控！」「减速中」「眩晕！」；ItemToast 在槽上方约 2 s 淡出；
    /// 全屏受击/预警边缘遮罩（最底层，仅本机未观战且未完赛）：HitFlash 半透明黑色径向暗角（黑边），
    /// IncomingMissile 且未命中时红色边缘闪烁（命中切黑边，导弹消失/冲线完赛清除）。
    /// </summary>
    public sealed class Hud : MonoBehaviour
    {
        public HudModel Model = new HudModel();
        public Action<string> OnFinishChoice; // 完赛弹窗按钮回调："spectate"（观战未完赛者）/"continue"（最后完赛者查看战绩）

        private const float DialSize = 200f;
        private const float DialMargin = 20f;
        private const float NeedlePivotFromBottom = 10f;
        private const float NeedleHeight = 84f;
        private const float NeedleWidth = 12f;
        private const float ItemSlotSize = 96f;
        private const float ItemSlotBottomMargin = 28f;
        private const float ItemFrameSize = 64f;
        private const float ItemFrameTop = 7f;

        private Font _font;
        private Texture2D _bgTex;
        private Texture2D _dialTex;
        private Texture2D _needleTex;
        private Texture2D _vignetteTex;
        private bool _built;
        private GUIStyle _hudText, _timerStyle, _bigText, _midText, _titleText, _spectateStyle;
        private GUIStyle _dialLabel, _dialValue, _revStyle, _tableHeader, _tableCell, _warnStyle;
        private GUIStyle _finishBtn, _finishHint, _chargeLabel;
        private GUIStyle _itemNameStyle, _itemHintStyle, _itemStatusStyle, _itemToastStyle;
        private ItemSlotPreview _itemPreview;
        private bool _itemSlotPreviewVisible;

        private void Update()
        {
            if (Model == null) return;
            bool slotVisible = Model.RaceVisible && Model.RaceEnd == null;
            byte item = slotVisible ? Model.ItemHeld : (byte)0;
            if (item == 0)
            {
                if (_itemPreview != null) _itemPreview.Hide();
                _itemSlotPreviewVisible = false;
                return;
            }
            if (_itemPreview == null) _itemPreview = new ItemSlotPreview();
            _itemSlotPreviewVisible = _itemPreview.Update(item, Time.unscaledDeltaTime);
        }

        private void OnGUI()
        {
            if (Model == null) return;
            EnsureBuilt();

            // 全屏边缘遮罩先画（最底层，不遮挡 HUD 文字/面板）
            if (Model.RaceVisible && Model.RaceEnd == null) DrawScreenEdgeOverlay();

            if (Model.RaceVisible)
            {
                // 左上：圈数 + 名次
                DrawPanel(new Rect(16f, 16f, 240f, 88f), new Color(0f, 0f, 0f, 0.42f));
                GUI.Label(new Rect(28f, 20f, 220f, 34f), "圈数 " + Model.LapDisplay + "/" + Model.TotalLaps, _hudText);
                GUI.Label(new Rect(28f, 58f, 220f, 34f), "名次 " + Model.Rank + "/" + Mathf.Max(1, Model.KartCount), _hudText);

                // 右上：比赛剩余时间（仅 Racing）
                if (Model.ShowTimer)
                {
                    float rem = HudMath.RemainingSeconds(Model.LastSnapshotTick, Model.TimeoutSeconds);
                    Rect tr = new Rect(Screen.width - 240f - 16f, 16f, 240f, 46f);
                    DrawPanel(tr, new Color(0f, 0f, 0f, 0.42f));
                    _timerStyle.normal.textColor = rem <= 10f ? new Color(1f, 0.25f, 0.25f) : Color.white;
                    GUI.Label(tr, "剩余 " + HudMath.FormatRemaining(rem), _timerStyle);
                }
            }

            // 等待数据 / 网络告警（结算面板显示时不叠加提示）
            if (Model.WaitingForData && Model.RaceEnd == null)
            {
                _warnStyle.normal.textColor = Model.NetworkWarning ? new Color(1f, 0.35f, 0.30f) : new Color(1f, 0.90f, 0.50f);
                string wt = string.IsNullOrEmpty(Model.StatusText) ? "等待数据..." : Model.StatusText;
                GUI.Label(new Rect(0f, 112f, Screen.width, 34f), wt, _warnStyle);
            }

            // 中央倒计时
            if (!string.IsNullOrEmpty(Model.CountdownText) && Model.RaceEnd == null)
            {
                _bigText.normal.textColor = Model.CountdownText == "GO!" ? new Color(0.40f, 1f, 0.45f) : Color.white;
                GUI.Label(new Rect(0f, Screen.height * 0.30f, Screen.width, 120f), Model.CountdownText, _bigText);
            }

            // 观战提示（顶部居中）
            if (Model.Spectating && Model.RaceEnd == null)
            {
                _spectateStyle.normal.textColor = new Color(1f, 0.92f, 0.45f);
                string st = string.IsNullOrEmpty(Model.SpectateName)
                    ? "观战中（左键上一人/右键下一人）"
                    : "观战中：" + Model.SpectateName + "（左键上一人/右键下一人）";
                GUI.Label(new Rect(0f, 18f, Screen.width, 34f), st, _spectateStyle);
            }

            // 观战等待结算弹窗（全员完赛滑行展示期，观战中）：纯提示无按钮，替代完赛/观战弹窗
            if (Model.SpectateWaitResults && Model.RaceEnd == null)
            {
                DrawSpectateWaitPopup();
            }
            // 完赛弹窗（本机跑完 2 圈等待选择，结算面板出现后关闭）
            else if (Model.FinishPopupVisible && Model.RaceEnd == null)
            {
                DrawFinishPopup();
            }

            if (Model.RaceVisible)
            {
                DrawSpeedometer();
                if (Model.RaceEnd == null) DrawItemSlot();
            }

            if (Model.RaceEnd != null)
            {
                DrawResults(Model.RaceEnd);
            }
        }

        /// <summary>
        /// 本机屏幕边缘遮罩：受击窗口内（HitFlash）半透明黑色径向暗角/黑边；
        /// 被导弹锁定且尚未命中（IncomingMissile）时红色边缘闪烁；命中瞬间黑边优先（红切黑）。
        /// NetworkRunner 已保证观战/他人视角下两标志为 false。
        /// </summary>
        private void DrawScreenEdgeOverlay()
        {
            bool hit = Model.HitFlash;
            bool incoming = !hit && Model.IncomingMissile;
            if (!hit && !incoming) return;
            Color old = GUI.color;
            if (hit)
            {
                GUI.color = new Color(0f, 0f, 0f, 0.62f);
            }
            else
            {
                float blink = Mathf.PingPong(Time.unscaledTime * 7f, 1f);
                GUI.color = new Color(1f, 0.12f, 0.10f, Mathf.Lerp(0.25f, 0.85f, blink));
            }
            GUI.DrawTexture(new Rect(0f, 0f, Screen.width, Screen.height), _vignetteTex, ScaleMode.StretchToFill, true);
            GUI.color = old;
        }

        /// <summary>观战等待结算弹窗：最后一人冲线进入滑行展示期后显示「等待结算中…」，无按钮，results_show 出战绩面板即关闭。</summary>
        private void DrawSpectateWaitPopup()
        {
            float w = Mathf.Min(420f, Screen.width - 80f);
            const float h = 120f;
            float x = (Screen.width - w) * 0.5f;
            float y = Mathf.Max(60f, (Screen.height - 240f) * 0.36f);
            DrawPanel(new Rect(x, y, w, h), new Color(0.04f, 0.05f, 0.08f, 0.92f));
            _midText.normal.textColor = Color.white;
            GUI.Label(new Rect(x + 10f, y + 40f, w - 20f, 40f), "等待结算中…", _midText);
        }

        private void DrawFinishPopup()
        {
            float w = Mathf.Min(420f, Screen.width - 80f);
            const float h = 240f;
            float x = (Screen.width - w) * 0.5f;
            float y = Mathf.Max(60f, (Screen.height - h) * 0.36f);
            DrawPanel(new Rect(x, y, w, h), new Color(0.04f, 0.05f, 0.08f, 0.92f));

            _titleText.normal.textColor = new Color(1f, 0.85f, 0.28f);
            GUI.Label(new Rect(x, y + 12f, w, 44f), "完赛！", _titleText);
            _midText.normal.textColor = Color.white;
            GUI.Label(new Rect(x, y + 58f, w, 30f), "第 " + Mathf.Max(1, Model.FinishRank) + " 名", _midText);
            _midText.normal.textColor = new Color(0.85f, 0.88f, 0.92f);
            GUI.Label(new Rect(x, y + 92f, w, 28f), "用时 " + HudMath.FormatRaceTime(Model.FinishTimeMs), _midText);
            _finishHint.normal.textColor = new Color(0.70f, 0.76f, 0.86f);
            bool cont = Model.FinishPopupContinue;
            bool waitResults = !cont && Model.FinishWaitResults;
            string hint;
            if (cont)
            {
                hint = "点击继续立即查看战绩" + (Model.FinishCountdownSeconds > 0 ? "（" + Model.FinishCountdownSeconds + " 秒后自动显示）" : "");
            }
            else if (waitResults)
            {
                hint = "比赛结束，等待结算…";
            }
            else
            {
                hint = "点击观战查看尚未完赛的玩家";
            }
            GUI.Label(new Rect(x + 10f, y + 126f, w - 20f, 22f), hint, _finishHint);

            if (waitResults)
            {
                // 全员已完赛、等待服务端 results_show 同时出成绩面板：无观战按钮
                return;
            }
            const float bw = 190f;
            if (GUI.Button(new Rect(x + (w - bw) * 0.5f, y + 164f, bw, 48f), cont ? "继续" : "观战", _finishBtn))
            {
                if (OnFinishChoice != null) OnFinishChoice(cont ? "continue" : "spectate");
            }
        }

        private void DrawSpeedometer()
        {
            var dial = new Rect(Screen.width - DialSize - DialMargin, Screen.height - DialSize - DialMargin, DialSize, DialSize);
            GUI.DrawTexture(dial, _dialTex);
            var center = new Vector2(dial.x + DialSize * 0.5f, dial.y + DialSize * 0.5f);

            // 指针：贴图内枢轴在底边上方 10px（局部 (6,74)），画出矩形使枢轴与表盘中心重合后再绕中心旋转
            float angle = HudMath.NeedleAngleDeg(Model.SpeedMps);
            Matrix4x4 oldMatrix = GUI.matrix;
            GUIUtility.RotateAroundPivot(angle, center);
            GUI.DrawTexture(new Rect(center.x - NeedleWidth * 0.5f,
                center.y - (NeedleHeight - NeedlePivotFromBottom), NeedleWidth, NeedleHeight), _needleTex);
            GUI.matrix = oldMatrix;

            // 刻度数字 0/30/60/90/120/150（半径 74，沿 270° 弧分布；0 左下、150 右下）
            _dialLabel.normal.textColor = Color.white;
            for (int k = 0; k <= 5; k++)
            {
                int kmh = k * 30;
                float a = (-HudMath.SweepDeg * 0.5f + HudMath.SweepDeg * (kmh / HudMath.MaxSpeedKmh)) * Mathf.Deg2Rad;
                float lx = center.x + Mathf.Sin(a) * 74f;
                float ly = center.y - Mathf.Cos(a) * 74f;
                GUI.Label(new Rect(lx - 18f, ly - 8f, 36f, 16f), kmh.ToString(), _dialLabel);
            }

            // 中心速度数字 + 倒车 R
            _dialValue.normal.textColor = Color.white;
            string speedText = Mathf.RoundToInt(HudMath.SpeedKmh(Model.SpeedMps)).ToString();
            GUI.Label(new Rect(dial.x + 50f, dial.y + 104f, 100f, 28f), speedText + " km/h", _dialValue);
            if (HudMath.IsReverse(Model.SpeedMps))
            {
                _revStyle.normal.textColor = new Color(1f, 0.35f, 0.30f);
                GUI.Label(new Rect(dial.x + 136f, dial.y + 62f, 32f, 30f), "R", _revStyle);
            }

            DrawDriftChargeBar(dial);
        }

        /// <summary>速度表上方集气条：常驻显示集气槽总进度（已存蓄力 + 本次漂移蓄力），攒满松手自动喷射并清空。</summary>
        private void DrawDriftChargeBar(Rect dial)
        {
            const float barW = DialSize - 40f;
            const float barH = 16f;
            var bar = new Rect(dial.x + (DialSize - barW) * 0.5f, dial.y - 36f, barW, barH);

            // 外框 + 槽
            DrawPanel(new Rect(bar.x - 2f, bar.y - 2f, bar.width + 4f, bar.height + 4f), new Color(0f, 0f, 0f, 0.65f));
            DrawPanel(bar, new Color(0.18f, 0.20f, 0.25f, 0.85f));

            bool boosting = Model.Boosting;
            float ratio = boosting ? 1f : Mathf.Clamp01(Model.DriftCharge);
            if (ratio > 0.001f)
            {
                Color fill;
                if (boosting)
                {
                    fill = new Color(1f, 0.84f, 0.25f, 1f);
                }
                else if (ratio < 0.5f)
                {
                    fill = Color.Lerp(new Color(0.25f, 0.90f, 0.45f), new Color(1f, 0.85f, 0.25f), ratio * 2f);
                }
                else
                {
                    fill = Color.Lerp(new Color(1f, 0.85f, 0.25f), new Color(1f, 0.33f, 0.20f), (ratio - 0.5f) * 2f);
                }
                if (!boosting && ratio >= 0.995f)
                {
                    float blink = Mathf.PingPong(Time.unscaledTime * 6f, 1f);
                    fill = Color.Lerp(Color.white, new Color(1f, 0.35f, 0.20f), blink);
                }
                fill.a = 1f;
                DrawPanel(new Rect(bar.x + 2f, bar.y + 2f, (bar.width - 4f) * ratio, bar.height - 4f), fill);
            }

            // 条上方提示文字
            var labelRect = new Rect(bar.x - 20f, bar.y - 20f, bar.width + 40f, 18f);
            if (boosting)
            {
                float blink = Mathf.PingPong(Time.unscaledTime * 8f, 1f);
                _chargeLabel.normal.textColor = Color.Lerp(new Color(1f, 0.92f, 0.45f), Color.white, blink);
                GUI.Label(labelRect, "BOOST!", _chargeLabel);
            }
            else if (Model.Drifting)
            {
                if (ratio >= 0.995f)
                {
                    float blink = Mathf.PingPong(Time.unscaledTime * 8f, 1f);
                    _chargeLabel.normal.textColor = Color.Lerp(Color.white, new Color(1f, 0.45f, 0.30f), blink);
                    GUI.Label(labelRect, "满蓄！松手喷射", _chargeLabel);
                }
                else
                {
                    _chargeLabel.normal.textColor = new Color(0.90f, 0.95f, 1f, 0.92f);
                    GUI.Label(labelRect, "蓄力中", _chargeLabel);
                }
            }
            else if (ratio > 0.001f)
            {
                _chargeLabel.normal.textColor = new Color(0.90f, 0.95f, 1f, 0.92f);
                GUI.Label(labelRect, "集气 " + Mathf.RoundToInt(ratio * 100f) + "%", _chargeLabel);
            }
        }

        /// <summary>底部中央道具槽：空槽深灰暗框；持有高亮边框 + 框内旋转 3D 模型 + 框下方中文名 + [Z] 角标（观战不显）。</summary>
        private void DrawItemSlot()
        {
            float slotSize = ItemSlotSize;
            float x = (Screen.width - slotSize) * 0.5f;
            float y = Screen.height - slotSize - ItemSlotBottomMargin;
            var slot = new Rect(x, y, slotSize, slotSize);

            byte item = Model.ItemHeld;
            bool held = item != 0;
            Color itemColor = ItemColor(item);

            DrawPanel(new Rect(slot.x - 5f, slot.y - 5f, slot.width + 10f, slot.height + 10f), new Color(0f, 0f, 0f, 0.65f));
            DrawPanel(slot, held ? new Color(0.10f, 0.11f, 0.15f, 0.90f) : new Color(0.16f, 0.17f, 0.21f, 0.82f));
            Color border = held ? itemColor : new Color(0.36f, 0.39f, 0.46f, 0.90f);
            border.a = held ? 0.95f : 0.90f;
            DrawBorder(slot, 4f, border);

            var frame = new Rect(slot.x + (slotSize - ItemFrameSize) * 0.5f, slot.y + ItemFrameTop, ItemFrameSize, ItemFrameSize);
            DrawPanel(frame, new Color(0.07f, 0.08f, 0.11f, 0.96f));
            bool previewReady = held && _itemSlotPreviewVisible && _itemPreview != null && _itemPreview.Texture != null;
            if (previewReady)
            {
                GUI.DrawTexture(frame, _itemPreview.Texture, ScaleMode.ScaleToFit, false);
            }
            else if (held)
            {
                // 模型缺失时的回退：居中颜色块
                DrawPanel(new Rect(frame.x + (ItemFrameSize - 44f) * 0.5f, frame.y + (ItemFrameSize - 26f) * 0.5f, 44f, 26f), itemColor);
            }
            DrawBorder(frame, 2f, held ? itemColor : new Color(0.28f, 0.31f, 0.37f, 0.90f));

            if (held)
            {
                _itemNameStyle.normal.textColor = Color.white;
                GUI.Label(new Rect(slot.x, frame.yMax + 1f, slotSize, 20f), HudMath.ItemDisplayName(item), _itemNameStyle);
                if (!Model.Spectating)
                {
                    var hintRect = new Rect(frame.xMax - 26f, frame.yMax - 17f, 24f, 15f);
                    DrawPanel(hintRect, new Color(0f, 0f, 0f, 0.62f));
                    _itemHintStyle.normal.textColor = new Color(1f, 0.92f, 0.45f);
                    GUI.Label(hintRect, "[Z]", _itemHintStyle);
                }
            }

            if (Model.Stunned || Model.Spinning || Model.Slowed)
            {
                string status;
                if (Model.Stunned) status = Model.Slowed ? "眩晕！ 减速中" : "眩晕！";
                else if (Model.Spinning && Model.Slowed) status = "失控！ 减速中";
                else if (Model.Spinning) status = "失控！";
                else status = "减速中";
                _itemStatusStyle.normal.textColor = (Model.Stunned || Model.Spinning) ? new Color(1f, 0.35f, 0.28f) : new Color(1f, 0.78f, 0.30f);
                GUI.Label(new Rect(x - 100f, y - 34f, slotSize + 200f, 28f), status, _itemStatusStyle);
            }

            if (Model.ItemToastRemaining > 0f && !string.IsNullOrEmpty(Model.ItemToast))
            {
                float alpha = Mathf.Clamp01(Model.ItemToastRemaining / 0.5f);
                var toastRect = new Rect(x - 160f, y - 100f, slotSize + 320f, 34f);
                DrawPanel(new Rect(toastRect.x + 80f, toastRect.y, toastRect.width - 160f, toastRect.height), new Color(0f, 0f, 0f, 0.45f * alpha));
                _itemToastStyle.normal.textColor = new Color(1f, 0.95f, 0.72f, alpha);
                GUI.Label(toastRect, Model.ItemToast, _itemToastStyle);
            }
        }

        private void DrawBorder(Rect rect, float thickness, Color color)
        {
            DrawPanel(new Rect(rect.x, rect.y, rect.width, thickness), color);
            DrawPanel(new Rect(rect.x, rect.yMax - thickness, rect.width, thickness), color);
            DrawPanel(new Rect(rect.x, rect.y, thickness, rect.height), color);
            DrawPanel(new Rect(rect.xMax - thickness, rect.y, thickness, rect.height), color);
        }

        private static Color ItemColor(byte item)
        {
            switch (item)
            {
                case 1: return new Color(1f, 0.55f, 0.15f);  // 加速=橙
                case 2: return new Color(0.95f, 0.25f, 0.22f); // 追踪导弹=红
                case 3: return new Color(1f, 0.88f, 0.25f);  // 香蕉=黄
                default: return new Color(0.45f, 0.48f, 0.55f);
            }
        }

        private void DrawResults(RaceEndView r)
        {
            const float rowH = 30f;
            float w = Mathf.Min(560f, Screen.width - 80f);
            int n = r.Results.Count;
            float h = 96f + (n + 1) * rowH + 16f;
            float x = (Screen.width - w) * 0.5f;
            float y = Mathf.Max(60f, (Screen.height - h) * 0.45f);
            DrawPanel(new Rect(x, y, w, h), new Color(0.04f, 0.05f, 0.08f, 0.86f));

            _titleText.normal.textColor = Color.white;
            string title = r.Reason == "timeout" ? "比赛结束（超时）" : "比赛结算";
            GUI.Label(new Rect(x, y + 10f, w, 40f), title, _titleText);
            _midText.normal.textColor = new Color(0.85f, 0.88f, 0.92f);
            GUI.Label(new Rect(x, y + 50f, w, 24f), "比赛用时 " + HudMath.FormatRaceTime(r.RaceTimeMs), _midText);

            float colW = w / 4f;
            float ty = y + 84f;
            string[] headers = { "名次", "玩家", "圈数", "用时" };
            _tableHeader.normal.textColor = new Color(0.75f, 0.82f, 0.95f);
            for (int c = 0; c < 4; c++)
            {
                GUI.Label(new Rect(x + c * colW, ty, colW, rowH), headers[c], _tableHeader);
            }
            for (int i = 0; i < n; i++)
            {
                ResultRow row = r.Results[i];
                float ry = ty + (i + 1) * rowH;
                bool me = row.Id == Model.LocalPid;
                if (me) DrawPanel(new Rect(x + 8f, ry + 2f, w - 16f, rowH - 4f), new Color(0.95f, 0.80f, 0.18f, 0.30f));
                Color col = row.Finished ? Color.white : new Color(1f, 0.62f, 0.55f);
                if (me) col = Color.Lerp(col, new Color(1f, 0.95f, 0.60f), 0.5f);
                _tableCell.normal.textColor = col;
                GUI.Label(new Rect(x, ry, colW, rowH), row.Rank.ToString(), _tableCell);
                GUI.Label(new Rect(x + colW, ry, colW, rowH), row.Name, _tableCell);
                GUI.Label(new Rect(x + colW * 2f, ry, colW, rowH), row.Laps + "/" + Model.TotalLaps, _tableCell);
                string timeText = row.Finished ? HudMath.FormatRaceTime(row.TimeMs) : (r.Reason == "timeout" ? "超时 DNF" : "DNF");
                GUI.Label(new Rect(x + colW * 3f, ry, colW, rowH), timeText, _tableCell);
            }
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
            _dialTex = BuildDialTexture((int)DialSize);
            _needleTex = BuildNeedleTexture();
            _vignetteTex = BuildVignetteTexture(128);

            _hudText = MakeStyle(22, FontStyle.Bold, TextAnchor.UpperLeft);
            _timerStyle = MakeStyle(24, FontStyle.Bold, TextAnchor.MiddleCenter);
            _bigText = MakeStyle(84, FontStyle.Bold, TextAnchor.MiddleCenter);
            _midText = MakeStyle(22, FontStyle.Bold, TextAnchor.MiddleCenter);
            _titleText = MakeStyle(30, FontStyle.Bold, TextAnchor.MiddleCenter);
            _spectateStyle = MakeStyle(22, FontStyle.Bold, TextAnchor.MiddleCenter);
            _dialLabel = MakeStyle(11, FontStyle.Bold, TextAnchor.MiddleCenter);
            _dialValue = MakeStyle(18, FontStyle.Bold, TextAnchor.MiddleCenter);
            _chargeLabel = MakeStyle(14, FontStyle.Bold, TextAnchor.MiddleCenter);
            _itemNameStyle = MakeStyle(14, FontStyle.Bold, TextAnchor.MiddleCenter);
            _itemHintStyle = MakeStyle(11, FontStyle.Bold, TextAnchor.MiddleCenter);
            _itemStatusStyle = MakeStyle(18, FontStyle.Bold, TextAnchor.MiddleCenter);
            _itemToastStyle = MakeStyle(20, FontStyle.Bold, TextAnchor.MiddleCenter);
            _revStyle = MakeStyle(22, FontStyle.Bold, TextAnchor.MiddleCenter);
            _tableHeader = MakeStyle(16, FontStyle.Bold, TextAnchor.MiddleCenter);
            _tableCell = MakeStyle(17, FontStyle.Normal, TextAnchor.MiddleCenter);
            _warnStyle = MakeStyle(22, FontStyle.Bold, TextAnchor.MiddleCenter);
            _finishHint = MakeStyle(14, FontStyle.Normal, TextAnchor.MiddleCenter);
            _finishBtn = new GUIStyle(GUI.skin.button);
            if (_font != null) _finishBtn.font = _font;
            _finishBtn.fontSize = 19;
            _finishBtn.fontStyle = FontStyle.Bold;
        }

        private GUIStyle MakeStyle(int size, FontStyle fs, TextAnchor anchor)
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

        /// <summary>生成 200×200 表盘贴图：半透明深色圆底 + 绿→黄→红 270° 弧（左下→上→右下）+ 15/30 km/h 刻度。</summary>
        private static Texture2D BuildDialTexture(int size)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            var px = new Color32[size * size];
            float c = (size - 1) * 0.5f;
            float rOuter = size * 0.48f;
            float rRingIn = size * 0.42f;
            float rTickOuter = size * 0.41f;
            const float HalfSweep = 135f;
            var clear = new Color32(0, 0, 0, 0);
            for (int i = 0; i < px.Length; i++) px[i] = clear;
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dx = x - c;
                    float dy = y - c;
                    float r = Mathf.Sqrt(dx * dx + dy * dy);
                    if (r > rOuter) continue;
                    // 纹理像素 y 向上（(0,0) 在左下），dy>0 为画面上方；12 点方向为 0°，顺时针为正
                    // （与 GUI 刻度数字 / NeedleAngleDeg / GUIUtility.RotateAroundPivot 的屏幕方向一致）
                    float ang = Mathf.Atan2(dx, dy) * Mathf.Rad2Deg;
                    Color col = new Color(0.05f, 0.06f, 0.09f, 0.55f);
                    if (r >= rRingIn && r <= rOuter && ang >= -HalfSweep && ang <= HalfSweep)
                    {
                        float t = Mathf.InverseLerp(-HalfSweep, HalfSweep, ang);
                        col = Color.Lerp(new Color(0.25f, 0.85f, 0.45f), new Color(0.95f, 0.30f, 0.25f), t);
                        col.a = 0.95f;
                    }
                    if (ang >= -HalfSweep - 0.5f && ang <= HalfSweep + 0.5f && r <= rTickOuter && r >= rTickOuter - 14f)
                    {
                        for (int k = 0; k <= 10; k++)
                        {
                            float ta = -HalfSweep + k * (HalfSweep * 2f / 10f);
                            bool major = (k % 2) == 0; // 每 30 km/h 主刻度，每 15 km/h 次刻度
                            if (!major && r < rTickOuter - 7f) continue;
                            float widthDeg = Mathf.Rad2Deg * (major ? 2.2f : 1.2f) / Mathf.Max(r, 1f);
                            if (Mathf.Abs(Mathf.DeltaAngle(ang, ta)) <= widthDeg)
                            {
                                col = new Color(0.95f, 0.96f, 0.98f, 0.95f);
                                break;
                            }
                        }
                    }
                    px[y * size + x] = col;
                }
            }
            tex.SetPixels32(px);
            tex.Apply();
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            return tex;
        }

        /// <summary>指针贴图 12×84：枢轴在底边上方 10px 的中心（局部 (6,74)），指针杆向上、尾部小配重、圆形轴心。</summary>
        private static Texture2D BuildNeedleTexture()
        {
            const int w = 12, h = 84;
            const float pivotY = 10f;
            var tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            var px = new Color32[w * h];
            var clear = new Color32(0, 0, 0, 0);
            for (int i = 0; i < px.Length; i++) px[i] = clear;
            var white = new Color32(245, 248, 255, 255);
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    float dx = x + 0.5f - w * 0.5f;
                    float dy = y + 0.5f - pivotY; // 纹理 y 轴向上，指向 12 点为 +dy
                    bool shaft = Mathf.Abs(dx) <= 2.2f && dy >= 0f && dy <= h - 16f;
                    bool tail = Mathf.Abs(dx) <= 1.8f && dy >= -12f && dy < 0f;
                    bool hub = dx * dx + dy * dy <= 6f * 6f;
                    if (shaft || tail || hub) px[y * w + x] = white;
                }
            }
            tex.SetPixels32(px);
            tex.Apply();
            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            return tex;
        }

        /// <summary>生成 128×128 径向边缘遮罩（RGB 白、Alpha 中心 0 → 四边 1），拉伸全屏后由 GUI.color 染色（黑边/红边）。</summary>
        private static Texture2D BuildVignetteTexture(int size)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            var px = new Color32[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float nx = (x + 0.5f) / size * 2f - 1f;
                    float ny = (y + 0.5f) / size * 2f - 1f;
                    // 取球面/方框混合距离：四边中点与四角均达到最强暗角，向中心平滑淡出
                    float edge = Mathf.Max(Mathf.Abs(nx), Mathf.Abs(ny));
                    float radial = Mathf.Sqrt(nx * nx + ny * ny) / 1.41421356f;
                    float d = Mathf.Max(edge, radial);
                    float a = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.52f, 1f, d));
                    a *= a;
                    px[y * size + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(Mathf.Clamp01(a) * 255f));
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
            if (_itemPreview != null)
            {
                _itemPreview.Dispose();
                _itemPreview = null;
            }
            if (_bgTex != null) Destroy(_bgTex);
            if (_dialTex != null) Destroy(_dialTex);
            if (_needleTex != null) Destroy(_needleTex);
            if (_vignetteTex != null) Destroy(_vignetteTex);
            if (_font != null) Destroy(_font);
        }
    }
}
