using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using NUnit.Framework;
using TickKart.Net;
using TickKart.Replay;

namespace TickKart.Tests
{
    /// <summary>回放文件格式 v1（ReplayFile.Parse / TryGetFrame / ReadMeta / ComputeTrackHash）EditMode 测试。</summary>
    public class ReplayFileTests
    {
        private static readonly string[] Animals = { "fika", "mimi", "mochi", "pudding" };
        private static readonly string[] Names = { "A", "B", "C", "小四" };
        private const int TrackIdLen = 7; // "track01"
        private const int RoomKeyLen = 2; // "k1"

        // ---------- 测试数据构造（独立于 ReplayFile 实现） ----------

        private static Protocol.KartState MakeKart(int slot, uint tick)
        {
            return new Protocol.KartState
            {
                Id = (byte)slot,
                X = 1.5f + slot * 10f + (tick - 100f) * 0.5f,
                Y = 0.25f * slot,
                Z = -2.5f - slot * 3f,
                Yaw = 0.1f * (slot + 1) + (tick - 100f) * 0.05f,
                Speed = 5f + slot * 2.5f,
                LastInputTick = tick - 1,
                LapsDone = (byte)slot,
                Rank = (byte)(4 - slot),
                DriftState = (byte)slot,
                Flags = (byte)(slot * 2),
                DriftCharge = (byte)(slot * 32),
                Item = (byte)(slot % 4),
            };
        }

        private static Protocol.SnapshotMissile MakeMissile(int i)
        {
            return new Protocol.SnapshotMissile
            {
                Id = (byte)(i + 1),
                Owner = (byte)(i + 1),
                X = 1.5f + i * 2f,
                Z = -2.5f - i,
                Yaw = 0.25f * (i + 1),
            };
        }

        private static Protocol.SnapshotBanana MakeBanana(int i)
        {
            return new Protocol.SnapshotBanana
            {
                Id = (byte)(100 + i),
                Owner = (byte)i,
                X = -3.5f - i,
                Z = 4.5f + i,
            };
        }

        private static byte[] MakePayload(uint tick, ushort boxMask, int nMissiles, int nBananas)
        {
            var karts = new Protocol.KartState[4];
            for (int i = 0; i < 4; ++i) karts[i] = MakeKart(i, tick);
            var missiles = new Protocol.SnapshotMissile[nMissiles];
            for (int i = 0; i < nMissiles; ++i) missiles[i] = MakeMissile(i);
            var bananas = new Protocol.SnapshotBanana[nBananas];
            for (int i = 0; i < nBananas; ++i) bananas[i] = MakeBanana(i);
            return Protocol.EncodeSnapshot(tick, karts, boxMask, missiles, bananas);
        }

        private static Protocol.TkEvent[] DefaultEvents()
        {
            return new[]
            {
                new Protocol.TkEvent { Type = 1, A = 0, B = 1, C = 0, Seq = 1, Tick = 100, Slot = 0, Pad = 0 },
                new Protocol.TkEvent { Type = 3, A = 2, B = 1, C = 7, Seq = 2, Tick = 102, Slot = 3, Pad = 0 },
            };
        }

        private static int ComputeHeaderSize()
        {
            int size = ReplayFile.HeaderFixedSize + TrackIdLen + RoomKeyLen;
            for (int i = 0; i < 4; ++i)
                size += 1 + Encoding.UTF8.GetByteCount(Animals[i]) + 2 + Encoding.UTF8.GetByteCount(Names[i]);
            return size;
        }

        private static void AppendU16(List<byte> buf, ushort v)
        {
            buf.Add((byte)(v & 0xFF));
            buf.Add((byte)(v >> 8));
        }

        private static void AppendU32(List<byte> buf, uint v)
        {
            buf.Add((byte)v);
            buf.Add((byte)(v >> 8));
            buf.Add((byte)(v >> 16));
            buf.Add((byte)(v >> 24));
        }

