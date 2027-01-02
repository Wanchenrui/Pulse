using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Pulse;

// This test assembly contains the same production sources. No public test hooks
// or on-disk saves of desktop samples are needed.
internal static class RenderProbe
{
    [DllImport("user32.dll",CharSet=CharSet.Unicode)]
    static extern nint CreateWindowExW(uint ex,string cls,string name,uint style,int x,int y,int w,int h,nint parent,nint menu,nint module,nint p);
    [DllImport("user32.dll")] static extern int DestroyWindow(nint window);
    [DllImport("user32.dll")] static extern int GetGuiResources(nint handle,int which);
    static readonly string[] Themes=ThemeManifest.Ids;

    static void Check(bool ok,string name)
    {
        if(!ok)throw new InvalidOperationException(name);
        Console.WriteLine("PASS "+name);
    }

    static BarFrame Fixture()
    {
        // All values are fictitious. The preview path does not access hardware.
        BarFrame frame = new();
        List<BarSlot> slots=new();
        int pos=0;
        void Add(int w,string style,string label,string value,string unit,string sub,float pct)
        {
            float[] h=new float[60];
            int index=slots.Count;
            for(int i=0;i<h.Length;i++)
                h[i]=(float)Math.Clamp(pct+Math.Sin(i*.54+index)*14+Math.Sin(i*1.73)*12+(i==33?45:0),0,100);
            h[^1]=pct;
            slots.Add(new(){X=pos,Width=w,Style=style,Label=label,Value=value,Unit=unit,Sub=sub,Percent=pct,History=h,
                Channel=index is 3 or 4 ? (byte)2 : (byte)1,IsGuard=index==0});
            pos+=w;
        }
        Add(154,"badge","日常办公","仅模拟","","G0",0);
        Add(135,"stack","前台应用","237","FPS","1% 189 · 240 Hz",96);
        Add(135,"spark","CPU 67°C","33","%","P 27  E 41",33);
        Add(135,"spark","GPU 75°C","82","%","216 W",82);
        Add(125,"gauge","显存  64°C","7.6","GiB","/ 12 GiB",63);
        Add(125,"gauge","内存","47","%","提交 57%",47);
        Add(140,"stack","D/F · G","43 / 52","°C","",65);
        Add(150,"stack","下载","4.7","MiB/s","↑ 574 KiB/s",58);
        Add(120,"stack","输出音量","35","%","麦克风 静音",35);
        Add(120,"gauge","无线鼠标","76","%","",76);
        Add(122,"stack","12 / 20","14:08:25","","星期日",0);
        frame.Width=pos; frame.Slots=slots.ToArray();
        return frame;
    }

    static void Theme(BarFrame frame,string key)
    {
        frame.Theme=key;frame.Height=48;
    }

    static void ScaleWidth(BarFrame f,int w)
    {
        int total=f.Width,cursor=0,acc=0;
        foreach(var cell in f.Slots)
        {
            acc+=cell.Width;
            int next=acc*w/total;
            cell.X=cursor;cell.Width=next-cursor;cursor=next;
        }
        f.Width=w;
    }

    static void Stat(string label)
    {
        using var p=Process.GetCurrentProcess();
        Console.WriteLine($"{label} WS={p.WorkingSet64/1048576d:F2}MiB privateCommit={p.PrivateMemorySize64/1048576d:F2}MiB GDI={GetGuiResources(p.Handle,0)} USER={GetGuiResources(p.Handle,1)}");
    }

    static void Bench(WidgetPainter r,BarFrame f,int count,int mode)
    {
        long start=Stopwatch.GetTimestamp(),before=GC.GetAllocatedBytesForCurrentThread();
        for(int i=0;i<count;i++)
        {
            if(mode==1)f.Slots[2].Value=(i&1)==0?"32":"34";
            if(mode==2)f.Visibility=(i&1)==0?1:.08f;
            if(mode==3)foreach(var cell in f.Slots)
            {
                cell.Value=(i&1)==0?"32":"34";
                cell.Percent=i%101;
            }
            r.Draw(f);
        }
        long bytes=GC.GetAllocatedBytesForCurrentThread()-before;
        double mean=Stopwatch.GetElapsedTime(start).TotalMilliseconds/count;
        Console.WriteLine($"mode={mode} count={count} mean={mean:F5}ms threadAllocated={bytes}");
        if(!RuntimeFeature.IsDynamicCodeSupported)Check(bytes==0,"AOT draw allocation count");
    }

