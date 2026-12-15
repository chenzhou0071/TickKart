using System;
using System.Globalization;
using System.IO;
using System.Text;
using TickKart.Interp;
using TickKart.Net;
using UnityEngine;

namespace TickKart.Game
{
    /// <summary>
    /// S1 客户端主控（挂在 SampleScene 的 NetworkRunner 节点）：
    /// TCP：login → join_room → ready → 等 race_start（slot）；
    /// UDP：HELLO（token_hash）→ 30Hz INPUT（携带最近 5 帧冗余，含心跳式重发 HELLO 直到首个快照）
    ///      → SNAPSHOT 入 SnapshotBuffer → 100ms 延迟插值驱动 PlaceholderRacer；
    /// 断线检测 + 自动重连（凭上次 session token 恢复座位；服务端 60s 宽限过期则新会话重新 join）；
    /// 本机弱网模拟（NetSimulator，发送侧 delay/loss）与短时自动退出（--tk-seconds）。
    /// 配置优先级：命令行 --tk-* > runtime-data/client.json（向仓库根查找）> Inspector 默认值。
    /// </summary>
    public sealed class NetworkRunner : MonoBehaviour
    {
        [Header("服务器")]
        public string tcpHost = "127.0.0.1";
        public int tcpPort = 9001;
        public string udpHost = ""; // 空 = 同 tcpHost；WSL2 NAT 模式通常需填 WSL IP

        [Header("房间")]
        public string roomKey = "k1";
        public string playerName = "unity";
        public bool autoJoin = true;
        public bool autoReady = true;

        [Header("弱网模拟（发送侧）")]
        public int simDelayMs = 0;
        public float simLossPct = 0f;

        [Header("自动验收")]
        public bool autopilot = false;
        public float autopilotSteer = 0.45f; // 满油门固定转向（绕场画圈）
        public float dropTcpAtSeconds = 0f; // >0：开局后第 N 秒关闭 TCP 模拟断线，验证自动重连
        public float runSeconds = 0f; // >0：到时打印汇总并退出（Standalone 验收用）

        private enum Phase { Offline, Connecting, Online, Reconnecting }

        private TcpGate _tcp;
        private UdpRt _udp;
        private SnapshotBuffer _buf;
        private NetSimulator _sim;
        private LocalInput _input;
        private PlaceholderRacer[] _racers;
        private Camera _cam;
        private StreamWriter _logWriter;
        private string _logPath;

        private Phase _phase = Phase.Offline;
        private long _token;
        private uint _tokenHash;
        private int _playerId = -1;
        private int _udpPort;
        private int _slot = -1;
        private bool _raceActive;
        private bool _sawSnapshot;
        private bool _hadDisconnect;
        private bool _dropSimulated;
        private int _reconnectOkCount;
        private int _reconnectAttempts;
        private long _pingsRx; // 控制面心跳：收到的服务端 ping 次数

        // 重连退避
        private double _reconnectAt;
        private double _reconnectDelay = 1.0;

        // 30Hz 输入 + 最近 5 帧冗余（环形）
        private const int HistLen = UdpRt.RedundantFrames;
        private const float InputPeriod = 1f / 30f;
        private readonly uint[] _histTick = new uint[UdpRt.RedundantFrames];
        private readonly sbyte[] _histSteer = new sbyte[UdpRt.RedundantFrames];
        private readonly byte[] _histThrottle = new byte[UdpRt.RedundantFrames];
        private readonly byte[] _histBrake = new byte[UdpRt.RedundantFrames];
        private readonly byte[] _histButtons = new byte[UdpRt.RedundantFrames];
        private int _histCount;
        private int _histHead;
        private uint _inputTick;
        private double _nextInputAt;
        private double _helloSendAt;

