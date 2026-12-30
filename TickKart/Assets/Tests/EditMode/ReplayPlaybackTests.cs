using System;
using System.Collections.Generic;
using NUnit.Framework;
using TickKart.Interp;
using TickKart.Net;
using TickKart.Replay;

namespace TickKart.Tests
{
    /// <summary>回放播放时间轴（ReplayPlayback：时长/虚拟时间、倍速/暂停、Seek 重建插值、事件游标）EditMode 测试。</summary>
    public class ReplayPlaybackTests
    {
        // ---------- 合成 1 车回放文件（独立于 ReplayFile/ReplayPlayback 实现） ----------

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

        private static void AppendAscii(List<byte> buf, string s)
        {
            foreach (char c in s) buf.Add((byte)c);
        }

        // 1 车（Id=0）：X = 帧下标 i（= tick - startTick，线性运动便于验证插值）；离散字段 Item=(i%3)+1、LapsDone=i%2 随帧变化
        private static byte[] BuildReplay(int frameCount, uint startTick, int[] eventTicks)
        {
            const string trackId = "track01";
            const string roomKey = "k1";
            const string animal = "fika";
            const string name = "A";
            int headerSize = ReplayFile.HeaderFixedSize + trackId.Length + roomKey.Length
                + 1 + animal.Length + 2 + name.Length;
            var buf = new List<byte>();
            AppendAscii(buf, "TKR1");
            AppendU16(buf, 1); // version
            AppendU16(buf, (ushort)headerSize);
            buf.Add(30); // tick_hz
            buf.Add(1); // n_karts
            buf.Add(2); // total_laps
            buf.Add(0); // reserved
            AppendU32(buf, startTick);
            AppendU64(buf, 0x1122334455667788UL); // track_hash
            AppendU64(buf, 0); // seed
            AppendU16(buf, 240); // timeout_s
            AppendU16(buf, (ushort)trackId.Length);
            AppendU16(buf, (ushort)roomKey.Length);
            AppendAscii(buf, trackId);
            AppendAscii(buf, roomKey);
            buf.Add((byte)animal.Length);
            AppendAscii(buf, animal);
            AppendU16(buf, (ushort)name.Length);
            AppendAscii(buf, name);
            Assert.AreEqual(headerSize, buf.Count, "builder header size");

            for (int i = 0; i < frameCount; ++i)
            {
                uint tick = startTick + (uint)i;
                var karts = new[]
                {
                    new Protocol.KartState
                    {
                        Id = 0,
                        X = i,
                        Y = 0.5f,
                        Z = -1f,
                        Yaw = 0f,
                        Speed = 10f,
                        LastInputTick = tick,
                        LapsDone = (byte)(i % 2),
                        Rank = 1,
                        DriftState = 0,
                        Flags = 0,
                        DriftCharge = 0,
                        Item = (byte)(i % 3 + 1),
                    },
                };
                byte[] payload = Protocol.EncodeSnapshot(tick, karts, 0,
                    new Protocol.SnapshotMissile[0], new Protocol.SnapshotBanana[0]);
                AppendU16(buf, (ushort)payload.Length);
                foreach (byte b in payload) buf.Add(b);
            }

            int evCount = eventTicks == null ? 0 : eventTicks.Length;
            for (int j = 0; j < evCount; ++j)
            {
                var ev = new Protocol.TkEvent
                {
                    Type = 1,
                    A = (byte)(j + 1), // 以 A 区分事件序号
                    B = 0,
                    C = 0,
                    Seq = (ushort)(j + 1),
                    Tick = (uint)eventTicks[j],
                    Slot = 0,
                    Pad = 0,
                };
                foreach (byte b in Protocol.EncodeEvent(ev)) buf.Add(b);
            }

            AppendU32(buf, (uint)frameCount);
            AppendU32(buf, (uint)evCount);
            AppendU32(buf, startTick + (uint)frameCount - 1);
            AppendAscii(buf, "TKRE");
            return buf.ToArray();
        }

        private static ReplayFile ParseReplay(int frameCount, uint startTick, int[] eventTicks)
        {
            byte[] data = BuildReplay(frameCount, startTick, eventTicks);
            bool ok = ReplayFile.Parse(data, out ReplayFile file, out string error);
            Assert.IsTrue(ok, "parse failed: " + error);
            return file;
        }

        // ---------- 时长 / 虚拟时间 ----------