        private static void AppendU64(List<byte> buf, ulong v)
        {
            for (int i = 0; i < 8; ++i) buf.Add((byte)(v >> (8 * i)));
        }

        private static void AppendBytes(List<byte> buf, byte[] bytes)
        {
            foreach (byte b in bytes) buf.Add(b);
        }

        // 合成合法回放：4 车 × 3 帧（tick 100..102，帧 0 带 2 导弹+1 香蕉，帧 1 无实体，帧 2 带 1 香蕉）
        // + 2 条事件 + "小四" UTF-8 名册 + 88B header + 16B Footer
        private static byte[] BuildValid()
        {
            byte[] trackIdBytes = Encoding.UTF8.GetBytes("track01");
            byte[] roomKeyBytes = Encoding.UTF8.GetBytes("k1");
            int headerSize = ComputeHeaderSize();
            var buf = new List<byte>();
            AppendBytes(buf, Encoding.ASCII.GetBytes("TKR1"));
            AppendU16(buf, 1); // version
            AppendU16(buf, (ushort)headerSize);
            buf.Add(30); // tick_hz
            buf.Add(4); // n_karts
            buf.Add(2); // total_laps
            buf.Add(0); // reserved
            AppendU32(buf, 100); // start_tick
            AppendU64(buf, 0xdeadbeefcafebabeUL); // track_hash
            AppendU64(buf, 0); // seed
            AppendU16(buf, 240); // timeout_s
            AppendU16(buf, (ushort)trackIdBytes.Length);
            AppendU16(buf, (ushort)roomKeyBytes.Length);
            AppendBytes(buf, trackIdBytes);
            AppendBytes(buf, roomKeyBytes);
            for (int i = 0; i < 4; ++i)
            {
                byte[] a = Encoding.UTF8.GetBytes(Animals[i]);
                byte[] n = Encoding.UTF8.GetBytes(Names[i]);
                buf.Add((byte)a.Length);
                AppendBytes(buf, a);
                AppendU16(buf, (ushort)n.Length);
                AppendBytes(buf, n);
            }
            Assert.AreEqual(headerSize, buf.Count, "builder header size");
            byte[][] payloads =
            {
                MakePayload(100, 0x0005, 2, 1),
                MakePayload(101, 0, 0, 0),
                MakePayload(102, 0, 0, 1),
            };
            foreach (byte[] p in payloads)
            {
                AppendU16(buf, (ushort)p.Length);
                AppendBytes(buf, p);
            }
            Protocol.TkEvent[] events = DefaultEvents();
            foreach (Protocol.TkEvent ev in events) AppendBytes(buf, Protocol.EncodeEvent(ev));
            AppendU32(buf, (uint)payloads.Length);
            AppendU32(buf, (uint)events.Length);
            AppendU32(buf, 102);
            AppendBytes(buf, Encoding.ASCII.GetBytes("TKRE"));
            return buf.ToArray();
        }

        // ---------- 字节变异助手 ----------

        private static int GetU16(byte[] buf, int off)
        {
            return buf[off] | (buf[off + 1] << 8);
        }

        private static void PutU16(byte[] buf, int off, ushort v)
        {
            buf[off] = (byte)(v & 0xFF);
            buf[off + 1] = (byte)(v >> 8);
        }

        private static void PutU32(byte[] buf, int off, uint v)
        {
            buf[off] = (byte)v;
            buf[off + 1] = (byte)(v >> 8);
            buf[off + 2] = (byte)(v >> 16);
            buf[off + 3] = (byte)(v >> 24);
        }

        private static byte[] Mutate(byte[] src, Action<byte[]> mut)
        {
            var copy = (byte[])src.Clone();
            mut(copy);
            return copy;
        }

        private static byte[] Slice(byte[] src, int count)
        {
            var dst = new byte[count];
            Array.Copy(src, 0, dst, 0, count);
            return dst;
        }

