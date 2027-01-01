#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Pulse;

internal readonly record struct FeedbackTarget(int Pid, long Birth, Guid Key, string Name, long Seen, long Changed,
    int Foreground, long ForegroundBirth, ulong Epoch)
{
    internal bool Known => Pid > 0 && Birth > 0 && Key != Guid.Empty;
    internal bool Fresh(long now) => Known && now - Seen is >= 0 and <= 15000;
    internal bool Stable(long now) => Fresh(now) && Seen - Changed >= 1500;
    internal bool Matches(int pid, long birth, Guid key, long now) =>
        Fresh(now) && Pid == pid && Birth == birth && Key == key;
}

// Short-lived, local to a single foreground episode. A neutral outcome is not a
// blacklist, nor is a global average a reason to repeat it every few seconds.
internal sealed class TrialDelays
{
    private readonly record struct Entry(Guid Key, ContextIdentity Foreground, DecisionContext Load,
        LearningAction Action, long At, int Failures, long Until);
    private readonly List<Entry> entries = new(8);

    private int Match(Guid key, in ContextIdentity id, in DecisionContext load, LearningAction action, long now)
    {
        for (int i = entries.Count - 1; i >= 0; i--)
        {
            var item = entries[i];
            if (now < item.At || now - item.At >= 600000) { entries.RemoveAt(i); continue; }
            if (item.Key != key || item.Foreground != id || item.Action != action) continue;
            var previous = item.Load;
            if (Math.Abs(load.Performance - previous.Performance) <= .12 &&
                Math.Abs(load.Gpu - previous.Gpu) <= .15 &&
                Math.Abs(load.Competition - previous.Competition) <= .125 &&
                Math.Abs(load.Stutter - previous.Stutter) <= .25) return i;
        }
        return -1;
    }

    internal bool Waiting(Guid key, in ContextIdentity id, in DecisionContext load, LearningAction action, long now)
    {
        int i = Match(key, id, load, action, now);
        return i >= 0 && now < entries[i].Until;
    }

    internal int Record(Guid key, in ContextIdentity id, in DecisionContext load, LearningAction action, long now, bool improved)
    {
        int i = Match(key, id, load, action, now);
        int failures = i >= 0 ? Math.Min(3, entries[i].Failures + 1) : 1;
        if (i >= 0) entries.RemoveAt(i);
        if (improved) return 0;
        int seconds = failures switch { 1 => 30, 2 => 90, _ => 300 };
        if (entries.Count == 32) entries.RemoveAt(0);
        entries.Add(new(key, id, load, action, now, failures, now + seconds * 1000));
        return seconds;
    }

    internal void Clear() => entries.Clear();
}

/// <summary>
/// The learner may veto a candidate or recommend a less intrusive action. It cannot admit a
/// protected process or override an identity, workload, temperature, foreground or WAL check.
/// All mutations of this object happen on the sampler thread. Only sealed byte arrays reach IO.
/// </summary>
internal sealed class AdaptivePolicy : IDisposable
{
    private readonly LearningWindow window = new();
    private readonly ModelStore disk;
    private readonly BrainAudit audit;
    private readonly AdaptiveModel model;
    private readonly Dictionary<Guid, long> localCooldowns = new();
    private readonly TrialDelays delays = new();
    private FeedbackTarget target;
    private string targetId = "";
    private bool targetReleased;
    private long lastSave = -1, lastChange = -1, messageUntil, feedbackAt = -1;
    private string outcome = "", message = "", selection = "";
    private bool unsaved, enabled = true, capacityBlocked, reportingReset;
    private double initialTail = double.NaN;
    private long acquired = -1;
    private ContextIdentity activeContext;
    private bool armed, automatic, allowPromotion, waitForRelease;
    private long cleanAfter;
    private static long Utc => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    internal AdaptivePolicy(string folder, BrainAudit audit)
    {
        this.audit = audit;
        disk = new(folder);
        model = disk.Load(Utc);
        if (disk.Recovered) outcome = "已从本机备份恢复学习记录";
        else if (disk.Invalid) outcome = "学习记录无法核验，保留原文件并停止新调度";
        else if (model.Windows > 0) outcome = "已恢复本机历史观测";
    }

