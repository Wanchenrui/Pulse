#nullable enable
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Pulse;

internal enum HeatPlan : byte { Unknown, Balanced, Moderate, Cool, External }

internal interface IHeatPlans
{
    HeatPlan Active();
    bool Recognized(HeatPlan plan);
    bool Change(HeatPlan from, HeatPlan to);
}

internal interface IPowerSchemeAccess
{
    Guid ActiveScheme();
    bool ReadAcValue(Guid scheme, Guid setting, out uint value);
    bool WriteAcValue(Guid scheme, Guid setting, uint value);
    bool ApplyActiveScheme(Guid scheme);
    uint RefMaxMHz(bool pCore);
}

/// <summary>
/// Unified 7-slot power GUID access table (Contract §5.6):
/// [0]=PROCFREQMAX, [1]=PROCFREQMAX1, [2]=PERFBOOSTMODE,
/// [3]=CPMINCORES, [4]=CPMINCORES1, [5]=SHORTSCHEDPOLICY, [6]=PERFCHECK.
/// Handles PROCFREQMAX == 0 ("Unlimited") baseline sentinel safely.
/// </summary>
internal sealed unsafe class WindowsPowerSchemeAccess : IPowerSchemeAccess
{
    internal static readonly Guid SubProcessor = new("54533251-82be-4824-96c1-47b60b740d00");
    internal static readonly Guid[] SlotGuids =
    {
        new("75b0ae3f-bce0-45a7-8c89-c9611c25e100"), // [0] PROCFREQMAX (E-core cap MHz)
        new("75b0ae3f-bce0-45a7-8c89-c9611c25e101"), // [1] PROCFREQMAX1 (P-core cap MHz)
        new("be337238-0d82-4146-a960-4f3749d470c7"), // [2] PERFBOOSTMODE
        new("0cc5b647-c1df-4637-891a-dec35c318583"), // [3] CPMINCORES
        new("0cc5b647-c1df-4637-891a-dec35c318584"), // [4] CPMINCORES1
        new("bae08b81-2d5e-4688-ad6a-13243356654b"), // [5] SHORTSCHEDPOLICY
        new("4d2b0152-7d5c-498b-88e2-34345392a2c5")  // [6] PERFCHECK
    };

    [DllImport("powrprof.dll")] private static extern uint PowerGetActiveScheme(nint root, out Guid* active);
    [DllImport("powrprof.dll")] private static extern uint PowerSetActiveScheme(nint root, ref Guid plan);
    [DllImport("powrprof.dll")] private static extern uint PowerReadACValueIndex(nint root, ref Guid plan, ref Guid group, ref Guid setting, out uint value);
    [DllImport("powrprof.dll")] private static extern uint PowerWriteACValueIndex(nint root, ref Guid plan, ref Guid group, ref Guid setting, uint value);
    [DllImport("kernel32.dll")] private static extern nint LocalFree(nint data);
    [DllImport("kernel32.dll")] private static extern int GetSystemPowerStatus(byte* status);

    internal static bool IsOnAc()
    {
        byte* status = stackalloc byte[12];
        return GetSystemPowerStatus(status) != 0 && status[0] == 1;
    }

    public Guid ActiveScheme()
    {
        if (PowerGetActiveScheme(0, out Guid* p) != 0 || p == null) return Guid.Empty;
        try { return *p; }
        finally { LocalFree((nint)p); }
    }

    public bool ReadAcValue(Guid scheme, Guid setting, out uint value)
    {
        Guid group = SubProcessor;
        return PowerReadACValueIndex(0, ref scheme, ref group, ref setting, out value) == 0;
    }

    public bool WriteAcValue(Guid scheme, Guid setting, uint value)
    {
        if (!IsOnAc()) return false;
        Guid group = SubProcessor;
        return PowerWriteACValueIndex(0, ref scheme, ref group, ref setting, value) == 0;
    }

    public bool ApplyActiveScheme(Guid scheme)
    {
        if (!IsOnAc() || scheme == Guid.Empty || ActiveScheme() != scheme) return false;
        return PowerSetActiveScheme(0, ref scheme) == 0 && ActiveScheme() == scheme;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessorPower { internal uint Number, MaxMHz, CurrentMHz, Limit, MaxIdle, CurrentIdle; }
    [DllImport("powrprof.dll")]
    private static extern uint CallNtPowerInformation(int level, void* input, int inBytes, void* output, int outBytes);

    private bool queried;
    private uint eNominal, pNominal;
    public uint RefMaxMHz(bool pCore)
    {
        // MaxMhz is an OS-reported nominal reference, not a guaranteed turbo frequency.
        // Query only for an unlimited plan that actually needs a temperature cap.
        if (!queried)
        {
            queried = true;
            var topology = OsCapabilities.Current.Topology;
            int n = topology.LogicalProcessorCount;
            ProcessorPower* rows = stackalloc ProcessorPower[64];
            if (n is > 0 and <= 64 && CallNtPowerInformation(11, null, 0, rows, n * sizeof(ProcessorPower)) == 0)
            {
                for (int i = 0; i < n; i++)
                {
                    var row = rows[i];
                    if (row.Number >= n || row.MaxMHz is < 800 or > 10000) continue;
                    if (!topology.HasHeterogeneousCores || topology.CoreEfficiencyClass[row.Number] == topology.MaxEfficiencyClass)
                        pNominal = Math.Max(pNominal, row.MaxMHz);
                    else eNominal = Math.Max(eNominal, row.MaxMHz);
                }
                if (!topology.HasHeterogeneousCores) eNominal = pNominal;
            }
        }
        return pCore ? pNominal : eNominal;
    }
}

/// <summary>
/// Unified PowerCoordinator owning both the 5-stage thermal frequency ladder (slots [0..2])
/// and the Win10 in-place low-latency overlay (slots [3..6]) via 3-value power-overlay.wal.
/// Single PowerSetActiveScheme per state change; ThermalStage &gt; 0 always suppresses overlay unpark.
/// </summary>
internal sealed class PowerCoordinator : IDisposable
{
    private const uint MinSafeMHz = 1800;
    private const uint OverlayUnparkPct = 100;
    private const uint OverlayShortSched = 2;
    private const uint OverlayPerfCheckMs = 15;

