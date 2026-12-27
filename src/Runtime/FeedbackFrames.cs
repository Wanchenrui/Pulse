using System.Diagnostics;

namespace Pulse;

internal sealed partial class PresentListener
{
    internal StutterHistory.FrameTrace Feedback { get; init; }
    partial void FeedbackPresent(ulong id,long qpc)=>Feedback?.Append(id,qpc);
    partial void FeedbackBoundary()=>Feedback?.Clear();
    partial void FeedbackLoss(long qpc)=>Feedback?.Lose(qpc);
}

internal sealed partial class StutterHistory
{
    // In-process only. A token is unique to the listener's (process instance,
    // chain, role) and is retired on reselection. Never persist it or send it to
    // the HUD. Keep this out of the shared telemetry ABI and scheduling inputs.
    internal sealed class FrameTrace
    {
        internal const int Mask=8191;
        internal readonly record struct Point(ulong Key,long Qpc);
        internal readonly Point[] Points=new Point[Mask+1];
        long published,cleared,lost,restarted;
        internal long End=>Volatile.Read(ref published);
        internal long Floor=>Volatile.Read(ref cleared);
        internal long Loss=>Volatile.Read(ref lost);
        internal void Lose(long qpc)=>Volatile.Write(ref lost,qpc);
        internal void Clear()
        {
            Volatile.Write(ref restarted,Stopwatch.GetTimestamp());
            Volatile.Write(ref cleared,End);
            Volatile.Write(ref lost,0);
        }
        // The listener's existing data lock serializes successful paired presents.
        // The feedback reader never takes that lock, even while replaying the ring.
        internal void Append(ulong key,long qpc)
        {
            if(qpc<Volatile.Read(ref restarted))return;
            long index=published;
            Points[index&Mask]=new(key,qpc);
            Volatile.Write(ref published,index+1);
        }
    }

    FrameTrace trace;
    internal FrameTrace Connect()=>trace=new();
    Gap peakMedia,peakForeground;

    [Flags]
    internal enum Quality : byte
    {
        None=0, Boundary=1, Unassigned=2, Missing=4, Shortened=8, Lost=16, Unordered=32, Interrupted=64, Quiet=128
    }

    internal readonly record struct Gap(double StartMs,double EndMs,double DurationMs,Quality Flags)
    {
        internal bool InWindow(long now)=>DurationMs>0&&StartMs>=now-SpanMs&&StartMs<EndMs&&EndMs<=now&&
            (Flags&(Quality.Lost|Quality.Unordered))==0;
        internal string Note(long now)
        {
            if((Flags&Quality.Lost)!=0)return "ETW 有事件丢失";
            if((Flags&Quality.Unordered)!=0)return "提交记录乱序";
            if((Flags&Quality.Shortened)!=0)return "记录已截短";
            if((Flags&Quality.Unassigned)!=0)return InWindow(now)?"部分播放归属不明":"播放归属不明";
            if((Flags&Quality.Interrupted)!=0)return "采样中断";
            if((Flags&Quality.Boundary)!=0||DurationMs>0&&!InWindow(now))return "跨回看边界的间隔已排除";
            if((Flags&Quality.Quiet)!=0)return "末段未见后续提交，可能暂停或投递延迟";
            if((Flags&Quality.Missing)!=0&&InWindow(now))return "部分时段缺测";
            return InWindow(now)?"":"缺测";
        }
        internal string Text(long now)
        {
            string note=Note(now);
            if(!InWindow(now))return note=="缺测"?note:$"缺测（{note}）";
            string extra=note.Length>0?"，"+note:"";
            return $"{DurationMs:0.0} ms（反馈前约 {(now-EndMs)/1000:0.00} 秒结束{extra}）";
        }
        internal Gap With(Quality flag)=>this with {Flags=Flags|flag};
        internal Gap Merge(Gap next)=>next.DurationMs>=DurationMs?next.With(Flags):With(next.Flags);
    }

    // Translate QPC once per report. Duration is always computed from the two
    // event timestamps, independent of callback arrival time or polling phase.
    readonly record struct Clock(long Tick,long Qpc)
    {
        internal double At(long value)=>Tick+(value-Qpc)*(1000d/Stopwatch.Frequency);
    }

