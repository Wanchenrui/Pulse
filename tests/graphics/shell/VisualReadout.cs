namespace Pulse;

static unsafe partial class Shell
{
    // Local 4.2 style profile IDs and synthetic readings, without touching any
    // installed settings or user data. Exercise the actual slot width allocator.
    static void ReadoutPictures()
    {
        var p = new Settings().Profiles;
        p[0].Theme = "industrial";
        p[1].Theme = "nano";
        p[1].Slots = [new("guard", "label",150), new("fps","label"), new("low","label"),
            new("memory","label"), new("cpu","label",149), new("gpu","label",149),
            new("vram","label"), new("spikes","label",118), new("battery","label")];
        p[2].Theme = "porcelain-light";
        var overflow = new Profile
        {
            Theme="porcelain-light", Slots = [
                new("guard","badge"),new("fps","stack"),new("cpu","spark"),new("gpu","spark"),
                new("cpuMHz","stack"),new("vram","gauge"),new("memory","gauge"),new("drives","stack"),
                new("down","stack"),new("up","stack"),new("disk1Ops","label"),new("p99","number"),
                new("gpuPower","label"),new("workerMiB","number"),new("audio","label"),
                new("battery","gauge"),new("ping","stack"),new("clock","stack")
            ]
        };
        var board = new TelemetryBlackboard();
        Sample s = null;
        var instant = new DateTimeOffset(new DateTime(2026,12,20,14,8,25,DateTimeKind.Local)).ToUnixTimeMilliseconds();
        for (int i = 0; i < 60; i++)
        {
            s = new Sample
            {
                Time=instant-(59-i)*1000, Cpu=i == 59 ? 33 : 32 + Math.Sin(i/4.0)*15 + i%7,
                Gpu=i == 59 ? 82 : i==19 ? 32 : 74 + Math.Sin(i/3.0)*8, PCore=47, ECore=16,
                GpuTemp=75, VramTemp=64, GpuPower=216, CpuMHz=5600, Memory=47, VramUsed=7.6, VramTotal=12,
                Fps=237, Low=189, P99=6.3, FrameSource="前台应用", ForegroundFrames=true, FrameCount=236, Hz=240,
                Disk1Temp=43, Disk2Temp=52, DiskCount=2, Disk1Label="D/F", Disk2Label="G", Disk1Ops=77,
                Volume=35, Battery=76, BatteryName="无线鼠标", Down=i == 59 ? 4780 : i*73%3900, Up=574,
                Ping=23, Jitter=1.2, ProxyPing=45.1, ProxyLoss=0, ProxyJitter=3, Loss=0,
                TunDown=150, NetTop="example.exe 4 MiB/s", SceneName="日常办公",
                BrainStatus="温控只读", Authority="Active", RuleFlags=1
            };
            board.Push(s);
        }
        using var cpu = new BitmapPainter(0);
        using var lite = new LiteRenderer(0);
        foreach(float scale in new[]{1f,1.25f,1.5f,1.75f,2f})
        {
            void Save(string label, BarFrame f)
            {
                SizeFrame(f,scale);
                string path = $"{label}-{(int)(scale*100)}.bmp";
                cpu.Draw(f); lite.Draw(f);
                using var pic=File.Create("cpu-"+path); cpu.Export(pic);
                using var fallback=File.Create("lite-"+path); lite.Export(fallback);
            }
            void SampleBar(Profile profile, string label, int width, Sample sample, int selected=-1)
            {
                var f = new BarFrame();
                Layout(f,profile,sample,board,width);
                if (selected>=0) f.Slots[selected].Selected=true;
                Save(label,f);
            }
            SampleBar(p[0],"daily",1800,s);
            SampleBar(p[1],"game",1800,s);
            SampleBar(p[2],"network",1800,s);
            SampleBar(p[0],"selected",1800,s,2);
            var load = new Sample
            {
                Time=s.Time, Cpu=100, Gpu=100, CpuTemp=100, GpuTemp=100, GpuPower=411, VramTemp=101,
                CpuStamp=s.Time, CpuSource="HWiNFO · DTS", RuleFlags=5,
                Memory=100, VramUsed=11.9, VramTotal=12, CpuMHz=5999, P99=1584.22, WorkerMiB=102400,
                FrameSource="测试程序很长的中文名称", Fps=1000, Low=111, ForegroundFrames=true, FrameCount=1500,
                DiskCount=2, Disk1Temp=84, Disk2Temp=73, Disk1Label="D/F", Disk2Label="G", Disk1Ops=121130,
                Down=999.9*1024, Up=876*1024, Volume=100, Battery=100, BatteryName="无线设备名称超长", Ping=999.9,
                Severity=3, Warning="温度过高", Spikes=226, SceneName="压力测试"
            };
            SampleBar(p[1],"stress",1800,load);
            SampleBar(overflow,"narrow",1024,load);
            SampleBar(overflow,"max",1800,load);
            foreach(string kind in ThemeManifest.Ids)
            {
                var f=new BarFrame{Width=196,Height=26,HorizonMode=1,
                    PillLeft=PillReading.Percent("CPU",100),PillRight=PillReading.Percent("GPU",100),Theme=kind};
                Save("full-"+kind,f);
                Save("empty-"+kind,new(){Width=196,Height=26,HorizonMode=1,Theme=kind});
                void Pair(string name, string left, string right, Sample sample, int width = 196)
                {
                    var compact = new BarFrame { Width=width, Height=26, HorizonMode=1, Theme=kind };
                    FillWhisper(compact, sample, false, new() { PillLeft=left, PillRight=right });
                    Save("pair-"+name+"-"+kind,compact);
                }
                var extra = new Sample { CpuPower=71, CpuTemp=63, GpuPower=s.GpuPower, GpuTemp=s.GpuTemp,
                    Total=32, Available=10.45, Commit=67.9, Memory=s.Memory, VramUsed=s.VramUsed, VramTotal=s.VramTotal };
                Pair("power","cpuPower","gpuPower",extra);
                Pair("temp","cpuTemp","gpuTemp",extra);
                Pair("game","fps","low",s);
                Pair("latency","p99","clock",s);
                Pair("memory","memory","commit",extra);
                Pair("space","available","vram",extra);
                Pair("network","down","up",s);
                Pair("links","ping","proxyPing",s);
                Pair("audio","audio","battery",s);
                Pair("reversed","gpu","cpu",s);
                Pair("missing","fps","vram",new());
                Pair("limited","clock","gpu",s,128);
                Pair("narrow","p99","gpu",s,96);
                Pair("max","p99","down",load);
                var edge = new Sample { Available=1023d/1024, Total=32, VramUsed=99.9, VramTotal=128,
                    Up=.002, Down=1023, Low=9999, ForegroundFrames=true, FrameCount=200, P99=.01 };
                Pair("dense","available","vram",edge);
                Pair("small","down","up",edge);
                Pair("fine","low","p99",edge);
                edge.Down=double.MaxValue;
                edge.Available=double.MaxValue;
                Pair("limit","available","down",edge);
                void Danger(string label, Sample sample, int width = 196)
                {
                    var pill = new BarFrame { Width = width, Height = 26, HorizonMode = 1, Theme = kind };
                    FillWhisper(pill, sample, false);
                    Save(label + "-" + kind, pill);
                }
                Danger("commit", MemoryAlarm());
                Danger("physical", MemoryAlarm(8192, 220));
                Danger("fraction", MemoryAlarm(.98));
                Danger("commit4", MemoryAlarm(1536, 2560, 64));
                Danger("compact", MemoryAlarm(8192, 220), 128);
                Danger("tight", MemoryAlarm(1536, 2560, 64), 96);
                Danger("tiny", MemoryAlarm(), 72);
                var balance = MemoryAlarm();
                balance.Memory = 80; balance.Time = s.Time;
                var fields = new Profile { Theme = kind, Slots = [new("guard", "number"),
                    new("memory", "badge"), new("commit", "gauge"), new("cpu", "label")] };
                SampleBar(fields, "alarm-" + kind, 480, balance);
                var ram = MemoryAlarm(8192, 220);
                ram.Memory = 98; ram.Time = s.Time;
                SampleBar(fields, "ram-" + kind, 480, ram);
            }
        }
        Console.WriteLine("PASS width allocation and full-scale readings, five DPI levels, CPU and Lite exports");
    }
}
