using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Pulse;

static unsafe partial class Shell
{
    static readonly string[] PillIds = [
        "cpu","gpu","cpuTemp","gpuTemp","cpuPower","gpuPower","memory","commit","available","vram",
        "fps","low","p99","down","up","ping","proxyPing","battery","audio","clock"
    ];

    static Sample PillSample() => new()
    {
        Time = new DateTimeOffset(new DateTime(2026,12,20,14,8,0,DateTimeKind.Local)).ToUnixTimeMilliseconds(),
        Cpu=17, Gpu=42, CpuTemp=68, GpuTemp=72, CpuPower=73, GpuPower=187, Memory=57, Commit=68,
        Available=10.45, Total=32, VramUsed=7.6, VramTotal=12,
        Fps=237, Low=189, P99=6.25, ForegroundFrames=true, FrameCount=236, Evidence=FrameEvidence.Valid,
        Down=4800, Up=574, Ping=25, ProxyPing=45.1, Battery=76, Volume=35
    };

    static string PillDigits(PillReading p)
    {
        Span<char> text = stackalloc char[12];
        return new string(text[..p.Format(text)]);
    }

    static void VerifyPillSettings()
    {
        const string oldLayout = """
            {"profiles":[{"name":"旧日常","slots":[{"id":"cpu"}]},
                         {"name":"旧游戏","slots":[{"id":"gpu"}]},
                         {"name":"旧网络","slots":[{"id":"down"}]}]}
            """;
        var settings = JsonSerializer.Deserialize(oldLayout, Json.Default.Settings);
        Check(settings.Validate() == null && settings.Profiles.All(p=>p.PillLeft=="cpu"&&p.PillRight=="gpu"),
            "pre-4.4.3 profiles without pill keys retain the CPU/GPU pair");
        var profile = settings.Profiles[1];
        int combinations = 0;
        foreach (string a in PillIds)
        foreach (string b in PillIds)
        {
            profile.PillLeft=a; profile.PillRight=b;
            if ((settings.Validate()==null) != (a!=b)) throw new Exception($"Unexpected pill validation {a}/{b}");
            combinations++;
        }
        Check(combinations == 400 && PillIds.Distinct().Count()==20 &&
            Catalog.All.Where(m=>Profile.PillLabel(m.Id)!=null).Count()==20,
            "all 380 ordered pairs accepted, all 20 duplicates rejected");
        foreach (string invalid in new string[]{ null, "", "CPU", "cpu ", "guard", "netTop", "fps\0", "bad" })
        {
            profile.PillLeft=invalid; profile.PillRight="gpu";
            if (settings.Validate()==null) throw new Exception("Invalid left pill accepted");
            profile.PillLeft="cpu"; profile.PillRight=invalid;
            if (settings.Validate()==null) throw new Exception("Invalid right pill accepted");
        }
        profile.PillLeft="fps"; profile.PillRight="p99";
        var wire=JsonSerializer.SerializeToElement(settings,Json.Default.Settings);
        var game=wire.GetProperty("profiles")[1];
        var roundtrip=JsonSerializer.Deserialize(wire,Json.Default.Settings);
        Check(game.GetProperty("pillLeft").GetString()=="fps" && game.GetProperty("pillRight").GetString()=="p99" &&
            roundtrip.Profiles[1].PillLeft=="fps" && roundtrip.Profiles[1].PillRight=="p99" &&
            roundtrip.Profiles[0].PillLeft=="cpu" && roundtrip.Profiles[2].PillRight=="gpu" &&
            roundtrip.Validate()==null, "invalid IDs rejected and camelCase choices roundtrip per profile");
    }

