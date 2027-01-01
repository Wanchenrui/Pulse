#nullable enable
using System;

namespace Pulse;

internal readonly struct RuleReading
{
    internal readonly string Scene;
    internal readonly long Now, CpuStamp, ProcessScanStamp, FrameTime;
    internal readonly bool Inhibited, Eligible, Skipped;
    internal readonly (ulong Epoch, ulong Chain, int Owner, int Presenter) Source;
    readonly double temp, cpu, work, dpc, commit, pool, forecast, phi, low, p50, p95, p99;
    internal RuleReading(Sample s)
    {
        Scene=s.Scene;
        Now=s.RuleTime;
        FrameTime=s.RuleFrameTime;
        Source=(s.FrameEpoch,s.FrameChain,s.ForegroundPid,s.PresentPid);
        Inhibited=(s.RuleFlags & 2)!=0;
        Skipped=(s.RuleFlags & 32)!=0;
        Eligible=(s.RuleFlags & 1)!=0 && !s.Locked && s.Scene!="Idle";
        bool measured=(s.RuleFlags & 8)!=0;
        CpuStamp=s.CpuStamp;
        ProcessScanStamp=s.ProcessScanStamp;
        temp=(s.RuleFlags & 4)!=0 ? s.CpuTemp : double.NaN;
        cpu=s.Cpu;
        work=s.ProcessScanStamp>0 && Now-s.ProcessScanStamp is >=0 and <=3500 ? s.WorkerCores : double.NaN;
        dpc=s.Dpc; commit=s.Commit; pool=s.Pool; forecast=s.Forecast;
        low=(s.RuleFlags & 16)!=0 ? s.Low : double.NaN;
        phi=measured ? s.PhiStutter : double.NaN;
        p50=measured ? s.P50 : double.NaN;
        p95=measured ? s.P95 : double.NaN;
        p99=measured ? s.P99 : double.NaN;
    }
    internal double Get(string metric) => metric switch
    {
        "cpuTemp"=>temp, "cpu"=>cpu, "workerCores"=>work, "dpc"=>dpc, "commit"=>commit,
        "pool"=>pool, "forecast"=>forecast, "phiStutter"=>phi, "low"=>low, "p50"=>p50,
        "p95"=>p95, "p99"=>p99, _=>double.NaN
    };
}

internal sealed class RuleBook
{
    // Used by the real controller and the read-only simulator. This transition
    // has no access to the process graph, audit trail, or Windows operations.
    internal sealed class Timer
    {
        internal BrainRule? Rule;
        internal long Hit = -1, Safe = -1, Last = -1;
        long stamp = -1;
        (ulong Epoch, ulong Chain, int Owner, int Presenter) source;
        internal bool Active, Simulation;
        internal void Reset() { Hit = Safe = Last = stamp = -1; Active = false; source = default; }

