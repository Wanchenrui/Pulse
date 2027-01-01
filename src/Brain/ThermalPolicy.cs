#nullable enable
using System;

namespace Pulse;

/// <summary>
/// L5 Predictive dT/dt 5-stage thermal policy (G0..G4).
/// Time is monotonic. Filtered derivative alpha = 1 - exp(-dt / 2.5) predicts T_pred = T + 1.5 * max(0, dT/dt).
/// Repeated or untrusted sensor values can never authorize boost; hardware throttle or T >= 94 C jumps straight to G4.
/// </summary>
internal sealed class ThermalPolicy
{
    private const string IntelDts = "Intel DTS · PawnIO";
    private long good = -1, enter = -1, below = -1, warm2 = -1, warm3 = -1, trip = -1;
    private long intelStamp, hwInfoStamp, sm2Stamp;
    private string source = "";
    private double previous = double.NaN;
    private double filteredSlope;
    private int hot;
    private bool extended;

    internal ThermalStage Stage { get; private set; } = ThermalStage.Normal;
    internal int Grade => (int)Stage;
    internal string Reason { get; private set; } = "等待可信的 CPU 封装温度";
    internal bool Fresh { get; private set; }
    internal bool Distinct { get; private set; }
    internal bool Extended => extended;
    internal bool Escalated { get; private set; }
    internal int ReleasedFrom { get; private set; }
    internal double FilteredSlopeCps => filteredSlope;
    internal double PredictedTempC { get; private set; } = double.NaN;

    internal void Recover(int grade, long now)
    {
        int clamped = Math.Clamp(grade, 0, 4);
        Stage = (ThermalStage)clamped;
        ReleasedFrom = 0;
        enter = now;
        below = warm2 = warm3 = good = -1;
        extended = clamped >= 4;
        if (extended) trip = now;
        Reason = "接续上次自动降温，重新核验稳定时间";
    }

    private void Switch(ThermalStage stage, long now, string reason)
    {
        Stage = stage;
        enter = now;
        below = -1;
        if (stage is ThermalStage.Normal or ThermalStage.Emergency)
        {
            warm2 = warm3 = -1;
            hot = 0;
        }
        Reason = reason;
    }

    internal static bool ValidPackage(Sample s, long utc) =>
        s.CpuStamp > 0 && s.CpuTemp is >= 1 and <= 125 &&
        (s.CpuSource == IntelDts ? utc - s.CpuStamp is >= -100 and <= 2500 :
            (s.CpuSource is "HWiNFO · DTS" or "HWiNFO SM2 · DTS") && utc - s.CpuStamp is >= -2000 and < 8000);

    // Readers publish independently. A new source may carry an earlier timestamp,
    // but switching away and back cannot make a repeated sample distinct.
    private ref long LastSample(string reader)
    {
        if (reader == IntelDts) return ref intelStamp;
        if (reader == "HWiNFO SM2 · DTS") return ref sm2Stamp;
        return ref hwInfoStamp;
    }

