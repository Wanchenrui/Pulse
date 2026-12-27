using System.Diagnostics;
using System.Text.Json;

namespace Pulse;

static class Checks
{
    public static readonly string[] Themes=["obsidian-glass","porcelain-light","tactical-oled"];
    static readonly List<string> results=[];
    static void Check(bool ok,string name){if(!ok)throw new Exception(name);results.Add("PASS "+name);}
    static void CheckMediaScreens()
    {
        Check(!DesktopSurfaces.Covers(-8,-8,2568,1448,-1440,-400,0,2160)&&
            DesktopSurfaces.Covers(-720,100,1080,800,-1440,-400,0,2160)&&
            DesktopSurfaces.Covers(-720,100,1080,800,0,0,2560,1440),
            "spanning windows cover two monitors while maximized resize borders do not");
        using var graph=new ProcessBook();
        graph.All[11]=new(11,11,"chrome.exe");
        graph.All[12]=new(12,12,"chrome.exe"){Parent=11};
        graph.All[13]=new(13,13,"wallpaper64.exe");
        graph.All[14]=new(14,14,"player.exe");
        var media=new MediaTracker();
        var setup=new Settings();
        Sample Observe(long now,params VisibleSurface[] windows)
        {
            var s=new Sample{Surfaces=windows,ForegroundPid=11,DecodePids=[12,13,14],
                ForegroundFrames=true,PresentPid=12,FrameChain=7,Fps=60,P99=17};
            media.Resolve(s,graph.All,now,true,now);
            media.Finish(s,graph,setup,now);
            return s;
        }
        var w1=new VisibleSurface(11,1,120,false);
        var w2=new VisibleSurface(11,2,120,false);
        var good=Observe(1000,w1,w2,new(13,3,130,true));
        Check(good.MediaForeground&&good.VideoActive&&good.MediaPresenterPid==12&&good.MediaFps==60&&
            good.ProtectedMonitors.AsSpan().SequenceEqual(new nint[]{1,2})&&media.PresenterBirths.AsSpan().SequenceEqual(new long[]{12}),
            "a single spanning window protects both displays and disregards wallpaper decoding");
        var secondary=new Sample{ForegroundPid=15,Surfaces=[w1,w2],DecodePids=[12],
            MediaPresenterPid=12,MediaFps=60,MediaP99=17,MediaChain=99};
        media.Resolve(secondary,graph.All,1200,true,1200);
        media.Finish(secondary,graph,setup,1200);
        Check(secondary.SecondaryPresenterVerified&&secondary.MediaFps==60&&secondary.MediaChain==99&&
            !secondary.MediaForeground&&!secondary.ForegroundFrames,"stable media presenter survives focus changes as playback evidence only");
        graph.All[12]=new(12,222,"chrome.exe"){Parent=11};
        media.Resolve(secondary,graph.All,1300,true,1300);
        media.Finish(secondary,graph,setup,1300);
        Check(!secondary.SecondaryPresenterVerified&&double.IsNaN(secondary.MediaFps)&&secondary.MediaPresenterPid==0,
            "process graph rejects stale video observation after PID reuse");
        var mixed=Observe(2000,w1,new(14,3,131,false),new(11,2,122,false));
        Check(mixed.VideoActive&&mixed.MediaPlayback&&!mixed.MediaForeground&&!mixed.SecondaryPresenterVerified&&
            mixed.ProtectedMonitors.Length==3&&mixed.MediaPresenterPid==0&&double.IsNaN(mixed.MediaFps)&&media.Background.Length==0,
            "ambiguous multi-window browser protects both displays without attributing scroll FPS to video");
        var secondWindow=new VisibleSurface(11,1,193,false);
        foreach(var windows in new[]{new[]{w1,w2,secondWindow},new[]{secondWindow,w1,w2},new[]{w1,secondWindow,w2}})
        {
            var overlap=Observe(2200,windows);
            Check(overlap.VideoActive&&!overlap.MediaForeground&&double.IsNaN(overlap.MediaFps)&&media.Background.Length==0,
                "spanning browser plus another window on the first display, independent of order");
        }
        var unrelated=new Sample{Surfaces=[w1,w2,secondWindow,new(14,3,131,false)],ForegroundPid=14,
            DecodePids=[12,14],ForegroundFrames=true,PresentPid=14,FrameChain=8,Fps=24,P99=42};
        media.Resolve(unrelated,graph.All,2500,true,2500);
        media.Finish(unrelated,graph,setup,2500);
        Check(unrelated.MediaForeground&&unrelated.MediaPresenterPid==14&&unrelated.MediaFps==24&&
            unrelated.ProtectedMonitors.Length==3,"a different ambiguous browser does not suppress a unique foreground player");
        var held=Observe(4000);
        Check(!held.VideoActive&&held.ProtectedMonitors.Length==3&&double.IsNaN(held.MediaFps),
            "screen protection survives a short gap without inventing video evidence");
        Check(Observe(12000).ProtectedMonitors.Length==0,"screen protection expires after stable inactivity");
        graph.All[14]=new(14,14,"PotPlayer.exe");
        var software=new Sample{Scene="Media",ForegroundPid=14,Surfaces=[new(14,1,180,false),new(14,2,180,false)]};
        media.FinishScreens(software,graph.All,true,setup,13000);
        Check(software.VideoActive&&software.ProtectedMonitors.Length==2&&double.IsNaN(software.MediaFps),
            "software player fallback covers both monitors without inventing frame evidence");
    }
    static void CheckFeedbackHistory()
    {
        var history=new StutterHistory();
        var s=new Sample{Time=10000,Locked=false,MediaP99=900,P99=500,MediaPresenterPid=11,
            TopCpu="name-that-must-not-appear.exe",Problem="unrelated-note",AudioGlitches=20};
        history.Observe(s,10000,null);
        string Read(long at)=>string.Join(" ",history.Describe(at));
        string none=Read(10100);
        Check(none.Contains("播放 缺测，前台 缺测")&&none.Contains("音频中断增加 缺测")&&
            !none.Contains(s.TopCpu)&&!none.Contains(s.Problem),"feedback omits identities and never borrows inactive presenters");
        Check(history.Describe(10200).Length==0,"feedback context coalesces repeated hotkeys");
        var blank=history.Clip(10100);
        Check(blank?.Points is [{Length:11}]&&blank.Points[0][1]==-1&&blank.Points[0][2]==-1&&
            blank.Points[0][7]==-1&&blank.Points[0][8]==-1&&blank.Points[0][9]==0,"feedback timeline preserves missing signals");
        for(int i=0;i<30;i++)
        {
            s.Time=11000+i*1000;
            s.MediaP99=i<14?200:42;s.VideoActive=true;s.OverlayProtected=true;
            s.P99=17;s.FrameCount=70;s.ForegroundFrames=true;
            s.AudioEventsAvailable=true;s.AudioGlitches=i<27?51:52;
            s.Leases=i==25?1:0;
            history.Observe(s,s.Time,new(){ObservedSample=s.Time-1000,Overlay="avoiding",Draws=9});
        }
        string full=Read(40100);
        var replay=history.Clip(40100);
        var text=JsonSerializer.Serialize(new DecisionTrace{Rule="USER_CONTEXT",Replay=replay},Json.Default.DecisionTrace);
        var restored=JsonSerializer.Deserialize(text,Json.Default.DecisionTrace).Replay;
        Check(restored is { Version:1, Points.Length:15 }&&restored.Points[0][0]==14100&&restored.Points[^1][0]==100&&
            restored.Points.Count(r=>(r[9]&1)!=0)==1&&restored.Points[13][7]==0&&restored.Points[12][7]==1&&
            restored.Points[1][1]==420&&restored.Points[1][8]==0&&text.Length<3000&&
            !text.Contains(s.TopCpu)&&!text.Contains(s.Problem),"numeric feedback survives audit serialization, without program names");
        Check(history.Clip(39500)?.Points[^1][0]==500&&history.Clip(43000)==null,
            "replay excludes data after receipt and does not reuse stale samples");
        Check(full.Contains("15 条采样")&&full.Contains("1 条有进程调整")&&full.Contains("播放 42 ms，前台 17 ms")&&
            full.Contains("音频中断增加 1 次")&&full.Contains("避让 15 条")&&full.Contains("绘制增加 0 次"),
            "feedback shows the recent playback and HUD window without an expired outlier");
        s.Time=45000;s.AudioGlitches=81;
        history.Observe(s,45000,new(){ObservedSample=41000,Draws=400});
        string delayed=Read(45200);
        Check(history.Clip(45200)?.Points[^1] is { } tail&&tail[7]==-1&&tail[8]==-1,
            "feedback replay cannot bridge audio and draw gaps");
        Check(delayed.Contains("有采样缺口")&&!delayed.Contains("增加 30 次")&&!delayed.Contains("391 次"),
            "feedback neither bridges time gaps nor counts a stale HUD report");
        s.Locked=true;
        history.Observe(s,46000,null);
        Check(Read(47000).Contains("缺少及时"),"screen lock drops earlier feedback context");
        Check(history.Clip(47000)==null,"screen lock also clears replay points");
    }
    static void CheckRecordingSpace()
    {
        var g=new RecordingSpace();
        const long m=RecordingSpace.MiB;
        Check(g.Due(0)&&!g.Refresh(0,700*m)&&!g.Paused&&!g.Due(29999)&&g.Due(30000),
            "history disk budget is checked at a bounded cadence");
        Check(g.Refresh(30000,200*m)&&g.Paused&&g.CanWriteStatus&&!g.Refresh(60000,450*m)&&g.Paused&&
            g.Refresh(90000,512*m)&&!g.Paused,"low disk suspends optional history with recovery hysteresis");
        Check(g.Refresh(120000,8*m)&&!g.CanWriteStatus&&!g.Refresh(150000,-1)&&g.Paused&&!g.CanWriteStatus,
            "critically low space suppresses status and an unknown reading cannot resume writes");
        g.BackOff(151000);
        Check(g.Failures==1&&g.Paused&&!g.Due(180999)&&g.Due(181000)&&g.Refresh(181000,700*m)&&g.CanWriteStatus,
            "disk-full error backs off and recovers without sticky error state");
        Check(RecordingSpace.Full(new IOException("",unchecked((int)0x80070070)))&&
            RecordingSpace.Full(new IOException("",unchecked((int)0x80070027)))&&
            !RecordingSpace.Full(new IOException("",unchecked((int)0x80070020))),
            "full volume is distinguished from permission and sharing failures");
    }