        private static byte[] InsertByte(byte[] src, int index, byte val)
        {
            var dst = new byte[src.Length + 1];
            Array.Copy(src, 0, dst, 0, index);
            dst[index] = val;
            Array.Copy(src, index, dst, index + 1, src.Length - index);
            return dst;
        }

        private static byte[] RemoveByte(byte[] src, int index)
        {
            var dst = new byte[src.Length - 1];
            Array.Copy(src, 0, dst, 0, index);
            Array.Copy(src, index + 1, dst, index, src.Length - index - 1);
            return dst;
        }

        // ---------- 断言助手 ----------

        private static void AssertReject(byte[] data, string what)
        {
            bool ok = ReplayFile.Parse(data, out ReplayFile file, out string error);
            Assert.IsFalse(ok, "expected reject: " + what);
            Assert.IsNull(file, "file must be null: " + what);
            Assert.IsFalse(string.IsNullOrEmpty(error), "error must be non-empty: " + what);
        }

        private static void AssertKartEqual(Protocol.KartState e, Protocol.KartState a, string what)
        {
            Assert.AreEqual(e.Id, a.Id, what + " Id");
            Assert.AreEqual(e.X, a.X, 1e-5f, what + " X");
            Assert.AreEqual(e.Y, a.Y, 1e-5f, what + " Y");
            Assert.AreEqual(e.Z, a.Z, 1e-5f, what + " Z");
            Assert.AreEqual(e.Yaw, a.Yaw, 1e-5f, what + " Yaw");
            Assert.AreEqual(e.Speed, a.Speed, 1e-5f, what + " Speed");
            Assert.AreEqual(e.LastInputTick, a.LastInputTick, what + " LastInputTick");
            Assert.AreEqual(e.LapsDone, a.LapsDone, what + " LapsDone");
            Assert.AreEqual(e.Rank, a.Rank, what + " Rank");
            Assert.AreEqual(e.DriftState, a.DriftState, what + " DriftState");
            Assert.AreEqual(e.Flags, a.Flags, what + " Flags");
            Assert.AreEqual(e.DriftCharge, a.DriftCharge, what + " DriftCharge");
            Assert.AreEqual(e.Item, a.Item, what + " Item");
        }

        private static void AssertMissileEqual(Protocol.SnapshotMissile e, Protocol.SnapshotMissile a, string what)
        {
            Assert.AreEqual(e.Id, a.Id, what + " Id");
            Assert.AreEqual(e.Owner, a.Owner, what + " Owner");
            Assert.AreEqual(e.X, a.X, 1e-5f, what + " X");
            Assert.AreEqual(e.Z, a.Z, 1e-5f, what + " Z");
            Assert.AreEqual(e.Yaw, a.Yaw, 1e-5f, what + " Yaw");
        }

        private static void AssertBananaEqual(Protocol.SnapshotBanana e, Protocol.SnapshotBanana a, string what)
        {
            Assert.AreEqual(e.Id, a.Id, what + " Id");
            Assert.AreEqual(e.Owner, a.Owner, what + " Owner");
            Assert.AreEqual(e.X, a.X, 1e-5f, what + " X");
            Assert.AreEqual(e.Z, a.Z, 1e-5f, what + " Z");
        }

        private static void AssertEvent(Protocol.TkEvent ev, byte type, byte a, byte b, byte c, ushort seq,
            uint tick, byte slot, byte pad)
        {
            Assert.AreEqual(type, ev.Type);
            Assert.AreEqual(a, ev.A);
            Assert.AreEqual(b, ev.B);
            Assert.AreEqual(c, ev.C);
            Assert.AreEqual(seq, ev.Seq);
            Assert.AreEqual(tick, ev.Tick);
            Assert.AreEqual(slot, ev.Slot);
            Assert.AreEqual(pad, ev.Pad);
        }

        // ---------- 测试用例 ----------

