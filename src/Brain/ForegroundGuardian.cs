#nullable enable
using System;
using System.Collections.Generic;

namespace Pulse;

/// <summary>
/// L2 ForegroundGuardian:
/// 1) Provenance-gated QoS Poisoning Healer: fixes foreground GUI apps that inherited
///    degraded QoS (PriorityRank&lt;2, MemoryPriority&lt;5, IoPriority&lt;2, EcoQoS 1/1) from a
///    poisoned shell/launcher (e.g. DeskGo/Explorer bug), healed at most once per (Pid, Birth).
///    Never touches Day-0 behavioral games, anti-cheat, system processes, or apps first seen healthy.
/// 2) Dual-kernel OS overlay policy: Win10 (Build&lt;22000) requests CPMINCORES/CPMINCORES1/
///    SHORTSCHEDPOLICY/PERFCHECK only when ThermalStage == Normal; Win11 (Build&gt;=22000)
///    defers core placement to Intel Thread Director.
/// </summary>
internal sealed class ForegroundGuardian
{
    private int stablePid, previewPid;
    private long stableBirth, stableSinceMs = -1, previewBirth;
    private JobChange previewMask;
    internal int HealedCount { get; private set; }

    internal bool WantsWin10Overlay(WorkloadClass workload, ThermalStage thermalStage)
    {
        if (OsCapabilities.Current.IsWin11) return false;
        if (thermalStage != ThermalStage.Normal) return false;
        return workload is WorkloadClass.Competitive or WorkloadClass.HeavyGame;
    }

    private static string FormatMask(JobChange mask)
    {
        var parts = new List<string>(4);
        if ((mask & JobChange.Priority) != 0) parts.Add("优先级");
        if ((mask & JobChange.Memory) != 0) parts.Add("内存");
        if ((mask & JobChange.Io) != 0) parts.Add("I/O");
        if ((mask & JobChange.Power) != 0) parts.Add("能效");
        if ((mask & JobChange.CpuSets) != 0) parts.Add("核心集合");
        return parts.Count == 0 ? "无" : string.Join("/", parts);
    }

