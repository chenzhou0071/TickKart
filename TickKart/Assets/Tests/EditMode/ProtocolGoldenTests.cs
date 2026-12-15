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
    /// Task 12：协议层与原生模拟插件黄金测试（EditMode）。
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

        // 十六进制字符串 → 字节数组（忽略空白）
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

        // 从 golden.json 的 section（header/input/snapshot）里取 "hex" 字符串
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

        // ---------- 协议黄金对拍 ----------

        [Test]
        public void HeaderMatchesGolden()
        {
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
            var karts = new[]
            {
                new Protocol.KartState
                {
                    Id = 1, X = 1.5f, Y = 0f, Z = -2f, Yaw = 0.5f, Speed = 3f, LastInputTick = 6
                }
            };
            var bytes = Protocol.EncodeSnapshot(7, karts);
            CollectionAssert.AreEqual(GoldenHex("snapshot"), bytes);

            Assert.IsTrue(Protocol.DecodeSnapshot(bytes, out uint tick, out var outKarts));
            Assert.AreEqual(7u, tick);
            Assert.AreEqual(1, outKarts.Length);
            Assert.AreEqual(1, outKarts[0].Id);
            Assert.AreEqual(1.5f, outKarts[0].X);
            Assert.AreEqual(0f, outKarts[0].Y);
            Assert.AreEqual(-2f, outKarts[0].Z);
            Assert.AreEqual(0.5f, outKarts[0].Yaw);
            Assert.AreEqual(3f, outKarts[0].Speed);
            Assert.AreEqual(6u, outKarts[0].LastInputTick);
        }

        // ---------- 原生插件 simcore.dll ----------

        private const int StateSize = 25; // KartState wire: u8 + 5×f32 + u32
        private const int InputSize = 13; // KartInput wire: 3×f32 + u8

        private static void WriteF32(byte[] b, int off, float v)
        {
            var v8 = BitConverter.GetBytes(v);
            Buffer.BlockCopy(v8, 0, b, off, 4);
        }

        private static void WriteU32(byte[] b, int off, uint v)
        {
            var v8 = BitConverter.GetBytes(v);
            Buffer.BlockCopy(v8, 0, b, off, 4);
        }

        private static float ReadF32(byte[] b, int off) => BitConverter.ToSingle(b, off);

        private static byte[] MakeState(byte id, float x, float y, float z, float yaw, float speed)
        {
            var b = new byte[StateSize];
            b[0] = id;
            WriteF32(b, 1, x);
            WriteF32(b, 5, y);
            WriteF32(b, 9, z);
            WriteF32(b, 13, yaw);
            WriteF32(b, 17, speed);
            WriteU32(b, 21, 0);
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

        [Test]
        public void SimOneStepMatchesCppFormula()
        {
            // sim.cpp: speed += (throttle*12 - brake*20 - 1.5)*dt，dt=1/30；yaw=0 朝 +z
            var state = MakeState(1, 0, 0, 0, 0, 0);
            var input = MakeInput(0f, 1f, 0f, 0);
            SimNative.SimStep(state, input, 1, 50f, 50f);

            float dt = 1f / 30f;
            float speed = (12f - 1.5f) * dt;
            float z = speed * dt;
            Assert.AreEqual(0f, ReadF32(state, 1), 1e-6f);      // x
            Assert.AreEqual(0f, ReadF32(state, 5), 1e-6f);      // y
            Assert.AreEqual(z, ReadF32(state, 9), 1e-5f);       // z
            Assert.AreEqual(0f, ReadF32(state, 13), 1e-6f);     // yaw
            Assert.AreEqual(speed, ReadF32(state, 17), 1e-5f);  // speed
        }

        [Test]
        public void SimThrottleMovesForward()
        {
            // 与 C++ gtest test_sim.cpp ThrottleMovesForward 同断言
            var state = MakeState(1, 0, 0, 0, 0, 0);
            var input = MakeInput(0f, 1f, 0f, 0);
            for (int i = 0; i < 30; ++i) SimNative.SimStep(state, input, 1, 50f, 50f);
            Assert.AreEqual(0f, ReadF32(state, 1), 1e-5f);
            float z = ReadF32(state, 9);
            Assert.Greater(z, 3f);
            Assert.Less(z, 15f);
        }

        [Test]
        public void SimSteeringTurnsYaw()
        {
            var state = MakeState(1, 0, 0, 0, 0, 10f);
            var input = MakeInput(1f, 1f, 0f, 0);
            for (int i = 0; i < 15; ++i) SimNative.SimStep(state, input, 1, 50f, 50f);
            Assert.Greater(ReadF32(state, 13), 0.05f);
        }

        [Test]
        public void SimBrakeStopsAndClampsZero()
        {
            var state = MakeState(1, 0, 0, 0, 0, 5f);
            var input = MakeInput(0f, 0f, 1f, 0);
            for (int i = 0; i < 60; ++i) SimNative.SimStep(state, input, 1, 50f, 50f);
            Assert.AreEqual(0f, ReadF32(state, 17), 1e-6f);
        }

        [Test]
        public void SimArenaClampSlows()
        {
            // yaw = pi/2 朝 +x，speed=30 一步必然撞 x=50 墙
            var state = MakeState(1, 49.9f, 0, 0, 1.5707964f, 30f);
            var input = MakeInput(0f, 1f, 0f, 0);
            SimNative.SimStep(state, input, 1, 50f, 50f);
            Assert.LessOrEqual(ReadF32(state, 1), 50f);
            Assert.Less(ReadF32(state, 17), 30f);
        }

        [Test]
        public void SimMultipleKartsStepIndependently()
        {
            var state = new byte[2 * StateSize];
            Buffer.BlockCopy(MakeState(1, 0, 0, 0, 0, 0), 0, state, 0, StateSize);
            Buffer.BlockCopy(MakeState(2, 0, 0, 0, 0, 0), 0, state, StateSize, StateSize);
            var input = new byte[2 * InputSize];
            Buffer.BlockCopy(MakeInput(0f, 1f, 0f, 0), 0, input, 0, InputSize);
            Buffer.BlockCopy(MakeInput(0f, 0f, 0f, 0), 0, input, InputSize, InputSize);

            SimNative.SimStep(state, input, 2, 50f, 50f);

            Assert.Greater(ReadF32(state, 9), 0f);                                    // 车1 前进
            Assert.AreEqual(0f, ReadF32(state, StateSize + 9), 1e-6f);                // 车2 原地
        }
    }
}