    internal void Step(Sample s, long now, long utc, bool customCool)
    {
        ReleasedFrom = 0;
        Escalated = false;
        double t = s.CpuTemp;
        long maxGap = s.Locked ? 20000 : 3500;
        ref long stamp = ref LastSample(s.CpuSource);
        Fresh = s.CpuStamp >= stamp && ValidPackage(s, utc);
        Distinct = Fresh && s.CpuStamp > stamp;
        // Retain the actual protection stage and its minimum hold. Restart all
        // measurement-based evidence, including continuous cool time.
        if (!Fresh || s.CpuSource != source) good = -1;
        long gap = good < 0 ? long.MaxValue : now - good;
        if (!Fresh || gap > maxGap)
        {
            warm2 = warm3 = below = -1;
            hot = 0;
            filteredSlope = 0;
            PredictedTempC = double.NaN;
        }
        if (Distinct)
        {
            if (gap <= maxGap && double.IsFinite(previous) && s.CpuStamp - stamp is >= 250 and <= 3500)
            {
                double dtMs = s.CpuStamp - stamp;
                double rawSlope = (t - previous) * 1000.0 / dtMs;
                double alpha = 1.0 - Math.Exp(-(dtMs / 1000.0) / 2.5);
                filteredSlope += alpha * (rawSlope - filteredSlope);
            }
            else if (gap > maxGap)
            {
                filteredSlope = 0;
            }
            PredictedTempC = t + 1.5 * Math.Max(0.0, filteredSlope);
            stamp = s.CpuStamp;
            source = s.CpuSource;
            good = now;
            previous = t;
            hot = t >= 90 ? hot + 1 : 0;
            if (t >= 85) { if (warm2 < 0) warm2 = now; }
            else warm2 = -1;
            if (t >= 88) { if (warm3 < 0) warm3 = now; }
            else warm3 = -1;
        }

        // An absent passive sensor is not a thermal event. Preserve a previously verified trip
        // but never initiate cooling, intensify it or authorize boost on missing/stale data.
        if (!Fresh)
        {
            Reason = Stage == ThermalStage.Normal ? "缺少可信封装温度，温控只读"
                : "温度源中断，维持上次实测保护，等待新读数";
            return;
        }
        bool critical = Distinct && (s.Throttled || t >= 94 || hot >= 2);
        if (Stage < ThermalStage.Emergency && critical)
        {
            extended = trip >= 0 && now - trip < 1800000 || Distinct && (s.Throttled || t >= 98);
            trip = now;
            Switch(ThermalStage.Emergency, now,
                s.Throttled ? "检测到热降频" :
                t >= 94 ? "CPU 封装达到 94°C" : "两次独立读数达到 90°C");
            return;
        }
        if (Stage == ThermalStage.Emergency && Distinct && (s.Throttled || t >= 94) && !extended)
        {
            Escalated = extended = true;
            enter = now;
            below = -1;
            Reason = "降温后仍出现严重高温，延长保护";
        }
        if (!Distinct)
        {
            if (gap > maxGap) below = -1;
            return;
        }

        bool busy = s.WorkerCores * 100.0 / Math.Max(1, Environment.ProcessorCount) > 12.0;

        // Preserve measured and hardware trips. A jump from a cool idle state alone is not heat.
        bool warmPrediction = busy && t >= 75;
        // G3 Strong: -700 MHz
        if (Stage < ThermalStage.Strong && ((warm3 >= 0 && now - warm3 >= 4000) || t >= 91))
        {
            Switch(ThermalStage.Strong, now, t >= 91 ? "CPU 封装达到 91°C" : "CPU 封装持续 4 秒达到 88°C");
            return;
        }
        // G2 Moderate: -400 MHz
        if (Stage < ThermalStage.Moderate && ((warm2 >= 0 && now - warm2 >= 4000) || (customCool && t >= 82) || (warmPrediction && PredictedTempC >= 88.0)))
        {
            Switch(ThermalStage.Moderate, now,
                customCool && t >= 82 ? "自定义控温规则命中且 CPU ≥82°C" :
                warmPrediction && PredictedTempC >= 88.0 ? $"预测温升 {PredictedTempC:0.0}°C ≥88°C" :
                "CPU 封装持续 4 秒达到 85°C");
            return;
        }
        // G1 Mild: yield background + -200 MHz
        if (Stage == ThermalStage.Normal && (t >= 80 || (warmPrediction && PredictedTempC >= 82.0)))
        {
            Switch(ThermalStage.Mild, now,
                t >= 80 ? "CPU 封装达到 80°C" :
                $"预测温升 {PredictedTempC:0.0}°C ≥82°C");
            return;
        }
        if (Stage == ThermalStage.Normal)
        {
            Reason = "已收到独立的封装温度与热降频状态";
            return;
        }

        bool safe = Stage switch
        {
            ThermalStage.Mild => t <= 74,
            ThermalStage.Moderate => t <= 74,
            ThermalStage.Strong => t <= 73,
            ThermalStage.Emergency => extended ? t <= 68 && s.Cpu is >= 0 and <= 45 : t <= 72,
            _ => false
        };
        if (!safe || s.Throttled) { below = -1; return; }
        if (below < 0) below = now;

        long dwell = Stage switch
        {
            ThermalStage.Mild => 30000,
            ThermalStage.Moderate => 60000,
            ThermalStage.Strong => 120000,
            ThermalStage.Emergency => extended ? 900000 : 180000,
            _ => long.MaxValue
        };
        long continuous = Stage switch
        {
            ThermalStage.Mild => 30000,
            ThermalStage.Moderate => 60000,
            ThermalStage.Strong => 120000,
            ThermalStage.Emergency => extended ? 300000 : 120000,
            _ => long.MaxValue
        };
        if (now - enter >= dwell && now - below >= continuous)
        {
            ReleasedFrom = (int)Stage;
            Switch(ThermalStage.Normal, now, "已连续低温且满足最短保护时间");
            extended = false;
        }
    }

    internal static string Label(int grade) => (ThermalStage)Math.Clamp(grade, 0, 4) switch
    {
        ThermalStage.Mild => "轻度限频",
        ThermalStage.Moderate => "中度限频",
        ThermalStage.Strong => "深度限频",
        ThermalStage.Emergency => "停用睿频",
        _ => "常态"
    };

    internal static int FreqDeltaMHz(ThermalStage stage) => stage switch
    {
        ThermalStage.Mild => 200,
        ThermalStage.Moderate => 400,
        ThermalStage.Strong => 700,
        ThermalStage.Emergency => 700,
        _ => 0
    };

    internal string Recovery => Stage switch
    {
        ThermalStage.Mild => "≤74°C 持续 30 秒",
        ThermalStage.Moderate => "≤74°C 持续 60 秒",
        ThermalStage.Strong => "≤73°C 持续 120 秒",
        ThermalStage.Emergency when extended => "最少 15 分钟，≤68°C 且 CPU ≤45% 持续 5 分钟",
        ThermalStage.Emergency => "最少 3 分钟，≤72°C 持续 2 分钟",
        _ => "80°C/-200 · 85°C/-400 · 88°C/-700 · 94°C 或热降频停睿频"
    };
}
