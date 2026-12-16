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
    /// S2 track01 导出：22 顶点按 R 倒圆 → 0.05m 细密折线 → 以 P0 为起点按 0.5m 等弧长重采样
    ///（s 存弦长累计）→ 写 shared/tracks/track01.json。
    /// </summary>
    public static class TrackExporter
    {
        private struct V2
        {
            public double x, z;
            public V2(double x, double z) { this.x = x; this.z = z; }
        }

        private const string TrackId = "track01";
        private const string TrackName = "TickKart Ring";
        private const double RoadWidth = 12.0;
        private const int CheckpointCount = 8;
        private const double DenseArcStep = 0.05;
        private static readonly V2 StartP0 = new V2(-88.8, -75.0);
        private static readonly V2[] W =
        {
            new V2(-88.8, -105.5), new V2(-88.8, -33.3), new V2(-61.1, 5.6), new V2(-88.8, 50.0),
            new V2(-58.8, 86.6), new V2(-88.8, 138.8), new V2(-38.9, 158.7), new V2(5.6, 128.8),
            new V2(50.0, 151.0), new V2(88.8, 128.8), new V2(111.0, 77.7), new V2(73.3, 36.6),
            new V2(31.1, 17.8), new V2(12.2, -10.0), new V2(42.2, -42.2), new V2(88.8, -46.6),
            new V2(111.0, -88.8), new V2(83.3, -131.0), new V2(38.9, -138.8), new V2(0.0, -116.6),
            new V2(-38.9, -138.8), new V2(-72.2, -133.2),
        };
        private static readonly double[] R =
        {
            33.3, 24.4, 24.4, 24.4, 24.4, 26.6, 28.9, 22.2, 24.4, 26.6, 28.9,
            22.2, 24.4, 24.4, 24.4, 22.2, 28.9, 28.9, 24.4, 26.6, 26.6, 31.1,
        };

        [MenuItem("TickKart/Export Track01")]
        public static void ExportTrack01()
        {
            try
            {
                string path = Path.GetFullPath(Path.Combine(Application.dataPath, "../../shared/tracks/track01.json"));
                var pts = BuildPoints(out double length, out double closureError);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, BuildJson(pts, length), new UTF8Encoding(false));
                Debug.Log($"TRACK_EXPORT_OK points={pts.Count} length={length:F3} closure_error={closureError:F5} path={path}");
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
        private static double Dot(V2 a, V2 b) => a.x * b.x + a.z * b.z;
        private static double Len(V2 a) => Math.Sqrt(a.x * a.x + a.z * a.z);
        private static V2 Norm(V2 a) { double l = Len(a); return l > 1e-12 ? Mul(a, 1.0 / l) : new V2(1, 0); }
        private static double Dist(V2 a, V2 b) => Len(Sub(a, b));
        private static double Clamp(double v, double lo, double hi) => v < lo ? lo : (v > hi ? hi : v);

        private sealed class Point { public double x, z, s; }

        private static List<V2> BuildDense()
        {
            int n = W.Length;
            var tangent = new double[n];
            for (int i = 0; i < n; ++i)
            {
                V2 prev = W[(i + n - 1) % n], c = W[i], next = W[(i + 1) % n];
                V2 din = Norm(Sub(c, prev)), dout = Norm(Sub(next, c));
                double cosTheta = Clamp(-Dot(din, dout), -1.0, 1.0); // -din 与 dout 夹角 theta
                double theta = Math.Acos(cosTheta);
                if (theta < 1e-6 || theta > Math.PI - 1e-6) throw new Exception($"bad corner angle at W{i}");
                tangent[i] = R[i] / Math.Tan(theta * 0.5);
            }
            for (int i = 0; i < n; ++i)
            {
                double edgeLen = Dist(W[i], W[(i + 1) % n]);
                if (tangent[i] + tangent[(i + 1) % n] > edgeLen + 1e-6)
                    throw new Exception($"fillet overlap on edge W{i}-W{(i + 1) % n}");
            }
            var dense = new List<V2>(4096);
            for (int i = 0; i < n; ++i)
            {
                V2 prev = W[(i + n - 1) % n], c = W[i], next = W[(i + 1) % n];
                V2 din = Norm(Sub(c, prev)), dout = Norm(Sub(next, c));
                double cosTheta = Clamp(-Dot(din, dout), -1.0, 1.0); // -din 与 dout 夹角 theta
                double theta = Math.Acos(cosTheta);
                double t = tangent[i];
                V2 center = Add(c, Mul(Norm(Sub(dout, din)), R[i] / Math.Sin(theta * 0.5)));
                V2 tin = Sub(c, Mul(din, t)), tout = Add(c, Mul(dout, t));
                double cross = din.x * dout.z - din.z * dout.x;
                double sweep = Math.PI - theta;
                double dir = cross >= 0 ? 1.0 : -1.0;
                double a0 = Math.Atan2(tin.z - center.z, tin.x - center.x);
                int steps = Math.Max(2, (int)Math.Ceiling(sweep * R[i] / DenseArcStep));
                for (int k = 0; k <= steps; ++k)
                {
                    V2 p = k == 0 ? tin : (k == steps ? tout :
                        new V2(center.x + R[i] * Math.Cos(a0 + dir * sweep * k / steps),
                               center.z + R[i] * Math.Sin(a0 + dir * sweep * k / steps)));
                    if (dense.Count == 0 || Dist(dense[dense.Count - 1], p) > 1e-9) dense.Add(p);
                }
            }
            if (Dist(dense[0], dense[dense.Count - 1]) < 1e-9) dense.RemoveAt(dense.Count - 1);
            return dense;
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

        private static List<Point> BuildPoints(out double length, out double closureError)
        {
            var dense = BuildDense();
            int dn = dense.Count;
            var cum = new double[dn];
            for (int i = 1; i < dn; ++i) cum[i] = cum[i - 1] + Dist(dense[i - 1], dense[i]);
            double denseLen = cum[dn - 1] + Dist(dense[dn - 1], dense[0]);

            double bestD2 = double.MaxValue, s0 = 0;
            for (int i = 0; i < dn; ++i)
            {
                V2 a = dense[i], b = dense[(i + 1) % dn];
                V2 e = Sub(b, a), rel = Sub(StartP0, a);
                double e2 = Dot(e, e);
                double t = e2 > 1e-12 ? Clamp(Dot(rel, e) / e2, 0, 1) : 0;
                V2 q = Add(a, Mul(e, t));
                double d2 = Len(Sub(StartP0, q));
                d2 *= d2;
                if (d2 < bestD2)
                {
                    bestD2 = d2;
                    double sl = (i + 1 < dn) ? cum[i + 1] - cum[i] : denseLen - cum[i];
                    s0 = cum[i] + t * sl;
                }
            }

            int n = (int)Math.Round(denseLen / 0.5);
            var pts = new List<Point>(n);
            for (int k = 0; k < n; ++k)
            {
                V2 p = SampleDense(dense, cum, denseLen, s0 + denseLen * k / n);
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
            return pts;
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
            var sb = new StringBuilder(200000);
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
            double[] spawnS = { 3.0, 3.0, 3.0, 3.0 };
            double[] spawnLat = { -4.5, -1.5, 1.5, 4.5 };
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
