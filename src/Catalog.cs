namespace Pulse;
sealed record Metric(string Id,string Name,string Unit,Func<Sample,double> Get,double Max=100)
{
    public bool MediaFrame=>Id is "mediaFps" or "mediaP99";
    public bool Frame=>Id is "fps" or "low" or "p50" or "p95" or "p99" or "phiStutter" or "spikes";
}
static class Catalog
{
    public static readonly Metric[] All=[
        new("guard","状态","",s=>Math.Max(s.Severity,s.BrainAlert),3),
        new("fps","帧率","FPS",s=>s.Fps,240),new("low","1% Low","fps",s=>s.Low,240),
        new("p50","P50","ms",s=>s.P50,33),new("p95","P95","ms",s=>s.P95,33),
        new("p99","P99","ms",s=>s.P99,33),new("phiStutter","卡顿能量","",s=>s.ForegroundFrames&&s.FrameCount>=10?s.PhiStutter:double.NaN,1),
        new("spikes","长帧","次",s=>s.ForegroundFrames&&s.FrameCount>=10?s.Spikes:double.NaN,12),
        new("hz","刷新率","Hz",s=>s.Hz,240),new("desktop","桌面合成","fps",s=>s.Desktop,240),
        new("cpu","CPU","%",s=>s.Cpu),new("cpuTemp","CPU 温度","°C",s=>s.CpuTemp),
        new("pCore","P 核","%",s=>s.PCore),new("eCore","E 核","%",s=>s.ECore),
        new("cpuPower","CPU 功耗","W",s=>s.CpuPower,253),new("cpuMHz","CPU 频率","MHz",s=>s.CpuMHz,5600),
        new("dpc","DPC","%",s=>s.Dpc,20),new("topCpu","后台最高","%",s=>s.TopCpuPct),
        new("gpu","GPU","%",s=>s.Gpu),new("gpuTemp","GPU 温度","°C",s=>s.GpuTemp),
        new("gpuPower","GPU 功耗","W",s=>s.GpuPower,250),new("gpuMHz","GPU 频率","MHz",s=>s.GpuMHz,3000),
        new("vram","显存","GiB",s=>s.VramUsed,12),new("vramTemp","显存结温","°C",s=>s.VramTemp,110),
        new("memMHz","显存频率","MHz",s=>s.MemMHz,16000),new("fan","风扇","%",s=>s.Fan),
        new("fanRpm","转速","rpm",s=>s.FanRpm,3500),new("nvEnc","视频编码","%",s=>s.NvEnc),
        new("nvDec","视频解码","%",s=>s.NvDec),new("limitMask","GPU 限制","",s=>s.GpuLimitMask),
        new("memory","物理内存","%",s=>s.Memory),new("available","可用内存","GiB",s=>s.Available,32),
        new("commit","内存提交","%",s=>s.Commit),new("pool","非分页池","MiB",s=>s.Pool,4096),
        new("forecast","至 95%","秒",s=>s.Forecast,600),
        new("drives","硬盘温度","°C",s=>double.MaxNumber(s.Disk1Temp,s.Disk2Temp),80),
        new("disk1Temp","盘 1 温度","°C",s=>s.Disk1Temp,80),new("disk2Temp","盘 2 温度","°C",s=>s.Disk2Temp,80),
        new("disk1Read","盘 1 读","MiB/s",s=>s.Disk1Read,0),new("disk1Write","盘 1 写","MiB/s",s=>s.Disk1Write,0),
        new("disk2Read","盘 2 读","MiB/s",s=>s.Disk2Read,0),new("disk2Write","盘 2 写","MiB/s",s=>s.Disk2Write,0),
        new("disk1Ms","盘 1 响应","ms",s=>s.Disk1Ms,25),new("disk2Ms","盘 2 响应","ms",s=>s.Disk2Ms,25),
        new("disk1Queue","盘 1 队列","",s=>s.Disk1Queue,8),new("disk2Queue","盘 2 队列","",s=>s.Disk2Queue,8),
        new("disk1Ops","盘 1 IOPS","次/s",s=>s.Disk1Ops,0),new("disk2Ops","盘 2 IOPS","次/s",s=>s.Disk2Ops,0),
        new("disk1Probe2","盘 1 探头 2","°C",s=>s.Disk1Probe2,80),new("disk1Probe3","盘 1 探头 3","°C",s=>s.Disk1Probe3,80),
        new("disk2Probe2","盘 2 探头 2","°C",s=>s.Disk2Probe2,80),new("disk2Probe3","盘 2 探头 3","°C",s=>s.Disk2Probe3,80),
        new("disk1Life","盘 1 寿命","%",s=>s.Disk1Life),new("disk2Life","盘 2 寿命","%",s=>s.Disk2Life),
        new("down","下载","KiB/s",s=>s.Down,0),new("up","上传","KiB/s",s=>s.Up,0),
        new("tun","虚拟下行","KiB/s",s=>s.TunDown,0),new("tunUp","虚拟上行","KiB/s",s=>s.TunUp,0),
        new("ping","线路 A","ms",s=>s.Ping,150),new("proxyPing","线路 B","ms",s=>s.ProxyPing,150),
        new("jitter","A 抖动","ms",s=>s.Jitter,40),new("proxyJitter","B 抖动","ms",s=>s.ProxyJitter,40),
        new("loss","A 丢失","%",s=>s.Loss),new("proxyLoss","B 丢失","%",s=>s.ProxyLoss),
        new("netTop","流量首位","",s=>double.NaN),
        new("audio","音量","%",s=>s.Volume),new("mic","麦克风","",s=>s.MicMuted,1),
        new("battery","无线电量","%",s=>s.Battery),new("workers","计算进程","个",s=>s.Workers,28),
        new("workerCores","计算负载","核",s=>s.WorkerCores,28),new("workerMiB","计算内存","MiB",s=>s.WorkerMiB,0),
        new("clock","本机时间","",s=>double.NaN),
        new("mediaFps","播放应用提交","fps",s=>s.MediaFps,120),
        new("mediaP99","播放应用 P99","ms",s=>s.MediaP99,66)
    ];
    public static readonly Dictionary<string,int> Map=All.Select((m,i)=>(m.Id,i)).ToDictionary(k=>k.Id,k=>k.i);
    public static readonly Dictionary<string,string> Labels=All.ToDictionary(m=>m.Id,m=>m.Name+"|"+m.Unit);
    public static string N(double d,string fmt="0")=>double.IsFinite(d)?d.ToString(fmt):"—";
    // Foreground data can expire after sampling. A finite FPS copied from
    // the previous window is not a reading of the new foreground.
    internal static bool CanShowFrames(Sample s) => s.HasCurrentFrames && s.FrameCount > 0;
    internal static string MissingFrames(Sample s) =>
        s.InvalidContext || s.Evidence == FrameEvidence.ForegroundChanged ? "前台已变化，等待新采样" :
        s.FrameTimingExpired ? "前台帧读数已过期" : "前台画面缺测";

