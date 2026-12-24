using System;
using System.Collections.Generic;
using NUnit.Framework;
using TickKart.Net;
using TickKart.Sim;

namespace TickKart.Tests
{
    /// <summary>
    /// S4 Task 4：TuningConfig 默认表 / 27 字段顺序 / JSON 校验与 108B 打包。
    /// 默认值唯一来源 server/service/rules/tuning.lua；打包格式与 race.pack_tuning 一致（27×f32 小端）。
    /// </summary>
    public class TuningConfigTests
    {
        private static readonly string[] ExpectedFields =
        {
            "MAX_SPEED", "ACCEL", "BRAKE", "DRAG", "REVERSE_MAX_SPEED", "REVERSE_ACCEL",
            "OVERSPEED_DECEL", "TURN_RATE", "GRIP_MIN", "DRIFT_CHARGE_TIME", "DRIFT_MIN_SPEED",
            "DRIFT_MIN_STEER", "DRIFT_DECEL_START", "DRIFT_DECEL_END", "DRIFT_TURN_GAIN",
            "BOOST_TIME", "BOOST_MAX_SPEED_FACTOR", "BOOST_ACCEL", "WALL_LOSS", "WALL_COOLDOWN",
            "CAR_RADIUS", "CAR_LOSS", "TURN_SPEED_FACTOR", "DRIFT_SLIP_MAX", "DRIFT_SLIP_BUILD",
            "DRIFT_SLIP_RECOVER", "DRIFT_COUNTER_GAIN",
        };

        private static readonly float[] ExpectedDefaults =
        {
            30f, 12f, 20f, 1.5f, 6f, 6f, 12f, 2.3f, 0.4f, 1.2f, 5f, 0.2f,
            5f, 10f, 1.2f, 1.5f, 1.3f, 15f, 0.75f, 0.25f, 1.2f, 0.85f,
            (float)(22.0 / 30.0), // 与 Lua string.pack("<f", 22.0/30.0) 对拍，禁止写 0.7333333f
            0.7f, 6f, 18f, 0.4f,
        };

        // spec §2.4 race_start tuning JSON（int/double 混合）
        private const string DefaultTuningJson = @"{
            ""MAX_SPEED"": 30, ""ACCEL"": 12, ""BRAKE"": 20, ""DRAG"": 1.5,
            ""REVERSE_MAX_SPEED"": 6, ""REVERSE_ACCEL"": 6, ""OVERSPEED_DECEL"": 12,
            ""TURN_RATE"": 2.3, ""GRIP_MIN"": 0.4, ""DRIFT_CHARGE_TIME"": 1.2,
            ""DRIFT_MIN_SPEED"": 5, ""DRIFT_MIN_STEER"": 0.2,
            ""DRIFT_DECEL_START"": 5, ""DRIFT_DECEL_END"": 10, ""DRIFT_TURN_GAIN"": 1.2,
            ""BOOST_TIME"": 1.5, ""BOOST_MAX_SPEED_FACTOR"": 1.3, ""BOOST_ACCEL"": 15,
            ""WALL_LOSS"": 0.75, ""WALL_COOLDOWN"": 0.25, ""CAR_RADIUS"": 1.2, ""CAR_LOSS"": 0.85,
            ""TURN_SPEED_FACTOR"": 0.7333333, ""DRIFT_SLIP_MAX"": 0.7,
            ""DRIFT_SLIP_BUILD"": 6, ""DRIFT_SLIP_RECOVER"": 18, ""DRIFT_COUNTER_GAIN"": 0.4
        }";

        private static Dictionary<string, object> ParseTuning()
        {
            Dictionary<string, object> obj = MiniJson.AsObject(MiniJson.Parse(DefaultTuningJson));
            Assert.IsNotNull(obj);
            return obj;
        }

        private static float ReadF32(byte[] b, int off)
        {
            return BitConverter.ToSingle(b, off);
        }

        [Test]
        public void DefaultBlobMatchesGoldenBytes()
        {
            byte[] blob = TuningConfig.DefaultBlob();
            Assert.AreEqual(108, blob.Length);
            Assert.AreEqual(108, TuningConfig.BlobSize);
            Assert.AreEqual(27, TuningConfig.FieldCount);

            var expected = new byte[108];
            for (int i = 0; i < ExpectedDefaults.Length; i++)
            {
                byte[] f = BitConverter.GetBytes(ExpectedDefaults[i]);
                Buffer.BlockCopy(f, 0, expected, i * 4, 4);
            }
            CollectionAssert.AreEqual(expected, blob);

            // 偏移 22*4=88 的 4 字节必须等于 Lua string.pack("<f", 22.0/30.0) 的字节
            byte[] factor = new byte[4];
            Buffer.BlockCopy(blob, 22 * 4, factor, 0, 4);
            CollectionAssert.AreEqual(BitConverter.GetBytes((float)(22.0 / 30.0)), factor);
        }

        [Test]
        public void FieldNamesMatchSpecOrder()
        {
            Assert.AreEqual(27, TuningConfig.FieldNames.Length);
            CollectionAssert.AreEqual(ExpectedFields, TuningConfig.FieldNames);
        }

