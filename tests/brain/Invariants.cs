#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;

namespace Pulse;

internal static partial class Test
{
    sealed class FakePower : IHeatPlans
    {
        public HeatPlan ActivePlan = HeatPlan.Balanced;
        public int Changes;
        public bool Refuse, Custom;
        public HeatPlan Active() => ActivePlan;
        public bool Recognized(HeatPlan plan) => !Custom;
        public bool Change(HeatPlan from, HeatPlan to)
        {
            if (ActivePlan != from || Refuse) return false;
            Changes++;
            ActivePlan = to;
            return true;
        }
    }

    sealed class FakeSchemeAccess : IPowerSchemeAccess
    {
        public Guid Scheme = new("db118014-809d-4849-9caa-91b2803d14d4");
        public readonly Dictionary<Guid, uint> Values = new();
        public int Applies, Writes;
        public bool FailWrite;
        public uint RefE = 4300, RefP = 5600;
        public Guid ActiveScheme() => Scheme;
        public bool ReadAcValue(Guid scheme, Guid setting, out uint value) => Values.TryGetValue(setting, out value);
        public bool WriteAcValue(Guid scheme, Guid setting, uint value) { Writes++; if (FailWrite) return false; Values[setting] = value; return true; }
        public bool ApplyActiveScheme(Guid scheme) { Applies++; return scheme == Scheme; }
        public uint RefMaxMHz(bool pCore) => pCore ? RefP : RefE;
    }