    static void Windows(bool lite)
    {
        var frame=Fixture();
        Stat("before");
        nint hwnd=CreateWindowExW(lite ? 0x08080088u : 0x08200088u,"STATIC","Pulse validation",0x80000000,-30000,-30000,frame.Width,56,0,0,0,0);
        if(hwnd==0)throw new Exception("hidden window failed");
        try
        {

            long t=Stopwatch.GetTimestamp();
            using WidgetPainter r=lite?new LiteRenderer(hwnd):new Renderer(hwnd);
            Console.WriteLine($"lite={lite} deviceInit={Stopwatch.GetElapsedTime(t).TotalMilliseconds:F2}ms");
            for(int i=0;i<2;i++)foreach(string key in Themes)
            {
                Theme(frame,key);t=Stopwatch.GetTimestamp();r.Draw(frame);
                Console.WriteLine($"theme={key} pass={i+1} draw={Stopwatch.GetElapsedTime(t).TotalMilliseconds:F3}ms");
            }
            Theme(frame,"obsidian-glass");r.Draw(frame);
            Stat("after-warmup");
            Bench(r,frame,1000,0);Bench(r,frame,100,1);Bench(r,frame,100,2);Bench(r,frame,100,3);
            RejectExport(r,"window-bound");
            using var process=Process.GetCurrentProcess();
            int before=GetGuiResources(process.Handle,0);
            for(int i=0;i<40;i++){Theme(frame,Themes[i%Themes.Length]);r.Draw(frame);}
            Theme(frame,"obsidian-glass");r.Draw(frame);
            int after=GetGuiResources(process.Handle,0);
            Check(after<=before+1,$"GDI objects before/after 40 theme changes {before}/{after}");
            Stat("after-switches");
        }
        finally {DestroyWindow(hwnd);}
        Stat("released");
    }

    static unsafe void Optics()
    {
        var f=Fixture();Theme(f,"obsidian-glass");
        using var r=new Renderer(0);
        var pixels=new uint[f.Width*f.Height];Array.Fill(pixels,0xfff0f4ffu);
        fixed(uint* ptr=pixels)
        {
            f.Backdrop=(nint)ptr;
            bool refused=false;
            try {r.Draw(f);} catch (ArgumentException) {refused=true;}
            Check(refused,"renderer refuses any desktop texture");
            RejectExport(r,"synthetic backdrop");
            bool blocked=false,liteBlocked=false;
            try {Renderer.WriteBmp(f,"disallowed.bmp");}catch(ArgumentException){blocked=true;}
            try {LiteRenderer.WriteBmp(f,"disallowed-lite.bmp");}catch(ArgumentException){liteBlocked=true;}
            Check(blocked && liteBlocked && !File.Exists("disallowed.bmp") && !File.Exists("disallowed-lite.bmp"),
                "both file previews reject a supplied backdrop before file creation");
            f.Backdrop=0;
        }
        f.Visibility=1;r.Draw(f);
        using var cleared=new MemoryStream();
        r.Export(cleared);
        Check(cleared.Length==54+f.Width*f.Height*4,"clean frame export after dropping synthetic texture");
    }

    static void Export(WidgetPainter painter,Stream stream)
    {
        if(painter is LiteRenderer lite)lite.Export(stream);
        else ((Renderer)painter).Export(stream);
    }

    static void RejectExport(WidgetPainter painter,string reason,bool disposed=false)
    {
        using var output=new MemoryStream();
        output.WriteByte(0x5a);
        bool rejected=false;
        try {Export(painter,output);}
        catch(ObjectDisposedException) {rejected=disposed;}
        catch(InvalidOperationException) {rejected=!disposed;}
        Check(rejected && output.CanWrite && output.Length==1 && output.Position==1 && output.GetBuffer()[0]==0x5a,
            $"{(painter is LiteRenderer?"lite":"gpu")} rejects {reason} export with stream untouched");
    }

    static void Reload()
    {
        string name=Path.Combine(AppContext.BaseDirectory,"themes","obsidian-glass.json");
        // The runner has copied all manifests to this unique build directory.
        if(!File.Exists(name)||Path.GetFileNameWithoutExtension(Environment.ProcessPath) is not ("GraphicsProbe" or "dotnet"))
            throw new InvalidOperationException("probe manifest copy missing");
        string original=File.ReadAllText(name);
        var f=Fixture();using var r=new LiteRenderer(0);
        r.Draw(f);ulong first=r.CheckPixels(0,f.Width);
        try
        {
            void Set(string manifest,int seconds)
            {
                File.WriteAllText(name,manifest);
                File.SetLastWriteTimeUtc(name,DateTime.UtcNow.AddSeconds(seconds));
                ThemeStore.RefreshManifests();r.Draw(f);
            }
            Set("{\"base\":\"#054430\"}",2);
            ulong edited=r.CheckPixels(0,f.Width);
            Check(edited!=first,"manifest color reload");
            Set("{",4);
            Check(edited==r.CheckPixels(0,f.Width),"invalid manifest retains last valid theme");
        }
        finally {File.WriteAllText(name,original);ThemeStore.RefreshManifests();}
    }

