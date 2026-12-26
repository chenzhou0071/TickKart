using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using TickKart.Net;
using TickKart.Sim;
using UnityEngine;

namespace TickKart.Tests
{
    /// <summary>
    /// 协议 v3 与原生模拟插件黄金测试（EditMode）。
    /// 黄金样本直接读仓库 shared/vectors/golden.json（与 C++ gtest 共用同一份）。
    /// </summary>
    public class ProtocolGoldenTests
    {
        // Application.dataPath = <repo>/TickKart/Assets → 上两级是仓库根
        private static string GoldenPath =>
            Path.GetFullPath(Path.Combine(Application.dataPath, "../../shared/vectors/golden.json"));

        private static int Nibble(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }

        private static byte[] Hex(string s)
        {
            var list = new List<byte>();
            int hi = -1;
            foreach (char c in s)
            {
                if (char.IsWhiteSpace(c)) continue;
                int v = Nibble(c);
                Assert.GreaterOrEqual(v, 0, "bad hex char: " + c);
                if (hi < 0) hi = v;
                else { list.Add((byte)((hi << 4) | v)); hi = -1; }
            }
            Assert.AreEqual(-1, hi, "odd hex digits");
            return list.ToArray();
        }

        private static byte[] GoldenHex(string section)
        {
            Assert.IsTrue(File.Exists(GoldenPath), "golden.json missing: " + GoldenPath);
            string json = File.ReadAllText(GoldenPath);
            int sec = json.IndexOf("\"" + section + "\"", StringComparison.Ordinal);
            Assert.GreaterOrEqual(sec, 0, "section " + section);
            int hexKey = json.IndexOf("\"hex\"", sec, StringComparison.Ordinal);
            Assert.GreaterOrEqual(hexKey, 0, "hex key in " + section);
            int q1 = json.IndexOf('"', hexKey + 5);
            int q2 = json.IndexOf('"', q1 + 1);
            Assert.IsTrue(q1 >= 0 && q2 > q1, "hex value in " + section);
            return Hex(json.Substring(q1 + 1, q2 - q1 - 1));
        }

        // ---------- 协议 v3 黄金对拍 ----------

        [Test]
        public void HeaderMatchesGolden()
        {
            Assert.AreEqual(4, Protocol.Version);
            Assert.AreEqual(31, Protocol.KartWireSize);
            var bytes = Protocol.EncodeHeader(Protocol.ChUnreliable, 1, 0, 0xDEADBEEF);
            CollectionAssert.AreEqual(GoldenHex("header"), bytes);
            Assert.AreEqual(Protocol.HeaderSize, bytes.Length);

            Assert.IsTrue(Protocol.DecodeHeader(bytes, out var h));
            Assert.AreEqual(Protocol.ChUnreliable, h.Channel);
            Assert.AreEqual(1u, h.Seq);
            Assert.AreEqual(0u, h.Ack);
            Assert.AreEqual(0xDEADBEEFu, h.TokenHash);

            var bad = (byte[])bytes.Clone();
            bad[0] ^= 0xFF; // 破坏 magic，应拒绝
            Assert.IsFalse(Protocol.DecodeHeader(bad, out _));
            Assert.IsFalse(Protocol.DecodeHeader(new byte[15], out _)); // 长度不足
        }

        [Test]
        public void InputMatchesGolden()
        {
            uint[] ticks = { 10 };
            sbyte[] steer = { -127 };
            byte[] throttle = { 255 }, brake = { 0 }, buttons = { 1 };
            var bytes = Protocol.EncodeInput(ticks, steer, throttle, brake, buttons);
            CollectionAssert.AreEqual(GoldenHex("input"), bytes);

            Assert.IsTrue(Protocol.DecodeInput(bytes, 0, bytes.Length,
                out var dticks, out var dsteer, out var dthr, out var dbrk, out var dbtn));
            Assert.AreEqual(1, dticks.Length);
            Assert.AreEqual(10u, dticks[0]);
            Assert.AreEqual(-127, dsteer[0]);
            Assert.AreEqual(255, dthr[0]);
            Assert.AreEqual(0, dbrk[0]);
            Assert.AreEqual(1, dbtn[0]);
        }