    internal AdaptiveModel Model => model;
    internal bool Invalid => disk.Invalid || capacityBlocked;
    internal bool SaveFailed => disk.Failed;
    internal bool Enabled
    {
        get => enabled;
        set
        {
            if (enabled && !value) { delays.Clear(); window.Reset(""); }
            enabled = value;
        }
    }
    internal string Selection => selection;
    internal bool ComparisonLost { get; private set; }
    internal bool HasBaseline(Sample s, in ContextIdentity id, long now) => window.HasBaseline(s, id, now);
    internal bool Delayed(Guid key, in ContextIdentity id, in DecisionContext load, LearningAction action, long now) =>
        enabled && delays.Waiting(key, id, load, action, now);
    internal static Guid KeyForPath(string path)
    {
        if (path.Length == 0) return Guid.Empty;
        Span<char> upper = stackalloc char[path.Length <= 1024 ? path.Length : 0];
        if (upper.Length == 0 || path.AsSpan().ToUpperInvariant(upper) != path.Length) return Guid.Empty;
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(MemoryMarshal.AsBytes(upper), digest);
        return new Guid(digest[..16]);
    }

    internal bool IsProtected(Guid key)
    {
        if (Invalid || key == Guid.Empty) return true;
        var p = model.Find(key);
        return p != null && Math.Max(p.ExemptUntil, p.CpuCooldown) > Utc;
    }

    internal bool MemoryEligible(Guid key)
    {
        if (IsProtected(key)) return false;
        var p = model.Find(key);
        long utc = Utc;
        return (p == null || p.MemoryCooldown <= utc) && localCooldowns.GetValueOrDefault(key) <= utc;
    }

    private void Remember(long now, bool urgent)
    {
        unsaved = true;
        if (urgent || lastSave < 0 || now - lastSave >= 60000) Flush(now, urgent);
    }

    private void Flush(long now, bool mirror = false)
    {
        if (!unsaved || disk.Invalid) return;
        long utc = Utc;
        disk.Enqueue(model.Export(utc), utc, mirror);
        lastSave = now;
        unsaved = false;
    }

    private void Notice(string text, long now)
    {
        message = text;
        messageUntil = now + 30000;
    }

    internal void ResetLearning(long now)
    {
        if (disk.ResetPending) return;
        if (disk.Invalid)
        {
            Notice("学习记录无法核验，保留原文件和安全设置", now);
            audit.Add("LEARN_RESET_SKIP", "未重置学习", message, false, ["避免丢失无法核验的保护记录"]);
            return;
        }
        Stop("");
        delays.Clear();
        ClearTarget();
        long utc = Utc;
        model.ForgetResults(utc);
        outcome = "";
        unsaved = false;
        lastSave = now;
        Notice("已清空本轮学习，正在保存", now);
        reportingReset = true;
        disk.Enqueue(model.Export(utc), utc, mirror: true, reset: true);
    }

    private void ReportReset(long now)
    {
        if (!reportingReset || disk.ResetPending) return;
        reportingReset = false;
        Notice(disk.ResetFailed ? "重置未完整写入，请重试" : "已重置学习，保留用户保护和安全记录", now);
        audit.Add(disk.ResetFailed ? "LEARN_RESET_FAILED" : "LEARN_RESET", "重置本机学习", message, false,
            ["仅清除自动学习基线、效果和升级证据", "保留手动反馈、豁免、隔离、冷却、缺页风险与恢复记录"]);
    }

