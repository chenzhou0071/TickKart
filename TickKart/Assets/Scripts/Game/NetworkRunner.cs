using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using TickKart.Dev;
using TickKart.Interp;
using TickKart.Net;
using TickKart.Replay;
using TickKart.Sim;
using UnityEngine;
using UnityEngine.InputSystem;

namespace TickKart.Game
{
    /// <summary>
    /// S2 客户端主控（挂在 SampleScene 的 NetworkRunner 节点）：
    /// TCP：login（token 断线重连/改名 resume）→ join_room → ready → race_start / lap / finish / rank_change /
    ///      race_end / results_show / room_kicked / error；
    /// UDP：HELLO（token_hash）→ 30Hz INPUT（最近 5 帧冗余，含心跳式重发 HELLO 直到首个快照）
    ///      → SNAPSHOT 入 SnapshotBuffer → 100ms 延迟插值驱动 KartView（BlueFlash 卡丁车模型 + 本车轮子旋转）；
    /// 赛道：TrackData 加载 shared/tracks/track01.json + TrackVisual 占位渲染（加载失败回退 S1 场地）；
    /// 角色：按槽位配色 + 成员 animal 实例化 Resources/Characters/<Animal>_<Color>.prefab 挂到 KartView 根下（缺失/非法回退占位）；
    /// 表现：HUD（圈数/名次/倒计时/剩余时间/圆形速度表/结算面板）、基础小地图（右上剩余时间下方）与迷你大厅面板（IMGUI），自动驾驶（TrackPilot 赛道纯追踪）；
    /// 完赛交互：跑完 2 圈后服务端忽略输入让车自然滑行，本地镜头拉近环绕车辆特写，中央弹窗显示成绩（第 N 名/用时）与唯一按钮；
    ///   还有未完赛者时按钮为「观战」；全员完赛后滑行展示期（race_end.coast_s 秒）内最后完赛者按钮为「继续」（点击立刻、或展示期到自动显示战绩面板），
    ///   其余提前完赛者弹窗提示「比赛结束，等待结算…」（已点击观战或赛中观战的观战者弹窗提示「等待结算中…」）；
    ///   服务端广播 results_show（滑行结束或最后完赛者点「继续」）时全员同时显示战绩面板；超时结束仍直接出面板；
    /// 观战：赛中重连/赛中 ready/完赛点击观战进入观战（race_start.spectator=true），优先观战未完赛者，鼠标左键上一人/右键下一人；
    /// S3 道具：v3 快照驱动 ItemVisual（道具箱/导弹/香蕉）与 HUD 道具槽；KCP ch1 12B 事件日志与本机 toast；autopilot 自动用道具；
    /// 断线检测 + 自动重连（凭上次 session token 恢复座位；服务端 60s 宽限过期则新会话重新 join）；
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
        public float autopilotSteer = 0.45f; // S1 固定转向调试值；S2 赛道跟随由 TrackPilot 控制，忽略此值
        public float dropTcpAtSeconds = 0f; // >0：开局后第 N 秒关闭 TCP 模拟断线，验证自动重连/观战
        public float runSeconds = 0f; // >0：到时打印汇总并退出（Standalone 验收用）

        private enum Phase { Offline, Connecting, Online, Reconnecting }

        private const string DefaultAnimal = "fika";

        private TcpGate _tcp;
        private UdpRt _udp;
        private KcpChannel _kcp;
        private SnapshotBuffer _buf;
        private NetSimulator _sim;
        private LocalInput _input;
        private KartView[] _racers;
        private ItemVisual _itemVisual;
        private Camera _cam;
        private float _baseFov = 60f;
        private float _camDist = 10f;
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

        // S2：赛道 / 自动驾驶 / HUD / 大厅
        private TrackData _track;
        private TrackPilot _pilot;
        private readonly HudModel _hudModel = new HudModel();
        private readonly MinimapModel _minimapModel = new MinimapModel();
        private readonly LobbyModel _lobbyModel = new LobbyModel();
        private Hud _hud;
        private Minimap _minimap;
        private LobbyPanel _lobby;
        private bool _inRoom;
        private bool _wantRoom;            // 期望在房间中（自动模式或手动点击进入后）
        private bool _joinPending;         // join_room 已发未回
        private double _retryJoinAt;       // >0：到点重试 join_room（被踢 / IN_RACE / 房间满）
        private double _renameReconnectAt; // >0：改名退房后延迟重连（等 leave_room 先到服务端）
        private string _joinedKey = "";
        private string _roomState = "";
        private bool _manualReadyCancel;   // 手动点「取消准备」后保持未准备，不再被 autoReady 弹回倒计时
        private string _notice = "";       // 大厅/状态栏提示（被踢 / 房间满 / 服务器错误等）
        private string _nameForLogin = ""; // 本次 login 使用的昵称（检测手动大厅改名）
        private readonly List<MemberRow> _roomMembers = new List<MemberRow>();
        private readonly List<string> _slotNames = new List<string>(); // 槽位→昵称（非比赛期按成员数组重建）
        private readonly List<string> _slotAnimals = new List<string>(); // 槽位→动物（与 _slotNames 同步，冻结到本局结束）
        private string _selectedAnimal = DefaultAnimal;  // 本地选择（未进房 / 乐观更新待服务端确认）
        private string _confirmedAnimal = DefaultAnimal; // 服务端回传的本地成员 animal
        private bool _animalSetPending;                  // set_animal 已发未收到 room_state
        private int _timeoutSeconds = 240;
        private uint _latestTick;
        private Protocol.KartState[] _latestKarts;
        private ushort _latestBoxMask;
        private Protocol.SnapshotMissile[] _latestMissiles;
        private Protocol.SnapshotBanana[] _latestBananas;
        private bool _hasSnapshotWorld;
        private int _sampledCount;
        private double _countdownStart = -1;
        private int _countdownSeconds;
        private double _goUntil;
        private bool _spectating;
        private int _spectateSlot = -1;
        private bool _raceOver;
        private RaceEndView _raceEndView;
        private string _itemToast = "";
        private float _itemToastRemaining;
        private int _autoItemTicks;
        private int _incomingMissileId = -1; // 本机被锁定的来袭导弹实体 id（-1=无）：他人 ITEM_USE 导弹目标为本站时记录，快照中消失/本地命中清除；S6 预警音效预留
        private double _incomingMissileAt;   // 收到导弹锁定事件的本地时刻（调试/S6 音效预留）

        // S5：回放下载/列表弹窗（Task 8；播放状态机由 Task 9 接在 TryEnterReplay 之后）
        private const int ReplayChunkSize = 32768;
        private readonly ReplayDialogModel _replayDialogModel = new ReplayDialogModel();
        private ReplayDialog _replayDialog;
        private bool _inReplay;
        private bool _dlActive;
        private string _dlId = "";
        private int _dlTotal;
        private long _dlSize;
        private long _dlReceived;
        private byte[][] _dlChunks;
        private bool[] _dlHave;
        private string _replayDirCache;

        // S5：回放播放状态机（Task 9）
        private bool _autoJoinBeforeReplay;
        private string _replayId = "";
        private ReplayFile _replayFile;
        private ReplayPlayback _replayPlayback;
        private ReplayCameraController _replayCamera;
        private readonly ReplayPanelModel _replayPanelModel = new ReplayPanelModel();
        private ReplayPanel _replayPanel;
        private int _replayBaseTickIndex = -1;
        private int _replaySampledCount;
        private readonly List<Protocol.TkEvent> _replayEvents = new List<Protocol.TkEvent>();
        private readonly SnapshotBuffer.SampledKart[] _replaySampledKarts = new SnapshotBuffer.SampledKart[SnapshotBuffer.MaxKarts];
        // 回放当前时刻每槽是否已完赛（flags bit3 或 LapsDone>=TotalLaps）与名次：跟车切车跳过完赛车、3D/小地图隐藏、列表灰显
        private readonly bool[] _replayFinished = new bool[SnapshotBuffer.MaxKarts];
        private readonly byte[] _replayRanks = new byte[SnapshotBuffer.MaxKarts];

        // 鼠标光标：实时比赛开赛后锁屏幕中心+隐藏（FPS 式），按 `（Backquote/·）切换显示；本机完赛弹窗出现自动显示。
        // 回放跟车鼠标始终可见（直接操作控制条/车辆列表）；自由视角默认锁中心+隐藏（中心准星），按 ` 临时呼出鼠标。
        private bool _cursorShownInGame;
        private bool _replayCursorShown;

        // 完赛交互（跑完 2 圈后）：服务端 finish 事件 → 滑行特写 + 成绩弹窗 → 点击观战后自身建模隐藏并观战未完赛者；
        // 最后完赛者（all_finished）：「继续」弹窗 + 倒计时，点击/到点发 finish_action continue；
        // 全员完赛滑行展示期（coast_s）内所有客户端暂存 race_end，收到服务端 results_show 后同时显示战绩面板
        private const byte KartFlagHidden = 8; // KartState.flags bit3：完赛隐藏（服务端不参与碰撞；他人不可见，本人滑行期间仍可见自身，点击观战后自身隐藏）
        private const float FinishCoastFallbackSeconds = 5f; // race_end 未带 coast_s 时最后完赛者的成绩弹窗展示期
        private bool _selfFinished;
        private bool _finishPopup;
        private int _finishRank;
        private int _finishTimeMs;
        private double _finishCamStart;
        private string _finishChoice = ""; // "" 等待选择 | "spectate" 观战 | "continue" 最后完赛者查看战绩
        private string _finishChoiceAuto = ""; // 自动选择（--tk-finish / client.json finish_action：spectate/continue；空=弹窗手动选择）
        private bool _finishFinalWait;         // 最后完赛者：race_end(all_finished) 已到，滑行 + 成绩弹窗（「继续」）展示中
        private RaceEndView _finishPendingView; // 暂存的 race_end 视图（点击「继续」/展示期到/收到 results_show 后显示战绩面板）
        private double _finishFinalDeadline;    // 成绩弹窗自动跳战绩面板的时刻
        private bool _resultsWaitCoast;         // 提前完赛者/观战者：race_end(all_finished, coast_s>0) 已到，等待服务端 results_show 同时出战绩面板
        private double _resultsWaitDeadline;    // 等待 results_show 的兜底期限（Now + coast_s + 0.5，超时自行显示战绩面板）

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
        // 非比赛期（Ready/Countdown）UDP 保活：服务端 udp_rt 对在房玩家 UDP 静默 >=5s 即标暂离（不分房间状态）
        private double _nextKeepaliveAt;
        private bool _keepaliveHelloSent;
        private readonly uint[] _kaTick = new uint[1];
        private readonly sbyte[] _kaSteer = new sbyte[1];
        private readonly byte[] _kaThr = new byte[1];
        private readonly byte[] _kaBrk = new byte[1];
        private readonly byte[] _kaBtn = new byte[1];

        // S4 预测（NetClock + Predictor）：开赛初始化、每帧推进、快照对账
        private readonly NetClock _netClock = new NetClock();
        private readonly Predictor _predictor = new Predictor();
        private bool _predictorEnabled;
        private bool _predAbandoned;
        private byte[] _tuningBlob;
        private byte[] _trackBlob;
        private TrackData _trackBlobFor;
        private readonly SnapshotBuffer.SampledKart[] _followSample = new SnapshotBuffer.SampledKart[SnapshotBuffer.MaxKarts];
        private readonly SnapshotBuffer.KartKin[] _latestKin = new SnapshotBuffer.KartKin[SnapshotBuffer.MaxKarts];
        private bool _netWarnFrame;
        // 对手呈现平滑（预测/Follow 统一时间轴路径）：差分速度前馈 + 向采样目标指数收敛；观战/回退路径直接对齐
        private const float OppSmoothTauSec = 0.09f;
        private const float OppSnapDist = 2.5f;
        private readonly float[] _oppSmoothX = new float[SnapshotBuffer.MaxKarts];
        private readonly float[] _oppSmoothZ = new float[SnapshotBuffer.MaxKarts];
        private readonly float[] _oppSmoothYaw = new float[SnapshotBuffer.MaxKarts];
        private readonly bool[] _oppSmoothValid = new bool[SnapshotBuffer.MaxKarts];
        private readonly double[] _oppSmoothLastNow = new double[SnapshotBuffer.MaxKarts];
        private float _lastSelfDisplayX;
        private float _lastSelfDisplayZ;
        // 连续有效 lead：预测推进目标与显示 tick 共用同一连续值，指数平滑追踪 NetClock.LeadTicks；
        // 升/降、单档/多档跳变都只表现为速率受限的速度变化（不越过预测前沿、不阶梯跳）
        private const double EffLeadTauSec = 0.5;
        private const double EffLeadMaxRatePerSec = 2.0; // 1/tau：显示速度偏差峰值 ±2 ticks/s ≈ ±6.7%
        private double _effLead;
        private bool _effLeadInit;
        private double _effLeadLastNow;
        private readonly List<double> _hardCorrTimes = new List<double>(8);

        // 方案3：高速接近短暂切 Follow（本地检测状态机；原因位在 Predictor.ProximityFollow）
        // QQ 飞车式碰撞同步：接近碰撞前不再切 Follow（改由预测端双边车车碰撞 + 对手残差混合 + 回滚平滑处理）；
        // 保留检测/释放代码与 ProximityDetector 测试，需要时可重新开启对比
        private static readonly bool ProxFollowEnabled = false;
        private const double ProxMinHoldSec = 0.2;   // 进入后最短保持（防一两帧抖动即退出）
        private const double ProxClearHoldSec = 0.2; // Follow 中威胁消失并持续该时长才释放原因位
        private const double ProxMaxHoldSec = 0.8;   // 最大保持上限（兜底强制释放，防冻结状态过久）
        private const double ProxCooldownSec = 0.3;  // 释放后冷却，避免同一次接触反复进出
        private bool _proxFollowActive;
        private double _proxEnterAt;
        private double _proxClearSince = -1.0;
        private double _proxCooldownUntil;

        // S4：本机统一视图 + 网络统计面板（NetStatsModel 每帧填充，F1 开关）
        private struct SelfView
        {
            public bool Valid;
            public bool FromPredict;
            public float X, Y, Z, Yaw, Speed;
            public byte DriftState, Flags, DriftCharge;
        }
        private SelfView _selfView;
        private NetStatsModel _netStatsModel;
        private NetStatsPanel _netStatsPanel;
        private float _raceSeconds;
        private float _statWindowSec;
        private double _lastStatsNow;
        private uint _statLastTxSeq;
        private uint _statLastAckSeq;
        private long _statLastReplays;
        private int _dlPrevTick;
        private int _dlWindowMissing;
        private int _dlWindowReceived;
        private float _uplinkLossEma;
        private float _downlinkGapPct;
        private float _replaysPerSec;

        // 采样/渲染/平滑度统计
        private readonly SnapshotBuffer.SampledKart[] _sampled = new SnapshotBuffer.SampledKart[SnapshotBuffer.MaxKarts];
        private readonly Vector3[] _prevPos = new Vector3[SnapshotBuffer.MaxKarts];
        private readonly float[] _prevYaw = new float[SnapshotBuffer.MaxKarts];
        private readonly bool[] _prevValid = new bool[SnapshotBuffer.MaxKarts];
        private double _maxStep;
        private float _maxYawStepDeg;
        // 1s 日志窗口内的最大单帧位移/转角（定位偶发抖动用；TK_DONE 仍用全程累计 _maxStep/_maxYawStepDeg）
        private double _winMaxStep;
        private double _winMaxSelfStep;
        private float _winMaxYawStepDeg;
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

        private static readonly string[] SlotColorNames = { "Red", "Blue", "Green", "Yellow" };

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
            if (_cam != null) _baseFov = _cam.fieldOfView;
            _sim = new NetSimulator { DelayMs = simDelayMs, LossPct = simLossPct };
            _udp = new UdpRt { Simulator = _sim };
            _kcp = new KcpChannel();
            _udp.OnKcpPacket += p => _kcp.Input(p);
            _kcp.OnMessage += HandleKcpMessage;
            _udp.OnSnapshot += HandleSnapshot;
            _buf = new SnapshotBuffer();
            _input = new LocalInput { Autopilot = autopilot, AutopilotSteer = autopilotSteer };
            _tcp = new TcpGate();
            _racers = new KartView[SnapshotBuffer.MaxKarts];
            _itemVisual = gameObject.AddComponent<ItemVisual>();

            TrackData track;
            string trackErr;
            if (TrackData.TryLoadDefault(out track, out trackErr))
            {
                _track = track;
                _pilot = new TrackPilot();
                TrackVisual.Build(_track);
                _itemVisual.Init(_track);
                Log($"[TK] track loaded id={_track.Id} points={_track.Points.Count} length={_track.Length:0.0} spawns={_track.Spawns.Count}");
            }
            else
            {
                Log($"[TK] track load failed: {trackErr} (fallback to S1 arena)");
                BuildArena();
            }
            SetOverviewCamera();

            _hudModel.TotalLaps = 2;
            _hudModel.TimeoutSeconds = 240;
            _lobbyModel.Visible = true;
            _lobbyModel.NameInput = playerName;
            _lobbyModel.RoomKeyInput = roomKey;
            _lobbyModel.SelectedAnimal = _selectedAnimal;
            _hud = gameObject.AddComponent<Hud>();
            _hud.Model = _hudModel;
            _hud.OnFinishChoice = OnFinishChoice;
            _minimapModel.Track = _track;
            _minimap = gameObject.AddComponent<Minimap>();
            _minimap.Model = _minimapModel;
            _lobby = gameObject.AddComponent<LobbyPanel>();
            _lobby.Model = _lobbyModel;
            _lobby.OnJoin = OnLobbyJoin;
            _lobby.OnReady = OnLobbyReady;
            _lobby.OnAnimalChanged = OnLobbyAnimalChanged;
            _lobby.OnReplayDownload = OnReplayDownloadClicked;
            _lobby.OnReplayPlay = OnReplayPlayClicked;
            _replayDialog = gameObject.AddComponent<ReplayDialog>();
            _replayDialog.Model = _replayDialogModel;
            _replayDialog.OnReplayDownloadPick = StartReplayDownload;
            _replayDialog.OnReplayPlayPick = TryEnterReplay;
            _replayDialog.OnReplayDialogRefresh = RefreshReplayDialog;
            _replayDialog.OnReplayDialogClose = () => { _replayDialogModel.Visible = false; };
            _replayPanel = gameObject.AddComponent<ReplayPanel>();
            _replayPanel.Model = _replayPanelModel;
            _replayPanel.OnTogglePlay = () => { if (_replayPlayback != null) _replayPlayback.TogglePlay(); };
            _replayPanel.OnSeek = sec =>
            {
                if (_replayPlayback != null)
                {
                    _replayPlayback.Seek(sec);
                    _replayBaseTickIndex = -1;
                }
            };
            _replayPanel.OnCycleSpeed = () => { if (_replayPlayback != null) _replayPlayback.CycleSpeed(); };
            _replayPanel.OnExitReplay = ExitReplay;
            _replayPanel.OnSelectSlot = slot => { if (_replayCamera != null) _replayCamera.TrySelectSlot(slot, _replayFinished); };

