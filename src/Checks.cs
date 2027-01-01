using System.Diagnostics;
using System.Text.Json;

namespace Pulse;

static partial class Studio
{
    internal static bool CheckTimelineCursor()
    {
        var board=new TelemetryBlackboard();
        void Point(long time,int load)=>board.Push(new Sample{Time=time,Cpu=load});
        JsonElement Delta(bool slow,long after){
            using var buffer=new MemoryStream();
            using(var writer=new Utf8JsonWriter(buffer)){
                writer.WriteStartObject();new SeriesSlice(board,slow,after).Write(writer,true);writer.WriteEndObject();
            }
            using var doc=JsonDocument.Parse(buffer.ToArray());
            return doc.RootElement.Clone();
        }
        static bool Is(JsonElement e,bool reset,params long[] times)=>
            (e.TryGetProperty("reset",out var r)&&r.GetBoolean())==reset&&
            e.GetProperty("rows").EnumerateArray().Select(v=>v[0].GetInt64()).SequenceEqual(times);
        Point(5000,2);Point(10000,12);
        long first=board.Cursor,five=board.Cursor5;
        if(!Is(Delta(false,0),false,5000,10000)||!Is(Delta(false,first),false)||
            !Is(Delta(true,first),true,5000))return false;
        Point(11000,13);Point(11000,14);
        if(!Is(Delta(false,first),false,11000)||!Is(Delta(true,five),false))return false;
        // A disconnected page saw 10:000 (5:000 in the slow ring) before
        // the rewind. Both of those exact timestamps are about to reappear.
        Point(5000,33);
        if(!Is(Delta(true,five),true))return false;
        Point(10000,44);
        if(!Is(Delta(false,first),true,5000,10000)||!Is(Delta(true,five),true,5000))return false;
        long head=board.Cursor;
        for(int i=1;i<=300;i++)Point(10000+1000*i,56);
        var wrap=Delta(false,head);
        return wrap.GetProperty("reset").GetBoolean()&&wrap.GetProperty("rows").GetArrayLength()==300&&
            Is(Delta(false,board.Cursor-2),false,310000);
    }

    internal static bool CheckAlarmStream()
    {
        using var changes=new Changes();
        long cursor=0,record=0;
        var s=new Sample{Time=100,Limit=44,Committed=44-450d/1024,Severity=3,Warning="内存告急"};
        JsonElement Next(){
            using var buffer=new MemoryStream();
            changes.Write(buffer,"{\"sample\":"+JsonSerializer.Serialize(s,Json.Default.Sample)+"}",ref cursor,ref record);
            using var result=JsonDocument.Parse(buffer.ToArray());
            return result.RootElement.GetProperty("sample").Clone();
        }
        var initial=Next();
        s.Time++;
        var stable=Next();
        s.Committed=44-420d/1024;
        var change=Next();
        s.Warning="恢复观察";
        var cleared=Next();
        return initial.GetProperty("capsuleMemory")[1].GetString()=="450"&&
            !stable.TryGetProperty("capsuleMemory",out _)&&!stable.TryGetProperty("limit",out _)&&
            change.GetProperty("capsuleMemory")[1].GetString()=="420"&&!change.TryGetProperty("warning",out _)&&
            cleared.GetProperty("capsuleMemory").ValueKind==JsonValueKind.Null&&!cleared.TryGetProperty("severity",out _);
    }
}