        [Test]
        public void SnapshotMatchesGolden()
        {
            Assert.AreEqual(14, Protocol.MissileWireSize);
            Assert.AreEqual(10, Protocol.BananaWireSize);
            Assert.AreEqual(12, Protocol.EventWireSize);
            Assert.AreEqual(16, Protocol.MaxBoxes);
            Assert.AreEqual(8, Protocol.MaxMissiles);
            Assert.AreEqual(8, Protocol.MaxBananas);
            Assert.AreEqual(1, Protocol.EvtItemGet);
            Assert.AreEqual(2, Protocol.EvtItemUse);
            Assert.AreEqual(3, Protocol.EvtHit);

            var karts = new[]
            {
                new Protocol.KartState
                {
                    Id = 1, X = 1.5f, Y = 0f, Z = -2f, Yaw = 0.5f, Speed = 3f, LastInputTick = 6,
                    LapsDone = 1, Rank = 2, DriftState = 1, Flags = 1, DriftCharge = 128, Item = 2,
                }
            };
            var missiles = new[]
            {
                new Protocol.SnapshotMissile { Id = 7, Owner = 0, X = 4f, Z = 5f, Yaw = 1.25f }
            };
            var bananas = new[]
            {
                new Protocol.SnapshotBanana { Id = 8, Owner = 1, X = -3f, Z = 2.5f }
            };
            var bytes = Protocol.EncodeSnapshot(7, karts, 5, missiles, bananas);
            Assert.AreEqual(5 + 31 + 2 + 1 + 14 + 1 + 10, bytes.Length);
            CollectionAssert.AreEqual(GoldenHex("snapshot"), bytes);

            Assert.IsTrue(Protocol.DecodeSnapshot(bytes, out uint tick, out var outKarts, out ushort boxMask,
                out var outMissiles, out var outBananas));
            Assert.AreEqual(7u, tick);
            Assert.AreEqual(1, outKarts.Length);
            Assert.AreEqual(1, outKarts[0].Id);
            Assert.AreEqual(1.5f, outKarts[0].X);
            Assert.AreEqual(0f, outKarts[0].Y);
            Assert.AreEqual(-2f, outKarts[0].Z);
            Assert.AreEqual(0.5f, outKarts[0].Yaw);
            Assert.AreEqual(3f, outKarts[0].Speed);
            Assert.AreEqual(6u, outKarts[0].LastInputTick);
            Assert.AreEqual(1, outKarts[0].LapsDone);
            Assert.AreEqual(2, outKarts[0].Rank);
            Assert.AreEqual(1, outKarts[0].DriftState);
            Assert.AreEqual(1, outKarts[0].Flags);
            Assert.AreEqual(128, outKarts[0].DriftCharge);
            Assert.AreEqual(2, outKarts[0].Item);
            Assert.AreEqual(5, boxMask);
            Assert.AreEqual(1, outMissiles.Length);
            Assert.AreEqual(7, outMissiles[0].Id);
            Assert.AreEqual(0, outMissiles[0].Owner);
            Assert.AreEqual(4f, outMissiles[0].X);
            Assert.AreEqual(5f, outMissiles[0].Z);
            Assert.AreEqual(1.25f, outMissiles[0].Yaw);
            Assert.AreEqual(1, outBananas.Length);
            Assert.AreEqual(8, outBananas[0].Id);
            Assert.AreEqual(1, outBananas[0].Owner);
            Assert.AreEqual(-3f, outBananas[0].X);
            Assert.AreEqual(2.5f, outBananas[0].Z);

            // 非数组起点定位解码
            var padded = new byte[bytes.Length + 3];
            Buffer.BlockCopy(bytes, 0, padded, 3, bytes.Length);
            Assert.IsTrue(Protocol.DecodeSnapshot(padded, 3, bytes.Length, out tick, out outKarts,
                out boxMask, out outMissiles, out outBananas));
            Assert.AreEqual(7u, tick);
            Assert.AreEqual(1, outMissiles.Length);

            Assert.IsFalse(Protocol.DecodeSnapshot(bytes, 0, bytes.Length - 1, out _, out _, out _, out _, out _));
            Assert.IsFalse(Protocol.DecodeSnapshot(new byte[4], out _, out _, out _, out _, out _));
        }