        [Test]
        public void DurationAndVirtualTimeFollowFormula()
        {
            ReplayFile file = ParseReplay(31, 100, null); // tick 100..130 → 30 帧间隔 = 1.0s
            var pb = new ReplayPlayback(file);
            Assert.AreEqual(1.0f, pb.Duration, 1e-5f);
            Assert.AreEqual(100.0 / 30.0, pb.VirtualServerTime, 1e-9);
            Assert.AreEqual(0f, pb.Time);
            Assert.IsTrue(pb.Playing);
            Assert.AreEqual(1, pb.Speed);
            Assert.AreEqual(0, pb.UpdateEvents(null)); // outEvents==null 返回 0 且不抛

            // 构造时已推入帧 0..2：Time=0 采样定格首帧
            var karts = new SnapshotBuffer.SampledKart[SnapshotBuffer.MaxKarts];
            Assert.AreEqual(1, pb.Sample(karts));
            Assert.AreEqual(0f, karts[0].X, 1e-4f);

            pb.Advance(1f);
            Assert.AreEqual(1.0f, pb.Time, 1e-5f);
            Assert.AreEqual(130.0 / 30.0, pb.VirtualServerTime, 1e-9);

            ReplayFile oneFrame = ParseReplay(1, 100, null);
            var pbOne = new ReplayPlayback(oneFrame);
            Assert.AreEqual(0f, pbOne.Duration);

            Assert.Throws<ArgumentNullException>(() => new ReplayPlayback(null));
        }

        // ---------- Advance / 倍速 / 末尾停住 ----------

        [Test]
        public void AdvanceHonorsSpeedAndStopsAtEnd()
        {
            ReplayFile file = ParseReplay(31, 100, null);
            var pb = new ReplayPlayback(file);
            Assert.IsTrue(pb.Playing);
            Assert.AreEqual(1, pb.Speed);

            pb.Advance(0.1f);
            Assert.AreEqual(0.1f, pb.Time, 1e-5f);

            pb.CycleSpeed();
            Assert.AreEqual(2, pb.Speed);
            pb.CycleSpeed();
            Assert.AreEqual(4, pb.Speed);
            pb.CycleSpeed();
            Assert.AreEqual(1, pb.Speed);

            pb.CycleSpeed(); // speed=2：Advance(0.05) 推进 ≈0.1
            float t0 = pb.Time;
            pb.Advance(0.05f);
            Assert.AreEqual(t0 + 0.1f, pb.Time, 1e-4f);

            pb.CycleSpeed(); // speed=4：Advance(0.05) 推进 ≈0.2
            t0 = pb.Time;
            pb.Advance(0.05f);
            Assert.AreEqual(t0 + 0.2f, pb.Time, 1e-4f);

            pb.Advance(10f);
            Assert.AreEqual(pb.Duration, pb.Time, 1e-6f);
            Assert.IsFalse(pb.Playing);
            float end = pb.Time;
            pb.Advance(0.5f); // 停住后不再前进
            Assert.AreEqual(end, pb.Time, 1e-6f);
        }

        [Test]
        public void TogglePlayPausesAndRestartsAtEnd()
        {
            ReplayFile file = ParseReplay(31, 100, null);
            var pb = new ReplayPlayback(file);
            Assert.IsTrue(pb.Playing);
            pb.TogglePlay();
            Assert.IsFalse(pb.Playing);
            pb.Advance(0.1f);
            Assert.AreEqual(0f, pb.Time, 1e-6f);
            pb.TogglePlay();
            Assert.IsTrue(pb.Playing);
            pb.TogglePlay();
            Assert.IsFalse(pb.Playing); // 中途 true/false 切换

            var pbEnd = new ReplayPlayback(file);
            pbEnd.Advance(10f);
            Assert.AreEqual(pbEnd.Duration, pbEnd.Time, 1e-6f);
            Assert.IsFalse(pbEnd.Playing);
            pbEnd.TogglePlay(); // 末尾再按播放 → 从头开始
            Assert.AreEqual(0f, pbEnd.Time, 1e-6f);
            Assert.IsTrue(pbEnd.Playing);
        }

        // ---------- Seek ----------