    private readonly PowerOverlayStore store;
    private readonly IPowerSchemeAccess access;
    private readonly BrainAudit audit;
    private EventWaitHandle? manual;
    private PowerOverlayState? state;
    private bool initialized, inhibited, active, lastApplyFailed, authorityAcquired;
    private ThermalStage lastDesiredStage;
    private long nextRetry;

    internal string Status { get; private set; } = "";
    internal bool Warning { get; private set; }
    internal bool Owned => state != null && state.OwnedMask != 0;
    internal int CurrentPCoreCapMHz { get; private set; }
    internal int CurrentECoreCapMHz { get; private set; }
    internal bool SchemaUnknown => store.SchemaUnknown;
    internal bool Blocked => store.Blocked;

    internal PowerCoordinator(string dataDir, IPowerSchemeAccess access, BrainAudit audit)
    {
        this.access = access;
        this.audit = audit;
        store = new PowerOverlayStore(dataDir);
        // Zero constructor mutations: read-only WAL load only.
        store.Load(out state);
    }

    private bool ManualChoice()
    {
        manual ??= new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\PersonalPerfBar_UserPlan_20261212");
        return manual.WaitOne(0);
    }

    internal static uint ComputeCap(uint baseline, int deltaMHz, uint refMaxMHz)
    {
        if (deltaMHz <= 0) return baseline;
        if (baseline == 0)
        {
            // No reliable reference? Do not invent a cap from a different machine.
            if (refMaxMHz is < MinSafeMHz or > 10000) return 0;
            uint stepped = refMaxMHz > (uint)deltaMHz ? refMaxMHz - (uint)deltaMHz : MinSafeMHz;
            return Math.Max(MinSafeMHz, stepped);
        }
        // Non-zero baseline: NEVER raise above baseline cap.
        uint lowered = baseline > (uint)deltaMHz ? baseline - (uint)deltaMHz : MinSafeMHz;
        return Math.Min(baseline, Math.Max(MinSafeMHz, lowered));
    }

    private bool IsOurSlotValue(PowerOverlayState s, int i, uint current)
    {
        uint bit = 1u << i;
        return current == s.Intended[i] || ((s.PendingMask & bit) != 0 && current == s.PreviousApplied[i]);
    }

