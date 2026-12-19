using System.Collections.Generic;
using System.Text;
using NUnit.Framework;
using TickKart.Game;
using TickKart.Net;
using UnityEngine;

namespace TickKart.EditModeTests
{
    /// <summary>
    /// S2 客户端赛道数据/迷你 JSON/纯追踪/占位渲染的 EditMode 测试。
    /// 合成赛道为 100m×100m 方形闭环（每 1m 一点，N=400，length=400），起点 (0,0) 朝 +z。
    /// </summary>
    public class TrackDataTests
    {
        private static TrackData MakeSquareTrack(float side = 100f, float step = 1f, float roadWidth = 10f)
        {
            var t = new TrackData { Id = "test_square", Name = "Square", Length = side * 4f, RoadWidth = roadWidth, CheckpointCount = 8 };
            int perSide = Mathf.RoundToInt(side / step);
            for (int i = 0; i < perSide; i++)
            {
                float d = i * step;
                t.Points.Add(new TrackData.TrackPoint { X = 0f, Z = d, S = d });
            }
            for (int i = 0; i < perSide; i++)
            {
                float d = i * step;
                t.Points.Add(new TrackData.TrackPoint { X = d, Z = side, S = side + d });
            }
            for (int i = 0; i < perSide; i++)
            {
                float d = i * step;
                t.Points.Add(new TrackData.TrackPoint { X = side, Z = side - d, S = side * 2f + d });
            }
            for (int i = 0; i < perSide; i++)
            {
                float d = i * step;
                t.Points.Add(new TrackData.TrackPoint { X = side - d, Z = 0f, S = side * 3f + d });
            }
            for (int i = 1; i <= 8; i++)
            {
                t.Checkpoints.Add(new TrackData.TrackCheckpoint { Id = i, S = t.Length * i / 8f });
            }
            for (int i = 0; i < 4; i++)
            {
                t.Spawns.Add(new TrackData.TrackSpawn { X = 0f, Z = 3f + i, Yaw = 0f, S = 3f + i });
            }
            return t;
        }

        private const string DefaultItemBoxesJson =
            "[{\"id\":1,\"x\":0,\"z\":10,\"s\":10},{\"id\":2,\"x\":0,\"z\":12,\"s\":12}]";