    internal static LearningAction Choose(AdaptiveModel m, Guid key, in DecisionContext x, bool strong, long utc)
    {
        var p = m.Find(key);
        if (key == Guid.Empty || p != null && (p.CpuCooldown > utc || p.ExemptUntil > utc)) return LearningAction.Observe;
        var soft = m.Predict(LearningAction.Yield, x);
        var drift = m.Predict(LearningAction.Observe, x);
        if (m.Samples(LearningAction.Yield) >= 5 && soft.High < drift.Low - .03) return LearningAction.Observe;

        // No direct jump from a cold profile to CPU sets. A first, bounded E-core trial
        // requires a lower-bound improvement on the same program's reversible hints.
        if (!strong || p == null || p.YieldWins < 5 || utc - p.LastSeen > 7 * 86400 ||
            m.Samples(LearningAction.Observe) < 5 || soft.Low <= drift.High + .04)
            return LearningAction.Yield;
        if (m.Samples(LearningAction.Efficiency) >= 3)
        {
            var packed = m.Predict(LearningAction.Efficiency, x);
            if (packed.Low <= drift.High + .04 || packed.Low < soft.Low - .05) return LearningAction.Yield;
        }
        return LearningAction.Efficiency;
    }

    internal LearningAction Select(Sample s, List<JobRecord> workers, double load, bool topology, bool custom,
        in ContextIdentity id, long now)
    {
        if (workers.Count == 0 || Invalid || disk.ResetPending || disk.ResetFailed)
        { selection = "学习记录尚未就绪"; return LearningAction.Observe; }
        Guid key = workers[0].ImageKey;
        if (IsProtected(key)) { selection = "目标处于保护或冷却期"; return LearningAction.Observe; }
        if (!enabled || disk.Failed)
        { selection = "仅临时下调后台 CPU 优先级"; return LearningAction.Yield; }
        bool strong = topology && s.GameForeground && !s.MediaPlayback && !s.MediaForeground && !custom && LearningWindow.IsStuttering(s) &&
            !LearningWindow.Confounded(s) && s.PCore >= 65 && s.ECore is >= 0 and < 75;
        foreach (var w in workers)
            if (!JobSafety.StrongCandidate(w) || w.ImageKey != key) { strong = false; break; }
        var features = DecisionContext.From(s, load);
        if (!custom && id.Stage == ThermalStage.Normal && Delayed(key, id, features, LearningAction.Yield, now))
        { selection = "上次让路未见改善，暂缓重试"; return LearningAction.Observe; }
        strong &= !Delayed(key, id, features, LearningAction.Efficiency, now);
        var decision = Choose(model, key, features, strong, Utc);
        selection = decision switch
        {
            LearningAction.Observe => "相似情境下曾退化，继续观察",
            LearningAction.Yield => "尚无充分证据切换核心，只临时降低后台优先级",
            _ => "同程序多次改善，尝试使用能效核并复核"
        };
        return decision;
    }

    internal bool AllowGovernor(Sample s, in CandidateLoad load)
    {
        if (!enabled || Invalid || disk.Failed || !s.GameForeground || s.MediaPlayback || s.MediaForeground || !LearningWindow.IsStuttering(s) ||
            !(s.PCore >= 75) || s.PhiStutter < .05 || LearningWindow.Confounded(s) || load.Key == Guid.Empty ||
            model.Find(load.Key) is not { EfficiencyWins: >= 5 } p || IsProtected(load.Key) || Utc - p.LastSeen > 7 * 86400)
            return false;
        var context = DecisionContext.From(s, load.Cores);
        return model.Predict(LearningAction.Efficiency, context).Low > model.Predict(LearningAction.Observe, context).High + .08;
    }

    internal static CandidateLoad Load(List<JobLease> leases, ProcessBook book)
    {
        Guid key = Guid.Empty;
        double load = 0;
        int n = 0;
        ulong signature = 0;
        foreach (var l in leases)
        {
            if (l.Releasing || l.PendingAcquisition || l.OwnedMask == 0 || (l.Kind & LeaseKind.Packing) == 0) continue;
            if (!book.All.TryGetValue(l.Pid, out var row) || l.Birth != row.Birth || !row.HasValidCpuDelta ||
                !double.IsFinite(row.Cores) || n > 0 && row.ImageKey != key)
                return new(Guid.Empty, 0, -1, 0);
            key = row.ImageKey;
            load += row.Cores;
            signature = unchecked(signature * 1099511628211UL ^ ((ulong)(uint)l.Pid << 32) ^ (ulong)l.Birth);
            n++;
        }
        return new(key, load, n, signature);
    }