    /// <summary>
    /// Authorized startup crash recovery (Contract §5.6):
    /// - Restores Win10 overlay slots [3..6] immediately to Baseline[3..6].
    /// - For thermal slots [0..2], computes persistedStage = max(PreviousThermalStage, IntendedThermalStage)
    ///   and conservativeStage = max(persistedStage, (int)policy.Stage).
    ///   Calls policy.Recover(persistedStage, now) ONLY when (int)policy.Stage &lt; persistedStage.
    ///   Re-applies/verifies conservativeStage; never blindly re-enables boost before fresh cooldown.
    /// </summary>
    internal void RecoverFromWal(ThermalPolicy policy, long now)
    {
        if (store.Blocked || state == null || (state.OwnedMask == 0 && state.PendingMask == 0 && state.ReapplyPending == 0))
        {
            initialized = true;
            return;
        }
        Guid currentScheme = access.ActiveScheme();
        if (currentScheme == Guid.Empty)
        {
            // Temporarily unreadable active scheme — keep initialized=false and leave WAL untouched for retry.
            Warning = true;
            Status = "电源方案暂不可读，等待重试";
            return;
        }
        initialized = true;
        authorityAcquired = true;
        if (currentScheme != state.SchemeGuid)
        {
            state.OwnedMask = state.PendingMask = 0;
            state.ReapplyPending = 0;
            state.Phase = 0;
            state.PreviousThermalStage = state.IntendedThermalStage = 0;
            store.Save(state);
            audit.Add("POWER_RECOVER_SKIP", "电源方案已切换", "保留用户当前方案", false, ["启动恢复检测到方案 GUID 变化"]);
            return;
        }

        // 1. Immediately restore Win10 overlay slots [3..6] to baseline.
        uint restoredOverlay = 0;
        for (int i = 3; i < PowerOverlayState.SlotCount; i++)
        {
            uint bit = 1u << i;
            if ((state.OwnedMask & bit) == 0 && (state.PendingMask & bit) == 0) continue;
            if (access.ReadAcValue(state.SchemeGuid, WindowsPowerSchemeAccess.SlotGuids[i], out uint cur)
                && IsOurSlotValue(state, i, cur))
            {
                if (access.WriteAcValue(state.SchemeGuid, WindowsPowerSchemeAccess.SlotGuids[i], state.Baseline[i]))
                {
                    state.Intended[i] = state.Baseline[i];
                    state.PreviousApplied[i] = state.Baseline[i];
                    restoredOverlay |= bit;
                    state.OwnedMask &= ~bit;
                    state.PendingMask &= ~bit;
                }
            }
            else
            {
                state.OwnedMask &= ~bit;
                state.PendingMask &= ~bit;
            }
        }
        if (restoredOverlay != 0) state.ReapplyPending = 1;

        // 2. Conservative thermal re-adoption (never re-enable boost early, never downgrade higher live emergency).
        int persistedStage = Math.Max(state.PreviousThermalStage, state.IntendedThermalStage);
        int conservativeStage = Math.Max(persistedStage, (int)policy.Stage);
        if (conservativeStage > 0)
        {
            if ((int)policy.Stage < persistedStage)
                policy.Recover(persistedStage, now);
            ApplyStageTargets(state, (ThermalStage)conservativeStage, wantOverlay: false);
            audit.Add("POWER_RECOVER", "接续上次温控", $"保守档位 G{conservativeStage}", false,
                [$"WAL={persistedStage}, Live={(int)policy.Stage}", "等待连续低温读数后才允许解除"]);
        }
        else if (restoredOverlay != 0 || state.ReapplyPending != 0)
        {
            if (access.ApplyActiveScheme(state.SchemeGuid)) state.ReapplyPending = 0;
            state.Phase = state.OwnedMask == 0 && state.ReapplyPending == 0 ? (byte)0 : (byte)2;
            store.Save(state);
        }
    }

    private void ReleaseOverlayOnly(PowerOverlayState s)
    {
        if ((s.OwnedMask & PowerOverlayState.OverlayMask) == 0 && (s.PendingMask & PowerOverlayState.OverlayMask) == 0)
            return;
        Guid curScheme = access.ActiveScheme();
        bool sameScheme = curScheme != Guid.Empty && curScheme == s.SchemeGuid;
        var next = s.Clone();
        if (!sameScheme)
        {
            if (curScheme != Guid.Empty)
            {
                // User already switched active scheme — drop overlay ownership without switching user back.
                next.OwnedMask &= ~PowerOverlayState.OverlayMask;
                next.PendingMask &= ~PowerOverlayState.OverlayMask;
                next.Phase = next.OwnedMask == 0 && next.ReapplyPending == 0 ? (byte)0 : (byte)2;
                if (store.Save(next)) state = next;
            }
            return;
        }
        bool anyWritten = false;
        for (int i = 3; i < PowerOverlayState.SlotCount; i++)
        {
            uint bit = 1u << i;
            if ((next.OwnedMask & bit) == 0 && (next.PendingMask & bit) == 0) continue;
            next.Intended[i] = next.Baseline[i];
            next.PendingMask |= bit;
        }
        next.ReapplyPending = 1;
        if (!store.Save(next)) return;
        for (int i = 3; i < PowerOverlayState.SlotCount; i++)
        {
            uint bit = 1u << i;
            if ((next.OwnedMask & bit) == 0 && (next.PendingMask & bit) == 0) continue;
            if (!access.ReadAcValue(next.SchemeGuid, WindowsPowerSchemeAccess.SlotGuids[i], out uint cur))
                continue;
            if (cur == next.Baseline[i])
            {
                next.PreviousApplied[i] = next.Baseline[i];
                next.OwnedMask &= ~bit;
                next.PendingMask &= ~bit;
                continue;
            }
            if (!IsOurSlotValue(s, i, cur))
            {
                next.OwnedMask &= ~bit;
                next.PendingMask &= ~bit;
                continue;
            }
            if (access.WriteAcValue(next.SchemeGuid, WindowsPowerSchemeAccess.SlotGuids[i], next.Baseline[i])
                && access.ReadAcValue(next.SchemeGuid, WindowsPowerSchemeAccess.SlotGuids[i], out uint readBack)
                && readBack == next.Baseline[i])
            {
                next.PreviousApplied[i] = next.Baseline[i];
                next.OwnedMask &= ~bit;
                next.PendingMask &= ~bit;
                anyWritten = true;
            }
        }
        if (anyWritten)
        {
            if (access.ApplyActiveScheme(next.SchemeGuid)) next.ReapplyPending = 0;
        }
        else if (s.ReapplyPending == 0
            && (next.OwnedMask & PowerOverlayState.OverlayMask) == 0
            && (next.PendingMask & PowerOverlayState.OverlayMask) == 0)
        {
            next.ReapplyPending = 0;
        }
        next.Phase = next.OwnedMask == 0 && next.ReapplyPending == 0 ? (byte)0 : (byte)2;
        if (store.Save(next)) state = next;
    }

