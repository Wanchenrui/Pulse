using System.Diagnostics;
namespace Pulse;
static unsafe partial class Shell
{
    static int CompareStill()
    {
        if (!App.Testing || !App.Offscreen) return 1;
        ThemeStore.RefreshManifests();
        using var process=Process.GetCurrentProcess();
        int pairs=0;
        double maxMean=0, maxLarge=0;
        foreach (bool cpu in new[]{true,false})
        {
            using WidgetPainter painter=cpu?new BitmapPainter(0):new Renderer(0);
            foreach (var scale in new[]{1f,1.25f,1.5f,2f})
            foreach (var key in ThemeManifest.Ids)
            {
                var f=new BarFrame { Theme=key, Width=196, Height=26, HorizonMode=1, CapsuleLabel="17%", CapsuleValue="42%" };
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
                f.CapsuleLabel="100%"; f.CapsuleValue="3%"; f.Severity=2; f.CapsuleHover=true;
                Write("hover");
                var p=new Settings().Profiles[0];p.Theme=key;
                Layout(f,p,App.Latest,App.Board,1800);
                SizeFrame(f,scale);
                f.HorizonMode=2;
                Write("bar");
                f=new BarFrame {Theme=key, Width=520, Height=360, HorizonMode=3, Drawer=new HudBladeFrame {
                    Tab=HudBlade.Cpu,Cpu="42%",PCore="48%",ECore="32%",Temperature="67 °C",Power="65 W",
                    Frequency="5.3 GHz",CoreCount=28
                }};
                for(int i=0;i<28;i++)
                {
                    f.Drawer.CoreLoads[i]=(i*13+3)%100;
                    f.Drawer.CoreEfficiency[i]=i<16?(byte)1:(byte)0;
                }
                SizeFrame(f,scale);
                Write("drawer");
            }
            process.Refresh();
            Console.WriteLine($"CPU={cpu} ws={process.WorkingSet64/1048576d:F2} private={process.PrivateMemorySize64/1048576d:F2} threads={process.Threads.Count}");
        }
        Console.WriteLine($"appearance pairs={pairs} worst mean={maxMean:F3}/255 worst fraction over 32={maxLarge:F6}");
        Check(pairs==48,"four views, four DPI settings and three themes match across both vector surfaces");
        return 0;
    }
}