            _netStatsModel = new NetStatsModel();
            _netStatsPanel = gameObject.AddComponent<NetStatsPanel>();
            _netStatsPanel.Model = _netStatsModel;
            _lastStatsNow = Now;

            _wantRoom = autoJoin;
            Log($"[TK] start name={playerName} room={roomKey} tcp={tcpHost}:{tcpPort} udp={EffectiveUdpHost} delay={simDelayMs} loss={simLossPct}% autopilot={autopilot} autoJoin={autoJoin} autoReady={autoReady}");
            ConnectAndLogin();
        }

        private void Update()
        {
            double now = Now;
            // S4：F1 开关网络统计面板（仅新 Input System）
            if (_netStatsModel != null && Keyboard.current != null && Keyboard.current.f1Key.wasPressedThisFrame)
            {
                _netStatsModel.Visible = !_netStatsModel.Visible;
            }
            PumpTcp(now);
            if (_inReplay)
            {
                // S5 回放：不跑 UDP/KCP 与实时比赛/大厅逻辑；TCP 断线/重连照常保持控制面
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
                UpdateReplay(Time.deltaTime);
                SyncModels(now);
                UpdateNetStats(now);
                if (runSeconds > 0f && now - _startedAt >= runSeconds)
                {
                    FinishAndQuit();
                }
                return;
            }
            UpdateGameplayCursor();
            _udp.Poll(now);
            if (_kcp != null) _kcp.Update(now);

            if (dropTcpAtSeconds > 0f && !_dropSimulated && now - _startedAt >= dropTcpAtSeconds)
            {
                _dropSimulated = true;
                Log($"[TK] simulate tcp drop t={now - _startedAt:0.0}s");
                _tcp.Close();
            }

            if (_renameReconnectAt > 0 && now >= _renameReconnectAt)
            {
                _renameReconnectAt = 0;
                Log("[TK] lobby rename reconnect");
                ConnectAndLogin();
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

            if (_phase == Phase.Online && _wantRoom && !_inRoom && !_joinPending && _retryJoinAt > 0 && now >= _retryJoinAt)
            {
                SendJoinRoom();
            }

            if (_raceActive)
            {
                if (_spectating && !_raceOver) HandleSpectateMouse();
                UpdateInput(now);
                UpdateProximityFollow(now);
                RefreshSelfView(now);
                UpdateRacers(now);
                LogStatus(now);
            }
            else
            {
                RefreshSelfView(now);
                UpdateLobbyKeepalive(now);
            }
            // 最后完赛者：成绩弹窗（「继续」）展示期到 → 自动跳战绩面板并通知服务端广播 results_show
            if (_finishFinalWait && now >= _finishFinalDeadline)
            {
                FinishContinue("timer");
                SendFinishContinue();
            }
            // 提前完赛者等待结算兜底：results_show 未在 coast_s + 0.5s 内到达时自行显示战绩面板
            if (_resultsWaitCoast && _finishPendingView != null && now >= _resultsWaitDeadline)
            {
                FinishContinue("fallback");
            }
            if (_itemVisual != null) _itemVisual.Tick((float)now, Time.deltaTime);
            if (_itemToastRemaining > 0f)
            {
                _itemToastRemaining -= Time.deltaTime;
                if (_itemToastRemaining <= 0f)
                {
                    _itemToastRemaining = 0f;
                    _itemToast = "";
                }
            }
            SyncModels(now);
            UpdateNetStats(now);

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
                    case "--tk-finish": _finishChoiceAuto = (v == "spectate" || v == "continue") ? v : ""; break;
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
            if ((s = JsonLite.GetString(json, "finish_action")) != null) _finishChoiceAuto = (s == "spectate" || s == "continue") ? s : "";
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
            _nameForLogin = playerName;
            _sawSnapshot = false;
            _joinPending = false;
            _retryJoinAt = 0;
            _renameReconnectAt = 0;
            _inRoom = false;
            _roomState = "";
            _manualReadyCancel = false;
            _joinedKey = "";
            _roomMembers.Clear();
            _notice = "";
            ClearRaceState();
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
                // 断线重连/改名：带旧 token 请求服务端恢复暂离中的会话（保留房间座位；resume 时更新昵称）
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
            Dictionary<string, object> msg;
            try
            {
                msg = MiniJson.AsObject(MiniJson.Parse(json));
            }
            catch (Exception e)
            {
                Log("[TK] bad tcp json: " + e.Message + " raw=" + json);
                return;
            }
            if (msg == null)
            {
                Log("[TK] bad tcp json: not an object raw=" + json);
                return;
            }
            string type = MiniJson.Str(msg, "type", "");
            switch (type)
            {
                case "session": OnSession(msg); break;
                case "room_joined": OnRoomJoined(msg); break;
                case "room_state": OnRoomState(msg); break;
                case "countdown":
                    _countdownStart = now;
                    _countdownSeconds = (int)MiniJson.Long(msg, "seconds", 3);
                    if (_countdownSeconds <= 0) _countdownSeconds = 3;
                    if (_inRoom) _roomState = "Countdown";
                    Log($"[TK] countdown seconds={_countdownSeconds}");
                    break;
                case "race_start": OnRaceStartMsg(msg, now); break;
                case "tuning_update": OnTuningUpdate(msg); break;
                case "lap":
                    Log($"[TK] lap id={MiniJson.Long(msg, "id")} laps_done={MiniJson.Long(msg, "laps_done")} lap_ms={MiniJson.Long(msg, "lap_ms")}");
                    break;
                case "finish": OnFinishMsg(msg); break;
                case "rank_change": LogRankChange(msg); break;
                case "race_end": OnRaceEnd(msg); break;
                case "results_show": OnResultsShow(); break;
                case "room_kicked": OnRoomKicked(msg, now); break;
                case "error": OnServerError(msg, now); break;
                case "ping": OnServerPing(msg); break;
                case "pong": break; // 客户端主动 ping 的回包（S2 客户端不主动发，忽略）
                case "replay_list": OnReplayList(msg); break;
                case "replay_chunk": OnReplayChunk(msg); break;
                default: Log("[TK] tcp msg " + json); break;
            }
        }

        private void OnSession(Dictionary<string, object> msg)
        {
            _playerId = (int)MiniJson.Long(msg, "player_id", -1);
            long token = MiniJson.Long(msg, "token", 0);
            bool resumed = MiniJson.Bool(msg, "resumed", false);
            _udpPort = (int)MiniJson.Long(msg, "udp_port", 0);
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
            if (_nameForLogin != playerName)
            {
                // 连接过程中手动大厅改了昵称：带 token 立即重连，让服务端 resume 更新 name_
                Log($"[TK] lobby rename {_nameForLogin} -> {playerName}, reconnecting to update session name");
                _joinPending = false;
                _retryJoinAt = 0;
                ConnectAndLogin();
                return;
            }
            // 新 token → 重开 UDP 端点（seq 从 HELLO=0 重新开始）并重建 KCP 会话
            // 回放中重连仅恢复 TCP 会话，不打开 UDP/KCP、不发 HELLO
            if (!_inReplay)
            {
                if (!_udp.Open(EffectiveUdpHost, _udpPort, _tokenHash))
                {
                    Log($"[TK] udp open failed: {EffectiveUdpHost}:{_udpPort} {_udp.LastError}");
                }
                else
                {
                    OpenKcp();
                }
            }
            _keepaliveHelloSent = false;
            _nextKeepaliveAt = 0;
            if ((autoJoin || _wantRoom) && !_inReplay)
            {
                SendJoinRoom();
            }
        }

        private void OnServerPing(Dictionary<string, object> msg)
        {
            // 控制面心跳（规格 §5.3/§5.5）：5s 一次 ping，立即回 pong（t 回显）；15s 无 pong 服务端会断开并暂离
            _pingsRx++;
            object tv;
            if (msg.TryGetValue("t", out tv) && tv is double)
            {
                double t = (double)tv;
                SendTcp("{\"type\":\"pong\",\"t\":" + t.ToString("0.######", CultureInfo.InvariantCulture) + "}");
            }
            else if (tv is string)
            {
                SendTcp("{\"type\":\"pong\",\"t\":\"" + EscapeJson((string)tv) + "\"}");
            }
            else
            {
                SendTcp("{\"type\":\"pong\"}");
            }
        }

        private void SendJoinRoom()
        {
            _joinPending = true;
            _retryJoinAt = 0;
            _selectedAnimal = NormalizeAnimal(_selectedAnimal);
            SendTcp("{\"type\":\"join_room\",\"key\":\"" + EscapeJson(roomKey) + "\",\"animal\":\"" + _selectedAnimal + "\"}");
            Log($"[TK] join_room sent key={roomKey} name={playerName} animal={_selectedAnimal}");
        }

        private void SendReady(bool value)
        {
            if (value) SendTcp("{\"type\":\"ready\"}");
            else SendTcp("{\"type\":\"ready\",\"value\":false}");
            Log($"[TK] ready sent value={(value ? "true" : "false")}");
        }

        private void ApplyRoomMembers(Dictionary<string, object> msg, bool rebuildSlotNames)
        {
            _roomMembers.Clear();
            List<object> arr = MiniJson.AsArray(msg != null && msg.ContainsKey("members") ? msg["members"] : null);
            bool foundLocal = false;
            string localAnimal = DefaultAnimal;
            if (arr != null)
            {
                for (int i = 0; i < arr.Count; i++)
                {
                    Dictionary<string, object> m = MiniJson.AsObject(arr[i]);
                    if (m == null) continue;
                    var member = new MemberRow
                    {
                        Id = MiniJson.Long(m, "id", -1),
                        Name = MiniJson.Str(m, "name", ""),
                        Ready = MiniJson.Bool(m, "ready", false),
                        Offline = MiniJson.Bool(m, "offline", false),
                        Animal = NormalizeAnimal(MiniJson.Str(m, "animal", DefaultAnimal)),
                    };
                    _roomMembers.Add(member);
                    if (member.Id == _playerId)
                    {
                        foundLocal = true;
                        localAnimal = member.Animal;
                    }
                }
            }
            if (foundLocal)
            {
                // 以服务端回传的成员 animal 为准（覆盖本地乐观值）
                _confirmedAnimal = localAnimal;
                _selectedAnimal = localAnimal;
            }
            _animalSetPending = false;
            if (rebuildSlotNames) RebuildSlotNames();
        }

        private void RebuildSlotNames()
        {
            _slotNames.Clear();
            _slotAnimals.Clear();
            if (_inReplay && _replayFile != null)
            {
                // 回放中（含重连触发的 ClearRaceState）：名册固定取回放文件 roster
                for (int i = 0; i < _replayFile.Roster.Length; i++)
                {
                    _slotNames.Add(_replayFile.Roster[i].Name ?? "");
                    _slotAnimals.Add(NormalizeAnimal(_replayFile.Roster[i].Animal));
                }
                return;
            }
            for (int i = 0; i < _roomMembers.Count; i++)
            {
                _slotNames.Add(_roomMembers[i].Name);
                _slotAnimals.Add(NormalizeAnimal(_roomMembers[i].Animal));
            }
        }

        private void OnRoomJoined(Dictionary<string, object> msg)
        {
            long roomId = MiniJson.Long(msg, "room_id", -1);
            string st = MiniJson.Str(msg, "state", null);
            ApplyRoomMembers(msg, !_raceActive);
            _inRoom = true;
            _wantRoom = true;
            _joinPending = false;
            _retryJoinAt = 0;
            _manualReadyCancel = false;
            _notice = "";
            _joinedKey = roomKey;
            _keepaliveHelloSent = false;
            _nextKeepaliveAt = 0;
            if (!string.IsNullOrEmpty(st)) _roomState = st;
            else if (string.IsNullOrEmpty(_roomState)) _roomState = "Ready";
            Log($"[TK] room_joined room_id={roomId} key={_joinedKey} pid={_playerId} state={_roomState} members={_roomMembers.Count}");
            if (_roomState == "Racing" || _roomState == "Countdown")
            {
                // Racing：请求观战 race_start{spectator=true}；Countdown：恢复准备（离线会清 ready）
                SendReady(true);
            }
            else if (autoReady && _roomState == "Ready")
            {
                SendReady(true);
            }
        }

        private void OnRoomState(Dictionary<string, object> msg)
        {
            string prevState = _roomState;
            string state = MiniJson.Str(msg, "state", "?");
            string key = MiniJson.Str(msg, "room_key", null);
            if (!string.IsNullOrEmpty(key)) _joinedKey = key;
            ApplyRoomMembers(msg, !_raceActive);
            _roomState = state;
            Log($"[TK] room_state state={state} members={_roomMembers.Count}");
            if (state == "Ready")
            {
                _countdownStart = -1;
                _goUntil = 0;
                if (_raceActive || _raceEndView != null) ClearRaceState();
                ClearItemWorld();
                if (autoReady && _inRoom && !_manualReadyCancel && prevState != "" && prevState != "Ready")
                {
                    SendReady(true);
                }
            }
        }

        private void OnRoomKicked(Dictionary<string, object> msg, double now)
        {
            string reason = MiniJson.Str(msg, "reason", "?");
            Log($"[TK] room_kicked reason={reason}");
            _inRoom = false;
            _joinPending = false;
            _roomState = "";
            _manualReadyCancel = false;
            _joinedKey = "";
            _roomMembers.Clear();
            _notice = reason == "race_end_offline"
                ? "已被移出房间（离线超时）" + (autoJoin ? "，稍后自动重新进入" : "，请重新进入房间")
                : "已被移出房间：" + reason;
            ClearRaceState();
            _kcp?.Close();
            _udp.Close();
            if (autoJoin)
            {
                _wantRoom = true;
                _retryJoinAt = now + 1.5;
                Log("[TK] kicked out, will rejoin automatically");
            }
            else
            {
                _wantRoom = false;
            }
        }

        private void OnServerError(Dictionary<string, object> msg, double now)
        {
            string code = MiniJson.Str(msg, "code", "?");
            Log($"[TK] error code={code} phase={_phase} race={_raceActive}");
            // S5：回放错误码路由（下载/列表弹窗状态提示；不进入下面的 join/notice 分支）
            if (code == "REPLAY_NOT_FOUND" || code == "REPLAY_UNAVAILABLE" || code == "REPLAY_READ_FAILED")
            {
                string zh = code == "REPLAY_NOT_FOUND" ? "未找到回放" : (code == "REPLAY_UNAVAILABLE" ? "回放服务不可用" : "读取回放失败");
                string errId = MiniJson.Str(msg, "id", "");
                Log($"[TK] REPLAY_DL_ERR code={code} id={errId}");
                if (_dlActive) FailReplayDownload(zh);
                else _replayDialogModel.StatusText = zh;
                return;
            }
            _joinPending = false;
            if (_animalSetPending)
            {
                // set_animal 被拒绝：保持服务端值，不改变本地已确认动物
                _animalSetPending = false;
                _selectedAnimal = _confirmedAnimal;
                _lobbyModel.SelectedAnimal = _confirmedAnimal;
                Log($"[TK] animal set rejected code={code}, kept={_confirmedAnimal}");
                _notice = "切换动物失败：" + code;
                return;
            }
            if (_raceActive && (code == "NOT_FINISHED" || code == "BAD_ACTION" || code == "NOT_RACING"))
            {
                // finish_action 被拒绝（如结算瞬间竞态）：仅记录，不影响大厅提示与自动重连
                Log($"[TK] finish_action rejected code={code}");
                return;
            }
            if (code == "IN_RACE")
            {
                _inRoom = false;
                _notice = "房间正在比赛或结算中，稍后自动重试";
                if (autoJoin || _wantRoom)
                {
                    _wantRoom = true;
                    _retryJoinAt = now + 2.0;
                }
            }
            else if (code == "ROOM_FULL")
            {
                _inRoom = false;
                _notice = "房间已满（最多 4 人）";
                if (autoJoin)
                {
                    _wantRoom = true;
                    _retryJoinAt = now + 5.0;
                }
                else
                {
                    _wantRoom = false;
                }
            }
            else if (code == "ALREADY_IN_ROOM")
            {
                _notice = "已在其他房间中";
                _wantRoom = false;
            }
            else if (code == "NOT_IN_ROOM")
            {
                _notice = "当前不在房间中";
            }
            else
            {
                _notice = "服务器错误：" + code;
                if (!autoJoin) _wantRoom = false;
            }
        }

        // ---------------- S5 回放：下载 / 列表 / 弹窗数据 ----------------

        /// <summary>回放本地目录：与 FindRuntimeConfig 同样从 Application.dataPath 向上最多 5 层找 runtime-data（或 client.json），
        /// 命中则用其下 replays；未命中用 cwd/runtime-data/replays；异常回退 persistentDataPath/replays；结果缓存，不抛异常。</summary>
        private string ResolveReplayDir()
        {
            if (!string.IsNullOrEmpty(_replayDirCache)) return _replayDirCache;
            string p = null;
            try
            {
                var dir = new DirectoryInfo(Application.dataPath);
                for (int i = 0; i < 5 && dir != null; i++, dir = dir.Parent)
                {
                    string rd = Path.Combine(dir.FullName, "runtime-data");
                    if (Directory.Exists(rd) || File.Exists(Path.Combine(rd, "client.json")))
                    {
                        p = Path.Combine(rd, "replays");
                        break;
                    }
                }
                if (p == null) p = Path.Combine(Directory.GetCurrentDirectory(), "runtime-data", "replays");
                Directory.CreateDirectory(p);
                _replayDirCache = p;
                return p;
            }
            catch
            {
                p = Path.Combine(Application.persistentDataPath, "replays");
                try { Directory.CreateDirectory(p); } catch { }
                _replayDirCache = p;
                return p;
            }
        }

        /// <summary>回放 id 白名单校验（仅 a-z、0-9、_，防路径穿越），非法返回 null。</summary>
        private static string ReplayLocalPath(string dir, string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            for (int i = 0; i < id.Length; i++)
            {
                char c = id[i];
                bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_';
                if (!ok) return null;
            }
            return Path.Combine(dir, id + ".tkr");
        }

        private ReplayServerRow FindReplayServerRow(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            for (int i = 0; i < _replayDialogModel.ServerRows.Count; i++)
            {
                if (_replayDialogModel.ServerRows[i].Id == id) return _replayDialogModel.ServerRows[i];
            }
            return null;
        }

        private void OnReplayDownloadClicked()
        {
            _replayDialogModel.Mode = ReplayDialogMode.Download;
            _replayDialogModel.ServerRows.Clear();
            _replayDialogModel.LocalRows.Clear();
            _replayDialogModel.StatusText = "正在获取列表…";
            _replayDialogModel.Visible = true;
            SendTcp("{\"type\":\"replay_list\"}");
        }

        private void OnReplayPlayClicked()
        {
            _replayDialogModel.Mode = ReplayDialogMode.Play;
            _replayDialogModel.ServerRows.Clear();
            _replayDialogModel.Visible = true;
            ScanLocalReplays();
            _replayDialogModel.StatusText = "";
        }

        private void StartReplayDownload(string id)
        {
            if (_dlActive)
            {
                _replayDialogModel.StatusText = "正在下载中";
                return;
            }
            string dir = ResolveReplayDir();
            if (ReplayLocalPath(dir, id) == null)
            {
                _replayDialogModel.StatusText = "无效的回放编号";
                return;
            }
            _dlTotal = 0;
            _dlSize = 0;
            _dlReceived = 0;
            _dlChunks = null;
            _dlHave = null;
            _dlActive = true;
            _dlId = id;
            ReplayServerRow row = FindReplayServerRow(id);
            if (row == null)
            {
                row = new ReplayServerRow { Id = id };
                _replayDialogModel.ServerRows.Add(row);
            }
            row.State = ReplayRowState.Downloading;
            row.Progress = 0f;
            row.Error = "";
            _replayDialogModel.StatusText = "正在下载 " + id + "…";
            // id 已过白名单（仅 a-z0-9_），可直接拼 JSON
            SendTcp("{\"type\":\"replay_download\",\"id\":\"" + id + "\"}");
        }

        private void OnReplayList(Dictionary<string, object> msg)
        {
            _replayDialogModel.ServerRows.Clear();
            List<object> arr = MiniJson.AsArray(msg != null && msg.ContainsKey("items") ? msg["items"] : null);
            string dir = ResolveReplayDir();
            if (arr != null)
            {
                for (int i = 0; i < arr.Count; i++)
                {
                    Dictionary<string, object> it = MiniJson.AsObject(arr[i]);
                    if (it == null) continue;
                    string id = MiniJson.Str(it, "id", "");
                    if (string.IsNullOrEmpty(id)) continue;
                    string players;
                    List<object> pl = it.ContainsKey("players") ? MiniJson.AsArray(it["players"]) : null;
                    if (pl != null)
                    {
                        var psb = new StringBuilder();
                        for (int j = 0; j < pl.Count; j++)
                        {
                            if (j > 0) psb.Append(',');
                            string pn = pl[j] as string;
                            if (pn != null) psb.Append(pn);
                        }
                        players = psb.ToString();
                    }
                    else
                    {
                        players = MiniJson.Str(it, "players", "");
                    }
                    var row = new ReplayServerRow
                    {
                        Id = id,
                        Time = MiniJson.Long(it, "time", 0),
                        Room = MiniJson.Str(it, "room", ""),
                        Track = MiniJson.Str(it, "track", ""),
                        Players = players,
                        DurationMs = (int)MiniJson.Long(it, "duration_ms", 0),
                        Size = MiniJson.Long(it, "size", 0),
                    };
                    if (_dlActive && id == _dlId)
                    {
                        // 正在下载的行：保留 Downloading 状态与进度
                        row.State = ReplayRowState.Downloading;
                        row.Progress = _dlSize > 0 ? Mathf.Clamp01((float)_dlReceived / _dlSize) : 0f;
                    }
                    else
                    {
                        string lp = ReplayLocalPath(dir, id);
                        if (lp != null && File.Exists(lp) && ReplayFile.ReadMeta(lp, out _, out _))
                        {
                            row.State = ReplayRowState.Downloaded;
                            row.Progress = 1f;
                        }
                        else
                        {
                            row.State = ReplayRowState.None;
                            row.Progress = 0f;
                        }
                    }
                    _replayDialogModel.ServerRows.Add(row);
                }
            }
            if (_dlActive)
            {
                float dlProgress = _dlSize > 0 ? Mathf.Clamp01((float)_dlReceived / _dlSize) : 0f;
                _replayDialogModel.StatusText = _dlSize > 0
                    ? "正在下载 " + Mathf.RoundToInt(dlProgress * 100f) + "%…"
                    : "正在下载 " + _dlId + "…";
            }
            else
            {
                _replayDialogModel.StatusText = _replayDialogModel.ServerRows.Count == 0 ? "暂无可用回放" : "";
            }
        }

        private void OnReplayChunk(Dictionary<string, object> msg)
        {
            if (!_dlActive || MiniJson.Str(msg, "id", "") != _dlId) return;
            long seqL = MiniJson.Long(msg, "seq", -1);
            long totalL = MiniJson.Long(msg, "total", 0);
            long sizeL = MiniJson.Long(msg, "size", -1);
            if (totalL < 1 || totalL > 100000 || seqL < 0 || seqL >= totalL || sizeL < 0 || sizeL > int.MaxValue)
            {
                FailReplayDownload("BAD_CHUNK");
                return;
            }
            if (_dlChunks == null || _dlHave == null)
            {
                _dlTotal = (int)totalL;
                _dlSize = sizeL;
                _dlChunks = new byte[_dlTotal][];
                _dlHave = new bool[_dlTotal];
                _dlReceived = 0;
            }
            else if ((int)totalL != _dlTotal || sizeL != _dlSize)
            {
                FailReplayDownload("BAD_CHUNK");
                return;
            }
            int seq = (int)seqL;
            if (_dlHave[seq]) return; // 重复块：忽略，不重复累计
            string b64 = MiniJson.Str(msg, "data", "");
            byte[] raw;
            try
            {
                raw = Convert.FromBase64String(b64);
            }
            catch
            {
                FailReplayDownload("BAD_BASE64");
                return;
            }
            long chunkOff = seq * (long)ReplayChunkSize;
            int expect = (int)Math.Min((long)ReplayChunkSize, _dlSize - chunkOff);
            if (raw.Length != expect)
            {
                FailReplayDownload("BAD_CHUNK_LEN");
                return;
            }
            _dlChunks[seq] = raw;
            _dlHave[seq] = true;
            _dlReceived += raw.Length;
            float progress = _dlSize > 0 ? Mathf.Clamp01((float)_dlReceived / _dlSize) : 1f;
            ReplayServerRow row = FindReplayServerRow(_dlId);
            if (row != null) row.Progress = progress;
            _replayDialogModel.StatusText = "正在下载 " + Mathf.RoundToInt(progress * 100f) + "%…";
            if (_dlReceived != _dlSize) return;
            // 收齐判定：全块到位才拼装，缺块继续等待
            for (int i = 0; i < _dlHave.Length; i++)
            {
                if (!_dlHave[i]) return;
            }
            byte[] all = new byte[(int)_dlSize];
            long off = 0;
            for (int i = 0; i < _dlTotal; i++)
            {
                byte[] part = _dlChunks[i];
                if (part == null)
                {
                    FailReplayDownload("BAD_CHUNK");
                    return;
                }
                Buffer.BlockCopy(part, 0, all, (int)off, part.Length);
                off += part.Length;
            }
            if (off != _dlSize)
            {
                FailReplayDownload("BAD_CHUNK");
                return;
            }
            ReplayFile file;
            string perr;
            if (!ReplayFile.Parse(all, out file, out perr))
            {
                FailReplayDownload("PARSE_FAIL");
                return;
            }
            string target = ReplayLocalPath(ResolveReplayDir(), _dlId);
            if (target == null)
            {
                FailReplayDownload("BAD_CHUNK");
                return;
            }
            string tmp = target + ".tmp";
            try
            {
                File.WriteAllBytes(tmp, all);
                // File.Move(src, dst, overwrite) 不在 .NET Standard 2.1：Copy+Delete 等价覆盖已有同名文件
                File.Copy(tmp, target, true);
                File.Delete(tmp);
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                FailReplayDownload("WRITE_FAILED");
                return;
            }
            ReplayServerRow done = FindReplayServerRow(_dlId);
            if (done != null)
            {
                done.State = ReplayRowState.Downloaded;
                done.Progress = 1f;
                done.Error = "";
            }
            _replayDialogModel.StatusText = "下载完成：" + _dlId;
            Log($"[TK] REPLAY_DL_OK id={_dlId} size={all.Length} frames={file.FrameCount} events={file.EventCount}");
            _dlActive = false;
            _dlId = "";
            _dlChunks = null;
            _dlHave = null;
        }

        private void FailReplayDownload(string reason)
        {
            string id = _dlId;
            if (!string.IsNullOrEmpty(id))
            {
                ReplayServerRow row = FindReplayServerRow(id);
                if (row == null)
                {
                    row = new ReplayServerRow { Id = id };
                    _replayDialogModel.ServerRows.Add(row);
                }
                row.State = ReplayRowState.Failed;
                row.Error = reason;
                _replayDialogModel.StatusText = "下载失败：" + reason;
                Log($"[TK] REPLAY_DL_FAIL id={id} reason={reason}");
                string lp = ReplayLocalPath(ResolveReplayDir(), id);
                if (lp != null)
                {
                    try { if (File.Exists(lp + ".tmp")) File.Delete(lp + ".tmp"); } catch { }
                }
            }
            _dlActive = false;
            _dlId = "";
            _dlChunks = null;
            _dlHave = null;
        }

        private void ScanLocalReplays()
        {
            _replayDialogModel.LocalRows.Clear();
            string dir = ResolveReplayDir();
            string[] files;
            try { files = Directory.GetFiles(dir, "*.tkr"); }
            catch { files = new string[0]; }
            for (int i = 0; i < files.Length; i++)
            {
                string path = files[i];
                string id = Path.GetFileNameWithoutExtension(path);
                ReplayMeta meta;
                string err;
                bool ok = ReplayFile.ReadMeta(path, out meta, out err);
                long time = ParseReplayIdTime(id);
                if (time <= 0)
                {
                    try { time = new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeSeconds(); }
                    catch { time = 0; }
                }
                _replayDialogModel.LocalRows.Add(new ReplayLocalRow
                {
                    Id = id,
                    Path = path,
                    Time = time,
                    Room = ok ? meta.RoomKey : "",
                    Track = ok ? meta.TrackId : "",
                    Players = ok ? JoinRosterNames(meta.Roster) : "",
                    DurationMs = ok ? meta.DurationMs : 0,
                    Size = ok ? meta.Size : SafeFileLength(path),
                    Valid = ok,
                    Error = ok ? "" : (string.IsNullOrEmpty(err) ? "损坏的回放文件" : err),
                });
            }
            _replayDialogModel.LocalRows.Sort((a, b) =>
            {
                int c = b.Time.CompareTo(a.Time);
                return c != 0 ? c : string.CompareOrdinal(b.Id, a.Id);
            });
        }

        private void RefreshReplayDialog()
        {
            if (_replayDialogModel.Mode == ReplayDialogMode.Download)
            {
                if (_dlActive)
                {
                    _replayDialogModel.StatusText = "正在下载…";
                    return;
                }
                _replayDialogModel.ServerRows.Clear();
                _replayDialogModel.StatusText = "正在获取列表…";
                SendTcp("{\"type\":\"replay_list\"}");
            }
            else if (_replayDialogModel.Mode == ReplayDialogMode.Play)
            {
                ScanLocalReplays();
                _replayDialogModel.StatusText = "";
            }
        }

        /// <summary>播放回放：校验文件与赛道指纹（TrackHash + TrackId 双重比对），通过后离开房间/清实时状态并进入回放状态机。</summary>
        private void TryEnterReplay(string path)
        {
            if (_raceActive || _inReplay)
            {
                _replayDialogModel.StatusText = "比赛中无法播放回放";
                return;
            }
            string id = Path.GetFileNameWithoutExtension(path);
            byte[] data;
            try
            {
                data = File.ReadAllBytes(path);
            }
            catch
            {
                _replayDialogModel.StatusText = "回放文件损坏：读取失败";
                return;
            }
            ReplayFile file;
            string perr;
            if (!ReplayFile.Parse(data, out file, out perr))
            {
                _replayDialogModel.StatusText = "回放文件损坏：" + perr;
                Log($"[TK] REPLAY_REJECT id={id} reason=parse");
                return;
            }
            if (_track == null)
            {
                _replayDialogModel.StatusText = "赛道未加载，无法播放";
                return;
            }
            ulong blobHash = ReplayFile.ComputeTrackHash(_track.BuildBlob());
            if (blobHash != file.TrackHash || !string.Equals(file.TrackId, _track.Id, StringComparison.Ordinal))
            {
                _replayDialogModel.StatusText = "赛道不匹配，无法播放";
                Log($"[TK] REPLAY_REJECT id={id} reason=track_hash");
                return;
            }
            // 校验通过：进入回放状态机
            if (_raceActive || _inReplay || file == null) return;
            _autoJoinBeforeReplay = _inRoom || _wantRoom || autoJoin;
            if (_inRoom || _wantRoom)
            {
                SendTcp("{\"type\":\"leave_room\"}");
                _wantRoom = false;
                _joinPending = false;
                _retryJoinAt = 0;
                _inRoom = false;
                _roomState = "";
                _joinedKey = "";
                _roomMembers.Clear();
                _notice = "";
                _renameReconnectAt = 0;
                _kcp?.Close();
                _udp.Close();
            }
            _replayId = id;
            _replayFile = file;
            _inReplay = true;
            ClearRaceState();
            ClearItemWorld();
            for (int i = 0; i < _racers.Length; i++)
            {
                if (_racers[i] != null)
                {
                    Destroy(_racers[i].gameObject);
                    _racers[i] = null;
                }
            }
            RebuildSlotNames();
            _replayPlayback = new ReplayPlayback(file);
            _replayCamera = new ReplayCameraController(file.NKarts, _baseFov);
            _replayBaseTickIndex = -1;
            _replaySampledCount = 0;
            _replayEvents.Clear();
            for (int i = 0; i < _replayFinished.Length; i++)
            {
                _replayFinished[i] = false;
                _replayRanks[i] = 0;
            }
            _itemToast = "";
            _itemToastRemaining = 0f;
            _lobbyModel.Visible = false;
            _replayDialogModel.Visible = false;
            _replayDialogModel.StatusText = "";
            _replayPanelModel.Visible = true;
            _replayPanelModel.Cars.Clear();
            _replayPanelModel.Time = 0f;
            _replayPanelModel.Duration = _replayPlayback.Duration;
            _replayPanelModel.Playing = true;
            _replayPanelModel.Speed = 1;
            _replayPanelModel.FreeMode = false;
            _replayPanelModel.FocusSlot = 0;
            _replayCursorShown = false;
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
            if (_cam != null) _cam.fieldOfView = _baseFov;
            Log($"[TK] REPLAY_START id={id} frames={file.FrameCount} events={file.EventCount} hash={file.TrackHash:x16}");
        }

        /// <summary>S5：回放播放每帧驱动——时间轴推进/采样/基帧道具/HUD/车辆/事件 toast/输入（跟车·自由视角）/面板模型。</summary>
        private void UpdateReplay(float dt)
        {
            if (_replayPlayback == null || _replayFile == null || _replayCamera == null) return;
            // Slider 拖动中不 Advance：时间由 OnSeek 驱动（OnSeek 内已 Seek 并置 _replayBaseTickIndex = -1）
            if (_replayPanel == null || !_replayPanel.Dragging) _replayPlayback.Advance(dt);
            int n = _replayPlayback.Sample(_replaySampledKarts);
            _replaySampledCount = n;
            int nk = _replayFile.NKarts;
            int totalLaps = _replayFile.TotalLaps > 0 ? _replayFile.TotalLaps : 2;
            for (int slot = 0; slot < _replayFinished.Length; slot++)
            {
                if (slot < nk && slot < n)
                {
                    SnapshotBuffer.SampledKart fk = _replaySampledKarts[slot];
                    _replayFinished[slot] = (fk.Flags & KartFlagHidden) != 0 || fk.LapsDone >= totalLaps;
                    _replayRanks[slot] = fk.Rank;
                }
                else
                {
                    _replayFinished[slot] = slot < nk;
                    _replayRanks[slot] = 0;
                }
            }
            int baseIdx = _replayPlayback.BaseFrameIndex;
            if (_replayBaseTickIndex != baseIdx)
            {
                if (_replayPlayback.TryGetBaseFrame(out uint bTick, out Protocol.KartState[] bKarts, out ushort bBox,
                        out Protocol.SnapshotMissile[] bMis, out Protocol.SnapshotBanana[] bBan))
                {
                    _replayBaseTickIndex = baseIdx;
                    _latestTick = bTick;
                    if (_itemVisual != null) _itemVisual.ApplySnapshot(bBox, bMis, bBan, bKarts, _replayPlayback.Time);
                }
            }
            int nev = _replayPlayback.UpdateEvents(_replayEvents);
            for (int i = 0; i < nev; i++)
            {
                Protocol.TkEvent ev = _replayEvents[i];
                Log($"[TK] REPLAY_EVENT t={_replayPlayback.Time:0.000} type={ev.Type} slot={ev.Slot} a={ev.A} b={ev.B} c={ev.C} tick={ev.Tick}");
                if (ev.Slot == _replayCamera.FollowSlot)
                {
                    string toast = null;
                    switch (ev.Type)
                    {
                        case Protocol.EvtItemGet: toast = "获得 " + HudMath.ItemDisplayName(ev.B); break;
                        case Protocol.EvtItemUse: toast = "使用了 " + HudMath.ItemDisplayName(ev.A); break;
                        case Protocol.EvtHit: toast = "被 " + HudMath.ItemDisplayName(ev.A) + " 命中！"; break;
                    }
                    if (!string.IsNullOrEmpty(toast))
                    {
                        _itemToast = toast;
                        _itemToastRemaining = 2f;
                    }
                }
            }
            _replayEvents.Clear();
            if (_itemToastRemaining > 0f && _replayPlayback.Playing)
            {
                _itemToastRemaining -= dt * _replayPlayback.Speed;
                if (_itemToastRemaining <= 0f)
                {
                    _itemToastRemaining = 0f;
                    _itemToast = "";
                }
            }

            // 当前跟车目标刚完赛 → 自动切到名次最靠前的未完赛车（实时观战同款逻辑）；自由视角不打断
            if (_replayCamera.Mode == ReplayCameraMode.Follow)
            {
                int oldFollow = _replayCamera.FollowSlot;
                if (_replayCamera.EnsureFollowUnfinished(_replayFinished, _replayRanks))
                {
                    Log($"[TK] REPLAY_FOLLOW_AUTO from={oldFollow} to={_replayCamera.FollowSlot} reason=finished");
                }
            }

            // 车辆渲染：按当前回放时刻，已完赛车不再显示（与实时客户端一致：flags bit3 / 圈数达标）；
            // 未完赛车正常显示；拖动进度条/回退到完赛前时完赛车会重新出现
            for (int slot = 0; slot < nk; slot++)
            {
                if (_replayFinished[slot])
                {
                    KartView fr = _racers[slot];
                    if (fr != null && fr.gameObject.activeSelf) fr.gameObject.SetActive(false);
                    continue;
                }
                EnsureRacer((byte)slot);
                KartView r = _racers[slot];
                if (r == null) continue;
                if (!r.gameObject.activeSelf) r.gameObject.SetActive(true);
                if (slot < n)
                {
                    SnapshotBuffer.SampledKart k = _replaySampledKarts[slot];
                    r.Apply(k.X, k.Y, k.Z, k.Yaw, k.Speed, k.Extrapolated, k.DriftState, k.Flags, k.DriftCharge);
                }
            }
            if (_itemVisual != null)
            {
                _itemVisual.Tick(_replayPlayback.Time, _replayPlayback.Playing ? dt * _replayPlayback.Speed : 0f);
            }

            // 输入（仅新 Input System）
            Keyboard kb = Keyboard.current;
            Mouse ms = Mouse.current;
            // 跟车鼠标始终可见；自由视角默认锁中心+隐藏，按 ` 临时呼出鼠标操作控制条/车辆列表
            bool freeAtStart = _replayCamera.Mode == ReplayCameraMode.Free;
            if (!freeAtStart)
            {
                _replayCursorShown = false;
            }
            else if (kb != null && kb.backquoteKey.wasPressedThisFrame)
            {
                _replayCursorShown = !_replayCursorShown;
                Log($"[TK] cursor toggle show={(_replayCursorShown ? 1 : 0)} mode=replay");
            }
            Vector2 mousePos = ms != null ? ms.position.ReadValue() : Vector2.zero;
            bool overUi = _replayPanel != null && _replayPanel.IsPointerOverUi(mousePos);
            bool wasd = kb != null && (kb.wKey.isPressed || kb.aKey.isPressed || kb.sKey.isPressed || kb.dKey.isPressed);
            bool enteredFreeThisFrame = false;
            if (_replayCamera.Mode == ReplayCameraMode.Follow)
            {
                if (wasd && _cam != null)
                {
                    _replayCamera.EnterFree(_cam.transform.position, _cam.transform.forward);
                    enteredFreeThisFrame = true;
                }
                else if (ms != null && !overUi)
                {
                    if (ms.leftButton.wasPressedThisFrame) _replayCamera.StepFollowSkipping(-1, _replayFinished);
                    else if (ms.rightButton.wasPressedThisFrame) _replayCamera.StepFollowSkipping(+1, _replayFinished);
                }
            }
            if (_replayCamera.Mode == ReplayCameraMode.Free)
            {
                if (ms != null && !overUi && (ms.leftButton.wasPressedThisFrame || ms.rightButton.wasPressedThisFrame))
                {
                    _replayCamera.ExitFreeToReturn();
                    int oldFollow = _replayCamera.FollowSlot;
                    if (_replayCamera.EnsureFollowUnfinished(_replayFinished, _replayRanks))
                    {
                        Log($"[TK] REPLAY_FOLLOW_AUTO from={oldFollow} to={_replayCamera.FollowSlot} reason=exit_free");
                    }
                }
                else if (!enteredFreeThisFrame && !_replayCursorShown && ms != null && !overUi)
                {
                    Vector2 d = ms.delta.ReadValue();
                    _replayCamera.ApplyFreeMouse(d.x, d.y, overUi);
                }
                if (_replayCamera.Mode == ReplayCameraMode.Free)
                {
                    float fwdIn = kb != null ? ((kb.wKey.isPressed ? 1f : 0f) - (kb.sKey.isPressed ? 1f : 0f)) : 0f;
                    float strafeIn = kb != null ? ((kb.dKey.isPressed ? 1f : 0f) - (kb.aKey.isPressed ? 1f : 0f)) : 0f;
                    bool asc = kb != null && kb.spaceKey.isPressed;
                    bool desc = kb != null && kb.leftShiftKey.isPressed;
                    _replayCamera.MoveFree(dt, fwdIn, strafeIn, asc, desc);
                }
            }
            if (_cam != null)
            {
                if (_replayCamera.Mode == ReplayCameraMode.Free)
                {
                    _cam.transform.position = _replayCamera.FreePosition;
                    _cam.transform.rotation = _replayCamera.FreeRotation;
                    _cam.fieldOfView = Mathf.Lerp(_cam.fieldOfView, _baseFov, 1f - Mathf.Exp(-5f * dt));
                }
                else
                {
                    int fs = Mathf.Clamp(_replayCamera.FollowSlot, 0, Mathf.Max(0, nk - 1));
                    if (fs < n)
                    {
                        SnapshotBuffer.SampledKart k = _replaySampledKarts[fs];
                        Vector3 pos = new Vector3(k.X, k.Y, k.Z);
                        Vector3 fwd = new Vector3(Mathf.Sin(k.Yaw), 0f, Mathf.Cos(k.Yaw));
                        Vector3 camPos = _cam.transform.position;
                        Quaternion camRot = _cam.transform.rotation;
                        _replayCamera.UpdateFollowPose(dt, pos, fwd, k.DriftState, ref camPos, ref camRot);
                        _cam.transform.position = camPos;
                        _cam.transform.rotation = camRot;
                        _cam.fieldOfView = _replayCamera.CurrentFov;
                    }
                }
            }
            // 回放：跟车鼠标可见（直接点控制条/车辆列表/左右键切车）；自由视角默认锁中心+隐藏（中心准星），按 ` 临时呼出鼠标
            if (_replayCamera.Mode == ReplayCameraMode.Free && !_replayCursorShown)
            {
                Cursor.lockState = CursorLockMode.Locked;
                Cursor.visible = false;
            }
            else
            {
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
            }

            // 刷新面板模型：车辆列表按 (名次, slot) 升序（名次缺失排最后）
            ReplayPanelModel pm = _replayPanelModel;
            pm.Visible = true;
            pm.Time = _replayPlayback.Time;
            pm.Duration = _replayPlayback.Duration;
            pm.Playing = _replayPlayback.Playing;
            pm.Speed = _replayPlayback.Speed;
            pm.FreeMode = _replayCamera.Mode == ReplayCameraMode.Free;
            pm.FocusSlot = _replayCamera.FollowSlot;
            pm.Cars.Clear();
            for (int slot = 0; slot < nk; slot++)
            {
                byte item = slot < n ? _replaySampledKarts[slot].Item : (byte)0;
                byte rank = slot < n ? _replaySampledKarts[slot].Rank : (byte)0;
                string name = slot < _slotNames.Count ? _slotNames[slot] : "";
                pm.Cars.Add(new ReplayCarRow { Slot = slot, Rank = rank, Name = name, Item = item, Finished = _replayFinished[slot] });
            }
            pm.Cars.Sort((a, b) =>
            {
                int ra = a.Rank > 0 ? a.Rank : int.MaxValue;
                int rb = b.Rank > 0 ? b.Rank : int.MaxValue;
                int c = ra.CompareTo(rb);
                return c != 0 ? c : a.Slot.CompareTo(b.Slot);
            });
        }

        /// <summary>S5：退出回放——销毁回放车辆/道具，复原相机与大厅，并按进入前是否自动进房重新进房。</summary>
        private void ExitReplay()
        {
            if (!_inReplay) return;
            string id = _replayId;
            float t = _replayPlayback != null ? _replayPlayback.Time : 0f;
            if (_replayPlayback != null) _replayPlayback.Playing = false;
            for (int i = 0; i < _racers.Length; i++)
            {
                if (_racers[i] != null)
                {
                    Destroy(_racers[i].gameObject);
                    _racers[i] = null;
                }
            }
            ClearItemWorld();
            _replayBaseTickIndex = -1;
            _replaySampledCount = 0;
            _replayEvents.Clear();
            _replayFile = null;
            _replayPlayback = null;
            _replayCamera = null;
            _replayId = "";
            _inReplay = false;
            _replayCursorShown = false;
            _replayPanelModel.Visible = false;
            _replayPanelModel.Cars.Clear();
            _replayDialogModel.Visible = false;
            _itemToast = "";
            _itemToastRemaining = 0f;
            SetOverviewCamera();
            if (_cam != null) _cam.fieldOfView = _baseFov;
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
            _lobbyModel.Visible = true;
            _hudModel.RaceVisible = false;
            _minimapModel.Visible = false;
            _minimapModel.Karts.Clear();
            _minimapModel.LocalSlot = -1;
            _minimapModel.ViewSlot = -1;
            _minimapModel.Spectating = false;
            _inRoom = false;
            _roomState = "";
            _joinedKey = "";
            _roomMembers.Clear();
            _notice = "";
            _joinPending = false;
            _retryJoinAt = 0;
            _manualReadyCancel = false;
            RebuildSlotNames();
            _wantRoom = _autoJoinBeforeReplay;
            if (_phase == Phase.Online && _wantRoom && !_inRoom)
            {
                SendJoinRoom();
            }
            Log($"[TK] REPLAY_EXIT id={id} t={t:0.0}");
        }

        /// <summary>
        /// 实时比赛光标：开赛后 CursorLockMode.Locked + 隐藏（FPS 式锁屏幕中心）；本机完赛自动显示鼠标便于点「观战/继续」；
        /// 按 `（Backquote/·，Esc 下方 / 1 左侧）切换显示/隐藏；非比赛期（大厅/倒计时/结算后回 Ready）始终可见。
        /// </summary>
        private void UpdateGameplayCursor()
        {
            Keyboard kb = Keyboard.current;
            if (_raceActive && kb != null && kb.backquoteKey.wasPressedThisFrame)
            {
                _cursorShownInGame = !_cursorShownInGame;
                Log($"[TK] cursor toggle show={(_cursorShownInGame ? 1 : 0)} mode=race");
            }
            if (_raceActive && !_cursorShownInGame)
            {
                Cursor.lockState = CursorLockMode.Locked;
                Cursor.visible = false;
            }
            else
            {
                Cursor.lockState = CursorLockMode.None;
                Cursor.visible = true;
            }
        }

        /// <summary>从回放 id（r&lt;epoch&gt;_&lt;seq&gt;）解析时间戳；格式不符返回 0。</summary>
        private static long ParseReplayIdTime(string id)
        {
            if (string.IsNullOrEmpty(id) || id[0] != 'r') return 0L;
            int us = id.IndexOf('_', 1);
            if (us <= 1) return 0L;
            long epoch;
            if (long.TryParse(id.Substring(1, us - 1), NumberStyles.None, CultureInfo.InvariantCulture, out epoch) && epoch > 0L)
                return epoch;
            return 0L;
        }

        private static string JoinRosterNames(RosterEntry[] roster)
        {
            if (roster == null || roster.Length == 0) return "";
            var sb = new StringBuilder();
            for (int i = 0; i < roster.Length; i++)
            {
                if (i > 0) sb.Append(',');
                if (roster[i] != null && roster[i].Name != null) sb.Append(roster[i].Name);
            }
            return sb.ToString();
        }

        private static long SafeFileLength(string path)
        {
            try { return new FileInfo(path).Length; }
            catch { return 0L; }
        }

        private void LogRankChange(Dictionary<string, object> msg)
        {
            var sb = new StringBuilder();
            List<object> arr = MiniJson.AsArray(msg.ContainsKey("changes") ? msg["changes"] : null);
            if (arr != null)
            {
                for (int i = 0; i < arr.Count; i++)
                {
                    Dictionary<string, object> c = MiniJson.AsObject(arr[i]);
                    if (c == null) continue;
                    if (sb.Length > 0) sb.Append(',');
                    sb.Append(MiniJson.Long(c, "id")).Append(':').Append(MiniJson.Long(c, "from")).Append("->").Append(MiniJson.Long(c, "to"));
                }
            }
            Log($"[TK] rank_change {sb}");
        }

        private void OnRaceEnd(Dictionary<string, object> msg)
        {
            ClearItemWorld();
            string reason = MiniJson.Str(msg, "reason", "?");
            int raceTimeMs = (int)MiniJson.Long(msg, "race_time_ms", 0);
            var view = new RaceEndView { Reason = reason, RaceTimeMs = raceTimeMs, ReplayId = MiniJson.Str(msg, "replay_id", "") };
            List<object> arr = MiniJson.AsArray(msg.ContainsKey("results") ? msg["results"] : null);
            if (arr != null)
            {
                for (int i = 0; i < arr.Count; i++)
                {
                    Dictionary<string, object> r = MiniJson.AsObject(arr[i]);
                    if (r == null) continue;
                    view.Results.Add(new ResultRow
                    {
                        Id = MiniJson.Long(r, "id", -1),
                        Name = MiniJson.Str(r, "name", ""),
                        Rank = (int)MiniJson.Long(r, "rank", i + 1),
                        Laps = (int)MiniJson.Long(r, "laps", 0),
                        TimeMs = (int)MiniJson.Long(r, "time_ms", 0),
                        Finished = MiniJson.Bool(r, "finished", false),
                    });
                }
            }
            view.Results.Sort((a, b) => a.Rank.CompareTo(b.Rank));
            // 全员完赛且带滑行展示期（coast_s > 0）：服务端继续 tick 让车自然滑行，战绩面板暂不显示，
            // 等 results_show（滑行结束或最后完赛者点「继续」/倒计时到由服务端广播）时全员同时显示。
            // 最后完赛者：保持滑行特写 + 成绩弹窗（按钮「继续」）；提前完赛者：弹窗提示「比赛结束，等待结算…」；
            // 观战中（提前完赛已点击观战/赛中观战）：中央弹窗提示「等待结算中…」（无按钮，不显示完赛/观战弹窗）。
            int coastS = (int)MiniJson.Long(msg, "coast_s", (long)FinishCoastFallbackSeconds);
            if (coastS < 0) coastS = (int)FinishCoastFallbackSeconds;
            if (reason == "all_finished" && coastS > 0 && _raceActive && !_raceOver)
            {
                // 最后完赛者 = results 中名次最大的已完赛者（同 tick 并列完赛时按固化名次区分）
                long lastFinishedId = -1;
                int lastFinishedRank = -1;
                for (int i = 0; i < view.Results.Count; i++)
                {
                    ResultRow r = view.Results[i];
                    if (r.Finished && r.Rank > lastFinishedRank)
                    {
                        lastFinishedRank = r.Rank;
                        lastFinishedId = r.Id;
                    }
                }
                bool finalCoaster = _selfFinished && !_spectating && _finishChoice != "spectate" && _playerId == lastFinishedId;
                _finishPendingView = view;
                _roomState = "Results";
                if (finalCoaster)
                {
                    _finishFinalWait = true;
                    _finishFinalDeadline = Now + coastS;
                    _finishPopup = true;
                    _resultsWaitCoast = false;
                    _resultsWaitDeadline = 0;
                    Log($"[TK] race_end reason={reason} race_time_ms={raceTimeMs} final_coaster=1 coast_s={coastS} (results deferred) replay_id={view.ReplayId}");
                    if (_finishChoiceAuto == "continue")
                    {
                        FinishContinue("auto");
                        SendFinishContinue();
                    }
                }
                else
                {
                    _finishFinalWait = false;
                    _finishFinalDeadline = 0;
                    _resultsWaitCoast = true;
                    _resultsWaitDeadline = Now + coastS + 0.5;
                    Log($"[TK] race_end reason={reason} race_time_ms={raceTimeMs} coast_s={coastS} (results wait) replay_id={view.ReplayId}");
                }
                return;
            }
            _raceEndView = view;
            _raceOver = true;
            _finishPopup = false;
            _finishFinalWait = false;
            _finishPendingView = null;
            _finishFinalDeadline = 0;
            _resultsWaitCoast = false;
            _resultsWaitDeadline = 0;
            _roomState = "Results";
            var sb = new StringBuilder();
            for (int i = 0; i < view.Results.Count; i++)
            {
                ResultRow r = view.Results[i];
                if (i > 0) sb.Append(',');
                sb.Append(r.Name).Append(':').Append(r.Rank).Append(':').Append(r.Laps).Append(':').Append(r.TimeMs).Append(':').Append(r.Finished ? "1" : "0");
            }
            Log($"[TK] race_end reason={reason} race_time_ms={raceTimeMs} results={sb} replay_id={view.ReplayId}");
        }

        private void OnFinishMsg(Dictionary<string, object> msg)
        {
            long id = MiniJson.Long(msg, "id", -1);
            int rank = (int)MiniJson.Long(msg, "rank", 0);
            int timeMs = (int)MiniJson.Long(msg, "time_ms", 0);
            Log($"[TK] finish id={id} rank={rank} time_ms={timeMs}");
            if (id == _playerId && _raceActive && !_raceOver)
            {
                // 本机跑完 2 圈：服务端忽略输入自然滑行，镜头特写 + 弹出成绩（观战）
                // 冲线后不再受导弹锁定/受击影响：立即清除红边（黑边/红边另由 localView 排除 _selfFinished）
                _selfFinished = true;
                _incomingMissileId = -1;
                _incomingMissileAt = 0;
                _finishRank = rank;
                _finishTimeMs = timeMs;
                _finishChoice = "";
                _finishPopup = true;
                _cursorShownInGame = true; // 完赛弹窗需要鼠标点击：自动显示光标
                _finishCamStart = Now;
                Log($"[TK] self finished rank={rank} time_ms={timeMs} popup=1");
                if (!string.IsNullOrEmpty(_finishChoiceAuto))
                {
                    Log($"[TK] finish auto choice={_finishChoiceAuto}");
                    OnFinishChoice(_finishChoiceAuto);
                }
            }
        }

        /// <summary>完赛弹窗按钮 / 自动选择："spectate"（观战未完赛者）；"continue"（最后完赛者立刻显示战绩面板）。</summary>
        private void OnFinishChoice(string action)
        {
            if (action == "continue")
            {
                if (!_raceActive || _raceOver || !_selfFinished || !_finishFinalWait) return;
                FinishContinue("click");
                SendFinishContinue();
                return;
            }
            if (action != "spectate") return;
            if (!_raceActive || _raceOver || !_selfFinished || _finishChoice == action) return;
            if (_resultsWaitCoast) return; // 比赛已结束等待结算：无人可再观战，忽略
            if (_finishFinalWait)
            {
                // 最后完赛者已无未完赛者可观战：直接切到战绩面板并通知服务端广播 results_show
                FinishContinue("spectate");
                SendFinishContinue();
                return;
            }
            _finishPopup = false;
            _finishChoice = action;
            _spectating = true;
            _spectateSlot = -1;
            SendTcp("{\"type\":\"finish_action\",\"action\":\"" + action + "\"}");
            Log($"[TK] finish_action sent action={action}");
        }

        /// <summary>结束滑行/成绩弹窗展示：立刻显示暂存的 race_end 战绩面板（最后完赛者点击/倒计时/自动，或收到 results_show/兜底）。</summary>
        private void FinishContinue(string how)
        {
            if (_finishPendingView == null || _raceEndView != null) return;
            RaceEndView view = _finishPendingView;
            _finishPendingView = null;
            _finishFinalWait = false;
            _finishFinalDeadline = 0;
            _resultsWaitCoast = false;
            _resultsWaitDeadline = 0;
            _finishPopup = false;
            _finishChoice = "continue";
            _raceEndView = view;
            _raceOver = true;
            Log($"[TK] finish_continue how={how} -> results");
        }

        /// <summary>服务端广播 results_show：滑行展示期结束或最后完赛者点「继续」，全员同时显示战绩面板。</summary>
        private void OnResultsShow()
        {
            if (_finishPendingView == null || _raceEndView != null) return;
            Log($"[TK] results_show final_wait={(_finishFinalWait ? 1 : 0)}");
            FinishContinue("server");
        }

        /// <summary>通知服务端结束滑行展示期（广播 results_show，让提前完赛者同时显示战绩面板）。</summary>
        private void SendFinishContinue()
        {
            SendTcp("{\"type\":\"finish_action\",\"action\":\"continue\"}");
            Log("[TK] finish_action sent action=continue");
        }

        private void OnRaceStartMsg(Dictionary<string, object> msg, double now)
        {
            int slot = (int)MiniJson.Long(msg, "slot", -1);
            string track = MiniJson.Str(msg, "track", "?");
            int timeoutS = (int)MiniJson.Long(msg, "timeout_s", 240);
            bool spectator = MiniJson.Bool(msg, "spectator", false);
            object rawTuning;
            msg.TryGetValue("tuning", out rawTuning);
            Dictionary<string, object> tuningJson = MiniJson.AsObject(rawTuning);
            if (_raceActive && !_raceOver)
            {
                // 比赛进行中收到 race_start（完赛选观战 / 重连观战）：只切换观战状态，不重建 racers 与快照缓冲
                if (spectator)
                {
                    if (!_spectating)
                    {
                        _spectating = true;
                        _spectateSlot = -1;
                    }
                    // 切入观战：停用预测器与时钟，改走 keepalive 零输入 + 原 100ms 渲染路径
                    _predictor.MarkOff();
                    _predictorEnabled = false;
                    _netClock.Reset();
                    ResetProximityState();
                }
                else
                {
                    _spectating = false;
                    _spectateSlot = -1;
                }
                Log($"[TK] race_start mid-race spectator={spectator} slot={slot}");
                return;
            }
            if (spectator) Log("[TK] race_start spectator=true (reconnected mid-race)");
            OnRaceStart(tuningJson, slot, track, timeoutS, spectator, now);
        }

        // ---------------- UDP 实时面 ----------------

        private void OnRaceStart(Dictionary<string, object> tuningJson, int slot, string track, int timeoutS, bool spectator, double now)
        {
            // 每局重建 racer：确保槽位配色/观战目标正确
            for (int i = 0; i < _racers.Length; i++)
            {
                if (_racers[i] != null)
                {
                    Destroy(_racers[i].gameObject);
                    _racers[i] = null;
                }
            }
            _slot = slot;
            _spectating = spectator;
            _spectateSlot = spectator && slot >= 0 ? slot : -1;
            _raceOver = false;
            _raceEndView = null;
            _raceActive = true;
            _cursorShownInGame = false;
            _roomState = "Racing";
            _timeoutSeconds = timeoutS > 0 ? timeoutS : 240;
            _countdownStart = -1;
            _countdownSeconds = 0;
            _goUntil = now + 0.8;
            _sampledCount = 0;
            _latestTick = 0;
            _latestKarts = null;
            Array.Clear(_latestKin, 0, _latestKin.Length);
            _netWarnFrame = false;
            ClearItemWorld();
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
            _winMaxStep = 0;
            _winMaxSelfStep = 0;
            _winMaxYawStepDeg = 0f;
            _renderedFrames = 0;
            _extrapFrames = 0;
            _warnFrames = 0;
            _lastKartCount = 0;
            Array.Clear(_prevValid, 0, _prevValid.Length);
            ResetOppSmooth();
            _input.Reset();
            _pilot?.Reset();
            _selfFinished = false;
            _finishPopup = false;
            _finishRank = 0;
            _finishTimeMs = 0;
            _finishCamStart = 0;
            _finishChoice = "";
            _finishFinalWait = false;
            _finishPendingView = null;
            _finishFinalDeadline = 0;
            _resultsWaitCoast = false;
            _resultsWaitDeadline = 0;
            _lastSelfDisplayX = 0f;
            _lastSelfDisplayZ = 0f;
            ResetProximityState();
            if (spectator || slot < 0 || _track == null || slot >= _track.Spawns.Count)
            {
                // 观战 / 无赛道 / 无有效槽位：不启用预测器
                _predictorEnabled = false;
                _predictor.MarkOff();
                _netClock.Reset();
                _predAbandoned = false;
            }
            else
            {
                // S4：解析 tuning（失败回退默认并打日志）→ 缓存赛道 blob → 初始化预测器与时钟
                byte[] blob;
                string err;
                if (tuningJson != null && TuningConfig.TryBuildBlob(tuningJson, out blob, out err))
                {
                    _tuningBlob = blob;
                }
                else
                {
                    _tuningBlob = TuningConfig.DefaultBlob();
                    Log("[TK] tuning invalid fallback");
                }
                if (_trackBlob == null || !ReferenceEquals(_trackBlobFor, _track))
                {
                    _trackBlob = _track.BuildBlob();
                    _trackBlobFor = _track;
                }
                _netClock.Reset();
                _predictorEnabled = true;
                _predAbandoned = false;
                _histCount = 0;
                _inputTick = 0;
                _nextInputAt = 0;
                _predictor.Init(_trackBlob, _tuningBlob, _track.Spawns[slot], _track.Length, slot);
                _lastSelfDisplayX = _track.Spawns[slot].X;
                _lastSelfDisplayZ = _track.Spawns[slot].Z;
            }
            // S4 统计窗口重置：_raceSeconds 与 _hardCorrTimes 跨局累计不清（仅 ClearRaceState 归零）
            _statWindowSec = 0f;
            _lastStatsNow = now;
            _statLastTxSeq = _udp.TxSeq;
            _statLastAckSeq = _udp.LastAckedSeq;
            _statLastReplays = _predictor.ReplayCount;
            _dlPrevTick = 0;
            _dlWindowMissing = 0;
            _dlWindowReceived = 0;
            _uplinkLossEma = 0f;
            _downlinkGapPct = 0f;
            _replaysPerSec = 0f;
            Log($"[TK] race_start slot={slot} track={track} timeout_s={_timeoutSeconds} spectator={spectator} pid={_playerId} delay={simDelayMs} loss={simLossPct}%");
            if (!_udp.IsOpen)
            {
                if (!_udp.Open(EffectiveUdpHost, _udpPort, _tokenHash))
                {
                    Log($"[TK] udp open failed: {EffectiveUdpHost}:{_udpPort} {_udp.LastError}");
                }
                else
                {
                    OpenKcp();
                }
            }
            SendHello(now);
        }

        private void SendHello(double now)
        {
            _udp.SendHello();
            _helloSendAt = now;
        }

        /// <summary>tuning_update：热更新 27 字段 tuning（仅预测启用且非观战时生效；下次本机快照 Resync）。</summary>
        private void OnTuningUpdate(Dictionary<string, object> msg)
        {
            object raw;
            msg.TryGetValue("tuning", out raw);
            Dictionary<string, object> tuningJson = MiniJson.AsObject(raw);
            byte[] blob;
            string err;
            if (!TuningConfig.TryBuildBlob(tuningJson, out blob, out err))
            {
                Log("[TK] tuning_update invalid ignored");
                return;
            }
            if (_predictorEnabled && !_spectating)
            {
                _tuningBlob = blob;
                _predictor.SetTuning(blob);
                Log("[TK] tuning_update applied fields=27");
            }
        }

        /// <summary>
        /// 非比赛期（Ready/Countdown）在房内 30Hz 发零输入保活 UDP 绑定地址：
        /// 服务端 udp_rt 对在房玩家 UDP 静默 ≥5s 即标暂离（不分房间状态），
        /// 停发会导致 Results→Ready 后 5s 被标 offline（ready 被清）甚至 60s 后被移出房间。
        /// </summary>
        private void UpdateLobbyKeepalive(double now)
        {
            if (!_inRoom || _phase != Phase.Online || !_udp.IsOpen) return;
            if (now < _nextKeepaliveAt) return;
            if (!_keepaliveHelloSent)
            {
                SendHello(now);
                _keepaliveHelloSent = true;
            }
            _inputTick++;
            _kaTick[0] = _inputTick;
            _udp.SendInput(now, _kaTick, _kaSteer, _kaThr, _kaBrk, _kaBtn);
            _nextKeepaliveAt = now + InputPeriod;
            if (now - _nextKeepaliveAt > 0.1) _nextKeepaliveAt = now + InputPeriod;
        }

        /// <summary>
        /// 连续有效 lead：每帧把 _effLead 拉向 NetClock.LeadTicks。指数趋近（tau=EffLeadTauSec）叠加速率上限
        /// EffLeadMaxRatePerSec：单档翻转即纯指数（初始 ±2 ticks/s），多档突变先匀速再指数；任意档位/方向下
        /// 显示速度偏差都不超过约 ±6.7%，且预测目标与显示共用同一值，显示始终落在预测状态环内不越过前沿。
        /// </summary>
        private void UpdateEffectiveLead(double now)
        {
            int lead = _netClock.LeadTicks;
            if (!_effLeadInit)
            {
                _effLeadInit = true;
                _effLead = lead;
                _effLeadLastNow = now;
                return;
            }
            double dt = now - _effLeadLastNow;
            if (!(dt > 0.0)) return;
            if (dt > 0.1) dt = 0.1;
            _effLeadLastNow = now;
            double diff = lead - _effLead;
            if (Math.Abs(diff) <= 1e-9)
            {
                _effLead = lead;
                return;
            }
            double step = diff * (1.0 - Math.Exp(-dt / EffLeadTauSec));
            double maxStep = EffLeadMaxRatePerSec * dt;
            if (step > maxStep) step = maxStep;
            else if (step < -maxStep) step = -maxStep;
            _effLead += step;
            if (Math.Abs(lead - _effLead) < 1e-6) _effLead = lead;
        }

        private void UpdateInput(double now)
        {
            if (!_udp.IsOpen) return;
            // 首个快照到达前周期重发 HELLO（防模拟器丢包/延迟导致未绑定）
            if (!_sawSnapshot && now - _helloSendAt >= 0.15)
            {
                SendHello(now);
            }
            // S4 五步路由：keepalive（未启用/观战/完赛/预测停用/时钟未同步）→ 放弃追赶 →
            // 预测推进（每帧最多 4 步，每步采样输入、写 5 帧发送环、发包、推进 Predictor）
            if (!_predictorEnabled || _spectating || _raceOver || _selfFinished || _predictor.Mode == PredictorMode.Off)
            {
                SendKeepaliveInput(now);
                return;
            }
            if (!_netClock.Synced)
            {
                SendKeepaliveInput(now);
                return;
            }
            UpdateEffectiveLead(now);
            if (_predAbandoned)
            {
                _predictor.TickVisualOffset(Time.deltaTime);
                return;
            }

            // 预测推进目标与显示共用连续有效 lead：floor(est/TickDt + _effLead)
            double targetTickD = _netClock.EstimatedServerTime(now) / NetClock.TickDt + _effLead;
            uint target = targetTickD <= 0.0 ? 0u : (uint)Math.Floor(targetTickD);
            long lag = (long)target - (long)_predictor.CurTick;
            if (lag > 16)
            {
                _predAbandoned = true;
                _predictor.TickVisualOffset(Time.deltaTime);
                return;
            }

            int steps = 0;
            while (lag > 0 && steps < 4 && _predictor.Mode != PredictorMode.Off)
            {
                SampleDriveInput();
                var q = new Predictor.PackedInput
                {
                    Steer = _input.Steer,
                    Throttle = _input.Throttle,
                    Brake = _input.Brake,
                    Buttons = _input.Buttons,
                };
                // 预测帧号写入 5 帧发送环（_histHead 指向最新；SendRedundantInput 按旧→新读出）
                uint t = _predictor.CurTick + 1;
                _histHead = (_histHead + 1) % HistLen;
                _histTick[_histHead] = t;
                _histSteer[_histHead] = q.Steer;
                _histThrottle[_histHead] = q.Throttle;
                _histBrake[_histHead] = q.Brake;
                _histButtons[_histHead] = q.Buttons;
                if (_histCount < HistLen) _histCount++;

                if (_predictor.Mode == PredictorMode.Predict)
                {
                    if (!_predictor.Advance(q)) break;
                }
                else
                {
                    _predictor.AdvanceIdle(q);
                }
                SendRedundantInput(now);
                steps++;
                lag = (long)target - (long)_predictor.CurTick;
            }
            _predictor.TickVisualOffset(Time.deltaTime);
        }

        /// <summary>keepalive/等待首帧快照/观战/完赛：按原 30Hz 定时器发零输入维持 UDP 活跃（不写 Predictor）。</summary>
        private void SendKeepaliveInput(double now)
        {
            if (now < _nextInputAt) return;
            _input.Reset();
            _inputTick++;
            _histHead = (_histHead + 1) % HistLen;
            _histTick[_histHead] = _inputTick;
            _histSteer[_histHead] = _input.Steer;
            _histThrottle[_histHead] = _input.Throttle;
            _histBrake[_histHead] = _input.Brake;
            _histButtons[_histHead] = _input.Buttons;
            if (_histCount < HistLen) _histCount++;
            SendRedundantInput(now);
            _nextInputAt = now + InputPeriod;
        }

        /// <summary>采样一次当前操控输入到 _input（本地键盘轮询 / autopilot 控车；控车位置优先本机统一视图 _selfView，道具 gate 按 spec §6.5：失控 0x10 或晕眩 0x40 不可用，减速 0x20 可用）。</summary>
        private void SampleDriveInput()
        {
            if (autopilot && _track != null && _pilot != null)
            {
                Protocol.KartState own = default;
                bool haveOwn = _slot >= 0 && TryGetLatestKart((byte)_slot, out own);
                float px, pz, pyaw;
                bool havePos;
                if (_selfView.Valid)
                {
                    px = _selfView.X;
                    pz = _selfView.Z;
                    pyaw = _selfView.Yaw;
                    havePos = true;
                }
                else if (haveOwn)
                {
                    px = own.X;
                    pz = own.Z;
                    pyaw = own.Yaw;
                    havePos = true;
                }
                else
                {
                    px = 0f;
                    pz = 0f;
                    pyaw = 0f;
                    havePos = false;
                }
                if (havePos)
                {
                    float steer, throttle, brake;
                    _pilot.ControlForSlot(_track, _slot, px, pz, pyaw, out steer, out throttle, out brake);
                    // 自动驾驶用道具：持有时累计约 0.5s（15 tick）发一帧 Z 脉冲，下一帧恢复 0 形成按下边沿
                    byte buttons = 0;
                    if (haveOwn && own.Item != 0 && (own.Flags & 0x50) == 0)
                    {
                        _autoItemTicks++;
                        if (_autoItemTicks >= 15)
                        {
                            buttons = 2;
                            _autoItemTicks = 0;
                        }
                    }
                    else
                    {
                        _autoItemTicks = 0;
                    }
                    _input.SetDrive(steer, throttle, brake, buttons);
                }
                else
                {
                    _autoItemTicks = 0;
                    _input.Reset();
                }
            }
            else
            {
                _input.Poll();
            }
        }

        private bool TryGetLatestKart(byte id, out Protocol.KartState kart)
        {
            if (_latestKarts != null)
            {
                for (int i = 0; i < _latestKarts.Length; i++)
                {
                    if (_latestKarts[i].Id == id)
                    {
                        kart = _latestKarts[i];
                        return true;
                    }
                }
            }
            kart = default;
            return false;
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

        /// <summary>EnterFollow 交接：按本机 delay-0 采样位置调 Predictor.OnEnterFollowHandoff，返回新显示位置。</summary>
        private void EnterFollowHandoff(double serverTime, float oldX, float oldZ, out float newX, out float newZ)
        {
            newX = oldX;
            newZ = oldZ;
            int fn = _buf.SampleServerTime(serverTime, _followSample, SnapshotBuffer.PredictionExtrapolateSec);
            for (int i = 0; i < fn && i < _followSample.Length; i++)
            {
                if (_followSample[i].Id == (byte)_slot)
                {
                    newX = _followSample[i].X;
                    newZ = _followSample[i].Z;
                    break;
                }
            }
            _predictor.OnEnterFollowHandoff(oldX, oldZ, newX, newZ);
        }

        /// <summary>清空方案3 接近 Follow 状态机（开赛/清理/切观战）。</summary>
        private void ResetProximityState()
        {
            _proxFollowActive = false;
            _proxEnterAt = 0.0;
            _proxClearSince = -1.0;
            _proxCooldownUntil = 0.0;
        }

        /// <summary>
        /// 方案3：高速接近检测与短暂 Follow 衔接（每帧 UpdateInput 后、RefreshSelfView 前调用）。
        /// Predict：预测前沿位置/速度 + 对方最新快照外推扫掠圆，命中高速接近即切入 Follow（复用 EnterFollow 交接）；
        /// 本机接近 Follow 期间：用 delay-0 本机视图（est 时刻）与对方外推复核威胁，满足最短保持且威胁消失
        /// 持续 ProxClearHoldSec（或到 ProxMaxHoldSec 上限）后释放原因位，实际退出由下一帧无受击位快照的
        /// ExitFollow 现有路径完成（含重放与退出交接）。
        /// </summary>
        private void UpdateProximityFollow(double now)
        {
            if (!ProxFollowEnabled)
            {
                if (_proxFollowActive || _predictor.ProximityFollow) _predictor.SetProximityThreat(false);
                _proxFollowActive = false;
                _proxClearSince = -1.0;
                return;
            }
            bool canRun = _predictorEnabled && !_spectating && !_raceOver && !_selfFinished
                && !_predAbandoned && _netClock.Synced && _predictor.Synced
                && _predictor.Mode != PredictorMode.Off
                && _sawSnapshot && _latestKarts != null && _latestTick != 0;
            if (!canRun)
            {
                if (_proxFollowActive || _predictor.ProximityFollow) _predictor.SetProximityThreat(false);
                _proxFollowActive = false;
                _proxClearSince = -1.0;
                return;
            }

            if (_proxFollowActive)
            {
                if (!_predictor.ProximityFollow)
                {
                    // 原因位被外部清理（MarkOff/Init 等）
                    _proxFollowActive = false;
                    _proxClearSince = -1.0;
                    return;
                }
                bool threat = false;
                if (_selfView.Valid && !_selfView.FromPredict)
                {
                    float selfX = _selfView.X - _predictor.FollowOffX;
                    float selfZ = _selfView.Z - _predictor.FollowOffZ;
                    float svx = (float)Math.Sin(_selfView.Yaw) * _selfView.Speed;
                    float svz = (float)Math.Cos(_selfView.Yaw) * _selfView.Speed;
                    double estTick = _netClock.EstimatedServerTime(now) / NetClock.TickDt;
                    ProximityDetector.Threat th = ProximityDetector.Evaluate(selfX, selfZ, svx, svz,
                        estTick, _latestTick, _latestKarts, _slot, _latestKin);
                    threat = th.Active;
                }
                if (threat) _proxClearSince = -1.0;
                else if (_proxClearSince < 0.0) _proxClearSince = now;

                double held = now - _proxEnterAt;
                bool release = held >= ProxMaxHoldSec
                    || (held >= ProxMinHoldSec && _proxClearSince >= 0.0 && now - _proxClearSince >= ProxClearHoldSec);
                if (release)
                {
                    _predictor.SetProximityThreat(false);
                    _proxFollowActive = false;
                    _proxClearSince = -1.0;
                    _proxCooldownUntil = now + ProxCooldownSec;
                    Log(string.Format(CultureInfo.InvariantCulture,
                        "[TK] PRED_FOLLOW release=prox hold={0:F2}s", held));
                }
                return;
            }

            // 仅 Predict（服务器受击 Follow 不叠加接近原因）且不在释放冷却期内检测进入
            if (_predictor.Mode != PredictorMode.Predict || now < _proxCooldownUntil) return;

            _predictor.GetVelocity(out float vx, out float vz);
            ProximityDetector.Threat enter = ProximityDetector.Evaluate(_predictor.X, _predictor.Z, vx, vz,
                (double)_predictor.CurTick, _latestTick, _latestKarts, _slot, _latestKin);
            if (!enter.Active) return;
            if (!_predictor.SetProximityThreat(true)) return;

            float oldX = _lastSelfDisplayX;
            float oldZ = _lastSelfDisplayZ;
            EnterFollowHandoff(_netClock.EstimatedServerTime(now), oldX, oldZ, out float newX, out float newZ);
            float hx = oldX - newX;
            float hz = oldZ - newZ;
            _proxFollowActive = true;
            _proxEnterAt = now;
            _proxClearSince = -1.0;
            Log(string.Format(CultureInfo.InvariantCulture,
                "[TK] PRED_FOLLOW enter=1 tick={0} snap={1:0.00}m reason=prox opp={2} close={3:0.0} ttc={4:0.00}s",
                _latestTick, Math.Sqrt((double)hx * hx + (double)hz * hz), enter.OppId, enter.ClosingSpeed, enter.Ttc));
        }

        private void HandleSnapshot(uint tick, Protocol.KartState[] karts, ushort boxMask,
            Protocol.SnapshotMissile[] missiles, Protocol.SnapshotBanana[] bananas, double localNow, uint seq, uint ack)
        {
            if (!_raceActive) return;
            if (_buf.Push(tick, karts, localNow, _udp.RttSec))
            {
                _buf.CopyLatestKinematics(_latestKin);
                // 下行缺口统计（spec §7.2：所有被接受的快照；首帧仅设基准不计缺口）
                if (_dlPrevTick != 0)
                {
                    if (tick > (uint)_dlPrevTick + 1) _dlWindowMissing += (int)tick - _dlPrevTick - 1;
                    _dlWindowReceived += 1;
                }
                _dlPrevTick = (int)tick;
                // S4：时钟同步 + 本机快照对账（sample 已包含本帧快照）
                if (_predictorEnabled && !_spectating)
                {
                    _netClock.OnSnapshot(tick, localNow, _udp.RttSec);
                    _predictor.SetOpponentSnapshot(karts, tick, _latestKin);
                    Protocol.KartState self = default;
                    bool haveSelf = false;
                    if (_slot >= 0 && karts != null)
                    {
                        for (int i = 0; i < karts.Length; i++)
                        {
                            if (karts[i].Id == (byte)_slot)
                            {
                                self = karts[i];
                                haveSelf = true;
                                break;
                            }
                        }
                    }
                    if (haveSelf)
                    {
                        if (!_predictor.Synced || _predAbandoned)
                        {
                            _predictor.Resync(self, tick);
                            _predAbandoned = false;
                            Log("[TK] PRED_INIT tick=" + tick);
                        }
                        else
                        {
                            Predictor.SnapshotResult res = _predictor.OnSnapshotSelf(self, tick);
                            switch (res)
                            {
                                case Predictor.SnapshotResult.HardCorrection:
                                    _hardCorrTimes.Add(localNow);
                                    Log(string.Format(CultureInfo.InvariantCulture,
                                        "[TK] PRED_HARD tick={0} corr={1:F3}m replay={2}",
                                        tick, _predictor.LastCorrectionMeters, _predictor.LastReplayFrames));
                                    break;
                                case Predictor.SnapshotResult.Resync:
                                    Log($"[TK] PRED_RESYNC tick={tick}");
                                    break;
                                case Predictor.SnapshotResult.EnterFollow:
                                {
                                    float oldX = _lastSelfDisplayX;
                                    float oldZ = _lastSelfDisplayZ;
                                    EnterFollowHandoff(_netClock.EstimatedServerTime(localNow), oldX, oldZ, out float newX, out float newZ);
                                    float hx = oldX - newX;
                                    float hz = oldZ - newZ;
                                    Log(string.Format(CultureInfo.InvariantCulture,
                                        "[TK] PRED_FOLLOW enter=1 tick={0} snap={1:0.00}m",
                                        tick, Math.Sqrt((double)hx * hx + (double)hz * hz)));
                                    break;
                                }
                                case Predictor.SnapshotResult.ExitFollow:
                                {
                                    _predictor.OnExitFollowHandoff(_lastSelfDisplayX, _lastSelfDisplayZ);
                                    float gx = _lastSelfDisplayX - _predictor.X;
                                    float gz = _lastSelfDisplayZ - _predictor.Z;
                                    Log(string.Format(CultureInfo.InvariantCulture,
                                        "[TK] PRED_FOLLOW exit=1 tick={0} snap={1:0.00}m",
                                        tick, Math.Sqrt((double)gx * gx + (double)gz * gz)));
                                    break;
                                }
                                case Predictor.SnapshotResult.Finished:
                                    Log($"[TK] PRED_FINISH tick={tick}");
                                    break;
                                case Predictor.SnapshotResult.SmallCorrection:
                                case Predictor.SnapshotResult.None:
                                case Predictor.SnapshotResult.Ignored:
                                default:
                                    // SmallCorrection 只计数不逐条打日志；None / Ignored 无动作
                                    break;
                            }
                        }
                    }
                }
                _sawSnapshot = true;
                _latestTick = tick;
                _latestKarts = karts;
                _latestBoxMask = boxMask;
                _latestMissiles = missiles;
                _latestBananas = bananas;
                _hasSnapshotWorld = true;
                // 来袭导弹预警：导弹从快照（命中/失效）消失即清除红边状态
                if (_incomingMissileId >= 0)
                {
                    bool stillAlive = false;
                    if (missiles != null)
                    {
                        for (int i = 0; i < missiles.Length; i++)
                        {
                            if (missiles[i].Id == _incomingMissileId)
                            {
                                stillAlive = true;
                                break;
                            }
                        }
                    }
                    if (!stillAlive) _incomingMissileId = -1;
                }
                if (_itemVisual != null) _itemVisual.ApplySnapshot(boxMask, missiles, bananas, karts, (float)localNow);
            }
        }

        /// <summary>ch=1 KCP 可靠消息：12B 服务端道具事件 → 日志 + 本机 toast（获得/使用/被命中）。</summary>
        private void HandleKcpMessage(byte[] payload)
        {
            Protocol.TkEvent ev;
            if (!Protocol.DecodeEvent(payload, out ev))
            {
                Log($"[TK] ITEM_EVENT decode failed len={(payload == null ? 0 : payload.Length)}");
                return;
            }
            Log($"[TK] ITEM_EVENT type={ev.Type} seq={ev.Seq} tick={ev.Tick} slot={ev.Slot} a={ev.A} b={ev.B} c={ev.C}");
            // 导弹锁定预警：发射事件 c=目标槽位+1（0=无目标），slot=发射者；在 slot 过滤前记录目标为本站的来袭导弹
            if (ev.Type == Protocol.EvtItemUse && ev.A == 2 && ev.C > 0 && (ev.C - 1) == _slot)
            {
                _incomingMissileId = ev.B;
                _incomingMissileAt = Now;
                Log($"[TK] incoming missile id={_incomingMissileId} from slot={ev.Slot}");
            }
            if (ev.Slot != _slot) return;
            string toast = null;
            switch (ev.Type)
            {
                case Protocol.EvtItemGet: toast = "获得 " + HudMath.ItemDisplayName(ev.B); break;
                case Protocol.EvtItemUse: toast = "使用了 " + HudMath.ItemDisplayName(ev.A); break;
                case Protocol.EvtHit:
                    if (ev.A == 2 && _incomingMissileId == ev.C) _incomingMissileId = -1; // 命中瞬间切黑边，清除红边预警
                    toast = "被 " + HudMath.ItemDisplayName(ev.A) + " 命中！";
                    break;
            }
            if (!string.IsNullOrEmpty(toast))
            {
                _itemToast = toast;
                _itemToastRemaining = 2f;
            }
        }

        /// <summary>重开 KCP 会话：conv = tokenHash，发送经 UdpRt.SendKcp(ch1)。</summary>
        private void OpenKcp()
        {
            if (_kcp == null || !_udp.IsOpen) return;
            _kcp.Close();
            _kcp.Open(_tokenHash, send => _udp.SendKcp(send, Now));
            if (!_kcp.IsOpen) Log("[TK] kcp open failed: " + (_kcp.LastError ?? "unknown"));
        }

        /// <summary>清空道具实体缓存/视觉与 toast（race_start/race_end/回 Ready/断线/清理时调用）。</summary>
        private void ClearItemWorld()
        {
            _latestBoxMask = 0;
            _latestMissiles = null;
            _latestBananas = null;
            _hasSnapshotWorld = false;
            if (_itemVisual != null) _itemVisual.Clear();
            _itemToast = "";
            _itemToastRemaining = 0f;
            _autoItemTicks = 0;
            _incomingMissileId = -1;
            _incomingMissileAt = 0;
        }

        // ---------------- 插值渲染 / 观战 ----------------

        /// <summary>S4：本机统一显示视图（Predict 读预测器+VisOff；Follow 读 delay-0 采样+FollowOff；否则无效回退采样）。</summary>
        private void RefreshSelfView(double now)
        {
            bool predActive = _predictorEnabled && !_spectating && !_selfFinished && !_raceOver;
            bool predDisplay = predActive && _predictor.Synced && _predictor.Mode == PredictorMode.Predict;
            if (!predDisplay)
            {
                _effLeadInit = false; // 退出 Predict（Follow/Off/完赛/断线）：回 Predict 时以当前 lead 重新起步
            }
            if (predDisplay)
            {
                // 统一呈现时间轴 P = est：显示时刻直接取估算服务器时间（不再叠加 _effLead − 1 领先帧），
                // 与对手 SampleServerTime(est) / Follow 采样处于同一时刻；预测前沿仍领先 est lead 帧供回滚重放。
                // est/dt 始终落在预测状态环 [CurTick−(Capacity−1), CurTick) 内按小数相位插值，消除 30Hz 离散步进抖动。
                double displayTick = 0.0;
                if (_netClock.Synced)
                {
                    displayTick = _netClock.EstimatedServerTime(now) / NetClock.TickDt;
                }
                _predictor.SampleDisplayAt(displayTick, out float dispX, out float dispZ, out float dispYaw);
                _selfView.Valid = true;
                _selfView.FromPredict = true;
                _selfView.X = dispX + _predictor.VisOffX;
                _selfView.Y = 0f;
                _selfView.Z = dispZ + _predictor.VisOffZ;
                _selfView.Yaw = dispYaw;
                _selfView.Speed = _predictor.Speed;
                _selfView.DriftState = _predictor.DriftState;
                _selfView.Flags = _predictor.Flags;
                _selfView.DriftCharge = _predictor.DriftCharge;
            }
            else if (predActive && _predictor.Synced && _predictor.Mode == PredictorMode.Follow)
            {
                SnapshotBuffer.SampledKart k = default;
                bool found = false;
                int n = _buf.SampleServerTime(_netClock.EstimatedServerTime(now), _followSample, SnapshotBuffer.PredictionExtrapolateSec);
                for (int i = 0; i < n && i < _followSample.Length; i++)
                {
                    if (_followSample[i].Id == (byte)_slot)
                    {
                        k = _followSample[i];
                        found = true;
                        break;
                    }
                }
                _selfView.Valid = true;
                _selfView.FromPredict = false;
                if (found)
                {
                    _selfView.X = k.X + _predictor.FollowOffX;
                    _selfView.Y = k.Y;
                    _selfView.Z = k.Z + _predictor.FollowOffZ;
                    _selfView.Yaw = k.Yaw;
                    _selfView.Speed = k.Speed;
                    _selfView.DriftState = k.DriftState;
                    _selfView.Flags = k.Flags;
                    _selfView.DriftCharge = k.DriftCharge;
                }
                // 找不到本机采样：沿用上一帧 _selfView 显示值（不置 0 不跳变）
            }
            else
            {
                _selfView.Valid = false;
                _selfView.FromPredict = false;
            }
            // 记录本机实际显示坐标（EnterFollow/ExitFollow 手递手用）
            if (_selfView.Valid)
            {
                _lastSelfDisplayX = _selfView.X;
                _lastSelfDisplayZ = _selfView.Z;
            }
            else
            {
                int viewSlot = _spectating ? _spectateSlot : _slot;
                if (viewSlot >= 0 && viewSlot < _sampledCount)
                {
                    _lastSelfDisplayX = _sampled[viewSlot].X;
                    _lastSelfDisplayZ = _sampled[viewSlot].Z;
                }
            }
        }

        private bool IsPredictPresentation()
        {
            return _predictorEnabled && !_spectating && !_selfFinished && !_raceOver
                && _predictor.Synced
                && (_predictor.Mode == PredictorMode.Predict || _predictor.Mode == PredictorMode.Follow);
        }

        private void ResetOppSmooth()
        {
            Array.Clear(_oppSmoothValid, 0, _oppSmoothValid.Length);
            Array.Clear(_oppSmoothLastNow, 0, _oppSmoothLastNow.Length);
        }

        private void ApplyOpponentSmooth(int id, double now, ref SnapshotBuffer.SampledKart k,
            out float drawX, out float drawZ, out float drawYaw)
        {
            drawX = k.X;
            drawZ = k.Z;
            drawYaw = k.Yaw;
            if (id < 0 || id >= SnapshotBuffer.MaxKarts) return;
            float dx = k.X - _oppSmoothX[id];
            float dz = k.Z - _oppSmoothZ[id];
            if (!_oppSmoothValid[id] || dx * dx + dz * dz > OppSnapDist * OppSnapDist)
            {
                // 首次 / 隐藏后恢复 / 大幅瞬移（回滚或长丢包恢复）：直接对齐，避免长距离滑移
                _oppSmoothX[id] = k.X;
                _oppSmoothZ[id] = k.Z;
                _oppSmoothYaw[id] = k.Yaw;
                _oppSmoothValid[id] = true;
                _oppSmoothLastNow[id] = now;
                return;
            }
            double dtD = now - _oppSmoothLastNow[id];
            _oppSmoothLastNow[id] = now;
            if (dtD < 0.0) dtD = 0.0;
            if (dtD > 0.1) dtD = 0.1;
            float dt = (float)dtD;
            if (dt <= 0f)
            {
                drawX = _oppSmoothX[id];
                drawZ = _oppSmoothZ[id];
                drawYaw = _oppSmoothYaw[id];
                return;
            }
            // 差分速度/角速度前馈 + 向采样目标指数收敛（tau=OppSmoothTauSec）
            float predX = _oppSmoothX[id] + k.Vx * dt;
            float predZ = _oppSmoothZ[id] + k.Vz * dt;
            float predYaw = _oppSmoothYaw[id] + k.YawRate * dt;
            float beta = 1f - (float)Math.Exp(-dt / OppSmoothTauSec);
            float nx = predX + (k.X - predX) * beta;
            float nz = predZ + (k.Z - predZ) * beta;
            float ny = predYaw + Predictor.YawDelta(predYaw, k.Yaw) * beta;
            _oppSmoothX[id] = nx;
            _oppSmoothZ[id] = nz;
            _oppSmoothYaw[id] = ny;
            drawX = nx;
            drawZ = nz;
            drawYaw = ny;
        }

        private void UpdateRacers(double now)
        {
            if (_buf.Count == 0)
            {
                _sampledCount = 0;
                _netWarnFrame = true;
                return;
            }
            bool predPres = IsPredictPresentation();
            int n;
            bool warn;
            if (predPres)
            {
                // 统一呈现时间轴 P = est：对手/本机 Follow 同轴采样；外推上限 0.4s 与 Predictor 对齐
                double est = _netClock.EstimatedServerTime(now);
                n = _buf.SampleServerTime(est, _sampled, SnapshotBuffer.PredictionExtrapolateSec, out bool freezeBeyond);
                warn = freezeBeyond;
            }
            else
            {
                n = _buf.Sample(now, _sampled);
                warn = _buf.NetworkWarning;
                ResetOppSmooth();
            }
            _netWarnFrame = warn;
            if (n <= 0)
            {
                _sampledCount = 0;
                return;
            }
            _sampledCount = n;
            _lastKartCount = n;
            if (_spectating) EnsureSpectateTarget();
            for (int id = 0; id < n; id++)
            {
                SnapshotBuffer.SampledKart k = _sampled[id];
                // S4：本机统一视图（预测/Follow）驱动 KartView，其他车走统一时间轴/回退采样
                if (!_spectating && id == _slot && _selfView.Valid)
                {
                    EnsureRacer((byte)id);
                    KartView lr = _racers[id];
                    if (lr == null) continue;
                    if (!lr.gameObject.activeSelf) lr.gameObject.SetActive(true);
                    lr.Apply(_selfView.X, _selfView.Y, _selfView.Z, _selfView.Yaw, _selfView.Speed, false,
                        _selfView.DriftState, _selfView.Flags, _selfView.DriftCharge);
                    var lpos = new Vector3(_selfView.X, _selfView.Y, _selfView.Z);
                    if (_prevValid[id])
                    {
                        float lstep = Vector3.Distance(_prevPos[id], lpos);
                        if (lstep > _maxStep) _maxStep = lstep;
                        if (lstep > _winMaxStep) _winMaxStep = lstep;
                        if (lstep > _winMaxSelfStep) _winMaxSelfStep = lstep;
                        float ldyaw = Mathf.Abs(Mathf.DeltaAngle(_prevYaw[id] * Mathf.Rad2Deg, _selfView.Yaw * Mathf.Rad2Deg));
                        if (ldyaw > _maxYawStepDeg) _maxYawStepDeg = ldyaw;
                        if (ldyaw > _winMaxYawStepDeg) _winMaxYawStepDeg = ldyaw;
                    }
                    _prevPos[id] = lpos;
                    _prevYaw[id] = _selfView.Yaw;
                    _prevValid[id] = true;
                    continue;
                }
                // 完赛点击「观战」后车辆隐藏（服务端 flags bit3）：禁用建模并跳过插值/统计/小地图，不挡赛道其他车
                if (IsKartHidden(id, k))
                {
                    HideRacer(id);
                    continue;
                }
                EnsureRacer((byte)id);
                KartView r = _racers[id];
                if (r == null) continue;
                if (!r.gameObject.activeSelf) r.gameObject.SetActive(true);
                float drawX = k.X, drawZ = k.Z, drawYaw = k.Yaw;
                if (predPres)
                {
                    if (_predictor.Mode == PredictorMode.Predict)
                    {
                        // QQ 飞车式 Physics Simulation Blending：预测端碰撞把对手推开的半份残差叠加到对手渲染位置，
                        // 随 OppBlendTau 指数衰减回服务端权威
                        _predictor.GetOpponentBlendOffset((byte)id, out float blendX, out float blendZ);
                        k.X += blendX;
                        k.Z += blendZ;
                    }
                    ApplyOpponentSmooth(id, now, ref k, out drawX, out drawZ, out drawYaw);
                }
                r.Apply(drawX, k.Y, drawZ, drawYaw, k.Speed, k.Extrapolated, k.DriftState, k.Flags, k.DriftCharge);

                // 平滑度统计：逐渲染帧位移/转角（验收用）
                var pos = new Vector3(drawX, k.Y, drawZ);
                if (_prevValid[id])
                {
                    float step = Vector3.Distance(_prevPos[id], pos);
                    if (step > _maxStep) _maxStep = step;
                    if (step > _winMaxStep) _winMaxStep = step;
                    float dyaw = Mathf.Abs(Mathf.DeltaAngle(_prevYaw[id] * Mathf.Rad2Deg, drawYaw * Mathf.Rad2Deg));
                    if (dyaw > _maxYawStepDeg) _maxYawStepDeg = dyaw;
                    if (dyaw > _winMaxYawStepDeg) _winMaxYawStepDeg = dyaw;
                }
                _prevPos[id] = pos;
                _prevYaw[id] = drawYaw;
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
            if (_racers[slot] == null)
            {
                _racers[slot] = KartView.Create(slot, slot == _slot && !_spectating, SlotColors[slot % SlotColors.Length]);
                AttachCharacter(_racers[slot], slot);
            }
        }

        private bool IsKartHidden(int id, SnapshotBuffer.SampledKart k)
        {
            // 完赛滑行特写期间本人仍显示自身车辆与滑行镜头
            if (id == _slot && _selfFinished && _finishChoice != "spectate") return false;
            // 完赛隐藏位（他人在完赛瞬间即不可见/不可撞；本人点击观战后同样隐藏）
            if ((k.Flags & KartFlagHidden) != 0) return true;
            // 本机点击「观战」后不等下一帧快照即隐藏自身建模
            return id == _slot && _selfFinished && _finishChoice == "spectate";
        }

        private void HideRacer(int slot)
        {
            _prevValid[slot] = false;
            if (slot >= 0 && slot < SnapshotBuffer.MaxKarts) _oppSmoothValid[slot] = false;
            KartView r = _racers[slot];
            if (r != null && r.gameObject.activeSelf) r.gameObject.SetActive(false);
        }

        private string SlotAnimal(byte slot)
        {
            int i = slot;
            if (i >= 0 && i < _slotAnimals.Count) return NormalizeAnimal(_slotAnimals[i]);
            return DefaultAnimal;
        }

        /// <summary>按槽位配色 + 冻结的槽位动物实例化角色 prefab 挂到 KartView Visual 节点下本地零位零旋转（随车模旋转/抖动/闪烁）；缺失/非法回退占位。</summary>
        private void AttachCharacter(KartView view, byte slot)
        {
            if (view == null) return;
            int colorIdx = slot % 4;
            string color = SlotColorNames[colorIdx];
            string animal = SlotAnimal(slot);
            string prefabName = AnimalPrefabName(animal) + "_" + color;
            GameObject prefab = Resources.Load<GameObject>("Characters/" + prefabName);
            if (prefab == null)
            {
                Log($"[TK] character fallback slot={slot} prefab=Characters/{prefabName} (missing)");
                PlaceholderRacer.CreatePart(view.VisualTransform, "CharacterPlaceholder",
                    new Vector3(0f, 0.78f, -0.05f), new Vector3(0.5f, 0.7f, 0.45f), SlotColors[colorIdx]);
                return;
            }
            GameObject character = Instantiate(prefab, view.VisualTransform);
            character.name = "Character_" + prefabName;
            character.transform.localPosition = Vector3.zero;
            character.transform.localRotation = Quaternion.identity;
            character.transform.localScale = Vector3.one;
            Log($"[TK] character slot={slot} animal={animal} color={color} prefab={prefabName}");
        }

        private static string AnimalPrefabName(string animal)
        {
            switch (animal)
            {
                case "fika": return "Fika";
                case "mimi": return "Mimi";
                case "mochi": return "Mochi";
                case "pudding": return "Pudding";
                default: return "Fika";
            }
        }

        private static string NormalizeAnimal(string animal)
        {
            if (string.IsNullOrEmpty(animal)) return DefaultAnimal;
            return Array.IndexOf(LobbyModel.AnimalChoices, animal) >= 0 ? animal : DefaultAnimal;
        }

        /// <summary>清预测器/时钟状态（ClearRaceState、CloseAll 调用）。</summary>
        private void ResetPredictionState()
        {
            _netClock.Reset();
            _predictor.MarkOff();
            _predictorEnabled = false;
            _predAbandoned = false;
            ResetProximityState();
            _histCount = 0;
            _selfView.Valid = false;
            _selfView.FromPredict = false;
            Array.Clear(_latestKin, 0, _latestKin.Length);
            ResetOppSmooth();
            _netWarnFrame = false;
            _effLead = 0.0;
            _effLeadInit = false;
            _effLeadLastNow = 0.0;
        }

        private void ClearRaceState()
        {
            bool wasActive = _raceActive;
            _raceActive = false;
            _raceOver = false;
            _cursorShownInGame = false;
            _spectating = false;
            _slot = -1;
            _spectateSlot = -1;
            _raceEndView = null;
            _countdownStart = -1;
            _countdownSeconds = 0;
            _goUntil = 0;
            _sampledCount = 0;
            _latestTick = 0;
            _latestKarts = null;
            ClearItemWorld();
            _lastKartCount = 0;
            _sawSnapshot = false;
            _animalSetPending = false;
            _selfFinished = false;
            _finishPopup = false;
            _finishRank = 0;
            _finishTimeMs = 0;
            _finishCamStart = 0;
            _finishChoice = "";
            _finishFinalWait = false;
            _finishPendingView = null;
            _finishFinalDeadline = 0;
            _resultsWaitCoast = false;
            _resultsWaitDeadline = 0;
            _buf?.Clear();
            _input?.Reset();
            _pilot?.Reset();
            ResetPredictionState();
            _hardCorrTimes.Clear();
            _raceSeconds = 0f;
            if (_racers != null)
            {
                for (int i = 0; i < _racers.Length; i++)
                {
                    if (_racers[i] != null) _racers[i].gameObject.SetActive(false);
                }
            }
            _minimapModel.Visible = false;
            _minimapModel.Karts.Clear();
            _minimapModel.LocalSlot = -1;
            _minimapModel.ViewSlot = -1;
            _minimapModel.Spectating = false;
            RebuildSlotNames();
            if (wasActive) Log("[TK] race state cleared");
        }

        private void EnsureSpectateTarget()
        {
            if (_sampledCount <= 0) return;
            // 优先观战未完成者（laps_done < TotalLaps）；当前目标有效但已完赛且仍有未完赛者时自动切换
            int totalLaps = _hudModel.TotalLaps > 0 ? _hudModel.TotalLaps : 2;
            bool anyUnfinished = false;
            for (int i = 0; i < _sampledCount; i++)
            {
                if (_sampled[i].LapsDone < totalLaps)
                {
                    anyUnfinished = true;
                    break;
                }
            }
            bool curValid = _spectateSlot >= 0 && _spectateSlot < _sampledCount;
            if (curValid && (!anyUnfinished || _sampled[_spectateSlot].LapsDone < totalLaps)) return;
            int best = -1;
            int bestRank = int.MaxValue;
            for (int i = 0; i < _sampledCount; i++)
            {
                if (anyUnfinished && _sampled[i].LapsDone >= totalLaps) continue;
                int r = _sampled[i].Rank;
                if (r <= 0) r = int.MaxValue;
                if (r < bestRank)
                {
                    bestRank = r;
                    best = i;
                }
            }
            int pick = best >= 0 ? best : 0;
            int old = _spectateSlot;
            _spectateSlot = pick;
            if (old != _spectateSlot) Log($"[TK] spectate target slot={_spectateSlot} name={SpectateTargetName()}");
        }

        private string SpectateTargetName()
        {
            int slot = _spectating ? _spectateSlot : _slot;
            if (slot >= 0 && slot < _slotNames.Count) return _slotNames[slot];
            return "车 " + slot;
        }

        private void HandleSpectateMouse()
        {
            Mouse mouse = Mouse.current;
            if (mouse == null || _sampledCount <= 0) return;
            if (mouse.leftButton.wasPressedThisFrame) CycleSpectate(-1);
            else if (mouse.rightButton.wasPressedThisFrame) CycleSpectate(1);
        }

        private void CycleSpectate(int dir)
        {
            int n = _sampledCount;
            if (n <= 0) return;
            // 未完成者存在时只在未完成者间切换（观战剩下的未完赛玩家）；全部完赛才在全部车间切换
            int totalLaps = _hudModel.TotalLaps > 0 ? _hudModel.TotalLaps : 2;
            int unfinished = 0;
            for (int i = 0; i < n; i++)
            {
                if (_sampled[i].LapsDone < totalLaps) unfinished++;
            }
            int cur = _spectateSlot >= 0 && _spectateSlot < n ? _spectateSlot : 0;
            if (unfinished == 0 || unfinished == n)
            {
                _spectateSlot = ((cur + dir) % n + n) % n;
            }
            else
            {
                int step = dir >= 0 ? 1 : -1;
                int idx = cur;
                for (int k = 0; k < n; k++)
                {
                    idx = ((idx + step) % n + n) % n;
                    if (_sampled[idx].LapsDone < totalLaps)
                    {
                        _spectateSlot = idx;
                        break;
                    }
                }
            }
            Log($"[TK] spectate target slot={_spectateSlot} name={SpectateTargetName()}");
        }

        // ---------------- HUD / 大厅模型同步 ----------------

        private void SyncModels(double now)
        {
            if (_inReplay)
            {
                SyncReplayModels(now);
                return;
            }
            HudModel hm = _hudModel;
            hm.RaceVisible = _raceActive;
            hm.TotalLaps = 2;
            hm.TimeoutSeconds = _timeoutSeconds;
            hm.LastSnapshotTick = _latestTick;
            hm.RaceEnd = _raceEndView;
            hm.LocalPid = _playerId;
            hm.Spectating = _spectating && _raceActive && !_raceOver;
            hm.SpectateName = hm.Spectating ? SpectateTargetName() : "";
            hm.FinishPopupVisible = _raceActive && !_raceOver && _selfFinished && _finishPopup;
            hm.FinishRank = _finishRank;
            hm.FinishTimeMs = _finishTimeMs;
            hm.FinishPopupContinue = _finishFinalWait;
            hm.FinishCountdownSeconds = _finishFinalWait ? Mathf.Max(0, Mathf.CeilToInt((float)(_finishFinalDeadline - now))) : 0;
            hm.FinishWaitResults = _resultsWaitCoast;
            hm.SpectateWaitResults = _raceActive && !_raceOver && _resultsWaitCoast && _spectating;
            if (_raceActive)
            {
                bool warn = _sampledCount > 0 && _netWarnFrame && !_raceOver;
                hm.NetworkWarning = warn;
                hm.WaitingForData = _sampledCount == 0 || warn;
                hm.StatusText = warn ? "网络不稳定：等待数据..." : (_sampledCount == 0 && !_raceOver ? "等待数据..." : "");
                int viewSlot = _spectating ? _spectateSlot : _slot;
                if (viewSlot >= 0 && viewSlot < _sampledCount)
                {
                    SnapshotBuffer.SampledKart k = _sampled[viewSlot];
                    hm.LapDisplay = HudMath.LapDisplay(k.LapsDone, 2);
                    hm.Rank = k.Rank > 0 ? k.Rank : 1;
                    hm.KartCount = _sampledCount;
                    // S4：本机即时量读统一 SelfView（观战/未同步/完赛时 Valid=false 回退采样）
                    bool useSelf = !_spectating && _selfView.Valid;
                    hm.SpeedMps = useSelf ? _selfView.Speed : k.Speed;
                    byte viewDrift = useSelf ? _selfView.DriftState : k.DriftState;
                    hm.Drifting = viewDrift == 1;
                    hm.Boosting = viewDrift == 2;
                    hm.DriftCharge = HudMath.ChargeRatio(useSelf ? _selfView.DriftCharge : k.DriftCharge);
                    hm.ItemHeld = k.Item;
                    hm.Spinning = (k.Flags & 0x10) != 0;
                    hm.Slowed = (k.Flags & 0x20) != 0;
                    hm.Stunned = (k.Flags & 0x40) != 0;
                    // 黑边/红边只给本人（被命中者/被锁定者），观战/他人/已冲线完赛不显示
                    bool localView = !_spectating && !_raceOver && !_selfFinished && _slot >= 0 && viewSlot == _slot;
                    hm.HitFlash = localView && (k.Flags & (0x10 | 0x40)) != 0;
                    hm.IncomingMissile = localView && _incomingMissileId >= 0;
                    hm.ItemToast = _itemToast;
                    hm.ItemToastRemaining = _itemToastRemaining;
                }
                else
                {
                    hm.LapDisplay = 1;
                    hm.Rank = 1;
                    hm.KartCount = _sampledCount;
                    hm.SpeedMps = 0f;
                    hm.Drifting = false;
                    hm.Boosting = false;
                    hm.DriftCharge = 0f;
                    hm.ItemHeld = 0;
                    hm.Spinning = false;
                    hm.Slowed = false;
                    hm.Stunned = false;
                    hm.HitFlash = false;
                    hm.IncomingMissile = false;
                    hm.ItemToast = "";
                    hm.ItemToastRemaining = 0f;
                }
                hm.ShowTimer = !_raceOver;
            }
            else
            {
                hm.NetworkWarning = false;
                hm.WaitingForData = false;
                hm.StatusText = "";
                hm.LapDisplay = 1;
                hm.Rank = 1;
                hm.KartCount = 0;
                hm.SpeedMps = 0f;
                hm.Drifting = false;
                hm.Boosting = false;
                hm.DriftCharge = 0f;
                hm.ShowTimer = false;
                hm.ItemHeld = 0;
                hm.Spinning = false;
                hm.Slowed = false;
                hm.Stunned = false;
                hm.HitFlash = false;
                hm.IncomingMissile = false;
                hm.ItemToast = "";
                hm.ItemToastRemaining = 0f;
            }
            hm.CountdownText = ComputeCountdownText(now);

            MinimapModel mm = _minimapModel;
            mm.Track = _track;
            mm.Visible = _raceActive && _track != null;
            mm.LocalSlot = _slot;
            mm.ViewSlot = _spectating ? _spectateSlot : _slot;
            mm.Spectating = _spectating && _raceActive && !_raceOver;
            mm.Karts.Clear();
            for (int i = 0; i < _sampledCount; i++)
            {
                SnapshotBuffer.SampledKart k = _sampled[i];
                if (IsKartHidden(i, k)) continue;
                // S4：本机小地图用统一 SelfView 坐标（预测/Follow），其余车走采样
                if (!_spectating && i == _slot && _selfView.Valid)
                {
                    mm.Karts.Add(new MinimapKart { Slot = i, X = _selfView.X, Z = _selfView.Z, Yaw = _selfView.Yaw });
                }
                else
                {
                    mm.Karts.Add(new MinimapKart { Slot = i, X = k.X, Z = k.Z, Yaw = k.Yaw });
                }
            }

            LobbyModel lm = _lobbyModel;
            lm.Visible = true;
            lm.InRoom = _inRoom;
            lm.LocalPid = _playerId;
            lm.ShowJoinInputs = !autoJoin && !_inRoom;
            lm.RoomKey = _joinedKey;
            lm.RoomState = _roomState;
            lm.SelectedAnimal = _selectedAnimal;
            lm.Members.Clear();
            bool localReady = false;
            for (int i = 0; i < _roomMembers.Count; i++)
            {
                MemberRow m = _roomMembers[i];
                lm.Members.Add(m);
                if (m.Id == _playerId) localReady = m.Ready;
            }
            lm.LocalReady = _inRoom && localReady;
            lm.CanToggleReady = _inRoom && (_roomState == "Ready" || _roomState == "Countdown");
            lm.CanReplay = !_raceActive && !_inReplay;
            lm.StatusText = BuildStatusText();
        }

        /// <summary>S5：回放期间只同步回放相关 HUD/小地图/面板模型（不显示结算/倒计时/计时器/网络警告等实时元素）。</summary>
        private void SyncReplayModels(double now)
        {
            HudModel hm = _hudModel;
            hm.RaceVisible = true;
            hm.TotalLaps = _replayFile != null ? _replayFile.TotalLaps : 2;
            hm.TimeoutSeconds = _replayFile != null ? _replayFile.TimeoutS : 240;
            hm.ShowTimer = false;
            hm.WaitingForData = false;
            hm.NetworkWarning = false;
            hm.StatusText = "";
            hm.CountdownText = "";
            hm.RaceEnd = null;
            hm.Spectating = false;
            hm.SpectateName = "";
            hm.LocalPid = -1;
            hm.FinishPopupVisible = false;
            hm.FinishWaitResults = false;
            hm.SpectateWaitResults = false;
            hm.HitFlash = false;
            hm.IncomingMissile = false;
            hm.FinishRank = 0;
            hm.FinishTimeMs = 0;
            hm.FinishPopupContinue = false;
            hm.FinishCountdownSeconds = 0;
            hm.ItemHeld = 0;
            hm.Spinning = false;
            hm.Slowed = false;
            hm.Stunned = false;
            int fs = _replayCamera != null ? _replayCamera.FollowSlot : 0;
            int nk = _replayFile != null ? _replayFile.NKarts : 0;
            if (fs >= 0 && fs < _replaySampledCount)
            {
                SnapshotBuffer.SampledKart k = _replaySampledKarts[fs];
                hm.LapDisplay = HudMath.LapDisplay(k.LapsDone, hm.TotalLaps);
                hm.Rank = k.Rank > 0 ? k.Rank : 1;
                hm.KartCount = nk;
                hm.SpeedMps = k.Speed;
                hm.Drifting = k.DriftState == 1;
                hm.Boosting = k.DriftState == 2;
                hm.DriftCharge = HudMath.ChargeRatio(k.DriftCharge);
                hm.ItemHeld = k.Item;
                hm.Spinning = (k.Flags & 0x10) != 0;
                hm.Slowed = (k.Flags & 0x20) != 0;
                hm.Stunned = (k.Flags & 0x40) != 0;
            }
            else
            {
                hm.LapDisplay = 1;
                hm.Rank = 1;
                hm.KartCount = nk;
                hm.SpeedMps = 0f;
                hm.Drifting = false;
                hm.Boosting = false;
                hm.DriftCharge = 0f;
            }
            hm.LastSnapshotTick = _latestTick;
            hm.ItemToast = _itemToast;
            hm.ItemToastRemaining = _itemToastRemaining;

            MinimapModel mm = _minimapModel;
            mm.Track = _track;
            mm.Visible = _track != null;
            mm.ViewSlot = fs >= 0 && fs < _replayFinished.Length && _replayFinished[fs] ? -1 : fs;
            mm.LocalSlot = -1;
            mm.Spectating = false;
            mm.Karts.Clear();
            for (int i = 0; i < _replaySampledCount; i++)
            {
                if (_replayFinished[i]) continue; // 已完赛车 3D 不显示，小地图同样不画
                SnapshotBuffer.SampledKart k = _replaySampledKarts[i];
                mm.Karts.Add(new MinimapKart { Slot = i, X = k.X, Z = k.Z, Yaw = k.Yaw });
            }

            LobbyModel lm = _lobbyModel;
            lm.Visible = false;
            lm.CanReplay = false;
            _replayPanelModel.Visible = true;
        }

        /// <summary>S4：HardPerMin = 60s 滑窗硬校正次数 / 累计 raceSeconds（不足 60s 按分钟折算；顺带淘汰窗口外样本）。</summary>
        private float ComputeHardPerMin(double now)
        {
            for (int i = _hardCorrTimes.Count - 1; i >= 0; i--)
            {
                if (now - _hardCorrTimes[i] > 60.0) _hardCorrTimes.RemoveAt(i);
            }
            float hc = _hardCorrTimes.Count;
            return _raceSeconds < 60f ? hc * 60f / Mathf.Max(_raceSeconds, 1f) : hc;
        }

        /// <summary>S4：每帧填充 NetStatsModel（§7.2：1s 窗口结算上行丢包 EMA/下行缺口/重放速率，其余直接采预测器与时钟）。</summary>
        private void UpdateNetStats(double now)
        {
            if (_netStatsModel == null || _udp == null) return;
            if (_raceActive && !_raceOver) _raceSeconds += Time.deltaTime;

            double dt = now - _lastStatsNow;
            if (dt < 0.0) dt = 0.0;
            _lastStatsNow = now;
            _statWindowSec += (float)dt;
            if (_statWindowSec >= 1.0f)
            {
                // 上行丢包：1s 窗口内已发/已确认序号增量 → 丢包率 → 0.25 EMA；本窗口无发送则保持原值（不更新基准）
                uint dTx = unchecked(_udp.TxSeq - _statLastTxSeq);
                uint dAck = unchecked(_udp.LastAckedSeq - _statLastAckSeq);
                if (dTx > 0)
                {
                    float ratio = Mathf.Clamp((float)dAck / (float)dTx, 0f, 1f);
                    float loss = (1f - ratio) * 100f;
                    _uplinkLossEma += 0.25f * (loss - _uplinkLossEma);
                    _statLastTxSeq = _udp.TxSeq;
                    _statLastAckSeq = _udp.LastAckedSeq;
                }
                // 下行缺口：1s 窗口内缺失/(收到+缺失)比例；无快照保持上次值
                if (_dlWindowReceived + _dlWindowMissing > 0)
                {
                    _downlinkGapPct = (float)_dlWindowMissing / (float)(_dlWindowReceived + _dlWindowMissing) * 100f;
                    _dlWindowMissing = 0;
                    _dlWindowReceived = 0;
                }
                // 重放速率：窗口内 ReplayCount 增量 / 窗口秒数
                long dRep = _predictor.ReplayCount - _statLastReplays;
                _replaysPerSec = (float)(dRep / Math.Max((double)_statWindowSec, 0.001));
                _statLastReplays = _predictor.ReplayCount;
                _statWindowSec = 0f;
            }

            _netStatsModel.InjectDelayMs = _sim != null ? _sim.DelayMs : simDelayMs;
            _netStatsModel.InjectLossPct = _sim != null ? _sim.LossPct : simLossPct;
            _netStatsModel.RttMs = _udp.RttSec * 1000f;
            _netStatsModel.UplinkLossPct = _uplinkLossEma;
            _netStatsModel.DownlinkGapPct = _downlinkGapPct;
            _netStatsModel.ClockSynced = _netClock.Synced;
            _netStatsModel.EstServerTick = _netClock.EstimatedServerTick(now);
            _netStatsModel.TargetPredTick = _netClock.TargetPredTick(now);
            _netStatsModel.LeadTicks = _netClock.LeadTicks;
            _netStatsModel.DriftTicksPerMin = _netClock.DriftTicksPerMin;
            _netStatsModel.SnapshotLagTicks = (_netClock.Synced && _latestTick > 0 && _predictorEnabled && !_spectating)
                ? (int)((long)_netClock.EstimatedServerTick(now) - (long)_latestTick) : 0;
            _netStatsModel.UnconfirmedTicks = _selfView.Valid ? (int)((long)_predictor.CurTick - (long)_latestTick) : 0;

            if (!_predictorEnabled || _spectating || _selfFinished || _raceOver || _predictor.Mode == PredictorMode.Off)
                _netStatsModel.Mode = "OFF";
            else if (!_netClock.Synced)
                _netStatsModel.Mode = "WAIT";
            else if (_predictor.Mode == PredictorMode.Predict)
                _netStatsModel.Mode = "PRED";
            else
                _netStatsModel.Mode = "FOLLOW";

            _netStatsModel.CurPredTick = _predictor.CurTick;
            _netStatsModel.Replays = _predictor.ReplayCount;
            _netStatsModel.ReplaysPerSec = _replaysPerSec;
            _netStatsModel.LastReplayFrames = _predictor.LastReplayFrames;
            _netStatsModel.AvgReplayFrames = _predictor.ReplayCount > 0
                ? (float)((double)_predictor.ReplayFramesTotal / (double)_predictor.ReplayCount) : 0f;
            _netStatsModel.SmallCorr = _predictor.SmallCorrections;
            _netStatsModel.HardCorr = _predictor.HardCorrections;
            _netStatsModel.LastCorrM = _predictor.LastCorrectionMeters;
            _netStatsModel.MaxCorrM = _predictor.MaxCorrectionMeters;
            _netStatsModel.HardPerMin = ComputeHardPerMin(now);
            _netStatsModel.VisOffM = _predictor.Mode == PredictorMode.Follow
                ? Mathf.Sqrt(_predictor.FollowOffX * _predictor.FollowOffX + _predictor.FollowOffZ * _predictor.FollowOffZ)
                : Mathf.Sqrt(_predictor.VisOffX * _predictor.VisOffX + _predictor.VisOffZ * _predictor.VisOffZ);
        }

        private string ComputeCountdownText(double now)
        {
            if (_raceEndView != null) return "";
            if (_countdownStart >= 0)
            {
                float rem = _countdownSeconds - (float)(now - _countdownStart);
                return HudMath.FormatCountdown(rem);
            }
            if (_raceActive && !_raceOver && now < _goUntil) return "GO!";
            return "";
        }

        private string BuildStatusText()
        {
            if (!string.IsNullOrEmpty(_notice)) return _notice;
            switch (_phase)
            {
                case Phase.Connecting: return "正在连接服务器...";
                case Phase.Reconnecting: return $"连接断开，正在重连（第 {_reconnectAttempts + 1} 次尝试）...";
                case Phase.Offline: return "未连接";
                case Phase.Online:
                    if (!_inRoom)
                    {
                        if (_joinPending) return "正在进入房间...";
                        return autoJoin
                            ? "已连接，正在进入房间..."
                            : "已连接，填写昵称与 room key 后点击「进入房间」";
                    }
                    return "";
                default: return "";
            }
        }

        private void OnLobbyJoin(string name, string key)
        {
            name = (name ?? "").Trim();
            key = (key ?? "").Trim();
            if (name.Length == 0 || key.Length == 0)
            {
                _notice = "昵称与 room key 不能为空";
                return;
            }
            bool nameChanged = name != playerName;
            playerName = name;
            roomKey = key;
            _wantRoom = true;
            _notice = "";
            if (_phase == Phase.Online)
            {
                if (nameChanged || _nameForLogin != playerName)
                {
                    // 改名：会话名在服务端 login/resume 时写入；若在房间先退房，延迟 0.25s 等 leave 到服务端后再带 token 重连 resume
                    Log($"[TK] lobby rename {_nameForLogin} -> {playerName}, reconnecting to update session name");
                    if (_inRoom || _joinPending) SendTcp("{\"type\":\"leave_room\"}");
                    _inRoom = false;
                    _joinPending = false;
                    _retryJoinAt = 0;
                    _roomState = "";
                    _manualReadyCancel = false;
                    _joinedKey = "";
                    _roomMembers.Clear();
                    _animalSetPending = false;
                    RebuildSlotNames();
                    _renameReconnectAt = Now + 0.25;
                    return;
                }
                if (!_inRoom && !_joinPending) SendJoinRoom();
            }
            else if (_phase == Phase.Offline)
            {
                ConnectAndLogin();
            }
            // Connecting/Reconnecting：仅更新 playerName/roomKey/_wantRoom；OnSession 改名检查与 _wantRoom 会自动继续
        }

        private void OnLobbyAnimalChanged(string animal)
        {
            if (Array.IndexOf(LobbyModel.AnimalChoices, animal) < 0)
            {
                Log($"[TK] animal ignored invalid value={animal ?? "null"}");
                return;
            }
            if (_inRoom)
            {
                if (_phase != Phase.Online || (_roomState != "Ready" && _roomState != "Countdown"))
                {
                    Log($"[TK] animal ignored state={_roomState} phase={_phase} value={animal}");
                    return;
                }
                _selectedAnimal = animal;
                _lobbyModel.SelectedAnimal = animal;
                _animalSetPending = true;
                SendTcp("{\"type\":\"set_animal\",\"animal\":\"" + animal + "\"}");
                Log($"[TK] animal sent value={animal}");
            }
            else
            {
                _selectedAnimal = animal;
                _lobbyModel.SelectedAnimal = animal;
                Log($"[TK] animal selected value={animal} (local)");
            }
        }

        private void OnLobbyReady(bool value)
        {
            if (!_inRoom || _phase != Phase.Online) return;
            if (_roomState != "Ready" && _roomState != "Countdown") return;
            // 手动取消准备：记住并保持未准备（服务端回 Ready/取消倒计时广播不再触发 autoReady 回弹）；再点准备恢复
            _manualReadyCancel = !value;
            SendReady(value);
        }

        // ---------------- 断线重连 ----------------

        private void HandleDisconnect(double now)
        {
            Log($"[TK] tcp disconnected race={_raceActive} slot={_slot}");
            _hadDisconnect = true;
            _kcp?.Close();
            _udp.Close();
            _inRoom = false;
            _joinPending = false;
            _retryJoinAt = 0;
            _roomState = "";
            _manualReadyCancel = false;
            _joinedKey = "";
            _roomMembers.Clear();
            ClearRaceState();
            ScheduleReconnect();
        }

        private void ScheduleReconnect()
        {
            _phase = Phase.Reconnecting;
            _reconnectAt = Now + _reconnectDelay;
            Log($"[TK] reconnect scheduled in {_reconnectDelay:0.0}s");
            _reconnectDelay = Math.Min(_reconnectDelay * 1.5, 5.0);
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
            // 完赛特写（QQ飞车式）：本机跑完 2 圈后忽略输入自然滑行，镜头拉近并缓慢环绕车辆；
            // 点击观战后 _spectating=true 走普通追尾观战镜头；结算面板弹出时仍保持特写背景。
            if (_cam != null && _raceActive && !_spectating && _selfFinished && _slot >= 0 && _slot < _racers.Length)
            {
                KartView own = _racers[_slot];
                if (own != null && own.gameObject.activeSelf)
                {
                    Transform ft = own.transform;
                    double elapsed = Now - _finishCamStart;
                    float ang = 35f + (float)elapsed * 16f;
                    Vector3 center = ft.position + Vector3.up * 0.9f;
                    Vector3 closeDesired = center + Quaternion.AngleAxis(ang, Vector3.up) * (ft.forward * 4.8f) + Vector3.up * 1.1f;
                    float closeK = 1f - Mathf.Exp(-3.5f * Time.deltaTime);
                    _cam.transform.position = Vector3.Lerp(_cam.transform.position, closeDesired, closeK);
                    Quaternion closeRot = Quaternion.LookRotation(center - _cam.transform.position, Vector3.up);
                    _cam.transform.rotation = Quaternion.Slerp(_cam.transform.rotation, closeRot, 1f - Mathf.Exp(-6f * Time.deltaTime));
                    _cam.fieldOfView = Mathf.Lerp(_cam.fieldOfView, _baseFov, 1f - Mathf.Exp(-5f * Time.deltaTime));
                    return;
                }
            }
            int viewSlot = _spectating ? _spectateSlot : _slot;
            if (_cam == null || viewSlot < 0 || viewSlot >= _racers.Length) return;
            KartView target = _racers[viewSlot];
            if (target == null || !target.gameObject.activeSelf) return;
            Transform t = target.transform;
            // 漂移/Boost 时略拉广 FOV 并拉远追尾距离，强化速度感（街机风格）
            byte driftState = 0;
            if (!_spectating && _selfView.Valid) driftState = _selfView.DriftState;
            else if (viewSlot < _sampledCount) driftState = _sampled[viewSlot].DriftState;
            float wantFov = _baseFov + (driftState == 1 ? 8f : (driftState == 2 ? 14f : 0f));
            _cam.fieldOfView = Mathf.Lerp(_cam.fieldOfView, wantFov, 1f - Mathf.Exp(-5f * Time.deltaTime));
            _camDist = Mathf.Lerp(_camDist, driftState == 2 ? 11.5f : 10f, 1f - Mathf.Exp(-5f * Time.deltaTime));
            Vector3 desired = t.position - t.forward * _camDist + Vector3.up * 4.6f;
            float k = 1f - Mathf.Exp(-6f * Time.deltaTime);
            _cam.transform.position = Vector3.Lerp(_cam.transform.position, desired, k);
            Vector3 look = t.position + Vector3.up * 1.1f + t.forward * 3f;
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
            int hiddenCount = 0;
            for (int i = 0; i < _sampledCount; i++)
            {
                if (IsKartHidden(i, _sampled[i])) hiddenCount++;
            }
            sb.Append($" hidden={hiddenCount}");
            int viewSlot = _spectating ? _spectateSlot : _slot;
            if (viewSlot >= 0 && viewSlot < _racers.Length && _racers[viewSlot] != null)
            {
                Vector3 lp = _racers[viewSlot].transform.position;
                sb.Append($" pos=({lp.x:0.0},{lp.z:0.0})");
            }
            sb.Append($" maxStep={_maxStep:0.00}m maxYaw={_maxYawStepDeg:0.0} winStep={_winMaxStep:0.00}m winSelf={_winMaxSelfStep:0.00}m winYaw={_winMaxYawStepDeg:0.0} simDrop={_sim.Dropped} simQ={_sim.QueuedCount}");
            // S4：追加预测/校正/漂移字段（§7.4；OFF/WAIT 数值输出 0）
            string statsMode = _netStatsModel != null ? _netStatsModel.Mode : "OFF";
            bool statsActive = statsMode == "PRED" || statsMode == "FOLLOW";
            uint predTick = statsActive ? _predictor.CurTick : 0u;
            int leadTicks = statsActive && _netStatsModel != null ? _netStatsModel.LeadTicks : 0;
            long replays = statsActive ? _predictor.ReplayCount : 0L;
            long replayFrames = statsActive ? _predictor.ReplayFramesTotal : 0L;
            long smallCorr = statsActive ? _predictor.SmallCorrections : 0L;
            long hardCorr = statsActive ? _predictor.HardCorrections : 0L;
            float hardPerMin = statsActive && _netStatsModel != null ? _netStatsModel.HardPerMin : 0f;
            float lastCorr = statsActive ? _predictor.LastCorrectionMeters : 0f;
            float maxCorr = statsActive ? _predictor.MaxCorrectionMeters : 0f;
            float driftPerMin = statsActive ? _netClock.DriftTicksPerMin : 0f;
            sb.Append(string.Format(CultureInfo.InvariantCulture,
                " mode={0} predTick={1} lead={2} replays={3} replayFrames={4} small={5} hard={6} hardPerMin={7:0.00} lastCorr={8:0.000}m maxCorr={9:0.000}m drift={10:0.00}/min",
                statsMode, predTick, leadTicks, replays, replayFrames, smallCorr, hardCorr, hardPerMin, lastCorr, maxCorr, driftPerMin));
            Log(sb.ToString());
            _winMaxStep = 0;
            _winMaxSelfStep = 0;
            _winMaxYawStepDeg = 0f;
        }

        private void FinishAndQuit()
        {
            runSeconds = 0f;
            float hardPerMin = ComputeHardPerMin(Now);
            Log(string.Format(CultureInfo.InvariantCulture,
                "[TK_DONE] snaps={0} rendered={1} extrapFrames={2} warnFrames={3} maxStep={4:0.000}m maxYawStep={5:0.000} simDropped={6} reconnects={7} pings={8} replays={9} replayFrames={10} smallCorr={11} hardCorr={12} lastCorr={13:0.00}m maxCorr={14:0.00}m hardPerMin={15:0.00} raceSeconds={16:0.0} driftTicksPerMin={17:0.00}",
                _udp.RxSnapshots, _renderedFrames, _extrapFrames, _warnFrames, _maxStep, _maxYawStepDeg,
                _sim.Dropped, _reconnectOkCount, _pingsRx,
                _predictor.ReplayCount, _predictor.ReplayFramesTotal, _predictor.SmallCorrections, _predictor.HardCorrections,
                _predictor.LastCorrectionMeters, _predictor.MaxCorrectionMeters, hardPerMin, _raceSeconds, _netClock.DriftTicksPerMin));
            CloseAll();
            Application.Quit();
        }

        private void CloseAll()
        {
            ResetPredictionState();
            try { _kcp?.Close(); } catch { }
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