    static void VerifyPillValues()
    {
        Sample s=PillSample();
        void Expect(string id,string label,string digits,string unit,int dial)
        {
            var value=ReadPill(id,s);
            if (value.Label!=label || PillDigits(value)!=digits || value.Unit!=unit || value.Dial!=dial)
                throw new Exception($"Unexpected {id}: {value}, expected {label} {digits} {unit} dial={dial}");
        }
        Expect("cpu","CPU","17","%",17); Expect("gpu","GPU","42","%",42);
        Expect("cpuTemp","CPU","68","°C",68); Expect("gpuTemp","GPU","72","°C",72);
        Expect("cpuPower","CPU","73","W",29); Expect("gpuPower","GPU","187","W",75);
        Expect("memory","内存","57","%",57); Expect("commit","提交","68","%",68);
        Expect("available","可用","10.5","GiB",33); Expect("vram","显存","7.6","GiB",63);
        Expect("fps","FPS","237","",99); Expect("low","1%L","189","fps",79);
        Expect("p99","P99","6.3","ms",19); Expect("clock","时钟","14:08","",-1);
        Expect("down","↓","4.7","MiB/s",-1); Expect("up","↑","574","KiB/s",-1);
        Expect("ping","A","25","ms",17); Expect("proxyPing","B","45.1","ms",30);
        Expect("battery","电量","76","%",76); Expect("audio","音量","35","%",35);
        Check(PillIds.All(id=>ReadPill(id,new Sample())==PillReading.Missing(Profile.PillLabel(id))),
            "20 labels, readings, units and scales verified, absent values stay blank without a dial");
        s.Time=long.MaxValue; s.Available=0; s.VramTotal=double.NaN;
        Expect("clock","时钟","—","",-1); Expect("available","可用","0","MiB",0);
        Expect("vram","显存","7.6","GiB",-1);
        s.Available=.4/1024; Expect("available","可用","<1","MiB",0);
        s.Available=1023d/1024; Expect("available","可用","1023","MiB",3);
        s.Available=1; Expect("available","可用","1","GiB",3);
        s.Available=1024; s.Total=2048; Expect("available","可用","1","TiB",50);
        s.Down=.02; s.Up=0; Expect("down","↓","<1","KiB/s",-1); Expect("up","↑","0","KiB/s",-1);
        s.Down=1024; Expect("down","↓","1","MiB/s",-1);
        s.Down=1024d*1024; Expect("down","↓","1","GiB/s",-1);
        s.Down=double.MaxValue; Expect("down","↓",">9999","TiB/s",-1);
        s.P99=.01; Expect("p99","P99","<0.1","ms",0);
        s.P99=112.6; Expect("p99","P99","113","ms",100);
        s.Cpu=2.5; s.Gpu=101; Expect("cpu","CPU","2","%",2); Expect("gpu","GPU","100","%",100);
        s.GpuPower=double.PositiveInfinity; s.CpuPower=-1;
        Expect("cpuPower","CPU","—","",-1); Expect("gpuPower","GPU","—","",-1);
        Check(!ReadPill("ping",new Sample{ Ping=double.NegativeInfinity }).Measured &&
            ReadPill("audio",new Sample { Volume=0 }) == PillReading.Percent("音量",0),
            "zeros, tiny values, binary units, unknown capacity and non-finite sensors");
        bool framesHidden=true;
        foreach (var sample in new Sample[] {
            new() { ForegroundFrames=true, FrameCount=0 },
            new() { ForegroundFrames=true, FrameCount=130, FrameTimingExpired=true },
            new() { ForegroundFrames=true, FrameCount=130, InvalidContext=true },
            new() { ForegroundFrames=true, FrameCount=130, Evidence=FrameEvidence.ForegroundChanged },
            new() { ForegroundFrames=false, FrameCount=130 }
        })
        {
            sample.Fps=120; sample.Low=61; sample.P99=13;
            framesHidden &= !ReadPill("fps",sample).Measured && !ReadPill("low",sample).Measured &&
                !ReadPill("p99",sample).Measured;
        }
        Check(framesHidden,"FPS, 1% low and P99 reject zero-count, stale, switched and unconfirmed sessions");
    }

