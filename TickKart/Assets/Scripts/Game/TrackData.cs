using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using TickKart.Net;
using UnityEngine;

namespace TickKart.Game
{
    /// <summary>
    /// S3 赛道数据（shared/tracks/track01.json，schema v2，含 item_boxes）。
    /// 查找顺序与 runtime-data/client.json 一致：从 Application.dataPath 向上 6 层找 shared/tracks/track01.json，
    /// 再查当前工作目录与 AppContext.BaseDirectory（独立包分发时 shared/tracks 放在 exe 同级或用相对目录）。
    /// </summary>
    public sealed class TrackData
    {
        public const string DefaultTrackId = "track01";
        public const int MaxItemBoxes = 16;
        public string Id = "track01";
        public string Name = "";
        public float Length;
        public float RoadWidth = 12f;
        public int CheckpointCount = 8;
        public readonly List<TrackPoint> Points = new List<TrackPoint>();
        public readonly List<TrackCheckpoint> Checkpoints = new List<TrackCheckpoint>();
        public readonly List<TrackSpawn> Spawns = new List<TrackSpawn>();
        public readonly List<TrackItemBox> ItemBoxes = new List<TrackItemBox>();

        public struct TrackPoint
        {
            public float X, Z, S;
        }

        public struct TrackCheckpoint
        {
            public int Id;
            public float S;
        }

        public struct TrackSpawn
        {
            public float X, Z, Yaw, S;
        }

        public struct TrackItemBox
        {
            public int Id;
            public float X, Z, S;
        }

        /// <summary>
        /// 生成服务端/simcore 共用的 TKT1 赛道 blob（与 server/service/rules/track.lua 逐字节一致）：
        /// 24B 头 &lt;I4 I2 I2 I4 I4 f f&gt;（magic 0x31544B54、version 1、reserved 0、#points、
        /// checkpoint_count、length、road_width）+ 每点 12B &lt;f f f&gt;（X, Z, S，顺序同 Points）。
        /// 总长 24 + 12×Points.Count（track01 = 38508 B）。
        /// </summary>
        public byte[] BuildBlob()
        {
            int n = Points.Count;
            var blob = new byte[24 + 12 * n];
            PutU32(blob, 0, 0x31544B54u); // 'TKT1'
            PutU16(blob, 4, 1);           // version
            PutU16(blob, 6, 0);           // reserved
            PutU32(blob, 8, (uint)n);
            PutU32(blob, 12, (uint)CheckpointCount);
            PutF32(blob, 16, Length);
            PutF32(blob, 20, RoadWidth);
            for (int i = 0; i < n; i++)
            {
                int off = 24 + i * 12;
                TrackPoint p = Points[i];
                PutF32(blob, off, p.X);
                PutF32(blob, off + 4, p.Z);
                PutF32(blob, off + 8, p.S);
            }
            return blob;
        }

        private static void PutU16(byte[] buf, int offset, ushort v)
        {
            buf[offset] = (byte)(v & 0xFF);
            buf[offset + 1] = (byte)((v >> 8) & 0xFF);
        }

        private static void PutU32(byte[] buf, int offset, uint v)
        {
            buf[offset] = (byte)(v & 0xFF);
            buf[offset + 1] = (byte)((v >> 8) & 0xFF);
            buf[offset + 2] = (byte)((v >> 16) & 0xFF);
            buf[offset + 3] = (byte)((v >> 24) & 0xFF);
        }

        private static void PutF32(byte[] buf, int offset, float v)
        {
            byte[] b = BitConverter.GetBytes(v); // 目标平台均为小端
            buf[offset] = b[0];
            buf[offset + 1] = b[1];
            buf[offset + 2] = b[2];
            buf[offset + 3] = b[3];
        }

        public static TrackData Load(string path)
        {
            return Parse(File.ReadAllText(path, Encoding.UTF8));
        }