        // 采样/渲染/平滑度统计
        private readonly SnapshotBuffer.SampledKart[] _sampled = new SnapshotBuffer.SampledKart[SnapshotBuffer.MaxKarts];
        private readonly Vector3[] _prevPos = new Vector3[SnapshotBuffer.MaxKarts];
        private readonly float[] _prevYaw = new float[SnapshotBuffer.MaxKarts];
        private readonly bool[] _prevValid = new bool[SnapshotBuffer.MaxKarts];
        private double _maxStep;
        private float _maxYawStepDeg;
        private int _lastKartCount;
        private long _renderedFrames;
        private long _extrapFrames;
        private long _warnFrames;

        // 日志/节拍
        private double _startedAt;
        private double _raceStartAt;
        private double _nextStatusAt;
        private long _lastSnapCount;
        private double _lastSnapRateAt;
        private float _snapRate;

        private static readonly Color[] SlotColors =
        {
            new Color(0.90f, 0.22f, 0.22f), // slot0 红
            new Color(0.22f, 0.45f, 0.95f), // slot1 蓝
            new Color(0.22f, 0.80f, 0.32f), // slot2 绿
            new Color(0.95f, 0.80f, 0.18f), // slot3 黄
        };

        private static double Now => Time.realtimeSinceStartupAsDouble;
        private string EffectiveUdpHost => string.IsNullOrEmpty(udpHost) ? tcpHost : udpHost;

        private void Awake()
        {
            ApplyConfig();
        }

        private void Start()
        {
            _startedAt = Now;
            _cam = Camera.main;
            _sim = new NetSimulator { DelayMs = simDelayMs, LossPct = simLossPct };
            _udp = new UdpRt { Simulator = _sim };
            _udp.OnSnapshot += HandleSnapshot;
            _buf = new SnapshotBuffer();
            _input = new LocalInput { Autopilot = autopilot, AutopilotSteer = autopilotSteer };
            _tcp = new TcpGate();
            _racers = new PlaceholderRacer[SnapshotBuffer.MaxKarts];
            BuildArena();
            SetOverviewCamera();
            Log($"[TK] start name={playerName} room={roomKey} tcp={tcpHost}:{tcpPort} udp={EffectiveUdpHost} delay={simDelayMs} loss={simLossPct}% autopilot={autopilot}");
            ConnectAndLogin();
        }

        private void Update()
        {
            double now = Now;
            PumpTcp(now);
            _udp.Poll(now);

            if (dropTcpAtSeconds > 0f && !_dropSimulated && now - _startedAt >= dropTcpAtSeconds)
            {
                _dropSimulated = true;
                Log($"[TK] simulate tcp drop t={now - _startedAt:0.0}s");
                _tcp.Close();
            }

            if ((_phase == Phase.Online || _phase == Phase.Connecting) && !_tcp.IsConnected)
            {
                HandleDisconnect(now);
            }
            else if (_phase == Phase.Reconnecting && now >= _reconnectAt)
            {
                _reconnectAttempts++;
                Log($"[TK] reconnect attempt #{_reconnectAttempts}");
                ConnectAndLogin();
            }

            if (_raceActive)
            {
                UpdateInput(now);
                UpdateRacers(now);
                LogStatus(now);
            }

            if (runSeconds > 0f && now - _startedAt >= runSeconds)
            {
                FinishAndQuit();
            }
        }

        private void OnApplicationQuit()
        {
            CloseAll();
        }

        private void OnDestroy()
        {
            CloseAll();
        }

        // ---------------- 配置 ----------------

