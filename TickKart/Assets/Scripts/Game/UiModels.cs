using System.Collections.Generic;

namespace TickKart.Game
{
    /// <summary>结算面板的一行（对应 race_end.results 条目）。</summary>
    public sealed class ResultRow
    {
        public long Id;
        public string Name = "";
        public int Rank;
        public int Laps;
        public int TimeMs;
        public bool Finished;
    }

    /// <summary>大厅成员列表的一行（对应 room_state.members 条目）。</summary>
    public sealed class MemberRow
    {
        public long Id;
        public string Name = "";
        public bool Ready;
        public bool Offline;
        public string Animal = "fika";
    }

    /// <summary>race_end 视图（结算面板数据，持续到回 Ready 由 NetworkRunner 清空）。</summary>
    public sealed class RaceEndView
    {
        public string Reason = "";
        public int RaceTimeMs;
        public string ReplayId = ""; // race_end.replay_id；无则空串
        public readonly List<ResultRow> Results = new List<ResultRow>();
    }

    /// <summary>HUD 每帧展示的数据（NetworkRunner 从快照/事件填充；Hud.OnGUI 只读）。</summary>
    public sealed class HudModel
    {
        public bool RaceVisible;      // Racing/Results 期间为 true
        public bool WaitingForData;   // 无快照或网络告警（显示 等待数据... / StatusText）
        public bool NetworkWarning;
        public string StatusText = "";
        public int LapDisplay = 1;    // 1..TotalLaps
        public int TotalLaps = 2;
        public int Rank = 1;
        public int KartCount;
        public float SpeedMps;
        public float DriftCharge;     // 0..1，观战目标/本机的集气槽总进度（已存 + 本次蓄力）
        public bool Drifting;         // DriftState == 1（漂移蓄力中）
        public bool Boosting;         // DriftState == 2（集气槽攒满自动喷射）
        public uint LastSnapshotTick;
        public int TimeoutSeconds = 240;
        public bool ShowTimer;        // Racing 阶段显示右上剩余时间
        public string CountdownText = ""; // "3"/"2"/"1"/"GO!"，空=不显示
        public RaceEndView RaceEnd;   // 非空=显示结算面板
        public bool Spectating;
        public string SpectateName = "";
        public long LocalPid = -1;
        public bool FinishPopupVisible; // 本机跑完全 2 圈等待选择（观战未完赛者 / 最后完赛者继续查看战绩 / 等待结算）
        public int FinishRank;
        public int FinishTimeMs;
        public bool FinishPopupContinue;   // true=最后完赛者：弹窗按钮为「继续」（点击立刻显示战绩面板，倒计时结束自动显示）
        public int FinishCountdownSeconds; // 「继续」模式剩余秒数（0=不显示/已到期）
        public bool FinishWaitResults;     // true=提前完赛者等待结算（all_finished 滑行展示期，等服务端 results_show）：弹窗提示「比赛结束，等待结算…」且无按钮
        public bool SpectateWaitResults;   // true=观战者等待结算（all_finished 滑行展示期，含提前完赛点击观战/赛中观战，等服务端 results_show）：中央弹窗提示「等待结算中…」且无按钮
        public byte ItemHeld;          // 道具槽 0=空 1=加速 2=追踪导弹 3=香蕉（本机或观战目标）
        public string ItemToast = "";  // 道具事件提示（ItemToastRemaining>0 时在道具槽上方显示）
        public float ItemToastRemaining; // 秒，>0 显示
        public bool Spinning;          // 快照 flags bit4：香蕉失控中（车模顺时针旋转）
        public bool Slowed;            // 快照 flags bit5：减速中
        public bool Stunned;           // 快照 flags bit6：导弹原地晕眩中
        public bool HitFlash;          // 本机（非观战）受击窗口内：屏幕半透明黑色径向暗角（黑边）
        public bool IncomingMissile;   // 本机（非观战）被导弹锁定：屏幕红色边缘闪烁（导弹从快照消失即清除）
    }

