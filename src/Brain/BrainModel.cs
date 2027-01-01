#nullable enable
using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pulse;

// Delivered only to a local console. Never added to status.json, CSV,
// saved game data, decision history, feedback or the learning model.
internal sealed class ChargeLine
{
    public string Name = "";
    public double MiB, Change;
    public double ResidentMiB = double.NaN;
    public int Count;
    public bool Foreground;
}
internal sealed class ChargeView
{
    public long Time, PeriodMs;
    public int Groups;
    public double SessionMiB;
    public double ResidentMiB = double.NaN;
    public MachineCharge? Machine;
    public MemoryCare? Care;
    public ChargeLine[] Rows = [];

    internal ChargeView With(MachineCharge? machine, MemoryCare? care) => new()
    {
        Time = Time, PeriodMs = PeriodMs, Groups = Groups, SessionMiB = SessionMiB,
        ResidentMiB = ResidentMiB, Machine = machine, Care = care, Rows = Rows
    };
}
internal sealed class MemoryCare
{
    public string State = "", Detail = "", Target = "";
    public double BeforeMiB = double.NaN, NowMiB = double.NaN;
    public int Seconds;
    public GameReview? Match;
}
internal sealed class GameReview
{
    public long Time;
    public bool Live;
    public double MinAvailableGiB, MarginGiB, CommitPct, LeagueUiMiB, BrowserMiB;
    public int LowSeconds, Actions;
}

internal sealed class MachineCharge
{
    public long Time;
    public int Processes;
    public double TotalMiB = double.NaN, PrivateMiB = double.NaN, SessionZeroMiB = double.NaN;
    public double ResidentMiB = double.NaN, GapMiB = double.NaN, DriftMiB = double.NaN;
    public double PagedMiB = double.NaN, NonpagedMiB = double.NaN, SharedMiB = double.NaN;
    public double PageTableMiB = double.NaN, PfnMiB = double.NaN, WslMiB = double.NaN;
}

partial class Sample
{
    internal ChargeView? Charges;
    public string Scene = "Daily", SceneName = "日常办公", SceneReason = "", BrainStatus = "正在识别", BrainDetail = "";
    public string TopCpu = "", GrowthTop = "", Target = "";
    public int ThermalGrade, Leases, Workers, BrainAlert, EfficiencyCores;
    public long ProcessScanStamp;
    public double WorkerCores = double.NaN, WorkerMiB = double.NaN, TopCpuPct = double.NaN;
    public bool GamePresent, GameForeground, Paused, InvalidContext;
    // A rule's clock and eligibility belong to the sample being transported.
    // Extra flag 32 denotes missing producer ticks in the desktop ring.
    internal long RuleTime, RuleFrameTime;
    internal byte RuleFlags;
    public bool PackageVerified => (RuleFlags & 5) == 5;
    internal FrameEvidence Evidence;
    internal long FrameSampleQpc, FramePublishQpc;
    internal bool FrameTimingExpired;
    internal bool ComparableFrames => !InvalidContext && !Locked && !IsLoadingScreen && !FrameTimingExpired && ForegroundFrames
        && FrameCount >= 20 && Evidence == FrameEvidence.Valid && double.IsFinite(Low) && Low > 0;

    // Pulse 3.1 AetherBrain telemetry fields (Contract §3)
    public int HealedCount, AntiHijackCount, ShieldedCount, TrimmedCount, GovernorRatePct = 100, PCoreCapMHz, ECoreCapMHz;
    public bool SpilloverActive, GovernorActive, Verifying, WaitingBaseline;
    public int PackingCount, PendingCount, VerifiedBlocks;
    public double BatchRisk;
    public double CommitVelocity = double.NaN, SprtLambda = 0;
    public string Authority = "Observer";

