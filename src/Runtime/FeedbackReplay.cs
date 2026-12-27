#nullable enable
namespace Pulse;

internal sealed partial class StutterHistory
{
    // Points are in chronological order. v1 columns (unknown = -1)
    // 0 age ms, 1-2 playback / foreground P99 (tenths of a millisecond),
    // 3-5 P-core / GPU / commit (tenths of a percent), 6 down KiB/s,
    // 7-8 new audio glitches / draws since adjacent reading, 9 flags, 10 thermal grade.
    // Longest intervals are sent only once, with their own end time. A rolling
    // window may include the same interval for several consecutive samples.
    internal FeedbackReplay? Clip(long now)
    {
        static int Encode(double value,int scale=1) =>
            value>=0 && double.IsFinite(value) && value<=int.MaxValue/scale
                ? (int)Math.Round(value*scale) : -1;
        static int Delta(long value,long prior,bool continuous)=>
            continuous && prior>=0 && value>=prior && value-prior<=int.MaxValue ? (int)(value-prior) : -1;
        static int[] Interval(Gap gap,long at)=>gap.InWindow(at)
            ? [Encode(gap.DurationMs,10),Encode(at-gap.EndMs)] : [];
        int n=0;
        long latest=-1;
        for(int i=count;i>0;i--)
        {
            long at=ring[(end+ring.Length-i)%ring.Length].At;
            if(now-at is <0 or >SpanMs)continue;
            n++;
            latest=at;
        }
        if(n==0 || now-latest>2200)return null;
        var points=new int[n][];
        long last=-1,audio=-1,draws=-1;
        int j=0;
        for(int i=count;i>0;i--)
        {
            ref readonly var r=ref ring[(end+ring.Length-i)%ring.Length];
            if(now-r.At is <0 or >SpanMs)continue;
            bool contiguous=last>=0 && r.At-last is >0 and <=2000;
            int flags=(r.Active?1:0)|(r.Playback?2:0)|(r.Held?4:0)|(r.Draws>=0?8:0)|
                (r.Avoiding?16:0)|(r.HardwareEvent?32:0);
            long currentAudio=r.AudioAvailable?r.Audio:-1;
            points[j++]=[
                (int)(now-r.At),r.MediaMs>0?Encode(r.MediaMs,10):-1,
                r.ForegroundMs>0?Encode(r.ForegroundMs,10):-1,Encode(r.Performance,10),
                Encode(r.Gpu,10),Encode(r.Commit,10),Encode(r.Down),
                Delta(currentAudio,audio,contiguous),Delta(r.Draws,draws,contiguous),flags,r.Heat
            ];
            audio=currentAudio;
            draws=r.Draws;
            last=r.At;
        }
        return new FeedbackReplay{
            Version=1,Points=points,MediaGap=Interval(peakMedia,now),ForegroundGap=Interval(peakForeground,now),
            MediaNote=peakMedia.Note(now),ForegroundNote=peakForeground.Note(now)
        };
    }
}
