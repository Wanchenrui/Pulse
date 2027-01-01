using System;
namespace Pulse;

internal static class GraphicsChecks
{
    public static void Run(Action<bool,string> check)
    {
        // No active desktop window, no optical input, synthetic data only.
        var frame = new BarFrame
        {
            Width=336, Height=48, ReduceMotion=true,
            Slots =
            [
                new() { X=0, Width=120, Style="badge", Label="日常", Value="观察", Sub="G0" },
                new() { X=120, Width=116, Style="spark", Label="CPU", Value="42", Unit="%", Percent=42,
                    History=[23,15,float.NaN,18,70,42] },
                new() { X=236, Width=100, Style="gauge", Label="显存", Value="—", Unit="GiB" }
            ]
        };
        using var bar = new LiteRenderer(0);
        foreach (string key in ThemeManifest.Ids)
        {
            frame.Theme=key; frame.Height=48;
            bar.Draw(frame);
            ulong before=bar.CheckPixels(0,336), first=bar.CheckPixels(0,120), last=bar.CheckPixels(236,336);
            frame.Slots[1].Value="89"; frame.Slots[1].Hover=true;
            bar.Draw(frame);
            bool isolated=before!=bar.CheckPixels(0,336) && first==bar.CheckPixels(0,120) && last==bar.CheckPixels(236,336);
            frame.Slots[1].Value="42"; frame.Slots[1].Hover=false;
            bar.Draw(frame);
            bool restored=before==bar.CheckPixels(0,336);
            frame.Severity=3;
            frame.Slots[1].Severity=3;
            bar.Draw(frame);
            bool alert=before!=bar.CheckPixels(0,336);
            frame.Severity=0;
            frame.Slots[1].Severity=0;
            bar.Draw(frame);
            check(isolated && restored && alert && before==bar.CheckPixels(0,336),"graphics / "+key+" / dirty slot, alpha, alert + recovery");
        }
        frame.Theme="obsidian-glass"; frame.Height=48; bar.Draw(frame);
        int snap = 0;
        check(HudGeometry.Snap(14, 0, 200, 1.25f, ref snap) == 0 &&
              HudGeometry.Snap(29, 0, 200, 1.25f, ref snap) == 0 &&
              HudGeometry.Snap(31, 0, 200, 1.25f, ref snap) == 31, "graphics / dock enter and exit hysteresis");
        check(HudGeometry.HoverToExpand(false,true,false,true,false) &&
              !HudGeometry.HoverToExpand(false,true,true,true,false) &&
              !HudGeometry.HoverToExpand(false,true,false,true,true), "graphics / hover respects capture and screen protection");
        check(!HudGeometry.Collapse(true,true,false,false,false) &&
              !HudGeometry.Collapse(false,true,false,false,true) &&
              !HudGeometry.Collapse(false,true,true,false,false) &&
              HudGeometry.Collapse(false,true,false,false,false), "graphics / pin, drawer transit and capture prevent collapse");
        check(!HudGeometry.ReportableClick(0,1,false,false) && !HudGeometry.ReportableClick(0,0,true,false) &&
              !HudGeometry.ReportableClick(1,1,false,true) && HudGeometry.ReportableClick(2,2,false,false),
              "graphics / actions require matching press and release on unprotected screen");
        check(HudBlade.Hit(176,322,false) < 0 && HudBlade.Hit(176,322,true) == HudBlade.Protect &&
              HudBlade.Hit(23,321,true) == HudBlade.Feedback, "graphics / feedback target and disabled exemption");
        var probe = new HudBladeFrame { Tab=HudBlade.Metric, CanInspect=true, Held=true };
        probe.History[1]=0; probe.History[2]=99; probe.History[3]=float.NaN;
        probe.History[4]=25; probe.History[5]=25;
        probe.Times[1]=1000; probe.Times[3]=3000; probe.Times[4]=4000; probe.Times[5]=5000;
        check(ScopeLayout.Range(probe, probe.History) == (1,5,3) &&
              ScopeLayout.Hit(probe, 100, 215) == HudBlade.Minimum &&
              ScopeLayout.JumpIndex(probe,HudBlade.Maximum)==5, "graphics / frozen extrema skip missing times and prefer latest ties");
        probe.CoreCount=4; probe.CoreLoads[0]=float.NaN; probe.CoreLoads[1]=100; probe.Parked[1]=1;
        probe.CoreLoads[2]=83; probe.CoreLoads[3]=72;
        check(ScopeLayout.BusiestCore(probe)==2,"graphics / busiest processor ignores missing and parked cores");
        probe.Parked[2]=1; probe.CoreLoads[3]=0;
        check(ScopeLayout.BusiestCore(probe)<0,"graphics / idle cores are not labelled busy");
        // Check the actual ink in the centre of a 68 DIP plot. A missing
        // interval must be blank, even if it has valid samples either side.
        var graph=frame.Slots[1];
        graph.Label="";
        graph.History=[float.NaN,float.NaN,float.NaN,float.NaN,float.NaN];
        bar.Draw(frame);
        ulong empty=bar.CheckPixels(189,195), blank=bar.CheckPixels(157,226);
        graph.History=[25,40,float.NaN,90,75];
        bar.Draw(frame);
        bool gap=bar.CheckPixels(189,195)==empty && bar.CheckPixels(157,226)!=blank;
        graph.History[2]=55;
        bar.Draw(frame);
        bool joined=bar.CheckPixels(189,195)!=empty;
        graph.History=[float.NaN,float.NaN,55,float.NaN,float.NaN];
        bar.Draw(frame);
        check(gap && joined && bar.CheckPixels(189,195)!=empty,"graphics / missing interval and isolated sample preserve ink boundaries");
        graph.Label="CPU";
        graph.History=[23,15,float.NaN,18,70,42];
        long baked = bar.MaterialBuilds;
        bar.Draw(frame);
        check(bar.MaterialBuilds == baked, "graphics / static material reused");
        long start=GC.GetAllocatedBytesForCurrentThread();
        for (int i=0;i<100;i++) { frame.Slots[1].Value=(i&1)==0 ? "13":"42"; bar.Draw(frame); }
        long bytes=GC.GetAllocatedBytesForCurrentThread()-start;
        check(bytes==0,"graphics / allocation-free value updates x100 ("+bytes+")");
    }
}
