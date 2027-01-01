#nullable enable
namespace Pulse;

internal static partial class Test
{
    private static void GameMemoryChecks()
    {
        const long mb = 1048576;
        static JobRecord ColdRow(int pid = 1, string name = "idleapp.exe") =>
            new(pid, 1, name) { Cores = 0, HasValidCpuDelta = true, HardFaultsPerSec = 0, FaultsPerSec = 0,
                ResidentBytes = 150 * mb, WorkingSetBytes = 600 * mb, PrivateBytes = 2000 * mb, ReadBytes = 0,
                WrittenBytes = 0, ColdSinceMs = 1, NewPagesMiB = 5, LastGrowth = 170000 };
        var r = ColdRow();
        Check(GameMemory.Candidate(r,180001) && !GameMemory.Candidate(r,180000), "180 s of continuous cold evidence");
        r.ResidentBytes = 44 * mb;
        Check(!GameMemory.Candidate(r,180001), "large private commit and large total working set cannot replace private RAM");
        r.ResidentBytes = 2000 * mb;
        r.NewPagesMiB = 0;
        Check(!GameMemory.Candidate(r,180001), "static mappings cannot benefit from future page priority");
        r.NewPagesMiB = 1;
        Check(GameMemory.Score(ColdRow(),180001) > GameMemory.Score(r,180001), "ongoing page growth ranks ahead of a large stale footprint");
        r.LastGrowth = 1000;
        Check(!GameMemory.Candidate(r,180001), "a one-off rise far in the past cannot trigger a game hint");

        static bool Interrupted(long elapsed = 1000, long reads = 0, long writes = 0, uint faults = 1,
            long change = 0, bool foreground = false, double cores = .001, double hard = 0)
        {
            var x = ColdRow();
            x.Cores = cores;
            x.HardFaultsPerSec = hard;
            x.ObserveMemory(181000,elapsed,x.ResidentBytes+change,reads,writes,faults,foreground);
            return x.ColdSinceMs < 0 && x.LastGrowth < 0 && x.NewPagesMiB == 0;
        }
        Check(!Interrupted(change:mb) && Interrupted(reads:33000) && Interrupted(writes:33000),
            "background transfer restarts the quiet timer even at low CPU");
        Check(Interrupted(8000) && Interrupted(faults:513) && Interrupted(change:3*mb) &&
            Interrupted(foreground:true) && Interrupted(cores:.02) && Interrupted(hard:.1) && Interrupted(hard:double.NaN),
            "missing scan, burst, input, CPU, hard or unknown faults revoke cold evidence");
        r = ColdRow();
        r.Faults = 500; r.ObserveMemory(181000,1000,r.ResidentBytes,0,0,0,false);
        Check(r.ColdSinceMs == -1 && double.IsNaN(r.FaultsPerSec), "fault counter rollback resets evidence");
        r = ColdRow();
        r.ObserveMemory(181000,1000,r.ResidentBytes+mb/2,1,1,128,false);
        Check(r.LastGrowth == 181000 && r.NewPagesMiB > 5 && GameMemory.Candidate(r,181000),
            "slow new page growth is measured on the same process instance");
        Check(MemoryShield.Reduced(100*mb,95*mb) && !MemoryShield.Reduced(100*mb,96*mb) &&
            !MemoryShield.Reduced(48*mb,45*mb) && !MemoryShield.Reduced(100*mb,-1), "avoid credit for noise or unknown RAM");
        Check(GameMemory.Margin(32,89.9)==5 && GameMemory.Margin(32,90)==6 && GameMemory.Margin(128,95)==6 &&
            double.IsNaN(GameMemory.Margin(double.NaN,95)), "game guard accounts for physical capacity and bounds its margin");

        var inv = new PressureWatch();
        var map = new Dictionary<int,JobRecord>();
        for (int i=1;i<=15;i++)
        {
            var row = ColdRow(i,"owner"+i+".exe");
            row.PrivateBytes = (20-i)*100*mb;
            row.ResidentBytes = i*10*mb;
            map[i] = row;
        }
        var initial=inv.Inspect(10000,map,1,true)!;
        Check(initial.Rows.Length==10 && initial.Rows[0].MiB==1900 && initial.Rows[^5].ResidentMiB==150 &&
            initial.ResidentMiB==1200, "private RAM leaders survive a completely different commit ranking");
        map[1].ResidentBytes=-1;
        var later=inv.Inspect(20000,map,1,true)!;
        Check(double.IsNaN(later.ResidentMiB)&&double.IsNaN(later.Rows[0].ResidentMiB)&&initial.ResidentMiB==1200,
            "partial resident readings are unknown, prior immutable reading survives");

        var run = new MatchMemory();
        var sample = new Sample { Time=10000, ForegroundPid=77, Available=4, Total=32, Commit=95, ProcessScanStamp=10000 };
        map = new() { [1]=ColdRow(1,"LeagueClientUxRender.exe"), [2]=ColdRow(2,"chrome.exe"),
            [3]=ColdRow(3,"LeagueClient.exe"), [77]=ColdRow(77,"game.exe") };
        run.Observe(sample,map,100,10000);
        run.CountAction();
        sample.Available=3;
        run.Observe(sample,map,100,11000);
        sample.Available=4;
        run.Observe(sample,map,100,19000);
        var old=run.Read(19000);
        Check(old is {LowSeconds:1,Actions:1,MinAvailableGiB:3,LeagueUiMiB:150,BrowserMiB:150,MarginGiB:6} &&
            run.Read(1819000)==null, "game review excludes the game itself and main client, gaps and expired sessions");
        sample.ProcessScanStamp=17000;
        run.Observe(sample,map,101,20000);
        Check(run.Read(20000) is {LowSeconds:0,Actions:0} fresh && double.IsNaN(fresh.BrowserMiB) &&
            old!.Actions==1, "PID reuse starts a new review and stale process totals are hidden");
    }
}
