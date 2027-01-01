using System.Reflection;
using System.Text.Json;

namespace Pulse;
internal static partial class Regression
{
    static void CheckSnapshotContention(string root, Action<bool,string> check)
    {
        // Real Windows handles, only in the disposable fixture. Keep this
        // independent of the installed sensor log and the local calendar day.
        string data=Path.Combine(root,"snapshot-test");
        Directory.CreateDirectory(data);
        string previousData=App.Data, previousError=App.ErrorText;
        string runtime=Path.Combine(data,"runtime.txt"), status=Path.Combine(data,"status.json");
        var sample=new Sample{Scene="Desktop",CpuPowerSource=CpuPowerPoint.Rapl,CpuPowerWindowMs=980};
        long origin=new DateTimeOffset(DateTime.Today.AddHours(12)).ToUnixTimeMilliseconds();
        void Publish(long elapsed,int watts)
        {
            sample.Time=origin+elapsed;
            sample.CpuPowerStamp=sample.Time-100;
            sample.CpuPower=watts;
            App.Log(sample,50000+elapsed);
        }
        int StatusWatts()
        {
            using var doc=JsonDocument.Parse(File.ReadAllText(status));
            return doc.RootElement.GetProperty("cpuPower").GetInt32();
        }
        try
        {
            App.Data=data;
            App.ErrorText="";
            Publish(0,10);
            string prior=File.ReadAllText(runtime);
            check(StatusWatts()==10&&prior.Contains("CPUPower=10"),"snapshot fixture begins with two fresh readings");
            using(var holdStatus=File.Open(status,FileMode.Open,FileAccess.Read,FileShare.Read))
            {
                using(var holdRuntime=File.Open(runtime,FileMode.Open,FileAccess.Read,FileShare.Read))
                {
                    Publish(31000,20);
                    check(App.ErrorText==""&&File.ReadAllText(runtime)==prior&&StatusWatts()==10,
                        "one contended replacement keeps both complete files without a sticky error");
                    Publish(32000,21);
                    check(App.ErrorText.Contains("runtime.txt"),"continued contention shows an actionable snapshot notice");
                    App.ErrorText="separate failure";
                    Publish(34000,22);
                    check(App.ErrorText=="separate failure","snapshot contention never overwrites unrelated errors");
                    App.ErrorText="";
                }
                Publish(35000,23);
                check(File.ReadAllText(runtime)==prior,"retry cadence limits work during a prolonged lock");
                Publish(38000,24);
                check(App.ErrorText.Contains("status.json")&&File.ReadAllText(runtime).Contains("CPUPower=24")&&StatusWatts()==10,
                    "runtime snapshot resumes independently using the current power while status remains held");
            }
            Publish(46000,25);
            check(App.ErrorText==""&&StatusWatts()==25&&!File.Exists(status+".tmp")&&!File.Exists(runtime+".tmp"),
                "release of the second handle publishes the newest value and clears its notice");
            var lines=File.ReadAllLines(Directory.GetFiles(data,"hardware-*.csv").Single());
            int index=Array.IndexOf(lines[0].Split(','),"cpuPower");
            check(index>0&&lines.Skip(1).Select(x=>x.Split(',')[index]).SequenceEqual(new[]{"10","20","24","25"}),
                "hardware CSV retains every due power record while both snapshots are held");
            using(var lockAgain=File.Open(runtime,FileMode.Open,FileAccess.Read,FileShare.Read))
                Publish(80000,26);
            App.ErrorText="unrelated";
            Publish(81000,27);
            check(App.ErrorText=="unrelated"&&File.ReadAllText(runtime).Contains("CPUPower=27"),
                "fresh data replaces a brief contention on the next tick without clearing unrelated errors");
        }
        finally { App.Data=previousData;App.ErrorText=previousError; }
    }