    private bool CaptureBaseline(Guid scheme)
    {
        var fresh = new PowerOverlayState { SchemeGuid = scheme, Generation = (state?.Generation ?? 0) + 1 };
        for (int i = 0; i < PowerOverlayState.SlotCount; i++)
        {
            if (access.ReadAcValue(scheme, WindowsPowerSchemeAccess.SlotGuids[i], out uint val))
            {
                fresh.SupportedMask |= 1u << i;
                fresh.Baseline[i] = val;
                fresh.PreviousApplied[i] = val;
                fresh.Intended[i] = val;
            }
        }
        if ((fresh.SupportedMask & PowerOverlayState.ThermalMask) == 0) return false;
        state = fresh;
        return true;
    }

    private void ApplyStageTargets(PowerOverlayState s, ThermalStage stage, bool wantOverlay)
    {
        int delta = ThermalPolicy.FreqDeltaMHz(stage);
        bool suppressOverlay = stage > ThermalStage.Normal || !wantOverlay;

        Span<uint> targets = stackalloc uint[PowerOverlayState.SlotCount];
        for (int i = 0; i < PowerOverlayState.SlotCount; i++) targets[i] = s.Baseline[i];

        if ((s.SupportedMask & 1u) != 0 && delta > 0)
            targets[0] = ComputeCap(s.Baseline[0], delta, s.Baseline[0] != 0 ? 0 : access.RefMaxMHz(false));
        if ((s.SupportedMask & 2u) != 0 && delta > 0)
            targets[1] = ComputeCap(s.Baseline[1], delta, s.Baseline[1] != 0 ? 0 : access.RefMaxMHz(true));
        if ((s.SupportedMask & 4u) != 0)
            targets[2] = stage == ThermalStage.Emergency ? 0u : s.Baseline[2];

        if (!suppressOverlay)
        {
            if ((s.SupportedMask & (1u << 3)) != 0) targets[3] = Math.Max(s.Baseline[3], OverlayUnparkPct);
            if ((s.SupportedMask & (1u << 4)) != 0) targets[4] = Math.Max(s.Baseline[4], OverlayUnparkPct);
            if ((s.SupportedMask & (1u << 5)) != 0) targets[5] = OverlayShortSched;
            if ((s.SupportedMask & (1u << 6)) != 0) targets[6] = OverlayPerfCheckMs;
        }

        uint changedMask = 0;
        for (int i = 0; i < PowerOverlayState.SlotCount; i++)
        {
            uint bit = 1u << i;
            if ((s.SupportedMask & bit) == 0) continue;
            if (targets[i] != s.Intended[i] || (s.PendingMask & bit) != 0)
                changedMask |= bit;
        }
        if (changedMask == 0 && s.ReapplyPending == 0 && s.IntendedThermalStage == (byte)stage)
        {
            CurrentECoreCapMHz = (int)targets[0];
            CurrentPCoreCapMHz = (int)targets[1];
            return;
        }

        // Pre-write WAL on a clone BEFORE mutating in-memory state or AC value indices.
        var next = s.Clone();
        next.PreviousThermalStage = next.IntendedThermalStage;
        next.IntendedThermalStage = (byte)stage;
        for (int i = 0; i < PowerOverlayState.SlotCount; i++)
        {
            uint bit = 1u << i;
            if ((next.SupportedMask & bit) == 0) continue;
            next.Intended[i] = targets[i];
            if (targets[i] != next.Baseline[i]) next.OwnedMask |= bit;
            if ((changedMask & bit) != 0) next.PendingMask |= bit;
        }
        next.Phase = 1;
        next.ReapplyPending = 1;
        if (!store.Save(next))
        {
            Warning = true;
            lastApplyFailed = true;
            Status = "电源预写失败，跳过切换";
            return;
        }
        state = next;

        bool anyWritten = false, anyWriteSucceeded = false, failed = false;
        for (int i = 0; i < PowerOverlayState.SlotCount; i++)
        {
            uint bit = 1u << i;
            if ((changedMask & bit) == 0) continue;
            if (!access.ReadAcValue(next.SchemeGuid, WindowsPowerSchemeAccess.SlotGuids[i], out uint cur))
            {
                failed = true;
                continue;
            }
            if (cur != next.Baseline[i] && !IsOurSlotValue(s, i, cur))
            {
                next.OwnedMask &= ~bit;
                next.PendingMask &= ~bit;
                continue;
            }
            bool wrote = access.WriteAcValue(next.SchemeGuid, WindowsPowerSchemeAccess.SlotGuids[i], targets[i]);
            if (wrote) anyWriteSucceeded = true;
            if (wrote && access.ReadAcValue(next.SchemeGuid, WindowsPowerSchemeAccess.SlotGuids[i], out uint readBack)
                && readBack == targets[i])
            {
                next.PreviousApplied[i] = targets[i];
                next.PendingMask &= ~bit;
                if (targets[i] == next.Baseline[i]) next.OwnedMask &= ~bit;
                anyWritten = true;
            }
            else failed = true;
        }

        if (anyWritten || next.ReapplyPending != 0)
        {
            if (access.ApplyActiveScheme(next.SchemeGuid)) next.ReapplyPending = 0;
            else failed = true;
        }
        if ((next.PendingMask & PowerOverlayState.ThermalMask) == 0 && next.ReapplyPending == 0)
        {
            // Advance PreviousThermalStage only once thermal slots are verified and applied.
            next.PreviousThermalStage = next.IntendedThermalStage;
        }
        else if (!anyWriteSucceeded && failed)
        {
            // Zero writes succeeded in OS — roll back intended stage & ownership for slots not previously owned.
            next.IntendedThermalStage = s.IntendedThermalStage;
            next.PreviousThermalStage = s.PreviousThermalStage;
            next.OwnedMask = s.OwnedMask;
            next.PendingMask = s.PendingMask;
            next.ReapplyPending = s.ReapplyPending;
            Array.Copy(s.Intended, next.Intended, PowerOverlayState.SlotCount);
        }
        next.Phase = next.OwnedMask == 0 && next.ReapplyPending == 0 ? (byte)0 : (byte)2;
        store.Save(next);

        Warning = failed;
        lastApplyFailed = failed;
        CurrentECoreCapMHz = (int)targets[0];
        CurrentPCoreCapMHz = (int)targets[1];
        Status = stage switch
        {
            ThermalStage.Emergency => "G4 已停用睿频",
            ThermalStage.Strong => $"G3 深度限频 (-700MHz)",
            ThermalStage.Moderate => $"G2 中度限频 (-400MHz)",
            ThermalStage.Mild => $"G1 轻度限频 (-200MHz)",
            _ => !suppressOverlay ? "Win10 游戏低延迟覆盖" : "温控均衡"
        };
    }

