using System;
using System.Runtime.InteropServices;

namespace TickKart.Sim
{
    /// <summary>
    /// simcore 原生插件（TickKart/Assets/Plugins/SimCore/simcore.dll）的 P/Invoke 封装。
    /// state/input 直接按线上字节布局传：KartState 25B（pack 1）、KartInput 13B（pack 1），
    /// 与服务端/模拟核心共用同一份 C++ 源码（simcore/src/sim.cpp）。
    /// </summary>
    public static class SimNative
    {
        /// <summary>固定模拟步长 1/30s（与服务端 config.lua TICK_DT 一致）。</summary>
        public const float TickDt = 1f / 30f;
        public const int KartStateSize = 25;
        public const int KartInputSize = 13;

        private const string DllName = "simcore";

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern void sim_step(IntPtr karts, int count, IntPtr inputs, IntPtr arenaHalf, float dt);

        /// <summary>
        /// 推进 n 辆车一帧（dt = 1/30）。
        /// state: n×25B KartState（id u8 + x/y/z/yaw/speed f32 + last_input_tick u32）；
        /// input: n×13B KartInput（steer/throttle/brake f32 + buttons u8）。
        /// </summary>
        public static void SimStep(byte[] state, byte[] input, int n, float halfX, float halfZ)
        {
            if (state == null) throw new ArgumentNullException(nameof(state));
            if (input == null) throw new ArgumentNullException(nameof(input));
            if (n < 0) throw new ArgumentOutOfRangeException(nameof(n));
            if (state.Length < n * KartStateSize) throw new ArgumentException("state buffer too small", nameof(state));
            if (input.Length < n * KartInputSize) throw new ArgumentException("input buffer too small", nameof(input));

            GCHandle hState = default;
            GCHandle hInput = default;
            GCHandle hHalf = default;
            try
            {
                hState = GCHandle.Alloc(state, GCHandleType.Pinned);
                hInput = GCHandle.Alloc(input, GCHandleType.Pinned);
                float[] half = { halfX, halfZ };
                hHalf = GCHandle.Alloc(half, GCHandleType.Pinned);
                sim_step(hState.AddrOfPinnedObject(), n, hInput.AddrOfPinnedObject(), hHalf.AddrOfPinnedObject(), TickDt);
            }
            finally
            {
                if (hHalf.IsAllocated) hHalf.Free();
                if (hInput.IsAllocated) hInput.Free();
                if (hState.IsAllocated) hState.Free();
            }
        }
    }
}
