namespace Pulse;
internal static partial class Regression
{
    static List<string> output = new();
    static void Test(string group,string label,bool ok,string observed) => output.Add($"{group}|{label}|{(ok?"符合":"需复核")}|{observed}");
    static bool eq(double a,double b)=> Math.Abs(a-b)<1e-5;
    public static string[] Run() {
        output.Clear();
        StudioViewChecks();
        FeedbackChecks();
        DesktopPackets();
        RuleReplayChecks();
        HistoryReplayChecks();
        void F(string label,double[] intervals,int expected,double m,double p,double l) {
            double[] x=intervals.ToArray();int[] bins=new int[7];
            PresentListener.PacingFromIntervals(x,x.Length,out int s,out double v50,out double v95,out double v99,out double low,out double phi,bins);
            bool check=s==expected && eq(v50,m) && eq(v99,p) && (eq(low,l) || (double.IsNaN(l)&&double.IsNaN(low))) && bins.Sum()==x.Length && (expected==0?phi==0:phi>0 && phi<=1);
            Test("帧时间",label,check,$"P50 {v50:F2} ms，P99 {v99:F2} ms，1% Low {low:F2}，长帧 {s}，Φ {phi:F3}");
        }
        F("720 帧均匀 240 FPS",Enumerable.Repeat(1000d/240,720).ToArray(),0,1000d/240,1000d/240,240);
        F("720 个间隔里只有一个 100 ms",Enumerable.Repeat(4d,719).Append(100d).ToArray(),1,4,4,62.5);
        F("100 帧中两帧各 20 ms",Enumerable.Repeat(5d,98).Concat(new double[]{20,20}).ToArray(),2,5,20,50);
        F("99 个间隔不应计算低帧",Enumerable.Repeat(5d,99).ToArray(),0,5,5,double.NaN);
        F("60 FPS 附近的正常节奏",Enumerable.Repeat(16.67d,120).ToArray(),0,16.67,16.67,1000/16.67);
        F("低帧率下的相对阈值",Enumerable.Repeat(16d,118).Concat(new double[]{40,41}).ToArray(),1,16,40,2000d/81);
        F("刷新间隔正好等于阈值",Enumerable.Repeat(4d,100).Append(16.67).ToArray(),0,4,4,2000/20.67);

        bool Class(string exe,double rate,bool full=true,double gpu=0,bool worker=false,bool signal=true,bool library=false) => WorkloadClassifier.ClassifyBehavioralGame(exe,false,worker,signal,rate,full,library,gpu,out _);
        void C(string l,bool result,bool exp)=>Test("场景与豁免",l,result==exp,result?"命中":"未命中");
        C("守望先锋已知游戏名单",SceneClassifier.Game("Overwatch.exe"),true);
        C("游戏目录识别",SceneClassifier.InGameLibrary(@"E:\Games\Overwatch\_retail_\Overwatch.exe"),true);
        C("浏览器全屏播放排除",Class("chrome.exe",144),false);
        C("开发工具全屏排除",Class("Code.exe",144),false);
        C("启动器全屏排除",Class("MyLauncher.exe",240),false);
        C("陌生程序全屏 23.99 FPS",Class("sample.exe",23.99),false);
        C("陌生程序全屏 24 FPS",Class("sample.exe",24),true);
        C("窗口化无其他佐证",Class("sample.exe",140,false,24.9),false);
        C("窗口化 GPU 25%",Class("sample.exe",60,false,25),true);
        C("没有前台帧信号",Class("sample.exe",144,true,80,false,false),false);
        C("批量工作进程排除",Class("sample.exe",144,true,80,true),false);
        C("音频 Sonar 名称豁免",JobSafety.IsCompanion("SteelSeriesSonar.exe"),true);
        C("录制 OBS 名称豁免",JobSafety.IsCompanion("obs64.exe"),true);
        C("名单内代理名称豁免",JobSafety.IsCompanion("mihomo.exe"),true);
        C("本机代理界面进程名豁免",JobSafety.IsCompanion("一元机场.VIP.exe"),true);
        C("本机游戏伴随进程独立名称豁免",JobSafety.IsAntiCheatOrSystem("OWNeacClient.exe")||SceneClassifier.Guarded("OWNeacClient.exe")||SceneClassifier.Game("OWNeacClient.exe"),true);

        ThermalPolicy h=new(); int tick=0;
        void Feed(double temp,int times=1,double workers=0,bool throttle=false,bool same=false) {
            for(int i=0;i<times;i++){
                long t=100000+tick*1000;
                h.Step(new Sample{CpuTemp=temp,CpuSource="HWiNFO · DTS",CpuStamp=same?100000:t,Throttled=throttle,WorkerCores=workers,Cpu=35},tick*1000,t,false);tick++;
            }
        }
        void H(string name,int grade) => Test("温控",name,h.Grade==grade,$"G{h.Grade}，{h.Reason}");
        void reset(){h=new();tick=0;}
        Feed(55,80);H("常温 80 秒",0);
        Feed(80);H("80°C 首次保护",1);
        Feed(70,30);H("低温尚未满 30 秒",1);Feed(70);H("满 30 秒后恢复",0);
        reset();Feed(85,5);H("85°C 连续 4 秒",2);
        reset();Feed(88,5);H("88°C 连续 4 秒",3);
        reset();Feed(91);H("单次 91°C",3);Feed(90);H("两次至少 90°C",4);
        reset();Feed(94);H("单次 94°C",4);Feed(65,179);H("紧急保护未满 180 秒",4);Feed(65);H("紧急保护满 180 秒",0);
        reset();Feed(63,1,0,true);H("出现热降频信号",4);
        Feed(60,899);H("延长保护未满 15 分钟",4);Feed(60);H("延长保护满 15 分钟",0);
        reset();Feed(52);Feed(52,7,0,false,true);H("时间戳冻结 7 秒",0);Feed(52,1,0,false,true);H("时间戳冻结 8 秒，常温失联不得锁频",0);
        reset();Feed(48);Feed(52,1,5);H("仅 52°C，但每秒升 4°C 且后台占 5 核",0);
        reset();Feed(48);Feed(52,1,0);H("同样温升、无后台计算",0);

        var a=new MemoryShield();
        bool Disk(ulong gen,double q,double ops,double ms,long age=0) => a.ObserveDiskSample(gen,(long)gen*1000,(long)gen*1000+age,1000,q,ops,ms,0,double.NaN);
        void D(string name,bool res,bool exp) =>Test("内存保护",name,res==exp,$"磁盘连续静默次数 {a.QuietDiskStreak}，{(res?"通过磁盘条件":"未通过磁盘条件")}");
        D("一份空闲磁盘数据",Disk(1,0,0,double.NaN),false);
        D("重复同一份数据",Disk(1,0,0,double.NaN),false);
        D("第二份空闲数据",Disk(2,0,0,double.NaN),false);
        D("第三份空闲数据",Disk(3,0,0,double.NaN),true);
        D("队列达到 0.30 即重置",Disk(4,0.3,2,0.5),false);
        D("有 I/O 且延迟等于 8 ms",Disk(5,0,1,8),false);
        Disk(6,0,2,0.2);Disk(7,0,2,0.2);
        D("第三份数据已经过期",Disk(8,0,2,0.2,2600),false);
        var k=new CommitKalman();
        for(int t=0;t<120;t++) k.Update(70,42.76,1000*t);
        Test("内存保护","稳定负载无增长预测",!k.AlertActive&&double.IsNaN(k.ForecastTo95Sec),$"斜率 {k.VelocityPctPerSec:F4}");
        k.Update(78,42.76,120000);
        Test("内存保护","短时增加 8 个百分点",double.IsNaN(k.ForecastTo95Sec),$"持续增长预测有效 {double.IsFinite(k.ForecastTo95Sec)}");
        for(int t=121;t<161;t++)k.Update(78,42.76,t*1000);
        Test("内存保护","平台期后增长预测消退",!k.AlertActive&&Math.Abs(k.VelocityPctPerSec)<.001,$"斜率 {k.VelocityPctPerSec:F4}");
        k.Update(68,49,161000);
        Test("内存保护","提交上限跳变重置",!k.AlertActive&&eq(k.VelocityPctPerSec,0),$"斜率 {k.VelocityPctPerSec:F4}");
        var v=new SprtVerifier();
        void start(){v.Start(1,2,10,200,123,ThermalStage.Normal,10,"batch.exe");}
        SprtDecision Step(int i,double val,FrameEvidence ev=FrameEvidence.Valid,ulong epoch=1,ulong lease=2,ThermalStage stage=ThermalStage.Normal){
            var b=new FrameBlock{BlockId=i,ForegroundEpoch=epoch,LeaseEpoch=lease,Pid=10,Birth=200,SwapChain=123,FrameCount=200,Slowest1PctMeanMs=val,Evidence=ev};
            return v.Step(in b,stage);
        }
        void V(string name,SprtDecision got,SprtDecision exp,int count)=>Test("效果核验",name,got==exp&&v.Blocks==count,$"{got}，{v.Blocks}/47，Λ {v.LogLambda:F3}");
        start();V("加载数据丢弃",Step(1,100,FrameEvidence.SuspectedLoading),SprtDecision.Pending,0);
        V("事件丢失排除",Step(2,100,FrameEvidence.EventLoss),SprtDecision.Pending,0);
        V("过期调度批次排除",Step(3,100,lease:1),SprtDecision.Pending,0);
        V("重复数据块只计一次",Step(4,15),SprtDecision.Pending,1);V("重复块再次送入",Step(4,15),SprtDecision.Pending,1);
        Step(5,15);V("三块明显变慢",Step(6,15),SprtDecision.Regressed,3);
        start();for(int i=1;i<10;i++)Step(i,10);V("十块稳定",Step(10,10),SprtDecision.Accepted,10);
        start();for(int i=1;i<=5;i++)Step(i,10);var result=Step(6,10,stage:ThermalStage.Mild);
        V("切换温控档位后应中断并留下原 5 块计数",result,SprtDecision.Interrupted,5);
        start();Step(1,10);V("前台变化后应中断并留下原 1 块计数",Step(2,10,epoch:2),SprtDecision.Interrupted,1);
        start();for(int i=1;i<47;i++)Step(i,(i%7==4)?20:10);
        V("真正累计满 47 块仍未决",Step(47,10),SprtDecision.Inconclusive,47);
        void Cap(string label,uint baseHz,int grade,uint refHz,uint expected){
            uint res=PowerCoordinator.ComputeCap(baseHz,ThermalPolicy.FreqDeltaMHz((ThermalStage)grade),refHz);
            Test("频率与调度",label,res==expected,$"{res} MHz");
        }
        Cap("P 核 G0 基线",4500,0,5600,4500);
        Cap("P 核 G1 轻度",4500,1,5600,4300);
        Cap("E 核 G1 轻度",3800,1,4300,3600);
        Cap("P 核 G2 中度",4500,2,5600,4100);
        Cap("E 核 G2 中度",3800,2,4300,3400);
        Cap("P 核 G3 深度",4500,3,5600,3800);
        Cap("E 核 G4 紧急",3800,4,4300,3100);
        Cap("无限制基线在 G0 保持 0",0,0,5600,0);
        Cap("无限制基线转 G2",0,2,5600,5200);
        Cap("既有限频低于下限，不得抬高",1600,3,5600,1600);
        double iSum=0;
        double b0=JobGovernor.ComputePiStep(.02,ref iSum);
        Test("频率与调度","PI 目标值处无额外限制",b0==100,$"速率 {b0:F1}%");
        double b1=JobGovernor.ComputePiStep(.1,ref iSum);
        double b2=JobGovernor.ComputePiStep(.1,ref iSum);
        Test("频率与调度","PI 误差持续为正时下调",b1==82.8&&b2<b1,$"速率 {b1:F1}% → {b2:F1}%");
        double b3=JobGovernor.ComputePiStep(1.0,ref iSum);
        Test("频率与调度","PI 极端输入保护下限",b3==35&&iSum>=0&&iSum<=65,$"速率 {b3:F1}%，积分 {iSum:F2}");
        double r1=HybridJobScheduler.ComputeUtilityRisk(.4,true,0,true), r2=HybridJobScheduler.ComputeUtilityRisk(.4,true,.1,true);
        Test("频率与调度","卡顿增加风险分",eq(r1,.4)&&eq(r2,.46),$"风险分 {r1:F2} → {r2:F2}");
        Test("频率与调度","无资格进程计零分",HybridJobScheduler.ComputeUtilityRisk(.8,true,.4,false)==0,"风险分 0");
        Test("频率与调度","风险分有上限",HybridJobScheduler.ComputeUtilityRisk(4,true,.5,true)==1,"风险分 1");
        FastTiming timing=default;
        long step=System.Diagnostics.Stopwatch.Frequency/1000;
        long initial=10*step,major=initial+100*step;
        timing.Observe(1,0,initial,initial,initial,initial,initial,initial+step,false);
        timing.Observe(2,initial,major,major+step,major+251*step,major+253*step,major+254*step,major+255*step,true);
        var minor=major+350*step;
        timing.Observe(3,major,minor,minor,minor,minor+2*step,minor+2*step,minor+2*step,false);
        Test("快速循环","峰值包含同一次采样的完整分段",
            timing.LongestTick==2&&timing.Switched&&timing.Focus==step&&timing.Frames==250*step&&
            timing.Evidence==2*step&&timing.Cores==step&&timing.Publish==step&&timing.PeakTicks==255*step,
            timing.LongestTick.ToString());
        Test("快速循环","唤醒间隔与工作时间分开记录",
            timing.OverBudget==2&&timing.Over16Ms==1&&timing.Over100Ms==1&&timing.LongestGap==350*step,
            timing.LongestGap.ToString());
        AuditTail();
        Transfers();
        return output.ToArray();
    }
}