    internal void Acquired(LearningAction action, Sample s, in ContextIdentity id, in CandidateLoad load, long now,
        bool regular = true, bool promote = true, bool measurable = true)
    {
        initialTail = LearningWindow.Tail(s);
        activeContext = id;
        acquired = now;
        armed = true;
        automatic = regular;
        allowPromotion = promote;
        ComparisonLost = false;
        if (enabled && regular && measurable) ComparisonLost = !window.Begin(action, s, id, load, now);
        else window.Reset("");
    }

    // A new rule or thermal request can keep an already verified priority-only
    // hint. Close the automatic comparison even on its last observation, but
    // leave the safety reference and the eventual post-release washout armed.
    internal void EndAutomaticComparison()
    {
        bool interrupted = window.Evaluating || ComparisonLost;
        window.Reset("本轮改由规则或温控请求保持");
        ComparisonLost = false;
        allowPromotion = false;
        selection = "临时保持原有的后台优先级调整";
        if (interrupted) outcome = "让路依据已变，本轮未计入自动学习";
    }

    internal void Stop(string reason)
    {
        window.Reset(reason);
        waitForRelease |= armed;
        armed = false;
        ComparisonLost = false;
        selection = "";
    }

    internal bool NeedsRollback(Sample s, in ContextIdentity id, long now)
    {
        if (!armed || now < acquired) return false;
        if (id.Pid != activeContext.Pid || id.Birth != activeContext.Birth || id.Epoch != activeContext.Epoch ||
            automatic && id.Chain != 0 && activeContext.Chain != 0 && id.Chain != activeContext.Chain ||
            id.Presenter > 0 && activeContext.Presenter > 0 &&
                (id.Presenter != activeContext.Presenter || id.PresenterBirth != activeContext.PresenterBirth))
            return true;
        // A genuine switch or a sudden slow-frame burst triggers release even if this window
        // cannot teach the model anything about the cause.
        return s.AudioGlitch || s.HardwareNoise || (id.Chain == activeContext.Chain && LearningWindow.Severe(initialTail, s));
    }

    // Fast safety uses only corroborated foreground timing from the very same swap chain.
    // A release here is not a reward label. It must not blacklist the target on an ambiguous spike.
    internal bool SevereFast(in FastTelemetryPlane fast, long now)
        => armed && now >= acquired && SevereFast(fast, activeContext, initialTail);

    internal static bool SevereFast(in FastTelemetryPlane fast, in ContextIdentity activeContext, double initialTail)
    {
        if (activeContext.Chain == 0 || !double.IsFinite(initialTail) || initialTail <= 0 ||
            fast.Evidence != FrameEvidence.Valid || fast.ForegroundFrames == 0 || fast.IsLoadingScreen != 0 ||
            fast.Header.ForegroundPid != activeContext.Pid || fast.Header.ForegroundBirth != activeContext.Birth ||
            fast.Header.ForegroundEpoch != activeContext.Epoch || fast.DominantSwapChain != activeContext.Chain ||
            activeContext.Presenter > 0 && fast.PresenterPid != activeContext.Presenter ||
            fast.FrameCount < 40 || !float.IsFinite(fast.PhiStutter) || !(fast.PhiStutter > .03) ||
            fast.P99Ms is not (> 0 and <= 1000)) return false;
        return fast.P99Ms > Math.Max(initialTail * 1.75, initialTail + 8);
    }

