using System;

namespace TickKart.Net
{
    /// <summary>
    /// TickKart 二进制协议编解码（与 simcore/src/protocol.cpp 逐字节一致）。
    /// 所有多字节字段为小端；黄金样本见 shared/vectors/golden.json。
    /// </summary>
    public static class Protocol
    {
        public const ushort Magic = 0x544B;
        public const byte Version = 3;

        public const byte ChUnreliable = 0;
        public const byte ChKcp = 1;

        // ch=0 payload 首字节的包类型
        public const byte MsgHello = 0;
        public const byte MsgInput = 1;
        public const byte MsgSnapshot = 2;

        public const int HeaderSize = 16;
        public const int KartWireSize = 31; // S2 30B + item
        public const int InputWireSize = 8; // u32 tick + i8 steer + u8 throttle + u8 brake + u8 buttons
        public const int MissileWireSize = 14; // id,owner,x,z,yaw
        public const int BananaWireSize = 10;  // id,owner,x,z
        public const int EventWireSize = 12;

        public const int MaxBoxes = 16;
        public const int MaxMissiles = 8;
        public const int MaxBananas = 8;

        // 事件类型（TkEvent.Type）
        public const byte EvtItemGet = 1;
        public const byte EvtItemUse = 2;
        public const byte EvtHit = 3;

        public struct Header
        {
            public byte Channel;
            public uint Seq;
            public uint Ack;
            public uint TokenHash;
        }

        /// <summary>快照里的一辆车（线上 31B：u8 id + 5×f32 + u32 last_input_tick + 6×u8 离散状态，末字节为道具槽 0..3）。</summary>
        public struct KartState
        {
            public byte Id;
            public float X, Y, Z, Yaw, Speed;
            public uint LastInputTick;
            public byte LapsDone, Rank, DriftState, Flags, DriftCharge, Item;
        }

        /// <summary>快照里的导弹（线上 14B：u8 id,owner + f32 x,z,yaw）。</summary>
        public struct SnapshotMissile
        {
            public byte Id;
            public byte Owner;
            public float X, Z, Yaw;
        }

        /// <summary>快照里的香蕉（线上 10B：u8 id,owner + f32 x,z）。</summary>
        public struct SnapshotBanana
        {
            public byte Id;
            public byte Owner;
            public float X, Z;
        }

        /// <summary>12B 事件：u8 type,a,b,c + u16 seq + u32 tick + u8 slot + u8 pad(固定 0)。</summary>
        public struct TkEvent
        {
            public byte Type, A, B, C;
            public ushort Seq;
            public uint Tick;
            public byte Slot, Pad;
        }

        /// <summary>编码 16B 包头：magic(2) version(1) channel(1) seq(4) ack(4) token_hash(4)。</summary>
        public static byte[] EncodeHeader(byte channel, uint seq, uint ack, uint tokenHash)
        {
            var buf = new byte[HeaderSize];
            buf[0] = (byte)(Magic & 0xFF);
            buf[1] = (byte)((Magic >> 8) & 0xFF);
            buf[2] = Version;
            buf[3] = channel;
            PutU32(buf, 4, seq);
            PutU32(buf, 8, ack);
            PutU32(buf, 12, tokenHash);
            return buf;
        }

        /// <summary>解码包头；magic/version 不匹配或长度不足返回 false。</summary>
        public static bool DecodeHeader(byte[] data, out Header header)
        {
            if (data == null) { header = default; return false; }
            return DecodeHeader(data, 0, data.Length, out header);
        }

        public static bool DecodeHeader(byte[] data, int offset, int length, out Header header)
        {
            header = default;
            if (data == null || offset < 0 || length < HeaderSize || offset > data.Length - length) return false;
            ushort magic = (ushort)(data[offset] | (data[offset + 1] << 8));
            if (magic != Magic || data[offset + 2] != Version) return false;
            header.Channel = data[offset + 3];
            header.Seq = GetU32(data, offset + 4);
            header.Ack = GetU32(data, offset + 8);
            header.TokenHash = GetU32(data, offset + 12);
            return true;
        }

