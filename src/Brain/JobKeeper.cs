#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;

namespace Pulse;

/// <summary>
/// Crash-safe Win32 Job Object PI CPU Rate Governor + 4-handle --job-keeper supervisor.
/// - Anonymous job configured with JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK (0x1000) — NEVER KILL_ON_JOB_CLOSE!
/// - Only standalone (IsProcessInJob == 0) verified E_i == 1 batch workers are eligible.
/// - 4-handle PROC_THREAD_ATTRIBUTE_HANDLE_LIST serialized under ProcessGate.Sync with hKeeperReady barrier.
/// - Pre-assignment DPAPI governor.wal (0x474F5603) + MayBeCapped flag persisted before HARD_CAP.
/// </summary>
internal sealed unsafe class JobGovernor : IDisposable
{
    private const int JobObjectBasicProcessIdList = 3;
    private const int JobObjectExtendedLimitInformation = 9;
    private const int JobObjectCpuRateControlInformation = 15;
    private const uint JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK = 0x00001000;
    private const uint JOB_OBJECT_CPU_RATE_CONTROL_ENABLE = 0x00000001;
    private const uint JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP = 0x00000004;
    private const uint JOB_OBJECT_SET_ATTRIBUTES_AND_QUERY = 0x0006;
    private const uint EVENT_MODIFY_STATE = 0x0002;
    private const uint DUPLICATE_NONE = 0;
    private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    private const uint CREATE_NO_WINDOW = 0x08000000;
    private const nint PROC_THREAD_ATTRIBUTE_HANDLE_LIST = 0x00020002;
    private const uint WAIT_OBJECT_0 = 0;
    private const uint WAIT_TIMEOUT = 0x102;
    private const int ERROR_MORE_DATA = 234;