    // True asks the scheduler to end a measured but unhelpful automatic trial.
    // Severe regressions keep their independent, more protective rollback path.
    internal bool Observe(Sample s, in ContextIdentity id, in CandidateLoad load, long now, bool stable)
    {
        // Start the washout at the first verified unmodified sample, not when
        // the rollback was requested. A pending release can take more than a tick.
        if (waitForRelease && stable && load.Count == 0)
        {
            cleanAfter = now + 3600;
            waitForRelease = false;
        }
        if (!armed && now < cleanAfter) { window.Reset("等待调整前的帧样本退出统计窗口"); return false; }
        bool evaluating = window.Evaluating;
        if (!window.Tick(s, id, load, now, enabled && stable && !Invalid && !disk.ResetPending && !disk.ResetFailed, out var r))
        {
            if (evaluating && armed && automatic && !window.Evaluating) ComparisonLost = true;
            return false;
        }
        if (!model.Observe(r.Action, r.Features, r.Reward, r.Weight)) return false;
        int retrySeconds = 0;
        if (r.Action != LearningAction.Observe)
        {
            bool bad = r.Reward <= -.08;
            var drift = model.Predict(LearningAction.Observe, r.Features);
            double floor = model.Samples(LearningAction.Observe) >= 5 ? Math.Max(0, drift.Low) : 0;
            bool improved = r.Reward > floor + .04 && r.Weight >= .50;
            // Uncertain gains do not count toward promotion or repeated-failure backoff.
            // Only an unhelpful median or a reliably successful trial changes the delay.
            if (!bad && r.Weight >= .50 && (improved || r.NetChange <= floor + .04))
                retrySeconds = delays.Record(r.Key, id, r.Features, r.Action, now, improved);
            long utc = Utc;
            if (model.Ensure(r.Key, utc) is { } p)
            {
                if (improved && allowPromotion)
                {
                    if (r.Action == LearningAction.Yield) p.YieldWins = Math.Min(1_000_000, p.YieldWins + 1);
                    else p.EfficiencyWins = Math.Min(1_000_000, p.EfficiencyWins + 1);
                }
                else if (bad)
                {
                    p.Setbacks = Math.Min(1_000_000, p.Setbacks + 1);
                    p.YieldWins = p.EfficiencyWins = 0;
                    p.CpuCooldown = Math.Max(p.CpuCooldown, utc + (p.Setbacks >= 2 ? 86400 : 300));
                }
            }
            else if (bad) capacityBlocked = true;
            string result = bad ? "已请求回退" : retrySeconds > 0 ? "改善不足，先恢复" :
                improved ? "扣除单次波动后仍有改善" : "波动较大，暂不升级";
            outcome = $"慢帧 {r.BeforeMs:0.0} → {r.AfterMs:0.0} ms，{result}";
            audit.Add("LEARN_EFFECT", r.Action == LearningAction.Yield ? "复核降低优先级" : "复核能效核调度", outcome, false,
                [$"计入整段后台占核下降（平均 {r.MeanCoreLoss * 100:0.0}%）后，保守评分 {r.Reward:+0.00;-0.00;0.00}",
                 $"样本权重 {r.Weight:0.00}，前后变化不代表因果",
                 retrySeconds > 0 ? $"同一任务和负载下，{retrySeconds} 秒内不重复这项调整" :
                     "复核时依次剔除可能来自同一次停顿的读数"], target.Known && target.Key == r.Key ? target.Name : "");
        }
        else if (outcome.Length == 0) outcome = "已记录未干预时的自然帧时间波动";
        Remember(now, r.Action != LearningAction.Observe);
        return retrySeconds > 0;
    }