        [Test]
        public void ComputeTrackHashMatchesGoldenVectors()
        {
            Assert.AreEqual(0xcbf29ce484222325UL, ReplayFile.ComputeTrackHash(new byte[0]));
            Assert.AreEqual(0xcbf29ce484222325UL, ReplayFile.ComputeTrackHash(null));
            byte[] nine = Encoding.ASCII.GetBytes("123456789");
            Assert.AreEqual(0x06d5573923c6cdfcUL, ReplayFile.ComputeTrackHash(nine));
            Assert.AreEqual(ReplayFile.ComputeTrackHash(nine), ReplayFile.ComputeTrackHash((byte[])nine.Clone()));

            byte[] blob = Encoding.UTF8.GetBytes("tickkart-track-blob");
            ulong h = 14695981039346656037UL;
            unchecked
            {
                foreach (byte b in blob)
                {
                    h ^= b;
                    h *= 1099511628211UL;
                }
            }
            Assert.AreEqual(h, ReplayFile.ComputeTrackHash(blob));
        }

        [Test]
        public void ParseValidReplayRoundTripsHeaderRosterFramesAndEvents()
        {
            byte[] data = BuildValid();
            bool ok = ReplayFile.Parse(data, out ReplayFile file, out string error);
            Assert.IsTrue(ok, "parse failed: " + error);
            Assert.IsTrue(string.IsNullOrEmpty(error));
            Assert.AreSame(data, file.Raw);
            Assert.AreEqual(1, file.Version);
            Assert.AreEqual(30, file.TickHz);
            Assert.AreEqual(4, file.NKarts);
            Assert.AreEqual(2, file.TotalLaps);
            Assert.AreEqual(0, file.Reserved);
            Assert.AreEqual(100u, file.StartTick);
            Assert.AreEqual(0xdeadbeefcafebabeUL, file.TrackHash);
            Assert.AreEqual(0UL, file.Seed);
            Assert.AreEqual(240, file.TimeoutS);
            Assert.AreEqual("track01", file.TrackId);
            Assert.AreEqual("k1", file.RoomKey);
            Assert.AreEqual(88, file.HeaderSize);
            Assert.AreEqual(ComputeHeaderSize(), file.HeaderSize);

            Assert.AreEqual(4, file.Roster.Length);
            for (int i = 0; i < 4; ++i)
            {
                Assert.AreEqual((byte)i, file.Roster[i].Slot);
                Assert.AreEqual(Animals[i], file.Roster[i].Animal);
                Assert.AreEqual(Names[i], file.Roster[i].Name);
            }
            Assert.AreEqual("小四", file.Roster[3].Name);
            Assert.AreEqual(6, Encoding.UTF8.GetByteCount(file.Roster[3].Name));

            Assert.AreEqual(3, file.FrameCount);
            Assert.AreEqual(2, file.EventCount);
            Assert.AreEqual(102u, file.EndTick);
            Assert.AreEqual(data.Length, file.Size);
            CollectionAssert.AreEqual(new uint[] { 100, 101, 102 }, file.FrameTick);
            Assert.AreEqual(3f / 30f, file.DurationSec, 1e-5f);
            Assert.AreEqual(100, file.DurationMs);

            Assert.AreEqual(2, file.Events.Length);
            AssertEvent(file.Events[0], 1, 0, 1, 0, 1, 100, 0, 0);
            AssertEvent(file.Events[1], 3, 2, 1, 7, 2, 102, 3, 0);

            // 帧 0：2 导弹 + 1 香蕉，box_mask=0x0005
            Assert.IsTrue(file.TryGetFrame(0, out uint t0, out var k0, out ushort mask0, out var m0, out var b0));
            Assert.AreEqual(100u, t0);
            Assert.AreEqual((ushort)0x0005, mask0);
            Assert.AreEqual(4, k0.Length);
            for (int i = 0; i < 4; ++i) AssertKartEqual(MakeKart(i, 100), k0[i], "frame0 kart" + i);
            Assert.AreEqual(2, m0.Length);
            AssertMissileEqual(MakeMissile(0), m0[0], "frame0 missile0");
            AssertMissileEqual(MakeMissile(1), m0[1], "frame0 missile1");
            Assert.AreEqual(1, b0.Length);
            AssertBananaEqual(MakeBanana(0), b0[0], "frame0 banana0");

            // 帧 1：无实体
            Assert.IsTrue(file.TryGetFrame(1, out uint t1, out var k1, out ushort mask1, out var m1, out var b1));
            Assert.AreEqual(101u, t1);
            Assert.AreEqual((ushort)0, mask1);
            Assert.AreEqual(0, m1.Length);
            Assert.AreEqual(0, b1.Length);
            for (int i = 0; i < 4; ++i) AssertKartEqual(MakeKart(i, 101), k1[i], "frame1 kart" + i);

            // 帧 2：1 香蕉
            Assert.IsTrue(file.TryGetFrame(2, out uint t2, out var k2, out ushort mask2, out var m2, out var b2));
            Assert.AreEqual(102u, t2);
            Assert.AreEqual(0, m2.Length);
            Assert.AreEqual(1, b2.Length);
            AssertBananaEqual(MakeBanana(0), b2[0], "frame2 banana0");
            for (int i = 0; i < 4; ++i) AssertKartEqual(MakeKart(i, 102), k2[i], "frame2 kart" + i);

            // 越界：返回 false 且出参为默认值
            Assert.IsFalse(file.TryGetFrame(3, out uint tOut, out var kOut, out ushort maskOut, out var mOut, out var bOut));
            Assert.AreEqual(0u, tOut);
            Assert.IsNull(kOut);
            Assert.AreEqual((ushort)0, maskOut);
            Assert.IsNull(mOut);
            Assert.IsNull(bOut);
            Assert.IsFalse(file.TryGetFrame(-1, out tOut, out kOut, out maskOut, out mOut, out bOut));
            Assert.AreEqual(0u, tOut);
            Assert.IsNull(kOut);
            Assert.AreEqual((ushort)0, maskOut);
            Assert.IsNull(mOut);
            Assert.IsNull(bOut);
        }