    internal void Tick(
        Sample s,
        ProcessBook book,
        long now,
        bool enabled,
        bool paused,
        bool dryRun,
        AuthorityState authority,
        string[] whitelist,
        HashSet<(int Pid, long Birth)> sessionExempt,
        HashSet<(int Pid, long Birth)> healedInstances,
        LeaseStore journal,
        List<JobLease> activeLeases,
        BrainAudit audit)
    {
        if (!book.Ready || s.Locked || s.ForegroundPid <= 0 || !book.All.TryGetValue(s.ForegroundPid, out var fg))
        {
            stablePid = 0;
            stableBirth = 0;
            stableSinceMs = -1;
            return;
        }
        if (fg.Id != stablePid || fg.Birth != stableBirth)
        {
            stablePid = fg.Id;
            stableBirth = fg.Birth;
            stableSinceMs = now;
            return;
        }
        if (!enabled || paused || now - stableSinceMs < 1000 || !s.ActivityFresh(now) || s.MediaPlayback ||
            s.MediaForeground || LearningWindow.Confounded(s) || !LearningWindow.IsStuttering(s)) return;
        // Strict game/anti-cheat hands-off (including Day-0 behavioral games).
        if (s.GameForeground || fg.BehavioralGame || fg.FirstQosHealthy) return;
        if (healedInstances.Contains((fg.Id, fg.Birth))) return;
        if (activeLeases.Count != 0) return;

        if (JobSafety.CheckMutation(fg, book, s.ForegroundPid, whitelist, MutationPurpose.QosHeal, book.Bus, sessionExempt)
            != MutationDisposition.Allowed)
            return;

        if (!book.TryParent(fg, out var parent)) return;
        JobChange parentPoisoned = book.ProbeParentPoisonedMask(parent, now);
        if (parentPoisoned == JobChange.None) return;

        string path = fg.ImagePath();
        if (path.Length == 0) return;
        JobChange readOk = JobNative.ReadCurrentQos(fg.Id, fg.Birth, path,
            out uint pri, out uint mem, out uint io, out uint pCtrl, out uint pState);

        JobChange healMask = JobChange.None;
        if ((parentPoisoned & JobChange.Priority) != 0 && (readOk & JobChange.Priority) != 0
            && JobSafety.PriorityRank(pri) is >= 0 and < 2)
            healMask |= JobChange.Priority;
        if ((parentPoisoned & JobChange.Memory) != 0 && (readOk & JobChange.Memory) != 0 && mem < 5)
            healMask |= JobChange.Memory;
        if ((parentPoisoned & JobChange.Io) != 0 && (readOk & JobChange.Io) != 0 && io < 2)
            healMask |= JobChange.Io;
        if ((parentPoisoned & JobChange.Power) != 0 && (readOk & JobChange.Power) != 0
            && (pCtrl & 1) != 0 && (pState & 1) != 0)
            healMask |= JobChange.Power;

        if (!fg.FirstQosSeen && readOk != JobChange.None)
        {
            fg.FirstQosSeen = true;
            if (healMask == JobChange.None) { fg.FirstQosHealthy = true; return; }
        }
        if (healMask == JobChange.None) return;

        if (dryRun || authority != AuthorityState.Active)
        {
            if (previewPid != fg.Id || previewBirth != fg.Birth || previewMask != healMask)
            {
                previewPid = fg.Id;
                previewBirth = fg.Birth;
                previewMask = healMask;
                audit.Add("QOS_HEAL_PREVIEW", "发现前台 QoS 继承污染", "模拟观察，未写入", true,
                    [$"父进程 {parent.Name} 污染项：{FormatMask(parentPoisoned)}", $"前台 {fg.Name} 待修复：{FormatMask(healMask)}"], fg.Name, 1);
            }
            return;
        }

        // Clear EXECUTION_SPEED control & state bits (bit 0x1) while preserving unrelated high bits
        // so Win11 ITD returns to system-managed (0/0) instead of forced HighQoS (1/0).
        uint healedPowerCtrl = pCtrl & ~1u;
        uint healedPowerState = pState & ~1u;
        var lease = new JobLease
        {
            Pid = fg.Id,
            Birth = fg.Birth,
            Path = path,
            Name = fg.Name,
            Kind = LeaseKind.QosHeal,
            OwnedMask = healMask,
            PendingMask = healMask,
            OriginalPriority = pri == 0 ? JobNative.Normal : pri,
            PreviousPriority = pri == 0 ? JobNative.Normal : pri,
            IntendedPriority = (healMask & JobChange.Priority) != 0 ? JobNative.Normal : (pri == 0 ? JobNative.Normal : pri),
            OriginalMemory = Math.Min(mem, 5u),
            PreviousMemory = Math.Min(mem, 5u),
            IntendedMemory = (healMask & JobChange.Memory) != 0 ? JobNative.DefaultMemory : Math.Min(mem, 5u),
            OriginalIo = Math.Min(io, 3u),
            PreviousIo = Math.Min(io, 3u),
            IntendedIo = (healMask & JobChange.Io) != 0 ? JobNative.DefaultIo : Math.Min(io, 3u),
            OriginalPowerCtrl = pCtrl,
            OriginalPowerState = pState,
            PreviousPowerCtrl = pCtrl,
            PreviousPowerState = pState,
            IntendedPowerCtrl = healedPowerCtrl,
            IntendedPowerState = healedPowerState,
            Start = now,
            LastBusy = now,
            PendingAcquisition = true
        };

        if (!lease.Valid()) return;
        healedInstances.Add((fg.Id, fg.Birth));
        activeLeases.Add(lease);
        if (!journal.Save(activeLeases, healedInstances))
        {
            activeLeases.Remove(lease);
            healedInstances.Remove((fg.Id, fg.Birth));
            return;
        }

        var res = JobNative.Apply(lease, s.ForegroundPid, requireNotForeground: false);
        lease.PendingAcquisition = false;
        if (res == JobResult.Ok)
        {
            HealedCount++;
            audit.Add("QOS_HEAL", "修复前台 QoS 污染", $"已还原 {FormatMask(healMask)}", false,
                [$"来源 {parent.Name} 继承异常 QoS", "每进程生命周期仅修复一次"], fg.Name, 1);
            if (!journal.Save(activeLeases, healedInstances)) lease.Releasing = true;
        }
        else
        {
            lease.OwnedMask = lease.Applied;
            if (lease.OwnedMask == JobChange.None) activeLeases.Remove(lease);
            else lease.Releasing = true;
            journal.Save(activeLeases, healedInstances);
            string resText = res switch { JobResult.Gone => "进程已退出", JobResult.Manual => "外部已接管", _ => "等待重试" };
            audit.Add("QOS_HEAL_SKIP", "前台 QoS 修复未完成", resText, false,
                [$"目标 {fg.Name} · {FormatMask(healMask)}"], fg.Name, 1);
        }
    }
}