    /// <summary>小地图上一辆参赛车的位置/朝向（NetworkRunner 从插值快照填充）。</summary>
    public sealed class MinimapKart
    {
        public int Slot;
        public float X;
        public float Z;
        public float Yaw;
    }

    /// <summary>基础小地图数据（S2 IMGUI；S6 替换为正式 UI；Hud 独立绘制，右上剩余时间下方）。</summary>
    public sealed class MinimapModel
    {
        public bool Visible;
        public bool Spectating;
        public TrackData Track;
        public int LocalSlot = -1;
        public int ViewSlot = -1;
        public readonly List<MinimapKart> Karts = new List<MinimapKart>();
    }

    /// <summary>迷你大厅/准备面板数据（S2 IMGUI；S6 替换为正式大厅）。</summary>
    public sealed class LobbyModel
    {
        public bool Visible = true;
        public bool ShowJoinInputs;   // autoJoin=false 且未进房且已在线/连接中
        public string NameInput = "unity";
        public string RoomKeyInput = "k1";
        public string StatusText = "";
        public bool InRoom;
        public string RoomKey = "";
        public string RoomState = "";
        public readonly List<MemberRow> Members = new List<MemberRow>();
        public long LocalPid = -1;
        public bool CanToggleReady;   // RoomState 为 Ready/Countdown
        public bool CanReplay;        // !_raceActive && !_inReplay（回放按钮可用）
        public bool LocalReady;
        public string SelectedAnimal = "fika";
        public static readonly string[] AnimalChoices = { "fika", "mimi", "mochi", "pudding" };
    }

    // ---------- S5 回放 UI 模型（纯数据；ReplayPanel/ReplayDialog 只读绘制，NetworkRunner 填充） ----------

    public enum ReplayDialogMode
    {
        None,
        Download,
        Play,
    }

    public enum ReplayRowState
    {
        None,
        Downloading,
        Downloaded,
        Failed,
    }

    /// <summary>回放弹窗·服务端列表行（来自 replay_list 响应 + 本地已下载判定 + 下载进度）。</summary>
    public sealed class ReplayServerRow
    {
        public string Id = "";
        public long Time;
        public string Room = "";
        public string Track = "";
        public string Players = "";
        public int DurationMs;
        public long Size;
        public ReplayRowState State;
        public float Progress;
        public string Error = "";
    }

    /// <summary>回放弹窗·本地列表行（扫描 runtime-data/replays/*.tkr + ReadMeta）。</summary>
    public sealed class ReplayLocalRow
    {
        public string Id = "";
        public string Path = "";
        public long Time;
        public string Room = "";
        public string Track = "";
        public string Players = "";
        public int DurationMs;
        public long Size;
        public bool Valid;
        public string Error = "";
    }

    /// <summary>回放列表弹窗模型（下载模式列服务端、播放模式列本地）。</summary>
    public sealed class ReplayDialogModel
    {
        public bool Visible;
        public ReplayDialogMode Mode = ReplayDialogMode.None;
        public string StatusText = "";
        public readonly List<ReplayServerRow> ServerRows = new List<ReplayServerRow>();
        public readonly List<ReplayLocalRow> LocalRows = new List<ReplayLocalRow>();
    }

    /// <summary>回放画面左下角车辆列表的一行：名次 + 昵称 + 道具名（不显示动物/颜色）；Finished=当前回放时刻该车已完赛（灰显、不可选）。</summary>
    public sealed class ReplayCarRow
    {
        public int Slot;
        public int Rank;
        public string Name = "";
        public byte Item;
        public bool Finished;
    }

    /// <summary>回放控制条 + 车辆列表面板模型（ReplayPanel 只读绘制，NetworkRunner.UpdateReplay 刷新）。</summary>
    public sealed class ReplayPanelModel
    {
        public bool Visible;
        public float Time;
        public float Duration;
        public bool Playing;
        public int Speed = 1;
        public bool FreeMode;
        public int FocusSlot;
        public readonly List<ReplayCarRow> Cars = new List<ReplayCarRow>();
    }
}
