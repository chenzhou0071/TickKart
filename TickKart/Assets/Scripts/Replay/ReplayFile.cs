using System;
using System.IO;
using System.Text;
using TickKart.Net;

namespace TickKart.Replay
{
    /// <summary>名册条目：slot 0 基 + 动物名/玩家昵称（UTF-8 解码后的字符串）。</summary>
    public sealed class RosterEntry
    {
        public byte Slot;
        public string Animal = "";
        public string Name = "";
    }

    /// <summary>ReadMeta 返回的只读元数据快照（字段独立于 ReplayFile 实例，Roster 为副本）。</summary>
    public sealed class ReplayMeta
    {
        public int Version, HeaderSize, TickHz, NKarts, TotalLaps, Reserved;
        public uint StartTick;
        public ulong TrackHash, Seed;
        public int TimeoutS;
        public string TrackId = "", RoomKey = "";
        public RosterEntry[] Roster = new RosterEntry[0];
        public int FrameCount, EventCount;
        public uint EndTick;
        public int Size;
        public int DurationMs;
    }

    /// <summary>
    /// 回放文件格式 v1（.tkr）解析/校验/元数据（与 shared/replay_format.md、simcore/src/replay.cpp、
    /// server/service/rules/replay.lua 逐字节一致；纯 C#，不依赖 UnityEngine）。
    /// 布局：38B 固定头 + 变长头（track_id/room_key/roster）+ 帧区（u16 len + v4 快照 payload）
    /// + 事件区（event_count × 12B）+ 16B Footer。
    /// </summary>
    public sealed class ReplayFile
    {
        public const string Magic = "TKR1";
        public const string FooterMagic = "TKRE";
        public const int FormatVersion = 1;
        public const int HeaderFixedSize = 38;
        public const int FooterSize = 16;
        public const int EventWireSize = 12;
        // 注意：解析出的 tick_hz 存在实例字段 TickHz（Task 5 播放时间轴以 file.TickHz 使用），
        // 不能与同名常量并存（CS0102），固定合法值用私有常量。
        private const int ExpectedTickHz = 30;
        private const int MaxKarts = 4;
        private const int MaxAnimalLen = 32;
        private const int MaxNameLen = 64;
        private const int MinFrameWireSize = 2 + 9 + Protocol.KartWireSize; // 2B 长度 + 最小 payload(9+31*1)=42

        public byte[] Raw;
        public int Version, HeaderSize, TickHz, NKarts, TotalLaps, Reserved;
        public uint StartTick;
        public ulong TrackHash, Seed;
        public int TimeoutS;
        public string TrackId, RoomKey;
        public RosterEntry[] Roster;
        public int FrameCount, EventCount;
        public uint EndTick;
        public int Size;
        public int[] FrameOffset, FrameLen;
        public uint[] FrameTick;
        public Protocol.TkEvent[] Events;

        /// <summary>含首尾帧的时长（+1 帧）；播放时间轴用 ReplayPlayback.Duration=(FrameCount-1)/TickHz。</summary>
        public float DurationSec => (float)((long)EndTick - StartTick + 1) / TickHz;
        public int DurationMs => (int)(((long)EndTick - StartTick + 1) * 1000.0 / TickHz + 0.5);