    static void VerifyPillTransitions()
    {
        var profile = new Profile { PillLeft="fps", PillRight="vram" };
        var old=PillSample(); var next=PillSample();
        next.Time+=1000; next.Cpu=next.Gpu=100;
        Check(UnchangedWhisper(old,next,out bool urgent,profile)&&!urgent,
            "non-selected load changes do not repaint a custom pair");
        next.Fps=150; next.VramTotal=double.NaN;
        Check(!UnchangedWhisper(old,next,out urgent,profile)&&urgent,
            "urgent right dial loss survives an ordinary left change");
        next.VramTotal=24;
        Check(!UnchangedWhisper(old,next,out urgent,profile)&&!urgent,
            "normal measurements keep the established redraw cadence");
        next.Fps=old.Fps;
        Check(!UnchangedWhisper(old,next,out urgent,profile)&&!urgent,
            "capacity-only change invalidates an otherwise unchanged reading");
        next.FrameTimingExpired=true;
        Check(!UnchangedWhisper(old,next,out urgent,profile)&&urgent &&
            !UnchangedWhisper(next,old,out urgent,profile)&&urgent, "loss and recovery of foreground frames are immediate");
        profile.PillLeft="down"; profile.PillRight="clock"; next=PillSample(); next.Time+=1000;
        Check(UnchangedWhisper(old,next,out urgent,profile)&&!urgent, "clock ignores seconds");
        old.Time+=59000; next.Time+=59000;
        Check(!UnchangedWhisper(old,next,out urgent,profile)&&urgent, "clock updates at the minute boundary");
        next.Time=old.Time; next.Down=1023;
        Check(!UnchangedWhisper(old,next,out urgent,profile)&&urgent, "a binary speed unit change refreshes immediately");
        var bar=new BarFrame();
        FillWhisper(bar,old,false,profile);
        var left=bar.PillLeft; var right=bar.PillRight;
        (profile.PillLeft,profile.PillRight)=(profile.PillRight,profile.PillLeft);
        FillWhisper(bar,old,false,profile);
        Check(bar.PillLeft==right && bar.PillRight==left, "swapping only the profile swaps both readouts");
        FillWhisper(bar,MemoryAlarm(),false,profile);
        Check(bar.CapsuleLabel=="可提交" && bar.CapsuleUnit=="MiB" && bar.CapsuleValue=="450" &&
            !bar.PillLeft.Measured && !bar.PillRight.Measured,"memory emergency replaces both selected readings");
        FillWhisper(bar,MemoryAlarm(),true,profile);
        Check(bar.CapsuleSub=="采样中断" && bar.CapsuleUnit=="" && !bar.PillLeft.Measured && !bar.PillRight.Measured,
            "offline notice wins over emergency without carrying numeric values");
        old.BrainAlert=2;
        FillWhisper(bar,old,false,profile);
        Check(bar.CapsuleUnit=="" && bar.CapsuleSub=="" && bar.PillLeft==right && bar.PillRight==left &&
            bar.Severity==2, "recovery restores the selected pair and retains a separate advisory");
    }