        private static string TinyJson(string itemBoxes = DefaultItemBoxesJson, bool includeItemBoxes = true)
        {
            var sb = new StringBuilder();
            sb.Append("{\"version\":2,\"id\":\"tiny\",\"name\":\"Tiny\",\"length\":16,\"road_width\":8,\"checkpoint_count\":8,\"points\":[");
            for (int i = 0; i < 16; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"x\":0,\"z\":").Append(i).Append(",\"s\":").Append(i).Append('}');
            }
            sb.Append("],\"checkpoints\":[");
            for (int i = 1; i <= 8; i++)
            {
                if (i > 1) sb.Append(',');
                sb.Append("{\"id\":").Append(i).Append(",\"s\":").Append(i * 2).Append('}');
            }
            sb.Append("],\"spawns\":[");
            for (int i = 0; i < 4; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"x\":0,\"z\":").Append(3 + i).Append(",\"yaw\":0,\"s\":").Append(3 + i).Append('}');
            }
            if (includeItemBoxes)
                sb.Append("],\"item_boxes\":").Append(itemBoxes).Append(",\"visual\":{}}");
            else
                sb.Append("],\"visual\":{}}");
            return sb.ToString();
        }

        [Test]
        public void MiniJson_ParsesObjectsArraysEscapesNumbersAndNull()
        {
            object root = MiniJson.Parse("{\"a\":1,\"b\":[{\"name\":\"x\\n\\u4e2d\",\"v\":2.5},{\"name\":\"y\",\"ok\":true}],\"c\":null,\"d\":false}");
            Dictionary<string, object> obj = MiniJson.AsObject(root);
            Assert.IsNotNull(obj);
            Assert.AreEqual(1.0, MiniJson.Num(obj, "a"), 1e-9);
            Assert.AreEqual(1L, MiniJson.Long(obj, "a"));
            List<object> arr = MiniJson.AsArray(obj["b"]);
            Assert.AreEqual(2, arr.Count);
            Dictionary<string, object> e0 = MiniJson.AsObject(arr[0]);
            Assert.AreEqual("x\n中", MiniJson.Str(e0, "name"));
            Assert.AreEqual(2.5, MiniJson.Num(e0, "v"), 1e-9);
            Dictionary<string, object> e1 = MiniJson.AsObject(arr[1]);
            Assert.AreEqual("y", MiniJson.Str(e1, "name"));
            Assert.IsTrue(MiniJson.Bool(e1, "ok"));
            Assert.IsNull(obj["c"]);
            Assert.IsFalse(MiniJson.Bool(obj, "d", true));
            Assert.AreEqual("fallback", MiniJson.Str(obj, "missing", "fallback"));
        }

        [Test]
        public void TrackData_Parse_ParsesValidSchemaAndRejectsInvalid()
        {
            TrackData t = TrackData.Parse(TinyJson());
            Assert.AreEqual("tiny", t.Id);
            Assert.AreEqual("Tiny", t.Name);
            Assert.AreEqual(16f, t.Length, 1e-4f);
            Assert.AreEqual(8f, t.RoadWidth, 1e-4f);
            Assert.AreEqual(16, t.Points.Count);
            Assert.AreEqual(8, t.Checkpoints.Count);
            Assert.AreEqual(4, t.Spawns.Count);
            Assert.AreEqual(2, t.ItemBoxes.Count);
            Assert.AreEqual(1, t.ItemBoxes[0].Id);
            Assert.AreEqual(0f, t.ItemBoxes[0].X, 1e-4f);
            Assert.AreEqual(10f, t.ItemBoxes[0].Z, 1e-4f);
            Assert.AreEqual(10f, t.ItemBoxes[0].S, 1e-4f);
            Assert.AreEqual(2, t.ItemBoxes[1].Id);
            Assert.AreEqual(12f, t.ItemBoxes[1].S, 1e-4f);
            Assert.AreEqual(15f, t.Points[15].Z, 1e-4f);
            Assert.AreEqual(2f, t.Checkpoints[0].S, 1e-4f);
            Assert.AreEqual(6f, t.Spawns[3].Z, 1e-4f);

            Assert.Throws<System.FormatException>(() => TrackData.Parse("{\"version\":1}"));
            Assert.Throws<System.FormatException>(() => TrackData.Parse("{\"version\":2}"));
            Assert.Throws<System.FormatException>(() => TrackData.Parse("{\"version\":2,\"length\":0,\"road_width\":10}"));
            Assert.Throws<System.FormatException>(() => TrackData.Parse("{\"version\":2,\"length\":10,\"road_width\":10,\"points\":[{\"x\":0,\"z\":0,\"s\":0}]}"));
            Assert.Throws<System.FormatException>(() => TrackData.Parse("not json"));
            // schema v1 文档即便其余字段合法也必须拒绝
            Assert.Throws<System.FormatException>(() => TrackData.Parse(TinyJson().Replace("\"version\":2", "\"version\":1")));
        }

        [Test]
        public void TrackData_Parse_ValidatesItemBoxes()
        {
            // 缺失 item_boxes
            Assert.Throws<System.FormatException>(() => TrackData.Parse(TinyJson(includeItemBoxes: false)));
            // 项数不在 [1,16]
            Assert.Throws<System.FormatException>(() => TrackData.Parse(TinyJson("[]")));
            var many = new StringBuilder("[");
            for (int i = 1; i <= 17; i++)
            {
                if (i > 1) many.Append(',');
                many.Append("{\"id\":").Append(i).Append(",\"x\":0,\"z\":10,\"s\":10}");
            }
            many.Append(']');
            Assert.Throws<System.FormatException>(() => TrackData.Parse(TinyJson(many.ToString())));
            // id 断号 / 重复 / 非整数
            Assert.Throws<System.FormatException>(() => TrackData.Parse(TinyJson(
                "[{\"id\":1,\"x\":0,\"z\":10,\"s\":10},{\"id\":3,\"x\":0,\"z\":12,\"s\":12}]")));
            Assert.Throws<System.FormatException>(() => TrackData.Parse(TinyJson(
                "[{\"id\":1,\"x\":0,\"z\":10,\"s\":10},{\"id\":1,\"x\":0,\"z\":12,\"s\":12}]")));
            Assert.Throws<System.FormatException>(() => TrackData.Parse(TinyJson(
                "[{\"id\":1.5,\"x\":0,\"z\":10,\"s\":10}]")));
            // x/z/s 缺失或非数
            Assert.Throws<System.FormatException>(() => TrackData.Parse(TinyJson(
                "[{\"id\":1,\"z\":10,\"s\":10}]")));
            Assert.Throws<System.FormatException>(() => TrackData.Parse(TinyJson(
                "[{\"id\":1,\"x\":\"bad\",\"z\":10,\"s\":10}]")));
            // s 越界（须 0 <= s < length=16）
            Assert.Throws<System.FormatException>(() => TrackData.Parse(TinyJson(
                "[{\"id\":1,\"x\":0,\"z\":10,\"s\":-1}]")));
            Assert.Throws<System.FormatException>(() => TrackData.Parse(TinyJson(
                "[{\"id\":1,\"x\":0,\"z\":10,\"s\":16}]")));
            // 横向距中心线 > road_width/2 - 1.0（8/2 - 1 = 3.0）
            Assert.Throws<System.FormatException>(() => TrackData.Parse(TinyJson(
                "[{\"id\":1,\"x\":3.5,\"z\":10,\"s\":10}]")));
            // 两箱距 < 1.5m
            Assert.Throws<System.FormatException>(() => TrackData.Parse(TinyJson(
                "[{\"id\":1,\"x\":0,\"z\":10,\"s\":10},{\"id\":2,\"x\":0,\"z\":11,\"s\":11}]")));
            // 距 spawn 中心 <= 3.0m（spawn 在 (0, 5)）
            Assert.Throws<System.FormatException>(() => TrackData.Parse(TinyJson(
                "[{\"id\":1,\"x\":0,\"z\":5,\"s\":5}]")));
            // 合法边界样例
            TrackData ok = TrackData.Parse(TinyJson(
                "[{\"id\":1,\"x\":2.5,\"z\":9.5,\"s\":9.5},{\"id\":2,\"x\":0,\"z\":11,\"s\":11}]"));
            Assert.AreEqual(2, ok.ItemBoxes.Count);
            Assert.AreEqual(2.5f, ok.ItemBoxes[0].X, 1e-4f);
            Assert.AreEqual(9.5f, ok.ItemBoxes[0].Z, 1e-4f);
            Assert.AreEqual(9.5f, ok.ItemBoxes[0].S, 1e-4f);
        }

        [Test]
        public void TrackData_TryLoadDefault_LoadsRepoTrack01()
        {
            TrackData t;
            string err;
            bool ok = TrackData.TryLoadDefault(out t, out err);
            Assert.IsTrue(ok, "TryLoadDefault failed: " + err);
            Assert.AreEqual("track01", t.Id);
            Assert.AreEqual(14f, t.RoadWidth, 1e-3f);
            Assert.AreEqual(8, t.Checkpoints.Count);
            Assert.AreEqual(4, t.Spawns.Count);
            Assert.Greater(t.Points.Count, 500);
            Assert.Greater(t.Length, 500f);
            // S3 schema v2：16 个道具箱，id 1..16 按组序 -> 横向序，4 组中心 s 等距（100/500.87/901.74/1302.61）
            Assert.AreEqual(16, t.ItemBoxes.Count);
            float[] groupS = { 100f, 100f, 100f, 100f, 500.87f, 500.87f, 500.87f, 500.87f, 901.74f, 901.74f, 901.74f, 901.74f, 1302.61f, 1302.61f, 1302.61f, 1302.61f };
            for (int i = 0; i < 16; i++)
            {
                Assert.AreEqual(i + 1, t.ItemBoxes[i].Id, "item box id at " + i);
                Assert.AreEqual(groupS[i], t.ItemBoxes[i].S, 1e-2f, "item box s at " + i);
                Assert.GreaterOrEqual(t.ItemBoxes[i].S, 0f);
                Assert.Less(t.ItemBoxes[i].S, t.Length);
            }
            // 弧长单调递增且首点在原点附近（闭合环道）
            for (int i = 1; i < t.Points.Count; i++)
            {
                Assert.Greater(t.Points[i].S, t.Points[i - 1].S, "s must be increasing at " + i);
            }
            Assert.Greater(t.Points[0].S, -1e-4f);
            Assert.Less(t.Points[0].S, 1f);
            // 4 个发车格单排均匀分布（间距 3.5m = road_width/4）
            for (int i = 0; i < t.Spawns.Count; i++)
            {
                for (int j = i + 1; j < t.Spawns.Count; j++)
                {
                    float dx = t.Spawns[i].X - t.Spawns[j].X;
                    float dz = t.Spawns[i].Z - t.Spawns[j].Z;
                    Assert.Greater(Mathf.Sqrt(dx * dx + dz * dz), 2.4f, "spawns " + i + "/" + j + " too close");
                }
            }
        }

        [Test]
        public void TrackPilot_CenteredHeadingGoesStraightFullThrottle()
        {
            TrackData t = MakeSquareTrack();
            var pilot = new TrackPilot();
            float steer, thr, brk;
            pilot.Control(t, 0f, 0f, 0f, 0f, out steer, out thr, out brk);
            Assert.AreEqual(0f, steer, 1e-4f);
            Assert.AreEqual(1f, thr, 1e-5f);
            Assert.AreEqual(0f, brk, 1e-5f);
        }

        [Test]
        public void TrackPilot_LaneOffsetAndSlotParitySteerToCorrectSide()
        {
            TrackData t = MakeSquareTrack();
            float steer, thr, brk;
            var right = new TrackPilot();
            right.Control(t, 1.5f, 0f, 0f, 0f, out steer, out thr, out brk);
            Assert.Greater(steer, 0.3f);
            Assert.AreEqual(1f, thr, 1e-5f);
            Assert.AreEqual(0f, brk, 1e-5f);

            var left = new TrackPilot();
            left.Control(t, -1.5f, 0f, 0f, 0f, out steer, out thr, out brk);
            Assert.Less(steer, -0.3f);

            // 偶 slot 左道（负）、奇 slot 右道（正），与 C++ bot 一致
            Assert.AreEqual(-1.5f, TrackPilot.LaneForSlot(0));
            Assert.AreEqual(1.5f, TrackPilot.LaneForSlot(1));
            Assert.AreEqual(0f, TrackPilot.LaneForSlot(-1));
            var slot0 = new TrackPilot();
            slot0.ControlForSlot(t, 0, 0f, 0f, 0f, out steer, out thr, out brk);
            Assert.Less(steer, -0.3f);
            var slot1 = new TrackPilot();
            slot1.ControlForSlot(t, 1, 0f, 0f, 0f, out steer, out thr, out brk);
            Assert.Greater(steer, 0.3f);
        }

        [Test]
        public void TrackPilot_LargeHeadingErrorClampsSteerAndBrakes()
        {
            TrackData t = MakeSquareTrack();
            var pilot = new TrackPilot();
            float steer, thr, brk;
            pilot.Control(t, 0f, 0f, 0f, Mathf.PI, out steer, out thr, out brk);
            Assert.AreEqual(0f, thr, 1e-5f);
            Assert.Greater(brk, 0.2f);
            Assert.AreEqual(1f, Mathf.Abs(steer), 1e-4f);
        }

        [Test]
        public void TrackVisual_BuildsClosedStripMeshesWithoutColliders()
        {
            TrackData t = MakeSquareTrack();
            GameObject root = null;
            try
            {
                root = TrackVisual.Build(t, null);
                Assert.AreEqual("TrackVisual", root.name);
                Assert.IsNotNull(root.transform.Find("Ground"));
                Assert.IsNotNull(root.transform.Find("StartLine"));
                int n = t.Points.Count;
                foreach (string name in new[] { "Road", "EdgeLeft", "EdgeRight" })
                {
                    Transform child = root.transform.Find(name);
                    Assert.IsNotNull(child, "missing " + name);
                    Mesh m = child.GetComponent<MeshFilter>().sharedMesh;
                    Assert.IsNotNull(m, "missing mesh " + name);
                    Assert.AreEqual((n + 1) * 2, m.vertexCount, name + " vertices");
                    Assert.AreEqual(n * 6, m.triangles.Length, name + " triangles");
                }
                Assert.AreEqual(0, root.GetComponentsInChildren<Collider>(true).Length);
            }
            finally
            {
                if (root != null) Object.DestroyImmediate(root);
            }
        }
    }
}