    internal void Tick(
        ThermalPolicy policy,
        bool wantWin10Overlay,
        long now,
        bool execute,
        bool useEvents,
        bool holdForHandoff)
    {
        Warning = false;
        execute &= policy.Fresh;
        if (execute && holdForHandoff)
        {
            Warning = true;
            Status = "等待旧版或进程交接，保持当前电源";
            return;
        }
        if (!execute)
        {
            if (authorityAcquired && active && state != null && (state.OwnedMask & PowerOverlayState.OverlayMask) != 0)
                ReleaseOverlayOnly(state);
            active = false;
            lastApplyFailed = false;
            Status = "";
            manual?.Dispose();
            manual = null;
            return;
        }
        if (store.Blocked)
        {
            Warning = true;
            Status = store.SchemaUnknown ? "电源记录版本未知" : "电源记录不可核验";
            return;
        }
        if (!active) { inhibited = false; active = true; }
        bool user = false;
        try { if (useEvents) user = ManualChoice(); }
        catch { Warning = true; Status = "无法监听手动电源信号"; return; }
        if (user)
        {
            inhibited = true;
            if (state != null)
            {
                state.OwnedMask = state.PendingMask = 0;
                state.ReapplyPending = 0;
                store.Save(state);
            }
            audit.Add("POWER_USER", "手动选择优先", "已停止接管电源设置", false, ["收到外部切换信号"]);
        }
        if (inhibited) { Status = "手动选择优先"; return; }

        if (!initialized)
        {
            RecoverFromWal(policy, now);
            if (!initialized) return;
        }
        authorityAcquired = true;

        // No changes pending and no thermal or legacy overlay request. Avoid querying the
        // user's active scheme every second. Capture a fresh baseline on the next real demand.
        if (!wantWin10Overlay && policy.Stage == ThermalStage.Normal &&
            (state == null || state.OwnedMask == 0 && state.PendingMask == 0 && state.ReapplyPending == 0 &&
                state.IntendedThermalStage == 0 && state.PreviousThermalStage == 0))
        {
            state = null;
            CurrentPCoreCapMHz = CurrentECoreCapMHz = 0;
            Status = "";
            return;
        }

        Guid currentScheme = access.ActiveScheme();
        if (currentScheme == Guid.Empty) { Warning = true; Status = "电源方案不可读"; return; }

        if (state == null || state.SchemeGuid != currentScheme)
        {
            if (state != null && state.OwnedMask != 0)
            {
                // User changed active power plan externally; preserve user choice.
                state.OwnedMask = state.PendingMask = 0;
                state.ReapplyPending = 0;
                store.Save(state);
                inhibited = true;
                Status = "手动选择优先";
                return;
            }
            if (!CaptureBaseline(currentScheme) || state == null)
            {
                Warning = true;
                Status = "当前方案不支持核心频率索引";
                return;
            }
        }

        ThermalStage desired = policy.Stage;
        var st = state;
        if (st == null) return;
        // RecheckCooling: never allow an expired release edge or bounce (e.g. G4->G1) to weaken active cooling.
        if (st.IntendedThermalStage > 0 && (int)policy.Stage < st.IntendedThermalStage && policy.ReleasedFrom < st.IntendedThermalStage)
        {
            policy.Recover(st.IntendedThermalStage, now);
            desired = (ThermalStage)st.IntendedThermalStage;
        }
        if (desired == ThermalStage.Normal && st.IntendedThermalStage > 0 && (!policy.Fresh || !policy.Distinct || policy.ReleasedFrom < st.IntendedThermalStage))
        {
            desired = (ThermalStage)st.IntendedThermalStage;
        }
        if (lastApplyFailed && desired == lastDesiredStage && now < nextRetry)
        {
            Warning = true;
            return;
        }
        lastDesiredStage = desired;
        ApplyStageTargets(st, desired, wantWin10Overlay);
        nextRetry = lastApplyFailed ? now + 15000 : 0;
    }

