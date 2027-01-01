using System.Globalization; using System.Runtime.InteropServices; namespace Pulse; internal sealed class WarningMonitor : IDisposable {    internal static readonly CultureInfo CI=CultureInfo.InvariantCulture;
    internal sealed class Data {
        internal double at,ram=double.NaN,available=double.NaN,limit=double.NaN,used=double.NaN,
            pool=double.NaN,commit=double.NaN,cpu=double.NaN,gpu=double.NaN,vram=double.NaN,
            sys=double.NaN,ssd=double.NaN,ms0=double.NaN,ms1=double.NaN,q0=double.NaN,q1=double.NaN,
            ops0=double.NaN,ops1=double.NaN,dpc=double.NaN;
        internal bool throttle,gpuThrottle,fresh,events,perf,cpuUnverified,locked;
        internal int health0=-1,health1=-1;
        internal bool nvme0=true,nvme1=true;
        internal string disk0="盘 1",disk1="盘 2";
        internal bool MissingLatency {get{return perf&&((ops0>0&&double.IsNaN(ms0))||(ops1>0&&double.IsNaN(ms1)));}}
    }
    internal sealed class Signal {
        internal readonly int level;
        internal readonly string label,detail;
        internal Signal(int l,string s,string d){level=l;label=s;detail=d;}
    }
    internal sealed class Result {
        internal readonly Signal signal; internal readonly string state; internal readonly double at;
        internal Result(Signal s,string t,double stamp=0){signal=s;state=t;at=stamp;}
    }
    internal static string N(double d){return double.IsNaN(d)||double.IsInfinity(d)?"--":d.ToString("0.##",CI);}
    internal static string HeadroomText(double gib, bool small = false)
    {
        if (!double.IsFinite(gib) || gib < 0) return "—";
        double mib = gib * 1024;
        if (mib < 1) return "<1 MiB";
        if (gib < 1 || small && mib < 9999.5) return N(Math.Floor(mib + .5)) + " MiB";
        return N(gib) + " GiB";
    }
    internal sealed class Engine {
        internal readonly Queue<Data> samples=new Queue<Data>();
        readonly Dictionary<string,double> started=new Dictionary<string,double>();
        readonly Queue<double> corrected=new Queue<double>();
        readonly Queue<double> display=new Queue<double>();
        readonly Queue<double> retries=new Queue<double>();
        readonly List<Tuple<double,Signal>> alarms=new List<Tuple<double,Signal>>();
        internal int seen; internal string lastEvent="--";
        internal double lastTick=-1; bool lastLocked; double release=-1; Signal held=null;
        Signal best; internal string trend="--";
        internal readonly CommitTrend projection=new();
        internal static bool Storage(string src){
            return src=="disk"||src=="stornvme"||src=="storahci"||src=="storport"||src=="microsoft-windows-storport"||
              src=="microsoft-windows-storagemanagement"||src.StartsWith("iastor",StringComparison.Ordinal);
        }
        static int Count(Queue<double> q,double now,double duration) {
            while(q.Count>0 && now-q.Peek()>duration)q.Dequeue();
            return q.Count;
        }
        internal void Observe(string provider,int id,int level,double when,string stamp) {
            string src=(provider??"").ToLowerInvariant();
            Signal sig=null; int ttl=180;
            if(src=="microsoft-windows-whea-logger" && level>0 && level<=3) {
                if(level<=2) {sig=new Signal(3,"硬件错误","出现不可忽略的硬件错误，立即保存工作并停止高负载");ttl=1800;}
                else {
                    corrected.Enqueue(when);int n=Count(corrected,when,600);
                    sig=new Signal(n>=8?3:n>=3?2:1,"硬件纠错","10 分钟内 "+n+" 次硬件纠错"+(n>=3?"，暂停高负载并检查事件来源":"，留意是否连续发生"));
                    ttl=n>=3?600:120;
                }
            } else if(Storage(src) && (id==7||id==9||id==11||id==15||id==51||id==129||id==153||id==154||id==157)) {
                retries.Enqueue(when);int n=Count(retries,when,300);
                bool serious=id==7||id==11||id==15||id==154||id==157||n>=3;
                sig=new Signal(serious?3:2,id==129?"控制器复位":id==153?"磁盘重试":"存储异常",
                  "存储事件 "+id+"，5 分钟内 "+n+" 次，暂停写入并检查磁盘");ttl=serious?1800:600;
            } else if((src=="ntfs"||src=="microsoft-windows-ntfs") && (id==55||id==57||id==98||id==137||id==140) && level>0 && level<=3) {
                sig=new Signal(3,"文件系统","文件系统事件 "+id+"，暂停写入并先保护重要资料");ttl=1800;
            } else if(src=="display" && id==4101) {
                display.Enqueue(when);int n=Count(display,when,600);
                sig=new Signal(n>=3?3:2,"显示驱动重置","10 分钟内显示驱动恢复 "+n+" 次，暂停图形负载并保存工作");ttl=300;
            } else if(src=="microsoft-windows-resource-exhaustion-detector" && id==2004) {
                sig=new Signal(3,"资源不足","系统报告虚拟内存不足，尽快保存工作并降低内存负载");ttl=300;
            }
            if(sig==null)return;
            ++seen; lastEvent=stamp+" "+provider+"/"+id;
            if(alarms.Count>=128)alarms.RemoveAt(0);
            alarms.Add(Tuple.Create(when+ttl,sig));
        }
        bool Sustained(string k,bool yes,double duration,double t){
            if(!yes){started.Remove(k);return false;}
            double start;
            if(!started.TryGetValue(k,out start)){started[k]=t;return duration<=0;}
            return t-start>=duration;
        }
        void Add(int l,string s,string d){if(l>best.level)best=new Signal(l,s,d);}
        // Keep one distinct timer per condition. Literal keys avoid per-sample concatenation.
        void Temp((string Hot,string Warm) keys,string what,double x,double warm,double hot,double max,double t) {
            if(x>=max)Add(3,what+"过热",what+" "+N(x)+"°C，立即降低负载，检查散热");
            if(Sustained(keys.Hot,x>=hot,4,t))Add(2,what+"高温",what+" 持续 "+N(x)+"°C，请降低负载");
            if(Sustained(keys.Warm,x>=warm,8,t))Add(1,what+"偏热",what+" "+N(x)+"°C，留意散热");
        }
        void Disk((string Stall,string Severe,string Slow,string Busy) keys,string name,double ms,double queue,double ops,double t) {
            bool active=ops>=3 || queue>=1;
            if(Sustained(keys.Stall,ops==0 && queue>=1,10,t))Add(3,name+"停滞","请求排队但连续 10 秒无完成，暂停读写并检查存储");
            if(Sustained(keys.Severe,active && ms>=250,6,t))Add(3,name+"延迟",name+"持续高延迟 "+N(ms)+" ms，暂停读写");
            if(Sustained(keys.Slow,active && ms>=60,12,t))Add(2,name+"延迟",name+"平均响应 "+N(ms)+" ms，暂停批量传输并观察");
            if(Sustained(keys.Busy,active && ms>=25,16,t))Add(1,name+"繁忙",name+"平均响应 "+N(ms)+" ms，留意排队");
        }
        // Missing inputs affect confidence. Never turn a missing observation into a hot or zero reading.
        // L0 监测中 is immediate. Escalation to L1 needs several missing samples. This does not
        // change the cooling controller, the user's power mode, or the notification threshold.
        static bool Unknown(double d){return double.IsNaN(d)||double.IsInfinity(d);}
        static double Temperature(double value){
            return !Unknown(value)&&value>=1&&value<=150?value:double.NaN;
        }
        // Temperature endpoints are optional. Show a coverage hint on machines
        // without them and warn only when a previously working source disappears.
        bool hadCpuTemperature,hadGpuTemperature,hadVramTemperature;
        void CheckCoverage(Data x,double t){
            bool cpu=x.fresh&&(x.cpuUnverified||Unknown(x.cpu));
            bool gpu=x.fresh&&Unknown(x.gpu),vram=x.fresh&&Unknown(x.vram);
            hadCpuTemperature|=x.fresh&&!cpu;
            hadGpuTemperature|=x.fresh&&!gpu;
            hadVramTemperature|=x.fresh&&!vram;
            // An absent second disk, SATA device or virtual volume does not
            // owe us an NVMe SMART response. Its real I/O counters still apply.
            bool disk=x.nvme0&&Unknown(x.sys)||x.nvme1&&Unknown(x.ssd);
            bool flags=x.nvme0&&x.health0<0||x.nvme1&&x.health1<0;
            bool memory=Unknown(x.commit)||Unknown(x.available), driver=Unknown(x.dpc)||Unknown(x.pool);
            // PDH legitimately has no response time when no transfers finished.
            bool latency=x.MissingLatency;
            if(Sustained("sensors",!x.fresh,12,t))Add(1,"温度未更新","未收到新传感器数据，温度预警暂不可用");
            if(Sustained("cpuMissing",hadCpuTemperature&&cpu,8,t))Add(1,"CPU未更新","CPU 封装温度中断，可在监看页查看传感器状态");
            if(Sustained("gpuMissing",hadGpuTemperature&&gpu,12,t))Add(1,"GPU未更新","GPU 温度未接入，显卡高温预警受限");
            if(Sustained("vramMissing",hadVramTemperature&&vram,12,t))Add(1,"显存未更新","显存结温暂不可用，显存高温预警受限");
            if(Sustained("memoryMissing",memory,6,t))Add(1,"内存未更新","系统内存数据暂不可用");
            if(Sustained("driveMissing",disk,24,t))Add(1,"硬盘未更新","部分硬盘温度缺失，请核对存储驱动");
            if(Sustained("healthMissing",flags,30,t))Add(1,"盘状态缺失","部分硬盘的故障或警告标志暂不可用");
            if(Sustained("perf",!x.perf||latency,30,t))Add(1,"计数器缺失","部分磁盘性能计数器未接入，延迟预警受限");
            if(Sustained("kernelMissing",driver,30,t))Add(1,"驱动数据缺失","DPC 或内核非分页池未接入，部分预警受限");
            if(best.level==0){
                string missing=!x.fresh?"温度传感器":cpu?"CPU 读数":gpu?"GPU 温度":vram?"显存结温":memory?"内存数据":
                    disk?"硬盘温度":flags?"硬盘状态":!x.perf||latency?"磁盘计数器":driver?"驱动数据":null;
                if(cpu&&!hadCpuTemperature)best=new Signal(0,"监测中","CPU 温度未接入，温控只读。可用指标未触发预警");
                else if(missing!=null)best=new Signal(0,"监测中",missing+"暂未就绪，可用指标未触发预警");
            }
        }
        internal Signal Step(Data x){
            x.cpu=x.fresh?Temperature(x.cpu):double.NaN;
            x.gpu=x.fresh?Temperature(x.gpu):double.NaN;
            x.vram=x.fresh?Temperature(x.vram):double.NaN;
            double t=x.at;
            // A locked or powered-off display intentionally changes the cadence to 15 s.
            // Unlock can arrive just before the next slow tick. Discard genuinely stale history.
            double maxGap=lastLocked||x.locked?20:10;
            if(lastTick>=0&&(t-lastTick>maxGap||t<lastTick)){started.Clear();samples.Clear();held=null;}
            lastTick=t;lastLocked=x.locked;best=new Signal(0,"平稳","当前可用指标未触发预警");trend="--";
            while(samples.Count>0 && t-samples.Peek().at>310)samples.Dequeue();
            for(int i=alarms.Count-1;i>=0;--i){
                var alarm=alarms[i]; if(alarm.Item1<t){alarms.RemoveAt(i);continue;}
                var a=alarm.Item2;Add(a.level,a.label,a.detail);
            }
            if(x.health0>0||x.health1>0){
                bool failure=x.health0>1||x.health1>1;
                string drive=x.health1>=x.health0?x.disk1:x.disk0;
                Add(3,drive+(failure?"严重警告":"警告"),"NVMe 报告磁盘"+(failure?"严重警告":"警告")+"，停止写入并优先备份");
            }
            if(x.throttle&&x.fresh)Add(3,"热降频",x.gpuThrottle?"CPU 和 GPU 均已热降频，立即降低负载并检查散热":"已检测到 CPU 热降频，立即降低负载并检查散热");
            else if(x.gpuThrottle&&x.fresh)Add(3,"GPU热降频","已检测到 GPU 热降频，立即降低负载并检查显卡散热");
            Temp(("cpuHot","cpuWarm"),"CPU",x.cpu,85,90,97,t);
            Temp(("gpuHot","gpuWarm"),"GPU",x.gpu,80,84,90,t);
            Temp(("vramHot","vramWarm"),"显存",x.vram,90,96,102,t);
            Temp(("sysHot","sysWarm"),x.disk0,x.sys,60,65,72,t);
            Temp(("ssdHot","ssdWarm"),x.disk1,x.ssd,60,65,72,t);
            Disk(("sysStall","sysSevere","sysSlow","sysBusy"),x.disk0,x.ms0,x.q0,x.ops0,t);
            Disk(("ssdStall","ssdSevere","ssdSlow","ssdBusy"),x.disk1,x.ms1,x.q1,x.ops1,t);
            string Headroom() => "已提交 "+N(x.commit)+"%"+(x.limit>0 && x.used>=0 ? "，距提交上限 "+HeadroomText(Math.Max(0,x.limit-x.used),x.commit>=97):"")
                +"，物理可用 "+HeadroomText(x.available);
            if(x.commit>=97 || (x.limit>0&&x.limit-x.used<=0.50) || x.available<=0.35)
                Add(3,"内存告急",Headroom()+"。请立即保存工作，降低内存占用");
            if(Sustained("commitWarning",x.commit>=90||x.available<=1,6,t))
                Add(2,"内存紧张",Headroom()+"。可关闭闲置的大型应用");
            if(Sustained("commitAdvisory",x.commit>=83||x.available<=2,10,t))Add(1,"内存偏高",Headroom());
            if(Sustained("dpc2",x.dpc>=20,10,t))Add(2,"驱动负载","内核延迟过程调用持续占用 "+N(x.dpc)+"%，停止高负载并观察");
            if(Sustained("dpc1",x.dpc>=8,20,t))Add(1,"驱动负载","延迟过程调用占用偏高，若伴有卡顿请检查驱动");
            Data mid=null,longAgo=null,hotAgo=null;
            foreach(Data y in samples) {
                double age=t-y.at;
                if(age>=295)longAgo=y;
                if(age>=20)mid=y;
                if(age>=12)hotAgo=y;
            }
            double crossing=projection.Update((long)Math.Round(t*1000),x.commit,x.limit,x.locked);
            if (double.IsFinite(crossing))
            {
                trend=crossing.ToString(CI);
                if (crossing > 0 && crossing < 180 && x.commit >= 80)
                {
                    string text=(projection.Window<=8?"最近 "+projection.Window+" 次采样":"近 "+projection.Window+" 秒")+"的提交量持续增长。若速度不变，约 "+trend+" 秒到 95%";
                    if(crossing<90 && x.commit>=85)Add(2,"提交量预计偏高",text+"，请先保存工作");
                    else Add(1,"提交量上升",text+"，留意占用");
                }
            }
            if(longAgo!=null && x.pool-longAgo.pool>384 && mid!=null && x.pool>mid.pool+5) {
                Add(x.pool>=4096||x.pool-longAgo.pool>1024?2:1,"内核池增长","非分页池约 5 分钟增加 "+N(x.pool-longAgo.pool)+" MiB，留意驱动内存占用");
            }
            if(hotAgo!=null){
                if((x.disk1==hotAgo.disk1 && x.ssd>=55 && x.ssd-hotAgo.ssd>=7)||
                   (x.disk0==hotAgo.disk0 && x.sys>=55 && x.sys-hotAgo.sys>=7))
                    Add(1,"硬盘升温","约 12 秒内升温至少 7°C，留意散热");
            }
            if(!x.events)Add(1,"日志未接入","系统事件订阅中断，正在重连，部分预警不可用");
            CheckCoverage(x,t);
            samples.Enqueue(x);
            if(best.level>=2 && (held==null||best.level>=held.level)){held=best;release=t+30;}
            if(held!=null && t<release && held.level>best.level){
                if(best.level>=2)return new Signal(held.level,best.label,best.detail+"。刚出现"+held.label+"，仍在观察");
                return new Signal(held.level,"恢复观察","刚才出现"+held.label+"，"+(best.label=="平稳"?"等待指标稳定":best.detail));
            }
            if(t>=release)held=null;
            return best;
        }
    }
    [StructLayout(LayoutKind.Sequential)]
    struct PerfInfo {
        public uint cb;
        public UIntPtr commit,limit,peak,physical,available,cache,kernel,paged,nonpaged,page;
        public uint handles,processes,threads;
    }
    [DllImport("psapi.dll")] static extern bool GetPerformanceInfo(out PerfInfo info,uint cb);

    [DllImport("ntdll.dll")]static extern unsafe int NtQuerySystemInformation(int kind,void* buffer,uint bytes,out uint returned);
    PerfInfo baseline;
    long checkAt;
    bool fast;
    // Query only the page counts we need. Cross-check the undocumented layout
    // with PSAPI at startup and every 5 min. Invalid fields always fall back.
    unsafe bool Memory(out PerfInfo m){
        long tick=Environment.TickCount64;
        uint* data=stackalloc uint[256];
        bool native=NtQuerySystemInformation(2,data,1024,out var bytes)==0&&bytes>=120;
        if(tick>=checkAt||!fast||!native){
            if(!GetPerformanceInfo(out m,(uint)sizeof(PerfInfo)))return false;
            checkAt=tick+300000;
            baseline=m;
            fast=native&&m.physical<=uint.MaxValue&&data[13]==(ulong)m.limit&&
                Math.Abs((long)data[11]-(long)m.available)<16384&&Math.Abs((long)data[12]-(long)m.commit)<16384&&
                Math.Abs((long)data[29]-(long)m.nonpaged)<1024&&data[29]>0;
            return true;
        }
        if(data[13]==0||data[11]>(ulong)baseline.physical||data[12]>data[13]||data[29]==0||data[29]>(ulong)baseline.physical){
            fast=false;return GetPerformanceInfo(out m,(uint)sizeof(PerfInfo));
        }
        m=baseline;m.available=data[11];m.commit=data[12];m.limit=data[13];m.nonpaged=data[29];return true;
    }
    public void Dispose()=>log.Dispose();
    readonly Engine engine=new();
    readonly EventSampler log=new();
    public HardwareEvent[] Events=>log.Items;
    public void Read(Sample s){
        double now=Environment.TickCount64/1000d;
        s.HardwareNoise=log.Drain(now,engine);
        var x=new Data{at=now,events=log.Available,fresh=true,cpu=s.CpuTemp,gpu=s.GpuTemp,vram=s.VramTemp,
            // Only the HWiNFO thermal flag or explicit NVML SW/HW thermal bits set GpuThrottled.
            cpuUnverified=s.CpuStamp==0,throttle=s.Throttled,gpuThrottle=s.GpuThrottled,locked=s.Locked,
            sys=s.Disk1Temp,ssd=s.Disk2Temp,
            ms0=s.Disk1Ms,ms1=s.Disk2Ms,q0=s.Disk1Queue,q1=s.Disk2Queue,ops0=s.Disk1Ops,ops1=s.Disk2Ops,
            dpc=s.Dpc,perf=s.Locked||s.DiskCountersAvailable,
            nvme0=s.DiskCount>0&&s.Disk1Nvme,nvme1=s.DiskCount>1&&s.Disk2Nvme,
            disk0=s.DiskCaption(1),disk1=s.DiskCaption(2),
            health0=double.IsFinite(s.Disk1Health)?(int)s.Disk1Health:-1,
            health1=double.IsFinite(s.Disk2Health)?(int)s.Disk2Health:-1};
        if(Memory(out var m)&&m.physical>0&&m.limit>0){
            double unit=(double)m.page/1073741824;
            s.Pool=x.pool=unit*m.nonpaged*1024;
            s.Total=x.ram=unit*m.physical;
            s.Available=x.available=unit*m.available;
            s.Memory=100*(1-x.available/x.ram);
            s.Limit=x.limit=unit*m.limit;
            s.Committed=x.used=unit*m.commit;
            s.Commit=x.commit=x.used/x.limit*100;
        }
        var signal=engine.Step(x);
        if(double.TryParse(engine.trend,CI,out var sec))s.Forecast=sec;
        s.ForecastSpan=engine.projection.Window;
        s.ForecastRate=engine.projection.Rate;
        s.ForecastHeld=engine.projection.PriorPeak;
        s.Severity=signal.level;s.Warning=signal.label;s.Detail=signal.detail;
    }
}