    static void CheckArchive(){
        var prior=App.Data;
        string scratch=Path.Combine(prior,"test-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        var owned=new List<string>();
        try{
            App.Data=scratch;
            string layout=Path.Combine(scratch,"layout.json");
            var backup=new Settings{Page=2,Revision=719,Direct="192.0.2.1"};
            backup.Brain.DryRun=false;
            owned.Add(layout+".bak");
            File.WriteAllText(layout+".bak",JsonSerializer.Serialize(backup,Json.Default.Settings));
            var recovered=App.ReadSettings(layout,false);
            Check(recovered?.Revision==719&&recovered.Page==2&&recovered.Brain.DryRun&&recovered.Direct.Length==0,
                "missing primary recovers backup settings without enabling automatic actions or probes");
            DateTimeOffset zero=new(DateTime.Today);
            const string header="Time,Scene,Alert,Source,fps,low,p99,spikes,desktop,hz,gameForeground\n";
            string Row(int sec,string cells)=>zero.AddSeconds(sec).ToString("O")+","+cells+"\n";
            string Game(int sec,int fps)=>Row(sec,$"Competitive,0,前台提交,{fps},160,6,0,59,240,1");
            void Write(int days,string suffix,string body,bool legacy=false){
                string path=Path.Combine(scratch,"hardware-"+zero.AddDays(days).ToString("yyyyMMdd")+".csv"+suffix);
                owned.Add(path);File.WriteAllText(path,(legacy?header.Replace(",gameForeground",""):header)+body);
            }
            Write(-1,"",Game(-5,220));
            Write(0,".1",Game(-3,666)+Game(0,230));
            Write(0,".schema-090000000",Game(1,666));
            Write(0,".schema-99000000x",Game(1,667));
            Write(0,".schema-100000000",Game(2,240));
            Write(0,"",Row(4,"Daily,0,前台提交,120,,9,1,59,240,0")+Row(6,"Daily,0,桌面合成,58,,,,58,240,0")+
                Row(8,"Competitive,0,前台提交,999,510,1,1,58,240,0"));
            using(var doc=JsonDocument.Parse(Archive.Replay(zero.ToUnixTimeMilliseconds()))){
                var series=doc.RootElement.GetProperty("series");
                Check(series.GetProperty("fps")[59].GetDouble()==220&&series.GetProperty("fps")[60].GetDouble()==120&&series.GetProperty("low")[60].ValueKind==JsonValueKind.Null&&series.GetProperty("p99")[60].GetDouble()==9&&series.GetProperty("desktop")[60].GetDouble()==58,"cross-midnight replay keeps foreground pacing together, compositor separate");
            }
            using(var doc=JsonDocument.Parse(GameHistory.Fallback())){
                var data=doc.RootElement;var series=data.GetProperty("series").GetProperty("fps");
                Check(data.GetProperty("samples").GetInt32()==3&&series[0].GetDouble()==220&&series[1].GetDouble()==230&&series[2].GetDouble()==240,"confirmed games only, rotated log plus latest valid schema, strict dates");
            }
            Write(0,"",Row(9,"HeavyGame,0,前台提交,333,241,4,1,58,240"),true);
            using(var doc=JsonDocument.Parse(GameHistory.Fallback()))
                Check(doc.RootElement.GetProperty("samples").GetInt32()==3,"old game rows without foreground proof are skipped");
            string snap=Path.Combine(scratch,"last-game.bin");
            owned.Add(snap);owned.Add(snap+".tmp");
            var run=new GameHistory();
            var game=new Sample{Scene="Competitive",GamePresent=true,GameForeground=true,ForegroundFrames=true,ForegroundPid=812,FrameCount=400,Fps=240,P99=6,Low=145,Time=zero.ToUnixTimeMilliseconds()+8000};
            run.Push(game,false);run.SaveIfIdle(game,false,true);
            Check(!File.Exists(snap),"disabled local logging persists no game snapshot");
            for(int i=1;i<=6;i++){game.Time+=1000;game.Low=i==3?27:145;run.Push(game);}
            run.SaveIfIdle(game,true);run.SaveIfIdle(new(){Time=game.Time+4000},true);
            Check(!File.Exists(snap),"no snapshot on game ticks or brief focus change");
            run.SaveIfIdle(new(){Time=game.Time+8400},true);
            Check(File.Exists(snap)&&new FileInfo(snap).Length<65536&&!File.Exists(snap+".tmp"),"one bounded numeric snapshot after gameplay");
            using(var doc=JsonDocument.Parse(GameHistory.Fallback())){
                var data=doc.RootElement;
                Check(data.GetProperty("restored").GetBoolean()&&data.GetProperty("samples").GetInt32()==6&&data.GetProperty("series").GetProperty("low")[2].GetInt32()==27,"restarted controller recovers one-second hitch and omits unlogged data");
            }
            Write(0,"",Game(21,190));
            using(var doc=JsonDocument.Parse(GameHistory.Fallback()))
                Check(doc.RootElement.GetProperty("logged").GetBoolean()&&doc.RootElement.GetProperty("series").GetProperty("fps")[3].GetInt32()==190,"newer game log outranks old snapshot");
            game.Time+=9000;game.Low=29;run.Push(game);run.SaveIfIdle(game,true,true);
            using(var doc=JsonDocument.Parse(GameHistory.Fallback()))
                Check(doc.RootElement.GetProperty("series").GetProperty("low")[6].GetInt32()==29,"clean exit commits the newest valid game sample");
            File.WriteAllBytes(snap,[1,2,3,4]);
            using(var doc=JsonDocument.Parse(GameHistory.Fallback()))
                Check(doc.RootElement.GetProperty("logged").GetBoolean(),"truncated snapshot falls back to validated daily log");
        }finally{
            App.Data=prior;
            foreach(string path in owned)File.Delete(path);
            Directory.Delete(scratch,false);
        }
    }
    public static int Run(){
        string report=Path.Combine(App.Data,"selftest.txt");
        try{
            UpdateManifest.SelfTest(Check);
            var c=new Settings();
            Check(c.Validate()==null,"default schema");
            var saved=JsonSerializer.Serialize(c,Json.Default.Settings);
            var copy=JsonSerializer.Deserialize(saved,Json.Default.Settings);
            Check(copy.Validate()==null&&copy.Brain.DryRun&&copy.Profiles.Length==3&&!copy.Optics,"roundtrip + safe defaults");
            copy.Profiles[0].Slots[0].Id="missing";
            Check(copy.Validate()!=null,"unknown metric rejected");
            var bad=new Settings();bad.Profiles[0].Cut=float.NaN;
            Check(bad.Validate()!=null,"non-finite theme geometry rejected");
            string crashXml="<Event><System><Provider Name='Microsoft-Windows-Kernel-Power'/><EventID>41</EventID><EventRecordID>9000</EventRecordID><TimeCreated SystemTime='2026-01-02T12:00:00Z'/></System><EventData><Data Name='BugcheckCode'>292</Data></EventData></Event>";
            Check(SystemEvents.Parse(crashXml)?.StopCode=="0x00000124"&&SystemEvents.Parse(crashXml.Replace("292","0"))?.StopCode=="","event 41 non-zero stop code");
            Check(!Shell.DragThreshold(3,-3,4,4)&&Shell.DragThreshold(4,0,4,4)&&Shell.DragThreshold(0,-4,4,4),"click movement cannot silently switch dock modes");
            int failures=Shell.NextMaterialFailures(Shell.NextMaterialFailures(0,true),true);
            Check(failures==2&&Shell.NextMaterialFailures(failures,false)==0,"material retry clears after a successful frame");
            failures=Shell.NextMaterialFailures(failures,true);
            Check(failures==3&&Shell.NextMaterialFailures(failures,false)==3&&Shell.NextMaterialFailures(failures,false,true)==0,"temporary lite mode persists until explicit retry");
            var ring=new MetricRingBuffer();
            for(int i=0;i<350;i++)ring.Push(i);
            Check(ring.Count==300&&ring.At(299)==50&&ring.At(0)==349&&float.IsNaN(ring.At(300)),"ring wrap");
            var board=new TelemetryBlackboard();
            for(int i=0;i<11;i++)board.Push(new(){Time=10000+i*1000,Cpu=i,Fps=234,ForegroundFrames=true,ForegroundPid=i<10?1:2});
            Check(board.Slow[Catalog.Map["cpu"]].At(0)==7&&board.Slow[Catalog.Map["cpu"]].At(1)==2,"5s aggregation");
            Check(board.Fast[Catalog.Map["fps"]].Count==1,"foreground change clears pacing");
            var games=new GameHistory();
            var demo=new Sample{Scene="Competitive",GamePresent=true,ForegroundFrames=true,GameForeground=true,ForegroundPid=10,FrameCount=130,Fps=180,P99=7.4,Low=155,Time=100000};
            long g0=GC.GetAllocatedBytesForCurrentThread();
            for(int j=0;j<340;j++){games.Push(demo);demo.Time+=1000;}
            long gBytes=GC.GetAllocatedBytesForCurrentThread()-g0;
            Check(games.Count==300&&gBytes==0,"rolling game buffer x340, allocation-free");
            demo.GameForeground=false;demo.ForegroundPid=12;games.Push(demo);
            Check(games.Count==300,"focus switch preserves last game");
            using(var doc=JsonDocument.Parse(games.Encode(false))){
                var series=doc.RootElement.GetProperty("series");
                Check(series.GetProperty("time")[0].GetInt64()==140000&&series.GetProperty("low")[299].GetDouble()==155&&series.GetProperty("ping")[299].ValueKind==JsonValueKind.Null,"game replay ordering, missing data");
            }
            demo.GameForeground=true;games.Push(demo);
            Check(games.Count==1,"new foreground game starts a new series");
            long t=1;var q=new Queue<long>();q.Enqueue(t);
            for(int i=0;i<200;i++)q.Enqueue(t+=Stopwatch.Frequency*(i<198?5:25)/1000);
            Sample s=new();PresentListener.Pacing(q,new double[4096],s);
            Check(Math.Abs(s.Low-40)<.01&&s.P99==5&&s.Spikes==2&&s.Bins.Sum()==200,"slowest 1% + nearest rank P99 + spikes");
            var small=new Sample();PresentListener.Pacing(new Queue<long>(q.Take(60)),new double[4096],small);
            Check(double.IsNaN(small.Low),"sparse foreground cannot claim 1% low");
            using var events=new SystemEvents();events.Refresh(Environment.TickCount64/1000d,new());
            Check(events.Available,"System event log");
            var probeEngine=new WarningMonitor.Engine();
            for(int j=1;j<=6;j++)events.Refresh(Environment.TickCount64/1000d+j*65,probeEngine);
            Check(events.Available&&probeEngine.seen==0,"event subscription heartbeat without duplicate warnings");
            File.WriteAllText(Path.Combine(App.Data,"events.json"),JsonSerializer.Serialize(events.Items,Json.Default.HardwareEventArray));
            var e17=SystemEvents.Parse(crashXml.Replace("Kernel-Power","WHEA-Logger").Replace(">41<",">17<").Replace("<Data Name='BugcheckCode'>292</Data>","<Data Name='Bus'>0x0</Data><Data Name='Device'>0x1</Data><Data Name='Function'>0x0</Data>"));
            Check(e17?.Bus=="00:01.0","PCI address rendering");
            var engine=new WarningMonitor.Engine();
            var result=engine.Step(new(){at=1,cpu=98,fresh=true,events=true});
            Check(result.level==3,"heat warning");
            var watch=new WarningMonitor.Engine();
            WarningMonitor.Data Sentinel(double time,double c,bool locked)=>new(){at=time,cpu=c,fresh=true,events=true,
                locked=locked,perf=true,gpu=42,vram=48,available=18,pool=850,dpc=1,commit=35,sys=40,ssd=42,health0=0,health1=0};
            var optionalTemp=new WarningMonitor.Engine();
            for(int j=0;j<=24;j++)
            {
                var unknown=Sentinel(j,double.NaN,false);
                if(j==13)unknown.cpu=55;
                var noted=optionalTemp.Step(unknown);
                if(j==12)Check(noted.level==0&&noted.detail.Contains("温控只读"),"unavailable optional sensor is informational");
                if(j==24)Check(noted.level==1&&noted.label=="CPU未更新","lost previously trusted sensor remains visible");
            }
            var warm=new WarningMonitor.Engine();var tight=new WarningMonitor.Engine();
            for(int j=0;j<=8;j++){
                var a=warm.Step(Sentinel(j,86,false));
                var m=Sentinel(j,45,false);m.commit=92;
                var b=tight.Step(m);
                if(j==5)Check(a.level==0&&b.level==0,"sustained alert timers wait for evidence");
                if(j==6)Check(a.level==0&&b.level==2&&b.label=="内存紧张","memory pressure timer independent of normal CPU");
                if(j==8)Check(a.level==1&&a.label=="CPU偏热"&&b.level==2,"CPU warm timer independent of normal commit");
            }
            watch.Step(Sentinel(0,91,true));
            Check(watch.Step(Sentinel(15,91,true)).level==2,"15 s locked cadence preserves sustained warning");
            Check(watch.Step(Sentinel(30,47,false)).level==2,"lock transition retains cooldown observation");
            Check(watch.Step(Sentinel(41,47,false)).level==0,"unexplained gap invalidates alert history");
            var diskReplay=new App.DiskQueueHistory();
            var counters=new Sample{DiskCount=1,Disk1Ops=2,Disk1Queue=1,DiskSampleQpc=100};
            float startQueue=diskReplay.Read(counters,110,true,out var firstStamp);
            counters.Disk1Queue=0;counters.DiskSampleQpc=200;
            float freshQueue=diskReplay.Read(counters,210,true,out var freshStamp);
            float cachedQueue=diskReplay.Read(counters,305,true,out var cachedStamp);
            Check(startQueue==1&&firstStamp==100&&freshQueue==.7f&&cachedQueue==freshQueue&&freshStamp==cachedStamp&&cachedStamp==200,
                "cached disk sample preserves its collection QPC, generation and queue EMA");
            counters.DiskCount=2;
            Check(float.IsNaN(diskReplay.Read(counters,311,true,out var missingDisk))&&missingDisk==0,
                "incomplete disk statistics may not certify quiet I/O");
            counters.DiskCount=1;counters.DiskSampleQpc=120;
            Check(float.IsNaN(diskReplay.Read(counters,400,true,out var lateDisk))&&lateDisk==0,
                "out-of-order disk samples rejected");
            var drives=Catalog.All[Catalog.Map["drives"]];
            Check(drives.Get(new(){Disk1Temp=68})==68&&drives.Get(new(){Disk2Temp=68})==68&&double.IsNaN(drives.Get(new())),"one missing drive never hides a hot drive");
            foreach(int reason in new[]{4,8,0x400,0x20,0x40}){
                var gpu=new Sample();new GpuReading{Reasons=reason}.Publish(gpu);
                var value=Sentinel(4,45,false);value.gpuThrottle=gpu.GpuThrottled;
                var observed=new WarningMonitor.Engine().Step(value);
                Check(observed.level==(reason is 0x20 or 0x40?3:0),"explicit GPU thermal reasons "+reason);
            }
            foreach(var p in c.Profiles){
                var f=new BarFrame(); Shell.Layout(f,p,new Sample(),board,1280);
                Check(f.Slots.Sum(x=>x.Width)==f.Width&&f.Width<=1280&&f.Slots.All(x=>x.Width>0),"layout "+p.Name);
            }
            if(App.Testing)CheckArchive();
            CheckMediaScreens();
        CheckFeedbackHistory();
        CheckRecordingSpace();
            var oldFocus=new ForegroundPlane{ForegroundEpoch=2,IdentityResolved=1};
            var currentFocus=oldFocus;
            var focusTest=new SeqPlane<ForegroundPlane>();
            focusTest.Publish(in oldFocus);
            Check(focusTest.TryRead(out var sameFocus,out var seq)&&seq==2&&
                !ForegroundHook.VisibilityChanged(in oldFocus,in sameFocus),"foreground revision is bound to the returned snapshot");
            currentFocus.IsFullscreen=1;
            Check(ForegroundHook.VisibilityChanged(in oldFocus,in currentFocus),"same-window fullscreen notifies the HUD");
            currentFocus=oldFocus;currentFocus.MonitorIndex=1;
            Check(ForegroundHook.VisibilityChanged(in oldFocus,in currentFocus),"same-window monitor transfer notifies the HUD");
            Check(PresentListener.ResetWindow(9,10,20,20)&&PresentListener.ResetWindow(10,10,20,21)
                && !PresentListener.ResetWindow(10,10,0,21),"same PID refocus resets timing; enrichment alone does not");
            var oldSample=new Sample{Time=1000,Scene="Daily"};
            var nextSample=new Sample{Time=2000,Scene="Daily"};
            Check(Shell.UnchangedWhisper(oldSample,nextSample),"static whisper can skip layout");
            nextSample.BrainAlert=2;
            Check(!Shell.UnchangedWhisper(oldSample,nextSample),"new alert must refresh immediately");
            var sensor=new Sample{GpuPower=32,GpuPowerStamp=10000};
            new GpuReading{Temperature=50}.Publish(sensor,true,10900);
            sensor.FinishGpuTime(11000);
            Check(sensor.GpuTempStamp==10900 && sensor.GpuPowerAgeMs==1000, "WDDM does not re-date HWiNFO power");
            new GpuReading{Power=43,Load=77}.Publish(sensor,false,10950);
            sensor.FinishGpuTime(11000);
            Check(sensor.GpuPower==43 && sensor.GpuPowerAgeMs==50 && sensor.GpuLoadStamp==10950,"driver sample uses actual query time");
            sensor.FinishGpuTime(15000);
            Check(double.IsNaN(sensor.GpuPower) && sensor.GpuPowerAgeMs<0, "stale driver sample not published");
            BrainChecks.Run(Check);GraphicsChecks.Run(Check);
            long before=GC.GetAllocatedBytesForCurrentThread();
            for(int i=0;i<10000;i++)board.Push(s);
            long alloc=GC.GetAllocatedBytesForCurrentThread()-before;
            Check(alloc==0,"allocation-free ring push x10000 ("+alloc+")");
            File.WriteAllLines(report,results);return 0;
        }catch(Exception e){results.Add("FAIL "+e);File.WriteAllLines(report,results);return 2;}
    }
    public static void Preview(){
        Directory.CreateDirectory(Path.Combine(App.Data,"preview"));
        var s=App.Latest;
        var c=App.Config;
        foreach(var theme in Themes){
            var frame=new BarFrame();
            lock(App.Gate)Shell.Layout(frame,c.Profiles[c.Choose(s)],s,App.Board,2400);
            frame.Theme=theme;frame.Height=48;
            if(c.Lite)LiteRenderer.WriteBmp(frame,Path.Combine(App.Data,"preview",theme+".bmp"));
            else Renderer.WriteBmp(frame,Path.Combine(App.Data,"preview",theme+".bmp"));
        }
    }
}