    internal static int VerifyHeatHandoff(string dataDir, IPowerSchemeAccess? access = null)
    {
        // Legacy smart-power.wal check
        string legacyPath = Path.Combine(dataDir, "smart-power.wal");
        if (File.Exists(legacyPath))
        {
            try
            {
                var data = BrainFile.Read(legacyPath);
                if (data.Length != 5 || data[0] != 'G' || data[1] != '2' || data[2] != 1 || data[3] is < 1 or > 3 || data[4] is < 1 or > 3)
                    return 33;
                var current = new WindowsHeatPlans().Active();
                if (current == HeatPlan.Unknown) return 33;
                if (current is HeatPlan.Cool or HeatPlan.Moderate && (data[3] == (byte)current || data[4] == (byte)current))
                    return 32;
            }
            catch { return 33; }
        }

        var overlayStore = new PowerOverlayStore(dataDir);
        if (!overlayStore.Load(out var st))
            return overlayStore.SchemaUnknown ? 37 : 33;
        if (st == null) return 0;

        int persistedStage = Math.Max(st.PreviousThermalStage, st.IntendedThermalStage);
        if (persistedStage > 0 || (st.OwnedMask & PowerOverlayState.ThermalMask) != 0)
        {
            var probe = access ?? new WindowsPowerSchemeAccess();
            Guid activeGuid = probe.ActiveScheme();
            if (activeGuid == Guid.Empty) return 33;
            if (activeGuid == st.SchemeGuid) return 32;
        }
        if (st.ReapplyPending != 0 || (st.OwnedMask & PowerOverlayState.OverlayMask) != 0)
            return 34;
        return 0;
    }

    public void Dispose()
    {
        manual?.Dispose();
        manual = null;
        // Observer-mode instances that never acquired authority must never mutate power-overlay.wal or OS plans.
        if (authorityAcquired && !store.Blocked && state != null && (state.OwnedMask & PowerOverlayState.OverlayMask) != 0)
            ReleaseOverlayOnly(state);
    }
}

/// <summary>Preserved Pulse 2 scheme verifier / Migration.cs compatibility helpers.</summary>
internal sealed unsafe class WindowsHeatPlans : IHeatPlans
{
    private static readonly Guid balanced = new("db118014-809d-4849-9caa-91b2803d14d4");
    private static readonly Guid moderate = new("a3f76e88-886c-4933-a30e-c1821d17b841");
    private static readonly Guid cool = new("1e860f89-92f5-460f-8d92-d06c372501d6");
    private static readonly Guid processor = new("54533251-82be-4824-96c1-47b60b740d00");
    private static readonly Guid boost = new("be337238-0d82-4146-a960-4f3749d470c7");
    private static readonly Guid efficiency = new("75b0ae3f-bce0-45a7-8c89-c9611c25e100");
    private static readonly Guid performance = new("75b0ae3f-bce0-45a7-8c89-c9611c25e101");
    private const string Caption = "Pulse G2 · 渐进降温 (E 3600 / P 4200 MHz)";

    [DllImport("powrprof.dll")] private static extern uint PowerGetActiveScheme(nint root, out Guid* active);
    [DllImport("powrprof.dll")] private static extern uint PowerSetActiveScheme(nint root, ref Guid plan);
    [DllImport("powrprof.dll")] private static extern uint PowerDuplicateScheme(nint root, ref Guid plan, Guid** target);
    [DllImport("powrprof.dll")] private static extern uint PowerReadACValueIndex(nint root, ref Guid plan, ref Guid group, ref Guid setting, out uint value);
    [DllImport("powrprof.dll")] private static extern uint PowerWriteACValueIndex(nint root, ref Guid plan, ref Guid group, ref Guid setting, uint value);
    [DllImport("powrprof.dll")] private static extern uint PowerWriteFriendlyName(nint root, ref Guid plan, nint group, nint setting, char* data, uint bytes);
    [DllImport("powrprof.dll")] private static extern uint PowerReadFriendlyName(nint root, ref Guid plan, nint group, nint setting, char* data, ref uint bytes);
    [DllImport("kernel32.dll")] private static extern nint LocalFree(nint data);

    public HeatPlan Active()
    {
        if (PowerGetActiveScheme(0, out Guid* p) != 0 || p == null) return HeatPlan.Unknown;
        try { return *p == balanced ? HeatPlan.Balanced : *p == moderate ? HeatPlan.Moderate : *p == cool ? HeatPlan.Cool : HeatPlan.External; }
        finally { LocalFree((nint)p); }
    }