    // Preserve real zeros and tiny nonzero readings in both bar and details.
    static string PhiReading(double value) => value is > 0 and < .0005 ? "<0.001" : N(value, "0.###");
    static string DpcReading(double value) => value is > 0 and < .005 ? "<0.01" : N(value, "0.##");

    static string FrameInfo(Sample s)
    {
        if (!CanShowFrames(s)) return MissingFrames(s);
        string spikes = s.FrameCount >= 10 ? s.Spikes.ToString() : "—";
        string phi = s.FrameCount >= 10 ? PhiReading(s.PhiStutter) : "—";
        return s.FrameSource + (s.IsLoadingScreen ? " · 加载中" : "") + " · " + N(s.Hz) + " Hz · " + s.Backend +
            "\n1% Low  " + N(s.Low) + " FPS    P50/95/99  " + N(s.P50, "0.0") + "/" + N(s.P95, "0.0") + "/" + N(s.P99, "0.00") + " ms" +
            "\n前台间隔 " + s.FrameCount + " 个 · 长帧 " + spikes + " · Φ " + phi;
    }
    static string Short(string text,int n=12)=>text.Length>n?text[..(char.IsHighSurrogate(text[n-1])?n-1:n)]+"…":text;
    static string Speed(double n)=>n>=1024?N(n/1024,"0.#")+" MiB/s":N(n)+" KiB/s";
    internal readonly record struct AlertReading(int Level, string Label, string Detail)
    {
        internal string Message => string.IsNullOrEmpty(Detail) ? Label : Detail;
    }
    internal static AlertReading PrimaryAlert(Sample s)
    {
        // Keep the severity, title and description from the same source.
        // On a tie, show the hardware or resource alarm.
        int level = Math.Max(s.Severity, s.BrainAlert);
        if (level <= 0) return new(0, "", "");
        bool sensor = s.Severity >= s.BrainAlert;
        string label = sensor ? s.Warning : s.BrainStatus;
        string detail = sensor ? s.Detail : s.BrainDetail;
        return new(level, string.IsNullOrWhiteSpace(label) ? "查看预警" : label,
            string.IsNullOrWhiteSpace(detail) ? "" : detail);
    }
    static string StatusInfo(Sample s, bool clock)
    {
        var alert = PrimaryAlert(s);
        if (clock)
            return DateTimeOffset.FromUnixTimeMilliseconds(s.Time).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss") + "\n" +
                (alert.Level == 0 ? s.Warning + " · " + s.Detail :
                    alert.Detail.Length == 0 ? alert.Label : alert.Label + " · " + alert.Detail);
        return alert.Level > 0 ? alert.Message + "\n" + s.SceneReason :
            s.SceneReason + "\n" + s.BrainDetail + "\n" + s.Detail;
    }
    public static string Info(string id,Sample s)=>id switch{
        "guard" or "clock"=>StatusInfo(s,id=="clock"),
        "mediaFps" or "mediaP99"=>s.MediaPresenterPid>0
            ?"播放应用的画面提交节奏 · PID "+s.MediaPresenterPid+"\n"+N(s.MediaFps,"0.0")+" fps    P99 "+N(s.MediaP99,"0.0")+" ms\n原片帧率与真实丢帧请以播放器为准"
            :"等待播放应用的提交事件",
        "fps" or "low" or "p50" or "p95" or "p99" or "phiStutter" or "spikes" or "hz" or "desktop"=>FrameInfo(s),
        "memory" or "available" or "pool" or "commit" or "forecast"=>"可用 "+N(s.Available,"0.0")+" / "+N(s.Total,"0.0")+" GiB\n提交 "+N(s.Committed,"0.0")+" / "+N(s.Limit,"0.0")+" GiB · 内核池 "+N(s.Pool)+" MiB\n"+s.GrowthTop,
        "workers" or "workerCores" or "workerMiB" or "topCpu"=>"计算进程 "+s.Workers+" · "+N(s.WorkerCores,"0.0")+" 核 · "+N(s.WorkerMiB)+" MiB\n"+s.TopCpu+"  "+N(s.TopCpuPct,"0.0")+"%\n"+s.GrowthTop,
        "mic" or "audio" or "battery"=>s.Audio+"  "+N(s.Volume)+"% · "+(s.AudioMuted==1?"输出静音":"")+"\n麦克风 "+Mic(s)+"\n"+s.Wireless,
        "cpuPower"=>CpuPowerInfo(s),
        "gpu" or "gpuPower" or "gpuTemp" or "gpuMHz" or "vram" or "vramTemp" or "nvEnc" or "nvDec" or "fan" or "fanRpm" or "memMHz" or "limitMask"=>s.GpuSource+(s.GpuPowerAgeMs>=0?" · 本轮功耗读数延迟约 "+s.GpuPowerAgeMs+" ms":"")+"  "+N(s.GpuTemp)+"°C  "+N(s.GpuPower)+" W  "+N(s.GpuMHz)+" MHz\n显存 "+N(s.VramUsed,"0.0")+" / "+N(s.VramTotal,"0.0")+" GiB  "+N(s.VramTemp)+"°C\n解码 "+N(s.NvDec)+"% · 编码 "+N(s.NvEnc)+"% · "+s.GpuLimit+"\n"+s.VramTop,
        "down" or "up" or "tun" or "tunUp" or "netTop" or "ping" or "proxyPing" or "jitter" or "proxyJitter" or "loss" or "proxyLoss"=>"↓ "+Speed(s.Down)+"    ↑ "+Speed(s.Up)+"\nA "+N(s.Ping)+" ms · B "+N(s.ProxyPing)+" ms    "+s.Tun+"\n"+s.NetTop,
        _ when id=="drives" || id.StartsWith("disk",StringComparison.Ordinal)=>DiskInfo(id,s),
        _=>"P 核 "+N(s.PCore)+"%  ·  E 核 "+N(s.ECore)+"%    DPC "+(double.IsFinite(s.Dpc)?DpcReading(s.Dpc)+"%":"—")+"\n"+N(s.CpuTemp)+"°C  "+N(s.CpuPower)+" W  "+N(s.CpuMHz)+" MHz\n温度　"+s.CpuSource+" · "+s.TopCpu
    };
    static string WithUnit(double value,string unit,string fmt="0")=>double.IsFinite(value)?N(value,fmt)+unit:"—";
    static string CpuPowerInfo(Sample s)
    {
        if(!double.IsFinite(s.CpuPower))return string.IsNullOrWhiteSpace(s.CpuPowerSource)
            ? "暂无 CPU 封装功耗读数" : s.CpuPowerSource;
        string origin=string.IsNullOrWhiteSpace(s.CpuPowerSource)?"功耗来源未标明":s.CpuPowerSource;
        string mean=s.CpuPowerWindowMs>0?$"{s.CpuPowerWindowMs} ms 内的封装平均功耗":"CPU 封装功耗";
        string at=s.CpuPowerStamp>0?"    "+DateTimeOffset.FromUnixTimeMilliseconds(s.CpuPowerStamp).LocalDateTime.ToString("HH:mm:ss.fff"):"";
        return origin+at+"\n"+mean+"\n封装温度 "+WithUnit(s.CpuTemp,"°C","0.#")+"    CPU 负载 "+WithUnit(s.Cpu,"%","0.#");
    }
    static bool HasDisk(Sample s,int slot)=>s.DiskCount>=slot || s.DiskCount==0 && (slot==1 ?
        !string.IsNullOrEmpty(s.Disk1Name)||double.IsFinite(s.Disk1Temp)||double.IsFinite(s.Disk1Ops) :
        !string.IsNullOrEmpty(s.Disk2Name)||double.IsFinite(s.Disk2Temp)||double.IsFinite(s.Disk2Ops));

