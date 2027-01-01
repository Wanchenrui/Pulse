using System.Text.Json;

namespace Pulse;

internal static partial class Regression
{
    static void RuleReplayChecks()
    {
        const string category="规则试算";
        void Assert(string note,bool ok,string observation="通过")=>Test(category,note,ok,observation);
        var rule=new BrainRule{Id="读数",Metric="phiStutter",Seconds=2,ReleaseSeconds=5,Threshold=.12349,Release=.12341,DryRun=false};
        var draft=new BrainConfig{DryRun=false,Rules=[rule]};
        string Request(long serial)=>"trial "+serial+" "+JsonSerializer.Serialize(draft,Json.Default.BrainConfig);
        JsonElement Probe(long serial=0) {
            using var report=JsonDocument.Parse(Studio.Reply(Request(serial)));
            return report.RootElement.Clone();
        }
        long Count(JsonElement report,string key)=>report.GetProperty(key).GetInt64();
        var settings=new Settings{Brain=draft};
        var saved=JsonSerializer.Deserialize(JsonSerializer.Serialize(settings,Json.Default.Settings),Json.Default.Settings);
        var savedRule=saved.Brain.Rules[0];
        Assert("两条阈值往返后仍可分辨",RuleBook.Validate(saved.Brain)==null&&savedRule.Threshold==rule.Threshold&&
               savedRule.Release==rule.Release,$"{savedRule.Threshold:R} / {savedRule.Release:R}");
        var initial=JsonSerializer.Serialize(App.Config,Json.Default.Settings);
        var earliest=Probe();
        Assert("尚无读数时从零开始",Count(earliest,"valid")==0&&Count(earliest,"opens")==0);

        const long start=1700000000000;
        Sample Next(int k,double value=.1235)
        {
            var t=start+k*1000;
            var s=new Sample{Time=t,Cpu=92.123476,Commit=86.830322,Dpc=3.222222,Pool=713.334999,Forecast=175,
                Scene="Daily",CpuTemp=83.004867,CpuStamp=t,CpuSource="HWiNFO · DTS",ProcessScanStamp=t,WorkerCores=1.012376,
                FrameEpoch=7,FrameChain=11,ForegroundPid=22,PresentPid=29,FrameSampleQpc=t+123456,ForegroundFrames=true,
                Low=62.699999,FrameCount=600,P50=4.004777,P95=7.101918,P99=15.12287654,PhiStutter=value,Evidence=FrameEvidence.Valid};
            RuleBook.Capture(s,t,false,t);
            return s;
        }
        var sample=Next(0);
        var wire=new PulseSnapshot{Tick=15,Value=sample,Epoch=sample.FrameEpoch,Chain=sample.FrameChain,RuleFlags=sample.RuleFlags,
            RuleTime=sample.RuleTime,RuleFrameTime=sample.RuleFrameTime,FrameQuality=sample.Evidence};
        var received=JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(wire,DesktopLink.PacketJson.PulseSnapshot),Json.Default.PulseSnapshot);
        var copy=received.Value;
        copy.RuleTime=received.RuleTime;copy.RuleFlags=received.RuleFlags;
        copy.RuleFrameTime=received.RuleFrameTime;copy.FrameEpoch=received.Epoch;copy.FrameChain=received.Chain;
        var a=new RuleReading(sample);var b=new RuleReading(copy);
        string[] metrics=["cpu","workerCores","dpc","cpuTemp","low","p50","p95","p99","phiStutter","commit","pool","forecast"];
        Assert("本地传输不截断临界读数",a.Now==b.Now&&a.Source==b.Source&&a.FrameTime==b.FrameTime&&
            metrics.All(id=>double.IsFinite(a.Get(id))&&a.Get(id)==b.Get(id)),metrics.Length+" 项");
        var timer=new RuleBook.Timer();
        void Feed(Sample s)=>timer.Advance(rule,false,new RuleReading(s),out _,out _);
        Feed(Next(0));Feed(Next(1));
        var changed=Next(2);changed.FrameChain+=1;Feed(changed);
        Assert("帧链更换不能拼接前一段",!timer.Active&&timer.Hit==start+2000);
        Feed(Next(3));Feed(Next(4));
        var bad=Next(5);bad.RuleFlags=1;Feed(bad);
        Assert("无效帧和温度缺测不以零代替",!timer.Active&&timer.Hit<0&&double.IsNaN(new RuleReading(bad).Get("cpuTemp")));
        Feed(Next(6));Feed(Next(7));Feed(Next(12));
        Assert("间隔五秒重新起算",!timer.Active&&timer.Hit==start+12000);
        for(int i=0;i<=9;i++)Studio.Remember(Next(i,i<3?.1235:.1234));
        var first=Probe();
        var key=Count(first,"serial");
        var points=first.GetProperty("points");
        Assert("先触发后回退且保持时间按实到秒",Count(first,"opens")==1&&Count(first,"closes")==1&&points[2][3].GetBoolean()&&
              points[8][4].GetBoolean()&&points[7][2].GetInt32()==4&&Count(first,"valid")==10);
        for(int i=10;i<335;i++)Studio.Remember(Next(i));
        var same=Probe(key);
        Assert("写满环后旧试算仍固定原样本",first.GetRawText()==same.GetRawText(),"继续采样 325 次");
        rule.Seconds=3;
        var retuned=Probe(key);
        Assert("同一组数据只改变持续门槛",Count(retuned,"opens")==0&&Count(retuned,"longest")==2000);
        var newer=Probe();
        Assert("重新取样仅看最新三百条",newer.GetProperty("points").GetArrayLength()==300&&
              newer.GetProperty("points")[0][0].GetInt64()==start+35000&&Probe(key).TryGetProperty("error",out _));
        rule.Metric="cpu";rule.Threshold=90;rule.Release=80;rule.Seconds=5;
        for(int k=0;k<300;k++){
            var s=Next(400+k);s.Locked=k<291;
            if(k is >=294 and <=297)s.RuleFlags|=2;
            Studio.Remember(s);
        }
        var restricted=Probe();
        rule.DryRun=true;
        var simulated=Probe(Count(restricted,"serial"));
        Assert("保护模式切入与退出会重启执行规则的计时",Count(restricted,"opens")==0&&Count(restricted,"inhibited")==4&&
               Count(simulated,"opens")==1&&Count(simulated,"valid")==9);
        rule.Seconds=2;
        for(int k=0;k<300;k++){
            var s=Next(800+k);s.Locked=k<297;
            if(k==298)s.RuleFlags|=32;
            Studio.Remember(s);
        }
        var dropped=Probe();
        Assert("漏掉一拍不得推断连续达标",Count(dropped,"opens")==0&&Count(dropped,"skipped")==1&&Count(dropped,"longest")==1000);
        rule.Metric="cpuTemp";rule.Threshold=82;rule.Release=75;
        for(int k=0;k<300;k++){
            var s=Next(1200+k);s.CpuStamp=s.Time-k%5*1000;
            RuleBook.Capture(s,s.Time,false,s.Time);Studio.Remember(s);
        }
        var frozenTemp=Probe();
        Assert("每五秒冻结一次的封装温度不可凑够连续时间",Count(frozenTemp,"opens")==0&&Count(frozenTemp,"repeats")>0);
        rule.Metric="workerCores";rule.Threshold=1;rule.Release=.5;
        var stale=Next(0);stale.ProcessScanStamp-=4000;
        Assert("过期进程图不给出有效负载",double.IsNaN(new RuleReading(stale).Get("workerCores")));
        rule.Metric="low";rule.Threshold=75;rule.Release=90;
        for(int k=0;k<300;k++)Studio.Remember(Next(1600+k));
        var low=Probe();
        Assert("低值触发采用相反方向的不等式",Count(low,"opens")==1&&low.GetProperty("atEnd").GetBoolean());
        var requests=new[]{"trial", "trial -1 {}", "trial 0 null", "trial 0 {", "trial 0 {}", "trial 0 {\"rules\":[null]}",
                           "trial 0 []", "trial "+new string('a',5000)};
        Assert("格式错误与空规则均不会改动配置",requests.All(x=>Studio.Reply(x).Contains("\"error\""))&&
               initial==JsonSerializer.Serialize(App.Config,Json.Default.Settings));
        var chart=new TelemetryBlackboard();
        var q=Next(0);q.CompetitionState="watching";q.AudioGlitch=true;q.Commit=96;q.RuleFlags|=32;
        chart.Push(q);
        q=Next(1);q.CompetitionState="guarded";q.ShieldedCount=1;q.Scene="Media";chart.Push(q);
        chart.Push(Next(5));
        int bits=chart.Signals5[0];
        Assert("五秒记录保留短告警，场景和判断取桶末",chart.Count==3&&chart.Count5==1&&((bits>>18)&7)==3&&
            (bits&7)==2&&(bits&(16|512|32768|(1<<21)))==(16|512|32768|(1<<21))&&(chart.Signals[1]&512)==0);
        for(int j=1;j<=301;j++)chart.Push(Next(5+j*5));
        Assert("两种时间尺度独立回绕，不泄漏旧状态",chart.Count==300&&chart.Count5==300&&
              chart.Signals.All(v=>(v&512)==0)&&chart.Signals5.All(v=>(v&512)==0));
    }
}