        [Test]
        public void ParseRejectsShortAndHeaderErrors()
        {
            byte[] valid = BuildValid();
            AssertReject(null, "null data");
            AssertReject(new byte[0], "empty data");
            AssertReject(Slice(valid, 53), "truncated to 53 bytes");
            AssertReject(Mutate(valid, b => b[3] = (byte)'2'), "bad magic TKR2");
            AssertReject(Mutate(valid, b => PutU16(b, 4, 2)), "version 2");
            AssertReject(Mutate(valid, b => PutU16(b, 6, 20)), "header_size < 38");
            AssertReject(Mutate(valid, b => PutU16(b, 6, (ushort)valid.Length)), "header_size > len-16");
            AssertReject(Mutate(valid, b => b[8] = 15), "tick_hz 15");
            AssertReject(Mutate(valid, b => b[9] = 0), "n_karts 0");
            AssertReject(Mutate(valid, b => b[9] = 5), "n_karts 5");
            AssertReject(Mutate(valid, b => b[10] = 0), "total_laps 0");
            AssertReject(Mutate(valid, b => PutU16(b, 34, 0)), "track_id_len 0");
            AssertReject(Mutate(valid, b => PutU16(b, 34, 80)), "var header overflow");
        }

        [Test]
        public void ParseRejectsRosterErrors()
        {
            byte[] valid = BuildValid();
            const int slot0AnimalLenOff = 47; // 38 + 7(track01) + 2(k1)
            const int slot0NameLenOff = 52;   // 47 + 1 + 4(fika)
            const int slot3NameLenOff = 80;   // 72 + 1 + 7(pudding)
            Assert.AreEqual(slot0AnimalLenOff, ReplayFile.HeaderFixedSize + TrackIdLen + RoomKeyLen);
            AssertReject(Mutate(valid, b => b[slot0AnimalLenOff] = 0), "animal_len 0");
            AssertReject(Mutate(valid, b => b[slot0AnimalLenOff] = 33), "animal_len 33");
            AssertReject(Mutate(valid, b => PutU16(b, slot0NameLenOff, 65)), "name_len 65");
            AssertReject(Mutate(valid, b => PutU16(b, slot3NameLenOff, 7)), "roster name overflow");
            // 名册尾部多 1 字节（header_size 同步 +1，原位置补 0）
            byte[] extra = InsertByte(valid, 88, 0);
            PutU16(extra, 6, 89);
            AssertReject(extra, "roster end != header_size");
        }

