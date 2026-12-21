using System;
using System.Runtime.InteropServices;

namespace TickKart.Net
{
    /// <summary>
    /// 客户端 KCP 可靠通道（ch=1）：P/Invoke simcore.dll 的 tc_kcp_*（复用仓库内 ikcp.c）。
    /// conv = token（tokenHash）；默认 nodelay(1,10,2,1)、wndsize(256,256)、MTU 480。
    /// 所有调用须在主线程（NetworkRunner.Update / UdpRt.Poll）同步驱动，不加锁。
    /// </summary>
    public sealed class KcpChannel : IDisposable
    {
        private const string DllName = "simcore";
        private const int RecvBufferSize = 2048;
        private const int OutputBufferSize = 2048; // KCP 单包 <= MTU 480

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr tc_kcp_create(uint conv);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern void tc_kcp_destroy(IntPtr h);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern void tc_kcp_nodelay(IntPtr h, int nd, int iv, int rs, int nc);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern void tc_kcp_wndsize(IntPtr h, int snd, int rcv);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern void tc_kcp_setmtu(IntPtr h, int mtu);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int tc_kcp_send(IntPtr h, [In] byte[] data, int len);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int tc_kcp_input(IntPtr h, [In] byte[] data, int len);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern void tc_kcp_update(IntPtr h, uint nowMs);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int tc_kcp_recv(IntPtr h, [Out] byte[] output, int cap);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int tc_kcp_take_output(IntPtr h, [Out] byte[] output, int cap);

        [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
        private static extern int tc_kcp_wait_snd(IntPtr h);

        private IntPtr _handle = IntPtr.Zero;
        private Action<byte[]> _sendPacket;
        private readonly byte[] _outputBuf = new byte[OutputBufferSize];
        private readonly byte[] _recvBuf = new byte[RecvBufferSize];

        /// <summary>每收到一条完整可靠消息触发一次（服务端一条 12B 道具事件 = 一条消息）。</summary>
        public event Action<byte[]> OnMessage;

        public bool IsOpen => _handle != IntPtr.Zero;
        public string LastError { get; private set; }

        /// <summary>创建会话并应用固定参数；创建失败记录 LastError，后续调用安全空操作。</summary>
        public void Open(uint conv, Action<byte[]> sendPacket)
        {
            Close();
            LastError = null;
            _sendPacket = sendPacket;
            try
            {
                IntPtr h = tc_kcp_create(conv);
                if (h == IntPtr.Zero)
                {
                    LastError = "tc_kcp_create failed";
                    _sendPacket = null;
                    return;
                }
                _handle = h;
                tc_kcp_nodelay(h, 1, 10, 2, 1);
                tc_kcp_wndsize(h, 256, 256);
                tc_kcp_setmtu(h, 480); // 480 + 16B 协议头 = 496 <= 512
            }
            catch (Exception e)
            {
                LastError = e.Message;
                _sendPacket = null;
                if (_handle != IntPtr.Zero)
                {
                    try { tc_kcp_destroy(_handle); } catch { }
                    _handle = IntPtr.Zero;
                }
            }
        }

        /// <summary>把 UDP 解出的 KCP 负载喂入原生会话（未打开/空包忽略）。</summary>
        public void Input(byte[] packet)
        {
            if (_handle == IntPtr.Zero || packet == null || packet.Length == 0) return;
            tc_kcp_input(_handle, packet, packet.Length);
        }

        /// <summary>每帧驱动：nowSec 毫秒时间戳 update → 取全部待发 KCP 包回调 sendPacket → 取全部完整消息回调 OnMessage。</summary>
        public void Update(double nowSec)
        {
            if (_handle == IntPtr.Zero) return;
            long ms = (long)(nowSec * 1000.0);
            tc_kcp_update(_handle, unchecked((uint)ms));

            while (true)
            {
                int n = tc_kcp_take_output(_handle, _outputBuf, _outputBuf.Length);
                if (n <= 0) break; // 0=取完；<0 缓冲不足（2048 远大于 MTU 480，理论不可达，防死循环）
                var pkt = new byte[n];
                Buffer.BlockCopy(_outputBuf, 0, pkt, 0, n);
                _sendPacket?.Invoke(pkt);
            }

            while (true)
            {
                int n = tc_kcp_recv(_handle, _recvBuf, _recvBuf.Length);
                if (n <= 0) break; // 0=无完整消息；<0 缓冲不足（消息未消费，防死循环）
                var msg = new byte[n];
                Buffer.BlockCopy(_recvBuf, 0, msg, 0, n);
                OnMessage?.Invoke(msg);
            }
        }

        /// <summary>上层入队一条可靠消息（输出包在后续 Update 取出）；成功返回 true。</summary>
        public bool Send(byte[] message)
        {
            if (_handle == IntPtr.Zero || message == null || message.Length == 0) return false;
            return tc_kcp_send(_handle, message, message.Length) == 0;
        }

        /// <summary>销毁原生会话并清 sendPacket 回调（幂等；不清 OnMessage 订阅）。</summary>
        public void Close()
        {
            if (_handle != IntPtr.Zero)
            {
                try { tc_kcp_destroy(_handle); } catch { }
                _handle = IntPtr.Zero;
            }
            _sendPacket = null;
        }

        public void Dispose()
        {
            Close();
        }
    }
}