        /// <summary>
        /// 完整解析并校验 .tkr（shared/replay_format.md §6 九步）。失败返回 false、file=null、error 非空，
        /// 绝不抛异常（顶层 try/catch 兜底）。
        /// </summary>
        public static bool Parse(byte[] data, out ReplayFile file, out string error)
        {
            file = null;
            error = null;
            try
            {
                if (data == null) { error = "data is null"; return false; }
                int len = data.Length;
                if (len < HeaderFixedSize + FooterSize) { error = "too short"; return false; }
                if (data[0] != 'T' || data[1] != 'K' || data[2] != 'R' || data[3] != '1') { error = "bad magic"; return false; }
                int version = GetU16(data, 4);
                if (version != FormatVersion) { error = "bad version"; return false; }
                int headerSize = GetU16(data, 6);
                if (headerSize < HeaderFixedSize || headerSize > len - FooterSize) { error = "bad header_size"; return false; }

                int tickHz = data[8];
                int nKarts = data[9];
                int totalLaps = data[10];
                int reserved = data[11];
                uint startTick = GetU32(data, 12);
                ulong trackHash = GetU64(data, 16);
                ulong seed = GetU64(data, 24);
                int timeoutS = GetU16(data, 32);
                int trackIdLen = GetU16(data, 34);
                int roomKeyLen = GetU16(data, 36);

                if (nKarts < 1 || nKarts > MaxKarts) { error = "bad n_karts"; return false; }
                if (trackIdLen < 1) { error = "bad track_id_len"; return false; }
                if (headerSize - HeaderFixedSize < trackIdLen + roomKeyLen) { error = "var header overflow"; return false; }

                int pos = HeaderFixedSize;
                string trackId = Encoding.UTF8.GetString(data, pos, trackIdLen);
                pos += trackIdLen;
                string roomKey = Encoding.UTF8.GetString(data, pos, roomKeyLen);
                pos += roomKeyLen;

                var roster = new RosterEntry[nKarts];
                for (int i = 0; i < nKarts; ++i)
                {
                    if (pos + 1 > headerSize) { error = "roster overflow"; return false; }
                    int animalLen = data[pos++];
                    if (animalLen < 1 || animalLen > MaxAnimalLen) { error = "bad animal_len"; return false; }
                    if (pos + animalLen > headerSize) { error = "roster animal overflow"; return false; }
                    string animal = Encoding.UTF8.GetString(data, pos, animalLen);
                    pos += animalLen;
                    if (pos + 2 > headerSize) { error = "roster overflow"; return false; }
                    int nameLen = GetU16(data, pos);
                    pos += 2;
                    if (nameLen > MaxNameLen) { error = "bad name_len"; return false; }
                    if (pos + nameLen > headerSize) { error = "roster name overflow"; return false; }
                    string name = Encoding.UTF8.GetString(data, pos, nameLen);
                    pos += nameLen;
                    roster[i] = new RosterEntry { Slot = (byte)i, Animal = animal, Name = name };
                }
                if (pos != headerSize) { error = "roster end != header_size"; return false; }

                // Footer（末尾 16B）
                int footerOff = len - FooterSize;
                if (data[footerOff + 12] != 'T' || data[footerOff + 13] != 'K'
                    || data[footerOff + 14] != 'R' || data[footerOff + 15] != 'E')
                { error = "bad footer magic"; return false; }
                uint frameCount = GetU32(data, footerOff);
                uint eventCount = GetU32(data, footerOff + 4);
                uint endTick = GetU32(data, footerOff + 8);
                if (frameCount < 1) { error = "frame_count == 0"; return false; }
                if (endTick < startTick) { error = "end_tick < start_tick"; return false; }
                if (tickHz != ExpectedTickHz) { error = "bad tick_hz"; return false; }
                if (totalLaps < 1) { error = "bad total_laps"; return false; }
                long endExpect = (long)startTick + frameCount - 1;
                if (endExpect > 0xFFFFFFFFL || (uint)endExpect != endTick) { error = "end_tick mismatch"; return false; }

                long regionEnd = (long)len - FooterSize - (long)eventCount * EventWireSize;
                if (regionEnd < headerSize) { error = "event region overflow"; return false; }
                // 防 OOM：最小帧 = 2 + 9 + 31×1 = 42 字节
                if ((long)frameCount > (regionEnd - headerSize) / MinFrameWireSize) { error = "frame_count too large"; return false; }

                int fc = (int)frameCount;
                int ec = (int)eventCount;
                var frameOffset = new int[fc];
                var frameLen = new int[fc];
                long p = headerSize;
                for (int i = 0; i < fc; ++i)
                {
                    if (p + 2 > regionEnd) { error = "frame length truncated"; return false; }
                    int plen = GetU16(data, (int)p);
                    p += 2;
                    if (p + plen > regionEnd) { error = "frame payload overflow"; return false; }
                    frameOffset[i] = (int)p;
                    frameLen[i] = plen;
                    p += plen;
                }
                if (p != regionEnd) { error = "frame region end mismatch"; return false; }

                var frameTick = new uint[fc];
                for (int i = 0; i < fc; ++i)
                {
                    int off = frameOffset[i];
                    int plen = frameLen[i];
                    if (plen < 5) { error = "frame payload too short"; return false; }
                    int n = data[off + 4];
                    long rel = 5L + (long)n * Protocol.KartWireSize;
                    if (rel + 3 > plen) { error = "frame payload overflow"; return false; }
                    int nm = data[off + (int)rel + 2];
                    if (nm > Protocol.MaxMissiles) { error = "bad n_missiles"; return false; }
                    long relB = rel + 3 + (long)nm * Protocol.MissileWireSize;
                    if (relB + 1 > plen) { error = "frame payload overflow"; return false; }
                    int nb = data[off + (int)relB];
                    if (nb > Protocol.MaxBananas) { error = "bad n_bananas"; return false; }
                    long need = relB + 1 + (long)nb * Protocol.BananaWireSize; // 9 + 31n + 14nm + 10nb
                    if (plen != need) { error = "payload_len != need"; return false; }
                    if (n != nKarts) { error = "payload n != n_karts"; return false; }
                    uint payloadTick = GetU32(data, off);
                    long expectTick = (long)startTick + i;
                    if (expectTick > 0xFFFFFFFFL || payloadTick != (uint)expectTick) { error = "frame tick mismatch"; return false; }
                    if (!Protocol.DecodeSnapshot(data, off, plen, out uint decTick, out _, out _, out _, out _))
                    { error = "bad snapshot payload"; return false; }
                    if (decTick != payloadTick) { error = "snapshot tick mismatch"; return false; }
                    frameTick[i] = decTick;
                }
                if (frameTick[0] != startTick) { error = "first frame tick != start_tick"; return false; }
                if (frameTick[fc - 1] != endTick) { error = "last frame tick != end_tick"; return false; }

                // 事件区
                int evOff = (int)regionEnd;
                var events = new Protocol.TkEvent[ec];
                for (int j = 0; j < ec; ++j)
                {
                    if (!Protocol.DecodeEvent(data, evOff + j * EventWireSize, EventWireSize, out Protocol.TkEvent ev))
                    { error = "bad event"; return false; }
                    events[j] = ev;
                }

                file = new ReplayFile
                {
                    Raw = data,
                    Version = version,
                    HeaderSize = headerSize,
                    TickHz = tickHz,
                    NKarts = nKarts,
                    TotalLaps = totalLaps,
                    Reserved = reserved,
                    StartTick = startTick,
                    TrackHash = trackHash,
                    Seed = seed,
                    TimeoutS = timeoutS,
                    TrackId = trackId,
                    RoomKey = roomKey,
                    Roster = roster,
                    FrameCount = fc,
                    EventCount = ec,
                    EndTick = endTick,
                    Size = len,
                    FrameOffset = frameOffset,
                    FrameLen = frameLen,
                    FrameTick = frameTick,
                    Events = events,
                };
                return true;
            }
            catch (Exception ex)
            {
                file = null;
                error = "parse error: " + ex.Message;
                return false;
            }
        }

