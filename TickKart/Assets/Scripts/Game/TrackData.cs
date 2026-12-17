using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using TickKart.Net;
using UnityEngine;

namespace TickKart.Game
{
    /// <summary>
    /// S2 赛道数据（shared/tracks/track01.json，schema v1）。
    /// 查找顺序与 runtime-data/client.json 一致：从 Application.dataPath 向上 6 层找 shared/tracks/track01.json，
    /// 再查当前工作目录与 AppContext.BaseDirectory（独立包分发时 shared/tracks 放在 exe 同级或用相对目录）。
    /// </summary>
    public sealed class TrackData
    {
        public const string DefaultTrackId = "track01";
        public string Id = "track01";
        public string Name = "";
        public float Length;
        public float RoadWidth = 12f;
        public int CheckpointCount = 8;
        public readonly List<TrackPoint> Points = new List<TrackPoint>();
        public readonly List<TrackCheckpoint> Checkpoints = new List<TrackCheckpoint>();
        public readonly List<TrackSpawn> Spawns = new List<TrackSpawn>();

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

        public static TrackData Load(string path)
        {
            return Parse(File.ReadAllText(path, Encoding.UTF8));
        }

        public static TrackData Parse(string json)
        {
            Dictionary<string, object> root = MiniJson.AsObject(MiniJson.Parse(json));
            if (root == null) throw new FormatException("track json root must be an object");
            if (MiniJson.Long(root, "version", 0) != 1) throw new FormatException("unsupported track version (want 1)");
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
            return t;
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