    private static bool Match(Guid id, Guid key, uint expected)
    {
        Guid group = processor;
        return PowerReadACValueIndex(0, ref id, ref group, ref key, out uint value) == 0 && value == expected;
    }

    internal static bool Matches(HeatPlan plan)
    {
        if (plan == HeatPlan.Balanced) return Match(balanced, boost, 1) && Match(balanced, efficiency, 3800) && Match(balanced, performance, 4500);
        if (plan == HeatPlan.Cool) return Match(cool, boost, 0);
        if (plan != HeatPlan.Moderate) return false;
        Guid id = moderate;
        char* name = stackalloc char[128];
        uint length = 256;
        return PowerReadFriendlyName(0, ref id, 0, 0, name, ref length) == 0 && length == (Caption.Length + 1) * 2
            && new ReadOnlySpan<char>(name, Caption.Length).SequenceEqual(Caption)
            && Match(id, boost, 1) && Match(id, efficiency, 3600) && Match(id, performance, 4200);
    }

    public bool Recognized(HeatPlan plan) => Matches(plan);

    internal static bool EnsureModerate()
    {
        if (Matches(HeatPlan.Moderate)) return true;
        if (!Matches(HeatPlan.Balanced)) return false;
        Guid source = balanced, copy = moderate, group = processor, e = efficiency, p = performance;
        char* prior = stackalloc char[256];
        uint bytes = 512;
        Guid check = boost;
        if (PowerReadFriendlyName(0, ref copy, 0, 0, prior, ref bytes) != 2 ||
            PowerReadACValueIndex(0, ref copy, ref group, ref check, out _) != 2) return false;
        Guid* destination = &copy;
        if (PowerDuplicateScheme(0, ref source, &destination) != 0 || destination != &copy || copy != moderate) return false;
        fixed (char* name = Caption)
        {
            if (PowerWriteFriendlyName(0, ref copy, 0, 0, name, (uint)((Caption.Length + 1) * 2)) != 0) return false;
        }
        return PowerWriteACValueIndex(0, ref copy, ref group, ref e, 3600) == 0 &&
            PowerWriteACValueIndex(0, ref copy, ref group, ref p, 4200) == 0 && Matches(HeatPlan.Moderate);
    }

    public bool Change(HeatPlan from, HeatPlan to)
    {
        if (!WindowsPowerSchemeAccess.IsOnAc() || !Matches(from) || Active() != from || from == to ||
            !(from == HeatPlan.Balanced && to is HeatPlan.Moderate or HeatPlan.Cool ||
              from == HeatPlan.Moderate && to is HeatPlan.Balanced or HeatPlan.Cool ||
              from == HeatPlan.Cool && to == HeatPlan.Balanced)) return false;
        if (to == HeatPlan.Moderate && !EnsureModerate()) return false;
        if (!Matches(to) || !WindowsPowerSchemeAccess.IsOnAc() || Active() != from) return false;
        Guid id = to == HeatPlan.Moderate ? moderate : to == HeatPlan.Cool ? cool : balanced;
        return PowerSetActiveScheme(0, ref id) == 0 && Active() == to && Matches(to);
    }
}

/// <summary>Preserved legacy PowerLease wrapper for existing unit invariant tests.</summary>
internal sealed class PowerLease : IDisposable
{
    private readonly string marker;
    private readonly IHeatPlans plans;
    private readonly BrainAudit log;
    private EventWaitHandle? manual;
    private bool active, initialized, inhibited, invalid;
    private HeatPlan owned, fromPending, toPending;
    private long retry;
    private HeatPlan lastPlan;
    private long lastCheck;
    private bool recognized;
    private int lastGrade = -1;
    internal string State { get; private set; } = "";
    internal bool Warning { get; private set; }
    internal bool Owned => owned is HeatPlan.Cool or HeatPlan.Moderate;

    internal PowerLease(string folder, IHeatPlans plans, BrainAudit log)
    {
        this.plans = plans;
        this.log = log;
        marker = Path.Combine(folder, "smart-power.wal");
        try
        {
            if (!File.Exists(marker)) return;
            var bytes = BrainFile.Read(marker);
            if (bytes.Length != 5 || bytes[0] != 'G' || bytes[1] != '2' || bytes[2] != 1 ||
                bytes[3] is < 1 or > 3 || bytes[4] is < 1 or > 3) throw new InvalidDataException();
            fromPending = (HeatPlan)bytes[3];
            toPending = (HeatPlan)bytes[4];
        }
        catch (Exception) { invalid = true; }
    }

    private bool Store(HeatPlan from, HeatPlan to)
    {
        try
        {
            BrainFile.Replace(marker, new byte[] { (byte)'G', (byte)'2', 1, (byte)from, (byte)to }, true);
            fromPending = from;
            toPending = to;
            return true;
        }
        catch (Exception) { return false; }
    }

    private void Relinquish(string reason)
    {
        if (Owned || fromPending is HeatPlan.Moderate or HeatPlan.Cool || toPending is HeatPlan.Moderate or HeatPlan.Cool)
        {
            if (!Store(HeatPlan.Balanced, HeatPlan.Balanced)) invalid = true;
            log.Add("POWER_USER", "停止接管电源", reason, false, ["保持当前电源方案，未主动开启睿频"]);
        }
        owned = HeatPlan.Unknown;
        retry = 0;
    }