    static int Integration(string readOnly)
    {
        int total=0;
        void Check(bool value, string label)
        {
            if (!value) throw new Exception("Failed: " + label);
            Console.WriteLine($"PASS {++total} {label}");
        }
        string folder=Path.Combine(AppContext.BaseDirectory, "runs",Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        App.Data=folder;
        Check(JsonSerializer.Deserialize(File.ReadAllText(Path.Combine(readOnly,"layout.json")),Json.Default.Settings)?.Validate()==null,
            "installed configuration parses without migration");
        Check(new LeaseStore(readOnly).Load(new List<JobLease>()), "installed process WAL readable");
        Check(new PowerOverlayStore(readOnly).Load(out _), "installed power WAL readable");
        Check(new GovernorStore(readOnly).Load(new List<GovernorEntry>()), "installed governor state compatible");
        var topology=OsCapabilities.Current.Topology;
        Console.WriteLine($"P={topology.PhysicalPCoreCount} E={topology.PhysicalECoreCount} LP={topology.LogicalProcessorCount}");
        Check(!topology.ECoreSets.Intersect(topology.PCoreSets).Any() && topology.LogicalProcessorCount>0, "physical CPU sets disjoint");
        long time=DateTimeOffset.Now.ToUnixTimeMilliseconds();
        var sample=new Sample{Time=time,Scene="Competitive",GameForeground=true,GamePresent=true,ForegroundPid=100,
            FrameSource="前台提交",ForegroundFrames=true,FrameCount=210,Fps=210,Low=160,P50=4.7,P95=5.2,
            CpuPower=68.125,CpuPowerStamp=time-185,CpuPowerWindowMs=920,CpuPowerSource=CpuPowerPoint.Rapl,
            GpuPower=108.5,GpuPowerStamp=time-720,ShieldedCount=2,PackingCount=4,Leases=6};
        string csv=Path.Combine(folder,"hardware-"+DateTimeOffset.FromUnixTimeMilliseconds(time).LocalDateTime.ToString("yyyyMMdd")+".csv");
        File.WriteAllText(csv,"Time,Scene,Alert,Source,fps,low,gameForeground\n"+
            DateTimeOffset.FromUnixTimeMilliseconds(time-3000).ToString("O")+",Competitive,0,前台提交,200,155,1\n");
        App.Log(sample,5000);
        var rows=File.ReadAllLines(csv);
        Check(rows.Length==2 && rows[0].Split(',').Length==rows[1].Split(',').Length,"CSV header and row widths agree");
        int old=0,fresh=0;
        ReplayCsv.Day(DateTimeOffset.FromUnixTimeMilliseconds(time).LocalDateTime,row=>{
            if(row.Get(Catalog.Map["fps"])==200 && row.PowerStamp==0 && row.CpuPower==default)old++;
            if(row.Get(Catalog.Map["fps"])==210 && row.PowerStamp==time-720 && row.Get(Catalog.Map["gpuPower"])==108.5 &&
                row.CpuPower==new CpuPowerPoint(time-185,920,CpuPowerPoint.Rapl) && row.Get(Catalog.Map["cpuPower"])==68.125)fresh++;
        },true);
        Check(old==1 && fresh==1, "read pre-upgrade and current CSV together, keep measurement time");
        using(var status=JsonDocument.Parse(File.ReadAllText(Path.Combine(folder,"status.json"))))
        {
            var root=status.RootElement;
            Check(root.GetProperty("leases").GetInt32()==6 && root.GetProperty("packingCount").GetInt32()==4 &&
                root.GetProperty("shieldedCount").GetInt32()==2 && !root.GetProperty("governorActive").GetBoolean(),"separate CPU/memory/cap status");
        }
        var board=new TelemetryBlackboard();
        sample.FrameEpoch=9;sample.FrameChain=19;
        board.Push(sample);
        sample.FrameEpoch=10; board.Push(sample);
        Check(board.Fast[Catalog.Map["fps"]].Count==0&&board.Fast[Catalog.Map["gpuPower"]].Count==1,
            "same timestamp, new epoch clears the old source without counting hardware twice");
        sample.Time+=1000; board.Push(sample);
        Check(board.Fast[Catalog.Map["fps"]].Count==1&&board.Fast[Catalog.Map["gpuPower"]].Count==2,
            "the first distinct reading on the new epoch restores the frame chart");
        sample.FrameChain=20;sample.Time+=1000; board.Push(sample);
        Check(board.Fast[Catalog.Map["fps"]].Count==1 && board.Fast[Catalog.Map["gpuPower"]].Count==3,"swap chain resets frames only");

        var audit=new BrainAudit(folder);
        var bus=new SeqLockBus();
        bus.NextForegroundEpoch();
        using var sched=new HybridJobScheduler(folder,audit);
        sched.AttachBus(bus);
        var governor=new SlowFrameRun();
        bool Slow(ulong epoch,long now)=>governor.Update(sample,
            new ContextIdentity(sample.ForegroundPid,500L,epoch,20UL,ThermalStage.Normal,true,false),now,true);
        Check(!Slow(1,1000) && !Slow(1,2000) && !Slow(1,3000) && !Slow(1,4000) && Slow(1,5000),
              "governor needs sustained pressure in non-overlapping frame windows");
        Check(!Slow(2,6000) && !Slow(2,10500),
             "focus transition and timing gap invalidate old pressure");
        // Deliberately do not acquire process-writing authority. All leases are unresolvable fixtures.
        var type=typeof(HybridJobScheduler);
        var bf=BindingFlags.NonPublic|BindingFlags.Instance;
        const long start=10000L;
        type.GetField("batchStart",bf)!.SetValue(sched,start);
        type.GetField("reviewName",bf)!.SetValue(sched,"fixture.exe");
        for(int i=1;i<=4;i++)sched.ActiveLeases.Add(new JobLease{Pid=int.MaxValue-i,Birth=11,Name="fixture.exe",Start=start,
            Kind=LeaseKind.Packing,OwnedMask=JobChange.Priority});
        sched.ActiveLeases.Add(new JobLease{Pid=int.MaxValue-6,Birth=12,Name="cold.exe",Start=start,Kind=LeaseKind.MemoryShield,OwnedMask=JobChange.Memory});
        type.GetMethod("BeginReview",bf)!.Invoke(sched,[start,sample,500L,1UL,20UL,ThermalStage.Normal,false]);
        void Block(int id,double ms,ThermalStage grade)
        {
            bus.PublishFrameBlock(new FrameBlock{BlockId=id,Pid=100,Birth=500,ForegroundEpoch=1,LeaseEpoch=1,SwapChain=20,
                Slowest1PctMeanMs=ms,FrameCount=200,Evidence=FrameEvidence.Valid});
            sched.DrainSprtBlocks(grade);
        }
        for(int i=1;i<=5;i++)Block(i,6.25,ThermalStage.Normal);
        sched.DrainSprtBlocks(ThermalStage.Mild);
        var stopped=audit.History()[0];
        Check(stopped.Rule=="SPRT_INTERRUPTED" && stopped.Target=="fixture.exe" && stopped.Evidence[0]=="blocks=5/47"
            && stopped.Before?.Low==160 && stopped.After?.Low==160 && sched.Rechecking, "thermal change logs target, both observations and 5/47");
        sample.Low=125;
        void Review(long ms)=>type.GetMethod("ReviewTick",bf)!.Invoke(sched,[sample,ms,500L,1UL,20UL,ThermalStage.Mild]);
        Review(16000);Review(19000);
        Check(!sched.Sprt.Active, "do not reuse pre-interruption samples");
        Review(20000);
        Check(sched.Sprt.Active && sched.Sprt.BaselineSlowestMs==8 && sched.Sprt.Blocks==0 && audit.History()[0].Rule=="VERIFY_RESTART",
            "after four stable seconds rebase at current low, not old low");
        Block(6,15,ThermalStage.Mild);Block(7,15,ThermalStage.Mild);Block(8,15,ThermalStage.Mild);
        var last=audit.History()[0];
        Check(last.Rule=="SPRT_TRIP" && last.Count==4 && last.After?.Low>0 && last.Before?.Low==125,"three regressed blocks request rollback with evidence");
        Check(sched.Live.Pending==4 && sched.Live.Memory==1 && !sched.ActiveLeases[^1].Releasing,"rollback limited to measured CPU group, unrelated memory lease intact");
        Check(!File.Exists(Path.Combine(folder,"smart-leases.wal")),"no mutation authority, no real lease journal written");
        CheckSnapshotContention(folder,Check);
        Console.WriteLine($"ALL PASS {total}");
        return 0;
    }
}