        private void ApplyConfig()
        {
            string cfgPath = FindRuntimeConfig();
            if (cfgPath != null)
            {
                try
                {
                    ApplyJsonConfig(File.ReadAllText(cfgPath));
                    Debug.Log($"[TK] config loaded {cfgPath}");
                }
                catch (Exception e)
                {
                    Debug.LogWarning("[TK] config read failed: " + e.Message);
                }
            }

            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (!a.StartsWith("--tk-", StringComparison.Ordinal)) continue;
                if (i + 1 >= args.Length) break;
                string v = args[++i];
                switch (a)
                {
                    case "--tk-tcp-host": tcpHost = v; break;
                    case "--tk-tcp-port": tcpPort = ParseInt(v, tcpPort); break;
                    case "--tk-udp-host": udpHost = v; break;
                    case "--tk-room": roomKey = v; break;
                    case "--tk-name": playerName = v; break;
                    case "--tk-auto": autoJoin = ParseBool(v, autoJoin); break;
                    case "--tk-ready": autoReady = ParseBool(v, autoReady); break;
                    case "--tk-delay": simDelayMs = ParseInt(v, simDelayMs); break;
                    case "--tk-loss": simLossPct = ParseFloat(v, simLossPct); break;
                    case "--tk-autopilot": autopilot = ParseBool(v, autopilot); break;
                    case "--tk-steer": autopilotSteer = ParseFloat(v, autopilotSteer); break;
                    case "--tk-drop-at": dropTcpAtSeconds = ParseFloat(v, dropTcpAtSeconds); break;
                    case "--tk-seconds": runSeconds = ParseFloat(v, runSeconds); break;
                    case "--tk-log": _logPath = v; break;
                    default: Debug.LogWarning("[TK] unknown arg " + a); break;
                }
            }
            if (string.IsNullOrEmpty(udpHost)) udpHost = tcpHost;
        }

        private void ApplyJsonConfig(string json)
        {
            string s;
            if ((s = JsonLite.GetString(json, "tcp_host")) != null) tcpHost = s;
            if ((s = JsonLite.GetString(json, "udp_host")) != null) udpHost = s;
            if ((s = JsonLite.GetString(json, "room_key")) != null) roomKey = s;
            if ((s = JsonLite.GetString(json, "name")) != null) playerName = s;
            if ((s = JsonLite.GetString(json, "log_path")) != null) _logPath = s;
            long n;
            double d;
            if (JsonLite.TryGetLong(json, "tcp_port", out n)) tcpPort = (int)n;
            if (JsonLite.TryGetLong(json, "delay_ms", out n)) simDelayMs = (int)n;
            if (JsonLite.TryGetDouble(json, "loss_pct", out d)) simLossPct = (float)d;
            if (JsonLite.TryGetLong(json, "autopilot", out n)) autopilot = n != 0;
            if (JsonLite.TryGetDouble(json, "autopilot_steer", out d)) autopilotSteer = (float)d;
            if (JsonLite.TryGetDouble(json, "drop_tcp_at", out d)) dropTcpAtSeconds = (float)d;
            if (JsonLite.TryGetLong(json, "auto_join", out n)) autoJoin = n != 0;
            if (JsonLite.TryGetLong(json, "auto_ready", out n)) autoReady = n != 0;
            if (JsonLite.TryGetDouble(json, "seconds", out d)) runSeconds = (float)d;
        }

        private static string FindRuntimeConfig()
        {
            try
            {
                var dir = new DirectoryInfo(Application.dataPath);
                for (int i = 0; i < 5 && dir != null; i++, dir = dir.Parent)
                {
                    string p = Path.Combine(dir.FullName, "runtime-data", "client.json");
                    if (File.Exists(p)) return p;
                }
                string cwd = Path.Combine(Directory.GetCurrentDirectory(), "runtime-data", "client.json");
                if (File.Exists(cwd)) return cwd;
            }
            catch { }
            return null;
        }