        [Test]
        public void EventMatchesGolden()
        {
            var golden = GoldenHex("event");
            Assert.AreEqual(Protocol.EventWireSize, golden.Length);
            Assert.IsTrue(Protocol.DecodeEvent(golden, out var ev));
            Assert.AreEqual(Protocol.EvtItemUse, ev.Type);
            Assert.AreEqual(2, ev.A);
            Assert.AreEqual(7, ev.B);
            Assert.AreEqual(0, ev.C);
            Assert.AreEqual(9, ev.Seq);
            Assert.AreEqual(42u, ev.Tick);
            Assert.AreEqual(1, ev.Slot);
            Assert.AreEqual(0, ev.Pad);

            var bytes = Protocol.EncodeEvent(ev);
            CollectionAssert.AreEqual(golden, bytes);

            // 长度不足 / 空数组 / 越界偏移拒绝
            Assert.IsFalse(Protocol.DecodeEvent(new byte[11], out _));
            Assert.IsFalse(Protocol.DecodeEvent(null, out _));
            Assert.IsFalse(Protocol.DecodeEvent(golden, 1, 11, out _));
            Assert.IsFalse(Protocol.DecodeEvent(golden, 1, golden.Length, out _));

            // 多字节字段小端往返
            var ev2 = new Protocol.TkEvent
            {
                Type = Protocol.EvtHit, A = 2, B = 1, C = 9, Seq = 0x1234, Tick = 0x11223344u, Slot = 3, Pad = 0,
            };
            var b2 = Protocol.EncodeEvent(ev2);
            Assert.AreEqual(0x34, b2[4]);
            Assert.AreEqual(0x12, b2[5]);
            Assert.AreEqual(0x44, b2[6]);
            Assert.AreEqual(0x11, b2[9]);
            Assert.IsTrue(Protocol.DecodeEvent(b2, out var outEv));
            Assert.AreEqual(ev2.Type, outEv.Type);
            Assert.AreEqual(ev2.Seq, outEv.Seq);
            Assert.AreEqual(ev2.Tick, outEv.Tick);
            Assert.AreEqual(ev2.Slot, outEv.Slot);
        }

        // ---------- 原生插件 simcore.dll（S3 72B state / 24B track header / 108B tuning） ----------

        private const int StateSize = 72;
        private const int InputSize = 13;
        private const int TuningSize = 108;
        private const int TrackHeaderSize = 24;
        private const int TrackPointSize = 12;

        private static void WriteF32(byte[] b, int off, float v)
        {
            Buffer.BlockCopy(BitConverter.GetBytes(v), 0, b, off, 4);
        }

        private static void WriteU32(byte[] b, int off, uint v)
        {
            Buffer.BlockCopy(BitConverter.GetBytes(v), 0, b, off, 4);
        }

        private static void WriteU16(byte[] b, int off, ushort v)
        {
            b[off] = (byte)(v & 0xFF);
            b[off + 1] = (byte)((v >> 8) & 0xFF);
        }

        private static float ReadF32(byte[] b, int off) => BitConverter.ToSingle(b, off);

        // 72B KartState：id@0, x@1,y@5,z@9,yaw@13,speed@17, last_input_tick@21,
        // s@25, drift_t@29,boost_t@33,wall_cd@37, laps_done@41,next_cp@42,rank@43,drift_state@44,flags@45,
        // seg@46(0xFFFF=无缓存), drift_charge@48(2B u16 已存集气槽进度 0..65535), slip@50(4B f32), drift_dir@54(1B i8),
        // item@55, spin_t@56, spin_rate@60, slow_t@64, slow_factor@68
        private static byte[] MakeState(byte id, float x, float y, float z, float yaw, float speed,
            float s = 0f, ushort seg = 0xFFFF)
        {
            var b = new byte[StateSize];
            b[0] = id;
            WriteF32(b, 1, x);
            WriteF32(b, 5, y);
            WriteF32(b, 9, z);
            WriteF32(b, 13, yaw);
            WriteF32(b, 17, speed);
            WriteU32(b, 21, 0);
            WriteF32(b, 25, s);
            WriteF32(b, 29, 0f);
            WriteF32(b, 33, 0f);
            WriteF32(b, 37, 0f);
            b[41] = 0;
            b[42] = 1;
            b[43] = 1;
            b[44] = 0;
            b[45] = 0;
            WriteU16(b, 46, seg);
            WriteU16(b, 48, 0);
            WriteF32(b, 50, 0f);
            b[54] = 0;
            b[55] = 0;
            WriteF32(b, 56, 0f);
            WriteF32(b, 60, 0f);
            WriteF32(b, 64, 0f);
            WriteF32(b, 68, 1f);
            return b;
        }

