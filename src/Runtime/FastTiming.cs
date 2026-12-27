using System.Diagnostics;

namespace Pulse;

// Keep detailed time attribution on the original tick. A long sample and a
// scheduler wake-up gap are different events. Only the I/O thread formats text.
internal struct FastTiming
{
    public long OverBudget, Over16Ms, Over100Ms, LongestTick, PeakTicks, LongestGap;
    public long Focus, Frames, Evidence, Cores, Publish;
    public bool Switched;
    internal void Observe(long tick, long previousStart, long start, long resolved, long framed,
        long captured, long core, long finish, bool switched)
    {
        if(previousStart>0)LongestGap=Math.Max(LongestGap,start-previousStart);
        long total=finish-start;
        if(total*2000>3*Stopwatch.Frequency)OverBudget++;
        if(total*1000>16*Stopwatch.Frequency)Over16Ms++;
        if(total*10>Stopwatch.Frequency)Over100Ms++;
        if(total<=PeakTicks)return;
        LongestTick=tick;
        PeakTicks=total;
        Focus=resolved-start;
        Frames=framed-resolved;
        Evidence=captured-framed;
        Cores=core-captured;
        Publish=finish-core;
        Switched=switched;
    }

    internal readonly string Summary()
    {
        double ms=1000d/Stopwatch.Frequency;
        return $"FastOver1_5Ms={OverBudget}\nFastOver16Ms={Over16Ms}\nFastOver100Ms={Over100Ms}\n"+
            $"FastMaxIntervalMs={LongestGap*ms:F4}\nFastWorstTick={LongestTick}\nFastWorstChanged={Switched}\n"+
            $"FastWorstFocusMs={Focus*ms:F4}\nFastWorstFramesMs={Frames*ms:F4}\nFastWorstEvidenceMs={Evidence*ms:F4}\n"+
            $"FastWorstCoreReadMs={Cores*ms:F4}\nFastWorstPublishMs={Publish*ms:F4}";
    }
}