    internal static string DiskMetricName(Metric metric,Sample s)
    {
        if(metric.Id.StartsWith("disk1",StringComparison.Ordinal) && !string.IsNullOrEmpty(s.Disk1Label))
            return metric.Name.Replace("盘 1",s.Disk1Label,StringComparison.Ordinal);
        if(metric.Id.StartsWith("disk2",StringComparison.Ordinal) && !string.IsNullOrEmpty(s.Disk2Label))
            return metric.Name.Replace("盘 2",s.Disk2Label,StringComparison.Ordinal);
        return metric.Name;
    }

    static string DiskInfo(string id,Sample s)
    {
        string Line(int slot)
        {
            double temp=slot==1?s.Disk1Temp:s.Disk2Temp, life=slot==1?s.Disk1Life:s.Disk2Life, ms=slot==1?s.Disk1Ms:s.Disk2Ms;
            return s.DiskCaption(slot)+"   "+WithUnit(temp,"°C")+"   剩余寿命 "+WithUnit(life,"%")+"   响应 "+WithUnit(ms," ms","0.00");
        }
        if(id=="drives")
        {
            string summary=HasDisk(s,1)?Line(1)+"\n":"";
            if(HasDisk(s,2)) summary+=Line(2)+"\n";
            return summary+s.DiskSource;
        }
        int slot=id.StartsWith("disk2",StringComparison.Ordinal)?2:1;
        if(!HasDisk(s,slot)) return "此位置未识别到磁盘";
        return (slot==1?s.Disk1Name:s.Disk2Name)+"\n"+Line(slot)+"\n读取 "+
            WithUnit(slot==1?s.Disk1Read:s.Disk2Read," MiB/s","0.#")+"   写入 "+
            WithUnit(slot==1?s.Disk1Write:s.Disk2Write," MiB/s","0.#")+"\n"+s.DiskSource;
    }
    static string Mic(Sample s)=>s.MicMuted==1?"静音":s.MicMuted==0?"未静音":"未知";
    public static void Fill(BarSlot b,Slot slot,Sample s,TelemetryBlackboard board){
        int idx=Map[slot.Id];var m=All[idx]; double n=m.Get(s);
        b.Style=slot.Style;b.CompactLabel="";b.Label=DiskMetricName(m,s);b.Unit=m.Unit;b.Sub="";
        if (m.Frame && !CanShowFrames(s))
        {
            if (m.Id == "fps") b.Label = "前台提交";
            b.Value = "—"; b.Severity = 0; b.Count = 0; b.Percent = float.NaN;
            return;
        }
        b.Value = m.Id switch
        {
            "phiStutter" => PhiReading(n),
            "dpc" => DpcReading(n),
            "cpuPower" => N(n,"0.#"),
            _ => N(n, m.Unit is "GiB" or "ms" or "核" or "MiB/s" ? "0.#" : "0")
        };
        b.Severity=slot.Id switch{
            "guard"=>Math.Max(s.Severity,s.BrainAlert),"cpu" or "cpuTemp"=>s.Throttled||s.CpuTemp>=94?3:s.CpuTemp>=88?2:0,
            "gpu" or "gpuTemp"=>s.GpuThrottled?3:s.GpuTemp>=84?2:0,
            "memory"=>s.Memory>=90?2:0,"commit"=>s.Commit>=90?2:0,
            "battery"=>n<=15?2:0,"drives"=>s.Disk1Health>0||s.Disk2Health>0?3:n>=65?2:0,
            "vram" or "vramTemp"=>s.VramTemp>=96?2:0,_=>0};
        var local=DateTimeOffset.FromUnixTimeMilliseconds(s.Time).LocalDateTime;
        switch(slot.Id){
            case "guard":
                var alert=PrimaryAlert(s);
                b.Label=s.SceneName;
                b.Value=alert.Level>0?alert.Label:Short(s.BrainStatus,8);
                b.Sub=alert.Level==0&&(s.PackageVerified||s.ThermalGrade>0)?"G"+s.ThermalGrade:"";
                break;
            case "fps":b.Label=s.FrameSource;b.Sub=s.ForegroundFrames?"1%  "+N(s.Low)+" · "+N(s.Hz)+" Hz":N(s.Hz)+" Hz";break;
            case "cpu":b.Label= "CPU "+N(s.CpuTemp)+"°C";b.Sub="P "+N(s.PCore)+"  E "+N(s.ECore);break;
            case "gpu":b.Label= "GPU "+N(s.GpuTemp)+"°C";b.Sub=N(s.GpuPower)+" W";break;
            case "vram":b.Label="显存  "+N(s.VramTemp)+"°C";b.Sub="/ "+N(s.VramTotal,"0.#")+" GiB";break;
            case "memory":b.Sub="提交 "+N(s.Commit)+"%";break;
            case "drives":
                bool first=HasDisk(s,1), second=HasDisk(s,2);
                if(first && second){
                    b.Label=(string.IsNullOrEmpty(s.Disk1Label)?"盘 1":s.Disk1Label)+" · "+
                            (string.IsNullOrEmpty(s.Disk2Label)?"盘 2":s.Disk2Label);
                    if(b.Label.Length>11) b.CompactLabel="盘 1 · 盘 2";
                    b.Value=double.IsFinite(n)?N(s.Disk1Temp)+" / "+N(s.Disk2Temp):"—";
                }else if(first || second){
                    b.Label=s.DiskCaption(first?1:2);
                    b.Value=N(first?s.Disk1Temp:s.Disk2Temp);
                }
                break;
            case "down":case "up":case "tun":case "tunUp":
                if(n>=1024){b.Value=N(n/1024,"0.#");b.Unit="MiB/s";}
                b.Sub=slot.Id=="down"?"↑ "+Speed(s.Up):slot.Id=="up"?"↓ "+Speed(s.Down):Short(s.Tun);break;
            case "ping":b.Sub="±"+N(s.Jitter,"0.#")+" · "+N(s.Loss)+"%";break;
            case "proxyPing":b.Sub="±"+N(s.ProxyJitter,"0.#")+" · "+N(s.ProxyLoss)+"%";break;
            case "netTop":b.Value=string.IsNullOrEmpty(s.NetTop)?"—":Short(s.NetTop.Split(' ','\n','·')[0],14);b.Sub=Short(s.NetSource,18);break;
            case "topCpu":b.Sub=Short(s.TopCpu);break;
            case "audio":b.Label=s.AudioMuted==1?"输出静音":"输出音量";b.Sub="麦克风 "+Mic(s);break;
            case "mic":b.Value=Mic(s);b.Sub=Short(s.Audio);break;
            case "battery":b.Label=s.Charging?"充电中":s.BatteryName.Length>0?Short(s.BatteryName,13):"无线设备";break;
            case "workers":b.Sub=N(s.WorkerCores,"0.0")+" 核";break;
            case "clock":b.Label=local.ToString("MM / dd");b.Value=local.ToString("HH:mm:ss");b.Sub="星期"+"日一二三四五六"[(int)local.DayOfWeek];break;
            default:b.Sub=m.Unit;break;
        }
        var h=board.Fast[idx];b.Count=Math.Min(h.Count,slot.Seconds);
        double max=m.Id=="vram"&&s.VramTotal>0?s.VramTotal:m.Max;
        if(max==0 || m.Id=="cpuPower"){
            max=Math.Max(1,max);
            if(m.Id=="cpuPower"&&double.IsFinite(n))max=Math.Max(n,max);
            for(int j=0;j<b.Count;j++)if(h.At(j)>max)max=h.At(j);
        }
        b.Percent=(float)Math.Clamp(n/max*100,0,100);
        if(b.History.Length<300)b.History=new float[300];
        for(int j=0;j<b.Count;j++)b.History[b.Count-j-1]=(float)Math.Clamp(h.At(j)/max*100,0,100);
    }
}