    internal void MemoryObservation(Guid key, bool rebound, bool verified, long now)
    {
        long utc = Utc;
        if (Invalid || key == Guid.Empty) return;
        if (!enabled)
        {
            // Keep the safety interval within this run. Never persist newly observed behavior
            // while learning is off, even if a later manual feedback triggers a model save.
            if (localCooldowns.Count >= 64)
            {
                Guid expired = Guid.Empty;
                foreach (var item in localCooldowns)
                    if (item.Value <= utc) { expired = item.Key; break; }
                if (expired != Guid.Empty) localCooldowns.Remove(expired);
                else if (!localCooldowns.ContainsKey(key)) { capacityBlocked = true; return; }
            }
            localCooldowns[key] = utc + 900;
            return;
        }
        if (model.Ensure(key, utc) is not { } p) { capacityBlocked = true; return; }
        p.MemoryCooldown = Math.Max(p.MemoryCooldown, utc + 900);
        if (verified)
        {
            if (rebound) p.MemoryRebounds = Math.Min(1_000_000, p.MemoryRebounds + 1);
            else p.MemoryStable = Math.Min(1_000_000, p.MemoryStable + 1);
            if (p.MemoryRebounds >= 2 && p.ReboundRisk > .35)
                p.MemoryCooldown = utc + 30 * 86400;
        }
        Remember(now, true);
    }

    // Never infer the feedback target from a busy-process list, suggestion or simulation.
    // A target is displayed only after 1.5 s of stable ownership, for at most 15 s after release.
    private void ClearTarget()
    {
        target = default;
        targetId = "";
        targetReleased = false;
    }

    internal void Track(Sample s, List<JobLease> leases, ProcessBook book, ulong epoch, long fgBirth, long now, bool active)
    {
        if (!active || s.Locked) { ClearTarget(); return; }
        JobRecord? selected = null;
        foreach (var l in leases)
        {
            if (l.Releasing || l.PendingAcquisition || l.OwnedMask == 0) continue;
            if (!book.All.TryGetValue(l.Pid, out var row) || row.Birth != l.Birth ||
                selected != null && selected.ImageKey != row.ImageKey) { ClearTarget(); return; }
            selected ??= row;
        }
        if (selected == null)
        {
            if (!target.Fresh(now) || !book.All.TryGetValue(target.Pid, out var live) || live.Birth != target.Birth)
                ClearTarget();
            else targetReleased = true;
            return;
        }
        if (s.InvalidContext) { ClearTarget(); return; }
        if (targetReleased || target.Epoch != epoch || target.Foreground != s.ForegroundPid ||
            target.ForegroundBirth != fgBirth || !target.Matches(selected.Id, selected.Birth, selected.ImageKey, now))
        {
            lastChange = now;
            targetId = Guid.NewGuid().ToString("N");
        }
        targetReleased = false;
        target = new(selected.Id, selected.Birth, selected.ImageKey, selected.Name, now,
            lastChange, s.ForegroundPid, fgBirth, epoch);
    }

    internal bool Feedback(ProcessBook book, ulong epoch, long now, bool protect, string? expectedTarget = null)
    {
        // An unlabelled hotkey is allowed to release everything. It must not train against an
        // unrelated process just because the foreground or target changed in the meantime.
        var t = target;
        if (protect && (string.IsNullOrEmpty(expectedTarget) || expectedTarget != targetId || !t.Stable(now)))
        {
            Notice("调度目标已更新或过期，未添加豁免", now);
            return false;
        }
        bool valid = t.Stable(now) && book.Ready && book.All.TryGetValue(t.Pid, out var row) &&
            t.Matches(row.Id, row.Birth, row.ImageKey, now) && KeyForPath(JobSafety.ReadPath(t.Pid, t.Birth)) == t.Key &&
            (protect || t.Epoch == epoch && t.Foreground > 0 && t.Foreground == SceneClassifier.Foreground() &&
                JobSafety.ReadCreationTime(t.Foreground, out long fgBirth) && fgBirth == t.ForegroundBirth);
        if (feedbackAt >= 0 && now - feedbackAt < 1000) return false;
        feedbackAt = now;
        ClearTarget();
        if (!protect) model.Negative();
        long utc = Utc;
        if (!valid || Invalid || model.Ensure(t.Key, utc) is not { } p)
        {
            if (valid && !Invalid) capacityBlocked = true;
            Notice(protect ? "目标已切换或无法核验，未添加豁免" : "已暂停让路，无法核验单一目标，不做归因", now);
            if (!protect) Remember(now, true);
            audit.Add(protect ? "USER_PROTECT_SKIP" : "USER_STUTTER", "收到反馈", message, false,
                ["没有给未验证的进程添加学习记录"]);
            return false;
        }
        p.ExemptUntil = Math.Max(p.ExemptUntil, utc + (protect ? 30 * 86400 : 86400));
        if (!protect)
        {
            p.YieldWins = p.EfficiencyWins = 0;
            p.Setbacks = Math.Min(1_000_000, p.Setbacks + 1);
        }
        Notice(protect ? $"已豁免 {t.Name} 30 天" : $"已暂停让路，{t.Name} 冷却 24 小时", now);
        Remember(now, true);
        audit.Add(protect ? "USER_PROTECT" : "USER_STUTTER", "收到反馈", message, false,
            ["仅按已核验的目标程序记录保护，不认定卡顿原因"], t.Name, 1);
        return true;
    }

