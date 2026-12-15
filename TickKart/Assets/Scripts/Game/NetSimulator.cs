using System;
using System.Collections.Generic;

namespace TickKart.Game
{
    /// <summary>
    /// 本机弱网模拟（发送侧）：固定延迟排队 + 概率丢包，用于 S1 验收演示（delay 100ms / loss 2%）。
    /// 由 UdpRt 在主线程 Poll 时驱动；RNG 固定种子，行为可复现。
    /// </summary>
    public sealed class NetSimulator
    {
        public int DelayMs;
        /// <summary>丢包百分比：2 表示 2%。</summary>
        public float LossPct;

        private struct Entry
        {
            public double Due;
            public byte[] Pkt;
        }

        private readonly Random _rng = new Random(12345);
        private readonly List<Entry> _queue = new List<Entry>(64);

        public long Enqueued { get; private set; }
        public long Dropped { get; private set; }
        public long Released { get; private set; }
        public int QueuedCount => _queue.Count;

        public void Enqueue(byte[] pkt, double nowSec)
        {
            Enqueued++;
            if (LossPct > 0f && _rng.NextDouble() * 100.0 < LossPct)
            {
                Dropped++;
                return;
            }
            _queue.Add(new Entry { Due = nowSec + DelayMs / 1000.0, Pkt = pkt });
        }

        /// <summary>把到期的包按入队顺序追加到 outPkts，返回本次释放的数量。</summary>
        public int Drain(double nowSec, List<byte[]> outPkts)
        {
            int n = 0;
            for (int i = 0; i < _queue.Count;)
            {
                if (_queue[i].Due <= nowSec)
                {
                    outPkts.Add(_queue[i].Pkt);
                    _queue.RemoveAt(i);
                    n++;
                }
                else
                {
                    i++;
                }
            }
            Released += n;
            return n;
        }

        public void Clear()
        {
            _queue.Clear();
        }
    }
}