        private static byte[] MakeInput(float steer, float throttle, float brake, byte buttons)
        {
            var b = new byte[InputSize];
            WriteF32(b, 0, steer);
            WriteF32(b, 4, throttle);
            WriteF32(b, 8, brake);
            b[12] = buttons;
            return b;
        }

        // 108B Tuning：字段顺序与 simcore/include/simcore/sim.h 完全一致
        private static byte[] MakeTuning()
        {
            float[] v =
            {
                30f, 12f, 20f, 1.5f, 6f, 6f, 12f, 2.3f, 0.4f, 1.2f, 5f, 0.2f,
                8f, 15f, 1.2f, 1.5f, 1.3f, 15f, 0.75f, 0.25f, 1.2f, 0.85f, 22f / 30f,
                0.70f, 6f, 18f, 0.4f,
            };
            var b = new byte[TuningSize];
            for (int i = 0; i < v.Length; ++i) WriteF32(b, i * 4, v[i]);
            return b;
        }

        // TKT1 小测试赛道：20m×20m 方形 (0,0)→(0,20)→(20,20)→(20,0)→(0,0)，
        // 周长 80m，N=160，步长 0.5m，road_width=10（半宽 5）。
        private static byte[] MakeTrack()
        {
            const int n = 160;
            var b = new byte[TrackHeaderSize + n * TrackPointSize];
            WriteU32(b, 0, 0x31544B54u); // magic 'TKT1'
            WriteU16(b, 4, 1);           // version
            WriteU16(b, 6, 0);           // reserved
            WriteU32(b, 8, (uint)n);
            WriteU32(b, 12, 8);          // checkpoint_count
            WriteF32(b, 16, 80f);        // length
            WriteF32(b, 20, 10f);        // road_width
            for (int k = 0; k < n; ++k)
            {
                float s = k * 0.5f;
                int e = (int)(s / 20f);
                float t = s - e * 20f;
                float x, z;
                switch (e)
                {
                    case 0: x = 0f; z = t; break;
                    case 1: x = t; z = 20f; break;
                    case 2: x = 20f; z = 20f - t; break;
                    default: x = 20f - t; z = 0f; break;
                }
                int off = TrackHeaderSize + k * TrackPointSize;
                WriteF32(b, off, x);
                WriteF32(b, off + 4, z);
                WriteF32(b, off + 8, s);
            }
            return b;
        }

        [Test]
        public void SimOneStepMatchesCppFormula()
        {
            var track = MakeTrack();
            var tuning = MakeTuning();
            // 边 0 中心线 (0,5)，yaw=0 朝 +z：speed=(12-1.5)/30=0.35，前进 0.35/30
            var state = MakeState(1, 0f, 0f, 5f, 0f, 0f, 5f / 80f);
            var input = MakeInput(0f, 1f, 0f, 0);
            SimNative.SimStep(state, input, 1, track, tuning);

            float dt = 1f / 30f;
            float speed = (12f - 1.5f) * dt;
            float z = 5f + speed * dt;
            Assert.AreEqual(0f, ReadF32(state, 1), 1e-6f);       // x
            Assert.AreEqual(0f, ReadF32(state, 5), 1e-6f);       // y
            Assert.AreEqual(z, ReadF32(state, 9), 1e-5f);        // z
            Assert.AreEqual(0f, ReadF32(state, 13), 1e-6f);      // yaw
            Assert.AreEqual(speed, ReadF32(state, 17), 1e-5f);   // speed
            Assert.AreEqual(z / 80f, ReadF32(state, 25), 1e-5f); // s
            Assert.AreEqual(0, state[41]);                       // laps_done
            Assert.AreEqual(1, state[42]);                       // next_cp
            Assert.AreEqual(1, state[43]);                       // rank
            Assert.AreEqual(0, state[44]);                       // drift_state
            Assert.AreEqual(0, state[45]);                       // flags
        }

