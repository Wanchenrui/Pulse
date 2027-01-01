#nullable enable
namespace Pulse;

internal static partial class Test
{
    private static void ChargeInventoryChecks()
    {
        var tracker = new PressureWatch();
        const int mib = 1 << 20;
        static JobRecord Row(int i, string name, long amount, long birth = 1) =>
            new(i, birth, name) { PrivateBytes = amount * (1L << 20) };
        Dictionary<int,JobRecord> rows = new()
        {
            [1]=Row(1,"Mix.exe",80), [2]=Row(2,"Mix.exe",120), [3]=Row(3,"solo.exe",130)
        };
        var sample = new Sample { Commit = 70 };
        tracker.Update(sample, 1000, rows);
        Check(tracker.Inspect(1000,rows,1,false) == null, "charge inventory is dormant when the local console is closed");
        var first = tracker.Inspect(1000,rows,1,true)!;
        Check(first.Groups==2 && first.Rows.Length==2 && first.SessionMiB==330 && first.PeriodMs==0 &&
            first.Rows[0].Count==2 && first.Rows[0].MiB==200 && first.Rows[0].Foreground,
            "private bytes are aggregated by executable, with no fabricated initial growth");
        rows[1].PrivateBytes=110L*mib;
        rows[2] = Row(2,"OTHER.exe",80,2);
        rows[4] = Row(4,"other.exe",50);
        rows[3] = Row(3,"solo.exe",500,9);
        Check(ReferenceEquals(first,tracker.Inspect(2400,rows,1,true)), "immutable charge frame is reused between readings");
        tracker.Update(sample, 31000, rows);
        var changed=tracker.Inspect(31000,rows,3,true)!;
        Check(changed.PeriodMs==30000 && first.Rows[0].MiB==200 && changed.SessionMiB==740 &&
            changed.Rows[0].Name=="solo.exe" && changed.Rows[0].Change==370 &&
            changed.Rows[1].Change==130 && changed.Rows[1].Count==2 && changed.Rows[2].Change==-90,
            "new, exited, case-varying and replaced processes enter the net group change just once");
        for(int i=10;i<25;i++) rows[i]=Row(i,"large"+i+".exe",200+i);
        tracker.Update(sample, 61000, rows);
        rows[52]=Row(52,"startup.exe",112);
        tracker.Update(sample, 121000, rows);
        var view=tracker.Inspect(121000,rows,52,true)!;
        Check(view.PeriodMs==60000 && view.Rows.Length<=10 && view.Rows.Any(r=>r.Name=="startup.exe" && r.Foreground && r.Change==112) &&
            view.Rows.Select(r=>r.Name).Distinct().Count()==view.Rows.Length, "growth outside the largest five stays visible without duplication");
        Check(tracker.Inspect(121200,rows,52,false)==null, "inventory clears promptly on session lock or console close");
        var stale=tracker.Inspect(400000,rows,0,true)!;
        Check(stale.PeriodMs==0 && stale.Rows.Length==5 && stale.Rows.All(r=>r.Change==0&&!r.Foreground),
            "expired baselines do not generate apparent rates");
        Check(tracker.Inspect(401000,[],0,true)==null, "a failed or empty process reading never revives the previous view");
    }
}