        private static int ParseInt(string v, int def)
        {
            int r;
            return int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out r) ? r : def;
        }

        private static float ParseFloat(string v, float def)
        {
            float r;
            return float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out r) ? r : def;
        }

        private static bool ParseBool(string v, bool def)
        {
            if (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
            if (v == "0" || v.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
            return def;
        }

        // ---------------- TCP 控制面 ----------------

        private void ConnectAndLogin()
        {
            _phase = Phase.Connecting;
            _sawSnapshot = false;
            _raceActive = false;
            _slot = -1;
            if (!_tcp.Connect(tcpHost, tcpPort, 2000))
            {
                string err;
                while (_tcp.TryDequeueError(out err)) Log("[TK] " + err);
                ScheduleReconnect();
                return;
            }
            Log($"[TK] tcp connected {tcpHost}:{tcpPort}");
            if (_token != 0)
            {
                // 断线重连：带旧 token 请求服务端恢复暂离中的会话（保留房间座位）
                SendTcp("{\"type\":\"login\",\"name\":\"" + EscapeJson(playerName) + "\",\"token\":" + _token.ToString(CultureInfo.InvariantCulture) + "}");
            }
            else
            {
                SendTcp("{\"type\":\"login\",\"name\":\"" + EscapeJson(playerName) + "\"}");
            }
        }

        private void SendTcp(string json)
        {
            if (!_tcp.SendJson(json)) Log("[TK] tcp send failed: " + json);
        }

        private void PumpTcp(double now)
        {
            string err;
            while (_tcp.TryDequeueError(out err)) Log("[TK] " + err);
            string json;
            while (_tcp.TryDequeue(out json)) HandleTcpMsg(json, now);
        }

        private void HandleTcpMsg(string json, double now)
        {
            if (JsonLite.HasType(json, "session"))
            {
                _playerId = (int)JsonLite.GetLong(json, "player_id", -1);
                long token = JsonLite.GetLong(json, "token", 0);
                bool resumed = JsonLite.GetLong(json, "resumed", 0) != 0;
                _udpPort = (int)JsonLite.GetLong(json, "udp_port", 0);
                _token = token;
                _tokenHash = (uint)(token & 0xFFFFFFFFL);
                _phase = Phase.Online;
                _reconnectDelay = 1.0;
                if (_hadDisconnect)
                {
                    _hadDisconnect = false;
                    _reconnectOkCount++;
                    Log($"[TK] reconnect ok pid={_playerId} token={_tokenHash} resumed={resumed}");
                }
                Log($"[TK] session pid={_playerId} token={_tokenHash} udp_port={_udpPort} resumed={resumed}");
                _reconnectAttempts = 0;
                // 新 token → 重开 UDP 端点（seq 从 HELLO=0 重新开始）
                if (!_udp.Open(EffectiveUdpHost, _udpPort, _tokenHash))
                {
                    Log($"[TK] udp open failed: {EffectiveUdpHost}:{_udpPort} {_udp.LastError}");
                }
                if (autoJoin)
                {
                    SendTcp("{\"type\":\"join_room\",\"key\":\"" + EscapeJson(roomKey) + "\"}");
                }
            }
            else if (JsonLite.HasType(json, "room_joined"))
            {
                Log($"[TK] room_joined room_id={JsonLite.GetRaw(json, "room_id") ?? "?"} key={roomKey} pid={_playerId}");
                if (autoReady)
                {
                    SendTcp("{\"type\":\"ready\"}");
                    Log("[TK] ready sent");
                }
            }
            else if (JsonLite.HasType(json, "room_state"))
            {
                string state = JsonLite.GetString(json, "state") ?? "?";
                int members = JsonLite.CountArray(json, "members");
                Log($"[TK] room_state state={state} members={members}");
                if (state == "Ready" && _raceActive)
                {
                    // 倒计时被取消/房间重开：停表清屏，等待下一次 race_start
                    _raceActive = false;
                    _slot = -1;
                    _buf.Clear();
                }
            }
            else if (JsonLite.HasType(json, "countdown"))
            {
                Log($"[TK] countdown seconds={JsonLite.GetLong(json, "seconds", 0)}");
            }
            else if (JsonLite.HasType(json, "race_start"))
            {
                bool spectator = JsonLite.GetLong(json, "spectator", 0) != 0;
                if (spectator) Log("[TK] race_start spectator=true (reconnected mid-race)");
                OnRaceStart((int)JsonLite.GetLong(json, "slot", 0), JsonLite.GetString(json, "track") ?? "?", now);
            }
            else if (JsonLite.HasType(json, "error"))
            {
                string code = JsonLite.GetString(json, "code") ?? "?";
                Log($"[TK] error code={code} phase={_phase} race={_raceActive}");
                if (code == "IN_RACE")
                {
                    // 重连宽限已过/座位已移出，且房间正在比赛：稍后重试（新会话无法加入 Racing 房间）
                    Log("[TK] join rejected: room is Racing and no grace seat left");
                    _phase = Phase.Reconnecting;
                    _reconnectAt = now + 2.0;
                }
            }
            else if (JsonLite.HasType(json, "ping"))
            {
                // 控制面心跳（规格 §5.3/§5.5）：5s 一次 ping，立即回 pong（t 回显）；
                // 15s 无 pong 服务端会断开并暂离，故必须每条都回
                _pingsRx++;
                string t = JsonLite.GetRaw(json, "t");
                SendTcp(string.IsNullOrEmpty(t)
                    ? "{\"type\":\"pong\"}"
                    : "{\"type\":\"pong\",\"t\":" + t + "}");
            }
            else if (JsonLite.HasType(json, "pong"))
            {
                // 客户端主动 ping 的回包（S1 客户端不主动发，忽略）
            }
            else
            {
                Log("[TK] tcp msg " + json);
            }
        }

        private void HandleDisconnect(double now)
        {
            Log($"[TK] tcp disconnected race={_raceActive} slot={_slot}");
            _hadDisconnect = true;
            _udp.Close();
            _raceActive = false;
            _slot = -1;
            _buf.Clear();
            ScheduleReconnect();
        }

        private void ScheduleReconnect()
        {
            _phase = Phase.Reconnecting;
            _reconnectAt = Now + _reconnectDelay;
            Log($"[TK] reconnect scheduled in {_reconnectDelay:0.0}s");
            _reconnectDelay = Math.Min(_reconnectDelay * 1.5, 5.0);
        }

        // ---------------- UDP 实时面 ----------------

        private void OnRaceStart(int slot, string track, double now)
        {
            _slot = slot;
            _raceActive = true;
            _sawSnapshot = false;
            _buf.Clear();
            _inputTick = 0;
            _histCount = 0;
            _histHead = 0;
            _nextInputAt = now;
            _raceStartAt = now;
            _nextStatusAt = now + 1.0;
            _lastSnapCount = _udp.RxSnapshots;
            _lastSnapRateAt = now;
            _snapRate = 0f;
            _maxStep = 0;
            _maxYawStepDeg = 0f;
            _renderedFrames = 0;
            _extrapFrames = 0;
            _warnFrames = 0;
            Array.Clear(_prevValid, 0, _prevValid.Length);
            Log($"[TK] race_start slot={slot} track={track} pid={_playerId} delay={simDelayMs} loss={simLossPct}%");
            if (!_udp.IsOpen)
            {
                if (!_udp.Open(EffectiveUdpHost, _udpPort, _tokenHash))
                {
                    Log($"[TK] udp open failed: {EffectiveUdpHost}:{_udpPort} {_udp.LastError}");
                }
            }
            SendHello(now);
        }

        private void SendHello(double now)
        {
            _udp.SendHello();
            _helloSendAt = now;
        }

        private void UpdateInput(double now)
        {
            if (!_udp.IsOpen) return;
            // 首个快照到达前周期重发 HELLO（防模拟器丢包/延迟导致未绑定）
            if (!_sawSnapshot && now - _helloSendAt >= 0.15)
            {
                SendHello(now);
            }

            if (now < _nextInputAt) return;
            int steps = 0;
            while (now >= _nextInputAt && steps < 2)
            {
                _input.Poll();
                _inputTick++;
                _histHead = (_histHead + 1) % HistLen;
                _histTick[_histHead] = _inputTick;
                _histSteer[_histHead] = _input.Steer;
                _histThrottle[_histHead] = _input.Throttle;
                _histBrake[_histHead] = _input.Brake;
                _histButtons[_histHead] = _input.Buttons;
                if (_histCount < HistLen) _histCount++;
                SendRedundantInput(now);
                _nextInputAt += InputPeriod;
                steps++;
            }
            if (now - _nextInputAt > 0.1) _nextInputAt = now + InputPeriod; // 严重落后重新对齐 30Hz
        }

        private void SendRedundantInput(double now)
        {
            int n = _histCount;
            var ticks = new uint[n];
            var steer = new sbyte[n];
            var thr = new byte[n];
            var brk = new byte[n];
            var btn = new byte[n];
            for (int i = 0; i < n; i++)
            {
                // 从最旧到最新排列：最后一帧为最新（服务器 on_inputs 取最后一帧）
                int idx = (_histHead - (n - 1 - i) + HistLen * 2) % HistLen;
                ticks[i] = _histTick[idx];
                steer[i] = _histSteer[idx];
                thr[i] = _histThrottle[idx];
                brk[i] = _histBrake[idx];
                btn[i] = _histButtons[idx];
            }
            _udp.SendInput(now, ticks, steer, thr, brk, btn);
        }

        private void HandleSnapshot(uint tick, Protocol.KartState[] karts, double localNow, uint seq, uint ack)
        {
            if (!_raceActive) return;
            _sawSnapshot = true;
            _buf.Push(tick, karts, localNow, _udp.RttSec);
        }

        // ---------------- 插值渲染 ----------------

        private void UpdateRacers(double now)
        {
            if (_buf.Count == 0) return;
            int n = _buf.Sample(now, _sampled);
            if (n <= 0) return;
            _lastKartCount = n;
            bool warn = _buf.NetworkWarning;
            for (int id = 0; id < n; id++)
            {
                SnapshotBuffer.SampledKart k = _sampled[id];
                EnsureRacer((byte)id);
                PlaceholderRacer r = _racers[id];
                if (r == null) continue;
                r.Apply(k.X, k.Y, k.Z, k.Yaw, k.Speed, k.Extrapolated);

                // 平滑度统计：逐渲染帧位移/转角（验收用）
                var pos = new Vector3(k.X, k.Y, k.Z);
                if (_prevValid[id])
                {
                    float step = Vector3.Distance(_prevPos[id], pos);
                    if (step > _maxStep) _maxStep = step;
                    float dyaw = Mathf.Abs(Mathf.DeltaAngle(_prevYaw[id] * Mathf.Rad2Deg, k.Yaw * Mathf.Rad2Deg));
                    if (dyaw > _maxYawStepDeg) _maxYawStepDeg = dyaw;
                }
                _prevPos[id] = pos;
                _prevYaw[id] = k.Yaw;
                _prevValid[id] = true;
                if (k.Extrapolated) _extrapFrames++;
            }
            _renderedFrames++;
            if (warn) _warnFrames++;
            UpdateCamera();
        }

        private void EnsureRacer(byte slot)
        {
            if (slot >= SnapshotBuffer.MaxKarts) return;
            if (_racers[slot] != null) return;
            _racers[slot] = PlaceholderRacer.Create(slot, slot == _slot, SlotColors[slot % SlotColors.Length]);
        }

        // ---------------- 场景：场地与相机 ----------------

        private void BuildArena()
        {
            if (GameObject.Find("Arena") != null) return;
            var root = new GameObject("Arena");
            Transform t = root.transform;
            PlaceholderRacer.CreatePart(t, "Ground", new Vector3(0f, -0.25f, 0f), new Vector3(120f, 0.5f, 120f), new Color(0.16f, 0.18f, 0.20f));
            Color wall = new Color(0.55f, 0.58f, 0.62f);
            PlaceholderRacer.CreatePart(t, "WallN", new Vector3(0f, 1f, 60.5f), new Vector3(122f, 2f, 1f), wall);
            PlaceholderRacer.CreatePart(t, "WallS", new Vector3(0f, 1f, -60.5f), new Vector3(122f, 2f, 1f), wall);
            PlaceholderRacer.CreatePart(t, "WallE", new Vector3(60.5f, 1f, 0f), new Vector3(1f, 2f, 122f), wall);
            PlaceholderRacer.CreatePart(t, "WallW", new Vector3(-60.5f, 1f, 0f), new Vector3(1f, 2f, 122f), wall);
        }

        private void SetOverviewCamera()
        {
            if (_cam == null) return;
            _cam.transform.position = new Vector3(0f, 55f, -75f);
            _cam.transform.rotation = Quaternion.Euler(35f, 0f, 0f);
        }

        private void UpdateCamera()
        {
            if (_cam == null || _slot < 0 || _slot >= _racers.Length) return;
            PlaceholderRacer local = _racers[_slot];
            if (local == null) return;
            Transform t = local.transform;
            Vector3 desired = t.position - t.forward * 11f + Vector3.up * 7f;
            float k = 1f - Mathf.Exp(-6f * Time.deltaTime);
            _cam.transform.position = Vector3.Lerp(_cam.transform.position, desired, k);
            Vector3 look = t.position + Vector3.up * 1.2f + t.forward * 3f;
            Quaternion rot = Quaternion.LookRotation(look - _cam.transform.position, Vector3.up);
            _cam.transform.rotation = Quaternion.Slerp(_cam.transform.rotation, rot, 1f - Mathf.Exp(-8f * Time.deltaTime));
        }

        // ---------------- 日志与退出 ----------------

        private void LogStatus(double now)
        {
            if (now < _nextStatusAt) return;
            _nextStatusAt += 1.0;
            long snaps = _udp.RxSnapshots;
            double dt = now - _lastSnapRateAt;
            if (dt > 0.2)
            {
                _snapRate = (float)((snaps - _lastSnapCount) / dt);
                _lastSnapCount = snaps;
                _lastSnapRateAt = now;
            }
            var sb = new StringBuilder();
            sb.Append($"[TK] t={now - _raceStartAt:0.0}s slot={_slot} karts={_lastKartCount} snaps={snaps} rate={_snapRate:0.0}/s rtt={_udp.LastRttMs:0}ms buf={_buf.Count} extrap={_extrapFrames} warn={_warnFrames}");
            if (_slot >= 0 && _slot < _racers.Length && _racers[_slot] != null)
            {
                Vector3 lp = _racers[_slot].transform.position;
                sb.Append($" pos=({lp.x:0.0},{lp.z:0.0})");
            }
            sb.Append($" maxStep={_maxStep:0.00}m maxYaw={_maxYawStepDeg:0.0} simDrop={_sim.Dropped} simQ={_sim.QueuedCount}");
            Log(sb.ToString());
        }

        private void FinishAndQuit()
        {
            runSeconds = 0f;
            Log($"[TK_DONE] snaps={_udp.RxSnapshots} rendered={_renderedFrames} extrapFrames={_extrapFrames} warnFrames={_warnFrames} maxStep={_maxStep:0.000}m maxYawStep={_maxYawStepDeg:0.000} simDropped={_sim.Dropped} reconnects={_reconnectOkCount} pings={_pingsRx}");
            CloseAll();
            Application.Quit();
        }

        private void CloseAll()
        {
            try { _udp?.Dispose(); } catch { }
            try { _tcp?.Dispose(); } catch { }
            try { _logWriter?.Flush(); _logWriter?.Dispose(); } catch { }
            _logWriter = null;
        }

        private void Log(string msg)
        {
            Debug.Log(msg);
            if (_logPath != null)
            {
                try
                {
                    if (_logWriter == null)
                    {
                        string dir = Path.GetDirectoryName(_logPath);
                        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                        _logWriter = new StreamWriter(_logPath, false, new UTF8Encoding(false)) { AutoFlush = true };
                    }
                    _logWriter.WriteLine(msg);
                }
                catch (Exception e)
                {
                    _logPath = null;
                    Debug.LogWarning("[TK] log file failed: " + e.Message);
                }
            }
        }

        private static string EscapeJson(string s)
        {
            if (s == null) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }
    }
}