    struct Track
    {
        ulong key;
        long last;
        internal Gap Read(FrameTrace trace,long from,long to,Clock clock,long now,ulong selected,
            double left,double right,bool continuous,Quality quality)
        {
            if(!continuous||key!=selected)last=0;
            key=selected;
            Gap peak=default;
            if(key==0)return peak.With(quality);
            // Match both endpoints, even when a single long gap straddles two
            // observations. A pause with no second present has no duration.
            bool after=false;
            for(long i=from;i<to;i++)
            {
                var p=trace.Points[i&FrameTrace.Mask];
                if(p.Key!=key)continue;
                double at=clock.At(p.Qpc);
                if(at<left)
                {
                    if(left==now-SpanMs)last=p.Qpc;
                    continue;
                }
                if(at>=right)continue;
                if(at>now)
                {
                    if(!after&&last>0&&p.Qpc-last>Stopwatch.Frequency/4)quality|=Quality.Boundary;
                    after=true;
                    continue;
                }
                if(last!=0)
                {
                    if(p.Qpc<last)quality|=Quality.Unordered;
                    else if(p.Qpc>last)
                    {
                        double ms=(p.Qpc-last)*(1000d/Stopwatch.Frequency);
                        double start=clock.At(last);
                        if(start<now-SpanMs)
                        {
                            if(ms>=250)quality|=Quality.Boundary;
                        }
                        else if(ms>=peak.DurationMs)peak=new(start,at,ms,Quality.None);
                    }
                }
                last=p.Qpc;
            }
            if(double.IsPositiveInfinity(right)&&last>0&&now-clock.At(last)>600)quality|=Quality.Quiet;
            return peak.With(quality);
        }
    }

    void MeasureGaps(long now)
    {
        if(trace==null)return;
        var clock=new Clock(Environment.TickCount64,Stopwatch.GetTimestamp());
        long floor=trace.Floor,to=trace.End,from=Math.Max(floor,to-(FrameTrace.Mask+1-64));
        bool lost=trace.Loss>0&&clock.At(trace.Loss)>=now-SpanMs;
        bool shortened=from>floor&&clock.At(trace.Points[from&FrameTrace.Mask].Qpc)>now-SpanMs;
        Track media=default,front=default;
        for(int i=count;i>0;i--)
        {
            int k=(end+ring.Length-i)%ring.Length;
            ref var v=ref ring[k];
            v.MediaGap=v.ForegroundGap=default;
            if(now-v.At is <0 or >SpanMs)continue;
            ref readonly var prev=ref ring[(k+ring.Length-1)%ring.Length];
            ref readonly var next=ref ring[(k+1)%ring.Length];
            bool adjacent=i<count&&v.At-prev.At is >0 and <=2000&&prev.At>=now-SpanMs;
            bool followed=i>1&&next.At-v.At is >0 and <=2000&&next.At<=now;
            // Use the nearest verified 1 Hz selection, bounded by adjacent samples.
            double left=Math.Max(now-SpanMs,adjacent?(prev.At+v.At)*.5:v.At-1000);
            double right=followed?(next.At+v.At)*.5:double.PositiveInfinity;
            if(i>1&&next.At<=now&&!followed)right=v.At+1000;
            Quality state=i<count&&prev.At>=now-SpanMs&&!adjacent?Quality.Interrupted:Quality.None;
            lost|=v.Lost;
            ulong main=v.ForegroundKey,video=v.MediaKey;
            // A 1 s lapse in the short FPS estimator may be exactly the interval
            // being reported. Carry one verified key, never across an identity change.
            if(adjacent&&!v.Invalid&&v.Epoch!=0&&prev.Epoch==v.Epoch&&main==0)main=prev.ForegroundKey;
            if(adjacent&&!v.Invalid&&v.Playback&&!v.Unassigned&&video==0)video=prev.MediaKey;
            v.ForegroundGap=front.Read(trace,from,to,clock,now,main,left,right,adjacent,
                main==0?state|Quality.Missing:state);
            v.MediaGap=media.Read(trace,from,to,clock,now,video,left,right,adjacent,
                v.Unassigned?state|Quality.Unassigned:v.Playback&&video==0?state|Quality.Missing:state);
            peakMedia=peakMedia.Merge(v.MediaGap);
            peakForeground=peakForeground.Merge(v.ForegroundGap);
        }
        // Reserve 64 slots for arrivals. If a busy producer caught up or
        // the session restarted during the scan, none of this view is trusted.
        Thread.MemoryBarrier();
        if(trace.End-from>FrameTrace.Mask||trace.Floor!=floor)
        {
            peakMedia=peakForeground=default(Gap).With(Quality.Shortened);
            return;
        }
        Quality problem=lost?Quality.Lost:shortened?Quality.Shortened:Quality.None;
        peakMedia=peakMedia.With(problem);
        peakForeground=peakForeground.With(problem);
    }
}
