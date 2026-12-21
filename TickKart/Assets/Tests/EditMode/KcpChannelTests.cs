using System;
using System.Collections.Generic;
using NUnit.Framework;
using TickKart.Net;

namespace TickKart.Tests
{
    /// <summary>
    /// KcpChannel（simcore.dll tc_kcp_*）EditMode 回环测试：
    /// A/B 两通道同 conv，经固定种子 30% 丢包 + 0..100ms 随机延迟的虚拟链路，
    /// 以 10ms 步进驱动 Input/Update（虚拟时钟），验证双向各 50 条消息按序、
    /// 不重不漏送达，KCP 载荷 ≤480B，Close 幂等且关闭后调用安全。
    /// </summary>
    public class KcpChannelTests
    {
        private const uint Conv = 0xA1B2C3D4u;
        private const int MessageCount = 50;
        private const int StepMs = 10;
        private const int StartMs = 1000;
        private const double LossPct = 30.0;
        private const int MaxDelayMs = 100;
        private const int PacketLimit = 480;
        private const int MaxVirtualMs = 120000; // 最大 120s 虚拟时间，防死循环

        private sealed class LinkPacket
        {
            public int DueMs;
            public int Dst;
            public byte[] Bytes;
        }

        private sealed class VirtualLink
        {
            private readonly Random _rng = new Random(20261220);
            private readonly List<LinkPacket> _queue = new List<LinkPacket>();
            public int NowMs;
            public int MaxPayloadLen;
            public int Enqueued;
            public int Dropped;

            public void Send(int dst, byte[] bytes)
            {
                if (bytes == null || bytes.Length == 0) Assert.Fail("empty KCP packet");
                Enqueued++;
                if (bytes.Length > MaxPayloadLen) MaxPayloadLen = bytes.Length;
                if (_rng.NextDouble() * 100.0 < LossPct)
                {
                    Dropped++;
                    return;
                }
                int delay = _rng.Next(0, MaxDelayMs + 1);
                _queue.Add(new LinkPacket { DueMs = NowMs + delay, Dst = dst, Bytes = bytes });
            }

            public void DeliverDue(Action<int, byte[]> deliver)
            {
                for (int i = 0; i < _queue.Count;)
                {
                    if (_queue[i].DueMs <= NowMs)
                    {
                        LinkPacket p = _queue[i];
                        _queue.RemoveAt(i);
                        deliver(p.Dst, p.Bytes);
                    }
                    else
                    {
                        i++;
                    }
                }
            }
        }

        // 双向各 50 条：长度互不相同（1..300B，均单段不拆包）、内容含方向与下标且逐字节变化
        private static List<byte[]> MakeMessages(int dirTag)
        {
            var list = new List<byte[]>(MessageCount);
            for (int i = 0; i < MessageCount; i++)
            {
                int len = 1 + (i * 37 + dirTag * 11) % 300;
                var msg = new byte[len];
                for (int j = 0; j < len; j++)
                {
                    msg[j] = (byte)((i * 31 + j * 17 + dirTag * 53) & 0xFF);
                }
                list.Add(msg);
            }
            return list;
        }

        [Test]
        public void LoopbackDeliversAllMessagesInOrderUnderLossAndDelay()
        {
            var link = new VirtualLink();
            var a = new KcpChannel();
            var b = new KcpChannel();
            var recvA = new List<byte[]>();
            var recvB = new List<byte[]>();
            try
            {
                a.OnMessage += m => recvA.Add(m);
                b.OnMessage += m => recvB.Add(m);
                link.NowMs = StartMs;
                a.Open(Conv, pkt => link.Send(1, pkt));
                b.Open(Conv, pkt => link.Send(0, pkt));
                Assert.IsTrue(a.IsOpen, "KcpChannel A open failed: " + a.LastError);
                Assert.IsTrue(b.IsOpen, "KcpChannel B open failed: " + b.LastError);

                List<byte[]> msgA = MakeMessages(1);
                List<byte[]> msgB = MakeMessages(2);
                for (int i = 0; i < MessageCount; i++)
                {
                    Assert.IsTrue(a.Send(msgA[i]), "A send " + i);
                    Assert.IsTrue(b.Send(msgB[i]), "B send " + i);
                }

                int elapsedMs = 0;
                bool done = false;
                for (int nowMs = StartMs; nowMs <= StartMs + MaxVirtualMs; nowMs += StepMs)
                {
                    link.NowMs = nowMs;
                    elapsedMs = nowMs - StartMs;
                    link.DeliverDue((dst, pkt) => (dst == 0 ? a : b).Input(pkt));
                    a.Update(nowMs / 1000.0);
                    b.Update(nowMs / 1000.0);
                    if (recvA.Count >= MessageCount && recvB.Count >= MessageCount)
                    {
                        done = true;
                        break;
                    }
                }
                Assert.IsTrue(done,
                    $"KcpChannel loopback timed out after {elapsedMs}ms virtual: recvA={recvA.Count} recvB={recvB.Count} dropped={link.Dropped}");
                Assert.AreEqual(MessageCount, recvA.Count, "A message count");
                Assert.AreEqual(MessageCount, recvB.Count, "B message count");
                for (int i = 0; i < MessageCount; i++)
                {
                    Assert.AreEqual(msgB[i], recvA[i], "B->A message " + i + " mismatch");
                    Assert.AreEqual(msgA[i], recvB[i], "A->B message " + i + " mismatch");
                }
                Assert.LessOrEqual(link.MaxPayloadLen, PacketLimit,
                    "KCP payload must be <= 480B; max=" + link.MaxPayloadLen);
                Assert.Greater(link.Dropped, 0, "simulated link should drop packets at 30% loss");
            }
            finally
            {
                a.Close();
                b.Close();
            }
        }

        [Test]
        public void CloseIsIdempotentAndPostCloseCallsAreSafe()
        {
            var ch = new KcpChannel();
            int sent = 0;
            ch.OnMessage += _ => Assert.Fail("unexpected OnMessage");
            ch.Open(Conv, _ => sent++);
            Assert.IsTrue(ch.IsOpen, "KcpChannel open failed: " + ch.LastError);
            Assert.IsTrue(ch.Send(new byte[] { 1, 2, 3, 4 }));

            ch.Close();
            ch.Close();
            ch.Dispose();
            Assert.IsFalse(ch.IsOpen);
            Assert.IsFalse(ch.Send(new byte[] { 1 }));
            ch.Input(new byte[] { 0, 1, 2 });
            ch.Input(null);
            ch.Update(1.0);
            ch.Update(2.0);
            Assert.AreEqual(0, sent);

            // 同一实例可重新 Open 继续使用
            ch.Open(Conv, _ => { });
            Assert.IsTrue(ch.IsOpen, "reopen failed: " + ch.LastError);
            ch.Close();
        }
    }
}