        /// <summary>取第 index 帧（0 基）并复用 Protocol.DecodeSnapshot 解码；越界/解码失败返回 false 且出参置默认。</summary>
        public bool TryGetFrame(int index, out uint tick, out Protocol.KartState[] karts, out ushort boxMask,
            out Protocol.SnapshotMissile[] missiles, out Protocol.SnapshotBanana[] bananas)
        {
            tick = 0;
            karts = null;
            boxMask = 0;
            missiles = null;
            bananas = null;
            if (index < 0 || index >= FrameCount) return false;
            if (!Protocol.DecodeSnapshot(Raw, FrameOffset[index], FrameLen[index],
                out tick, out karts, out boxMask, out missiles, out bananas))
            {
                tick = 0;
                karts = null;
                boxMask = 0;
                missiles = null;
                bananas = null;
                return false;
            }
            return true;
        }

        /// <summary>读取文件并返回元数据（完整 Parse 校验；文件不存在/IO 异常/解析失败返回 false 不抛异常）。</summary>
        public static bool ReadMeta(string path, out ReplayMeta meta, out string error)
        {
            meta = null;
            error = null;
            if (string.IsNullOrEmpty(path)) { error = "path is empty"; return false; }
            try
            {
                if (!File.Exists(path)) { error = "file not found"; return false; }
                byte[] data = File.ReadAllBytes(path);
                if (!Parse(data, out ReplayFile file, out error))
                {
                    if (string.IsNullOrEmpty(error)) error = "invalid replay";
                    meta = null;
                    return false;
                }
                var copy = new RosterEntry[file.Roster.Length];
                for (int i = 0; i < copy.Length; ++i)
                {
                    RosterEntry r = file.Roster[i];
                    copy[i] = new RosterEntry { Slot = r.Slot, Animal = r.Animal, Name = r.Name };
                }
                meta = new ReplayMeta
                {
                    Version = file.Version,
                    HeaderSize = file.HeaderSize,
                    TickHz = file.TickHz,
                    NKarts = file.NKarts,
                    TotalLaps = file.TotalLaps,
                    Reserved = file.Reserved,
                    StartTick = file.StartTick,
                    TrackHash = file.TrackHash,
                    Seed = file.Seed,
                    TimeoutS = file.TimeoutS,
                    TrackId = file.TrackId,
                    RoomKey = file.RoomKey,
                    Roster = copy,
                    FrameCount = file.FrameCount,
                    EventCount = file.EventCount,
                    EndTick = file.EndTick,
                    Size = data.Length,
                    DurationMs = file.DurationMs,
                };
                error = null;
                return true;
            }
            catch (Exception ex)
            {
                meta = null;
                error = "read meta failed: " + ex.Message;
                return false;
            }
        }

