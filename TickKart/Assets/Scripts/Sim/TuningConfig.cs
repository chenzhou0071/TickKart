using System;
using System.Collections.Generic;

namespace TickKart.Sim
{
    /// <summary>
    /// S4 车辆手感参数（Tuning，27×f32=108B）：字段顺序与 server/service/rules/race.lua TUNING_FIELDS /
    /// simcore/include/simcore/sim.h Tuning 完全一致；默认值唯一来源 server/service/rules/tuning.lua。
    /// 纯 C# 无 Unity 依赖，EditMode 直接单测。
    /// </summary>
    public static class TuningConfig
    {
        public const int FieldCount = 27;
        public const int BlobSize = 108;

        private const int IdxDriftMinSteer = 11;
        private const int IdxDriftDecelStart = 12;
        private const int IdxDriftDecelEnd = 13;

        public static readonly string[] FieldNames =
        {
            "MAX_SPEED", "ACCEL", "BRAKE", "DRAG", "REVERSE_MAX_SPEED", "REVERSE_ACCEL",
            "OVERSPEED_DECEL", "TURN_RATE", "GRIP_MIN", "DRIFT_CHARGE_TIME", "DRIFT_MIN_SPEED",
            "DRIFT_MIN_STEER", "DRIFT_DECEL_START", "DRIFT_DECEL_END", "DRIFT_TURN_GAIN",
            "BOOST_TIME", "BOOST_MAX_SPEED_FACTOR", "BOOST_ACCEL", "WALL_LOSS", "WALL_COOLDOWN",
            "CAR_RADIUS", "CAR_LOSS", "TURN_SPEED_FACTOR", "DRIFT_SLIP_MAX", "DRIFT_SLIP_BUILD",
            "DRIFT_SLIP_RECOVER", "DRIFT_COUNTER_GAIN",
        };

        // 与 server/service/rules/tuning.lua 同序同值。
        // TURN_SPEED_FACTOR 必须写 (float)(22.0 / 30.0)（double 计算后舍入到 float），
        // 才能与 Lua string.pack("<f", 22.0/30.0) 逐字节一致；不得写 0.7333333f。
        private static readonly float[] DefaultValues =
        {
            30f, 12f, 20f, 1.5f, 6f, 6f, 12f, 2.3f, 0.4f, 1.2f, 5f, 0.2f,
            8f, 15f, 1.2f, 1.5f, 1.3f, 15f, 0.75f, 0.25f, 1.2f, 0.85f,
            (float)(22.0 / 30.0),
            0.7f, 6f, 18f, 0.4f,
        };

        /// <summary>返回内置默认值的 108B 小端 blob 新副本（每次调用新数组，避免调用方改动共享缓存）。</summary>
        public static byte[] DefaultBlob()
        {
            var blob = new byte[BlobSize];
            for (int i = 0; i < FieldCount; i++) PutF32(blob, i * 4, DefaultValues[i]);
            return blob;
        }

        /// <summary>
        /// 校验 race_start / tuning_update 的 tuning JSON 对象并打包为 108B 小端 blob（27×f32）。
        /// 规则与 rules/race.lua validate_tuning + simcore tuning_valid 一致：
        /// 27 字段齐全且为有限数字；转 float 后仍有限；DRIFT_MIN_STEER >= 0，其余 > 0；
        /// DRIFT_DECEL_END >= DRIFT_DECEL_START。任一缺失/非法返回 false（blob=null、error 给原因），不抛异常。
        /// </summary>
        public static bool TryBuildBlob(Dictionary<string, object> tuningJson, out byte[] blob, out string error)
        {
            blob = null;
            error = null;
            if (tuningJson == null)
            {
                error = "tuning must be an object";
                return false;
            }
            var values = new float[FieldCount];
            for (int i = 0; i < FieldCount; i++)
            {
                string name = FieldNames[i];
                object raw;
                if (!tuningJson.TryGetValue(name, out raw))
                {
                    error = "missing field " + name;
                    return false;
                }
                if (!(raw is double))
                {
                    error = "field " + name + " must be a number";
                    return false;
                }
                double v = (double)raw;
                if (double.IsNaN(v) || double.IsInfinity(v))
                {
                    error = "field " + name + " must be a finite number";
                    return false;
                }
                float f = (float)v;
                if (float.IsNaN(f) || float.IsInfinity(f))
                {
                    error = "field " + name + " out of float range";
                    return false;
                }
                if (i == IdxDriftMinSteer)
                {
                    if (!(f >= 0f))
                    {
                        error = "field " + name + " must be >= 0";
                        return false;
                    }
                }
                else if (!(f > 0f))
                {
                    error = "field " + name + " must be > 0";
                    return false;
                }
                values[i] = f;
            }
            if (values[IdxDriftDecelEnd] < values[IdxDriftDecelStart])
            {
                error = "field DRIFT_DECEL_END must be >= DRIFT_DECEL_START";
                return false;
            }
            blob = new byte[BlobSize];
            for (int i = 0; i < FieldCount; i++) PutF32(blob, i * 4, values[i]);
            return true;
        }

        private static void PutF32(byte[] buf, int offset, float v)
        {
            byte[] b = BitConverter.GetBytes(v); // 目标平台均为小端（与 Protocol.cs 一致）
            buf[offset] = b[0];
            buf[offset + 1] = b[1];
            buf[offset + 2] = b[2];
            buf[offset + 3] = b[3];
        }
    }
}