        internal string? Advance(BrainRule rule, bool simulate, in RuleReading sample, out bool usable, out bool opened)
        {
            string? ended = null;
            void End(string reason)
            {
                if (Active) ended = reason;
                Reset();
            }
            usable = opened = false;
            if (Rule != null && (!Same(Rule, rule) || simulate != Simulation))
                End("配置或执行模式变化，重新计时");
            Rule = rule;
            Simulation = simulate;
            if (!rule.Enabled || !sample.Eligible || rule.Scene != "Any" && sample.Scene != rule.Scene)
            {
                End("已停用或离开适用场景");
                return ended;
            }
            bool frame = rule.Metric is "low" or "phiStutter" or "p50" or "p95" or "p99";
            long now = sample.Now;
            double v = sample.Get(rule.Metric);
            if (!(v >= 0) || !double.IsFinite(v) ||
                frame && (sample.Source.Epoch == 0 || sample.Source.Chain == 0 || sample.Source.Owner <= 0 || sample.Source.Presenter <= 0 || sample.FrameTime <= 0))
            {
                End("未取得可信读数");
                return ended;
            }
            if (Last >= 0 && (sample.Skipped || now - Last > 3500 || now < Last)) End("样本中断，重新计时");
            if (frame && Last >= 0 && source != sample.Source) End("前台或帧来源已切换，重新计时");
            long distinct = frame ? sample.FrameTime : rule.Metric switch
            {
                "cpuTemp" => sample.CpuStamp, "workerCores" => sample.ProcessScanStamp, _ => now
            };
            // Cached or replayed samples must not complete a hit/release timer.
            if (Last >= 0 && distinct == stamp) return ended;
            if (Last >= 0 && distinct < stamp) End("采样时序变化，重新计时");
            Last = now;
            stamp = distinct;
            source = sample.Source;
            usable = true;
            bool low = Low(rule.Metric);
            bool hit = low ? v <= rule.Threshold : v >= rule.Threshold;
            bool safe = low ? v >= rule.Release : v <= rule.Release;
            if (!Active)
            {
                if (!hit) { Hit = -1; return ended; }
                if (Hit < 0) Hit = now;
                if (now - Hit < rule.Seconds * 1000L) return ended;
                Active = opened = true;
            }
            if (!safe) Safe = -1;
            else
            {
                if (Safe < 0) Safe = now;
                if (now - Safe >= rule.ReleaseSeconds * 1000L) End("达到回退条件及持续时间");
            }
            return ended;
        }
    }

    private readonly Timer[] timers = new Timer[12];
    private readonly BrainAudit audit;
    internal bool YieldRequested { get; private set; }
    internal bool CoolRequested { get; private set; }
    internal bool AlertRequested { get; private set; }
    internal int Matched { get; private set; }
    internal string Reason { get; private set; } = "";

    internal RuleBook(BrainAudit audit)
    {
        this.audit = audit;
        for (int i = 0; i < timers.Length; i++) timers[i] = new Timer();
    }

    internal static string? Validate(BrainConfig? config)
    {
        if (config?.Whitelist is not { Length: <= 64 } || config.Rules is not { Length: <= 12 }) return "最多 64 个豁免程序和 12 条自定义规则";
        for (int i = 0; i < config.Whitelist.Length; i++)
        {
            var name = config.Whitelist[i];
            if (name is not { Length: >= 5 and <= 128 } || !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                || name.Contains("..", StringComparison.Ordinal)) return "豁免项需要有效的 .exe 文件名";
            foreach (char c in name) if (char.IsControl(c) || "\\/:*?\"<>|".Contains(c)) return "豁免项仅支持程序名，不支持路径和通配符";
            for (int j = 0; j < i; j++) if (name.Equals(config.Whitelist[j], StringComparison.OrdinalIgnoreCase)) return "豁免程序重复";
        }
        for (int i = 0; i < config.Rules.Length; i++)
        {
            var rule = config.Rules[i];
            if (rule == null || rule.Id is not { Length: >= 1 and <= 32 }) return "规则名称需为 1–32 个字符";
            foreach (char c in rule.Id)
                if (!char.IsLetterOrDigit(c) && c != '-' && c != '_') return "规则名限中文、字母、数字、连字符和下划线";
            for (int j = 0; j < i; j++) if (rule.Id.Equals(config.Rules[j].Id, StringComparison.OrdinalIgnoreCase)) return "规则名不能重复";
            if (rule.Scene is not ("Any" or "Daily" or "Competitive" or "HeavyGame" or "Media" or "Compute") ||
                rule.Action is not ("alert" or "yield" or "cool")) return "场景或动作不受支持";
            if (rule.Seconds is < 1 or > 300 || rule.ReleaseSeconds is < 5 or > 900) return "触发需持续 1–300 秒，回退需持续 5–900 秒";
            double maximum = rule.Metric switch
            {
                "cpuTemp" => 125,
                "cpu" or "dpc" or "commit" => 100,
                "phiStutter" => 1,
                "workerCores" => 256,
                "low" => 2000,
                "p50" or "p95" or "p99" => 60000,
                "pool" => 1048576,
                "forecast" => 86400,
                _ => -1
            };
            if (!double.IsFinite(rule.Threshold) || !double.IsFinite(rule.Release) || rule.Threshold < 0 || rule.Release < 0 ||
                rule.Threshold > maximum || rule.Release > maximum) return "指标不受支持，或触发、回退阈值超出范围";
            if (Low(rule.Metric) ? rule.Release <= rule.Threshold : rule.Release >= rule.Threshold)
                return Low(rule.Metric) ? "低值触发时，回退阈值必须更高" : "高值触发时，回退阈值必须更低";
        }
        return null;
    }

