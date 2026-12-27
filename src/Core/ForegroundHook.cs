#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Pulse;

/// <summary>
/// Out-of-context WinEvent foreground/move-size tracker implementing the two-stage &lt;0.5 ms protocol:
/// Stage A immediately bumps ForegroundEpoch, publishes ForegroundPlane(IdentityResolved=0), and
/// notifies the UI or sampler without blocking the hook. Stage B enriches ProcessBirth and monitor bounds
/// asynchronously using read-only PROCESS_QUERY_LIMITED_INFORMATION (0x1000).
/// Contains zero references to App/Shell/Studio/Brain/Graphics.
/// </summary>
internal sealed class ForegroundHook : IDisposable
{
    const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    const uint EVENT_SYSTEM_MOVESIZEEND = 0x000B;
    const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
    const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    const uint STILL_ACTIVE = 259;

    delegate void WinEventProc(nint hHook, uint evt, nint hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);
    delegate bool MonitorEnumProc(nint hMonitor, nint hdc, ref Rect rect, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    struct Rect { public int L, T, R, B; public readonly int W => R - L; public readonly int H => B - T; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    unsafe struct MonitorInfo { public uint CbSize; public Rect Monitor, Work; public uint Flags; }

    [DllImport("user32.dll")] static extern nint SetWinEventHook(uint eventMin, uint eventMax, nint hmod, WinEventProc proc, uint idProcess, uint idThread, uint flags);
    [DllImport("user32.dll")] static extern bool UnhookWinEvent(nint hHook);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern nint GetShellWindow();
    [DllImport("user32.dll")] static extern nint GetDesktopWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("user32.dll")] static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] static extern bool IsZoomed(nint hwnd);
    [DllImport("user32.dll")] static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfoW(nint mon, ref MonitorInfo info);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(nint hdc, nint clip, MonitorEnumProc cb, nint data);
    [DllImport("kernel32.dll", SetLastError = true)] static extern nint OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool GetExitCodeProcess(nint hProcess, out uint exitCode);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(nint hProcess, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint handle);

    readonly SeqLockBus bus;
    readonly Action<ForegroundPlane>? onImmediateChange;
    readonly WinEventProc proc;
    readonly MonitorEnumProc enumMonitorsProc;
    readonly AutoResetEvent enrichWake = new(false);
    readonly object enrichLock = new();
    readonly object publishLock = new();
    readonly List<nint> monitorHandles = new(8);

    nint hookFg, hookMove;
    Thread? enrichThread;
    volatile bool disposed;
    int ownWindowActive;
    long currentHwnd;
    long nextIdentityCheck;
    int repairs;
    internal int Repairs => Volatile.Read(ref repairs);
    long lastMonitorEnumTick;
    bool pendingDirty;
    nint pendingHwnd;
    int pendingPid;
    long pendingEventQpc;
    ulong pendingEpoch;
    byte pendingOwn;

    public ForegroundHook(SeqLockBus bus, Action<ForegroundPlane>? onImmediateChange = null)
    {
        this.bus = bus;
        this.onImmediateChange = onImmediateChange;
        proc = OnWinEvent;
        enumMonitorsProc = OnEnumMonitor;
    }

    public void Start(bool events = true)
    {
        if (disposed || enrichThread != null) return;
        enrichThread = new Thread(EnrichLoop) { IsBackground = true, Name = "Pulse Foreground Enrich" };
        enrichThread.Start();

        if (!events) { Reconcile(true); return; }
        uint flags = WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS;
        hookFg = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, 0, proc, 0, 0, flags);
        hookMove = SetWinEventHook(EVENT_SYSTEM_MOVESIZEEND, EVENT_SYSTEM_MOVESIZEEND, 0, proc, 0, 0, flags);

