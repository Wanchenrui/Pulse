using System.Runtime.InteropServices;

namespace Pulse;

// Called from the recorder, never the thread handling foreground events or input.
// A transient full volume should not leave a permanent error or cause a retry storm.
// This budget is only for optional recordings, never for restoring a scheduling lease.
internal sealed class RecordingSpace
{
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
    static extern bool GetDiskFreeSpaceExW(string directory,out ulong available,nint total,nint free);

    internal const long MiB=1024*1024;
    long next;
    internal bool CanWriteStatus { get; private set; }=true;
    internal long Failures { get; private set; }
    internal long FreeMiB { get; private set; }=-1;
    internal volatile bool Paused;
    internal string Notice=>Paused?"磁盘可用空间不足，历史记录已暂停。可用空间恢复到 512 MiB 后自动继续。":"";

    internal static long Available(string directory)=>
        GetDiskFreeSpaceExW(directory,out var bytes,0,0)?(long)Math.Min(bytes,long.MaxValue):-1;

    internal static bool Full(IOException e)=>e.HResult is unchecked((int)0x80070070) or unchecked((int)0x80070027);
    internal bool Due(long now)=>now>=next;
    internal bool Refresh(long now,long free)
    {
        bool prior=Paused;
        next=now+30000;
        if(free<0)return false;
        FreeMiB=free/MiB;
        CanWriteStatus=FreeMiB>=16;
        Paused=FreeMiB<(prior?512:256);
        return prior!=Paused;
    }
    internal void BackOff(long now)
    {
        next=now+30000;
        FreeMiB=-1;
        Paused=true;
        CanWriteStatus=false;
        Failures++;
    }
}