        public static TrackData Parse(string json)
        {
            Dictionary<string, object> root = MiniJson.AsObject(MiniJson.Parse(json));
            if (root == null) throw new FormatException("track json root must be an object");
            if (MiniJson.Num(root, "version", 0) != 2.0) throw new FormatException("unsupported track version (want 2)");
            var t = new TrackData();
            t.Id = MiniJson.Str(root, "id", DefaultTrackId);
            t.Name = MiniJson.Str(root, "name", "");
            t.Length = (float)MiniJson.Num(root, "length", 0);
            t.RoadWidth = (float)MiniJson.Num(root, "road_width", 0);
            t.CheckpointCount = (int)MiniJson.Long(root, "checkpoint_count", 0);
            if (!(t.Length > 0f)) throw new FormatException("track length must be > 0");
            if (!(t.RoadWidth > 0f)) throw new FormatException("track road_width must be > 0");

            List<object> pts = MiniJson.AsArray(Get(root, "points"));
            if (pts == null) throw new FormatException("track points missing");
            foreach (object o in pts)
            {
                Dictionary<string, object> p = MiniJson.AsObject(o);
                if (p == null) throw new FormatException("track point must be object");
                t.Points.Add(new TrackPoint
                {
                    X = (float)MiniJson.Num(p, "x"),
                    Z = (float)MiniJson.Num(p, "z"),
                    S = (float)MiniJson.Num(p, "s"),
                });
            }
            if (t.Points.Count < 16) throw new FormatException("track points too few: " + t.Points.Count);

            List<object> cps = MiniJson.AsArray(Get(root, "checkpoints"));
            if (cps != null)
            {
                foreach (object o in cps)
                {
                    Dictionary<string, object> c = MiniJson.AsObject(o);
                    if (c == null) throw new FormatException("track checkpoint must be object");
                    t.Checkpoints.Add(new TrackCheckpoint
                    {
                        Id = (int)MiniJson.Long(c, "id"),
                        S = (float)MiniJson.Num(c, "s"),
                    });
                }
            }
            if (t.Checkpoints.Count != 8) throw new FormatException("track checkpoints must be 8, got " + t.Checkpoints.Count);

            List<object> sps = MiniJson.AsArray(Get(root, "spawns"));
            if (sps != null)
            {
                foreach (object o in sps)
                {
                    Dictionary<string, object> s = MiniJson.AsObject(o);
                    if (s == null) throw new FormatException("track spawn must be object");
                    t.Spawns.Add(new TrackSpawn
                    {
                        X = (float)MiniJson.Num(s, "x"),
                        Z = (float)MiniJson.Num(s, "z"),
                        Yaw = (float)MiniJson.Num(s, "yaw"),
                        S = (float)MiniJson.Num(s, "s"),
                    });
                }
            }
            if (t.Spawns.Count != 4) throw new FormatException("track spawns must be 4, got " + t.Spawns.Count);

            // S3 item_boxes（spec 2.3）：1..16 项，id 连续 1..N，x/z/s 有限，0 <= s < length
            List<object> boxes = MiniJson.AsArray(Get(root, "item_boxes"));
            if (boxes == null) throw new FormatException("track item_boxes missing");
            if (boxes.Count < 1 || boxes.Count > MaxItemBoxes)
                throw new FormatException("track item_boxes count out of range: " + boxes.Count);
            var seenIds = new bool[boxes.Count + 1];
            for (int i = 0; i < boxes.Count; i++)
            {
                Dictionary<string, object> b = MiniJson.AsObject(boxes[i]);
                if (b == null) throw new FormatException("track item box must be object");
                int id = RequireItemBoxInt(b, "id", i);
                if (id < 1 || id > boxes.Count)
                    throw new FormatException($"track item_box {i} id {id} out of range 1..{boxes.Count}");
                if (seenIds[id]) throw new FormatException("duplicate track item_box id " + id);
                seenIds[id] = true;
                double x = RequireItemBoxNumber(b, "x", i);
                double z = RequireItemBoxNumber(b, "z", i);
                double s = RequireItemBoxNumber(b, "s", i);
                float fx = (float)x, fz = (float)z, fs = (float)s;
                if (float.IsNaN(fx) || float.IsInfinity(fx) || float.IsNaN(fz) || float.IsInfinity(fz) ||
                    float.IsNaN(fs) || float.IsInfinity(fs))
                    throw new FormatException($"track item_box {id} x/z/s not finite");
                if (!(s >= 0.0 && s < t.Length))
                    throw new FormatException($"track item_box {id} s out of range: {s}");
                t.ItemBoxes.Add(new TrackItemBox { Id = id, X = fx, Z = fz, S = fs });
            }
            for (int id = 1; id <= boxes.Count; id++)
            {
                if (!seenIds[id]) throw new FormatException("track item_box ids must be contiguous 1..N");
            }
            ValidateItemBoxes(t);
            return t;
        }

        private static int RequireItemBoxInt(Dictionary<string, object> obj, string key, int index)
        {
            object v;
            if (!obj.TryGetValue(key, out v) || !(v is double))
                throw new FormatException($"track item_box {index} {key} must be number");
            double d = (double)v;
            if (double.IsNaN(d) || double.IsInfinity(d) || d != Math.Floor(d) || d < int.MinValue || d > int.MaxValue)
                throw new FormatException($"track item_box {index} {key} must be integer");
            return (int)d;
        }