        [Test]
        public void SimThrottleMovesForward()
        {
            var track = MakeTrack();
            var tuning = MakeTuning();
            var state = MakeState(1, 0f, 0f, 5f, 0f, 0f);
            var input = MakeInput(0f, 1f, 0f, 0);
            for (int i = 0; i < 30; ++i) SimNative.SimStep(state, input, 1, track, tuning);
            Assert.AreEqual(0f, ReadF32(state, 1), 1e-4f);
            float dz = ReadF32(state, 9) - 5f;
            Assert.Greater(dz, 3f);
            Assert.Less(dz, 15f);
            Assert.Greater(ReadF32(state, 17), 9f);
        }

        [Test]
        public void SimSteeringTurnsYaw()
        {
            var track = MakeTrack();
            var tuning = MakeTuning();
            var state = MakeState(1, 0f, 0f, 5f, 0f, 10f);
            var input = MakeInput(1f, 1f, 0f, 0);
            for (int i = 0; i < 15; ++i) SimNative.SimStep(state, input, 1, track, tuning);
            Assert.Greater(ReadF32(state, 13), 0.05f);
        }

        [Test]
        public void SimBrakeStopsThenReverses()
        {
            var track = MakeTrack();
            var tuning = MakeTuning();
            var state = MakeState(1, 0f, 0f, 10f, 0f, 5f);
            var input = MakeInput(0f, 0f, 1f, 0);
            // 刹车 20 m/s²：5 m/s 在 8 tick 内归零（不反向）
            for (int i = 0; i < 8; ++i) SimNative.SimStep(state, input, 1, track, tuning);
            Assert.AreEqual(0f, ReadF32(state, 17), 1e-6f);
            // 停住后继续按刹车：倒车加速 6 m/s²，封顶 -6 m/s
            for (int i = 0; i < 60; ++i) SimNative.SimStep(state, input, 1, track, tuning);
            Assert.AreEqual(-6f, ReadF32(state, 17), 1e-3f);
        }

        [Test]
        public void SimWallClampSlidesAndSlows()
        {
            var track = MakeTrack();
            var tuning = MakeTuning();
            // 边 0 中心线 x=0，半宽 5；贴近右缘 yaw=pi/2 朝 +x，一步冲过路沿（垂直正撞）
            // 带合法 seg=10（z=5 所在段），否则方形赛道角落投影会歧义到底边
            var state = MakeState(1, 4.9f, 0f, 5f, 1.5707964f, 30f, 5f / 80f, 10);
            var input = MakeInput(0f, 1f, 0f, 0);
            SimNative.SimStep(state, input, 1, track, tuning);
            Assert.AreEqual(5f, ReadF32(state, 1), 1e-3f);       // x 夹回路沿
            Assert.AreEqual(-4.5f, ReadF32(state, 17), 1e-3f);   // 法向 ×0.15 轻弹（倒车编码），不硬停
            Assert.AreEqual((byte)4, (byte)(state[45] & 4));     // 倒车 flags bit2
            Assert.AreEqual(1.5707964f - 2f / 30f, ReadF32(state, 13), 1e-4f); // 车头限速对齐墙切线（一 tick 仅转 2/30 rad，不瞬间掰正）
            Assert.AreEqual(-2f / 30f, ReadF32(state, 50), 1e-4f); // slip 保留相对偏角，不硬清零
            Assert.AreEqual(0.25f, ReadF32(state, 37), 1e-4f);   // wall_cd
            // 持续给油：车头平滑收敛到墙切线 +z，速度由轻弹倒车回升并沿墙（+z）滑行，不贴墙卡死
            for (int i = 0; i < 45; ++i) SimNative.SimStep(state, input, 1, track, tuning);
            Assert.AreEqual(0f, ReadF32(state, 13), 1e-3f);      // yaw 收敛到 +z
            Assert.Greater(ReadF32(state, 17), 5f);              // 已恢复正向速度
            Assert.Greater(ReadF32(state, 9), 8f);               // z 沿墙前进
            Assert.LessOrEqual(ReadF32(state, 1), 5.001f);       // x 未越过路沿
        }