    [StructLayout(LayoutKind.Sequential)]
    internal struct JobCpuRate
    {
        public uint ControlFlags;
        public uint CpuRate; // 3500..10000 = 35%..100%
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimits
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimits
    {
        public BasicLimits Basic;
        public IoCounters Io;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoW
    {
        public uint cb;
        public nint lpReserved, lpDesktop, lpTitle;
        public uint dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public ushort wShowWindow, cbReserved2;
        public nint lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoExW
    {
        public StartupInfoW StartupInfo;
        public nint lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInfo
    {
        public nint hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateJobObjectW(nint securityAttributes, string? name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int SetInformationJobObject(nint hJob, int infoClass, void* info, uint infoLength);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int QueryInformationJobObject(nint hJob, int infoClass, void* info, uint infoLength, out uint returnLength);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int AssignProcessToJobObject(nint hJob, nint hProcess);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int IsProcessInJob(nint hProcess, nint hJob, out int result);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateEventW(nint secAttr, int manualReset, int initialState, nint name);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int SetEvent(nint hEvent);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int DuplicateHandle(nint hSrcProc, nint hSrc, nint hDstProc, out nint hDst, uint access, int inherit, uint options);
    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(nint handle, uint ms);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForMultipleObjects(uint count, nint* handles, int waitAll, uint ms);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int InitializeProcThreadAttributeList(nint list, uint count, uint flags, ref nuint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int UpdateProcThreadAttribute(nint list, uint flags, nint attr, void* value, nuint cbSize, nint prev, nint returnSize);
    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(nint list);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int CreateProcessW(string? appName, char* cmdLine, nint procAttr, nint threadAttr,
        int inheritHandles, uint creationFlags, nint env, string? cwd, ref StartupInfoExW startup, out ProcessInfo procInfo);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int GetProcessTimes(nint h, out long created, out long ended, out long kernel, out long user);
    [DllImport("kernel32.dll")]
    private static extern int CloseHandle(nint h);

    /// <summary>
    /// Entrypoint dispatched at Line 1 of App.Main when args[0] == "--job-keeper".
    /// Holds hJob until either hGracefulExit signals clean exit or hParentSync signals parent crash.
    /// On parent crash, clears JobCpuRate (0,0) with bounded exponential backoff (25..500 ms).
    /// </summary>
    internal static int RunJobKeeper(string[] args)
    {
        if (args.Length != 5) return 2;
        if (!TryParseHandle(args[1], out nint hParent) ||
            !TryParseHandle(args[2], out nint hJob) ||
            !TryParseHandle(args[3], out nint hGraceful) ||
            !TryParseHandle(args[4], out nint hReady))
            return 3;
        try
        {
            SetEvent(hReady);
            nint* waits = stackalloc nint[2];
            waits[0] = hParent;
            waits[1] = hGraceful;
            uint res = WaitForMultipleObjects(2, waits, 0, uint.MaxValue);
            if (res == WAIT_OBJECT_0 + 1) return 0; // Graceful exit

            // Parent died unexpectedly — immediately clear CPU rate cap with bounded backoff.
            int backoff = 25;
            while (true)
            {
                if (TryClearCpuRate(hJob)) break;
                if (TryGetAssignedPids(hJob, out var pids) && pids.Count == 0) break;
                Thread.Sleep(backoff);
                backoff = Math.Min(500, backoff * 2);
            }
            return 0;
        }
        finally
        {
            CloseHandle(hReady);
            CloseHandle(hGraceful);
            CloseHandle(hJob);
            CloseHandle(hParent);
        }
    }

    private static bool TryParseHandle(string hex, out nint handle)
    {
        handle = 0;
        if (!ulong.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong v) || v == 0)
            return false;
        handle = unchecked((nint)v);
        return true;
    }

    private static bool TryClearCpuRate(nint hJob)
    {
        JobCpuRate disable = default;
        if (SetInformationJobObject(hJob, JobObjectCpuRateControlInformation, &disable, 8) == 0) return false;
        JobCpuRate actual = default;
        if (QueryInformationJobObject(hJob, JobObjectCpuRateControlInformation, &actual, 8, out _) == 0) return false;
        return (actual.ControlFlags & JOB_OBJECT_CPU_RATE_CONTROL_ENABLE) == 0;
    }

    private static bool TryGetAssignedPids(nint hJob, out List<int> pids)
    {
        pids = new List<int>(8);
        int cap = 16;
        for (int attempt = 0; attempt < 6; attempt++)
        {
            uint bytes = (uint)(8 + cap * sizeof(nuint));
            byte* buf = (byte*)NativeMemory.Alloc(bytes);
            try
            {
                int ok = QueryInformationJobObject(hJob, JobObjectBasicProcessIdList, buf, bytes, out _);
                if (ok == 0)
                {
                    if (Marshal.GetLastPInvokeError() == ERROR_MORE_DATA)
                    {
                        uint assigned = *(uint*)buf;
                        cap = Math.Max(cap * 2, (int)Math.Min(4096, assigned + 4));
                        continue;
                    }
                    return false;
                }
                uint total = *(uint*)buf;
                uint listed = *(uint*)(buf + 4);
                if (listed < total)
                {
                    cap = Math.Max(cap * 2, (int)Math.Min(4096, total + 4));
                    continue;
                }
                for (uint i = 0; i < listed; i++)
                {
                    nuint p = *(nuint*)(buf + 8 + i * (uint)sizeof(nuint));
                    if (p > 0 && p <= int.MaxValue) pids.Add((int)p);
                }
                return true;
            }
            finally { NativeMemory.Free(buf); }
        }
        return false;
    }

    private readonly GovernorStore store;
    private readonly BrainAudit audit;
    private readonly List<GovernorEntry> entries = new(16);
    private readonly Dictionary<int, long> assignedBirth = new(16);
    private nint hJob, hKeeperProc, hGracefulExit, hKeeperReady;
    private int keeperPid;
    private long keeperBirth, readyDeadline;
    private bool keeperReady;
    private bool retired, rateProbed, capEnabled;
    private double integral, ratePct = 100.0;
    private ulong lastFgEpoch;
    private SeqLockBus? bus;

    internal bool Active => capEnabled && hJob != 0;
    internal int RatePct => (int)Math.Round(Math.Clamp(ratePct, 35.0, 100.0));
    internal bool Blocked => store.Blocked;
    internal bool Retired => retired;

    internal JobGovernor(string dataDir, BrainAudit audit)
    {
        this.audit = audit;
        store = new GovernorStore(dataDir);
        // Zero constructor mutations: read-only WAL load only.
        store.Load(entries);
    }

    internal void AttachBus(SeqLockBus? b) => bus = b;

    private bool HasWalEntry(int pid, long birth)
    {
        foreach (var e in entries)
            if (e.Pid == pid && e.Birth == birth) return true;
        return false;
    }

    private void PruneDeadEntries()
    {
        bool changed = false;
        for (int i = entries.Count - 1; i >= 0; i--)
        {
            var e = entries[i];
            if (JobSafety.Gone(e.Pid, e.Birth, e.Path))
            {
                assignedBirth.Remove(e.Pid);
                entries.RemoveAt(i);
                changed = true;
            }
        }
        if (changed) store.Save(entries);
    }

    internal enum Readiness { Pending, Ready, Failed }
    internal static Readiness ReadyState(bool alive, bool signaled, long now, long deadline) =>
        !alive ? Readiness.Failed : signaled ? Readiness.Ready :
        now >= deadline ? Readiness.Failed : Readiness.Pending;

    // Never stall the fast sampler waiting for the child. A pending or dead keeper
    // cannot authorize assignment or a cap. Poll only from the sampler thread.
    private bool PollKeeper()
    {
        if (retired || hKeeperProc == 0) return false;
        bool alive = WaitForSingleObject(hKeeperProc, 0) == WAIT_TIMEOUT;
        bool signaled = keeperReady || (hKeeperReady != 0 && WaitForSingleObject(hKeeperReady, 0) == WAIT_OBJECT_0);
        switch (ReadyState(alive, signaled, Environment.TickCount64, readyDeadline))
        {
            case Readiness.Ready: return keeperReady = true;
            case Readiness.Pending: return false;
            default:
                retired = true;
                bool clear = ClearAndDisable("限速守护进程未就绪或已退出");
                if (clear && hGracefulExit != 0) SetEvent(hGracefulExit);
                audit.Add("GOV_KEEPER_UNAVAILABLE", "停用作业限速", alive ? "就绪超时" : "守护进程退出",
                    false, [clear ? "已核验限速关闭" : "继续重试解除限速"]);
                return false;
        }
    }

    private bool EnsureJobAndKeeper()
    {
        if (retired || store.Blocked) return false;
        if (hJob != 0 && hKeeperProc != 0) return PollKeeper();
        if (!rateProbed)
        {
            rateProbed = true;
            nint job = CreateJobObjectW(0, null);
            if (job == 0) { retired = true; return false; }

            ExtendedLimits limits = default;
            // SILENT_BREAKAWAY_OK (0x1000) prevents child processes from inheriting cap;
            // NEVER set KILL_ON_JOB_CLOSE (0x2000)!
            limits.Basic.LimitFlags = JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK;
            if (SetInformationJobObject(job, JobObjectExtendedLimitInformation, &limits, (uint)sizeof(ExtendedLimits)) == 0)
            {
                CloseHandle(job);
                retired = true;
                return false;
            }
            JobCpuRate probeOn = new() { ControlFlags = JOB_OBJECT_CPU_RATE_CONTROL_ENABLE | JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP, CpuRate = 10000 };
            if (SetInformationJobObject(job, JobObjectCpuRateControlInformation, &probeOn, 8) == 0 || !TryClearCpuRate(job))
            {
                CloseHandle(job);
                retired = true;
                return false;
            }
            hJob = job;
        }
        if (hJob == 0) return false;
        return SpawnKeeper();
    }

    private bool SpawnKeeper()
    {
        string? exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) { retired = true; return false; }

        nint graceful = CreateEventW(0, 1, 0, 0);
        nint ready = CreateEventW(0, 1, 0, 0);
        if (graceful == 0 || ready == 0)
        {
            if (graceful != 0) CloseHandle(graceful);
            if (ready != 0) CloseHandle(ready);
            retired = true;
            return false;
        }

        nint dupParent = 0, dupJob = 0, dupGraceful = 0, dupReady = 0;
        nint attrList = 0;
        try
        {
            bool started;
            ProcessInfo pi;
            // Hold ProcessGate.Sync across the entire inheritable-handle lifetime (DuplicateHandle -> CreateProcessW -> CloseHandle)
            // so Studio.Open() (bInheritHandles=true) can never inherit temporary dup* handles.
            lock (ProcessGate.Sync)
            {
                nint self = GetCurrentProcess();
                if (DuplicateHandle(self, self, self, out dupParent, JobSafety.AccessSynchronize, 1, DUPLICATE_NONE) == 0
                    || DuplicateHandle(self, hJob, self, out dupJob, JOB_OBJECT_SET_ATTRIBUTES_AND_QUERY, 1, DUPLICATE_NONE) == 0
                    || DuplicateHandle(self, graceful, self, out dupGraceful, JobSafety.AccessSynchronize, 1, DUPLICATE_NONE) == 0
                    || DuplicateHandle(self, ready, self, out dupReady, EVENT_MODIFY_STATE, 1, DUPLICATE_NONE) == 0)
                {
                    retired = true;
                    return false;
                }

                string cmd = $"\"{exe}\" --job-keeper {((ulong)dupParent):X} {((ulong)dupJob):X} {((ulong)dupGraceful):X} {((ulong)dupReady):X}";
                char[] cmdBuf = (cmd + "\0").ToCharArray(); // Mutable buffer required by CreateProcessW
                nint[] handleList = { dupParent, dupJob, dupGraceful, dupReady };
                GCHandle pin = GCHandle.Alloc(handleList, GCHandleType.Pinned);
                try
                {
                    nuint attrSize = 0;
                    InitializeProcThreadAttributeList(0, 1, 0, ref attrSize);
                    if (attrSize == 0 || attrSize > 4096) { retired = true; return false; }
                    attrList = (nint)NativeMemory.Alloc(attrSize);
                    if (InitializeProcThreadAttributeList(attrList, 1, 0, ref attrSize) == 0) { retired = true; return false; }
                    if (UpdateProcThreadAttribute(attrList, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST,
                        (void*)pin.AddrOfPinnedObject(), (nuint)(handleList.Length * sizeof(nint)), 0, 0) == 0)
                    {
                        retired = true;
                        return false;
                    }
                    StartupInfoExW si = default;
                    si.StartupInfo.cb = (uint)sizeof(StartupInfoExW);
                    si.lpAttributeList = attrList;
                    fixed (char* cmdPtr = cmdBuf)
                    {
                        started = CreateProcessW(exe, cmdPtr, 0, 0, 1,
                            EXTENDED_STARTUPINFO_PRESENT | CREATE_NO_WINDOW, 0, null, ref si, out pi) != 0;
                    }
                }
                finally
                {
                    if (attrList != 0)
                    {
                        DeleteProcThreadAttributeList(attrList);
                        NativeMemory.Free((void*)attrList);
                        attrList = 0;
                    }
                    pin.Free();
                    if (dupParent != 0) { CloseHandle(dupParent); dupParent = 0; }
                    if (dupJob != 0) { CloseHandle(dupJob); dupJob = 0; }
                    if (dupGraceful != 0) { CloseHandle(dupGraceful); dupGraceful = 0; }
                    if (dupReady != 0) { CloseHandle(dupReady); dupReady = 0; }
                }
            }

            if (!started) { retired = true; return false; }
            if (pi.hThread != 0) CloseHandle(pi.hThread);
            hKeeperProc = pi.hProcess;
            hGracefulExit = graceful; graceful = 0;
            hKeeperReady = ready; ready = 0;
            keeperPid = pi.dwProcessId;
            if (GetProcessTimes(pi.hProcess, out long created, out _, out _, out _) != 0 && created > 0)
            {
                keeperBirth = created;
                bus?.SetKeeperChild(keeperPid, keeperBirth);
            }

            readyDeadline = Environment.TickCount64 + 1500;
            keeperReady = false;
            return PollKeeper();
        }
        finally
        {
            if (dupParent != 0) CloseHandle(dupParent);
            if (dupJob != 0) CloseHandle(dupJob);
            if (dupGraceful != 0) CloseHandle(dupGraceful);
            if (dupReady != 0) CloseHandle(dupReady);
            if (graceful != 0) CloseHandle(graceful);
            if (ready != 0) CloseHandle(ready);
        }
    }

    internal bool TryAssign(JobLease lease, int foreground, ulong epoch)
    {
        if (retired || store.Blocked) return false;
        if ((lease.Kind & LeaseKind.Packing) == 0 || (lease.OwnedMask & JobChange.CpuSets) == 0 ||
            lease.PendingAcquisition || lease.Releasing || !lease.Valid()) return false;
        if (HasWalEntry(lease.Pid, lease.Birth)) return false;
        if (!JobSafety.AllowedImage(lease.Path) || !JobSafety.NonRenderer(lease.Pid, lease.Birth, lease.Path) ||
            JobNative.Inspect(lease) != JobResult.Ok) return false;
        if (!EnsureJobAndKeeper()) return false;

        // Verify standalone (IsProcessInJob == 0) on read-only 0x1000 preflight first.
        var probeRes = JobSafety.OpenVerified(lease.Pid, lease.Birth, lease.Path, JobSafety.AccessReadOnly, out nint hProbe);
        if (probeRes != JobResult.Ok) return false;
        try
        {
            if (IsProcessInJob(hProbe, 0, out int inJob) == 0 || inJob != 0)
                return false;
        }
        finally { JobSafety.CloseHandle(hProbe); }

        // Pre-assignment DPAPI governor.wal commit BEFORE AssignProcessToJobObject.
        // Mark MayBeCapped immediately if the job already holds an active HARD_CAP.
        var entry = new GovernorEntry
        {
            Pid = lease.Pid,
            Birth = lease.Birth,
            Path = lease.Path,
            State = GovernorEntryState.AssignmentPending,
            MayBeCapped = capEnabled
        };
        entries.Add(entry);
        if (!store.Save(entries))
        {
            entries.Remove(entry);
            return false;
        }

        var openRes = JobSafety.OpenVerified(lease.Pid, lease.Birth, lease.Path, JobSafety.AccessAssignJob, out nint hAssign);
        if (openRes != JobResult.Ok)
        {
            entries.Remove(entry);
            store.Save(entries);
            return false;
        }
        try
        {
            if (foreground <= 0 || lease.Pid == foreground || SceneClassifier.Foreground() != foreground ||
                (bus != null && bus.CurrentForegroundEpoch != epoch) || AssignProcessToJobObject(hJob, hAssign) == 0)
            {
                entries.Remove(entry);
                store.Save(entries);
                return false;
            }
            entry.State = GovernorEntryState.Assigned;
            assignedBirth[lease.Pid] = lease.Birth;
            store.Save(entries);
            return true;
        }
        finally { JobSafety.CloseHandle(hAssign); }
    }

    /// <summary>PI rate controller step B_k = clamp(100 - Kp*e - I, 35, 100) with signed back-calculation anti-windup.</summary>
    internal static double ComputePiStep(double phiStutter, ref double integral)
    {
        const double Kp = 180.0, Ki = 35.0, Kt = 0.4, dt = 1.0;
        if (!double.IsFinite(phiStutter) || !double.IsFinite(integral)) { integral = 0; return 100; }
        double err = Math.Clamp(phiStutter, 0, 1) - 0.02;
        double rawI = Math.Max(0.0, integral + Ki * err * dt);
        double rawB = 100.0 - Kp * err - rawI;
        double clampedB = Math.Clamp(rawB, 35.0, 100.0);
        integral = Math.Clamp(rawI + Kt * (rawB - clampedB), 0.0, 65.0);
        return clampedB;
    }

    internal void Step(bool enabled, double phiStutter, bool isLoadingScreen, ulong fgEpoch, bool hasActivePacking, List<JobLease> activeLeases)
    {
        bool fgChanged = lastFgEpoch != 0 && fgEpoch != 0 && fgEpoch != lastFgEpoch;
        lastFgEpoch = fgEpoch;
        bool freezeIntegral = isLoadingScreen || fgChanged;
        PruneDeadEntries();
        if (hJob == 0) { ratePct = 100.0; capEnabled = false; return; }
        if (retired)
        {
            // Keep retrying ClearAndDisable while kernel capEnabled is still unconfirmed.
            if (capEnabled) ClearAndDisable("重试解除已停用 Job 限速");
            return;
        }
        if (!PollKeeper()) return;

        bool wantCap = enabled && !freezeIntegral && hasActivePacking && assignedBirth.Count > 0 && phiStutter > 0.02;
        if (!wantCap)
        {
            if (capEnabled && !ClearAndDisable("前台抖动已恢复或关闭限速")) return;
            integral = Math.Max(0.0, integral * 0.5);
            ratePct = 100.0;
            return;
        }

        // Complete growing-buffer membership guard before every cap write.
        if (!TryGetAssignedPids(hJob, out var memberPids))
        {
            ClearAndDisable("无法核验 Job 成员，解除限速");
            retired = true;
            return;
        }
        foreach (int pid in memberPids)
        {
            bool ok = false;
            foreach (var l in activeLeases)
            {
                if (!l.Releasing && !l.PendingAcquisition && l.Pid == pid && (l.Kind & LeaseKind.Packing) != 0
                    && (l.OwnedMask & JobChange.CpuSets) != 0
                    && assignedBirth.TryGetValue(pid, out long b) && b == l.Birth)
                {
                    ok = true;
                    break;
                }
            }
            if (!ok)
            {
                ClearAndDisable("检测到非受控成员进入 Job，永久停用限速");
                retired = true;
                return;
            }
        }

        if (!freezeIntegral)
            ratePct = ComputePiStep(phiStutter, ref integral);

        // Persist MayBeCapped = true on ALL assigned entries BEFORE writing HARD_CAP.
        bool marked = false;
        foreach (var e in entries)
        {
            if (e.State == GovernorEntryState.Assigned && !e.MayBeCapped)
            {
                e.MayBeCapped = true;
                marked = true;
            }
        }
        if (marked && !store.Save(entries))
        {
            ClearAndDisable("无法提交 governor.wal，取消限速");
            return;
        }

        uint units = (uint)Math.Clamp(Math.Round(ratePct * 100.0), 3500, 10000);
        JobCpuRate cfg = new()
        {
            ControlFlags = JOB_OBJECT_CPU_RATE_CONTROL_ENABLE | JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP,
            CpuRate = units
        };
        if (SetInformationJobObject(hJob, JobObjectCpuRateControlInformation, &cfg, 8) != 0)
        {
            if (!capEnabled)
                audit.Add("JOB_GOV", "Job 速率限制启用", $"B={RatePct}%", false,
                    ["SILENT_BREAKAWAY_OK 已启用（无 KILL_ON_JOB_CLOSE）", "4-Handle 守护进程就绪"]);
            capEnabled = true;
        }
        else
        {
            ClearAndDisable("写入 Job 限速失败");
        }
    }

    internal bool ClearAndDisable(string reason)
    {
        // Never wipe historical crash MayBeCapped=true records when this process holds no live hJob.
        if (hJob == 0) return true;
        if (!TryClearCpuRate(hJob)) return false;
        capEnabled = false;
        ratePct = 100.0;
        integral = 0.0;
        bool changed = false;
        foreach (var e in entries)
        {
            if (e.MayBeCapped && assignedBirth.TryGetValue(e.Pid, out long b) && b == e.Birth)
            {
                e.MayBeCapped = false;
                changed = true;
            }
        }
        if (changed) store.Save(entries);
        if (reason.Length > 0)
            audit.Add("JOB_GOV_OFF", "解除 Job 速率限制", reason, false, ["已核验 ControlFlags ENABLE=0"]);
        return true;
    }

    private void StopKeeper(bool signalGraceful)
    {
        if (signalGraceful && hGracefulExit != 0)
        {
            SetEvent(hGracefulExit);
            if (hKeeperProc != 0) WaitForSingleObject(hKeeperProc, 1000);
        }
        bus?.SetKeeperChild(0, 0);
        if (hKeeperReady != 0) { CloseHandle(hKeeperReady); hKeeperReady = 0; }
        if (hGracefulExit != 0) { CloseHandle(hGracefulExit); hGracefulExit = 0; }
        if (hKeeperProc != 0) { CloseHandle(hKeeperProc); hKeeperProc = 0; }
        keeperPid = 0;
        keeperBirth = 0;
        keeperReady = false;
    }

    public void Dispose()
    {
        bool cleared = ClearAndDisable("");
        // Only signal hGracefulExit when ENABLE==0 is verified! If clear failed, let parent exit trigger keeper backoff clear.
        StopKeeper(signalGraceful: cleared);
        if (hJob != 0) { CloseHandle(hJob); hJob = 0; }
    }
}
