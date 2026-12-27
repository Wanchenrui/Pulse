#nullable enable
using System;

namespace Pulse;

internal sealed class RuleBook
{
    private sealed class Timer
    {
        internal BrainRule? Rule;
        internal long Hit = -1, Safe = -1, Last = -1;
        internal bool Active, Simulation;
        internal void Reset() { Hit = Safe = Last = -1; Active = false; }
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

    private static double Read(Sample s, string metric) => metric switch
    {
        "cpuTemp" => ThermalPolicy.ValidPackage(s, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) ? s.CpuTemp : double.NaN,
        "cpu" => s.Cpu,
        "workerCores" => s.WorkerCores,
        "dpc" => s.Dpc,
        "commit" => s.Commit,
        "pool" => s.Pool,
        "forecast" => s.Forecast,
        "phiStutter" => LearningWindow.HasTiming(s) ? s.PhiStutter : double.NaN,
        "low" => s.ComparableFrames ? s.Low : double.NaN,
        "p50" => LearningWindow.HasTiming(s) ? s.P50 : double.NaN,
        "p95" => LearningWindow.HasTiming(s) ? s.P95 : double.NaN,
        "p99" => LearningWindow.HasTiming(s) ? s.P99 : double.NaN,
        _ => double.NaN
    };

    private static bool Same(BrainRule a, BrainRule b) => a.Id == b.Id && a.Scene == b.Scene && a.Metric == b.Metric
        && a.Threshold == b.Threshold && a.Seconds == b.Seconds && a.Release == b.Release && a.ReleaseSeconds == b.ReleaseSeconds
        && a.Enabled == b.Enabled && a.DryRun == b.DryRun && a.Action == b.Action;

    private void Stop(Timer timer, string reason)
    {
        if (timer.Active && timer.Rule != null)
            audit.Add("USER_" + timer.Rule.Id, "规则解除", reason, timer.Simulation, ["撤销该规则请求，其他命中条件独立保留"]);
        timer.Reset();
    }

    internal void Step(Sample s, BrainConfig config, long now, bool inhibited)
    {
        YieldRequested = CoolRequested = AlertRequested = false;
        Matched = 0;
        Reason = "";
        for (int i = 0; i < timers.Length; i++)
        {
            var timer = timers[i];
            if (i >= config.Rules.Length) { Stop(timer, "规则已移除"); timer.Rule = null; continue; }
            var r = config.Rules[i];
            bool sim = config.DryRun || r.DryRun || inhibited;
            if (timer.Rule != null && (!Same(timer.Rule, r) || sim != timer.Simulation)) Stop(timer, "配置或执行模式变化，重新计时");
            timer.Rule = r;
            timer.Simulation = sim;
            if (!r.Enabled || s.Locked || s.Scene == "Idle" || r.Scene != "Any" && s.Scene != r.Scene)
            {
                Stop(timer, "已停用或离开适用场景");
                continue;
            }
            double v = Read(s, r.Metric);
            if (!double.IsFinite(v) || v < 0) { Stop(timer, "未取得可信读数"); continue; }
            if (timer.Last >= 0 && (now - timer.Last > 3500 || now < timer.Last)) Stop(timer, "样本中断，重新计时");
            timer.Last = now;
            bool low = Low(r.Metric);
            bool hit = low ? v <= r.Threshold : v >= r.Threshold;
            bool safe = low ? v >= r.Release : v <= r.Release;
            if (!timer.Active)
            {
                if (!hit) { timer.Hit = -1; continue; }
                if (timer.Hit < 0) timer.Hit = now;
                if (now - timer.Hit < r.Seconds * 1000L) continue;
                timer.Active = true;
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
                    [s.SceneName, $"{r.Metric} = {v:0.##} {(low ? "≤" : "≥")} {r.Threshold:0.##}，持续 {r.Seconds} 秒",
                    $"回退条件 {(low ? "≥" : "≤")} {r.Release:0.##}，持续 {r.ReleaseSeconds} 秒"], before: BrainAudit.Point(s));
            }
            if (safe)
            {
                if (timer.Safe < 0) timer.Safe = now;
                if (now - timer.Safe >= r.ReleaseSeconds * 1000L) { Stop(timer, "达到回退条件及持续时间"); continue; }
            }
            else timer.Safe = -1;
            Matched++;
            if (Reason.Length == 0) Reason = r.Id;
            if (sim) continue;
            if (r.Action == "yield") YieldRequested = true;
            if (r.Action == "cool" && config.Thermal) CoolRequested = true;
            if (r.Action == "alert") AlertRequested = true;
        }
    }
}