    // One activity snapshot. PID lists are short-lived inputs and never written to history or Studio.
    internal int[] AudioPids = [], DecodePids = [], EncodePids = [], ComputePids = [], VisiblePids = [], ProtectedPids = [];
    internal bool AudioAttributionComplete;
    internal bool MediaPlayback, MediaForeground, SecondaryPresenterVerified, HardwareNoise, AudioGlitch;
    internal long ActivityStamp; // Environment.TickCount64, zero = no usable attribution.
    internal bool ActivityFresh(long now) => ActivityStamp > 0 && now - ActivityStamp is >= 0 and <= 4000;
    public string LearningStage = "观察中", LearningReason = "", LearningTarget = "", LearningOutcome = "";
    public string LearningTargetId = ""; // Opaque per-episode UI handle. Never a PID, path or long-lived identifier.
    public int LearnedWindows, NegativeFeedback;
    // Retained observations in each model, distinct from the historical window total.
    public int BaselineWindows, YieldWindows, EfficiencyWindows;
    // Progress requires both a verified candidate and the relevant foreground condition.
    public int CompetitionMs, CompetitionRequiredMs;
    public string CompetitionState = "idle", CompetitionReason = "";
}

/// <summary>Each switch controls its built-in policy. No automatic system changes by default.</summary>
public sealed class BrainConfig
{
    public bool DryRun { get; set; } = true;
    public bool Games { get; set; } = true;
    public bool Media { get; set; } = true;
    public bool Daily { get; set; } = true;
    public bool Learning { get; set; } = true;
    public bool Thermal { get; set; } = true;
    public bool QosHealer { get; set; } = true;
    public bool AntiHijack { get; set; } = true;
    public bool MemoryShield { get; set; } = true;
    public bool GameMemory { get; set; } = true;
    // Accept old layouts without ever re-enabling irreversible working-set eviction.
    public bool GentleTrim { get => false; set { } }
    public bool Spillover { get; set; } = true;
    public bool JobGovernor { get; set; } = true;
    // A job's CPU limit can be removed but membership lasts until process exit. Legacy true is insufficient.
    public bool AllowJobAssignment { get; set; }
    public string[] Whitelist { get; set; } = Array.Empty<string>();
    public BrainRule[] Rules { get; set; } = Array.Empty<BrainRule>();
}

// Numbers used for display are shortened in telemetry JSON. Rounding the two
// rule boundaries can remove the hysteresis or change which sample opens it.
internal sealed class RuleBoundary : JsonConverter<double>
{
    public override double Read(ref Utf8JsonReader r, Type type, JsonSerializerOptions options) => r.GetDouble();
    public override void Write(Utf8JsonWriter w, double value, JsonSerializerOptions options) => w.WriteNumberValue(value);
}

public sealed class BrainRule
{
    public string Id { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool DryRun { get; set; } = true;
    // Any, Daily, Competitive, HeavyGame, Media, Compute. Never execute custom rules on the lock screen.
    public string Scene { get; set; } = "Any";
    // low and forecast trigger below their threshold, all other metrics above.
    public string Metric { get; set; } = "cpuTemp";
    [JsonConverter(typeof(RuleBoundary))]
    public double Threshold { get; set; } = 82;
    public int Seconds { get; set; } = 5;
    // alert, yield or cool. "cool" can request G2+, never bypass the hardware guard.
    public string Action { get; set; } = "alert";
    [JsonConverter(typeof(RuleBoundary))]
    public double Release { get; set; } = 74;
    public int ReleaseSeconds { get; set; } = 30;
}

public sealed class DecisionTrace
{
    public DateTimeOffset Time { get; set; }
    public string Rule { get; set; } = "";
    public string Scene { get; set; } = "";
    public string Action { get; set; } = "";
    public string Result { get; set; } = "";
    public string Target { get; set; } = "";  // Executable name only. Never log an image path or a window title.
    public int Count { get; set; }
    public bool DryRun { get; set; }
    public string[] Evidence { get; set; } = Array.Empty<string>();
    public TracePoint? Before { get; set; }
    public TracePoint? After { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public FeedbackReplay? Replay { get; set; }
}

// Numeric-only payload saved on explicit feedback. No process identities, wall
// timestamps or sampled titles. Empty gap arrays mean the source was unavailable.
public sealed class FeedbackReplay
{
    public int Version { get; set; }
    public int[][] Points { get; set; } = [];
    public int[] MediaGap { get; set; } = [];
    public int[] ForegroundGap { get; set; } = [];
    public string MediaNote { get; set; } = "";
    public string ForegroundNote { get; set; } = "";
}

public sealed class TracePoint
{
    public double? Low { get; set; }
    public double? P99 { get; set; }
    public double? CpuTemp { get; set; }
    public double? Dpc { get; set; }
}
