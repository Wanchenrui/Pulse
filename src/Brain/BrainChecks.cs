#nullable enable
using System;
using System.Diagnostics;

namespace Pulse;

/// <summary>Deterministic invariants used by --selftest. No process or power-plan setters.</summary>
internal static class BrainChecks
{
    internal static unsafe void Run(Action<bool, string> check)
    {
        const long utc = 1770000000000;
        var heat = new ThermalPolicy();
        var s = new Sample { Cpu = 35, CpuSource = "HWiNFO · DTS", WorkerCores = Math.Max(4, Environment.ProcessorCount * .15) };
        void Feed(int second, double c, bool throttle = false, bool locked = false)
        {
            long ms = second * 1000L;
            s.CpuTemp = c; s.CpuStamp = utc + ms; s.Throttled = throttle; s.Locked = locked;
            heat.Step(s, ms, utc + ms, false);
        }
        Feed(0, 56);
        Feed(1, 61);
        check(heat.Stage == ThermalStage.Normal, "Cool CPU burst with workers does not cap clocks");
        heat = new ThermalPolicy();
        Feed(0, 65); Feed(1, 77);
        check(heat.Stage == ThermalStage.Mild, "Warm predicted crossing activates G1");
        for (int n = 2; n <= 6; n++) Feed(n, 85);
        check(heat.Stage == ThermalStage.Moderate && heat.Grade == 2, "G2 sustained 85 C");
        for (int n = 7; n <= 11; n++) Feed(n, 88);
        check(heat.Stage == ThermalStage.Strong && heat.Grade == 3, "G3 sustained 88 C");
        Feed(12, 94);
        check(heat.Stage == ThermalStage.Emergency && heat.Grade == 4, "G4 immediate 94 C overrides G3");
        for (int n = 13; n < 192; n++) Feed(n, 72);
        check(heat.Stage == ThermalStage.Emergency, "G4 stays at least 180 s");
        Feed(192, 72);
        check(heat.Stage == ThermalStage.Normal && heat.ReleasedFrom == 4, "G4 releases with continuous independent cool readings");
        Feed(193, 90);
        heat.Step(s, 193500, utc + 193500, false);
        check(heat.Stage != ThermalStage.Emergency, "same timestamp cannot count as second hot reading");
        Feed(194, 90);
        check(heat.Stage == ThermalStage.Emergency && heat.Extended, "two hot readings + recurrent heat extend G4 protection");
        for (int n = 195; n < 1095; n++) Feed(n, 68);
        check(heat.Stage == ThermalStage.Normal, "extended G4 releases after 900 s");
        Feed(1095, 74, true);
        check(heat.Stage == ThermalStage.Emergency && heat.Extended, "thermal throttle overrides low displayed temperature");

        heat = new ThermalPolicy();
        s.CpuStamp = 0;
        heat.Step(s, 0, utc, false);
        heat.Step(s, 44000, utc + 44000, false);
        check(heat.Stage == ThermalStage.Normal, "passive temperature source optional at startup");
        heat.Step(s, 45000, utc + 45000, false);
        check(heat.Stage == ThermalStage.Normal && !heat.Fresh, "no CPU source never disables boost");
        heat = new ThermalPolicy();
        Feed(0, 40);
        heat.Step(s, 8000, utc + 8000, false);
        check(heat.Stage == ThermalStage.Normal && !heat.Fresh, "stale sensor alone does not authorize a power change");
        Feed(10, 94);
        heat.Step(s, 60000, utc + 60000, false);
        check(heat.Stage == ThermalStage.Emergency && !heat.Fresh, "missing sample cannot undo a real thermal trip");
        foreach (string source in new[] { "", "ACPI", "Windows · 节流频率估计", "HWiNFO · 温控未核验" })
        {
            var unknown = new ThermalPolicy();
            unknown.Step(new Sample { CpuSource = source, CpuTemp = 100, CpuStamp = utc, Throttled = true }, 0, utc, true);
            check(!unknown.Fresh && unknown.Stage == ThermalStage.Normal, "untrusted source cannot authorize cooling " + source);
        }
        var sm2 = new ThermalPolicy();
        sm2.Step(new Sample { CpuSource = "HWiNFO SM2 · DTS", CpuTemp = 94, CpuStamp = utc }, 0, utc, false);
        check(sm2.Fresh && sm2.Stage == ThermalStage.Emergency, "verified passive HWiNFO SM2 source can trigger a real trip");

        const string intelDts = "Intel DTS · PawnIO";
        var dts = new Sample { CpuTemp = 94, CpuStamp = utc, CpuSource = intelDts };
        check(ThermalPolicy.ValidPackage(dts, utc - 100) && ThermalPolicy.ValidPackage(dts, utc + 2500) &&
            !ThermalPolicy.ValidPackage(dts, utc - 101) && !ThermalPolicy.ValidPackage(dts, utc + 2501),
            "native DTS accepts only the bounded capture age");
        dts.CpuStamp = 0;
        check(!ThermalPolicy.ValidPackage(dts, 0), "native DTS requires a positive capture timestamp");
        dts.CpuStamp = utc; dts.CpuSource = intelDts + " ";
        check(!ThermalPolicy.ValidPackage(dts, utc), "native DTS requires the exact verified source");
        heat = new ThermalPolicy();
        Feed(0, 65);
        s.CpuSource = intelDts; Feed(1, 77);
        check(heat.Stage == ThermalStage.Normal && heat.FilteredSlopeCps == 0 && heat.PredictedTempC == 77,
            "changing readers cannot predict a temperature spike");
        Feed(2, 90);
        s.CpuSource = "HWiNFO SM2 · DTS"; Feed(3, 90);
        check(heat.Stage != ThermalStage.Emergency, "two readers cannot combine their first hot samples");
        Feed(4, 90);
        check(heat.Stage == ThermalStage.Emergency, "two distinct hot samples from one reader still protect");
        heat = new ThermalPolicy();
        Feed(0, 72);
        dts.CpuSource = intelDts; dts.CpuStamp = utc - 200;
        heat.Step(dts, 1000, utc + 1000, false);
        check(heat.Distinct && heat.Stage == ThermalStage.Emergency, "first native 94 C protects despite reader clock skew");
        heat.Step(s, 1500, utc + 1500, false);
        heat.Step(dts, 2000, utc + 2000, false);
        check(!heat.Distinct && !heat.Extended, "returning to a cached hot sample cannot extend protection");
        heat = new ThermalPolicy();
        s.CpuSource = intelDts; Feed(0, 80);
        for (int n = 1; n <= 30; n++) Feed(n, 72);
        s.CpuSource = "HWiNFO · DTS";
        for (int n = 31; n <= 60; n++) Feed(n, 72);
        check(heat.Stage == ThermalStage.Mild, "source change restarts continuous cooling without dropping protection");
        Feed(61, 72);
        check(heat.Stage == ThermalStage.Normal && heat.ReleasedFrom == 1, "new reader independently confirms recovery");

        heat = new ThermalPolicy();
        for (int n = 0; n <= 90; n += 15) Feed(n, 40, false, true);
        check(heat.Stage == ThermalStage.Normal, "new lock-screen samples are not stale");

        // Power access handoff check
        var live = new BrainConfig { DryRun = false };
        check(PowerLease.Access(live, true, true) == (true, true) && PowerLease.Access(live, false, false) == (true, true),
            "legacy or missing snapshot holds power ownership without disabling it");
        heat = new ThermalPolicy();
        for (int n = 0; n <= 4; n++) Feed(n, 85);
        for (int n = 5; n <= 65; n++) Feed(n, 73);
        check(heat.Stage == ThermalStage.Normal && heat.ReleasedFrom == 2, "G2 release edge while power access is held");
        Feed(66, 73);
        PowerLease.RecheckCooling(heat, 66000, HeatPlan.Moderate);
        check(PowerLease.Access(live, true, false) == (true, false) && heat.Grade == 2 && heat.ReleasedFrom == 0,
            "handoff preserves G2 and discards expired release");
        for (int n = 67; n <= 126; n++) Feed(n, 73);
        check(heat.Grade == 2, "handoff requires a fresh cool-down window");
        Feed(127, 73);
        PowerLease.RecheckCooling(heat, 127000, HeatPlan.Moderate);
        check(heat.Stage == ThermalStage.Normal && heat.ReleasedFrom == 2, "new independent cool readings permit G2 release");
        Feed(128, 94);
        PowerLease.RecheckCooling(heat, 128000, HeatPlan.Moderate);
        check(heat.Stage == ThermalStage.Emergency, "G2 handoff cannot weaken a new G4 emergency");
        live.Thermal = false;
        check(!PowerLease.Access(live, true, true).Execute, "explicitly disabling cooling remains effective during handoff");

        // Config & RuleBook validation
        var c = new BrainConfig { Rules = [new BrainRule { Id = "热控", Metric = "cpuTemp" }] };
        check(c.DryRun && c.GameMemory && c.QosHealer && c.AntiHijack && c.MemoryShield && !c.GentleTrim && c.Spillover && c.JobGovernor
            && c.Learning && c.Daily && !c.AllowJobAssignment && c.Rules[0].DryRun && RuleBook.Validate(c) == null,
            "v4 simulation defaults, irreversible trim disabled, job membership opt-in");
        c.Rules[0].Release = c.Rules[0].Threshold;
        check(RuleBook.Validate(c) != null, "strict hysteresis");
        c.Rules[0] = new BrainRule { Id = "frame", Metric = "low", Threshold = 100, Release = 130 };
        check(RuleBook.Validate(c) == null, "low FPS threshold direction");
        c.Rules[0] = new BrainRule { Id = "stut", Metric = "phiStutter", Threshold = 0.2, Release = 0.05 };
        check(RuleBook.Validate(c) == null, "phiStutter metric validation");
        c.Whitelist = [@"C:\Games\cs2.exe"];
        check(RuleBook.Validate(c) != null, "exemption cannot be a path");

        // PriorityRank ordering & IoPriority=1 safety invariants
        check(JobSafety.PriorityRank(0x40) < JobSafety.PriorityRank(0x4000)
            && JobSafety.PriorityRank(0x4000) < JobSafety.PriorityRank(0x20)
            && JobSafety.PriorityRank(0x20) < JobSafety.PriorityRank(0x8000)
            && JobSafety.PriorityRank(0x8000) < JobSafety.PriorityRank(0x80),
            "PriorityRank orders IDLE < BELOW_NORMAL < NORMAL < ABOVE_NORMAL < HIGH");
        check(JobNative.YieldedIo == 1, "soft E-core packing uses IoPriority=1 Low (never 0 VeryLow)");

        // Anti-cheat, game, and companion protection
        check(!JobSafety.AllowedImage(@"X:\Games\python.exe") && !JobSafety.AllowedImage(@"C:\Windows\System32\svchost.exe")
            && JobSafety.IsCompanion("audiodg.exe") && JobSafety.IsCompanion("DeskAudio.exe")
            && JobSafety.IsCompanion("SteelSeriesSonar.exe") && JobSafety.IsCompanion("uniproxy.exe")
            && JobSafety.IsAntiCheatOrSystem("ACE-Guard.exe") && JobSafety.IsAntiCheatOrSystem("EasyAntiCheat_EOS.exe")
            && SceneClassifier.Game("cs2.exe") && SceneClassifier.Game("VALORANT-Win64-Shipping.exe"),
            "game / anti-cheat / companion exclusion");

        // L1 Behavioral Day-0 game detection
        check(WorkloadClassifier.ClassifyBehavioralGame("Day0Game.exe", false, false, true, 60, false, false, 30, out var wc)
            && wc == WorkloadClass.HeavyGame, "Day-0 behavioral >=24 FPS GPU>=25% -> HeavyGame");
        check(WorkloadClassifier.ClassifyBehavioralGame("FastArena.exe", false, false, true, 165, true, false, 40, out wc)
            && wc == WorkloadClass.Competitive, "Day-0 behavioral >=120 FPS -> Competitive");
        check(!WorkloadClassifier.ClassifyBehavioralGame("chrome.exe", false, false, true, 144, true, false, 50, out _)
            && !WorkloadClassifier.ClassifyBehavioralGame("Code.exe", false, false, true, 60, true, false, 30, out _),
            "browsers and IDEs excluded from Day-0 game detection");

        // L4 Joseph-form Kalman + CUSUM
        var kf = new CommitKalman();
        kf.Update(50, 64, 0);
        for (int i = 1; i <= 10; i++) kf.Update(50 + i * 1.5, 64, i * 1000L);
        check(kf.VelocityPctPerSec is > 1.0 and < 2.0 && kf.ForecastTo95Sec is > 0 and < 35,
            "Kalman tracks steady +1.5%/s commit ramp and forecasts T95");
        var kfBurst = new CommitKalman();
        kfBurst.Update(50, 64, 0);
        int openedCount = 0;
        for (int i = 1; i <= 6; i++)
        {
            kfBurst.Update(50 + i * 4.0, 64, i * 1000L);
            if (kfBurst.AlertJustOpened) openedCount++;
        }
        check(kfBurst.AlertActive && openedCount == 1, "CUSUM opens exactly once on leak burst (de-duplicated)");
        kfBurst.Update(30, 128, 7000);
        check(kfBurst.VelocityPctPerSec == 0 && !kfBurst.AlertActive, "CommitLimit jump resets Kalman velocity and CUSUM");

        // L4 Disk freshness gate (single-disk NaN allowed, idle Ops==0 with NaN latency allowed, both-NaN & stale gen rejected)
        var shield = new MemoryShield();
        long qpc = Stopwatch.GetTimestamp(), freq = Stopwatch.Frequency;
        check(!shield.ObserveDiskSample(1, qpc, qpc, freq, 0.05, 0, double.NaN, 10, 1.2), "disk streak 1/3");
        check(!shield.ObserveDiskSample(1, qpc, qpc, freq, 0.05, 0, double.NaN, 10, 1.2), "duplicate disk gen ignored");
        check(!shield.ObserveDiskSample(2, qpc + freq, qpc + freq, freq, 0.1, 0, double.NaN, 5, 2.0), "disk streak 2/3");
        check(shield.ObserveDiskSample(3, qpc + 2 * freq, qpc + 2 * freq, freq, 0.2, 0, double.NaN, 0, double.NaN), "disk streak 3/3 with idle NaN latency");
        check(!shield.ObserveDiskSample(4, qpc, qpc + 10 * freq, freq, 0.0, 0, double.NaN, 0, double.NaN), "stale disk sample resets streak");
        check(!shield.ObserveDiskSample(5, qpc + 3 * freq, qpc + 3 * freq, freq, 0.0, double.NaN, double.NaN, double.NaN, double.NaN), "all-NaN disk sample rejected");
        shield.ObserveDiskSample(6, qpc + 4 * freq, qpc + 4 * freq, freq, 0.1, 0, double.NaN, double.NaN, double.NaN);
        shield.ObserveDiskSample(7, qpc + 5 * freq, qpc + 5 * freq, freq, 0.1, 2, 1.0, double.NaN, double.NaN);
        check(shield.ObserveDiskSample(8, qpc + 6 * freq, qpc + 6 * freq, freq, 0.1, 1, 0.5, double.NaN, double.NaN), "single-disk host (disk2=NaN) passes 3-gen quiet gate");

        // L5 47-block disjoint Bernoulli SPRT
        var sprt = new SprtVerifier();
        sprt.Start(1, 2, 100, 500, 99, ThermalStage.Normal, 10.0, "python.exe");
        var oldLeaseBlock = new FrameBlock { BlockId = 1, ForegroundEpoch = 1, LeaseEpoch = 1, Pid = 100, Birth = 500, SwapChain = 99, FrameCount = 60, Slowest1PctMeanMs = 50.0, Evidence = FrameEvidence.Valid };
        check(sprt.Step(in oldLeaseBlock, ThermalStage.Normal) == SprtDecision.Pending && sprt.Active && sprt.Blocks == 0,
            "SPRT ignores in-flight block from older LeaseEpoch");
        var bad = new FrameBlock { BlockId = 2, ForegroundEpoch = 1, LeaseEpoch = 2, Pid = 100, Birth = 500, SwapChain = 99, FrameCount = 60, Slowest1PctMeanMs = 15.0, Evidence = FrameEvidence.Valid };
        var load = new FrameBlock { BlockId = 3, ForegroundEpoch = 1, LeaseEpoch = 2, Pid = 100, Birth = 500, SwapChain = 99, FrameCount = 2, Slowest1PctMeanMs = 500.0, Evidence = FrameEvidence.SuspectedLoading };
        check(sprt.Step(in bad, ThermalStage.Normal) == SprtDecision.Pending, "SPRT hit 1 pending");
        check(sprt.Step(in bad, ThermalStage.Normal) == SprtDecision.Pending && sprt.Blocks == 1, "SPRT duplicate BlockId ignored");
        check(sprt.Step(in load, ThermalStage.Normal) == SprtDecision.Pending && sprt.Blocks == 1, "SPRT ignores loading screen block");
        bad.BlockId = 4;
        check(sprt.Step(in bad, ThermalStage.Normal) == SprtDecision.Pending, "SPRT hit 2 pending");
        bad.BlockId = 5;
        check(sprt.Step(in bad, ThermalStage.Normal) == SprtDecision.Regressed, "SPRT 3 hits trip UpperA");

        sprt.Start(1, 2, 100, 500, 99, ThermalStage.Normal, 10.0, "python.exe");
        var good = new FrameBlock { ForegroundEpoch = 1, LeaseEpoch = 2, Pid = 100, Birth = 500, SwapChain = 99, FrameCount = 60, Slowest1PctMeanMs = 10.2, Evidence = FrameEvidence.Valid };
        SprtDecision d = SprtDecision.Pending;
        for (int b = 1; b <= 15 && d == SprtDecision.Pending; b++) { good.BlockId = b; d = sprt.Step(in good, ThermalStage.Normal); }
        check(d == SprtDecision.Accepted, "SPRT 10 clean blocks accept LowerB");

        check(JobGovernor.ReadyState(true,false,1000,1500)==JobGovernor.Readiness.Pending &&
            JobGovernor.ReadyState(true,false,1500,1500)==JobGovernor.Readiness.Failed &&
            JobGovernor.ReadyState(true,true,1001,1500)==JobGovernor.Readiness.Ready &&
            JobGovernor.ReadyState(false,true,1010,1500)==JobGovernor.Readiness.Failed,
            "nonblocking job keeper handshake fails closed on timeout and death");

        // Regression checks for Win11 focus, pressure gating, batch eligibility and terminal evidence.
        var fg = new ForegroundPlane { Hwnd = 100, Pid = 42, ProcessBirth = 1000, ForegroundEpoch = 3 };
        check(ForegroundHook.Changed(default, 100, 42, false), "empty foreground plane must be seeded");
        check(ForegroundHook.Changed(fg, 200, 43, false), "lost event / dead target repaired");
        check(ForegroundHook.Changed(fg, 200, 42, false), "same PID new window advances epoch");
        check(ForegroundHook.Changed(fg, 100, 42, false, 2000), "PID reuse detected by creation time");
        check(!ForegroundHook.Changed(fg, 100, 42, false, 1000), "stable focus does not churn epochs");
        check(ForegroundHook.Changed(fg, 100, 42, true), "own-window interaction is distinct");
        check(ForegroundHook.Changed(fg, 0, 0, false), "empty foreground never reuses prior PID");

        check(JobSafety.IsAntiCheatOrSystem("OWNeacClient.exe") && !SceneClassifier.Game("OWNeacClient.exe"), "OW companion hands-off without game classification");
        foreach (var exe in new[] { "SampleProxy.exe", "Athena.exe", "wetype_server.exe", "SteelSeriesGGEZ.exe", "QQ.exe", "ArmouryCrate.exe" })
            check(JobSafety.IsCompanion(exe) && JobSafety.Protected(exe), "companion hands-off " + exe);
        check(!JobSafety.Protected("python.exe") && JobSafety.IsShell("DesktopMgr64.exe"), "explicit helper names do not block worker classification");
        var policy = new MemoryShield();
        bool stayedOff = true;
        for (long ms = 0; ms < 300000; ms += 1000) stayedOff &= !policy.Pressure(11.3, 76, ms);
        check(stayedOff, "ample memory never grants cold process leases");
        for (long ms = 300000; ms < 305000; ms += 1000) stayedOff &= !policy.Pressure(3.5, 76, ms);
        check(stayedOff && policy.Pressure(3.5, 76, 305000), "five seconds of physical pressure required");
        bool held = true;
        for (long ms = 306000; ms < 321000; ms += 1000) held &= policy.Pressure(8, 65, ms);
        check(held && !policy.Pressure(8, 65, 321000), "shield releases after stable relief");
        check(!policy.Pressure(double.NaN, 95, 322000), "invalid physical available memory fails closed");
        check(MemoryShield.Cold(true, .019, 0, 180000, 384L << 20) &&
            !MemoryShield.Cold(true, .019, 0, 180000, 383L << 20) &&
            !MemoryShield.Cold(true, .02, 0, 180000, 384L << 20) &&
            !MemoryShield.Cold(false, .001, 0, 180000, 384L << 20), "cold 384 MiB threshold, wake-up and missing sample");
        check(!MemoryShield.Concern(69.79, 120) && !MemoryShield.Concern(75.15, 120) &&
            MemoryShield.Concern(85, 120) && MemoryShield.Concern(95, double.NaN), "prediction vs measured pressure");
        check(MemoryShield.Describe(86, 112).Contains("可能") && MemoryShield.Describe(96, 0).Contains("已达"), "pressure text distinguishes observation and forecast");
        var jump = new CommitKalman();
        jump.Update(70, 43, 0); jump.Update(78, 43, 1000);
        check(double.IsNaN(jump.ForecastTo95Sec), "single allocation is not a sustained forecast");

        var game = new Sample { GameForeground = true, ForegroundFrames = true, FrameCount = 200, Low = 144, PCore = 26, Cpu = 20, Gpu = 80 };
        check(!HybridJobScheduler.PermitBatch(game, 1, ThermalStage.Normal, false), "no packing for low-pressure gameplay");
        game.PCore = 65;
        check(HybridJobScheduler.PermitBatch(game, .8, ThermalStage.Normal, false) &&
            !HybridJobScheduler.PermitBatch(game, .2, ThermalStage.Normal, false), "batch score changes the action under contention");
        game.PCore = 33; game.PhiStutter = .03; game.Gpu = 99;
        check(!HybridJobScheduler.PermitBatch(game, .8, ThermalStage.Normal, false), "GPU-bound game with spare P cores does not pack workers");
        game.Gpu = 60;
        check(HybridJobScheduler.PermitBatch(game, .35, ThermalStage.Normal, false), "measured stutter lowers the score threshold");
        game.IsLoadingScreen = true;
        check(!HybridJobScheduler.PermitBatch(game, 1, ThermalStage.Normal, false) && HybridJobScheduler.PermitBatch(game, .4, ThermalStage.Strong, false),
            "loading suppresses ordinary scheduling while cooling remains independent");
        game.InvalidContext = true;
        check(!HybridJobScheduler.PermitBatch(game, 1, ThermalStage.Emergency, true), "identity failure overrides all scheduling requests");
        check(WorkerBatches.Score(.9, .9, 1) > 0 && WorkerBatches.Score(3, 2.4, 4) > 0 &&
            WorkerBatches.Score(.79, .79, 1) == 0 && WorkerBatches.Score(3.2, 3.2, 4) > WorkerBatches.Score(2.8, 2.8, 4),
            "sustained single worker, smaller batch, total load floor and ranking");
        check(!WorkloadClassifier.ClassifyBehavioralGame("DesktopMgr64.exe", false, false, true, 240, true, false, 70, out _) &&
            !WorkloadClassifier.ClassifyBehavioralGame("msedgewebview2.exe", false, false, true, 240, true, false, 70, out _),
            "desktop arranger and web renderer cannot become games");
        check(!new BrainConfig { GentleTrim = true }.GentleTrim && JobNative.ShieldMemory == 3,
            "legacy trim setting cannot resurrect eviction or very-low memory priority");
        check(MemoryShield.Hold(true, true, 5000, true) && !MemoryShield.Hold(false, true, 5000, true) &&
            !MemoryShield.Hold(true, false, 5000, false) && !MemoryShield.Hold(true, true, 45000, true),
            "bounded memory hint with immediate safety and relief override");
        check(JobSafety.RendererRole("helper.exe --type=gpu-process") && JobSafety.RendererRole("--type=renderer") &&
            !JobSafety.RendererRole("compiler.exe -c main.c"), "renderer role veto is independent of the executable name");
        check(PowerCoordinator.ComputeCap(0, 400, 0) == 0, "no invented frequency cap on unknown processors");
        var topology = new TopologySnapshot(1, [
            new(47,0,0,1,false),new(33,1,0,1,false),new(90,2,1,1,false),new(31,3,1,1,false),
            new(52,4,2,1,false),new(79,5,2,1,false),new(84,6,3,1,false),new(17,7,3,1,false),
            new(88,8,4,0,false),new(12,9,5,0,false)]);
        FastTelemetryPlane loads = default;
        loads.CoreCount=10; loads.CoreLoads[0]=87; loads.CoreParked[2]=1;
        var sets=HybridJobScheduler.SelectSpillover(topology, loads, out var loadMask);
        check(loadMask==0xf0 && sets.Length==6 && sets.Contains(88u) && sets.Contains(12u) && !sets.Contains(33u),
            "P-core borrowing respects full SMT siblings, parking and non-contiguous CPU set IDs");
        check(!HybridJobScheduler.BorrowedBusy(loadMask, loads), "idle selected P cores remain eligible");
        loads.CoreLoads[7]=71;
        check(HybridJobScheduler.BorrowedBusy(loadMask, loads), "local P-core saturation retracts despite low global utilization");
        loads.CoreLoads[4]=50;
        check(HybridJobScheduler.SelectSpillover(topology, loads, out _).Length==0, "no borrowing if no fully idle physical core");
        var mix = HybridJobScheduler.Tally([
            new() { Kind=LeaseKind.MemoryShield, OwnedMask=JobChange.Memory },
            new() { Kind=LeaseKind.AntiHijack, OwnedMask=JobChange.Priority },
            new() { Kind=LeaseKind.Packing, OwnedMask=JobChange.Priority },
            new() { Kind=LeaseKind.Packing, OwnedMask=JobChange.CpuSets, Releasing=true }]);
        check(mix.Active==3 && mix.Memory==1 && mix.Packing==1 && mix.Anti==1 && mix.Pending==1, "active leases split independently from restoration backlog");
        check(HybridJobScheduler.PossibleCap(240, 60, 16.66, 16.8) && !HybridJobScheduler.PossibleCap(240, 60, 16.66, 36), "fixed frame-rate transition vs real spikes");

        foreach (string which in new[] { "epoch", "pid", "birth", "chain", "thermal", "lease", "cap" })
        {
            sprt.Start(1,2,100,500,99,ThermalStage.Normal,10,"batch.exe");
            for (int i=1;i<=5;i++) { good.BlockId=i; sprt.Step(in good,ThermalStage.Normal); }
            var next=good; next.BlockId++;
            if (which=="epoch") next.ForegroundEpoch++;
            if (which=="pid") next.Pid++;
            if (which=="birth") next.Birth++;
            if (which=="chain") next.SwapChain++;
            if (which=="lease") next.LeaseEpoch++;
            if (which=="cap") next.Evidence=FrameEvidence.FrameCapTransition;
            var stage=which=="thermal"?ThermalStage.Mild:ThermalStage.Normal;
            check(sprt.Step(in next,stage)==SprtDecision.Interrupted && sprt.Blocks==5 && !sprt.Active &&
                sprt.LogLambda < 0 && sprt.Interruption.Length>0 && sprt.TargetExe=="batch.exe", "SPRT keeps interrupted evidence " + which);
        }
        sprt.Start(1,2,100,500,99,ThermalStage.Normal,10,"batch.exe");
        for (int i=1;i<=47;i++) { good.BlockId=i; good.Slowest1PctMeanMs=i%7==4 ? 20 : 10; d=sprt.Step(in good,ThermalStage.Normal); }
        check(d==SprtDecision.Inconclusive && sprt.Blocks==47 && sprt.Interruption=="", "true 47-block inconclusive distinct from interruption");

        // Preserved ClosedLoopVerifier checks
        s = new Sample { ForegroundFrames = true, ForegroundPid = 12, Low = 200 };
        var v = new ClosedLoopVerifier(0, s, 1000);
        s.Low = 169;
        check(!v.Check(9000, s, 1000, out _, out _, out _), "no premature comparison");
        check(v.Check(10000, s, 2000, out _, out bool wrongPid, out _) && !wrongPid, "PID reuse invalidates comparison");
        check(v.Check(15000, s, 1000, out int at, out bool lost, out _) && at == 15 && lost, "same-app >15% regression veto");
        s.ForegroundFrames = false;
        check(v.Check(30000, s, 1000, out _, out bool desktop, out _) && !desktop && v.Done, "exclude compositor samples");
    }
}