    private static bool Low(string metric) => metric is "low" or "forecast";

    internal static void Capture(Sample s, long now, bool inhibited, long utc)
    {
        s.RuleTime = now;
        s.RuleFrameTime = s.FrameSampleQpc;
        s.RuleFlags = (byte)(1 | (inhibited ? 2 : 0) | (ThermalPolicy.ValidPackage(s,utc) ? 4 : 0)
            | (LearningWindow.HasTiming(s) ? 8 : 0) | (s.ComparableFrames ? 16 : 0));
    }

    private static bool Same(BrainRule a, BrainRule b) => a.Id == b.Id && a.Scene == b.Scene && a.Metric == b.Metric
        && a.Threshold == b.Threshold && a.Seconds == b.Seconds && a.Release == b.Release && a.ReleaseSeconds == b.ReleaseSeconds
        && a.Enabled == b.Enabled && a.DryRun == b.DryRun && a.Action == b.Action;

    internal void Step(Sample s, BrainConfig config, long now, bool inhibited)
    {
        YieldRequested = CoolRequested = AlertRequested = false;
        Matched = 0;
        Reason = "";
        Capture(s, now, inhibited, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var reading = new RuleReading(s);
        for (int i = 0; i < timers.Length; i++)
        {
            var timer = timers[i];
            var old = timer.Rule;
            bool previousMode = timer.Simulation;
            if (i >= config.Rules.Length)
            {
                if (timer.Active && old != null)
                    audit.Add("USER_" + old.Id, "规则解除", "规则已移除", previousMode, ["其余规则仍单独判断"]);
                if (old != null) { timer.Reset(); timer.Rule = null; }
                continue;
            }
            var r = config.Rules[i];
            bool sim = config.DryRun || r.DryRun || inhibited;
            var ended = timer.Advance(r, sim, reading, out _, out bool opened);
            if (ended != null && old != null)
                audit.Add("USER_" + old.Id, "规则解除", ended, previousMode, ["其余规则仍单独判断"]);
            if (!timer.Active) continue;
            if (opened)
            {
                double v = reading.Get(r.Metric);
                bool low = Low(r.Metric);
                string request = r.Action switch
                {
                    "yield" => "申请后台让路",
                    "cool" => "申请 G2+ 降温",
                    _ => "提示关注"
                };
                string detail = sim ? "模拟命中，未发出执行请求" : r.Action switch
                {
                    "yield" => "需通过同批负载、身份、前台及豁免核验",
                    "cool" => config.Thermal ? "需可信温度 ≥82°C 且电源归属允许" : "自动控温已关闭",
                    _ => "已触发本地提醒"
                };
                audit.Add("USER_" + r.Id, request, detail, sim,
                    [s.SceneName, $"{r.Metric} = {v:G8} {(low ? "≤" : "≥")} {r.Threshold:R}，持续 {r.Seconds} 秒",
                    $"回退条件 {(low ? "≥" : "≤")} {r.Release:R}，持续 {r.ReleaseSeconds} 秒"], before: BrainAudit.Point(s));
            }
            Matched++;
            if (Reason.Length == 0) Reason = r.Id;
            if (sim) continue;
            if (r.Action == "yield") YieldRequested = true;
            if (r.Action == "cool" && config.Thermal) CoolRequested = true;
            if (r.Action == "alert") AlertRequested = true;
        }
    }
}