        Reconcile();
    }

    public void NotifyOwnWindowActive(bool active)
    {
        if (Interlocked.Exchange(ref ownWindowActive, active ? 1 : 0) != (active ? 1 : 0))
            Reconcile();
    }

    // WinEvents can be delayed, skipped or refer to a window already destroyed.
    // Treat them as wake-ups. Only a stable desktop observation may advance the epoch.
    internal static bool Changed(in ForegroundPlane p, nint hwnd, int pid, bool own, long birth = 0)
        => p.ForegroundEpoch == 0 || p.Hwnd != hwnd || p.Pid != pid || (p.IsOwnWindow != 0) != own
        || (birth > 0 && p.ProcessBirth > 0 && p.ProcessBirth != birth);

    internal static bool VisibilityChanged(in ForegroundPlane from, in ForegroundPlane to) =>
        from.ForegroundEpoch != to.ForegroundEpoch || from.IsFullscreen != to.IsFullscreen ||
        (from.IdentityResolved != 0 && to.IdentityResolved != 0 && from.MonitorIndex != to.MonitorIndex);

    internal bool Reconcile(bool poll = false, long observedBirth = 0, ulong observedEpoch = 0)
    {
        ForegroundPlane changed;
        lock (publishLock)
        {
            if (disposed) return false;
            nint hwnd = GetForegroundWindow();
            int pid = 0;
            if (hwnd != 0 && GetWindowThreadProcessId(hwnd, out pid) == 0) return false;
            if (GetForegroundWindow() != hwnd) return false;
            bool own = pid == Environment.ProcessId || Volatile.Read(ref ownWindowActive) != 0;
            if (!bus.Plane3Foreground.TryRead(out var prior) && bus.Plane3Foreground.Sequence != 0)
                return false; // sequence zero is the cold-start seed, not contention
            if (prior.ForegroundEpoch != observedEpoch) observedBirth = 0;
            long now = Environment.TickCount64;
            if (!Changed(in prior, hwnd, pid, own, observedBirth))
            {
                if (now >= nextIdentityCheck && pid > 0)
                {
                    nextIdentityCheck = now + 1000;
                    QueueIdentity(in prior);
                }
                return true;
            }
            if (poll && prior.ForegroundEpoch > 0) Interlocked.Increment(ref repairs);
            nextIdentityCheck = now + 1000;
            Volatile.Write(ref currentHwnd, (long)hwnd);
            changed = new ForegroundPlane
            {
                ForegroundEpoch = bus.NextForegroundEpoch(), Hwnd = hwnd, Pid = pid,
                EventQpc = Stopwatch.GetTimestamp(), IsOwnWindow = own ? (byte)1 : (byte)0
            };
            bus.Plane3Foreground.Publish(in changed);
            QueueIdentity(in changed);
        }
        // Never enter the UI while holding the writer lock.
        onImmediateChange?.Invoke(changed);
        return true;
    }

    void QueueIdentity(in ForegroundPlane plane)
    {
        lock (enrichLock)
        {
            pendingEpoch = plane.ForegroundEpoch;
            pendingHwnd = plane.Hwnd;
            pendingPid = plane.Pid;
            pendingEventQpc = plane.EventQpc;
            pendingOwn = plane.IsOwnWindow;
            pendingDirty = true;
        }
        enrichWake.Set();
    }

    void RefreshBounds(nint hwnd)
    {
        lock (publishLock)
        {
            if (!disposed && hwnd == GetForegroundWindow() && bus.Plane3Foreground.TryRead(out var p)
                && p.Hwnd == hwnd && p.ForegroundEpoch != 0) QueueIdentity(in p);
        }
    }

    void OnWinEvent(nint hHook, uint evt, nint hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (disposed) return;
        try
        {
            if (evt == EVENT_SYSTEM_MOVESIZEEND)
            {
                if (hwnd == 0 || (long)hwnd != Volatile.Read(ref currentHwnd)) return;
                RefreshBounds(hwnd);
                return;
            }
            if (evt == EVENT_SYSTEM_FOREGROUND)
            {
                Reconcile();
            }
        }
        catch { }
    }

    void EnrichLoop()
    {
        while (!disposed)
        {
            enrichWake.WaitOne(2000);
            if (disposed) break;

            ulong epoch;
            nint hwnd;
            int pid;
            long eventQpc;
            byte isOwn;
            lock (enrichLock)
            {
                if (!pendingDirty) continue;
                pendingDirty = false;
                epoch = pendingEpoch;
                hwnd = pendingHwnd;
                pid = pendingPid;
                eventQpc = pendingEventQpc;
                isOwn = pendingOwn;
            }
            if (epoch == 0 || bus.CurrentForegroundEpoch != epoch) continue;

            long birth = 0;
            bool alive = false;
            if (pid > 0)
            {
                nint h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (h != 0)
                {
                    try
                    {
                        if (GetExitCodeProcess(h, out uint code) && code == STILL_ACTIVE &&
                            GetProcessTimes(h, out long c, out _, out _, out _))
                        {
                            birth = c;
                            alive = true;
                        }
                    }
                    finally { CloseHandle(h); }
                }
            }

            byte fullscreen = 0, maximized = 0;
            int monIndex = 0;
            if (hwnd != 0 && hwnd != GetShellWindow() && hwnd != GetDesktopWindow())
            {
                nint mon = MonitorFromWindow(hwnd, 2);
                monIndex = ResolveMonitorIndex(mon);
                var info = new MonitorInfo { CbSize = (uint)Marshal.SizeOf<MonitorInfo>() };
                if (mon != 0 && GetMonitorInfoW(mon, ref info) && GetWindowRect(hwnd, out var wr))
                {
                    if (info.Monitor.W > 0 && wr.L <= info.Monitor.L && wr.R >= info.Monitor.R && wr.T <= info.Monitor.T && wr.B >= info.Monitor.B)
                        fullscreen = 1;
                }
                maximized = IsZoomed(hwnd) ? (byte)1 : (byte)0;
            }

            if (disposed) continue;
            // Only publish resolved identity when process birth succeeded (or hwnd==0).
            byte resolved = (hwnd == 0 || alive) ? (byte)1 : (byte)0;
            var plane = new ForegroundPlane
            {
                ForegroundEpoch = epoch,
                Hwnd = hwnd,
                Pid = pid,
                MonitorIndex = monIndex,
                ProcessBirth = birth,
                EventQpc = eventQpc,
                IsFullscreen = fullscreen,
                IsMaximized = maximized,
                IsOwnWindow = isOwn,
                IdentityResolved = resolved,
                IsGameCandidate = fullscreen
            };
            bool published = false, geometryChanged = false;
            lock (publishLock)
            {
                if (disposed || bus.CurrentForegroundEpoch != epoch) continue;
                if (hwnd == GetForegroundWindow() &&
                    (hwnd == 0 || (GetWindowThreadProcessId(hwnd, out int livePid) != 0 && livePid == pid)) &&
                    bus.Plane3Foreground.TryRead(out var old) && !Changed(in old, hwnd, pid, isOwn != 0, birth))
                {
                    geometryChanged = VisibilityChanged(in old, in plane);
                    bus.Plane3Foreground.Publish(in plane);
                    published = true;
                }
            }
            if (published)
            {
                if (geometryChanged) onImmediateChange?.Invoke(plane);
            }
            else Reconcile(true, birth, epoch);
        }
    }

    int ResolveMonitorIndex(nint mon)
    {
        if (mon == 0) return 0;
        long now = Environment.TickCount64;
        if (monitorHandles.Count == 0 || now - lastMonitorEnumTick > 10000)
        {
            monitorHandles.Clear();
            EnumDisplayMonitors(0, 0, enumMonitorsProc, 0);
            lastMonitorEnumTick = now;
        }
        int idx = monitorHandles.IndexOf(mon);
        return idx >= 0 ? idx : 0;
    }

    bool OnEnumMonitor(nint hMonitor, nint hdc, ref Rect rect, nint lParam)
    {
        monitorHandles.Add(hMonitor);
        return true;
    }

    public void Dispose()
    {
        if (disposed) return;
        lock (publishLock) disposed = true;
        if (hookFg != 0) { UnhookWinEvent(hookFg); hookFg = 0; }
        if (hookMove != 0) { UnhookWinEvent(hookMove); hookMove = 0; }
        enrichWake.Set();
        if (enrichThread != null && enrichThread.IsAlive) enrichThread.Join(500);
        enrichWake.Dispose();
        GC.KeepAlive(proc);
        GC.KeepAlive(enumMonitorsProc);
    }
}
