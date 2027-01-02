using System.Diagnostics;
namespace Pulse;
static unsafe partial class Shell
{
    static int CompareStill()
    {
        if (!App.Testing || !App.Offscreen) return 1;
        ThemeStore.RefreshManifests();
        VerifyMemoryNotice();
        VerifyPillSettings();
        VerifyPillValues();
        VerifyPillTransitions();
        using var process=Process.GetCurrentProcess();
        int pairs=0;
        double maxMean=0, maxLarge=0;
        foreach (bool cpu in new[]{true,false})
        {
            using WidgetPainter painter=cpu?new BitmapPainter(0):new Renderer(0);
            VerifyPillPainter(painter);
            foreach (var scale in new[]{1f,1.25f,1.5f,1.75f,2f})
            foreach (var key in ThemeManifest.Ids)
            {
                var f=new BarFrame { Theme=key, Width=196, Height=26, HorizonMode=1,
                    PillLeft=PillReading.Percent("CPU",17), PillRight=PillReading.Percent("GPU",42) };
                SizeFrame(f,scale);
                void Write(string id)
                {
                    painter.Draw(f);
                    string name=$"{id}-{key}-{(int)(scale*100)}.bmp";
                    using var file=new MemoryStream();
                    if(painter is BitmapPainter b) b.Export(file); else ((Renderer)painter).Export(file);
                    byte[] pixels=file.ToArray();
                    File.WriteAllBytes((cpu?"cpu-":"gpu-")+name,pixels);
                    if(cpu) return;
                    byte[] reference=File.ReadAllBytes("cpu-"+name);
                    if(reference.Length!=pixels.Length || reference.Length!=54+f.Width*f.Height*4)
                        throw new Exception("Unexpected bitmap dimensions for "+name);
                    // The CPU matte is the theme base and Export composites
                    // GPU alpha on a dark matte. Compare interior geometry and
                    // glyphs with a tolerance for this small color shift.
                    int edge=Math.Min(f.Height/2,HudGeometry.Px(20,scale));
                    long total=0,large=0,count=0;
                    int min=255,max=0;
                    for(int y=2;y<f.Height-2;y++)
                    for(int x=edge;x<f.Width-edge;x++)
                    for(int i=0;i<3;i++)
                    {
                        int index=54+(x+y*f.Width)*4+i;
                        int delta=Math.Abs(reference[index]-pixels[index]);
                        total+=delta; count++;
                        if(delta>32) large++;
                        min=Math.Min(min,reference[index]); max=Math.Max(max,reference[index]);
                    }
                    if(max-min<80 || count==0 || total>8*count || large*100>count)
                        throw new Exception("Appearance mismatch for "+name);
                    maxMean=Math.Max(maxMean,total/(double)count);
                    maxLarge=Math.Max(maxLarge,large/(double)count);
                    pairs++;
                }
                Write("pill");
                f.PillLeft=PillReading.Percent("CPU",100); f.PillRight=PillReading.Percent("GPU",3);
                f.Severity=2; f.CapsuleHover=true;
                Write("hover");
                var p=new Settings().Profiles[0];p.Theme=key;
                Layout(f,p,App.Latest,App.Board,1800);
                SizeFrame(f,scale);
                f.HorizonMode=2;
                Write("bar");
                var d = new HudBladeFrame {
                    Tab=HudBlade.Cpu,Cpu="42%",PCore="48%",ECore="32%",Temperature="67 °C",Power="65 W",
                    Frequency="5.3 GHz",CoreCount=28,Clock="14:08:25",TemperatureSource="温度　Intel DTS · PawnIO",
                    FeedbackKey="Ctrl+Alt+B", CanProtect=true, Target="最近调整    compiler.exe",
                    Metric="物理内存", Unit="%", Stage="自动调度    观察中", FeedbackCount="反馈 1 次",
                    Progress="样本段　自然观测 3127　轻度让路 8　移至能效核 2",
                    Intent="等待同一批任务下的第二段独立慢帧    2.4 / 5 秒",
                    Action="未调整后台进程", Outcome="本轮没有可比较的结果", Thermal="封装 67°C    判断 G0    Intel DTS · PawnIO",
                    Fps="237", P99="6.3", Low="1% Low    189 FPS", Source="前台应用   DXGI"
                };
                f=new BarFrame {Theme=key, Width=HudGeometry.PanelWidth, Height=HudGeometry.PanelHeight, HorizonMode=3, Drawer=d};
                for(int i=0;i<28;i++)
                {
                    d.CoreLoads[i]=(i*13+3)%100;
                    d.CoreEfficiency[i]=i<16?(byte)1:(byte)0;
                }
                d.CoreLoads[21]=float.NaN; d.Parked[15]=1;
                SizeFrame(f,scale);
                Write("drawer");
                d.Core=9; d.Pinned=true; Write("processor");
                d.Core=-1; d.Pinned=false;
                d.CoreCount=32; Array.Fill(d.CoreEfficiency, (byte)1);
                d.CoreLoads[27]=99; Write("uniform32");
                d.CoreCount=64;
                for(int i=32;i<64;i++)
                {
                    d.CoreEfficiency[i]=0;
                    d.CoreLoads[i]=(i*7+11)%96;
                }
                d.CoreLoads[63]=100; Write("hybrid64");
                long end=new DateTimeOffset(new DateTime(2026,12,20,14,8,25,DateTimeKind.Local)).ToUnixTimeMilliseconds();
                for (int i=0;i<ScopeLayout.Points;i++)
                {
                    bool gap=i is 13 or 14;
                    d.Times[i]=gap?0:end-(ScopeLayout.Points-1-i)*1000L;
                    d.History[i]=gap?float.NaN:50+MathF.Sin(i*.31f)*8+i*.3f;
                    d.FpsHistory[i]=gap?float.NaN:i==41?96:235+MathF.Sin(i*.48f)*3;
                    d.P99History[i]=gap?float.NaN:i==41?26:6.3f+MathF.Sin(i*.57f)*.9f;
                    d.LowHistory[i]=gap?float.NaN:i==41?47.3f:189;
                }
                d.Tab=HudBlade.Metric; d.CanInspect=d.Held=true; d.Cursor=41;
                Write("metric");
                d.Cursor=0; Write("oldest");
                d.Tab=HudBlade.Pacing;
                d.Cursor=41;
                Write("frame");
                d.Cursor=14;
                Write("gap");
                d.Cursor=59; d.P99History[59]=float.NaN;
                Write("partial");
                d.Hover=HudBlade.Resume;
                Write("resume");
                d.Hover=-1;
                d.ResetInspection(); d.FramesUnavailable=true; d.Source="前台帧采集受限";
                Write("no-frames");
                d.Tab=HudBlade.Brain;
                Write("scheduler");
                d.AlertLevel=3; d.Warning="内存告急"; d.WarningDetail="可提交 450 MiB，请先保存工作";
                d.CanProtect=false; d.FeedbackKey="Ctrl+Alt+Shift+B";
                Write("warning");
            }
            process.Refresh();
            Console.WriteLine($"CPU={cpu} ws={process.WorkingSet64/1048576d:F2} private={process.PrivateMemorySize64/1048576d:F2} threads={process.Threads.Count}");
        }
        using (var lite = new LiteRenderer(0)) VerifyPillPainter(lite);
        Console.WriteLine($"appearance pairs={pairs} worst mean={maxMean:F3}/255 worst fraction over 32={maxLarge:F6}");
        Check(pairs==240,"sixteen views, five DPI settings and three themes match across both vector surfaces");
        ReadoutPictures();
        return 0;
    }
}
