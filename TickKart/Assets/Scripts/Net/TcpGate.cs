using System;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace TickKart.Net
{
    /// <summary>
    /// TCP 控制面网关（服务器 9001）：u32 大端长度 + UTF-8 JSON。
    /// 后台线程阻塞收包并投递给主线程队列（TryDequeue），发送加锁线程安全。
    /// 本类不调用任何 Unity API，可在后台线程安全使用。
    /// </summary>
    public sealed class TcpGate : IDisposable
    {
        private readonly ConcurrentQueue<string> _inbox = new ConcurrentQueue<string>();
        private readonly ConcurrentQueue<string> _errors = new ConcurrentQueue<string>();
        private readonly object _sendLock = new object();
        private TcpClient _client;
        private NetworkStream _stream;
        private Thread _reader;
        private volatile bool _connected;

        public bool IsConnected => _connected;
        public bool HasPending => !_inbox.IsEmpty;

        /// <summary>主线程取出服务器推送的 JSON 帧。</summary>
        public bool TryDequeue(out string json)
        {
            return _inbox.TryDequeue(out json);
        }

        /// <summary>主线程取出后台线程记录的错误（连接失败/断开等）。</summary>
        public bool TryDequeueError(out string error)
        {
            return _errors.TryDequeue(out error);
        }

        public bool Connect(string host, int port, int timeoutMs = 3000)
        {
            Close();
            try
            {
                var client = new TcpClient { NoDelay = true };
                IAsyncResult ar = client.BeginConnect(host, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs))
                {
                    client.Close();
                    _errors.Enqueue($"tcp connect timeout {host}:{port}");
                    return false;
                }
                client.EndConnect(ar);
                _client = client;
                _stream = client.GetStream();
                _connected = true;
                _reader = new Thread(ReadLoop) { IsBackground = true, Name = "TickKart-TcpGate" };
                _reader.Start();
                return true;
            }
            catch (Exception e)
            {
                _errors.Enqueue($"tcp connect {host}:{port} failed: {e.Message}");
                Close();
                return false;
            }
        }

        public bool SendJson(string json)
        {
            NetworkStream stream = _stream;
            if (!_connected || stream == null) return false;
            byte[] body = Encoding.UTF8.GetBytes(json);
            byte[] framed = new byte[4 + body.Length];
            framed[0] = (byte)((body.Length >> 24) & 0xFF);
            framed[1] = (byte)((body.Length >> 16) & 0xFF);
            framed[2] = (byte)((body.Length >> 8) & 0xFF);
            framed[3] = (byte)(body.Length & 0xFF);
            Buffer.BlockCopy(body, 0, framed, 4, body.Length);
            lock (_sendLock)
            {
                try
                {
                    stream.Write(framed, 0, framed.Length);
                    return true;
                }
                catch (Exception e)
                {
                    _connected = false;
                    _errors.Enqueue("tcp send failed: " + e.Message);
                    return false;
                }
            }
        }

        private void ReadLoop()
        {
            try
            {
                var stream = _stream;
                var lenBuf = new byte[4];
                while (_connected && stream != null)
                {
                    if (!ReadExact(stream, lenBuf, 4)) break;
                    int len = (lenBuf[0] << 24) | (lenBuf[1] << 16) | (lenBuf[2] << 8) | lenBuf[3];
                    if (len < 0 || len > 1 << 20)
                    {
                        _errors.Enqueue("tcp frame too large: " + len);
                        break;
                    }
                    string body = string.Empty;
                    if (len > 0)
                    {
                        var payload = new byte[len];
                        if (!ReadExact(stream, payload, len)) break;
                        body = Encoding.UTF8.GetString(payload);
                    }
                    if (!_connected) break;
                    _inbox.Enqueue(body);
                }
            }
            catch (Exception e)
            {
                if (_connected) _errors.Enqueue("tcp read failed: " + e.Message);
            }
            finally
            {
                bool wasConnected = _connected;
                _connected = false;
                if (wasConnected) _errors.Enqueue("tcp disconnected");
            }
        }

        private static bool ReadExact(NetworkStream stream, byte[] buf, int count)
        {
            int got = 0;
            while (got < count)
            {
                int n = stream.Read(buf, got, count - got);
                if (n <= 0) return false;
                got += n;
            }
            return true;
        }

        public void Close()
        {
            _connected = false;
            try { _stream?.Close(); } catch { }
            try { _client?.Close(); } catch { }
            _stream = null;
            _client = null;
            _reader = null;
            while (_inbox.TryDequeue(out _)) { }
        }

        public void Dispose()
        {
            Close();
        }
    }
}