        [Test]
        public void SimMultipleKartsStepIndependently()
        {
            var track = MakeTrack();
            var tuning = MakeTuning();
            var state = new byte[2 * StateSize];
            Buffer.BlockCopy(MakeState(0, 0f, 0f, 5f, 0f, 0f), 0, state, 0, StateSize);
            Buffer.BlockCopy(MakeState(1, 0f, 0f, 15f, 0f, 0f), 0, state, StateSize, StateSize);
            var input = new byte[2 * InputSize];
            Buffer.BlockCopy(MakeInput(0f, 1f, 0f, 0), 0, input, 0, InputSize);
            Buffer.BlockCopy(MakeInput(0f, 0f, 0f, 0), 0, input, InputSize, InputSize);

            SimNative.SimStep(state, input, 2, track, tuning);

            Assert.Greater(ReadF32(state, 9), 5f);                            // 车0 前进
            Assert.AreEqual(15f, ReadF32(state, StateSize + 9), 1e-6f);      // 车1 原地
        }

        [Test]
        public void SimDriftChargesLocksDirectionAndSlips()
        {
            var track = MakeTrack();
            var tuning = MakeTuning();
            // 边 0 中心线 x=0、z=5 朝 +z；speed=20 满足起漂条件（≥5），右打 steer=+1 并按漂移键
            var state = MakeState(1, 0f, 0f, 5f, 0f, 20f, 5f / 80f);
            var input = MakeInput(1f, 1f, 0f, 1);
            for (int i = 0; i < 10; ++i) SimNative.SimStep(state, input, 1, track, tuning);
            Assert.AreEqual(1, state[44]);                  // drift_state == CHARGING
            Assert.AreEqual(1, (sbyte)state[54]);           // drift_dir == +1（锁定右漂）
            Assert.Greater(ReadF32(state, 29), 0.25f);      // drift_t 蓄力累计
            Assert.Greater(ReadF32(state, 50), 0.3f);       // slip 侧滑角已建立
            Assert.Greater(ReadF32(state, 13), 0.3f);       // yaw 甩向弯内

            // 松开漂移键且未满蓄：回到普通态，drift_dir 清零
            var release = MakeInput(1f, 1f, 0f, 0);
            for (int i = 0; i < 10; ++i) SimNative.SimStep(state, release, 1, track, tuning);
            Assert.AreEqual(0, state[44]);
            Assert.AreEqual(0, (sbyte)state[54]);
        }

        [Test]
        public void SimDriftChargeStoresAcrossDriftsAndAutoBoostsWhenSlotFull()
        {
            var track = MakeTrack();
            var tuning = MakeTuning();
            var drift = MakeInput(1f, 1f, 0f, 1);
            var release = MakeInput(0f, 1f, 0f, 0);

            // 复位到直道起点并保留集气槽字节 [48..49]，避免累计位移撞路沿
            byte[] FreshState(byte[] prev, float speed)
            {
                ushort stored = (ushort)(prev[48] | (prev[49] << 8));
                var fresh = MakeState(1, 0f, 0f, 5f, 0f, speed, 5f / 80f);
                WriteU16(fresh, 48, stored);
                return fresh;
            }

            // 一次约 0.4s 小漂移（进入 1 tick + 蓄力 12 tick，再松手 1 tick）
            byte[] ShortDrift(byte[] prev)
            {
                int storedBefore = prev[48] | (prev[49] << 8);
                var s = FreshState(prev, 20f);
                for (int i = 0; i < 13; ++i) SimNative.SimStep(s, drift, 1, track, tuning);
                Assert.AreEqual(1, s[44]);                              // 漂移蓄力中
                Assert.AreEqual(storedBefore, s[48] | (s[49] << 8));    // 蓄力中只累计 drift_t，不改已存槽
                SimNative.SimStep(s, release, 1, track, tuning);
                return s;
            }

            // 前两次小漂移：每次存 1/3，未攒满不喷
            var state = new byte[StateSize];
            for (int round = 0; round < 2; ++round)
            {
                state = ShortDrift(state);
                Assert.AreEqual(0, state[44]);                  // 回 Normal
                Assert.AreEqual(0f, ReadF32(state, 33), 1e-6f); // 无 Boost
                int stored = state[48] | (state[49] << 8);
                Assert.AreEqual((round + 1) / 3f, stored / 65535f, 1e-3f);
            }

            // 第三次小漂移攒满：松手自动进入 1.5s Boost 并清空集气槽
            state = ShortDrift(state);
            Assert.AreEqual(2, state[44]);                          // drift_state == BOOST
            Assert.AreEqual(1.5f, ReadF32(state, 33), 1e-4f);       // boost_t
            Assert.AreEqual(0, state[48] | (state[49] << 8));       // 满槽喷射后清空
            Assert.AreNotEqual(0, state[45] & 2);                   // flags bit1 Boost
        }

