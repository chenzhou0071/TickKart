using System;
using System.Text;
using NUnit.Framework;
using TickKart.Game;

namespace TickKart.Tests
{
    /// <summary>
    /// S4 Task 4：TrackData.BuildBlob() 生成 TKT1（24B 头 + 12B×N 点），
    /// 与 server/service/rules/track.lua 的 string.pack 格式逐字节一致。
    /// </summary>
    public class TrackBlobTests
    {
        private const int HeaderSize = 24;
        private const int PointSize = 12;

        private static void PutU16(byte[] b, int off, ushort v)
        {
            b[off] = (byte)(v & 0xFF);
            b[off + 1] = (byte)((v >> 8) & 0xFF);
        }

        private static void PutU32(byte[] b, int off, uint v)
        {
            b[off] = (byte)(v & 0xFF);
            b[off + 1] = (byte)((v >> 8) & 0xFF);
            b[off + 2] = (byte)((v >> 16) & 0xFF);
            b[off + 3] = (byte)((v >> 24) & 0xFF);
        }

        private static void PutF32(byte[] b, int off, float v)
        {
            byte[] f = BitConverter.GetBytes(v);
            Buffer.BlockCopy(f, 0, b, off, 4);
        }

        private static uint GetU32(byte[] b, int off)
        {
            return (uint)b[off]
                | ((uint)b[off + 1] << 8)
                | ((uint)b[off + 2] << 16)
                | ((uint)b[off + 3] << 24);
        }

        private static ushort GetU16(byte[] b, int off)
        {
            return (ushort)(b[off] | (b[off + 1] << 8));
        }

        // 16 点最小合法赛道 JSON（与 TrackDataTests.TinyJson 同结构）：长 16m、宽 8m
        private static string TinyTrackJson()
        {
            var sb = new StringBuilder();
            sb.Append("{\"version\":2,\"id\":\"tiny\",\"name\":\"Tiny\",\"length\":16,\"road_width\":8,\"checkpoint_count\":8,\"points\":[");
            for (int i = 0; i < 16; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("{\"x\":").Append(i * 0.5).Append(",\"z\":").Append(i).Append(",\"s\":").Append(i).Append('}');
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
            // 道具箱落在斜线折线上（x=0.5z）且距 spawn 与彼此满足 TrackData 几何校验
            sb.Append("],\"item_boxes\":[{\"id\":1,\"x\":3.5,\"z\":7,\"s\":7},{\"id\":2,\"x\":6.5,\"z\":13,\"s\":13}],\"visual\":{}}");
            return sb.ToString();
        }

        [Test]
        public void BuildBlobMatchesManualTkt1Bytes()
        {
            TrackData t = TrackData.Parse(TinyTrackJson());
            byte[] blob = t.BuildBlob();
            Assert.AreEqual(HeaderSize + 16 * PointSize, blob.Length);

            var expected = new byte[blob.Length];
            PutU32(expected, 0, 0x31544B54u); // magic "TKT1"
            PutU16(expected, 4, 1);           // version
            PutU16(expected, 6, 0);           // reserved
            PutU32(expected, 8, 16);          // point count
            PutU32(expected, 12, 8);          // checkpoint count
            PutF32(expected, 16, 16f);        // length
            PutF32(expected, 20, 8f);         // road_width
            for (int i = 0; i < 16; i++)
            {
                int off = HeaderSize + i * PointSize;
                PutF32(expected, off, i * 0.5f);
                PutF32(expected, off + 4, i);
                PutF32(expected, off + 8, i);
            }
            CollectionAssert.AreEqual(expected, blob);
        }

        [Test]
        public void BuildBlobFromRepoTrack01MatchesHeaderAndLength()
        {
            TrackData t;
            string err;
            Assert.IsTrue(TrackData.TryLoadDefault(out t, out err), "TryLoadDefault failed: " + err);
            byte[] blob = t.BuildBlob();
            Assert.AreEqual(HeaderSize + PointSize * t.Points.Count, blob.Length);
            Assert.AreEqual(38508, blob.Length); // track01: 3207 点
            Assert.AreEqual(0x31544B54u, GetU32(blob, 0));
            Assert.AreEqual(1, GetU16(blob, 4));
            Assert.AreEqual(0, GetU16(blob, 6));
            Assert.AreEqual((uint)t.Points.Count, GetU32(blob, 8));
            Assert.AreEqual(8u, GetU32(blob, 12));
            Assert.AreEqual(t.Length, BitConverter.ToSingle(blob, 16));
            Assert.AreEqual(t.RoadWidth, BitConverter.ToSingle(blob, 20));
            foreach (int i in new[] { 0, t.Points.Count / 2, t.Points.Count - 1 })
            {
                int off = HeaderSize + i * PointSize;
                Assert.AreEqual(t.Points[i].X, BitConverter.ToSingle(blob, off), "x@" + i);
                Assert.AreEqual(t.Points[i].Z, BitConverter.ToSingle(blob, off + 4), "z@" + i);
                Assert.AreEqual(t.Points[i].S, BitConverter.ToSingle(blob, off + 8), "s@" + i);
            }
        }
    }
}
