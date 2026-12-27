#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Pulse;

/// <summary>
/// 2-state variable-dt Joseph-form Kalman filter over [Commit%, dCommit/dt (%/s)]
/// paired with standardized-innovation CUSUM (h = 5.0) to de-duplicate alert episodes.
/// </summary>
internal sealed class CommitKalman
{
    private double commit, velocity;
    private double p00 = 1.0, p01 = 0.0, p11 = 0.5;
    private double lastLimit = double.NaN;
    private long lastMs = -1;
    private bool initialized;
    private int rising;
    private double previous;

    internal double CommitEstimate => initialized ? commit : double.NaN;
    internal double VelocityPctPerSec => initialized ? velocity : double.NaN;
    internal double Cusum { get; private set; }
    internal bool AlertActive { get; private set; }
    internal bool AlertJustOpened { get; private set; }
    internal double ForecastTo95Sec
    {
        get
        {
            if (!initialized) return double.NaN;
            if (commit >= 95.0) return 0.0;
            if (rising < 4 || velocity <= 0.001) return double.NaN;
            return Math.Min(86400.0, (95.0 - commit) / velocity);
        }
    }

    internal void Reset(double commitPct, double limitGiB, long nowMs)
    {
        previous = commit = commitPct;
        rising = 0;
        AlertJustOpened = false;
        velocity = 0.0;
        p00 = 1.0;
        p01 = 0.0;
        p11 = 0.5;
        lastLimit = limitGiB;
        lastMs = nowMs;
        Cusum = 0.0;
        AlertActive = false;
        initialized = double.IsFinite(commitPct);
    }

    internal void Update(double commitPct, double limitGiB, long nowMs)
    {
        AlertJustOpened = false;
        if (!double.IsFinite(commitPct)) { Reset(double.NaN, limitGiB, nowMs); return; }
        rising = commitPct > previous + 0.005 ? Math.Min(1000, rising + 1) : 0;
        previous = commitPct;

        // Reset velocity covariance on CommitLimit jumps (pagefile growth) or suspend gaps.
        bool limitJumped = double.IsFinite(lastLimit) && double.IsFinite(limitGiB)
            && Math.Abs(limitGiB - lastLimit) / Math.Max(1.0, lastLimit) > 0.02;
        if (!initialized || limitJumped || nowMs <= lastMs || nowMs - lastMs > 10000)
        {
            Reset(commitPct, limitGiB, nowMs);
            return;
        }

        double dt = Math.Clamp((nowMs - lastMs) / 1000.0, 0.05, 10.0);
        lastMs = nowMs;
        if (double.IsFinite(limitGiB)) lastLimit = limitGiB;

        const double q = 0.02; // process acceleration spectral density
        const double r = 0.25; // measurement variance (%^2)

        // Predict: x^- = F x, P^- = F P F^T + Q
        double cPred = commit + dt * velocity;
        double vPred = velocity;
        double fp00 = p00 + dt * p01;
        double fp01 = p01 + dt * p11;
        double fp10 = p01;
        double fp11 = p11;
        double p00m = fp00 + dt * fp01 + q * (dt * dt * dt / 3.0);
        double p01m = fp01 + q * (dt * dt / 2.0);
        double p11m = fp11 + q * dt;
        double p10m = p01m;

        // Innovation
        double nu = commitPct - cPred;
        double s = Math.Max(1e-6, p00m + r);
        double k0 = p00m / s;
        double k1 = p10m / s;

        commit = Math.Clamp(cPred + k0 * nu, 0.0, 100.0);
        velocity = vPred + k1 * nu;

        // Joseph-form covariance update: P = (I - K H) P^- (I - K H)^T + K R K^T
        double a00 = 1.0 - k0;
        double a10 = -k1;
        // M = (I - K H) * P^-
        double m00 = a00 * p00m;
        double m01 = a00 * p01m;
        double m10 = a10 * p00m + p10m;
        double m11 = a10 * p01m + p11m;
        // P = M * (I - K H)^T + K * R * K^T
        p00 = Math.Max(1e-6, m00 * a00 + k0 * r * k0);
        double newP01 = m00 * a10 + m01 + k0 * r * k1;
        p11 = Math.Max(1e-6, m10 * a10 + m11 + k1 * r * k1);
        p01 = newP01;

        // Standardized-innovation CUSUM (k = 0.5, h = 5.0)
        double z = nu / Math.Sqrt(s);
        Cusum = Math.Max(0.0, Cusum + z - 0.5);
        if (!AlertActive && Cusum >= 5.0)
        {
            AlertActive = true;
            AlertJustOpened = true;
        }
        else if (AlertActive && Cusum < 1.0)
        {
            AlertActive = false;
        }
    }
}