    internal void Describe(Sample s, long now, bool dry, bool blocked, string state)
    {
        ReportReset(now);
        s.LearnedWindows = model.Windows;
        s.BaselineWindows = model.Samples(LearningAction.Observe);
        s.YieldWindows = model.Samples(LearningAction.Yield);
        s.EfficiencyWindows = model.Samples(LearningAction.Efficiency);
        s.NegativeFeedback = model.FeedbackCount;
        s.LearningTarget = target.Stable(now) ? target.Name : "";
        s.LearningTargetId = target.Stable(now) ? targetId : "";
        s.LearningStage = disk.ResetPending ? "正在重置" : disk.ResetFailed ? "重置未完成" :
            blocked || Invalid ? "只读保护" : disk.Failed ? "学习保存异常" :
            s.Paused ? "已暂停" : !enabled ? "学习已关闭" : dry ? "模拟观察" :
            s.MediaPlayback && !s.MediaForeground ? "并行播放保护" :
            window.Evaluating ? "复核中" : model.Samples(LearningAction.Yield) == 0 ? "积累基线" : "本机学习";
        s.LearningReason = disk.ResetFailed ? "重置未完整写入，已暂停基于学习的让路，请重试" :
            disk.Failed ? "学习记录保存失败，已暂停升级调度" :
            Invalid ? "本地学习记录无法确认，已停止对进程做新调整" :
            now < messageUntil ? message :
            blocked ? "启动保护生效，暂不调整进程" :
            s.Paused ? "用户暂停，暂不调整后台进程" :
            !enabled ? "不记录新行为样本，保留手动保护" :
            dry ? "仅展示判断，不调整系统或记录干预效果" :
            s.GovernorActive ? "已启用受控任务组的 CPU 上限" :
            s.PackingCount > 0 ? selection.Length > 0 ? selection : "后台计算临时让路" :
            s.ShieldedCount > 0 ? "仅调整冷进程的内存优先级，持续检查硬缺页" :
            s.AntiHijackCount > 0 ? "持续抢占的后台进程已恢复为普通优先级" :
            state.Length > 0 ? state :
            !s.ActivityFresh(now) ? "等待应用活动来源，暂不调整进程" :
            s.MediaPlayback && !s.MediaForeground ? "其他窗口正在播放，暂不升级调整或记录调度效果" :
            !LearningWindow.HasTiming(s) ? "应用帧数据不足，不据此限速" :
            window.Rejection.Length != 0 ? window.Rejection :
            !LearningWindow.IsStuttering(s) ? "前台节奏稳定，维持后台性能" : "未发现可安全调整的持续竞争任务";
        s.LearningOutcome = outcome;
        if (unsaved && now - lastSave >= 60000) Flush(now);
    }

    public void Dispose()
    {
        Flush(Environment.TickCount64);
        disk.Dispose();
        ReportReset(Environment.TickCount64);
    }
}
