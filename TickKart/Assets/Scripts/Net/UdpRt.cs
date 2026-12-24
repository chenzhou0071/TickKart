using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using TickKart.Game;

namespace TickKart.Net
{
    /// <summary>
    /// UDP 实时面（服务器 9002）：HELLO 绑定 token_hash / 30Hz INPUT（最近 5 帧冗余）/
    /// 收 SNAPSHOT 并回调。包格式与服务器 udp_rt.lua 一致：
    /// 16B 小端包头（magic/ver/ch/seq/ack/token_hash）+ ch=0 payload（type + body）。
    /// 主线程调用 Poll 驱动；可挂 NetSimulator 做发送侧弱网模拟。
    /// </summary>
    public sealed class UdpRt : IDisposable
    {
        public const int RedundantFrames = 5;
        private const int SentRing = 256;

        private Socket _sock;
        private uint _tokenHash;
        private uint _seqOut; // 上行包序号：HELLO=0，之后从 1 递增

        public string LastError { get; private set; }
        public bool IsOpen => _sock != null;
        /// <summary>上行包序号（最近一次发送的包 seq：HELLO=0，之后 INPUT/KCP 包自增；统计用）。</summary>
        public uint TxSeq => _seqOut;
        /// <summary>服务器最近在快照包头 ack 中确认收到的上行 seq（0=尚未确认；Open 复位）。</summary>
        public uint LastAckedSeq { get; private set; }
        /// <summary>最近收到的快照包 seq（用于回填到 INPUT/KCP 包的 ack 字段）。</summary>
        public uint LastServerSeq { get; private set; }
        /// <summary>RTT 估计（秒），由服务器快照包头 ack 匹配本地发送时刻得到。</summary>
        public float RttSec { get; private set; }
        public float LastRttMs => RttSec * 1000f;

        public NetSimulator Simulator;

        public long TxPackets { get; private set; }
        public long RxSnapshots { get; private set; }
        public long RxKcp { get; private set; }
        public long RxBad { get; private set; }

        /// <summary>快照回调（主线程，v3）：tick, karts, boxMask, missiles, bananas, 本地到达时刻(秒), 包 seq, 包 ack。</summary>
        public event Action<uint, Protocol.KartState[], ushort, Protocol.SnapshotMissile[], Protocol.SnapshotBanana[], double, uint, uint> OnSnapshot;

        /// <summary>ch=1 KCP 负载回调（主线程）：直接转发给 KcpChannel.Input。</summary>
        public event Action<byte[]> OnKcpPacket;

        private readonly double[] _sentAt = new double[SentRing];
        private readonly uint[] _sentSeq = new uint[SentRing];
        private readonly byte[] _recvBuf = new byte[2048];
        private readonly List<byte[]> _drain = new List<byte[]>(64);

        private struct PendingSnapshot
        {
            public uint Tick;
            public Protocol.KartState[] Karts;
            public ushort BoxMask;
            public Protocol.SnapshotMissile[] Missiles;
            public Protocol.SnapshotBanana[] Bananas;
            public uint Seq;
            public uint Ack;
        }

        private readonly List<PendingSnapshot> _snapBatch = new List<PendingSnapshot>(64);
        private const double SnapshotPeriod = 1.0 / 30.0;
        private const double MaxRttSample = 1.0;

        public bool Open(string host, int port, uint tokenHash)
        {
            Close();
            _tokenHash = tokenHash;
            _seqOut = 0;
            LastAckedSeq = 0;
            LastServerSeq = 0;
            RttSec = 0f;
            Array.Clear(_sentSeq, 0, _sentSeq.Length);
            Array.Clear(_sentAt, 0, _sentAt.Length);
            try
            {
                IPAddress addr;
                if (!IPAddress.TryParse(host, out addr))
                {
                    IPAddress[] addrs = Dns.GetHostAddresses(host);
                    if (addrs == null || addrs.Length == 0) throw new Exception("cannot resolve " + host);
                    addr = addrs[0];
                }
                _sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp)
                {
                    Blocking = false,
                    SendBufferSize = 64 * 1024,
                    ReceiveBufferSize = 64 * 1024,
                };
                _sock.Bind(new IPEndPoint(IPAddress.Any, 0));
                _sock.Connect(new IPEndPoint(addr, port));
                SendHello(); // 绑定 token_hash；服务端收到 HELLO 即建/复用 KCP 会话
                return true;
            }
            catch (Exception e)
            {
                LastError = $"{host}:{port} {e.Message}";
                Close();
                return false;
            }
        }

