using System;
using System.Collections.Generic;
using TickKart.Interp;
using TickKart.Net;

namespace TickKart.Replay
{
    /// <summary>
    /// 回放播放时间轴（纯逻辑，不依赖 UnityEngine）：虚拟播放头 Time 驱动 SnapshotBuffer 插值采样、
    /// 按需推帧、事件游标消费；供 NetworkRunner.UpdateReplay 驱动车模型/道具/HUD/小地图。
    /// 与 ReplayFile.DurationSec（含 +1 帧）不同，播放时间轴 Duration = (FrameCount-1)/TickHz（首帧时刻 0 → 末帧时刻 Duration）。
    /// </summary>
    public sealed class ReplayPlayback
    {
        private readonly SnapshotBuffer _buf;
        private int _lastPushedIndex;
        private int _nextEvent;

        public ReplayFile File { get; }
        public float Time { get; private set; }
        public bool Playing { get; set; }
        public int Speed { get; private set; }
        /// <summary>播放时间轴总时长：首帧 0 → 末帧 (FrameCount-1)/TickHz。</summary>
        public float Duration => (File.FrameCount - 1) / (float)File.TickHz;
        public double MaxExtrapolate { get; set; }

        /// <summary>虚拟服务器时间（秒）= StartTick/TickHz + Time（与实时快照 ServerTime = tick/TickHz 同口径）。</summary>
        public double VirtualServerTime => File.StartTick / (double)File.TickHz + Time;

        /// <summary>当前基帧下标 floor(Time*TickHz)，钳制 [0, FrameCount-1]（离散实体/基帧 tick 用这一帧）。</summary>
        public int BaseFrameIndex
        {
            get
            {
                int last = File.FrameCount - 1;
                if (last <= 0) return 0;
                if (Time >= Duration) return last;
                int idx = (int)Math.Floor((double)Time * File.TickHz);
                if (idx < 0) return 0;
                return idx > last ? last : idx;
            }
        }

        public ReplayPlayback(ReplayFile file)
        {
            if (file == null) throw new ArgumentNullException(nameof(file));
            File = file;
            Playing = true;
            Speed = 1;
            Time = 0f;
            MaxExtrapolate = SnapshotBuffer.MaxExtrapolateSec;
            _buf = new SnapshotBuffer();
            _lastPushedIndex = -1;
            _nextEvent = 0;
            EnsureBuffered(); // 推入帧 0..min(FrameCount-1, 2)
        }

        /// <summary>播放头前进 dt 秒：dt<=0 或暂停时不动；否则 Time += dt*Speed，到末尾 Time=Duration 并自动暂停。</summary>
        public void Advance(float dt)
        {
            if (!(dt > 0f)) return;
            if (!Playing) return;
            Time += dt * Speed;
            if (Time >= Duration)
            {
                Time = Duration;
                Playing = false;
            }
            EnsureBuffered();
        }

        /// <summary>
        /// 跳到 sec 秒（NaN/负数按 0、超界钳到 Duration）：清空缓冲并推入目标帧前 1 帧到 +2 帧重建插值；
        /// 事件游标重定位为第一条 tick/TickHz > VirtualServerTime 的事件（历史不补发）；保持 Playing/Speed。
        /// </summary>
        public void Seek(float sec)
        {
            if (float.IsNaN(sec) || sec < 0f) sec = 0f;
            if (sec > Duration) sec = Duration;
            Time = sec;
            _buf.Clear();
            _lastPushedIndex = -1;
            int baseIdx = BaseFrameIndex;
            int first = Math.Max(0, baseIdx - 1);
            int end = Math.Min(File.FrameCount - 1, baseIdx + 2);
            for (int i = first; i <= end; ++i)
            {
                if (!File.TryGetFrame(i, out uint tick, out Protocol.KartState[] karts, out _, out _, out _)) break;
                if (!_buf.Push(tick, karts, 0.0, 0f)) break;
                _lastPushedIndex = i;
            }
            double vst = VirtualServerTime;
            int next = 0;
            while (next < File.Events.Length && File.Events[next].Tick / (double)File.TickHz <= vst)
            {
                next++;
            }
            _nextEvent = next;
        }

        /// <summary>暂停/继续；已在末尾（Time >= Duration - 1e-4）再按播放会从头 Seek(0) 开始。</summary>
        public void TogglePlay()
        {
            if (Playing)
            {
                Playing = false;
                return;
            }
            if (Time >= Duration - 1e-4f) Seek(0f);
            Playing = true;
        }

        /// <summary>倍速循环：1 → 2 → 4 → 1。</summary>
        public void CycleSpeed()
        {
            Speed = Speed == 1 ? 2 : (Speed == 2 ? 4 : 1);
        }

        /// <summary>按虚拟服务器时间采样所有车（复用 SnapshotBuffer 的插值/最短弧 yaw/外推/定格逻辑）。</summary>
        public int Sample(SnapshotBuffer.SampledKart[] outKarts)
        {
            return _buf.SampleServerTime(VirtualServerTime, outKarts, MaxExtrapolate);
        }

        /// <summary>取当前基帧（BaseFrameIndex）完整数据，供离散道具实体 ApplySnapshot 与基帧 tick/车辆列表用。</summary>
        public bool TryGetBaseFrame(out uint tick, out Protocol.KartState[] karts, out ushort boxMask,
            out Protocol.SnapshotMissile[] missiles, out Protocol.SnapshotBanana[] bananas)
        {
            return File.TryGetFrame(BaseFrameIndex, out tick, out karts, out boxMask, out missiles, out bananas);
        }

        /// <summary>
        /// 把播放头已跨过（Tick/TickHz <= VirtualServerTime）的事件按数组顺序追加到 outEvents，返回本次新增条数。
        /// outEvents==null 返回 0；暂停时 Time 不变天然不消费。
        /// </summary>
        public int UpdateEvents(List<Protocol.TkEvent> outEvents)
        {
            if (outEvents == null) return 0;
            int count = 0;
            double vst = VirtualServerTime;
            while (_nextEvent < File.Events.Length && File.Events[_nextEvent].Tick / (double)File.TickHz <= vst)
            {
                outEvents.Add(File.Events[_nextEvent]);
                _nextEvent++;
                count++;
            }
            return count;
        }

        // 推帧到 floor(Time*TickHz)+2（钳制末帧），只推严格递增 tick 的帧。
        private void EnsureBuffered()
        {
            int last = File.FrameCount - 1;
            int target = Math.Min(last, BaseFrameIndex + 2);
            for (int i = _lastPushedIndex + 1; i <= target; ++i)
            {
                if (!File.TryGetFrame(i, out uint tick, out Protocol.KartState[] karts, out _, out _, out _)) break;
                if (!_buf.Push(tick, karts, 0.0, 0f)) break;
                _lastPushedIndex = i;
            }
        }
    }
}