    static void Sizes(bool pictures)
    {
        using var lite=new LiteRenderer(0);
        using var gpu=new Renderer(0);
        foreach(int width in new[]{920,1150,1380,1840,1024,800,600})
        {
            var frame=Fixture();ScaleWidth(frame,width);
            foreach(string theme in Themes)
            {
                Theme(frame,theme);
                if(width is 1150 or 1380 or 1840)frame.Height=(int)Math.Round(frame.Height*width/920d);
                lite.Draw(frame);gpu.Draw(frame);
                _=lite.CheckPixels(0,width);
                if(pictures)
                {
                    LiteRenderer.WriteBmp(frame,$"lite-{width}-{theme}.bmp");
                    Renderer.WriteBmp(frame,$"gpu-{width}-{theme}.bmp");
                }
            }
        }
        Console.WriteLine("PASS both tiers, three themes, seven widths and DPI variants");
    }

    static void Streams()
    {
        using var lite=new LiteRenderer(0);
        using var gpu=new Renderer(0);
        var f=Fixture();
        using var output=new MemoryStream();
        RejectExport(lite,"before first draw");
        RejectExport(gpu,"before first draw");
        foreach(string key in Themes)
        {
            Theme(f,key);
            foreach(WidgetPainter renderer in new WidgetPainter[]{lite,gpu})
            {
                bool Paint()
                {
                    renderer.Draw(f);
                    output.SetLength(0);
                    if(renderer==lite)lite.Export(output);else gpu.Export(output);
                    byte[] bytes=output.GetBuffer();
                    return output.CanWrite && output.Length==54+f.Width*f.Height*4 &&
                        bytes[0]==66 && bytes[1]==77 && BitConverter.ToInt32(bytes,18)==f.Width &&
                        BitConverter.ToInt32(bytes,22)==-f.Height;
                }
                if(!Paint())throw new InvalidOperationException("invalid BMP stream");
                var original=output.ToArray();
                f.Slots[3].Hover=true; f.Slots[3].Value="99";
                bool changed=Paint() && !original.AsSpan().SequenceEqual(output.GetBuffer().AsSpan(0,original.Length));
                f.Slots[3].Hover=false;f.Slots[3].Value="82";
                bool recovered=Paint() && original.AsSpan().SequenceEqual(output.GetBuffer().AsSpan(0,original.Length));
                if(!changed || !recovered)throw new InvalidOperationException("stream incremental mismatch on "+key);
            }
        }
        foreach(WidgetPainter r in new WidgetPainter[]{lite,gpu})
        {
            using var readOnly=new MemoryStream(new byte[4],false);
            bool denied=false,missing=false;
            try {Export(r,readOnly);}catch(ArgumentException){denied=true;}
            try {Export(r,null);}catch(ArgumentNullException){missing=true;}
            Check(denied && missing && readOnly.Position==0 && readOnly.Length==4,
                $"{(r==lite?"lite":"gpu")} rejects null and read-only destinations");
            r.Dispose();
            RejectExport(r,"after disposal",true);
        }
        Console.WriteLine("PASS both BMP stream encoders, dimensions, mutability and full pixel recovery");
    }