        /// <summary>HELLO：seq=0，绑定 token_hash → 本机 UDP 地址。</summary>
        public void SendHello()
        {
            if (_sock == null) return;
            byte[] hdr = Protocol.EncodeHeader(Protocol.ChUnreliable, 0, LastServerSeq, _tokenHash);
            var pkt = new byte[hdr.Length + 1];
            Buffer.BlockCopy(hdr, 0, pkt, 0, hdr.Length);
            pkt[hdr.Length] = Protocol.MsgHello;
            SendRaw(pkt, 0.0, false);
        }

        /// <summary>
        /// 发送一包 INPUT：body 为最近 ≤5 帧（旧→新，最后一帧为最新），seq 自增。
        /// 服务器只收 seq 不回退的包，并按每帧 tick 调度写入每槽 64 帧输入环、逐帧消费
        /// （不是仅按最后一帧直接覆盖）。
        /// </summary>
        public void SendInput(double nowSec, uint[] ticks, sbyte[] steer, byte[] throttle, byte[] brake, byte[] buttons)
        {
            if (_sock == null) return;
            byte[] body = Protocol.EncodeInput(ticks, steer, throttle, brake, buttons);
            uint seq = ++_seqOut;
            byte[] hdr = Protocol.EncodeHeader(Protocol.ChUnreliable, seq, LastServerSeq, _tokenHash);
            var pkt = new byte[hdr.Length + 1 + body.Length];
            Buffer.BlockCopy(hdr, 0, pkt, 0, hdr.Length);
            pkt[hdr.Length] = Protocol.MsgInput;
            Buffer.BlockCopy(body, 0, pkt, hdr.Length + 1, body.Length);
            int slot = (int)(seq % SentRing);
            _sentSeq[slot] = seq;
            _sentAt[slot] = nowSec;
            SendRaw(pkt, nowSec, true);
        }

        private void SendRaw(byte[] pkt, double nowSec, bool countTx)
        {
            if (countTx) TxPackets++;
            if (Simulator != null && (Simulator.DelayMs > 0 || Simulator.LossPct > 0f))
            {
                Simulator.Enqueue(pkt, nowSec);
                return;
            }
            SendSocket(pkt);
        }

        private void SendSocket(byte[] pkt)
        {
            try
            {
                _sock.Send(pkt);
            }
            catch (SocketException) { /* WouldBlock / ICMP reset：丢弃本次发送 */ }
            catch (ObjectDisposedException) { }
        }

        /// <summary>发送一个 KCP 包（ch=1）：16B 头 + payload，经弱网模拟与 Tx 计数；总长 >512 丢弃并告警。</summary>
        public void SendKcp(byte[] kcpPacket, double nowSec)
        {
            if (_sock == null || kcpPacket == null || kcpPacket.Length == 0) return;
            byte[] hdr = Protocol.EncodeHeader(Protocol.ChKcp, ++_seqOut, LastServerSeq, _tokenHash);
            int total = hdr.Length + kcpPacket.Length;
            if (total > 512)
            {
                UnityEngine.Debug.LogWarning($"[TK] SendKcp oversize {total}B dropped");
                return;
            }
            var pkt = new byte[total];
            Buffer.BlockCopy(hdr, 0, pkt, 0, hdr.Length);
            Buffer.BlockCopy(kcpPacket, 0, pkt, hdr.Length, kcpPacket.Length);
            SendRaw(pkt, nowSec, true);
        }

