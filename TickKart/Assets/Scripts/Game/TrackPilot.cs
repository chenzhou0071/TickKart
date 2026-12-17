using System.Collections.Generic;
using UnityEngine;

namespace TickKart.Game
{
    /// <summary>
    /// 客户端赛道跟随自动驾驶（纯追踪；与 tools/bot/main.cpp Pursuit、tools/smoke/dod_s2.py Autopilot 同算法）：
    /// 局部窗口最近中心线点（last_idx±60，首次全局）→ 沿正向弧长累加到前视 8m → 切线右法线偏车道 →
    /// 目标航向误差 err → steer=clamp(err*gain,-1,1)，|err|>0.7 时松油门并轻刹（0.25）。
    /// 车道按槽位奇偶：偶 slot 左道 -1.5m / 奇 slot 右道 +1.5m（与 C++ bot 一致，避免同排并线相撞）。
    /// </summary>
    public sealed class TrackPilot
    {
        public const float DefaultGain = 2.5f;
        public const float DefaultLookahead = 8f;
        public const float LaneOffset = 1.5f;
        public const int SearchWindow = 60;
        private const float LargeErrorRad = 0.7f;

        public float Gain;
        public float Lookahead;

        private int _lastIdx;
        private bool _hasIdx;

        public TrackPilot(float gain = DefaultGain, float lookahead = DefaultLookahead)
        {
            Gain = gain > 0.05f ? gain : DefaultGain;
            Lookahead = lookahead > 0.5f ? lookahead : DefaultLookahead;
        }

        public static float LaneForSlot(int slot)
        {
            if (slot < 0) return 0f;
            return (slot % 2 == 0) ? -LaneOffset : LaneOffset;
        }

        public void Reset()
        {
            _lastIdx = 0;
            _hasIdx = false;
        }

        public void ControlForSlot(TrackData track, int slot, float x, float z, float yaw,
            out float steer, out float throttle, out float brake)
        {
            Control(track, LaneForSlot(slot), x, z, yaw, out steer, out throttle, out brake);
        }

        public void Control(TrackData track, float lane, float x, float z, float yaw,
            out float steer, out float throttle, out float brake)
        {
            List<TrackData.TrackPoint> pts = track.Points;
            int n = pts.Count;
            int best = _lastIdx;
            float bestD2 = float.MaxValue;
            int lo = _hasIdx ? _lastIdx - SearchWindow : 0;
            int hi = _hasIdx ? _lastIdx + SearchWindow : n - 1;
            for (int k = lo; k <= hi; k++)
            {
                int i = ((k % n) + n) % n;
                float dx = pts[i].X - x;
                float dz = pts[i].Z - z;
                float d2 = dx * dx + dz * dz;
                if (d2 < bestD2)
                {
                    bestD2 = d2;
                    best = i;
                }
            }
            _lastIdx = best;
            _hasIdx = true;

            int ti = best;
            float acc = 0f;
            for (int k = 0; k < n; k++)
            {
                int ni = (ti + 1) % n;
                float ds = pts[ni].S - pts[ti].S;
                if (ds < 0f) ds += track.Length;
                acc += ds;
                ti = ni;
                if (acc >= Lookahead) break;
            }
            int tni = (ti + 1) % n;
            float tx = pts[tni].X - pts[ti].X;
            float tz = pts[tni].Z - pts[ti].Z;
            float tl = Mathf.Sqrt(tx * tx + tz * tz);
            if (tl > 1e-9f) { tx /= tl; tz /= tl; }
            else { tx = 0f; tz = 1f; }
            // 切线右侧法线 (tz, -tx)：lane>0 偏右，lane<0 偏左
            float targetX = pts[ti].X + tz * lane;
            float targetZ = pts[ti].Z - tx * lane;
            float err = Mathf.Atan2(targetX - x, targetZ - z) - yaw;
            while (err > Mathf.PI) err -= 2f * Mathf.PI;
            while (err < -Mathf.PI) err += 2f * Mathf.PI;
            steer = Mathf.Clamp(err * Gain, -1f, 1f);
            throttle = 1f;
            brake = 0f;
            if (Mathf.Abs(err) > LargeErrorRad)
            {
                throttle = 0f;
                brake = 0.25f;
            }
        }
    }
}
