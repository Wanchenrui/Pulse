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
        check(float.IsNaN(HudGeometry.Interpolate(1,float.NaN,2,3,.5f)) &&
              HudGeometry.Interpolate(99,1,2,99,.5f) is >=1 and <=2, "graphics / curves preserve gaps and cannot overshoot");
        long baked = bar.MaterialBuilds;
        bar.Draw(frame);
        check(bar.MaterialBuilds == baked, "graphics / static material reused");
        long start=GC.GetAllocatedBytesForCurrentThread();
        for (int i=0;i<100;i++) { frame.Slots[1].Value=(i&1)==0 ? "13":"42"; bar.Draw(frame); }
        long bytes=GC.GetAllocatedBytesForCurrentThread()-start;
        check(bytes==0,"graphics / allocation-free value updates x100 ("+bytes+")");
    }
}
