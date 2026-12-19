using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace TickKart.TrackAuthoring
{
    /// <summary>
    /// track01 导出：直道段 L(len) + 圆弧段 A(angleDeg, radius)（angle>0 右转，180° 圆弧即发卡弯）序列
    /// → 0.05m 细密折线 → 以起点 (0,0) 朝 -x（西，主直道）为 s=0 按 0.5m 等弧长重采样（s 存弦长累计）
    /// → 自动校验闭合 / 总转角 / 自交 / 非相邻最小间距 / 最小转弯半径 → 写 shared/tracks/track01.json。
    /// </summary>
    public static class TrackExporter
    {
        private struct V2
        {
            public double x, z;
            public V2(double x, double z) { this.x = x; this.z = z; }
        }

        private const string TrackId = "track01";
        private const string TrackName = "TickKart Drift Loop";
        private const double RoadWidth = 14.0;
        private const int CheckpointCount = 8;
        private const double DenseStep = 0.05;
        private const double SampleStep = 0.5;

        // 线形约束（导出时自动校验）
        private const double MinTurnRadius = 11.0;    // 最急弯半径下限（满舵 22m/s 最小转弯半径约 10.1m）
        private const double MinGapMargin = 4.0;      // 非相邻路段中心线最小间距 ≥ 路宽 + 4m 余量
        private const double AdjacentSkip = 40.0;     // 沿赛道弧长差 < 40m 视为相邻路段，不计入间距/自交检查
        private const double MaxClosureError = 0.05;  // 段序列末端必须回到起点

        private struct Seg
        {
            public bool arc;
            public double angleDeg; // arc: 转角（>0 右转，<0 左转）
            public double radius;   // arc: 中心线半径
            public double length;   // line: 长度
        }

        private static Seg L(double len) { return new Seg { arc = false, length = len }; }
        private static Seg A(double angleDeg, double radius) { return new Seg { arc = true, angleDeg = angleDeg, radius = radius }; }

        /// <summary>对称蛇形宏展开：各弧转角系数 mult × thetaDeg，半径 R = len / (kof · sin(thetaDeg))，净转角 0、前向推进 = len。</summary>
        private static Seg[] S(double len, double thetaDeg, double kof, params int[] mult)
        {
            double r = len / (kof * Math.Sin(thetaDeg * Math.PI / 180.0));
            var arr = new Seg[mult.Length];
            for (int i = 0; i < mult.Length; i++) arr[i] = A(mult[i] * thetaDeg, r);
            return arr;
        }

        // 段序列（闭合环道，总转角 +360°）：起点 (0,0) 朝 -x（西，主直道），s=0 为起跑线；总长约 1603.5m
        // 漂移回环（仅 2 段直线：主直道 118.34m + 尖峰下坡直道 41.86m，其余全为圆弧/蛇形弯；两段未知直道长度由闭合条件解出）：
        // 底部主直道 → 底部大 S + 蛇形 → 左侧蛇形爬升 → 左上大弯 → 参考线形技术区（发卡/U 弯/顶部回头/鱼钩弯/尖峰发卡）
        // → 右侧大回环 → 回主直道
        // S2/S3/S5 为净转角 0 的对称蛇形宏：S2=A(+t,-t)，S3=A(+t,-2t,+t)，S5=A(+t,-2t,+2t,-2t,+t)，前向推进=给定长度
        private static Seg[] BuildSegs()
        {
            var s = new List<Seg>();
            s.Add(L(118.33886861052284));                 // 0  主直道（起终点，向西；起跑格 s=3.0）
            s.Add(A(-40, 60));                            // 1  底部大 S：左
            s.Add(A(80, 60));                             // 2  右
            s.Add(A(-40, 60));                            // 3  左 → 正西
            s.AddRange(S(85, 28, 4.0, 1, -2, 1));         // 4  底部蛇形（S3）
            s.Add(A(90, 33));                             // 5  左下角右转 90° → 北
            s.AddRange(S(155, 35, 4.0, 1, -2, 1));        // 6  左侧爬升蛇形（S3）→ 北
            s.Add(A(150, 22));                            // 7  左上大弯右转
            s.AddRange(S(50, 24, 2.0, 1, -1));            // 8  参考起点前蛇形（S2）
            s.Add(A(-60, 24));                            // 9  参考起点下坡左弯 → 东
            s.AddRange(S(28, 24, 2.0, 1, -1));            // 10 发卡前小 S（S2）
            s.Add(A(-180, 12));                           // 11 发卡弯1：左 U 弯 → 西
            s.Add(A(90, 12));                             // 12 右转 90° → 北
            s.AddRange(S(92, 35, 4.0, 1, -2, 1));         // 13 左侧长竖线蛇形（S3）→ 北
            s.Add(A(120, 14));                            // 14 顶部右转回头
            s.AddRange(S(195, 30, 8.0, 1, -2, 2, -2, 1)); // 15 长斜线俯冲：双波蛇形（S5）
            s.Add(A(120, 14));                            // 16 鱼钩弯：右
            s.Add(A(-120, 14));                           // 17 鱼钩弯：左
            s.Add(A(-50, 40));                            // 18 流向尖峰：左缓弯
            s.AddRange(S(18, 26, 2.0, 1, -1));            // 19 尖峰前小 S（S2）
            s.Add(A(155, 12));                            // 20 尖峰发卡右转
            s.Add(L(41.86213425997912));                  // 21 尖峰下坡直道（全图第二段也是最后一段直线）
            s.Add(A(-150, 12));                           // 22 底部发卡左转
            s.AddRange(S(22, 26, 2.0, 1, -1));            // 23 发卡后小 S（S2）
            s.Add(A(30, 24));                             // 24 山顶小丘
            s.AddRange(S(48, 36, 2.0, 1, -1));            // 25 山丘后蛇形下坡（S2）
            s.Add(A(-12, 70));                            // 26 高速轻微左弯
            s.AddRange(S(28, 26, 2.0, 1, -1));            // 27 小 S（S2）
            s.Add(A(177, 17));                            // 28 右侧大回环
            s.AddRange(S(58, 28, 2.0, 1, -1));            // 29 回主直道前蛇形（S2）
            return s.ToArray();
        }

        private static readonly Seg[] Segs = BuildSegs();

        [MenuItem("TickKart/Export Track01")]
        public static void ExportTrack01()
        {
            try
            {
                string path = Path.GetFullPath(Path.Combine(Application.dataPath, "../../shared/tracks/track01.json"));
                var pts = BuildPoints(out double length, out double closureError, out double minRadius, out double minGap);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, BuildJson(pts, length), new UTF8Encoding(false));
                Debug.Log($"TRACK_EXPORT_OK points={pts.Count} length={length:F3} closure_error={closureError:F5} " +
                          $"min_radius={minRadius:F1} min_gap={minGap:F2} self_intersections=0 path={path}");
            }
            catch (Exception e)
            {
                Debug.LogError("[TrackExporter] FAIL: " + e.Message);
                throw;
            }
        }

        private static V2 Add(V2 a, V2 b) => new V2(a.x + b.x, a.z + b.z);
        private static V2 Sub(V2 a, V2 b) => new V2(a.x - b.x, a.z - b.z);
        private static V2 Mul(V2 a, double k) => new V2(a.x * k, a.z * k);
        private static double Dist(V2 a, V2 b) => Len(Sub(a, b));
        private static double Len(V2 a) => Math.Sqrt(a.x * a.x + a.z * a.z);
        private static double Cross(V2 a, V2 b, V2 c) => (b.x - a.x) * (c.z - a.z) - (b.z - a.z) * (c.x - a.x);

        private sealed class Point { public double x, z, s; }

        /// <summary>按段序列展开为 0.05m 细密折线，同时校验转角/半径/末端闭合。</summary>
        private static List<V2> BuildDense(out double endX, out double endZ, out double totalTurnDeg, out double minRadius)
        {
            var dense = new List<V2>(65536);
            double x = 0, z = 0, yaw = -Math.PI / 2; // 起点朝 -x（西，主直道）；yaw 增大为右转
            endX = endZ = totalTurnDeg = 0;
            minRadius = double.MaxValue;
            for (int i = 0; i < Segs.Length; i++)
            {
                Seg seg = Segs[i];
                if (!seg.arc)
                {
                    if (!(seg.length > 0)) throw new Exception($"segment {i}: line length must be > 0");
                    int n = Math.Max(1, (int)Math.Round(seg.length / DenseStep));
                    double dx = Math.Sin(yaw), dz = Math.Cos(yaw);
                    for (int k = 0; k < n; ++k)
                    {
                        double t = (double)k / n;
                        dense.Add(new V2(x + dx * seg.length * t, z + dz * seg.length * t));
                    }
                    x += dx * seg.length;
                    z += dz * seg.length;
                }
                else
                {
                    if (!(seg.radius >= MinTurnRadius))
                        throw new Exception($"segment {i}: arc radius {seg.radius:F2} < min {MinTurnRadius:F1}");
                    double absDeg = Math.Abs(seg.angleDeg);
                    if (absDeg < 1e-6 || absDeg >= 360.0)
                        throw new Exception($"segment {i}: bad arc angle {seg.angleDeg}");
                    minRadius = Math.Min(minRadius, seg.radius);
                    double rad = seg.angleDeg * Math.PI / 180.0;
                    double d = seg.angleDeg > 0 ? 1.0 : -1.0;
                    // 圆心 = 起点 + right * R * d；right = (cos yaw, -sin yaw)
                    double cx = x + Math.Cos(yaw) * seg.radius * d;
                    double cz = z - Math.Sin(yaw) * seg.radius * d;
                    double a0 = Math.Atan2(z - cz, x - cx);
                    double arcLen = Math.Abs(rad) * seg.radius;
                    int n = Math.Max(2, (int)Math.Round(arcLen / DenseStep));
                    for (int k = 0; k < n; ++k)
                    {
                        double a = a0 - rad * k / n;
                        dense.Add(new V2(cx + seg.radius * Math.Cos(a), cz + seg.radius * Math.Sin(a)));
                    }
                    double a1 = a0 - rad;
                    x = cx + seg.radius * Math.Cos(a1);
                    z = cz + seg.radius * Math.Sin(a1);
                    yaw += rad;
                    totalTurnDeg += seg.angleDeg;
                }
            }
            endX = x;
            endZ = z;
            return dense;
        }

        private static List<Point> BuildPoints(out double length, out double closureError, out double minRadius, out double minGap)
        {
            var dense = BuildDense(out double endX, out double endZ, out double totalTurnDeg, out minRadius);
            double endErr = Math.Sqrt(endX * endX + endZ * endZ);
            if (endErr > MaxClosureError)
                throw new Exception($"segment chain not closed: end=({endX:F3},{endZ:F3}) err={endErr:F4}");
            double turnMod = ((totalTurnDeg % 360.0) + 360.0) % 360.0;
            if (turnMod > 1e-6 && turnMod < 360.0 - 1e-6)
                throw new Exception($"total turn {totalTurnDeg:F2} deg is not a multiple of 360");

            int dn = dense.Count;
            var cum = new double[dn];
            for (int i = 1; i < dn; ++i) cum[i] = cum[i - 1] + Dist(dense[i - 1], dense[i]);
            double denseLen = cum[dn - 1] + Dist(dense[dn - 1], dense[0]);

            // 以生成起点 (0,0) 为 s=0 按 0.5m 等弧长重采样
            int n = (int)Math.Round(denseLen / SampleStep);
            var pts = new List<Point>(n);
            for (int k = 0; k < n; ++k)
            {
                V2 p = SampleDense(dense, cum, denseLen, denseLen * k / n);
                pts.Add(new Point { x = p.x, z = p.z, s = 0 });
            }
            double sAcc = 0;
            pts[0].s = 0;
            for (int k = 1; k < n; ++k)
            {
                sAcc += Dist(new V2(pts[k - 1].x, pts[k - 1].z), new V2(pts[k].x, pts[k].z));
                pts[k].s = sAcc;
            }
            double closeChord = Dist(new V2(pts[n - 1].x, pts[n - 1].z), new V2(pts[0].x, pts[0].z));
            length = pts[n - 1].s + closeChord;
            closureError = Math.Abs(length - denseLen);
            if (closureError >= 0.1) throw new Exception($"closure error too large: {closureError:F4}");
            for (int k = 0; k < n; ++k)
            {
                V2 a = new V2(pts[k].x, pts[k].z);
                V2 b = new V2(pts[(k + 1) % n].x, pts[(k + 1) % n].z);
                double d = Dist(a, b);
                if (d < 0.45 || d > 0.55) throw new Exception($"segment {k} length {d:F4} out of range");
            }
            ValidateLayout(pts, length, out minGap);
            return pts;
        }

        private static V2 SampleDense(List<V2> dense, double[] cum, double total, double s)
        {
            s %= total;
            if (s < 0) s += total;
            int lo = 0, hi = cum.Length - 1;
            while (lo + 1 < hi) { int mid = (lo + hi) / 2; if (cum[mid] <= s) lo = mid; else hi = mid; }
            double seg = (lo + 1 < dense.Count) ? cum[lo + 1] - cum[lo] : total - cum[lo];
            V2 a = dense[lo];
            V2 b = dense[(lo + 1) % dense.Count];
            double k = seg > 1e-12 ? (s - cum[lo]) / seg : 0;
            return new V2(a.x + (b.x - a.x) * k, a.z + (b.z - a.z) * k);
        }

        /// <summary>线形校验：非相邻路段最小间距（≥ 路宽 + 余量）+ 无自交。</summary>
        private static void ValidateLayout(List<Point> pts, double length, out double minGap)
        {
            int n = pts.Count;
            double minD2 = double.MaxValue;
            for (int i = 0; i < n; ++i)
            {
                double xi = pts[i].x, zi = pts[i].z, si = pts[i].s;
                for (int j = i + 1; j < n; ++j)
                {
                    double sep = pts[j].s - si;
                    if (sep < AdjacentSkip || length - sep < AdjacentSkip) continue;
                    double dx = pts[j].x - xi, dz = pts[j].z - zi;
                    double d2 = dx * dx + dz * dz;
                    if (d2 < minD2) minD2 = d2;
                }
            }
            double minCenter = Math.Sqrt(minD2);
            double minAllowed = RoadWidth + MinGapMargin;
            if (minCenter < minAllowed)
                throw new Exception($"non-adjacent sections too close: centerline {minCenter:F2}m < {minAllowed:F2}m " +
                                    $"(road_width={RoadWidth:F1} + margin={MinGapMargin:F1})");
            minGap = minCenter - RoadWidth;

            // 自交：0.5m 折线非相邻边（不含共享顶点/首尾相邻边）不得相交
            for (int i = 0; i < n; ++i)
            {
                V2 a = new V2(pts[i].x, pts[i].z);
                V2 b = new V2(pts[(i + 1) % n].x, pts[(i + 1) % n].z);
                double ax0 = Math.Min(a.x, b.x), ax1 = Math.Max(a.x, b.x);
                double az0 = Math.Min(a.z, b.z), az1 = Math.Max(a.z, b.z);
                for (int j = i + 1; j < n; ++j)
                {
                    if (j == i + 1 || (i == 0 && j == n - 1)) continue;
                    V2 c = new V2(pts[j].x, pts[j].z);
                    V2 d = new V2(pts[(j + 1) % n].x, pts[(j + 1) % n].z);
                    if (Math.Max(c.x, d.x) < ax0 || Math.Min(c.x, d.x) > ax1) continue;
                    if (Math.Max(c.z, d.z) < az0 || Math.Min(c.z, d.z) > az1) continue;
                    double d1 = Cross(a, b, c), d2 = Cross(a, b, d), d3 = Cross(c, d, a), d4 = Cross(c, d, b);
                    bool cross1 = (d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0);
                    bool cross2 = (d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0);
                    if (cross1 && cross2)
                        throw new Exception($"self-intersection near s={pts[i].s:F1} and s={pts[j].s:F1}");
                }
            }
        }

        private static Point SamplePolyline(List<Point> pts, double length, double s, out double tx, out double tz)
        {
            int n = pts.Count;
            s %= length;
            if (s < 0) s += length;
            int k = 0;
            while (k + 1 < n && pts[k + 1].s <= s) k++;
            Point a = pts[k], b = pts[(k + 1) % n];
            double segLen = (k + 1 < n) ? b.s - a.s : length - a.s;
            double t = segLen > 1e-12 ? (s - a.s) / segLen : 0;
            tx = b.x - a.x;
            tz = b.z - a.z;
            double tl = Math.Sqrt(tx * tx + tz * tz);
            if (tl > 1e-12) { tx /= tl; tz /= tl; } else { tx = 0; tz = 1; }
            return new Point { x = a.x + (b.x - a.x) * t, z = a.z + (b.z - a.z) * t, s = s };
        }

        private static string F(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);

        private static string BuildJson(List<Point> pts, double length)
        {
            var sb = new StringBuilder(300000);
            sb.Append("{\n");
            sb.Append($"  \"version\": 1,\n  \"id\": \"{TrackId}\",\n  \"name\": \"{TrackName}\",\n");
            sb.Append($"  \"length\": {F(length)},\n  \"road_width\": {F(RoadWidth)},\n  \"checkpoint_count\": {CheckpointCount},\n");
            sb.Append("  \"points\": [\n");
            for (int i = 0; i < pts.Count; ++i)
            {
                sb.Append($"    {{\"x\": {F(pts[i].x)}, \"z\": {F(pts[i].z)}, \"s\": {F(pts[i].s)}}}");
                sb.Append(i + 1 < pts.Count ? ",\n" : "\n");
            }
            sb.Append("  ],\n  \"checkpoints\": [\n");
            for (int k = 1; k <= CheckpointCount; ++k)
            {
                sb.Append($"    {{\"id\": {k}, \"s\": {F(length * k / CheckpointCount)}}}");
                sb.Append(k < CheckpointCount ? ",\n" : "\n");
            }
            sb.Append("  ],\n  \"spawns\": [\n");
            // 4 个发车格单排均匀分布，横向间距 = road_width/4，居中对称
            double[] spawnS = { 3.0, 3.0, 3.0, 3.0 };
            double quarter = RoadWidth / 4.0;
            double[] spawnLat = { -quarter * 1.5, -quarter * 0.5, quarter * 0.5, quarter * 1.5 };
            for (int i = 0; i < 4; ++i)
            {
                Point c = SamplePolyline(pts, length, spawnS[i], out double tx, out double tz);
                double x = c.x + tz * spawnLat[i];
                double z = c.z - tx * spawnLat[i];
                double yaw = Math.Atan2(tx, tz);
                sb.Append($"    {{\"x\": {F(x)}, \"z\": {F(z)}, \"yaw\": {F(yaw)}, \"s\": {F(spawnS[i])}}}");
                sb.Append(i < 3 ? ",\n" : "\n");
            }
            sb.Append("  ],\n  \"item_boxes\": [],\n  \"visual\": {}\n}\n");
            return sb.ToString();
        }
    }
}