        [Test]
        public void SimStepRejectsBadBlobsAndNativeErrors()
        {
            var track = MakeTrack();
            var tuning = MakeTuning();
            var state = MakeState(0, 0f, 0f, 5f, 0f, 0f);
            var input = MakeInput(0f, 1f, 0f, 0);
            Assert.Throws<ArgumentException>(() => SimNative.SimStep(new byte[10], input, 1, track, tuning));
            Assert.Throws<ArgumentException>(() => SimNative.SimStep(state, input, 1, track, new byte[8]));
            Assert.Throws<ArgumentException>(() => SimNative.SimStep(state, input, 1, new byte[8], tuning));
            Assert.Throws<InvalidOperationException>(() => SimNative.SimStep(state, input, 1, track, tuning, 0f));
        }

        // ---------- S4 Task 4：race_start tuning JSON 解析（MiniJson → TuningConfig） ----------

        [Test]
        public void RaceStartTuningJsonBuildsBlob()
        {
            const string raceStart = @"{
                ""type"": ""race_start"",
                ""track"": ""track01"",
                ""slot"": 0,
                ""timeout_s"": 240,
                ""tuning"": {
                    ""MAX_SPEED"": 30, ""ACCEL"": 12, ""BRAKE"": 20, ""DRAG"": 1.5,
                    ""REVERSE_MAX_SPEED"": 6, ""REVERSE_ACCEL"": 6, ""OVERSPEED_DECEL"": 12,
                    ""TURN_RATE"": 2.3, ""GRIP_MIN"": 0.4, ""DRIFT_CHARGE_TIME"": 1.2,
                    ""DRIFT_MIN_SPEED"": 5, ""DRIFT_MIN_STEER"": 0.2,
                    ""DRIFT_DECEL_START"": 8, ""DRIFT_DECEL_END"": 15, ""DRIFT_TURN_GAIN"": 1.2,
                    ""BOOST_TIME"": 1.5, ""BOOST_MAX_SPEED_FACTOR"": 1.3, ""BOOST_ACCEL"": 15,
                    ""WALL_LOSS"": 0.75, ""WALL_COOLDOWN"": 0.25, ""CAR_RADIUS"": 1.2, ""CAR_LOSS"": 0.85,
                    ""TURN_SPEED_FACTOR"": 0.7333333, ""DRIFT_SLIP_MAX"": 0.7,
                    ""DRIFT_SLIP_BUILD"": 6, ""DRIFT_SLIP_RECOVER"": 18, ""DRIFT_COUNTER_GAIN"": 0.4
                }
            }";
            Dictionary<string, object> msg = MiniJson.AsObject(MiniJson.Parse(raceStart));
            Assert.IsNotNull(msg);
            Assert.AreEqual("race_start", MiniJson.Str(msg, "type"));
            Dictionary<string, object> tuning = MiniJson.AsObject(msg["tuning"]);
            Assert.IsNotNull(tuning);

            byte[] blob;
            string error;
            Assert.IsTrue(TuningConfig.TryBuildBlob(tuning, out blob, out error), error);
            Assert.IsNull(error);
            Assert.AreEqual(108, blob.Length);
            Assert.AreEqual(TuningConfig.BlobSize, 108);
            for (int i = 0; i < TuningConfig.FieldCount; i++)
            {
                string name = TuningConfig.FieldNames[i];
                Assert.IsTrue(tuning.ContainsKey(name), "missing " + name);
                float expected = (float)(double)tuning[name];
                float actual = BitConverter.ToSingle(blob, i * 4);
                Assert.AreEqual(expected, actual, 1e-5f, name);
            }
        }
    }
}
