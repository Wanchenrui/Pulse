using System.Runtime.InteropServices;

namespace Pulse;

// Single recorder thread. An external reader can make Windows reject
// MoveFileEx with ERROR_ACCESS_DENIED even when the directory is writable.
// Each optional snapshot has its own retry deadline, never a sampler sleep.
internal sealed class RecorderSnapshot
{
    private int failures;
    internal bool Blocked=>Volatile.Read(ref failures)>=2;
    internal bool Due(long tick,long deadline,bool changed)=>tick>=deadline || (changed && failures==0);

    internal static bool Contended(Exception e)=>
        e is UnauthorizedAccessException { HResult:unchecked((int)0x80070005) } ||
        e is IOException { HResult:unchecked((int)0x80070020) or unchecked((int)0x80070021) };

    internal long Publish(string path,string contents,long tick)
    {
        string pending=path+".tmp";
        try
        {
            File.WriteAllText(pending,contents);
            File.Move(pending,path,true);
        }
        catch(Exception e) when (Contended(e))
        {
            // The old complete snapshot stays available. On the next attempt
            // overwrite the scratch file with fresh data, never a queued value.
            int n=Math.Min(failures+1,6);
            Volatile.Write(ref failures,n);
            return tick+Math.Min(30000,1000<<(n-1));
        }
        Volatile.Write(ref failures,0);
        return tick+30000;
    }
}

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