        /// <summary>FNV-1a 64（赛道 blob 指纹）：offset basis 0xcbf29ce484222325、prime 0x100000001b3；null 视为空串。</summary>
        public static ulong ComputeTrackHash(byte[] blob)
        {
            ulong h = 14695981039346656037UL;
            if (blob == null) return h;
            unchecked
            {
                for (int i = 0; i < blob.Length; ++i)
                {
                    h ^= blob[i];
                    h *= 1099511628211UL;
                }
            }
            return h;
        }

        // ---------- 小端读取 ----------

        private static int GetU16(byte[] buf, int offset)
        {
            return buf[offset] | (buf[offset + 1] << 8);
        }

        private static uint GetU32(byte[] buf, int offset)
        {
            return (uint)buf[offset]
                | ((uint)buf[offset + 1] << 8)
                | ((uint)buf[offset + 2] << 16)
                | ((uint)buf[offset + 3] << 24);
        }

        private static ulong GetU64(byte[] buf, int offset)
        {
            return (ulong)buf[offset]
                | ((ulong)buf[offset + 1] << 8)
                | ((ulong)buf[offset + 2] << 16)
                | ((ulong)buf[offset + 3] << 24)
                | ((ulong)buf[offset + 4] << 32)
                | ((ulong)buf[offset + 5] << 40)
                | ((ulong)buf[offset + 6] << 48)
                | ((ulong)buf[offset + 7] << 56);
        }
    }
}
