using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Pulse;

// Keep the double query and variant selection out of the application.
internal sealed partial class ActivityCollector
{
    internal static ActivityCollector PdhReference()=>new(){preferPdh=true};
    internal bool Direct=>!preferPdh && raw!=0;
}

internal static partial class Checks
{
    [DllImport("kernel32.dll")] static extern bool QueryThreadCycleTime(nint thread,out ulong cycles);

    static int CompareEngines(int rounds)
    {
        using var pdh=ActivityCollector.PdhReference();
        using var raw=new ActivityCollector();
        var values=new GpuActivity[2];
        var sources=new[]{pdh,raw};
        var wall=new[]{new double[rounds],new double[rounds]};
        var cycles=new double[2];
        var bytes=new long[2];
        int pairs=0,active=0,decode=0,encode=0,compute=0,render=0;
        double difference=0,peak=0;
        for(int i=-4;i<rounds;i++)
        {
            long now=Environment.TickCount64;
            for(int j=0;j<2;j++)
            {
                int index=(i+j)&1;
                long b=GC.GetAllocatedBytesForCurrentThread();
                if(!QueryThreadCycleTime(-2,out ulong c))throw new InvalidOperationException("Thread cycle counter unavailable");
                long t=Stopwatch.GetTimestamp();
                values[index]=sources[index].Read(now);
                double cost=Stopwatch.GetElapsedTime(t).TotalMilliseconds;
                if(!QueryThreadCycleTime(-2,out ulong end))throw new InvalidOperationException("Thread cycle counter unavailable");
                if(i<0)continue;
                wall[index][i]=cost;
                cycles[index]+=(end-c)/1e6;
                bytes[index]+=GC.GetAllocatedBytesForCurrentThread()-b;
            }
            if(!raw.Direct)
            {
                Console.WriteLine($"SKIP PerfLib path unavailable at round {i}. Default collector switched to PDH.");
                return 0;
            }
            var a=values[0];var b2=values[1];
            if(i>=0&&a.Stamp==now&&b2.Stamp==now)
            {
                pairs++;
                if(a.Decode.Length>0||b2.Decode.Length>0)active++;
                if(a.Decode.AsSpan().SequenceEqual(b2.Decode))decode++;
                if(a.Encode.AsSpan().SequenceEqual(b2.Encode))encode++;
                if(a.Compute.AsSpan().SequenceEqual(b2.Compute))compute++;
                if(a.Render.AsSpan().SequenceEqual(b2.Render))render++;
                double diff=Math.Abs(a.DecodePct-b2.DecodePct);
                difference+=diff;peak=Math.Max(peak,diff);
            }
            if(i+1<rounds)Thread.Sleep(Math.Clamp(1000-(int)(Environment.TickCount64-now),1,1000));
        }
        if(pairs==0)throw new InvalidOperationException("No comparable GPU Engine samples");
        for(int i=0;i<2;i++)
        {
            Array.Sort(wall[i]);
            Console.WriteLine($"{sources[i].Source} n={rounds} mean={wall[i].Average():F4}ms P50={wall[i][(rounds-1)/2]:F4}ms "+
                $"P95={wall[i][(int)Math.Ceiling(rounds*.95)-1]:F4}ms Mcycles/read={cycles[i]/rounds:F3} B/read={(double)bytes[i]/rounds:F1}");
        }
        Console.WriteLine($"Comparable={pairs}/{rounds} with decode={active} matching PID sets decode={decode} encode={encode} compute={compute} render={render}");
        Console.WriteLine($"Absolute decoder difference in percentage points mean={difference/pairs:F5} max={peak:F5}");
        return 0;
    }
}