static class Checks
{
    public static readonly string[] Themes=["obsidian-glass","porcelain-light","tactical-oled"];
    static readonly List<string> results=[];
    static void Check(bool ok,string name){if(!ok)throw new Exception(name);results.Add("PASS "+name);}
    static void CheckMemoryReadouts()
    {
        Check(Studio.CheckAlarmStream(),"Studio deltas keep stable values, replace a changing alarm and clear it without a level change");
        Check(WarningMonitor.HeadroomText(450d/1024)=="450 MiB"&&
              WarningMonitor.HeadroomText(.0001)=="<1 MiB"&&
              WarningMonitor.HeadroomText(2.28)=="2.28 GiB"&&
              WarningMonitor.HeadroomText(double.NaN)=="—",
            "small commit balances preserve the unit and cannot round down to zero GiB");
        var trial=new IdleHeap.Gate();
        var config=new BrainConfig{DryRun=false};
        var game=new Sample{GameForeground=true,FrameEpoch=1,ForegroundFrames=true,FrameCount=200,
            Evidence=FrameEvidence.Valid,Low=90,Commit=95,Available=8,Total=32,Authority="Active"};
        bool silent=true;
        for(int t=1000;t<16000;t+=1000)silent&=!trial.Step(game,config,t,false);
        game.Available=4;
        for(int t=16000;t<28000;t+=1000)silent&=!trial.Step(game,config,t,false);
        Check(silent&&trial.Step(game,config,28000,false)&&!trial.Step(game,config,29000,false),
            "own heap request follows sustained physical pressure and has a cooldown");
        var result=IdleHeap.OptimizeSelf();
        Check(result!="unavailable","self-only heap request "+result);
        var liveCharges=new ChargeView{Rows=[new(){Name="private-snapshot-check.exe",Count=2,MiB=77,ResidentMiB=15}],
            Care=new(){State="test",Match=new(){Actions=1,MinAvailableGiB=2.3,LeagueUiMiB=double.NaN}}};
        var localFrame=new Sample{Charges=liveCharges,Limit=50,Committed=49.9999,Warning="内存告急",Severity=3};
        var localJson=JsonSerializer.Serialize(localFrame,Json.Default.Sample);
        Check(!localJson.Contains("private-snapshot-check",StringComparison.Ordinal)&&
              !localJson.Contains("\"charges\"",StringComparison.Ordinal)&&
              localJson.Contains("\"capsuleMemory\"",StringComparison.Ordinal),
            "the local program table stays out of status snapshots, with precise critical display text retained");
        var packet=JsonSerializer.Deserialize(JsonSerializer.Serialize(new PulseSnapshot{Value=localFrame,Charges=liveCharges},
              Json.Default.PulseSnapshot), Json.Default.PulseSnapshot);
        Check(packet?.Charges?.Rows[0] is {Count:2,ResidentMiB:15}&&packet.Charges.Care?.Match is {Actions:1} recent&&
            double.IsNaN(recent.LeagueUiMiB),"console-only memory readings survive the desktop pipe, missing counters stay missing");
        var near=new Sample{Commit=94.99987,Committed=41.7999428,Limit=44,Available=0.00037};
        var decoded=JsonSerializer.Deserialize(JsonSerializer.Serialize(near,Json.Default.Sample),Json.Default.Sample);
        Check(decoded?.Commit==near.Commit&&decoded.Committed==near.Committed&&decoded.Limit==near.Limit&&
            decoded.Available==near.Available&&double.IsNaN(decoded.Forecast),
            "live memory numbers preserve the side of the 95% line, sub-MiB differences and unavailable forecasts");
        var test=new TelemetryBlackboard();
        test.Push(new Sample{Time=10000,Limit=44,Committed=44-450d/1024});
        test.Push(new Sample{Time=11000,Limit=46,Committed=46-210d/1024});
        test.Push(new Sample{Time=14000,Limit=double.NaN,Committed=42});
        test.Push(new Sample{Time=15000,Limit=50,Committed=31});
        Check(test.Room[0]==450d/1024&&test.Room[1]==210d/1024&&double.IsNaN(test.Room[2])&&test.Room5[0]==330d/1024,
            "commit balances use the ceiling at capture, with a five-second mean over valid samples only");
    }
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
        Check(RecorderSnapshot.Contended(new UnauthorizedAccessException())&&
            RecorderSnapshot.Contended(new IOException("",unchecked((int)0x80070020)))&&
            RecorderSnapshot.Contended(new IOException("",unchecked((int)0x80070021)))&&
            !RecorderSnapshot.Contended(new IOException("",unchecked((int)0x80070070)))&&
            !RecorderSnapshot.Contended(new DirectoryNotFoundException()),
            "snapshot retries include Windows sharing failures, never disk-full or missing directories");
        var snapshot=new RecorderSnapshot();
        Check(!snapshot.Blocked&&!snapshot.Due(19,20,false)&&snapshot.Due(19,20,true)&&snapshot.Due(20,20,false),
            "healthy snapshots still publish promptly on a state change");
    }

    static void CheckRecordedFrames()
    {
        var board=new TelemetryBlackboard();
        var game=new GameHistory();
        var s=new Sample{Time=10000,Scene="Competitive",GamePresent=true,GameForeground=true,
            ForegroundPid=812,ForegroundFrames=true,FrameSource="前台提交",FrameCount=72,Fps=100,
            P50=10,P95=12,P99=13,Spikes=2,Desktop=60,MediaFps=24,Cpu=10,Limit=44,Committed=40};
        static string[] Cells(Sample value){
            var row=new System.Text.StringBuilder();
            App.AppendSampleMetrics(row,value,stackalloc char[40]);
            return row.ToString().Split(',');
        }
        var tiny=Cells(new Sample{ForegroundFrames=true,FrameCount=150,P99=9.944,
            Dpc=.00037,PhiStutter=.00008,Commit=94.99972,Available=.00041});
        double Number(string id)=>double.Parse(tiny[1+Catalog.Map[id]],System.Globalization.CultureInfo.InvariantCulture);
        Check(Number("p99")==9.944&&Number("dpc")==.00037&&Number("phiStutter")==.00008&&
            Number("commit")==94.99972&&Number("available")==.00041,
            "hardware history retains small non-zero readings, a sub-threshold commit and frame ordering");
        // No 1% low, foreground clock or rule evidence is required to save a
        // foreground reading unless the producer explicitly invalidated it.
        game.Push(s);board.Push(s);
        var first=Cells(s);
        Check(game.Count==1&&first[0]=="前台提交"&&first[1+Catalog.Map["fps"]]=="100",
            "foreground history accepts short captures without a complete learning window");
        foreach(bool expired in new[]{true,false}){
            s.Time+=1000;s.Fps=999;s.P99=881;s.Cpu+=10;s.Committed++;
            s.FrameTimingExpired=expired;s.InvalidContext=!expired;
            var sent=new PulseSnapshot{Value=s,FrameTimingExpired=s.FrameTimingExpired};
            var received=JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(sent,DesktopLink.PacketJson.PulseSnapshot),Json.Default.PulseSnapshot);
            var copy=received.Value;
            copy.FrameTimingExpired=received.FrameTimingExpired;
            Check(copy.FrameTimingExpired==expired&&copy.InvalidContext!=expired&&!copy.HasCurrentFrames,
                "desktop packet preserves rejected frame evidence");
            game.Push(copy);board.Push(copy);
            var cells=Cells(s);
            Check(game.Count==1&&cells.Length==Catalog.All.Length+1&&cells[0]!="前台提交"&&
                cells[1+Catalog.Map["cpu"]]==(expired?"20":"30")&&cells[1+Catalog.Map["desktop"]]=="60"&&
                cells[1+Catalog.Map["mediaFps"]]=="24"&&
                Catalog.All.Where(m=>m.Frame).All(m=>cells[1+Catalog.Map[m.Id]]==""&&float.IsNaN(board.Fast[Catalog.Map[m.Id]].At(0))),
                "an expired or mismatched frame leaves a gap without losing independent measurements");
        }
        s.Time+=1000;s.InvalidContext=false;s.FrameTimingExpired=false;s.Fps=140;s.P99=11;s.Cpu=40;s.Committed=43;
        game.Push(s);board.Push(s);
        s.Time=15000;board.Push(s);
        using var doc=JsonDocument.Parse(game.Encode(false));
        var saved=doc.RootElement.GetProperty("series");
        Check(game.Count==2&&saved.GetProperty("time")[1].GetInt64()==13000&&saved.GetProperty("fps")[1].GetInt32()==140&&
              saved.GetProperty("room")[1].GetDouble()==1&&board.Slow[Catalog.Map["fps"]].At(0)==120&&
              board.Slow[Catalog.Map["cpu"]].At(0)==25&&board.Room5[0]==2.5,
            "foreground frames recover on their own clock while hardware averages include every sample");
        s.Evidence=FrameEvidence.ForegroundChanged;
        game.Push(s);
        Check(game.Count==2&&Cells(s)[0]=="前台身份未确认","the producer explicitly rejected the foreground owner");
        s.Evidence=FrameEvidence.DeliveryDelayed;game.Push(s);
        s.Time+=1000;s.Evidence=FrameEvidence.EventLoss;game.Push(s);
        Check(game.Count==4,"timing diagnostics keep identifiable frames through delayed delivery and event loss");
    }
    static void CheckTimelineClock()
    {
        Check(Studio.CheckTimelineCursor(),"stream resumes by insertion, detecting wall-time aliases, cross-range cursors and a full wrap");
        static Sample Point(long time,int load,int room,int owner=1,int player=7,bool glitch=false)=>new(){
            Time=time,Cpu=load,Limit=64,Committed=64-room,GpuPowerStamp=time,
            CpuPower=load+5,CpuPowerStamp=time-100,CpuPowerSource=CpuPowerPoint.Rapl,CpuPowerWindowMs=800+load,
            ForegroundFrames=true,ForegroundPid=owner,FrameEpoch=1,FrameChain=9,Fps=100+load,
            MediaPresenterPid=player,MediaChain=11,MediaFps=24,AudioGlitch=glitch
        };
        var board=new TelemetryBlackboard();
        int cpu=Catalog.Map["cpu"],fps=Catalog.Map["fps"],media=Catalog.Map["mediaFps"];
        for(int i=0;i<=300;i++)board.Push(Point(10000+i*5000,99,50,glitch:true));
        Check(board.Count==300&&board.Count5==300,"both timelines are full before clock correction");
        board.Push(Point(12000,10,2));
        board.Push(Point(12000,90,40,glitch:true));
        board.Push(new Sample{Time=12000});
        Check(board.Count==1&&board.Count5==0&&board.Times[0]==12000&&board.powerStamps[0]==12000&&
              board.Fast[cpu].At(0)==10&&board.Slow[cpu].Count==0&&board.Fast[fps].At(0)==110&&
              board.Fast[media].At(0)==24&&board.Room[0]==2&&(board.Signals[0]&512)==0,
            "rollback drops both rings and a duplicate cannot replace the first row or erase an established owner");
        Check(board.cpuPowerPoints[0]==new CpuPowerPoint(11900,810,CpuPowerPoint.Rapl),
            "CPU power source and window follow the accepted sample on rollback, independent of GPU power");
        board.Push(Point(14000,30,4));board.Push(Point(15000,50,6));
        Check(board.Count==3&&board.Count5==1&&board.Times[1]==14000&&board.Times[2]==15000&&
              board.Times5[0]==10000&&board.Slow[cpu].At(0)==20&&board.Slow[fps].At(0)==120&&
              board.Room5[0]==3&&(board.Signals5[0]&512)==0,
            "the five-second average and flags contain only distinct post-correction samples");
        board.Push(Point(15000,90,40,owner:2));
        Check(board.Fast[fps].Count==0&&board.Slow[fps].Count==0&&board.Fast[media].Count==3&&board.Count==3,
            "same-millisecond owner changes retire foreground pacing independently");
        board.Push(Point(15000,90,40,owner:2,player:8));
        Check(board.Fast[media].Count==0&&board.Slow[media].Count==0&&board.Fast[cpu].At(0)==50,
            "same-millisecond playback changes leave the hardware timeline untouched");
        board.Push(Point(15500,40,8,2,8));board.Push(Point(20000,45,9,2,8));
        Check(board.Slow[fps].At(0)==140&&board.Slow[cpu].At(0)==45&&board.Room5[1]==7,
            "retired pacing cannot leak into a new owner's bucket");
        board.Push(Point(20100,60,30));board.Push(Point(20099,20,2));board.Push(Point(25000,25,3));
        Check(board.Count==2&&board.Count5==1&&board.Times5[0]==20000&&board.Slow[cpu].At(0)==20&&board.Room5[0]==2,
            "a one-millisecond clock correction within a bucket also restarts its accumulators");
        var marks=new TelemetryBlackboard();
        var notice=Point(10000,20,3);
        notice.Scene="HeavyGame";notice.Evidence=FrameEvidence.ForegroundChanged;marks.Push(notice);
        notice.Time+=1000;notice.Evidence=FrameEvidence.DeliveryDelayed;marks.Push(notice);
        notice.Time+=1000;notice.Evidence=FrameEvidence.WindowTruncated;marks.Push(notice);
        notice.Time+=1000;notice.Evidence=FrameEvidence.Valid;notice.IsLoadingScreen=true;marks.Push(notice);
        notice.Time+=1000;notice.IsLoadingScreen=false;notice.Scene="Daily";marks.Push(notice);
        notice.Time+=1000;notice.Evidence=FrameEvidence.EventLoss;marks.Push(notice);
        Check(marks.Signals[0]>>22==1&&marks.Signals[1]>>22==2&&marks.Signals[2]>>22==4&&
              marks.Signals[3]>>22==8&&marks.Signals[4]>>22==0&&marks.Signals[5]>>22==4&&
              marks.Signals5[0]>>22==15&&(marks.Signals5[0]>>18&7)==1,
            "slow flags retain lost, late, truncated and loading observations without overwriting the final scene");
    }
    static void CheckPackagePower()
    {
        var board=new TelemetryBlackboard();
        var s=new Sample{Time=15000,CpuPower=302.375,CpuPowerWindowMs=800,CpuPowerStamp=14820,
            CpuPowerSource=CpuPowerPoint.Rapl,CpuSource="HWiNFO · DTS",CpuTemp=58};
        board.Push(s);
        var slot=new BarSlot();
        s.CpuPower=271.25;s.Time+=1000;s.CpuPowerStamp+=1000;
        board.Push(s);
        Catalog.Fill(slot,new Slot("cpuPower"),s,board);
        Check(slot.Value=="271.3"&&slot.History[0]==100&&slot.History[1] is >89 and <90&&slot.Percent is >89 and <90,
            "Package power stays distinct above 253 watts and retains a fractional display");
        var info=Catalog.Info("cpuPower",s);
        Check(info.Contains("800 ms")&&info.Contains(CpuPowerPoint.Rapl)&&!info.Contains("HWiNFO"),
            "The direct power detail does not inherit the separate temperature source");
        s.CpuPower=double.NaN;s.CpuPowerSource="等待读数";s.Time+=1000;board.Push(s);
        Check(Catalog.Info("cpuPower",s)=="等待读数"&&board.cpuPowerPoints[2]==default,
            "A gap never carries the prior CPU sensor metadata");
        Check(CpuPowerPoint.Create(1000,1000,CpuPowerPoint.Rapl,3501)==default&&
            CpuPowerPoint.Create(2000,0,CpuPowerPoint.Rapl,3000)==default&&
            CpuPowerPoint.Create(2000,0,CpuPowerPoint.Gadget,3000).Stamp==2000&&
            CpuPowerPoint.Create(2000,1000,CpuPowerPoint.Gadget,3000)==default&&
            CpuPowerPoint.Create(2000,1000,"unknown",3000)==default,
            "Unknown, expired or inconsistent source and window combinations are omitted");
    }
    static void CheckArchive(){
        CheckRecordedFrames();
        CheckTimelineClock();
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
            var single=new GameHistory();
            var brief=new Sample{Scene="Competitive",GamePresent=true,GameForeground=true,ForegroundFrames=true,
                ForegroundPid=915,FrameCount=180,Fps=197,P99=9,Time=zero.AddSeconds(49).ToUnixTimeMilliseconds()};
            single.Push(brief);
            string one=single.Encode(false);
            Write(0,"",Game(4,125));
            Check(GameHistory.Fallback(one)==one,"no full game available, keep the newest individual sample");
            Write(0,"",Game(50,214));
            using(var doc=JsonDocument.Parse(GameHistory.Fallback(one)))
                Check(doc.RootElement.GetProperty("series").GetProperty("fps")[0].GetInt32()==214,"newer logged singleton wins when no source has a pair");
            Write(-1,".schema-120000000",Game(-30,180)+Game(-61,150));
            Write(-1,"",Game(-5,220));
            Write(0,".1",Game(-3,666)+Game(0,230));
            Write(0,".schema-090000000",Game(1,235)+Game(0,230));
            Write(0,".schema-99000000x",Game(3,667));
            Write(0,".schema-240000000",Game(5,668));
            Write(0,".schema-110000000.bak",Game(7,669));
            Write(0,".schema-100000000",Game(2,240));
            Write(0,"",Row(2,"Competitive,0,前台提交,241,,7,0,59,240,1")+
                Row(4,"Daily,0,前台提交,120,,9,1,59,240,0")+Row(6,"Daily,0,桌面合成,58,,,,58,240,0")+
                Row(8,"Competitive,0,前台提交,999,510,1,1,58,240,0"));
            using(var doc=JsonDocument.Parse(Archive.Replay(zero.ToUnixTimeMilliseconds()))){
                var series=doc.RootElement.GetProperty("series");
                Check(series.GetProperty("fps")[57].GetDouble()==180,"event replay retains a pre-midnight schema shard");
                var stamps=doc.RootElement.GetProperty("offsetMs");
                Check(stamps.GetProperty("fps")[60].GetInt32()==4000&&stamps.GetProperty("desktop")[60].GetInt32()==8000&&
                    stamps.GetProperty("p99")[60].GetInt32()==4000&&stamps.GetProperty("low")[60].ValueKind==JsonValueKind.Null&&
                    stamps.GetProperty("fps")[57].GetInt32()==0,"ten-second cells retain each row time, including a true zero offset but no stale missing timing");
                Check(series.GetProperty("fps")[59].GetDouble()==220&&series.GetProperty("fps")[60].GetDouble()==120&&series.GetProperty("low")[60].ValueKind==JsonValueKind.Null&&series.GetProperty("p99")[60].GetDouble()==9&&series.GetProperty("desktop")[60].GetDouble()==58,"cross-midnight replay keeps foreground pacing together, compositor separate");
            }
            using(var doc=JsonDocument.Parse(GameHistory.Fallback())){
                var series=doc.RootElement.GetProperty("series");
                Check(series.GetProperty("fps").EnumerateArray().Select(x=>x.GetInt32()).SequenceEqual([180,220,230,235,241]),
                    "all valid shards merge in sample order across midnight, rejecting bad suffixes, dates and unconfirmed frames");
                Check(series.GetProperty("low")[4].ValueKind==JsonValueKind.Null&&series.GetProperty("p99")[4].GetInt32()==7,
                    "an active duplicate replaces the whole frame tuple without borrowing an earlier low");
            }
            Write(0,"",Row(9,"HeavyGame,0,前台提交,333,241,4,1,58,240"),true);
            using(var doc=JsonDocument.Parse(GameHistory.Fallback()))
                Check(doc.RootElement.GetProperty("samples").GetInt32()==5,"old game rows without foreground proof are skipped");
            string snap=Path.Combine(scratch,"last-game.bin");
            owned.Add(snap);owned.Add(snap+".tmp");
            string extra=Path.Combine(scratch,"last-game.extra");
            owned.Add(extra);owned.Add(extra+".tmp");
            var run=new GameHistory();
            var game=new Sample{Scene="Competitive",GamePresent=true,GameForeground=true,ForegroundFrames=true,ForegroundPid=812,FrameCount=400,Fps=240,P99=6,Low=145,Time=zero.ToUnixTimeMilliseconds()+8000};
            run.Push(game,false);run.SaveIfIdle(game,false,true);
            Check(!File.Exists(snap)&&!File.Exists(extra),"disabled local logging persists no game snapshot or supplement");
            for(int i=1;i<=6;i++){
                game.Time+=1000;game.Low=i==3?27:145;
                game.Limit=i<4?44:46;game.Committed=game.Limit-(i==3?450:6100)/1024d;
                game.Commit=game.Committed/game.Limit*100;game.Available=i==3?2.28:2.5;
                game.PackingCount=i==3?1:0;game.Pool=550+i;
                run.Push(game);
            }
            run.SaveIfIdle(game,true);run.SaveIfIdle(new(){Time=game.Time+4000},true);
            Check(!File.Exists(snap)&&!File.Exists(extra),"no snapshot on game ticks or brief focus change");
            run.SaveIfIdle(new(){Time=game.Time+8400},true);
            Check(File.Exists(snap)&&new FileInfo(snap).Length<65536&&!File.Exists(snap+".tmp"),"one bounded numeric snapshot after gameplay");
            using(var doc=JsonDocument.Parse(GameHistory.Fallback())){
                var data=doc.RootElement;
                Check(data.GetProperty("restored").GetBoolean()&&data.GetProperty("samples").GetInt32()==6&&data.GetProperty("series").GetProperty("low")[2].GetInt32()==27,"restarted controller recovers one-second hitch and omits unlogged data");
                var metrics=data.GetProperty("series");
                Check(metrics.GetProperty("room")[2].GetDouble()==450d/1024 &&
                    metrics.GetProperty("available")[2].GetDouble()==2.28 && metrics.GetProperty("pool")[2].GetInt32()==553 &&
                    (metrics.GetProperty("signals")[2].GetInt32()&(32768|8))==(32768|8)&&
                    (metrics.GetProperty("signals")[3].GetInt32()&(32768|8))==0,
                    "restart preserves real commit room, physical memory and time-matched notices");
            }
            var baseCopy=File.ReadAllBytes(snap);var savedExtra=File.ReadAllBytes(extra);
            Check(BitConverter.ToInt32(baseCopy)==0x31534c50&&BitConverter.ToInt32(baseCopy,4)==29&&
                baseCopy.Length==12+6*(8+29*4)&&savedExtra.Length==40+6*28,
                "the previous PLS1 format remains intact and the companion has a bounded record size");
            void ExpectClassic(string name){
                using var doc=JsonDocument.Parse(GameHistory.Fallback());
                var s=doc.RootElement.GetProperty("series");
                Check(doc.RootElement.GetProperty("restored").GetBoolean()&&s.GetProperty("low")[2].GetInt32()==27&&
                    s.GetProperty("room").EnumerateArray().All(v=>v.ValueKind==JsonValueKind.Null)&&
                    s.GetProperty("signals").EnumerateArray().All(v=>v.ValueKind==JsonValueKind.Null),name);
            }
            File.Delete(extra);ExpectClassic("missing supplement retains the complete 4.2 replay without invented balances");
            var changed=(byte[])savedExtra.Clone();changed[^4]^=8;
            File.WriteAllBytes(extra,changed);ExpectClassic("damaged optional signal never overrides a valid primary");
            File.WriteAllBytes(extra,savedExtra);
            var other=(byte[])baseCopy.Clone();other[20]^=1;
            File.WriteAllBytes(snap,other);ExpectClassic("a different PLS1 with the same length and time cannot receive stale markers");
            File.WriteAllBytes(snap,baseCopy);
            Write(0,"",Game(21,190));
            using(var doc=JsonDocument.Parse(GameHistory.Fallback()))
                Check(doc.RootElement.GetProperty("restored").GetBoolean(),"prefer fine samples over a sparse overlapping log");
            single.SaveIfIdle(brief,true,true);
            Write(0,"",Game(49,197)+Game(49,197));
            using(var doc=JsonDocument.Parse(GameHistory.Fallback(one))){
                var data=doc.RootElement;
                Check(data.GetProperty("restored").GetBoolean()&&data.GetProperty("samples").GetInt32()==6&&
                    data.GetProperty("skippedSingles").GetInt32()==1,
                    "brief gameplay never overwrites a saved run, duplicate singleton counted once across memory and logs");
            }
            Write(0,"",Game(46,191)+Game(45,190));
            using(var doc=JsonDocument.Parse(GameHistory.Fallback()))
                Check(doc.RootElement.GetProperty("logged").GetBoolean()&&doc.RootElement.GetProperty("samples").GetInt32()==2&&
                    doc.RootElement.GetProperty("series").GetProperty("fps")[1].GetInt32()==191,"a newer separate game outranks the dense snapshot");
            Write(0,"",Game(21,190));
            game.Time+=9000;game.Low=29;run.Push(game);run.SaveIfIdle(game,true,true);
            using(var doc=JsonDocument.Parse(GameHistory.Fallback()))
                Check(doc.RootElement.GetProperty("series").GetProperty("low")[6].GetInt32()==29,"clean exit commits the newest valid game sample");
            File.WriteAllBytes(snap,[1,2,3,4]);
            using(var doc=JsonDocument.Parse(GameHistory.Fallback()))
                Check(doc.RootElement.GetProperty("logged").GetBoolean(),"truncated snapshot falls back to validated daily log");
            Write(-1,"",string.Concat(Enumerable.Range(1,305).Reverse().Select(i=>Game(-i,100+i)))+Game(-7,111));
            using(var doc=JsonDocument.Parse(GameHistory.Fallback())){
                var series=doc.RootElement.GetProperty("series");
                var ticks=series.GetProperty("time").EnumerateArray().Select(x=>x.GetInt64()).ToArray();
                Check(ticks.Length==300&&ticks[0]==zero.AddSeconds(-296).ToUnixTimeMilliseconds()&&
                    ticks[^1]==zero.AddSeconds(21).ToUnixTimeMilliseconds()&&ticks.Zip(ticks.Skip(1)).All(p=>p.First<p.Second)&&
                    series.GetProperty("fps")[289].GetInt32()==111,
                    "bounded replay retains the newest 300 distinct timestamps with out-of-order replacements");
            }
            string livePath=Path.Combine(scratch,"hardware-"+zero.ToString("yyyyMMdd")+".csv");
            long energyTime=zero.AddSeconds(55).ToUnixTimeMilliseconds()-185;
            File.WriteAllText(livePath,header.TrimEnd()+",commit,headroomMiB,signalMask,available,cpuPower,cpuPowerStamp,cpuPowerWindowMs,cpuPowerSource\n"+
                Row(55,"Competitive,3,前台提交,206,130,16,0,59,240,1,99.06,450,32768,2.25,56.25,"+energyTime+",880,"+CpuPowerPoint.Rapl)+
                Row(58,"Competitive,2,前台提交,221,160,11,0,59,240,1,91.2,3590.125,1,2.5,,0,0,"));
            using(var doc=JsonDocument.Parse(GameHistory.Fallback())){
                var series=doc.RootElement.GetProperty("series");
                Check(series.GetProperty("room")[0].GetDouble()==450d/1024&&
                    series.GetProperty("available")[0].GetDouble()==2.25&&series.GetProperty("signals")[0].GetInt32()==32768,
                    "daily game history uses only the original row's pressure and action flags");
            }
            using(var doc=JsonDocument.Parse(Archive.Replay(zero.AddSeconds(55).ToUnixTimeMilliseconds()))){
                var series=doc.RootElement.GetProperty("series");
                Check(series.GetProperty("room")[60].GetDouble()==3590.125/1024&&
                    series.GetProperty("room")[55].ValueKind==JsonValueKind.Null&&
                    series.GetProperty("signals")[60].GetInt32()==1&&
                    series.GetProperty("commitStamp")[60].GetInt64()==zero.AddSeconds(58).ToUnixTimeMilliseconds()&&
                    series.GetProperty("signals")[55].ValueKind==JsonValueKind.Null,
                    "event replay pairs the most recent commit sample with its own limit, never an old sparse slot");
                Check(series.GetProperty("cpuPower")[60].GetDouble()==56.25 &&
                    series.GetProperty("cpuPowerStamp")[60].GetInt64()==energyTime &&
                    series.GetProperty("cpuPowerWindowMs")[60].GetInt32()==880 &&
                    series.GetProperty("cpuPowerSource")[60].GetString()==CpuPowerPoint.Rapl &&
                    series.GetProperty("cpuPowerStamp")[55].GetInt64()==0,
                    "A later gap cannot substitute its origin or record time for an earlier valid package mean");
                var stamps=doc.RootElement.GetProperty("offsetMs");
                Check(stamps.GetProperty("commit")[60].GetInt32()==8000&&stamps.GetProperty("available")[60].GetInt32()==8000&&
                    stamps.GetProperty("available")[55].ValueKind==JsonValueKind.Null,
                    "per-field observation times are relative to the left edge, not to the event or midpoint");
            }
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
            CheckPackagePower();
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
            var noReasons=new Sample();
            new GpuReading{Temperature=52}.Publish(noReasons);
            Check(!noReasons.GpuThrottleObserved&&!noReasons.GpuThrottled,"GPU temperature alone cannot verify thermal flags");
            foreach(int reason in new[]{0,4,8,0x400,0x20,0x40}){
                var gpu=new Sample();new GpuReading{Reasons=reason}.Publish(gpu);
                var value=Sentinel(4,45,false);value.gpuThrottle=gpu.GpuThrottled;
                var observed=new WarningMonitor.Engine().Step(value);
                Check(gpu.GpuThrottleObserved&&observed.level==(reason is 0x20 or 0x40?3:0),"explicit GPU thermal reasons "+reason);
            }
            foreach(var p in c.Profiles){
                var f=new BarFrame(); Shell.Layout(f,p,new Sample(),board,1280);
                Check(f.Slots.Sum(x=>x.Width)==f.Width&&f.Width<=1280&&f.Slots.All(x=>x.Width>0),"layout "+p.Name);
            }
            if(App.Testing)CheckArchive();
            CheckMemoryReadouts();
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
            long firstCursor=board.Cursor;
            s.Time=board.Times[(board.Index+299)%300];
            long before=GC.GetAllocatedBytesForCurrentThread();
            for(int i=0;i<10000;i++){s.Time+=1000;board.Push(s);}
            long alloc=GC.GetAllocatedBytesForCurrentThread()-before;
            Check(alloc==0&&board.Cursor-firstCursor==20000&&board.Count5==300,"allocation-free ring push x10000 ("+alloc+")");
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