    // Compare complete off-screen BMP pixels. This catches both failure to
    // invalidate a cached glyph and a valid quantity falling back to a dash.
    static void VerifyPillPainter(WidgetPainter painter)
    {
        string tier = painter is BitmapPainter ? "bitmap" : painter is Renderer ? "gpu" : "lite";
        var f = new BarFrame { HorizonMode=1 };
        using var pixels = new MemoryStream();
        using var reference = new MemoryStream();
        void Paint(MemoryStream destination)
        {
            painter.Draw(f);
            destination.SetLength(0);
            if (painter is BitmapPainter cpu) cpu.Export(destination);
            else if (painter is LiteRenderer lite) lite.Export(destination);
            else ((Renderer)painter).Export(destination);
        }
        bool Equal() => reference.GetBuffer().AsSpan(0,(int)reference.Length)
            .SequenceEqual(pixels.GetBuffer().AsSpan(0,(int)pixels.Length));
        var values = PillSample();
        var extremes = PillSample();
        extremes.Available=1023d/1024; extremes.VramUsed=99.9; extremes.Down=1000*1024; extremes.Up=1023;
        extremes.P99=.01; extremes.Ping=9999; extremes.Low=9999; extremes.Fps=1000;
        var over = PillSample();
        over.Down=over.Available=over.P99=over.Low=double.MaxValue;
        var cases = PillIds.Select(id=>ReadPill(id,values))
            .Concat(new[]{"available","vram","fps","low","down","up","ping","p99"}.Select(id=>ReadPill(id,extremes)))
            .Concat(new[]{"available","low","down","p99"}.Select(id=>ReadPill(id,over))).ToArray();
        int verified=0;
        foreach (float scale in new[]{1f,1.25f,1.5f,1.75f,2f})
        foreach (string theme in ThemeManifest.Ids)
        {
            f.Width=196; f.Height=26; f.Theme=theme;
            SizeFrame(f,scale);
            f.PillRight=PillReading.Percent("GPU",42);
            foreach (var reading in cases)
            {
                f.PillLeft=PillReading.Missing(reading.Label); Paint(reference);
                f.PillLeft=reading; Paint(pixels);
                if (Equal()) throw new Exception($"Pill dropped {reading} at {scale}x in {tier}/{theme}");
                verified++;
            }
        }
        Check(verified==480,$"{tier} 480 readings with complete digits and units across three themes and five DPI levels");
        f.PillLeft=PillReading.Percent("CPU",42); Paint(reference);
        f.PillLeft=PillReading.Percent("内存",42); Paint(pixels);
        bool leftRepainted=!Equal();
        f.PillRight=PillReading.Percent("CPU",42); Paint(reference);
        Check(leftRepainted && !Equal(),$"{tier} equal digits still repaint either label independently");
        f.PillLeft=new("CPU","W",420,42); Paint(reference);
        f.PillLeft=new("CPU","°C",420,42); Paint(pixels);
        Check(!Equal(),$"{tier} same label and digits repaint a changed unit");
        f.PillLeft=new("显存","GiB",60,50); Paint(reference);
        f.PillLeft=new("显存","GiB",60,25); Paint(pixels);
        Check(!Equal(),$"{tier} same quantity repaints a changed capacity dial");
        f.PillLeft=ReadPill("clock",values); f.PillRight=ReadPill("p99",values); Paint(reference);
        f.PillLeft=default; f.PillRight=default; f.CapsuleSub="采样中断"; painter.Draw(f);
        f.CapsuleSub=""; f.PillLeft=ReadPill("clock",values); f.PillRight=ReadPill("p99",values); Paint(pixels);
        Check(Equal(),$"{tier} restored custom pill has no stale notice pixels");

        var profile = new Profile();
        var next = PillSample();
        next.Time+=1000;
        void Draw(int i)
        {
            profile.PillLeft=PillIds[i%PillIds.Length];
            profile.PillRight=PillIds[(i+7)%PillIds.Length];
            next.Cpu=i%100; next.P99=i%53+.05;
            _=UnchangedWhisper(values,next,out _,profile);
            FillWhisper(f,next,false,profile);
            painter.Draw(f);
        }
        for(int i=0;i<60;i++) Draw(i);
        long builds=painter.MaterialBuilds, before=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<240;i++) Draw(i);
        long allocated=GC.GetAllocatedBytesForCurrentThread()-before;
        Console.WriteLine($"pill={tier} count=240 threadAllocated={allocated}");
        Check(painter.MaterialBuilds==builds && (RuntimeFeature.IsDynamicCodeSupported || allocated==0),
            $"{tier} pill readout, formatting and repaint retain the material with zero AOT managed allocation");
    }
}