        private static double RequireItemBoxNumber(Dictionary<string, object> obj, string key, int index)
        {
            object v;
            if (!obj.TryGetValue(key, out v) || !(v is double))
                throw new FormatException($"track item_box {index} {key} must be number");
            double d = (double)v;
            if (double.IsNaN(d) || double.IsInfinity(d))
                throw new FormatException($"track item_box {index} {key} must be finite");
            return d;
        }

        /// <summary>spec 2.3 几何校验：横向距 <= road_width/2 - 1.0、箱距 >= 1.5、距任一 spawn > 3.0。</summary>
        private static void ValidateItemBoxes(TrackData t)
        {
            const double SpacingMin = 1.5;
            const double SpawnMinDist = 3.0;
            const double Eps = 1e-4;
            double latLimit = t.RoadWidth * 0.5 - 1.0;
            int np = t.Points.Count;
            var xs = new double[np];
            var zs = new double[np];
            for (int i = 0; i < np; i++)
            {
                xs[i] = t.Points[i].X;
                zs[i] = t.Points[i].Z;
            }
            for (int i = 0; i < t.ItemBoxes.Count; i++)
            {
                TrackItemBox b = t.ItemBoxes[i];
                double dLat = PolylineDist(b.X, b.Z, xs, zs);
                if (dLat > latLimit + Eps)
                    throw new FormatException($"track item_box {b.Id} lateral distance {dLat:F3} > {latLimit:F3}");
                for (int k = 0; k < t.Spawns.Count; k++)
                {
                    double dSp = Dist(b.X, b.Z, t.Spawns[k].X, t.Spawns[k].Z);
                    if (dSp <= SpawnMinDist + Eps)
                        throw new FormatException($"track item_box {b.Id} too close to spawn {k}: {dSp:F3}");
                }
                for (int j = 0; j < i; j++)
                {
                    double d = Dist(b.X, b.Z, t.ItemBoxes[j].X, t.ItemBoxes[j].Z);
                    if (d < SpacingMin - Eps)
                        throw new FormatException($"track item_boxes {t.ItemBoxes[j].Id},{b.Id} too close: {d:F3}");
                }
            }
        }

        private static double PolylineDist(double px, double pz, double[] xs, double[] zs)
        {
            int n = xs.Length;
            double best = double.MaxValue;
            for (int i = 0; i < n; i++)
            {
                int j = (i + 1) % n;
                double ax = xs[i], az = zs[i];
                double dx = xs[j] - ax, dz = zs[j] - az;
                double l2 = dx * dx + dz * dz;
                double tt = l2 > 1e-12 ? ((px - ax) * dx + (pz - az) * dz) / l2 : 0.0;
                if (tt < 0.0) tt = 0.0;
                else if (tt > 1.0) tt = 1.0;
                double cx = ax + dx * tt, cz = az + dz * tt;
                double d = Math.Sqrt((px - cx) * (px - cx) + (pz - cz) * (pz - cz));
                if (d < best) best = d;
            }
            return best;
        }

        private static double Dist(double ax, double az, double bx, double bz)
        {
            double dx = ax - bx, dz = az - bz;
            return Math.Sqrt(dx * dx + dz * dz);
        }

        private static object Get(Dictionary<string, object> obj, string key)
        {
            object v;
            return obj.TryGetValue(key, out v) ? v : null;
        }

        public static bool TryLoadDefault(out TrackData track, out string error)
        {
            track = null;
            error = null;
            string path = FindDefaultPath();
            if (path == null)
            {
                error = "shared/tracks/track01.json not found (searched upward from Application.dataPath and cwd)";
                return false;
            }
            try
            {
                track = Load(path);
                return true;
            }
            catch (Exception e)
            {
                error = "load " + path + " failed: " + e.Message;
                track = null;
                return false;
            }
        }

        public static string FindDefaultPath()
        {
            try
            {
                var dir = new DirectoryInfo(Application.dataPath);
                for (int i = 0; i < 6 && dir != null; i++, dir = dir.Parent)
                {
                    string p = Path.Combine(dir.FullName, "shared", "tracks", DefaultTrackId + ".json");
                    if (File.Exists(p)) return p;
                }
                string cwd = Path.Combine(Directory.GetCurrentDirectory(), "shared", "tracks", DefaultTrackId + ".json");
                if (File.Exists(cwd)) return cwd;
                string exe = Path.Combine(AppContext.BaseDirectory, "shared", "tracks", DefaultTrackId + ".json");
                if (File.Exists(exe)) return exe;
            }
            catch { }
            return null;
        }
    }
}