        /// <summary>编码 INPUT payload：u8 count, count×(u32 tick, i8 steer, u8 throttle, u8 brake, u8 buttons)。</summary>
        public static byte[] EncodeInput(uint[] ticks, sbyte[] steer, byte[] throttle, byte[] brake, byte[] buttons)
        {
            if (ticks == null) throw new ArgumentNullException(nameof(ticks));
            if (steer == null) throw new ArgumentNullException(nameof(steer));
            if (throttle == null) throw new ArgumentNullException(nameof(throttle));
            if (brake == null) throw new ArgumentNullException(nameof(brake));
            if (buttons == null) throw new ArgumentNullException(nameof(buttons));
            int count = ticks.Length;
            if (count > 255) throw new ArgumentException("input count must be <= 255");
            if (steer.Length != count || throttle.Length != count || brake.Length != count || buttons.Length != count)
                throw new ArgumentException("input arrays must have the same length");

            var buf = new byte[1 + count * InputWireSize];
            buf[0] = (byte)count;
            int p = 1;
            for (int i = 0; i < count; ++i)
            {
                PutU32(buf, p, ticks[i]); p += 4;
                buf[p++] = (byte)steer[i];
                buf[p++] = throttle[i];
                buf[p++] = brake[i];
                buf[p++] = buttons[i];
            }
            return buf;
        }

        /// <summary>解码 INPUT payload；格式非法返回 false。</summary>
        public static bool DecodeInput(byte[] data, int offset, int length,
            out uint[] ticks, out sbyte[] steer, out byte[] throttle, out byte[] brake, out byte[] buttons)
        {
            ticks = null;
            steer = null;
            throttle = null;
            brake = null;
            buttons = null;
            if (data == null || offset < 0 || length < 1 || offset > data.Length - length) return false;
            int count = data[offset];
            int need = 1 + count * InputWireSize;
            if (length < need) return false;

            ticks = new uint[count];
            steer = new sbyte[count];
            throttle = new byte[count];
            brake = new byte[count];
            buttons = new byte[count];
            int p = offset + 1;
            for (int i = 0; i < count; ++i)
            {
                ticks[i] = GetU32(data, p); p += 4;
                steer[i] = (sbyte)data[p++];
                throttle[i] = data[p++];
                brake[i] = data[p++];
                buttons[i] = data[p++];
            }
            return true;
        }

        /// <summary>编码 SNAPSHOT v3 payload：u32 tick, u8 n, n×KartState(31B), u16 box_mask, u8 n_missiles, n_missiles×14B, u8 n_bananas, n_bananas×10B。</summary>
        public static byte[] EncodeSnapshot(uint tick, KartState[] karts, ushort boxMask,
            SnapshotMissile[] missiles, SnapshotBanana[] bananas)
        {
            if (karts == null) throw new ArgumentNullException(nameof(karts));
            if (missiles == null) throw new ArgumentNullException(nameof(missiles));
            if (bananas == null) throw new ArgumentNullException(nameof(bananas));
            if (karts.Length > 255) throw new ArgumentException("kart count must be <= 255");
            if (missiles.Length > MaxMissiles) throw new ArgumentException("missile count must be <= " + MaxMissiles);
            if (bananas.Length > MaxBananas) throw new ArgumentException("banana count must be <= " + MaxBananas);
            int need = 5 + karts.Length * KartWireSize + 2 + 1 +
                       missiles.Length * MissileWireSize + 1 + bananas.Length * BananaWireSize;
            var buf = new byte[need];
            PutU32(buf, 0, tick);
            buf[4] = (byte)karts.Length;
            int p = 5;
            for (int i = 0; i < karts.Length; ++i)
            {
                var k = karts[i];
                buf[p++] = k.Id;
                PutF32(buf, p, k.X); p += 4;
                PutF32(buf, p, k.Y); p += 4;
                PutF32(buf, p, k.Z); p += 4;
                PutF32(buf, p, k.Yaw); p += 4;
                PutF32(buf, p, k.Speed); p += 4;
                PutU32(buf, p, k.LastInputTick); p += 4;
                buf[p++] = k.LapsDone;
                buf[p++] = k.Rank;
                buf[p++] = k.DriftState;
                buf[p++] = k.Flags;
                buf[p++] = k.DriftCharge;
                buf[p++] = k.Item;
            }
            PutU16(buf, p, boxMask); p += 2;
            buf[p++] = (byte)missiles.Length;
            for (int i = 0; i < missiles.Length; ++i)
            {
                var m = missiles[i];
                buf[p++] = m.Id;
                buf[p++] = m.Owner;
                PutF32(buf, p, m.X); p += 4;
                PutF32(buf, p, m.Z); p += 4;
                PutF32(buf, p, m.Yaw); p += 4;
            }
            buf[p++] = (byte)bananas.Length;
            for (int i = 0; i < bananas.Length; ++i)
            {
                var b = bananas[i];
                buf[p++] = b.Id;
                buf[p++] = b.Owner;
                PutF32(buf, p, b.X); p += 4;
                PutF32(buf, p, b.Z); p += 4;
            }
            return buf;
        }