    static int CheckAll()
    {
        string folder = Session(Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        Console.WriteLine("Pulse 4 deterministic and local dry tests");
        BrainChecks.Run(Check);
        AdaptiveChecks(folder);
        CompetitionChecks(folder);
        ChargeInventoryChecks();
        CommitAccountChecks();
        GameMemoryChecks();
        var original = new WindowsHeatPlans().Active();
        Console.WriteLine("Power plan, read only: " + original);
        Console.WriteLine("Known baseline / cool profiles verified: " + WindowsHeatPlans.Matches(HeatPlan.Balanced) + " / " + WindowsHeatPlans.Matches(HeatPlan.Cool));

        // Legacy PowerLease compatibility checks
        var p = new FakePower();
        var audit = new BrainAudit(folder);
        var heat = new ThermalPolicy();
        var s = new Sample { Cpu = 30, CpuSource = "HWiNFO · DTS" };
        const long utc = 1770000000000;
        void Feed(int n, double c, PowerLease lease, bool execute = true)
        {
            long now = n * 1000L;
            s.CpuStamp = utc + now; s.CpuTemp = c;
            heat.Step(s, now, s.CpuStamp, false);
            lease.Tick(heat, now, execute, false);
        }
        using (var lease = new PowerLease(folder, p, audit))
        {
            Feed(0, 52, lease);
            for (int i = 1; i <= 5; i++) Feed(i, 85, lease);
            Check(p.Active() == HeatPlan.Moderate && lease.Owned && p.Changes == 1, "simulated G2 lease");
            Feed(6, 94, lease);
            Check(p.Active() == HeatPlan.Cool && p.Changes == 2, "simulated G2->G4");
        }
        heat = new ThermalPolicy();
        using (var lease = new PowerLease(folder, p, audit))
        {
            Feed(7, 70, lease);
            Check(lease.Owned && heat.Stage == ThermalStage.Emergency && heat.Extended, "recover hot synthetic plan, no blind boost");
            for (int i = 8; i <= 907; i++) Feed(i, 67, lease);
            Check(!lease.Owned && p.Active() == HeatPlan.Balanced && p.Changes == 3, "simulated restore after cool");
            Feed(908, 98, lease);
            p.ActivePlan = HeatPlan.External;
            Feed(909, 98, lease);
            Check(!lease.Owned && p.Active() == HeatPlan.External && p.Changes == 4, "manual external selection preserved");
            p.ActivePlan = HeatPlan.Balanced;
            Feed(910, 99, lease);
            Check(p.Changes == 4, "manual override sticky until user re-enables");
        }

        // PowerCoordinator unified 7-slot + PROCFREQMAX==0 sentinel + RecoverFromWal checks
        string pcDir = Path.Combine(folder, "coord");
        Directory.CreateDirectory(pcDir);
        var fakeScheme = new FakeSchemeAccess();
        fakeScheme.Values[WindowsPowerSchemeAccess.SlotGuids[0]] = 0; // Unlimited E sentinel
        fakeScheme.Values[WindowsPowerSchemeAccess.SlotGuids[1]] = 0; // Unlimited P sentinel
        fakeScheme.Values[WindowsPowerSchemeAccess.SlotGuids[2]] = 2; // Boost enabled
        fakeScheme.Values[WindowsPowerSchemeAccess.SlotGuids[3]] = 10;
        fakeScheme.Values[WindowsPowerSchemeAccess.SlotGuids[4]] = 10;
        fakeScheme.Values[WindowsPowerSchemeAccess.SlotGuids[5]] = 1;
        fakeScheme.Values[WindowsPowerSchemeAccess.SlotGuids[6]] = 30;
        var pcHeat = new ThermalPolicy();
        using (var coord = new PowerCoordinator(pcDir, fakeScheme, audit))
        {
            s.CpuStamp = utc; s.CpuTemp = 50;
            pcHeat.Step(s, 0, s.CpuStamp, false);
            coord.Tick(pcHeat, wantWin10Overlay: true, 0, execute: true, useEvents: false, holdForHandoff: false);
            Check(fakeScheme.Values[WindowsPowerSchemeAccess.SlotGuids[3]] == 100
                && fakeScheme.Values[WindowsPowerSchemeAccess.SlotGuids[0]] == 0, "Win10 overlay applies in G0 while preserving 0 sentinel");
            s.CpuStamp = utc + 1000; s.CpuTemp = 80;
            pcHeat.Step(s, 1000, s.CpuStamp, false);
            coord.Tick(pcHeat, wantWin10Overlay: true, 1000, execute: true, useEvents: false, holdForHandoff: false);
            Check(fakeScheme.Values[WindowsPowerSchemeAccess.SlotGuids[0]] == 4100
                && fakeScheme.Values[WindowsPowerSchemeAccess.SlotGuids[1]] == 5400
                && fakeScheme.Values[WindowsPowerSchemeAccess.SlotGuids[3]] == 10,
                "G1 steps down from RefMaxMHz on 0 sentinel and suppresses Win10 overlay");
            s.CpuStamp = utc + 2000; s.CpuTemp = 94;
            pcHeat.Step(s, 2000, s.CpuStamp, false);
            coord.Tick(pcHeat, wantWin10Overlay: true, 2000, execute: true, useEvents: false, holdForHandoff: false);
            Check(fakeScheme.Values[WindowsPowerSchemeAccess.SlotGuids[2]] == 0, "G4 disables PERFBOOSTMODE");
        }
        Check(PowerCoordinator.VerifyHeatHandoff(pcDir, fakeScheme) == 32, "VerifyHeatHandoff returns 32 during active owned G4");
        var emptyScheme = new FakeSchemeAccess { Scheme = Guid.Empty };
        Check(PowerCoordinator.VerifyHeatHandoff(pcDir, emptyScheme) == 33, "VerifyHeatHandoff fails closed (33) on unreadable active scheme");
        // RecoverFromWal must preserve persistedStage=4 and never downgrade or reopen boost on G4->G1 bounce
        var recHeat = new ThermalPolicy();
        using (var coord = new PowerCoordinator(pcDir, fakeScheme, audit))
        {
            coord.RecoverFromWal(recHeat, 3000);
            Check(recHeat.Stage == ThermalStage.Emergency && fakeScheme.Values[WindowsPowerSchemeAccess.SlotGuids[2]] == 0,
                "RecoverFromWal re-adopts persisted G4 and never re-enables boost early");
            // Simulate policy bouncing down to Mild (G1) without releasing G4: RecheckCooling must restore G4.
            recHeat.Recover(1, 4000);
            s.CpuStamp = utc + 4000; s.CpuTemp = 80;
            recHeat.Step(s, 4000, s.CpuStamp, false);
            coord.Tick(recHeat, true, 4000, true, false, false);
            Check(recHeat.Stage == ThermalStage.Emergency && fakeScheme.Values[WindowsPowerSchemeAccess.SlotGuids[2]] == 0,
                "RecheckCooling blocks G4->G1 premature boost reopen");
        }
        // Dispose() releases Win10 overlay slots [3..6] cleanly in G0 without leaving exit code 34
        string ovDir = Path.Combine(folder, "coord-ov");
        Directory.CreateDirectory(ovDir);
        var ov = new FakeSchemeAccess();
        ov.Values[WindowsPowerSchemeAccess.SlotGuids[0]] = 3800;
        ov.Values[WindowsPowerSchemeAccess.SlotGuids[1]] = 4500;
        ov.Values[WindowsPowerSchemeAccess.SlotGuids[2]] = 1;
        ov.Values[WindowsPowerSchemeAccess.SlotGuids[3]] = 10;
        ov.Values[WindowsPowerSchemeAccess.SlotGuids[4]] = 10;
        ov.Values[WindowsPowerSchemeAccess.SlotGuids[5]] = 1;
        ov.Values[WindowsPowerSchemeAccess.SlotGuids[6]] = 30;
        var ovHeat = new ThermalPolicy();
        using (var coord = new PowerCoordinator(ovDir, ov, audit))
        {
            s.CpuStamp = utc; s.CpuTemp = 50;
            ovHeat.Step(s, 0, s.CpuStamp, false);
            coord.Tick(ovHeat, true, 0, true, false, false);
            Check(ov.Values[WindowsPowerSchemeAccess.SlotGuids[3]] == 100, "Win10 overlay active before Dispose");
        }
        Check(ov.Values[WindowsPowerSchemeAccess.SlotGuids[3]] == 10 && PowerCoordinator.VerifyHeatHandoff(ovDir, ov) == 0,
            "Dispose restores Win10 overlay slots cleanly (exit 0)");
        // ReapplyPending=1 with OwnedMask=0 still executes ApplyActiveScheme on RecoverFromWal
        string raDir = Path.Combine(folder, "coord-ra");
        Directory.CreateDirectory(raDir);
        var raStore = new PowerOverlayStore(raDir);
        var raScheme = new FakeSchemeAccess();
        raStore.Save(new PowerOverlayState { SchemeGuid = raScheme.Scheme, ReapplyPending = 1, OwnedMask = 0, SupportedMask = 1 });
        using (var coord = new PowerCoordinator(raDir, raScheme, audit))
        {
            coord.RecoverFromWal(new ThermalPolicy(), 0);
            Check(raScheme.Applies == 1 && PowerCoordinator.VerifyHeatHandoff(raDir, raScheme) == 0,
                "RecoverFromWal replays ApplyActiveScheme when ReapplyPending=1 and OwnedMask=0");
        }
        // nextRetry 15s backoff stops write thrashing on failed write, AND G0->G1 failure must NOT falsely own thermal (exit 0)
        string rtDir = Path.Combine(folder, "coord-rt");
        Directory.CreateDirectory(rtDir);
        var rt = new FakeSchemeAccess { FailWrite = true };
        rt.Values[WindowsPowerSchemeAccess.SlotGuids[0]] = 3800;
        rt.Values[WindowsPowerSchemeAccess.SlotGuids[1]] = 4500;
        rt.Values[WindowsPowerSchemeAccess.SlotGuids[2]] = 1;
        var rtHeat = new ThermalPolicy();
        using (var coord = new PowerCoordinator(rtDir, rt, audit))
        {
            s.CpuStamp = utc; s.CpuTemp = 80;
            rtHeat.Step(s, 0, s.CpuStamp, false);
            coord.Tick(rtHeat, false, 0, true, false, false);
            int w1 = rt.Writes;
            coord.Tick(rtHeat, false, 5000, true, false, false);
            Check(w1 > 0 && rt.Writes == w1 && coord.Warning, "PowerCoordinator nextRetry 15s backoff suppresses write spam");
            Check(PowerCoordinator.VerifyHeatHandoff(rtDir, rt) == 0, "G0->G1 zero-write failure does not falsely claim thermal ownership");
        }
        // G4->G0 release failure must preserve G4 ownership (VerifyHeatHandoff == 32)
        string g4Dir = Path.Combine(folder, "coord-g4fail");
        Directory.CreateDirectory(g4Dir);
        var g4s = new FakeSchemeAccess();
        g4s.Values[WindowsPowerSchemeAccess.SlotGuids[0]] = 3800;
        g4s.Values[WindowsPowerSchemeAccess.SlotGuids[1]] = 4500;
        g4s.Values[WindowsPowerSchemeAccess.SlotGuids[2]] = 1;
        var g4h = new ThermalPolicy();
        using (var coord = new PowerCoordinator(g4Dir, g4s, audit))
        {
            s.CpuStamp = utc; s.CpuTemp = 94;
            g4h.Step(s, 0, s.CpuStamp, false);
            coord.Tick(g4h, false, 0, true, false, false);
            for (int sec = 1; sec <= 180; sec++)
            {
                s.CpuStamp = utc + sec * 1000L; s.CpuTemp = 70;
                g4h.Step(s, sec * 1000L, s.CpuStamp, false);
            }
            g4s.FailWrite = true;
            coord.Tick(g4h, false, 180000, true, false, false);
            Check(g4h.ReleasedFrom == 4 && coord.Warning && PowerCoordinator.VerifyHeatHandoff(g4Dir, g4s) == 32,
                "G4->G0 FailWrite preserves persisted G4 thermal ownership (exit 32)");
        }

        // Non-zero baseline cap never raises above baseline
        string pcDir2 = Path.Combine(folder, "coord-nz");
        Directory.CreateDirectory(pcDir2);
        var nz = new FakeSchemeAccess();
        nz.Values[WindowsPowerSchemeAccess.SlotGuids[0]] = 3800;
        nz.Values[WindowsPowerSchemeAccess.SlotGuids[1]] = 4500;
        nz.Values[WindowsPowerSchemeAccess.SlotGuids[2]] = 1;
        var nzHeat = new ThermalPolicy();
        using (var coord = new PowerCoordinator(pcDir2, nz, audit))
        {
            s.CpuStamp = utc; s.CpuTemp = 80;
            nzHeat.Step(s, 0, s.CpuStamp, false);
            coord.Tick(nzHeat, false, 0, true, false, false);
            Check(nz.Values[WindowsPowerSchemeAccess.SlotGuids[0]] == 3600
                && nz.Values[WindowsPowerSchemeAccess.SlotGuids[1]] == 4300, "non-zero baseline lowered safely (3800->3600, 4500->4300)");
        }

        // RuleBook checks
        var r = new BrainRule { Id = "测评", Metric = "dpc", Threshold = 3, Release = 1, Seconds = 3, ReleaseSeconds = 5, Action = "yield", DryRun = false };
        var c = new BrainConfig { Rules = [r], DryRun = false };
        var rules = new RuleBook(audit);
        s.Dpc = 4;
        for (int i = 0; i < 3; i++) rules.Step(s, c, i * 1000, false);
        Check(!rules.YieldRequested, "rule sustained trigger before time");
        rules.Step(s, c, 3000, false);
        Check(rules.YieldRequested, "sustained trigger");
        s.Dpc = 2;
        rules.Step(s, c, 4000, false);
        Check(rules.YieldRequested, "Schmitt deadband");
        s.Dpc = .9;
        for (int i = 5; i < 10; i++) rules.Step(s, c, i * 1000, false);
        Check(rules.YieldRequested, "retention before release");
        rules.Step(s, c, 10000, false);
        Check(!rules.YieldRequested, "timed rollback");
        s.Dpc = 5;
        c.DryRun = true;
        for (int i = 11; i < 16; i++) rules.Step(s, c, i * 1000, false);
        Check(!rules.YieldRequested && rules.Matched == 1, "global sandbox supersedes rule live flag");
        c.DryRun = false; r.DryRun = true;
        for (int i = 16; i < 21; i++) rules.Step(s, c, i * 1000, false);
        Check(!rules.YieldRequested && rules.Matched == 1, "per-rule sandbox supersedes live mode");
        s.Dpc = double.NaN;
        rules.Step(s, c, 21000, false);
        Check(!rules.YieldRequested && rules.Matched == 0, "NaN invalidates rule");

        // PressureWatch ranking
        var watcher = new PressureWatch();
        var rows = new Dictionary<int, JobRecord>();
        for (int i = 0; i < 5; i++) rows.Add(i, new JobRecord(i, 3 + i, "proc" + i + ".exe"));
        s.Pool = 1000;
        for (int i = 0; i < 11; i++)
        {
            for (int j = 0; j < 5; j++) { rows[j].HandleCount += j; rows[j].PrivateBytes += j * 1024 * 1024; }
            if (i == 10) s.Pool += 500;
            watcher.Update(s, i * 30000, rows);
        }
        Check(s.GrowthTop.Contains("proc4.exe") && s.GrowthTop.Contains("proc2.exe") && !s.GrowthTop.Contains("proc1.exe"), "five-minute growth ranks top 3");

        // Audit ring + logging switch
        var old = audit.History();
        var disk = new BrainAudit(folder);
        Check(old.Length == disk.History().Length && old.Length > 0, "bounded JSONL reload");
        for (int i = 0; i < 200; i++) audit.Add("r" + i, "action", "ok", true, ["decision"]);
        Check(audit.History().Length == 100 && audit.History()[0].Rule == "r199" && audit.History()[99].Rule == "r100", "100-entry decision ring");
        audit.Logging = false;
        audit.Add("hidden", "action", "ok", false, []);
        Check(new BrainAudit(folder).History()[0].Rule == "r199", "hardware logging switch suppresses decisions");

        // Graduated SPRT trip cooldown -> 24h quarantine
        var quarantine = new AutoQuarantine(folder);
        Check(!quarantine.RecordSprtTrip("testworker.exe") && quarantine.Contains("testworker.exe") && !quarantine.IsQuarantined24h("testworker.exe"),
            "1st SPRT trip enters 5-min cooldown (not 24h quarantine)");
        Check(quarantine.RecordSprtTrip("testworker.exe") && quarantine.IsQuarantined24h("testworker.exe"),
            "2nd SPRT trip escalates to 24h persisted quarantine");
        Check(new AutoQuarantine(folder).Contains("TESTWORKER.EXE"), "persisted 24 h quarantine");

        // LeaseStore v3 (0x504C5303) + HealedInstances + SchemaUnknown (37)
        var ls = new LeaseStore(folder);
        var healed = new HashSet<(int, long)> { (4242, 999999) };
        Check(ls.Save([], healed), "empty v3 WAL saved with HealedInstances");
        var loaded = new List<JobLease>();
        var loadedHealed = new HashSet<(int, long)>();
        Check(ls.Load(loaded, loadedHealed) && loaded.Count == 0 && loadedHealed.Contains((4242, 999999)),
            "v3 WAL restores HealedInstances ledger");
        // Tamper -> Blocked
        string wal = Path.Combine(folder, "smart-leases.wal");
        var data = File.ReadAllBytes(wal); data[data.Length / 2] ^= 0x20; File.WriteAllBytes(wal, data);
        Check(!ls.Load([]) && ls.Blocked && !ls.Save([]), "altered v3 WAL blocks new writes");
        // Unknown magic -> exit code 37
        string unknownDir = Path.Combine(folder, "unk");
        Directory.CreateDirectory(unknownDir);
        BrainFile.Replace(Path.Combine(unknownDir, "smart-leases.wal"), [0x02, 0x53, 0x4C, 0x50, 0, 0, 0, 0], true);
        Check(BrainEngine.VerifyReleased(unknownDir) == 37, "unknown LeaseStore magic returns exit code 37");

        // GovernorStore (0x474F5603) roundtrip + ClearAndDisable(hJob==0) preserves crash MayBeCapped=true
        string govDir = Path.Combine(folder, "gov");
        Directory.CreateDirectory(govDir);
        var gs = new GovernorStore(govDir);
        var gEntries = new List<GovernorEntry> { new() { Pid = 1, Birth = 1, Path = @"C:\Temp\x.exe", State = GovernorEntryState.Assigned, MayBeCapped = false } };
        Check(gs.Save(gEntries) && gs.Load(gEntries) && gEntries.Count == 1 && !gEntries[0].MayBeCapped, "governor.wal roundtrip");
        Check(gs.VerifyReleased() == 0, "uncapped governor entry verifies clean (exit 0)");
        // Crash recovery invariant: hJob==0 must NEVER erase MayBeCapped=true on a live process (VerifyReleased == 35)
        string govCrashDir = Path.Combine(folder, "gov-crash");
        Directory.CreateDirectory(govCrashDir);
        JobSafety.ReadCreationTime(Environment.ProcessId, out long selfBirth);
        var gsCrash = new GovernorStore(govCrashDir);
        gsCrash.Save([new GovernorEntry { Pid = Environment.ProcessId, Birth = selfBirth, Path = Environment.ProcessPath!, State = GovernorEntryState.Assigned, MayBeCapped = true }]);
        using (var govRestart = new JobGovernor(govCrashDir, audit))
        {
            govRestart.ClearAndDisable("startup release without live hJob");
        }
        Check(new GovernorStore(govCrashDir).VerifyReleased() == 35,
            "JobGovernor ClearAndDisable with hJob==0 preserves crash MayBeCapped=true (exit 35)");

        // P1-12: PI controller back-calculation anti-windup recovers smoothly from lower saturation (35%) instead of locking at 65
        double piI = 0.0, piB = 100.0;
        for (int k = 0; k < 10; k++) piB = JobGovernor.ComputePiStep(0.80, ref piI);
        bool saturatedAtFloor = piB == 35.0 && piI < 65.0;
        for (int k = 0; k < 5; k++) piB = JobGovernor.ComputePiStep(0.02, ref piI);
        Check(saturatedAtFloor && piB > 35.0 && piI < 65.0,
            "JobGovernor PI anti-windup avoids integral lockup at 65 after lower saturation");

        // Daily scene (reason=="") preserves MemoryShield lease (does NOT kill it like Packing)
        string msDir = Path.Combine(folder, "ms-daily");
        Directory.CreateDirectory(msDir);
        using (var msSched = new HybridJobScheduler(msDir, audit))
        {
            var msLease = new JobLease
            {
                Pid = Environment.ProcessId + 99999, Birth = 12345, Path = @"C:\Temp\cold.exe", Name = "cold.exe",
                Kind = LeaseKind.MemoryShield, OwnedMask = JobChange.Memory, PendingMask = JobChange.None,
                OriginalMemory = 5, PreviousMemory = 1, IntendedMemory = 1, PreviousAppliedMask = JobChange.Memory
            };
            msSched.ActiveLeases.Add(msLease);
            using var dummyBook = new ProcessBook();
            var msSample = new Sample { ForegroundPid = SceneClassifier.Foreground(), Locked = false, Scene = "Daily" };
            dummyBook.Update(msSample, 0);
            // Pass scan=false to isolate the noPacking split without mutating the dummy PID
            msSched.Tick(msSample, dummyBook, 1000, new BrainConfig { DryRun = false }, "", simulate: false, scan: false, paused: false,
                ThermalStage.Normal, 1, 0, 1, null);
            Check(msSched.Count == 1 && msSched.ActiveLeases[0].Kind == LeaseKind.MemoryShield,
                "Daily scene (reason==\"\") preserves MemoryShield lease");
        }

        // Transient ForegroundPid == 0 (!ForegroundKnown) preserves MemoryShield while releasing Packing
        string fgDir = Path.Combine(folder, "ms-fg-unknown");
        Directory.CreateDirectory(fgDir);
        using (var fgSched = new HybridJobScheduler(fgDir, audit))
        {
            var msLease = new JobLease
            {
                Pid = Environment.ProcessId + 99999, Birth = 12345, Path = @"C:\Temp\cold.exe", Name = "cold.exe",
                Kind = LeaseKind.MemoryShield, OwnedMask = JobChange.Memory, PendingMask = JobChange.None,
                OriginalMemory = 5, PreviousMemory = 1, IntendedMemory = 1, PreviousAppliedMask = JobChange.Memory
            };
            var packLease = new JobLease
            {
                Pid = Environment.ProcessId + 99998, Birth = 12346, Path = @"C:\Temp\worker.exe", Name = "worker.exe",
                Kind = LeaseKind.Packing, OwnedMask = JobChange.Priority, PendingMask = JobChange.None,
                OriginalPriority = JobNative.Normal, PreviousPriority = JobNative.BelowNormal, IntendedPriority = JobNative.BelowNormal,
                PreviousAppliedMask = JobChange.Priority
            };
            fgSched.ActiveLeases.Add(msLease);
            fgSched.ActiveLeases.Add(packLease);
            using var dummyBook = new ProcessBook();
            var fgSample = new Sample { ForegroundPid = 0, Locked = false, Scene = "Daily" };
            dummyBook.Update(fgSample, 0);
            Check(dummyBook.Ready && !dummyBook.ForegroundKnown, "transient ForegroundPid==0 yields Ready && !ForegroundKnown");
            fgSched.Tick(fgSample, dummyBook, 1000, new BrainConfig { DryRun = false }, "test", simulate: false, scan: false, paused: false,
                ThermalStage.Normal, 1, 0, 0, null);
            Check(fgSched.Count == 1 && fgSched.ActiveLeases[0].Kind == LeaseKind.MemoryShield,
                "transient !ForegroundKnown preserves MemoryShield and releases Packing");
        }

        // SPRT backlog flush test: pre-lease stale blocks on SeqLockBus do not kill new SPRT session
        string spDir = Path.Combine(folder, "sprt-bus");
        Directory.CreateDirectory(spDir);
        var spBus = new SeqLockBus();
        spBus.NextForegroundEpoch();
        using (var spSched = new HybridJobScheduler(spDir, audit))
        {
            spSched.AttachBus(spBus);
            spBus.PublishFrameBlock(new FrameBlock { BlockId = 1, ForegroundEpoch = 1, LeaseEpoch = 1, Pid = 100, Birth = 500, SwapChain = 99, FrameCount = 60, Slowest1PctMeanMs = 80.0, Evidence = FrameEvidence.Valid });
            spSched.DrainSprtBlocks(ThermalStage.Normal);
            spSched.Sprt.Start(1, spSched.LeaseEpoch, 100, 500, 99, ThermalStage.Normal, 10.0, "python.exe");
            spSched.DrainSprtBlocks(ThermalStage.Normal);
            Check(spSched.Sprt.Active && spSched.Sprt.Blocks == 0, "inactive DrainSprtBlocks clears stale pre-lease backlog");
            spBus.PublishFrameBlock(new FrameBlock { BlockId = 2, ForegroundEpoch = 1, LeaseEpoch = spSched.LeaseEpoch, Pid = 100, Birth = 500, SwapChain = 99, FrameCount = 60, Slowest1PctMeanMs = 10.1, Evidence = FrameEvidence.Valid });
            spSched.DrainSprtBlocks(ThermalStage.Normal);
            Check(spSched.Sprt.Active && spSched.Sprt.Blocks == 1 && spSched.Sprt.LogLambda < 0,
                "new LeaseEpoch block advances SPRT cleanly after backlog flush");
            spBus.NextForegroundEpoch();
            spSched.DrainSprtBlocks(ThermalStage.Normal);
            var interrupted = audit.History()[0];
            Check(!spSched.Sprt.Active && interrupted.Rule == "SPRT_INTERRUPTED" && interrupted.Target == "python.exe"
                && interrupted.Evidence[0] == "blocks=1/47" && interrupted.After?.Low > 0, "terminal audit captures target, count and after before resetting");
        }

        // BrainEngine dry-run + perf
        var dir = Path.Combine(folder, "dry");
        using (var engine = new BrainEngine(dir))
        {
            var bus = new SeqLockBus();
            engine.AttachBus(bus);
            s = new Sample { ForegroundPid = SceneClassifier.Foreground(), Cpu = 5, CpuTemp = 45, CpuSource = "HWiNFO · DTS", CpuStamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
            c = new BrainConfig();
            engine.Tick(s, c);
            Console.WriteLine($"   {s.BrainDetail} / {s.Scene} / p{s.ProcessScanStamp} / {s.BrainStatus} / auth={s.Authority}");
            Check(s.BrainAlert == 0 && s.ProcessScanStamp > 0 && s.EfficiencyCores == JobNative.EfficiencySets().Length && s.Authority == "Observer",
                "current-session process sample / " + s.EfficiencyCores + " E sets / Observer mode");
            engine.Undo(); engine.Tick(s, c); Check(s.Paused, "pause handoff");
            engine.Resume(); engine.Tick(s, c); Check(!s.Paused, "resume handoff");
            for (int i = 0; i < 10; i++) engine.Tick(s, c);
            long start = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            const int n = 500;
            for (int i = 0; i < n; i++) engine.Tick(s, c);
            Console.WriteLine($"   {sw.Elapsed.TotalMilliseconds / n:F4} ms/cached tick, {(GC.GetAllocatedBytesForCurrentThread() - start) / n} B per call");
            engine.FreshProcesses = true;
            for (int i = 0; i < 3; i++) engine.Tick(s, c);
            start = GC.GetAllocatedBytesForCurrentThread(); sw.Restart();
            for (int i = 0; i < 50; i++) engine.Tick(s, c);
            Console.WriteLine($"   {sw.Elapsed.TotalMilliseconds / 50:F4} ms/full tick, {(GC.GetAllocatedBytesForCurrentThread() - start) / 50} B per call");
        }
        Check(BrainEngine.VerifyReleased(dir) == 0, "clean dry engine verifies released (exit 0)");

        // P0-1: Observer cold-start with non-empty historical lease + overlay WAL must NEVER mutate disk or OS
        string obsDir = Path.Combine(folder, "obs-nowrite");
        Directory.CreateDirectory(obsDir);
        var obsLeaseStore = new LeaseStore(obsDir);
        obsLeaseStore.Save([new JobLease
        {
            Pid = Environment.ProcessId + 88888, Birth = 99999, Path = @"C:\Temp\hist.exe", Name = "hist.exe",
            Kind = LeaseKind.MemoryShield, OwnedMask = JobChange.Memory, PendingMask = JobChange.None,
            OriginalMemory = 5, PreviousMemory = 1, IntendedMemory = 1, PreviousAppliedMask = JobChange.Memory
        }]);
        var obsOverlayStore = new PowerOverlayStore(obsDir);
        var obsOv = new PowerOverlayState { SchemeGuid = fakeScheme.Scheme, SupportedMask = 1 | (1u << 3), OwnedMask = 1u << 3 };
        obsOv.Baseline[0] = 3800; obsOv.Baseline[3] = 10;
        obsOv.PreviousApplied[0] = 3800; obsOv.PreviousApplied[3] = 100;
        obsOv.Intended[0] = 3800; obsOv.Intended[3] = 100;
        obsOverlayStore.Save(obsOv);
        byte[] leaseWalBefore = File.ReadAllBytes(Path.Combine(obsDir, "smart-leases.wal"));
        byte[] powerWalBefore = File.ReadAllBytes(Path.Combine(obsDir, "power-overlay.wal"));
        using (var obsEngine = new BrainEngine(obsDir))
        {
            var obsS = new Sample { ForegroundPid = SceneClassifier.Foreground(), Cpu = 5, CpuTemp = 45, CpuSource = "HWiNFO · DTS", CpuStamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
            obsEngine.Tick(obsS, new BrainConfig { DryRun = true });
            obsEngine.Undo();
            obsEngine.Tick(obsS, new BrainConfig { DryRun = true });
        }
        Check(leaseWalBefore.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(obsDir, "smart-leases.wal")))
            && powerWalBefore.AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(obsDir, "power-overlay.wal"))),
            "Observer cold-start never mutates non-empty historical WALs");

