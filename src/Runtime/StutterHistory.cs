namespace Pulse;

/// <summary>
/// The policy thread owns the summary. The trace producer writes only QPC times
/// and transient chain numbers. Formatting is done after feedback rollback.
/// </summary>
internal sealed partial class StutterHistory
{
    const int SpanMs=15000;
    struct Reading
    {
        public long At,Draws,Audio;
        public ulong MediaKey,ForegroundKey,Epoch;
        public Gap MediaGap,ForegroundGap;
        public bool Unassigned,Invalid,Lost;
        public double MediaMs,ForegroundMs,Performance,Gpu,Commit,Down;
        public bool Active,Playback,Held,HardwareEvent,AudioAvailable,Avoiding;
        public int Heat;
    }
    readonly Reading[] ring=new Reading[24];
    int end,count;
    long lastReport=-1;

    internal void Observe(Sample s,long now,HudReport hud,bool unassigned=false)
    {
        if(s.Locked){count=end=0;trace?.Clear();return;}
        bool seen=hud!=null&&hud.ObservedSample>0&&s.Time-hud.ObservedSample is >=0 and <=2200;
        ring[end]=new()
        {
            At=now,Performance=s.PCore,Gpu=s.Gpu,Commit=s.Commit,Down=s.Down,
            Epoch=s.FrameEpoch,Invalid=s.InvalidContext,Lost=s.Evidence==FrameEvidence.EventLoss,Unassigned=unassigned,
            ForegroundKey=!s.InvalidContext&&s.ForegroundFrames&&s.PresentPid>0?s.FrameChain:0,
            MediaKey=s.VideoActive&&!unassigned&&s.MediaPresenterPid>0&&(!s.InvalidContext||s.SecondaryPresenterVerified)?s.MediaChain:0,
            Active=s.Leases>0||s.PackingCount>0||s.AntiHijackCount>0||s.HealedCount>0||
                s.ShieldedCount>0||s.GovernorActive||s.SpilloverActive,
            Playback=s.VideoActive,Held=s.OverlayProtected,HardwareEvent=s.HardwareNoise,Heat=s.ThermalGrade,
            MediaMs=s.VideoActive&&s.MediaPresenterPid>0?s.MediaP99:double.NaN,
            ForegroundMs=s.ForegroundFrames&&s.FrameCount>=10?s.P99:double.NaN,
            AudioAvailable=s.AudioEventsAvailable,Audio=s.AudioGlitches,
            Draws=seen?hud.Draws:-1,Avoiding=seen&&hud.Overlay=="avoiding"
        };
        end=(end+1)%ring.Length;
        if(count<ring.Length)count++;
    }

    static double Max(double peak,double value)=>double.IsFinite(value)?Math.Max(peak,value):peak;
    static string Value(double x,string unit)=>double.IsFinite(x)&&x>=0?$"{x:0.#}{unit}":"缺测";
    internal string[] Describe(long now)
    {
        peakMedia=peakForeground=default;
        if(lastReport>=0&&now-lastReport is >=0 and <1000)return [];
        lastReport=now;
        int n=0,playing=0,frames=0,active=0,held=0,avoiding=0,hud=0,heat=0;
        long previous=-1,priorAudio=-1,sound=0,draws=0,priorDraws=-1;
        bool eventSeen=false,discontinuous=false,gotAudio=false,gotDraws=false;
        double p=-1,gpu=-1,commit=-1,media=-1,front=-1,down=-1,low=double.PositiveInfinity;
        for(int i=count;i>0;i--)
        {
            ref readonly var v=ref ring[(end+ring.Length-i)%ring.Length];
            if(now-v.At is <0 or >SpanMs)continue;
            bool continuous=previous>=0&&v.At-previous is >0 and <=2000;
            if(!continuous&&n>0)discontinuous=true;
            if(v.AudioAvailable&&priorAudio>=0&&continuous&&v.Audio>=priorAudio)
            {sound+=v.Audio-priorAudio;gotAudio=true;}
            if(v.Draws>=0&&priorDraws>=0&&continuous&&v.Draws>=priorDraws)
            {draws+=v.Draws-priorDraws;gotDraws=true;}
            previous=v.At;
            priorAudio=v.AudioAvailable?v.Audio:-1;
            priorDraws=v.Draws;
            if(v.Draws>=0)hud++;
            if(v.Playback)playing++;
            if(v.Active)active++;
            if(v.Held)held++;
            if(v.Avoiding)avoiding++;
            if(double.IsFinite(v.MediaMs)&&v.MediaMs>0){media=Max(media,v.MediaMs);frames++;}
            front=Max(front,v.ForegroundMs);
            p=Max(p,v.Performance);gpu=Max(gpu,v.Gpu);commit=Max(commit,v.Commit);
            if(double.IsFinite(v.Down)&&v.Down>=0){low=Math.Min(low,v.Down);down=Max(down,v.Down);}
            heat=Math.Max(heat,v.Heat);
            eventSeen|=v.HardwareEvent;
            n++;
        }
        if(n==0||now-previous>2200)return ["近 15 秒缺少及时的采样，无法回看。"];
        MeasureGaps(now);
        string download=down>=0?$"{low:0.#}–{down:0.#} KiB/s":"缺测";
        string gaps=discontinuous?"，中间有采样缺口":"";
        return [
            $"反馈前 15 秒内共 {n} 条采样{gaps}。其中 {active} 条有进程调整，最高温控档位 G{heat}。",
            $"检测到播放 {playing} 条，可读播放帧时间 {frames} 条。各采样的 P99 最高值 · 播放 {Value(media," ms")}，前台 {Value(front," ms")}。",
            $"同一提交链的最长实测间隔 · 播放 {peakMedia.Text(now)}，前台 {peakForeground.Text(now)}。",
            $"负载峰值 · 性能核 {Value(p,"%")}，显卡 {Value(gpu,"%")}，内存提交 {Value(commit,"%")}。",
            $"整机下载 {download}，连续读数间音频中断增加 {Value(gotAudio?sound:-1," 次")}。"+
                (eventSeen?"最近有硬件或显示事件，请核对系统事件时间。":""),
            $"受保护屏幕存在 {held} 条。悬浮条回报 {hud} 条，其中避让 {avoiding} 条。连续回报间绘制增加 {Value(gotDraws?draws:-1," 次")}。",
            "各项峰值可能来自不同时间。正常暂停、切流和加载也会拉长提交间隔，无法由此判定解码掉帧、最终显示或卡顿原因。缺测不能当作零。"
        ];
    }
}