        [Test]
        public void SeekClampsRebuildsAndKeepsPlayState()
        {
            ReplayFile file = ParseReplay(31, 100, null);
            var pb = new ReplayPlayback(file);
            pb.CycleSpeed(); // speed=2
            pb.Seek(-5f);
            Assert.AreEqual(0f, pb.Time);
            Assert.AreEqual(2, pb.Speed);
            Assert.IsTrue(pb.Playing);
            pb.Seek(999f);
            Assert.AreEqual(pb.Duration, pb.Time, 1e-6f);
            pb.Seek(float.NaN);
            Assert.AreEqual(0f, pb.Time);
            pb.TogglePlay(); // Playing=false
            pb.Seek(0.5f);
            Assert.IsFalse(pb.Playing);
            Assert.AreEqual(2, pb.Speed);

            var karts = new SnapshotBuffer.SampledKart[SnapshotBuffer.MaxKarts];
            Assert.AreEqual(1, pb.Sample(karts));
            Assert.AreEqual(15f, karts[0].X, 1e-2f); // 虚拟 tick = 100 + 0.5*30 = 115 → X=15
            Assert.IsTrue(pb.TryGetBaseFrame(out uint baseTick, out var baseKarts, out _, out _, out _));
            Assert.AreEqual(115u, baseTick);
            Assert.AreEqual(15f, baseKarts[0].X, 1e-4f);

            // 多次 Seek 往复后采样仍正确（缓冲重建；无重复 tick 拒绝影响）
            pb.Seek(0.8f);
            pb.Sample(karts);
            Assert.AreEqual(24f, karts[0].X, 1e-2f);
            pb.Seek(0.2f);
            pb.Sample(karts);
            Assert.AreEqual(6f, karts[0].X, 1e-2f);
            pb.Seek(0.5f);
            pb.Sample(karts);
            Assert.AreEqual(15f, karts[0].X, 1e-2f);
            pb.Seek(0.8f);
            pb.Sample(karts);
            Assert.AreEqual(24f, karts[0].X, 1e-2f);
            pb.Seek(0.2f);
            pb.Sample(karts);
            Assert.AreEqual(6f, karts[0].X, 1e-2f);
        }

        [Test]
        public void DiscreteFieldsUseEarlierFrameAtMidpoint()
        {
            ReplayFile file = ParseReplay(31, 100, null);
            var pb = new ReplayPlayback(file);
            pb.Seek(0.5f / 30f); // 虚拟 tick = 100.5（帧 100 与 101 中点）
            Assert.AreEqual(0, pb.BaseFrameIndex);
            var karts = new SnapshotBuffer.SampledKart[SnapshotBuffer.MaxKarts];
            Assert.AreEqual(1, pb.Sample(karts));
            Assert.AreEqual(0.5f, karts[0].X, 1e-2f);
            Assert.AreEqual((byte)1, karts[0].Item); // 较早帧（帧 0）Item=(0%3)+1=1；较晚帧=2
            Assert.AreEqual((byte)0, karts[0].LapsDone); // 较早帧 LapsDone=0；较晚帧=1
        }

        // ---------- BaseFrameIndex / TryGetBaseFrame ----------

        [Test]
        public void BaseFrameIndexAndTryGetBaseFrameFollowFloorRule()
        {
            ReplayFile file = ParseReplay(31, 100, null);
            var pb = new ReplayPlayback(file);
            Assert.AreEqual(0, pb.BaseFrameIndex);
            Assert.IsTrue(pb.TryGetBaseFrame(out uint t0, out var k0, out _, out _, out _));
            Assert.AreEqual(100u, t0);
            Assert.AreEqual(0f, k0[0].X, 1e-4f);

            pb.Seek(0.5f); // floor(15) = 15
            Assert.AreEqual(15, pb.BaseFrameIndex);
            Assert.IsTrue(pb.TryGetBaseFrame(out uint t15, out var k15, out ushort mask15, out var m15, out var b15));
            Assert.AreEqual(115u, t15);
            Assert.AreEqual(15f, k15[0].X, 1e-4f);
            Assert.AreEqual((ushort)0, mask15);
            Assert.AreEqual(0, m15.Length);
            Assert.AreEqual(0, b15.Length);

            pb.Seek(0.4f); // floor(12) = 12
            Assert.AreEqual(12, pb.BaseFrameIndex);
            Assert.IsTrue(pb.TryGetBaseFrame(out uint t12, out var k12, out _, out _, out _));
            Assert.AreEqual(112u, t12);
            Assert.AreEqual(12f, k12[0].X, 1e-4f);

            pb.Seek(pb.Duration); // 末尾 → 末帧
            Assert.AreEqual(30, pb.BaseFrameIndex);
            Assert.IsTrue(pb.TryGetBaseFrame(out uint tEnd, out var kEnd, out _, out _, out _));
            Assert.AreEqual(130u, tEnd);
            Assert.AreEqual(30f, kEnd[0].X, 1e-4f);
        }

        // ---------- 事件游标 ----------