        /// <summary>主线程每帧调用：释放模拟器到期的包 + 非阻塞收包并解析 SNAPSHOT。</summary>
        public void Poll(double nowSec)
        {
            if (_sock == null) return;
            if (Simulator != null && Simulator.QueuedCount > 0)
            {
                _drain.Clear();
                if (Simulator.Drain(nowSec, _drain) > 0)
                {
                    for (int i = 0; i < _drain.Count; i++) SendSocket(_drain[i]);
                }
            }

            for (int guard = 0; guard < 256; guard++)
            {
                int n;
                try
                {
                    n = _sock.Receive(_recvBuf);
                }
                catch (SocketException e)
                {
                    if (e.SocketErrorCode == SocketError.WouldBlock) break;
                    if (e.SocketErrorCode == SocketError.ConnectionReset) continue; // 对端端口不可达的 ICMP 提示
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                if (n < Protocol.HeaderSize + 1) { RxBad++; continue; }

                Protocol.Header h;
                if (!Protocol.DecodeHeader(_recvBuf, 0, n, out h) || h.TokenHash != _tokenHash) { RxBad++; continue; }
                if (h.Channel == Protocol.ChKcp)
                {
                    var payload = new byte[n - Protocol.HeaderSize];
                    Buffer.BlockCopy(_recvBuf, Protocol.HeaderSize, payload, 0, payload.Length);
                    RxKcp++;
                    OnKcpPacket?.Invoke(payload);
                    continue;
                }
                if (h.Channel != Protocol.ChUnreliable) { RxBad++; continue; }
                byte msgType = _recvBuf[Protocol.HeaderSize];
                if (msgType != Protocol.MsgSnapshot) continue;

                uint tick;
                Protocol.KartState[] karts;
                ushort boxMask;
                Protocol.SnapshotMissile[] missiles;
                Protocol.SnapshotBanana[] bananas;
                if (!Protocol.DecodeSnapshot(_recvBuf, Protocol.HeaderSize + 1, n - Protocol.HeaderSize - 1,
                    out tick, out karts, out boxMask, out missiles, out bananas))
                {
                    RxBad++;
                    continue;
                }
                RxSnapshots++;
                LastServerSeq = h.Seq;
                _snapBatch.Add(new PendingSnapshot
                {
                    Tick = tick, Karts = karts, BoxMask = boxMask, Missiles = missiles, Bananas = bananas,
                    Seq = h.Seq, Ack = h.Ack,
                });
            }

            if (_snapBatch.Count == 0) return;

            // 主线程卡顿后可能一次收到多帧积压：它们实际按 33ms 间隔到达。
            // 以最新帧为基准按 tick 差回推到达时刻，避免同一 localNow 把服务器时间 offset 带偏。
            uint newestTick = _snapBatch[0].Tick;
            uint newestAck = _snapBatch[0].Ack;
            for (int i = 1; i < _snapBatch.Count; i++)
            {
                if (_snapBatch[i].Tick > newestTick)
                {
                    newestTick = _snapBatch[i].Tick;
                    newestAck = _snapBatch[i].Ack;
                }
            }

            // 只用最新帧的 ack 估 RTT（服务器回包包头的 ack = 最近一次收到的上行 seq）
            if (newestAck != 0)
            {
                LastAckedSeq = newestAck;
                int slot = (int)(newestAck % SentRing);
                if (_sentSeq[slot] == newestAck && _sentAt[slot] > 0.0)
                {
                    double sample = nowSec - _sentAt[slot];
                    if (sample >= 0.0 && sample < MaxRttSample)
                    {
                        RttSec = RttSec <= 0f ? (float)sample : RttSec + 0.2f * ((float)sample - RttSec);
                    }
                }
            }

            for (int i = 0; i < _snapBatch.Count; i++)
            {
                PendingSnapshot s = _snapBatch[i];
                double arrival = nowSec - (double)(newestTick - s.Tick) * SnapshotPeriod;
                OnSnapshot?.Invoke(s.Tick, s.Karts, s.BoxMask, s.Missiles, s.Bananas, arrival, s.Seq, s.Ack);
            }
            _snapBatch.Clear();
        }

        public void Close()
        {
            _snapBatch.Clear();
            if (_sock != null)
            {
                try { _sock.Close(); } catch { }
                _sock = null;
            }
            Simulator?.Clear();
        }

        public void Dispose()
        {
            Close();
        }
    }
}
