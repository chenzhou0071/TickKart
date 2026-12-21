using System;
using System.Runtime.InteropServices;

namespace TickKart.Sim
{
    /// <summary>
    /// simcore 原生插件（TickKart/Assets/Plugins/SimCore/simcore.dll）的 P/Invoke 封装。
    /// 与服务端/模拟核心共用同一份 C++ 源码（simcore/src/{sim,track,items}.cpp）。
    /// 客户端 S2 运行时不跑本地预测，插件仅用于 EditMode 测试与后续预测模式。
    /// </summary>
    public static class SimNative
    {
        /// <summary>固定模拟步长 1/30s（与服务端 config.lua TICK_DT 一致）。</summary>
        public const float TickDt = 1f / 30f;
        public const int KartStateSize = 72;
        public const int KartInputSize = 13;
        public const int TuningSize = 108;
        public const int TrackHeaderSize = 24;
        public const int TrackPointSize = 12;

        private const string DllName = "simcore";

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int sim_step(IntPtr karts, int count, IntPtr inputs,
            IntPtr trackBlob, int trackLen, IntPtr tuning, float dt);

        /// <summary>
        /// 推进 n 辆车一帧（默认 dt = 1/30）。
        /// state: n×72B KartState（pack 1）；input: n×13B KartInput；
        /// trackBlob: TKT1（24B 头 + 12B×N 点）；tuningBlob: 27×f32=108B。
        /// 参数不合法抛 ArgumentException；原生返回非 0（如 dt 非法 rc=-2）抛 InvalidOperationException。
        /// </summary>
        public static void SimStep(byte[] state, byte[] input, int n,
            byte[] trackBlob, byte[] tuningBlob, float dt = TickDt)
        {
            if (state == null) throw new ArgumentNullException(nameof(state));
            if (input == null) throw new ArgumentNullException(nameof(input));
            if (trackBlob == null) throw new ArgumentNullException(nameof(trackBlob));
            if (tuningBlob == null) throw new ArgumentNullException(nameof(tuningBlob));
            if (n <= 0) throw new ArgumentOutOfRangeException(nameof(n));
            if (state.Length < n * KartStateSize) throw new ArgumentException("state buffer too small", nameof(state));
            if (input.Length < n * KartInputSize) throw new ArgumentException("input buffer too small", nameof(input));
            if (trackBlob.Length < TrackHeaderSize) throw new ArgumentException("track blob too small", nameof(trackBlob));
            if (tuningBlob.Length != TuningSize) throw new ArgumentException("tuning blob must be 108 bytes", nameof(tuningBlob));

            GCHandle hState = default;
            GCHandle hInput = default;
            GCHandle hTrack = default;
            GCHandle hTuning = default;
            try
            {
                hState = GCHandle.Alloc(state, GCHandleType.Pinned);
                hInput = GCHandle.Alloc(input, GCHandleType.Pinned);
                hTrack = GCHandle.Alloc(trackBlob, GCHandleType.Pinned);
                hTuning = GCHandle.Alloc(tuningBlob, GCHandleType.Pinned);
                int rc = sim_step(hState.AddrOfPinnedObject(), n, hInput.AddrOfPinnedObject(),
                    hTrack.AddrOfPinnedObject(), trackBlob.Length, hTuning.AddrOfPinnedObject(), dt);
                if (rc != 0) throw new InvalidOperationException($"sim_step failed rc={rc}");
            }
            finally
            {
                if (hTuning.IsAllocated) hTuning.Free();
                if (hTrack.IsAllocated) hTrack.Free();
                if (hInput.IsAllocated) hInput.Free();
                if (hState.IsAllocated) hState.Free();
            }
        }
    }
}
