namespace Pulse;

internal static class Contracts
{
    static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    internal static void Check()
    {
        var trend = new CommitTrend();
        for (int i = 0; i < 64; i++)
            Require(double.IsNaN(trend.Update(i * 1000, i < 5 ? 84 : 89, 44, false)), "A single step is not a trend.");
        var pairSteps = new CommitTrend();
        var steady = new CommitTrend();
        bool continuous = false;
        for (int i = 0; i < 85; i++)
        {
            double used = 94.10 + (i >= 28 ? .15 : 0) + (i >= 32 ? .02 : 0) + (i >= 38 ? .15 : 0);
            Require(double.IsNaN(pairSteps.Update(i*1000,used,44,false)), "Two isolated allocations imply no steady rate.");
            double eta = steady.Update(i*1000,93.45 + .021*i,44,false);
            if (i < 28 && steady.Window == 20 && eta is >20 and <=80) continuous = true;
        }
        Require(continuous,"Sustained gradual growth lost the 20-second path.");

        foreach (var reason in new[] { "missing", "sleep", "gap", "resize", "clock" })
        {
            trend = new();
            double forecast = double.NaN;
            for (int i = 0; i < 8; i++)
                forecast = trend.Update(1000 * i, 84 + i * .6, 44, false);
            Require(forecast is > 0 and < 20, "Rapid sustained growth must be recognized.");
            long time = reason switch { "gap" => 10501, "clock" => 6900, _ => 8000 };
            double after = trend.Update(time, reason == "missing" ? double.NaN : 88.8, reason == "resize" ? 54 : 44, reason == "sleep");
            Require(double.IsNaN(after) && double.IsNaN(trend.Rate) && trend.Window == 0, "Stale evidence survived " + reason);
            Require(double.IsNaN(trend.Update(time + 1000, 89.4, reason == "resize" ? 54 : 44, false)), "Reused history after " + reason);
        }

        var fast = new CommitTrend();
        for (int i=0;i<3;i++) Require(double.IsNaN(fast.Update(i*1000,88+i,44,false)), "Two steps cannot prove fast growth.");
        Require(fast.Update(3000,91,44,false)==4 && fast.Window==4, "Missing sustained rapid growth.");
        var temporary = new CommitTrend();
        foreach (var (t,v) in new[] {(0,88d),(900,88.11),(1990,92d),(3110,92.2)})
            Require(double.IsNaN(temporary.Update(t,v,44,false)), "One jump surrounded by small rises is not a fast ramp.");
        var cycle = new CommitTrend();
        int alarms=0, limited=0;
        for (int j=0;j<180;j++)
        {
            double v=94.2-.2*Math.Abs((j%40)-20);
            double estimate=cycle.Update(j*1000,v,44,false);
            if(j>60 && estimate>0) alarms++;
            if (j>60 && cycle.PriorPeak)
            {
                Require(double.IsNaN(estimate) && double.IsNaN(cycle.Rate) && cycle.Window == 0,
                    "A held projection exposed an ETA or rate.");
                limited++;
            }
        }
        Require(alarms==0, "Repeated bounded ramps kept generating projections.");
        Require(limited>0, "The current rise was not made observable after a prior peak.");
        Require(cycle.Update(180000,96,44,false)==0 && !cycle.PriorPeak, "Prior peaks suppressed a measured crossing.");
        // A fast decline from a real crossing must not block a new, slower
        // and valid projection even outside the ten-second imminent window.
        double followUp=0;
        for(int i=1;i<=20;i++) followUp=cycle.Update(180000+i*1000,82+.25*i,44,false);
        Require(followUp > 10 && followUp <= 40 && !cycle.PriorPeak, "A crossed peak carried into the twenty-second estimate.");
        var second = new CommitTrend();
        bool warned=false;
        for (int j=0;j<=75;j++)
        {
            double v=j<10?87:j<22?Math.Min(96,87+j-10):86+Math.Max(0,j-49)*.35;
            double estimate=second.Update(j*1000,v,44,false);
            if(j>=49&&j<=70&&estimate>0)warned=true;
        }
        Require(warned,"A previous real crossing must not silence a new episode.");
        var jump = new CommitTrend();
        double[] sequence=[89,89.17,90.11,90.51];
        for(int j=0;j<sequence.Length;j++)
            Require(double.IsNaN(jump.Update(j*1000,sequence[j],44,false)), "Dominating allocation was treated as continuous growth.");
        var slow = new CommitEpisode();
        Require(slow.Update(0, 95.3, false) == CommitEvent.Reached, "Initial crossing missing.");
        foreach (long time in new long[] {15000,30000,45000,60000})
            Require(slow.Update(time,96,false,time != 60000) == CommitEvent.None, "Duplicate on lock or wake.");
        Require(slow.Update(67000,96,false) == CommitEvent.Reached, "Normal cadence was not restored.");
        Require(slow.Update(88000,96,false,true) == CommitEvent.Reached, "Sleep gap did not reset.");
        var e = new CommitEpisode();
        Require(e.Update(0, 93, true) == CommitEvent.Rising && !e.Reached, "Rising event missing.");
        Require(e.Update(1000, 95, false) == CommitEvent.Reached && e.Reached, "A warning delayed escalation.");
        for (int i = 2; i < 40; i++)
            Require(e.Update(i * 1000, i % 2 == 0 ? 94.5 : 95.3, false) == CommitEvent.None, "Repeated events around 95%.");
        for (int i = 40; i < 60; i++)
            Require(e.Update(i * 1000, 93, false) == CommitEvent.None, "Cleared before 20 quiet seconds.");
        Require(e.Update(60000, 93, false) == CommitEvent.Cleared && !e.Open, "Did not clear a quiet incident.");
        Require(e.Update(61000, 96, false) == CommitEvent.Reached, "A jump must work without a forecast.");
        Require(e.Update(600000, 96, false) == CommitEvent.Reached, "Lost an incident after a gap.");
        Require(e.Update(615000, double.NaN, false) == CommitEvent.Interrupted && !e.Open, "Reported recovery without data.");
        Require(e.Update(616000, 96, false) == CommitEvent.Reached, "Lost an incident after missing data.");
        for (int i = 617; i < 627; i++)
            Require(e.Update(i * 1000, double.NaN, false) == CommitEvent.None, "Short loss should not end an incident.");
        Require(e.Update(627000, double.NaN, false) == CommitEvent.Interrupted && !e.Open, "Long loss did not interrupt.");
    }
}