        [Test]
        public void ParseRejectsFooterAndRegionErrors()
        {
            byte[] valid = BuildValid();
            int footerOff = valid.Length - ReplayFile.FooterSize;
            AssertReject(Mutate(valid, b => b[footerOff + 15] = (byte)'X'), "bad footer magic");
            AssertReject(Mutate(valid, b => PutU32(b, footerOff, 0)), "frame_count 0");
            AssertReject(Mutate(valid, b => PutU32(b, footerOff + 8, 99)), "end_tick < start_tick");
            AssertReject(Mutate(valid, b => PutU32(b, footerOff + 8, 103)), "end_tick mismatch");
            AssertReject(Mutate(valid, b => PutU32(b, footerOff + 4, 1000)), "event_count too large");

            // 帧区截断 1 字节（删掉帧区最后一个字节）
            int frameRegionEnd = valid.Length - ReplayFile.FooterSize - 2 * ReplayFile.EventWireSize;
            AssertReject(RemoveByte(valid, frameRegionEnd - 1), "frame region truncated 1 byte");

            // 事件区缺 1 字节并构造 event_count=1 的 footer
            byte[] evShort = RemoveByte(valid, valid.Length - ReplayFile.FooterSize - 1);
            PutU32(evShort, evShort.Length - ReplayFile.FooterSize + 4, 1);
            AssertReject(evShort, "event region short 1 byte");

            // 只有 1 条事件的合法文件，把 event_count 改成 2
            byte[] oneEvent = new byte[valid.Length - ReplayFile.EventWireSize];
            Array.Copy(valid, 0, oneEvent, 0, valid.Length - ReplayFile.FooterSize - ReplayFile.EventWireSize);
            Array.Copy(valid, valid.Length - ReplayFile.FooterSize, oneEvent,
                oneEvent.Length - ReplayFile.FooterSize, ReplayFile.FooterSize);
            PutU32(oneEvent, oneEvent.Length - ReplayFile.FooterSize + 4, 1);
            Assert.IsTrue(ReplayFile.Parse(oneEvent, out _, out string oneErr), "one-event replay should parse: " + oneErr);
            AssertReject(Mutate(oneEvent, b => PutU32(b, b.Length - ReplayFile.FooterSize + 4, 2)),
                "event_count 2 with 1 event");
        }

        [Test]
        public void ParseRejectsFramePayloadErrors()
        {
            byte[] valid = BuildValid();
            int frame0Pos = GetU16(valid, 6); // header_size == 第一帧 u16 plen 偏移
            int plen0 = GetU16(valid, frame0Pos);
            int payload0 = frame0Pos + 2;
            int frame1Pos = frame0Pos + 2 + plen0;
            int payload1 = frame1Pos + 2;
            int frame2Pos = frame1Pos + 2 + GetU16(valid, frame1Pos);
            int payload2 = frame2Pos + 2;

            AssertReject(Mutate(valid, b => PutU16(b, frame0Pos, (ushort)(plen0 + 1))), "plen + 1");
            AssertReject(Mutate(valid, b => PutU16(b, frame0Pos, (ushort)(plen0 - 1))), "plen - 1");
            AssertReject(Mutate(valid, b => b[payload0 + 4] = 3), "payload n != n_karts");
            // 帧 0 payload：rel=5+31*4=129 → box_mask 129..130，n_missiles 131，n_bananas 160
            AssertReject(Mutate(valid, b => b[payload0 + 131] = 9), "n_missiles > 8");
            AssertReject(Mutate(valid, b => b[payload0 + 160] = 9), "n_bananas > 8");
            AssertReject(Mutate(valid, b => PutU32(b, payload0, 99)), "frame 0 tick != start_tick");
            AssertReject(Mutate(valid, b => PutU32(b, payload1, 105)), "frame 1 tick 105 non-contiguous");
            AssertReject(Mutate(valid, b => PutU32(b, payload2, 103)), "frame 2 tick != end_tick");
        }