        /// <summary>解码 SNAPSHOT v3 payload；格式非法返回 false。</summary>
        public static bool DecodeSnapshot(byte[] data, out uint tick, out KartState[] karts, out ushort boxMask,
            out SnapshotMissile[] missiles, out SnapshotBanana[] bananas)
        {
            tick = 0;
            karts = null;
            boxMask = 0;
            missiles = null;
            bananas = null;
            if (data == null) return false;
            return DecodeSnapshot(data, 0, data.Length, out tick, out karts, out boxMask, out missiles, out bananas);
        }

        public static bool DecodeSnapshot(byte[] data, int offset, int length, out uint tick, out KartState[] karts,
            out ushort boxMask, out SnapshotMissile[] missiles, out SnapshotBanana[] bananas)
        {
            tick = 0;
            karts = null;
            boxMask = 0;
            missiles = null;
            bananas = null;
            if (data == null || offset < 0 || length < 5 || offset > data.Length - length) return false;
            uint t = GetU32(data, offset);
            int n = data[offset + 4];
            int rel = 5 + n * KartWireSize;
            if (length < rel + 3) return false; // box_mask(2) + n_missiles(1)
            ushort mask = GetU16(data, offset + rel);
            int nMissiles = data[offset + rel + 2];
            if (nMissiles > MaxMissiles) return false;
            int relB = rel + 3 + nMissiles * MissileWireSize;
            if (length < relB + 1) return false; // n_bananas(1)
            int nBananas = data[offset + relB];
            if (nBananas > MaxBananas) return false;
            int need = relB + 1 + nBananas * BananaWireSize;
            if (length < need) return false;

            var outKarts = new KartState[n];
            int p = offset + 5;
            for (int i = 0; i < n; ++i)
            {
                KartState k;
                k.Id = data[p++];
                k.X = GetF32(data, p); p += 4;
                k.Y = GetF32(data, p); p += 4;
                k.Z = GetF32(data, p); p += 4;
                k.Yaw = GetF32(data, p); p += 4;
                k.Speed = GetF32(data, p); p += 4;
                k.LastInputTick = GetU32(data, p); p += 4;
                k.LapsDone = data[p++];
                k.Rank = data[p++];
                k.DriftState = data[p++];
                k.Flags = data[p++];
                k.DriftCharge = data[p++];
                k.Item = data[p++];
                outKarts[i] = k;
            }
            var outMissiles = new SnapshotMissile[nMissiles];
            p = offset + rel + 3;
            for (int i = 0; i < nMissiles; ++i)
            {
                SnapshotMissile m;
                m.Id = data[p++];
                m.Owner = data[p++];
                m.X = GetF32(data, p); p += 4;
                m.Z = GetF32(data, p); p += 4;
                m.Yaw = GetF32(data, p); p += 4;
                outMissiles[i] = m;
            }
            var outBananas = new SnapshotBanana[nBananas];
            p = offset + relB + 1;
            for (int i = 0; i < nBananas; ++i)
            {
                SnapshotBanana b;
                b.Id = data[p++];
                b.Owner = data[p++];
                b.X = GetF32(data, p); p += 4;
                b.Z = GetF32(data, p); p += 4;
                outBananas[i] = b;
            }
            tick = t;
            karts = outKarts;
            boxMask = mask;
            missiles = outMissiles;
            bananas = outBananas;
            return true;
        }