    static void PillAndDrawer(bool pictures)
    {
        using var lite = new LiteRenderer(0);
        using var gpu = new Renderer(0);
        HudBladeFrame drawer = new()
        {
            Metric="显存占用", Value="7.6 GiB", Unit="GiB",
            Details=["NVIDIA · 75°C · 216 W", "显存 7.6 / 12 GiB · 结温 64°C", "视频解码 12% · 视频编码 0%"],
            Cpu="33%", Temperature="67°C", Power="87 W", Frequency="5.6 GHz", CoreCount=28, PCore="35%", ECore="30%",
            Fps="59.9", Low="1% Low   54.1 FPS", P99="19.3", Source="前台应用 · DXGI",
            Stage="自动调度    观察中", Progress="样本段　自然观测 286　轻度让路 1　移至能效核 0", FeedbackCount="反馈 0 次",
            Intent="后台计算合计不到 0.8 核", Action="未调整后台进程", Outcome="本轮没有可比较的结果",
            Thermal="缺少可信的封装温度，温控只读", Clock="14:08:25", CanInspect=true,
            Target="最近调整    compiler.exe", CanProtect=true, FeedbackKey="Ctrl+Alt+B"
        };
        for(int i=0;i<28;i++)
        {
            drawer.CoreLoads[i]=i*37%100;
            drawer.CoreEfficiency[i]=(byte)(i<16?1:0);
            drawer.Parked[i]=(byte)(i==15?1:0);
        }
        for(int i=0;i<60;i++)
        {
            drawer.FpsHistory[i]=i==12?float.NaN:i==41?26f:59.9f+MathF.Sin(i*.7f)*2;
            drawer.P99History[i]=i==12?float.NaN:i==41?42f:19.3f+MathF.Sin(i*.82f)*2;
            drawer.History[i]=i==9?float.NaN:MathF.Sin(i*.48f)*.8f+i/18f+4;
            drawer.LowHistory[i]=i==12?float.NaN:i==41?13.4f:54.1f;
            drawer.Times[i]=new DateTimeOffset(2026,12,20,14,8,25,TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026,12,20))).ToUnixTimeMilliseconds()-(59-i)*1000L;
        }
        foreach(string key in Themes)
        foreach(float scale in new[]{1f,1.25f,1.5f,1.75f,2f})
        foreach(int tab in new[]{-1,0,1,2,3})
        {
            bool pill = tab == -1;
            drawer.Tab = tab;
            var f = new BarFrame
            {
                Width=HudGeometry.Px(pill ? HudGeometry.PillWidth : HudGeometry.PanelWidth,scale),
                Height=HudGeometry.Px(pill ? HudGeometry.PillHeight : HudGeometry.PanelHeight,scale),
                DpiScale=scale,Theme=key,HorizonMode=pill?1:3,
                PillLeft=PillReading.Percent("CPU",18),PillRight=PillReading.Percent("GPU",42),Drawer=drawer
            };
            foreach(WidgetPainter painter in new WidgetPainter[]{lite,gpu})
            {
                painter.Draw(f);
                long builds = painter.MaterialBuilds;
                painter.Draw(f);
                if (painter.MaterialBuilds != builds) throw new Exception("static material changed");
                if(painter==lite) _=lite.CheckPixels(0,f.Width);
                if(pictures && scale is 1f or 1.25f)
                {
                    using var destination=File.Create($"{(painter==lite?"lite":"gpu")}-{key}-{scale*100:0}-{(pill?"pill":"tab"+tab)}.bmp");
                    Export(painter,destination);
                    if(!pill && scale==1.25f)
                    {
                        drawer.Core=9;
                        drawer.Cursor=41;
                        drawer.Held=tab is 0 or 2;
                        if(tab==3)drawer.Hover=HudBlade.Feedback;
                        painter.Draw(f);
                        using var probe=File.Create($"{(painter==lite?"lite":"gpu")}-{key}-125-probe{tab}.bmp");
                        Export(painter,probe);
                        if(tab==3)
                        {
                            drawer.Pressed=HudBlade.Feedback;
                            painter.Draw(f);
                            using var down=File.Create($"{(painter==lite?"lite":"gpu")}-{key}-125-pressed.bmp");
                            Export(painter,down);
                        }
                        drawer.Cursor=drawer.Core=drawer.Hover=drawer.Pressed=-1;
                        drawer.Held=false;
                    }
                }
            }
        }
        Console.WriteLine("PASS pill, four native drawer tabs, three themes, five DPI levels, both graphics tiers");
        using var bitmap = new BitmapPainter(0);
        foreach (WidgetPainter painter in new WidgetPainter[]{lite, gpu, bitmap})
        {
            SweepDrawer(painter, drawer);
            ScopePixels.Run(painter);
        }
        ProbeJumps(drawer);
    }

    // Exercise the formatting path too. Comparing two static frames would
    // miss allocations during probing, changing core readings and clock text.
    static void SweepDrawer(WidgetPainter painter, HudBladeFrame drawer)
    {
        var f = new BarFrame { Width=650, Height=450, DpiScale=1.25f, HorizonMode=3, Drawer=drawer };
        string tier = painter is LiteRenderer ? "lite" : painter is BitmapPainter ? "bitmap" : "gpu";
        for (int tab = 0; tab < 4; tab++)
        {
            drawer.Tab = tab;
            drawer.Held = tab is HudBlade.Metric or HudBlade.Pacing;
            void Draw(int i)
            {
                drawer.Cursor = drawer.Held ? i : -1;
                drawer.Core = tab == HudBlade.Cpu && i % 5 != 0 ? i % drawer.CoreCount : -1;
                drawer.Hover = tab == HudBlade.Brain && i % 2 != 0 ? HudBlade.Feedback : -1;
                painter.Draw(f);
            }
            Draw(0); Draw(1); Draw(12);
            long start = Stopwatch.GetTimestamp(), before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < ScopeLayout.Points; i++) Draw(i);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds / ScopeLayout.Points;
            Console.WriteLine($"drawer={tier} tab={tab} count={ScopeLayout.Points} mean={elapsed:F4}ms threadAllocated={bytes}");
            if (!RuntimeFeature.IsDynamicCodeSupported) Check(bytes == 0, "AOT drawer sweep without managed allocations");
        }
    }

    static void ProbeJumps(HudBladeFrame f)
    {
        f.Tab=HudBlade.Pacing; f.CanInspect=true; f.Held=false; f.Notice="";
        Array.Fill(f.P99History, float.NaN);
        Check(ScopeLayout.Hit(f, 400, 282) < 0, "missing P99 has no clickable jump");
        f.P99History[41] = 42; f.P99History[22] = 500; f.Times[22] = 0;
        Check(ScopeLayout.JumpIndex(f, HudBlade.Peak) == 41 && ScopeLayout.Hit(f,400,282) == HudBlade.Peak,
            "an untimed maximum is not selectable");
        f.Notice="确认";
        Check(ScopeLayout.Hit(f, 400, 282) < 0, "a note covering the jump prevents a click through it");
        var clock = ScopeLayout.ResumeButton;
        float x = clock.X + clock.W / 2, y = clock.Y + clock.H / 2;
        Check(ScopeLayout.Hit(f, x, y) < 0, "live time is display-only");
        f.Held=true; f.Cursor=41;
        Check(ScopeLayout.Hit(f, x, y) == HudBlade.Resume && HudBlade.Hit(x, y, true) < 0 &&
            ScopeLayout.Hit(f, clock.X - .1f, y) < 0 && ScopeLayout.Hit(f, clock.X + clock.W, y) < 0 &&
            ScopeLayout.Hit(f, x, clock.Y - .1f) < 0 && ScopeLayout.Hit(f, x, clock.Y + clock.H) < 0,
            "only the visible clock area resumes and it does not overlap any other action");
        string end = f.Clock;
        f.Clock="";
        Check(ScopeLayout.Hit(f, x, y) < 0, "a hidden clock cannot resume a trace");
        f.Clock=end;
        f.Notice=""; f.Offline=true;
        Check(ScopeLayout.Hit(f, 400, 282) < 0 && ScopeLayout.Hit(f, 200, 88) < 0 && ScopeLayout.Hit(f,x,y) < 0,
            "an offline history cannot be inspected, jumped to or resumed");
        ProbeCoreMap(f);
    }

    static void ProbeCoreMap(HudBladeFrame f)
    {
        Span<int> ids = stackalloc int[64];
        f.Tab=HudBlade.Cpu; f.Offline=false; f.CanInspect=false;
        foreach(int classes in new[]{1,2,3})
        foreach(float scale in new[]{1f,1.25f,1.5f,1.75f,2f})
        for(int n=1;n<=64;n++)
        {
            f.CoreCount=n;
            for (int i=0;i<n;i++) f.CoreEfficiency[i]=(byte)(i%classes);
            int split=ScopeLayout.Group(f,ids);
            if (Math.Min(n,classes) != 2 && split != n)
                throw new InvalidOperationException("Ambiguous CPU classes were split");
            for(int i=0;i<n;i++)
            {
                var box=ScopeLayout.Cell(i,split,n);
                float x=HudGeometry.Px(box.X+box.W/2,scale)/scale;
                float y=HudGeometry.Px(box.Y+box.H/2,scale)/scale;
                if (ScopeLayout.CoreAt(f,x,y) != ids[i] || ScopeLayout.Hit(f,x,y) >= 0)
                    throw new InvalidOperationException("Core and chart hit areas disagree");
            }
        }
        Console.WriteLine("PASS all 1-64 processor maps, one to three efficiency classes and five DPI levels");
    }

    static int Main(string[] args)
    {
        try
        {
            ThemeStore.RefreshManifests();Windows(true);GraphicsChecks.Run(Check);Reload();
            Windows(false);Optics();Streams();Sizes(args.Contains("previews"));PillAndDrawer(args.Contains("previews"));HitProbe.Run();
            return 0;
        }
        catch(Exception e){Console.WriteLine("FAIL "+e);return 1;}
    }
}