/// <summary>
/// Reversible cold-page hint. No trim, heap purge or forced eviction. Admission requires
/// persistent physical pressure, stable attribution, quiet storage and no interactive playback.
/// Only one target is held at a time. A safety signal overrides the minimum hold immediately.
/// </summary>
internal sealed class MemoryShield
{
    private const long MinWorkingSetBytes = 384L * 1024 * 1024;
    private const long ColdRequiredMs = 180_000;
    internal const long MinimumHoldMs = 60_000;
    private const long MaximumHoldMs = 180_000;
    internal readonly CommitKalman Kalman = new();
    private long nextAcquire;

    private ulong lastConsumedDiskGen;
    private long lastDiskQpc;
    private int quietDiskStreak;
    internal int TrimmedCount => 0; // v3 telemetry compatibility.
    internal int QuietDiskStreak => quietDiskStreak;

    private long pressureSince = -1, reliefSince = -1, lastPressure = -1;
    private bool pressureHeld, trendLogged;
    internal static bool Concern(double commit, double forecast) =>
        commit >= 95 || (commit >= 80 && forecast is > 0 and < 180);
    internal static string Describe(double commit, double forecast) => commit >= 95
        ? $"提交量已达 {commit:0.0}%"
        : $"提交量 {commit:0.0}%，按当前趋势约 {forecast:0} 秒后可能达到 95%";

    // Only real physical pressure permits changing page priority. Predictions are advisory.
    internal bool Pressure(double free, double commit, long now)
    {
        if (!double.IsFinite(free) || free < 0 || now < lastPressure || now - lastPressure > 5000)
        {
            pressureSince = reliefSince = -1;
            pressureHeld = false;
        }
        lastPressure = now;
        if (!double.IsFinite(free) || free < 0) return false;
        if (free < 4 || (free < 6 && commit >= 90))
        {
            reliefSince = -1;
            if (pressureSince < 0) pressureSince = now;
            if (now - pressureSince >= 5000) pressureHeld = true;
        }
        else
        {
            pressureSince = -1;
            if (free >= 6 || (free >= 5 && commit < 85))
            {
                if (reliefSince < 0) reliefSince = now;
                if (now - reliefSince >= 15000) pressureHeld = false;
            }
            else reliefSince = -1;
        }
        return pressureHeld;
    }

    internal static bool Cold(bool valid, double cores, long coldSince, long now, long workingSet) =>
        valid && cores is >= 0 and < .02 && coldSince >= 0 && now - coldSince >= ColdRequiredMs
        && workingSet >= MinWorkingSetBytes;

    internal bool ObserveDiskSample(
        ulong gen, long sampleQpc, long nowQpc, long qpcFreq,
        double avgDiskQueue, double disk1Ops, double disk1Ms, double disk2Ops, double disk2Ms)
    {
        if (sampleQpc <= 0 || qpcFreq <= 0)
        {
            quietDiskStreak = 0;
            return false;
        }
        if (gen == 0 || sampleQpc > nowQpc || (nowQpc - sampleQpc) * 1000d / qpcFreq > 2500
            || gen < lastConsumedDiskGen)
        {
            quietDiskStreak = 0;
            return false;
        }
        if (gen == lastConsumedDiskGen) return quietDiskStreak >= 3;

        double ageMs = (nowQpc - sampleQpc) * 1000.0 / qpcFreq;
        double gapMs = lastDiskQpc > 0 ? (sampleQpc - lastDiskQpc) * 1000.0 / qpcFreq : 1000.0;
        lastConsumedDiskGen = gen;
        lastDiskQpc = sampleQpc;

        bool fresh = ageMs is >= 0 and <= 2500.0 && gapMs is >= 0 and <= 3500.0;
        bool queueOk = double.IsFinite(avgDiskQueue) && avgDiskQueue < 0.3;
        bool hasAnyDisk = double.IsFinite(disk1Ops) || double.IsFinite(disk2Ops);
        bool d1Ok = !double.IsFinite(disk1Ops) || disk1Ops == 0 || (double.IsFinite(disk1Ms) && disk1Ms < 8.0);
        bool d2Ok = !double.IsFinite(disk2Ops) || disk2Ops == 0 || (double.IsFinite(disk2Ms) && disk2Ms < 8.0);

        if (fresh && queueOk && hasAnyDisk && d1Ok && d2Ok)
            quietDiskStreak = Math.Min(3, quietDiskStreak + 1);
        else
            quietDiskStreak = 0;
        return quietDiskStreak >= 3;
    }