        [Test]
        public void ReadMetaReadsValidFileAndRejectsBadInputs()
        {
            byte[] valid = BuildValid();
            string path = Path.Combine(Path.GetTempPath(), "tickkart_replay_test_" + Guid.NewGuid().ToString("N") + ".tkr");
            string garbagePath = Path.Combine(Path.GetTempPath(), "tickkart_replay_test_" + Guid.NewGuid().ToString("N") + ".tkr");
            try
            {
                File.WriteAllBytes(path, valid);
                Assert.IsTrue(ReplayFile.ReadMeta(path, out ReplayMeta meta, out string error), "ReadMeta valid: " + error);
                Assert.IsTrue(string.IsNullOrEmpty(error));
                Assert.IsNotNull(meta);
                Assert.AreEqual(1, meta.Version);
                Assert.AreEqual(88, meta.HeaderSize);
                Assert.AreEqual(30, meta.TickHz);
                Assert.AreEqual(4, meta.NKarts);
                Assert.AreEqual(2, meta.TotalLaps);
                Assert.AreEqual(0, meta.Reserved);
                Assert.AreEqual(100u, meta.StartTick);
                Assert.AreEqual(0xdeadbeefcafebabeUL, meta.TrackHash);
                Assert.AreEqual(0UL, meta.Seed);
                Assert.AreEqual(240, meta.TimeoutS);
                Assert.AreEqual("track01", meta.TrackId);
                Assert.AreEqual("k1", meta.RoomKey);
                Assert.AreEqual(4, meta.Roster.Length);
                Assert.AreEqual("pudding", meta.Roster[3].Animal);
                Assert.AreEqual("小四", meta.Roster[3].Name);
                Assert.AreEqual(3, meta.FrameCount);
                Assert.AreEqual(2, meta.EventCount);
                Assert.AreEqual(102u, meta.EndTick);
                Assert.AreEqual(valid.Length, meta.Size);
                Assert.AreEqual(100, meta.DurationMs);

                Assert.IsFalse(ReplayFile.ReadMeta(path + ".missing", out ReplayMeta missing, out string missErr));
                Assert.IsNull(missing);
                Assert.IsFalse(string.IsNullOrEmpty(missErr));

                File.WriteAllBytes(garbagePath, Encoding.ASCII.GetBytes("garbage"));
                Assert.IsFalse(ReplayFile.ReadMeta(garbagePath, out ReplayMeta bad, out string badErr));
                Assert.IsNull(bad);
                Assert.IsFalse(string.IsNullOrEmpty(badErr));

                Assert.IsFalse(ReplayFile.ReadMeta(null, out ReplayMeta mNull, out string errNull));
                Assert.IsNull(mNull);
                Assert.IsFalse(string.IsNullOrEmpty(errNull));
                Assert.IsFalse(ReplayFile.ReadMeta("", out ReplayMeta mEmpty, out string errEmpty));
                Assert.IsNull(mEmpty);
                Assert.IsFalse(string.IsNullOrEmpty(errEmpty));

                // Roster 为独立副本
                Assert.IsTrue(ReplayFile.ReadMeta(path, out ReplayMeta meta2, out _));
                Assert.AreNotSame(meta.Roster[0], meta2.Roster[0]);
            }
            finally
            {
                if (File.Exists(path)) File.Delete(path);
                if (File.Exists(garbagePath)) File.Delete(garbagePath);
            }
        }
    }
}