        // S2 兼容重载：UdpRt.cs 仍调用 2-out 签名，丢弃 v3 附加字段（Task 13 切换为 v3 签名后删除）
        public static bool DecodeSnapshot(byte[] data, out uint tick, out KartState[] karts)
        {
            return DecodeSnapshot(data, out tick, out karts, out _, out _, out _);
        }

        public static bool DecodeSnapshot(byte[] data, int offset, int length, out uint tick, out KartState[] karts)
        {
            return DecodeSnapshot(data, offset, length, out tick, out karts, out _, out _, out _);
        }

        /// <summary>编码 12B 事件包；pad 固定写 0。</summary>
        public static byte[] EncodeEvent(TkEvent ev)
        {
            var buf = new byte[EventWireSize];
            buf[0] = ev.Type;
            buf[1] = ev.A;
            buf[2] = ev.B;
            buf[3] = ev.C;
            PutU16(buf, 4, ev.Seq);
            PutU32(buf, 6, ev.Tick);
            buf[10] = ev.Slot;
            buf[11] = 0;
            return buf;
        }

        /// <summary>解码 12B 事件包；长度不足返回 false。</summary>
        public static bool DecodeEvent(byte[] data, out TkEvent ev)
        {
            ev = default;
            if (data == null) return false;
            return DecodeEvent(data, 0, data.Length, out ev);
        }

        public static bool DecodeEvent(byte[] data, int offset, int length, out TkEvent ev)
        {
            ev = default;
            if (data == null || offset < 0 || length < EventWireSize || offset > data.Length - length) return false;
            TkEvent e;
            e.Type = data[offset];
            e.A = data[offset + 1];
            e.B = data[offset + 2];
            e.C = data[offset + 3];
            e.Seq = GetU16(data, offset + 4);
            e.Tick = GetU32(data, offset + 6);
            e.Slot = data[offset + 10];
            e.Pad = data[offset + 11];
            ev = e;
            return true;
        }

        // ---------- 小端读写 ----------

        private static void PutU16(byte[] buf, int offset, ushort v)
        {
            buf[offset] = (byte)(v & 0xFF);
            buf[offset + 1] = (byte)((v >> 8) & 0xFF);
        }

        private static ushort GetU16(byte[] buf, int offset)
        {
            return (ushort)(buf[offset] | (buf[offset + 1] << 8));
        }

        private static void PutU32(byte[] buf, int offset, uint v)
        {
            buf[offset] = (byte)(v & 0xFF);
            buf[offset + 1] = (byte)((v >> 8) & 0xFF);
            buf[offset + 2] = (byte)((v >> 16) & 0xFF);
            buf[offset + 3] = (byte)((v >> 24) & 0xFF);
        }

        private static uint GetU32(byte[] buf, int offset)
        {
            return (uint)buf[offset]
                | ((uint)buf[offset + 1] << 8)
                | ((uint)buf[offset + 2] << 16)
                | ((uint)buf[offset + 3] << 24);
        }

        private static void PutF32(byte[] buf, int offset, float v)
        {
            byte[] b = BitConverter.GetBytes(v); // 目标平台均为小端
            buf[offset] = b[0];
            buf[offset + 1] = b[1];
            buf[offset + 2] = b[2];
            buf[offset + 3] = b[3];
        }

        private static float GetF32(byte[] buf, int offset)
        {
            return BitConverter.ToSingle(buf, offset); // 目标平台均为小端
        }
    }
}