    private bool ManualChoice()
    {
        manual ??= new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\PersonalPerfBar_UserPlan_20261212");
        return manual.WaitOne(0);
    }

    internal static (bool Execute, bool Hold) Access(BrainConfig config, bool ready, bool legacy) =>
        (config.Thermal && !config.DryRun, !ready || legacy);

    internal static void RecheckCooling(ThermalPolicy policy, long now, HeatPlan owner)
    {
        if (owner is not (HeatPlan.Cool or HeatPlan.Moderate)) return;
        int actualGrade = owner == HeatPlan.Cool ? 4 : 2;
        if (policy.Grade < actualGrade && policy.ReleasedFrom < (owner == HeatPlan.Cool ? 4 : 2))
            policy.Recover(actualGrade, now);
    }

    internal void Tick(ThermalPolicy policy, long now, bool execute, bool useEvents, bool temporarilyUnavailable = false)
    {
        Warning = false;
        if (execute && temporarilyUnavailable)
        {
            lastPlan = HeatPlan.Unknown;
            Warning = true;
            State = "等待进程或旧版交接，保持当前电源";
            return;
        }
        if (!execute)
        {
            if (active) Relinquish("自动执行已关闭，保留当前电源选择");
            active = false;
            State = "";
            manual?.Dispose();
            manual = null;
            return;
        }
        if (invalid) { Warning = true; State = "电源恢复记录不可验证，未切换"; return; }
        if (!active) { inhibited = false; active = true; }
        bool user = false;
        try { if (useEvents) user = ManualChoice(); }
        catch (Exception) { Warning = true; State = "无法监听手动选择，保持当前方案"; return; }
        if (user) { Relinquish("收到手动选择信号"); inhibited = true; }
        if (inhibited) { State = "手动选择优先"; return; }
        var current = plans.Active();
        if (current == HeatPlan.Unknown) { Warning = true; State = "电源方案不可读"; return; }
        if (!initialized)
        {
            initialized = true;
            if (current is HeatPlan.Cool or HeatPlan.Moderate && (current == fromPending || current == toPending))
            {
                owned = current;
                int restoredGrade = current == HeatPlan.Cool ? 4 : 2;
                if (policy.Grade <= restoredGrade) policy.Recover(restoredGrade, now);
                log.Add("POWER_RECOVER", "接续自动降温", "重启后重新计时", false, ["当前方案与上次预写记录匹配", policy.Recovery]);
            }
            else if (fromPending is HeatPlan.Moderate or HeatPlan.Cool || toPending is HeatPlan.Moderate or HeatPlan.Cool)
                Relinquish("重启后已切换电源，保留新选择");
        }
        if (Owned && current != owned)
        {
            Relinquish("用户或其他程序已更改电源方案");
            inhibited = true;
            State = "手动选择优先";
            return;
        }
        if (!Owned && current != HeatPlan.Balanced)
        {
            State = current == HeatPlan.Cool ? "手动降温" : "其他电源方案";
            return;
        }
        if (current != lastPlan || now - lastCheck >= 15000)
        {
            lastPlan = current;
            lastCheck = now;
            recognized = plans.Recognized(current);
        }
        if (!recognized) { State = "电源参数变化或无法核验，保持当前方案"; Warning = true; return; }
        RecheckCooling(policy, now, owned);
        var desired = policy.Stage switch
        {
            ThermalStage.Emergency => HeatPlan.Cool,
            ThermalStage.Strong or ThermalStage.Moderate => HeatPlan.Moderate,
            _ => HeatPlan.Balanced
        };
        if (current == desired)
        {
            State = current switch { HeatPlan.Cool => "已停用睿频", HeatPlan.Moderate => "已限频", _ => "温控均衡" };
            return;
        }
        if (desired == HeatPlan.Balanced && (!policy.Distinct || !Owned || !policy.Fresh || policy.ReleasedFrom < 2))
        {
            State = "等待读数，保持降温";
            return;
        }
        if (lastGrade != policy.Grade) { lastGrade = policy.Grade; retry = 0; }
        if (now < retry) { Warning = true; State = "切换未生效，等待重试"; return; }
        retry = now + 15000;
        if (!Store(current, desired))
        {
            Warning = true;
            State = "电源预写失败，已取消切换";
            return;
        }
        if (plans.Change(current, desired))
        {
            owned = desired == HeatPlan.Balanced ? HeatPlan.Unknown : desired;
            retry = 0;
            if (!Store(desired, desired)) Warning = true;
            State = desired == HeatPlan.Balanced ? "已恢复温控均衡" : desired == HeatPlan.Cool ? "已停用睿频" : "已限频";
        }
        else
        {
            Warning = true;
            State = "电源切换未核验，检查当前方案";
            if (plans.Active() == current && !Store(current, current)) invalid = true;
        }
    }

    public void Dispose() { manual?.Dispose(); manual = null; }
}