        [Test]
        public void TryBuildBlobAcceptsValidJson()
        {
            Dictionary<string, object> tuning = ParseTuning();
            byte[] blob;
            string error;
            Assert.IsTrue(TuningConfig.TryBuildBlob(tuning, out blob, out error), error);
            Assert.IsNull(error);
            Assert.AreEqual(108, blob.Length);
            for (int i = 0; i < ExpectedFields.Length; i++)
            {
                float expected = (float)(double)tuning[ExpectedFields[i]];
                Assert.AreEqual(expected, ReadF32(blob, i * 4), 1e-6f, ExpectedFields[i]);
            }

            // 边界合法：MAX_SPEED 25.5、DRIFT_MIN_STEER=0、DRIFT_DECEL_END==DRIFT_DECEL_START
            tuning["MAX_SPEED"] = 25.5;
            tuning["DRIFT_MIN_STEER"] = 0.0;
            tuning["DRIFT_DECEL_END"] = tuning["DRIFT_DECEL_START"];
            Assert.IsTrue(TuningConfig.TryBuildBlob(tuning, out blob, out error), error);
            Assert.IsNull(error);
            Assert.AreEqual(25.5f, ReadF32(blob, 0), 1e-6f);
            Assert.AreEqual(0f, ReadF32(blob, 11 * 4), 1e-6f);
            Assert.AreEqual((float)(double)tuning["DRIFT_DECEL_END"], ReadF32(blob, 13 * 4), 1e-6f);
        }

        [Test]
        public void TryBuildBlobRejectsMissingOrWrongTypes()
        {
            byte[] blob;
            string error;

            Assert.IsFalse(TuningConfig.TryBuildBlob(null, out blob, out error));
            Assert.IsNull(blob);
            Assert.IsFalse(string.IsNullOrEmpty(error));

            var missing = ParseTuning();
            missing.Remove("DRAG");
            Assert.IsFalse(TuningConfig.TryBuildBlob(missing, out blob, out error));
            Assert.IsNull(blob);
            Assert.IsFalse(string.IsNullOrEmpty(error));

            foreach (object bad in new object[] { "12", true, null })
            {
                var wrongType = ParseTuning();
                wrongType["ACCEL"] = bad;
                Assert.IsFalse(TuningConfig.TryBuildBlob(wrongType, out blob, out error), "bad type " + bad);
                Assert.IsNull(blob);
                Assert.IsFalse(string.IsNullOrEmpty(error));
            }
        }

        [Test]
        public void TryBuildBlobRejectsNonFiniteOrFloatOverflow()
        {
            byte[] blob;
            string error;
            foreach (double bad in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, 1e300 })
            {
                var tuning = ParseTuning();
                tuning["ACCEL"] = bad;
                Assert.IsFalse(TuningConfig.TryBuildBlob(tuning, out blob, out error), "bad number " + bad);
                Assert.IsNull(blob);
                Assert.IsFalse(string.IsNullOrEmpty(error));
            }
        }

        [Test]
        public void TryBuildBlobRejectsOutOfRangeValues()
        {
            byte[] blob;
            string error;
            foreach (string field in new[] { "MAX_SPEED", "ACCEL", "DRIFT_DECEL_START" })
            {
                foreach (double bad in new[] { 0.0, -0.1 })
                {
                    var tuning = ParseTuning();
                    tuning[field] = bad;
                    Assert.IsFalse(TuningConfig.TryBuildBlob(tuning, out blob, out error), field + "=" + bad);
                    Assert.IsNull(blob);
                    Assert.IsFalse(string.IsNullOrEmpty(error));
                }
            }

            // 仅 DRIFT_MIN_STEER 允许 0；<0 拒绝
            var steer0 = ParseTuning();
            steer0["DRIFT_MIN_STEER"] = 0.0;
            Assert.IsTrue(TuningConfig.TryBuildBlob(steer0, out blob, out error), error);
            var steerNeg = ParseTuning();
            steerNeg["DRIFT_MIN_STEER"] = -0.001;
            Assert.IsFalse(TuningConfig.TryBuildBlob(steerNeg, out blob, out error));
            Assert.IsNull(blob);
            Assert.IsFalse(string.IsNullOrEmpty(error));

            // DRIFT_DECEL_END < DRIFT_DECEL_START 拒绝
            var badOrder = ParseTuning();
            badOrder["DRIFT_DECEL_START"] = 10.0;
            badOrder["DRIFT_DECEL_END"] = 9.0;
            Assert.IsFalse(TuningConfig.TryBuildBlob(badOrder, out blob, out error));
            Assert.IsNull(blob);
            Assert.IsFalse(string.IsNullOrEmpty(error));
        }

        [Test]
        public void DefaultBlobReturnsFreshArrayEachCall()
        {
            byte[] a = TuningConfig.DefaultBlob();
            byte[] b = TuningConfig.DefaultBlob();
            Assert.AreNotSame(a, b);
            a[0] = 0x7F;
            byte[] c = TuningConfig.DefaultBlob();
            Assert.AreNotEqual(0x7F, c[0]);
            CollectionAssert.AreEqual(b, c);
        }
    }
}
