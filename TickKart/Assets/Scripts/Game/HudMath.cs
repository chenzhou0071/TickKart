using UnityEngine;

namespace TickKart.Game
{
    /// <summary>HUD 纯计算/格式化（无状态，EditMode 可测）。</summary>
    public static class HudMath
    {
        public const float MaxSpeedKmh = 150f; // 覆盖 Boost 极速 140.4 km/h
        public const float SweepDeg = 270f;    // 表盘起始左下 -135°，顺时针扫到右下 +135°
        public const float TickRate = 30f;

        /// <summary>倒计时文字：剩余秒数向上取整到 1..3；≤0 显示 GO!。</summary>
        public static string FormatCountdown(float remainingSec)
        {
            if (remainingSec <= 0f) return "GO!";
            int n = Mathf.Clamp(Mathf.CeilToInt(remainingSec), 1, 3);
            return n.ToString();
        }

        /// <summary>剩余时间 = max(0, timeout_s − 最新快照 tick / 30)。</summary>
        public static float RemainingSeconds(uint latestTick, float timeoutSeconds)
        {
            float rem = timeoutSeconds - latestTick / TickRate;
            return rem > 0f ? rem : 0f;
        }

        /// <summary>mm:ss（向上取整到秒：剩余 9.2s 显示 00:10，0 显示 00:00）。</summary>
        public static string FormatRemaining(float seconds)
        {
            int total = seconds > 0f ? Mathf.CeilToInt(seconds) : 0;
            int m = total / 60;
            int s = total % 60;
            return m.ToString("00") + ":" + s.ToString("00");
        }

        /// <summary>完赛用时 mm:ss.t（t 为 0.1s 截断）。</summary>
        public static string FormatRaceTime(int ms)
        {
            if (ms < 0) ms = 0;
            int tenths = ms / 100;
            int m = tenths / 600;
            int s = (tenths / 10) % 60;
            int t = tenths % 10;
            return m.ToString("00") + ":" + s.ToString("00") + "." + t.ToString();
        }

        /// <summary>圈数显示 = min(laps_done + 1, totalLaps)（完赛后停在 totalLaps）。</summary>
        public static int LapDisplay(int lapsDone, int totalLaps = 2)
        {
            if (totalLaps < 1) totalLaps = 1;
            return Mathf.Clamp(lapsDone + 1, 1, totalLaps);
        }

        /// <summary>道具槽显示名：0 空、1 加速、2 追踪导弹、3 香蕉；未知值返回空串。</summary>
        public static string ItemDisplayName(byte item)
        {
            switch (item)
            {
                case 1: return "加速";
                case 2: return "追踪导弹";
                case 3: return "香蕉";
                default: return "";
            }
        }

        public static float SpeedKmh(float speedMps)
        {
            return Mathf.Abs(speedMps) * 3.6f;
        }

        public static bool IsReverse(float speedMps)
        {
            return speedMps < -0.05f;
        }

        /// <summary>快照 drift_charge 字节（0..255）→ 集气槽总进度 0..1（HUD 集气条用）。</summary>
        public static float ChargeRatio(byte charge)
        {
            return Mathf.Clamp01(charge / 255f);
        }

        /// <summary>
        /// 速度表指针角度（GUI 顺时针为正，0° 指向 12 点）：0 km/h → -135°（左下），150 km/h → +135°（右下）；
        /// 倒车指针指到 0（-135°）。
        /// </summary>
        public static float NeedleAngleDeg(float speedMps)
        {
            if (IsReverse(speedMps)) return -SweepDeg * 0.5f;
            float ratio = Mathf.Clamp(SpeedKmh(speedMps) / MaxSpeedKmh, 0f, 1f);
            return -SweepDeg * 0.5f + SweepDeg * ratio;
        }

        /// <summary>
        /// 世界 XZ → 小地图面板屏幕坐标（GUI 原点在左上：X 向右、+Z 向上即屏幕 Y 减小）：
        /// 按较小比例等比缩放并居中，四周留 padding；bounds 退化时至少 1e-3 防止除零。
        /// </summary>
        public static Vector2 WorldToMap(float x, float z, float minX, float maxX, float minZ, float maxZ, Rect panel, float padding)
        {
            float w = Mathf.Max(1e-3f, maxX - minX);
            float h = Mathf.Max(1e-3f, maxZ - minZ);
            float availW = Mathf.Max(1f, panel.width - padding * 2f);
            float availH = Mathf.Max(1f, panel.height - padding * 2f);
            float scale = Mathf.Min(availW / w, availH / h);
            float cx = (minX + maxX) * 0.5f;
            float cz = (minZ + maxZ) * 0.5f;
            float px = panel.x + panel.width * 0.5f + (x - cx) * scale;
            float py = panel.y + panel.height * 0.5f - (z - cz) * scale;
            return new Vector2(px, py);
        }
    }
}