        // P0-2: RecoverFromWal with temporarily unreadable ActiveScheme (Guid.Empty) keeps WAL untouched & retries later
        string geDir = Path.Combine(folder, "coord-guid-empty");
        Directory.CreateDirectory(geDir);
        var geStore = new PowerOverlayStore(geDir);
        var geScheme = new FakeSchemeAccess { Scheme = Guid.Empty };
        var savedGuid = new Guid("db118014-809d-4849-9caa-91b2803d14d4");
        var geState = new PowerOverlayState
        {
            SchemeGuid = savedGuid, SupportedMask = 4, OwnedMask = 4,
            PreviousThermalStage = 4, IntendedThermalStage = 4
        };
        geState.Baseline[2] = 1;
        geStore.Save(geState);
        var geHeat = new ThermalPolicy();
        using (var coord = new PowerCoordinator(geDir, geScheme, audit))
        {
            coord.RecoverFromWal(geHeat, 0);
            Check(coord.Warning && PowerCoordinator.VerifyHeatHandoff(geDir, new FakeSchemeAccess { Scheme = savedGuid }) == 32,
                "RecoverFromWal keeps G4 WAL intact when ActiveScheme is Guid.Empty");
            geScheme.Scheme = savedGuid;
            coord.RecoverFromWal(geHeat, 1000);
            Check(geHeat.Stage == ThermalStage.Emergency, "RecoverFromWal retries and re-adopts G4 once scheme is readable");
        }
        Check(new WindowsHeatPlans().Active() == original, "actual power selection unchanged");
        Console.WriteLine("ALL PASS " + checks);
        return 0;
    }
}