    internal static bool SafeContext(Sample s, long now) => s.ActivityFresh(now) && !s.Locked && !s.InvalidContext &&
        !s.GamePresent && !s.GameForeground && !s.MediaPlayback && !s.MediaForeground && s.Scene != "Media" &&
        !s.IsLoadingScreen && !s.AudioGlitch && !s.HardwareNoise && !s.Remote && s.PhiStutter == 0 &&
        s.AudioPids.Length == 0 && s.DecodePids.Length == 0 && s.EncodePids.Length == 0 &&
        !(s.NvEnc >= 1 || s.NvDec >= 1 || s.AudioPeak >= .20);
    internal static bool Hold(bool safe, bool pressure, long age) =>
        safe && age is >= 0 and < MaximumHoldMs && (age < MinimumHoldMs || pressure);

    internal bool Tick(
        Sample s,
        ProcessBook book,
        long now,
        BrainConfig config,
        bool paused,
        bool dryRun,
        AuthorityState authority,
        bool useBusDisk,
        ulong diskGen,
        long diskQpc,
        double avgDiskQueue,
        List<JobLease> leases,
        LeaseStore journal,
        HashSet<(int Pid, long Birth)> healed,
        HashSet<(int Pid, long Birth)> sessionExempt,
        BrainAudit audit)
    {
        bool needDrain = false;
        Kalman.Update(s.Commit, s.Limit, now);
        if (!Kalman.AlertActive || s.Commit < 75) trendLogged = false;
        s.CommitVelocity = Kalman.VelocityPctPerSec;
        if (Kalman.AlertActive && !trendLogged && s.Commit >= 80 && Kalman.ForecastTo95Sec is > 0 and < 180)
        {
            trendLogged = true;
            double fc = Kalman.ForecastTo95Sec;
            string fcText = double.IsFinite(fc) ? $"预计达 95%: {fc:0}s" : "暂无上升趋势";
            audit.Add("MEM_CUSUM", "提交量持续增长", $"Commit {s.Commit:0.0}% · 斜率 {Kalman.VelocityPctPerSec:+0.00;-0.00;0}%/s",
                dryRun, [$"CUSUM={Kalman.Cusum:0.00}", fcText]);
        }

        if (!book.Ready || s.Locked) return false;
        bool pressure = Pressure(s.Available, s.Commit, now);
        bool allowed = config.MemoryShield && !paused && !dryRun && authority == AuthorityState.Active &&
            !journal.Blocked && book.ForegroundKnown && SafeContext(s, now);
        if (!dryRun && authority == AuthorityState.Active)
        {
            foreach (var l in leases)
            {
                if (l.Releasing || (l.Kind & LeaseKind.MemoryShield) == 0) continue;
                bool current = book.All.TryGetValue(l.Pid, out var row) && row.Birth == l.Birth;
                bool front = l.Pid == s.ForegroundPid;
                bool rebound = current && row!.HardFaultsPerSec >= 3;
                long age = now - l.Start;
                bool safe = allowed && current && !front && !rebound && row!.HasValidCpuDelta &&
                    row.Cores is >= 0 and < .02 && row.HardFaultsPerSec == 0 && double.IsFinite(s.Available) &&
                    JobSafety.CheckMutation(row, book, s.ForegroundPid, config.Whitelist, MutationPurpose.MemoryShield,
                        book.Bus, sessionExempt) == MutationDisposition.Allowed;
                if (Hold(safe, pressure, age)) continue;
                l.Releasing = true;
                needDrain = true;
                nextAcquire = now + 15000;
                bool verified = allowed && current && !front && !s.HardwareNoise && !row!.MediaProtected &&
                    !row.RecentForeground && !row.Visible && row.HasValidCpuDelta && row.Cores < .02 &&
                    (rebound || safe && age >= MinimumHoldMs);
                book.Learning?.MemoryObservation(AdaptivePolicy.KeyForPath(l.Path), rebound, verified, now);
                audit.Add(front ? "MEM_SHIELD_FG" : "MEM_SHIELD_RELEASE", "请求恢复内存优先级", l.Name, false,
                    [front ? "目标已回到前台" : rebound ? "目标硬缺页增加，提前退出" :
                    !safe ? "目标活跃、进入影音场景或证据中断" : "达到最长持有期或压力已缓解"], l.Name, 1);
            }
        }

        long nowQpc = Stopwatch.GetTimestamp();
        if (!useBusDisk)
        {
            double q = double.IsFinite(s.Disk1Queue) && double.IsFinite(s.Disk2Queue)
                ? (s.Disk1Queue + s.Disk2Queue) * 0.5
                : double.IsFinite(s.Disk1Queue) ? s.Disk1Queue : s.Disk2Queue;
            ObserveDiskSample((ulong)Math.Max(1, now / 1000), nowQpc, nowQpc, Stopwatch.Frequency,
                q, s.Disk1Ops, s.Disk1Ms, s.Disk2Ops, s.Disk2Ms);
        }
        else if (diskGen == 0 || diskQpc <= 0)
        {
            quietDiskStreak = 0;
        }
        else
        {
            ObserveDiskSample(diskGen, diskQpc, nowQpc, Stopwatch.Frequency,
                avgDiskQueue, s.Disk1Ops, s.Disk1Ms, s.Disk2Ops, s.Disk2Ms);
        }

        if (!allowed || !pressure || needDrain || now < nextAcquire || now - s.ProcessScanStamp is < 0 or > 1500 ||
            quietDiskStreak < 3 || leases.Count > 0 || !(s.Available is >= 0 and < 3.8))
            return needDrain;

        // Only a verified, genuinely cold process in the user's session may receive this hint.
        {
            foreach (var row in book.All.Values)
            {
                if (!Cold(row.HasValidCpuDelta, row.Cores, row.ColdSinceMs, now, row.WorkingSetBytes)) continue;
                if (JobSafety.CheckMutation(row, book, s.ForegroundPid, config.Whitelist, MutationPurpose.MemoryShield, book.Bus, sessionExempt)
                    != MutationDisposition.Allowed) continue;

                if (book.Learning?.MemoryEligible(row.ImageKey) != true) continue;
                string path = row.ImagePath();
                if (path.Length == 0) continue;
                JobChange readOk = JobNative.ReadCurrentQos(row.Id, row.Birth, path,
                    out uint pri, out uint mem, out uint io, out uint pc, out uint ps);
                if ((readOk & JobChange.Memory) == 0 || mem != JobNative.DefaultMemory) continue;

                var lease = new JobLease
                {
                    Pid = row.Id,
                    Birth = row.Birth,
                    Path = path,
                    Name = row.Name,
                    Kind = LeaseKind.MemoryShield,
                    OwnedMask = JobChange.Memory,
                    PendingMask = JobChange.Memory,
                    OriginalPriority = pri == 0 ? JobNative.Normal : pri,
                    PreviousPriority = pri == 0 ? JobNative.Normal : pri,
                    IntendedPriority = pri == 0 ? JobNative.Normal : pri,
                    OriginalMemory = mem,
                    PreviousMemory = mem,
                    IntendedMemory = JobNative.ShieldMemory,
                    OriginalIo = Math.Min(io, 3u),
                    PreviousIo = Math.Min(io, 3u),
                    IntendedIo = Math.Min(io, 3u),
                    OriginalPowerCtrl = pc,
                    OriginalPowerState = ps,
                    PreviousPowerCtrl = pc,
                    PreviousPowerState = ps,
                    IntendedPowerCtrl = pc,
                    IntendedPowerState = ps,
                    Start = now,
                    LastBusy = now,
                    PendingAcquisition = true
                };
                if (!lease.Valid()) continue;
                leases.Add(lease);
                if (!journal.Save(leases, healed))
                {
                    leases.RemoveAt(leases.Count - 1);
                    break;
                }
                var res = book.Bus != null && (!book.Bus.Plane3Foreground.TryRead(out var fg) ||
                    fg.Pid != s.ForegroundPid || fg.IdentityResolved == 0 || fg.ForegroundEpoch != book.Bus.CurrentForegroundEpoch)
                    ? JobResult.Manual : JobNative.Apply(lease, s.ForegroundPid, requireNotForeground: true);
                lease.PendingAcquisition = false;
                if (res == JobResult.Ok)
                {
                    if (!journal.Save(leases, healed))
                    {
                        lease.Releasing = true;
                        return true;
                    }
                    book.Learning!.MemoryObservation(row.ImageKey, false, false, now);
                    audit.Add("MEM_SHIELD", "冷进程内存保护", "暂时调整为中等内存优先级", false,
                        [$"空闲 {(now - row.ColdSinceMs) / 1000}s · 常驻 {row.WorkingSetBytes / 1048576} MiB"], row.Name, 1);
                }
                else if (lease.Applied != JobChange.None)
                {
                    lease.OwnedMask = lease.Applied;
                    lease.Releasing = true;
                    needDrain = true;
                    journal.Save(leases, healed);
                }
                else
                {
                    leases.Remove(lease);
                    journal.Save(leases, healed);
                }
                break; // At most one new shield per tick to bound syscall latency.
            }
        }

        return needDrain;
    }
}