        [Test]
        public void EventCursorConsumesEventsOnceWhenCrossed()
        {
            ReplayFile file = ParseReplay(10, 100, new[] { 100, 102, 102, 105 });
            var pb = new ReplayPlayback(file);
            var evs = new List<Protocol.TkEvent>();

            // 首次播放从头开始：tick == StartTick 的事件被消费 1 条，且不重复
            Assert.AreEqual(1, pb.UpdateEvents(evs));
            Assert.AreEqual(1, evs.Count);
            Assert.AreEqual(100u, evs[0].Tick);
            Assert.AreEqual((byte)1, evs[0].A);
            Assert.AreEqual(0, pb.UpdateEvents(evs));

            evs.Clear();
            pb.Advance(2f / 30f); // 虚拟 tick 102
            Assert.GreaterOrEqual(pb.VirtualServerTime, 102.0 / 30.0);
            Assert.AreEqual(2, pb.UpdateEvents(evs)); // 同 tick 两条按数组顺序一次消费
            Assert.AreEqual(102u, evs[0].Tick);
            Assert.AreEqual((byte)2, evs[0].A);
            Assert.AreEqual(102u, evs[1].Tick);
            Assert.AreEqual((byte)3, evs[1].A);

            evs.Clear();
            pb.Advance(1f / 30f); // 虚拟 tick 103
            Assert.AreEqual(0, pb.UpdateEvents(evs));
            pb.Advance(1f / 30f); // 104
            Assert.AreEqual(0, pb.UpdateEvents(evs));
            pb.Advance(1f / 30f); // 105
            Assert.GreaterOrEqual(pb.VirtualServerTime, 105.0 / 30.0);
            Assert.AreEqual(1, pb.UpdateEvents(evs));
            Assert.AreEqual(105u, evs[0].Tick);
            Assert.AreEqual((byte)4, evs[0].A);
            Assert.AreEqual(0, pb.UpdateEvents(evs));
        }

        [Test]
        public void EventCursorSeekRelocatesWithoutReplayingHistory()
        {
            ReplayFile file = ParseReplay(10, 100, new[] { 100, 102, 102, 105 });
            var pb = new ReplayPlayback(file);
            var evs = new List<Protocol.TkEvent>();

            pb.Seek(0.05f); // 虚拟 tick 101.5：tick 100 历史不补发，tick 102 属未来保留
            Assert.AreEqual(0, pb.UpdateEvents(evs));
            pb.Advance(0.05f); // Time=0.1 → 虚拟 tick 103，越过 102
            Assert.AreEqual(2, pb.UpdateEvents(evs));
            Assert.AreEqual(102u, evs[0].Tick);
            Assert.AreEqual((byte)2, evs[0].A);
            Assert.AreEqual(102u, evs[1].Tick);
            Assert.AreEqual((byte)3, evs[1].A);

            evs.Clear();
            pb.Seek(0.05f);
            Assert.AreEqual(0, pb.UpdateEvents(evs));
            pb.Seek(0.9f); // 超 Duration=9/30 钳到 0.3s → 虚拟 tick 109，所有事件都在过去
            Assert.AreEqual(0.3f, pb.Time, 1e-5f);
            Assert.AreEqual(0, pb.UpdateEvents(evs));

            pb.Seek(0f); // tick 100 事件不补发
            Assert.AreEqual(0, pb.UpdateEvents(evs));
            pb.Advance(0.1f); // 虚拟 tick 103 → 消费 102 两条（tick 100 永不补发）
            Assert.AreEqual(2, pb.UpdateEvents(evs));
            Assert.AreEqual(102u, evs[0].Tick);
            Assert.AreEqual((byte)2, evs[0].A);
            Assert.AreEqual(102u, evs[1].Tick);
            Assert.AreEqual((byte)3, evs[1].A);

            // 暂停时 Advance 不动、UpdateEvents 不新增
            pb.TogglePlay();
            Assert.IsFalse(pb.Playing);
            float frozen = pb.Time;
            evs.Clear();
            pb.Advance(5f / 30f);
            Assert.AreEqual(frozen, pb.Time, 1e-6f);
            Assert.AreEqual(0, pb.UpdateEvents(evs));
        }

        // ---------- 外推钳制 ----------

        [Test]
        public void ExtrapolationClampsAndEndsAtLastFrame()
        {
            ReplayFile file = ParseReplay(31, 100, null);
            var pb = new ReplayPlayback(file);
            Assert.AreEqual(SnapshotBuffer.MaxExtrapolateSec, pb.MaxExtrapolate);
            var karts = new SnapshotBuffer.SampledKart[SnapshotBuffer.MaxKarts];
            pb.Advance(10f);
            Assert.AreEqual(pb.Duration, pb.Time, 1e-6f);
            Assert.IsTrue(pb.Time <= pb.Duration);
            Assert.AreEqual(1, pb.Sample(karts));
            Assert.AreEqual(30f, karts[0].X, 1e-3f); // 末帧 X=30，稳定定格
            pb.Advance(5f);
            Assert.AreEqual(1, pb.Sample(karts));
            Assert.AreEqual(30f, karts[0].X, 1e-3f);
        }
    }
}
