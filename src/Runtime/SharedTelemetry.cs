using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace Pulse;

// Schema 4. All offsets are bytes. Only the daemon maps for writing. Each region has a
// single writer and its own aligned sequence word. A reader can skip a contended update.
internal sealed unsafe class SharedTelemetry:IDisposable
{
    internal const int Size=65536, Fast=0x80, Sensors=0x500, Focus=0x700, Brain=0x900,
        History=0x1000, Rows=300, Stride=160, Snapshot=History+Rows*Stride, MaxSnapshot=Size-Snapshot-16;
    const uint Magic=0x34534C50;
    [StructLayout(LayoutKind.Sequential)] struct Security {public uint Size;public nint Descriptor;public int Inherit;}
    [StructLayout(LayoutKind.Sequential)]
    struct Header {public uint Signature, Version;public long Frequency;public int Producer, Bytes;public long Birth;}
    [StructLayout(LayoutKind.Sequential,Size=Stride-8)]
    internal struct Row
    {
        internal long Generation,Time;
        internal ulong Epoch,Chain;
        internal int Owner,Presenter;
        internal float Cpu,PCore,ECore,CpuTemp,CpuMHz,Gpu,GpuTemp,GpuPower,Memory,Commit,Vram,Down,Up,
            Fps,Low,P99,Spikes,Decode,Encode,Desktop,WorkerCores,Available,Dpc,Volume;
        internal long PowerStamp;
        internal uint Flags;
    }
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string sddl,uint version,out nint descriptor,nint size);
    [DllImport("kernel32.dll",SetLastError=true,CharSet=CharSet.Unicode)] static extern nint CreateFileMappingW(nint file,Security* sa,uint protection,uint high,uint low,string name);
    [DllImport("kernel32.dll",SetLastError=true,CharSet=CharSet.Unicode)] static extern nint OpenFileMappingW(uint access,bool inherit,string name);
    [DllImport("kernel32.dll",SetLastError=true)] static extern byte* MapViewOfFile(nint map,uint access,uint high,uint low,nuint bytes);
    [DllImport("kernel32.dll")] static extern bool UnmapViewOfFile(byte* ptr);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll")] static extern nint LocalFree(nint ptr);
    nint handle;
    byte* memory;
    readonly bool owner;
    internal static void CheckLayout()
    {
        if(nint.Size!=8||sizeof(Header)>Fast||Fast+8+sizeof(FastTelemetryPlane)>Sensors||
           Sensors+8+sizeof(SensorTelemetryPlane)>Focus||Focus+8+sizeof(ForegroundPlane)>Brain||
           Brain+8+sizeof(BrainTelemetryPlane)>History||sizeof(Row)+8!=Stride||MaxSnapshot<8192)
            throw new InvalidDataException("共享遥测字段超出约定长度");
    }
    internal SharedTelemetry(Guid id,int daemon,long birth,bool writer)
    {
        CheckLayout();owner=writer;
        string name=@"Local\Pulse4.Telemetry."+id.ToString("N");
        try
        {
            if(writer)
            {
                using var identity=WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
                string sid=identity.User?.Value??throw new InvalidOperationException("缺少交互用户");
                string rights=DesktopLaunch.Elevated?"GR":"GA";
                string descriptor=$"D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;{rights};;;{sid})";
                if(!ConvertStringSecurityDescriptorToSecurityDescriptorW(descriptor,1,out var acl,0))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                try
                {
                    var sa=new Security{Size=(uint)sizeof(Security),Descriptor=acl};
                    handle=CreateFileMappingW(-1,&sa,4,0,Size,name);
                    if(handle!=0&&Marshal.GetLastWin32Error()==183)throw new IOException("遥测会话重名");
                }
                finally{LocalFree(acl);}
            }
            else handle=OpenFileMappingW(4,false,name);
            if(handle==0||(memory=MapViewOfFile(handle,writer?6u:4u,0,0,Size))==null)
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            var hdr=(Header*)memory;
            if(writer)
            {
                *hdr=new(){Version=4,Frequency=Stopwatch.Frequency,Producer=daemon,Bytes=Size,Birth=birth};
                Volatile.Write(ref hdr->Signature,Magic);
            }
            else if(Volatile.Read(ref hdr->Signature)!=Magic||hdr->Version!=4||hdr->Bytes!=Size||
                    hdr->Producer!=daemon||hdr->Birth!=birth||hdr->Frequency!=Stopwatch.Frequency)
                throw new InvalidDataException("监控会话与界面版本不一致");
        }
        catch{Dispose();throw;}
    }
    internal void Publish<T>(int offset,in T value) where T:unmanaged
    {
        if(!owner||offset<Fast||offset>Size-8-sizeof(T)||(offset&7)!=0)throw new InvalidOperationException();
        byte* dst=memory+offset;
        Interlocked.Increment(ref *(long*)dst);
        *(T*)(dst+8)=value;
        Interlocked.Increment(ref *(long*)dst);
    }
    internal bool Read<T>(int offset,out T value) where T:unmanaged
    {
        if(offset<Fast||offset>Size-8-sizeof(T)||(offset&7)!=0)throw new InvalidOperationException();
        byte* src=memory+offset;
        for(int i=0;i<4;i++)
        {
            long seq=Volatile.Read(ref *(long*)src);
            if(seq<=0||(seq&1)!=0)continue;
            T copy=*(T*)(src+8);
            Thread.MemoryBarrier();
            if(seq==Volatile.Read(ref *(long*)src)){value=copy;return true;}
        }
        value=default;return false;
    }
    internal void Record(long tick,Sample s)
    {
        Row entry=new(){Generation=tick,Time=s.Time,Epoch=s.FrameEpoch,Chain=s.FrameChain,Owner=s.ForegroundPid,Presenter=s.PresentPid,
            Cpu=(float)s.Cpu,PCore=(float)s.PCore,ECore=(float)s.ECore,CpuTemp=(float)s.CpuTemp,CpuMHz=(float)s.CpuMHz,Gpu=(float)s.Gpu,
            GpuTemp=(float)s.GpuTemp,GpuPower=(float)s.GpuPower,Memory=(float)s.Memory,Commit=(float)s.Commit,Vram=(float)s.VramUsed,
            Down=(float)s.Down,Up=(float)s.Up,Fps=s.ForegroundFrames?(float)s.Fps:float.NaN,Low=(float)s.Low,P99=(float)s.P99,
            Spikes=s.ForegroundFrames?s.Spikes:float.NaN,Decode=(float)s.NvDec,Encode=(float)s.NvEnc,Desktop=(float)s.Desktop,
            WorkerCores=(float)s.WorkerCores,Available=(float)s.Available,Dpc=(float)s.Dpc,Volume=(float)s.Volume,
            PowerStamp=s.GpuPowerStamp,Flags=(s.ForegroundFrames?1u:0)|(s.VideoActive?2u:0)|(s.GameForeground?4u:0)};
        Publish(History+(int)(tick%Rows)*Stride,in entry);
    }
    internal bool TrySnapshot(ReadOnlySpan<byte> payload)
    {
        if(!owner||payload.Length>MaxSnapshot)return false;
        byte* dst=memory+Snapshot;
        Interlocked.Increment(ref *(long*)dst);
        *(int*)(dst+8)=payload.Length;
        payload.CopyTo(new Span<byte>(dst+16,payload.Length));
        Interlocked.Increment(ref *(long*)dst);
        return true;
    }
    internal int ReadSnapshot(Span<byte> data)
    {
        byte* src=memory+Snapshot;
        for(int i=0;i<4;i++)
        {
            long seq=Volatile.Read(ref *(long*)src);
            if(seq<=0||(seq&1)!=0)continue;
            int n=*(int*)(src+8);
            if(n<=0||n>MaxSnapshot||n>data.Length)return 0;
            new ReadOnlySpan<byte>(src+16,n).CopyTo(data);
            Thread.MemoryBarrier();
            if(seq==Volatile.Read(ref *(long*)src))return n;
        }
        return 0;
    }
    public void Dispose()
    {
        if(memory!=null){UnmapViewOfFile(memory);memory=null;}
        if(handle!=0){CloseHandle(handle);handle=0;}
    }
}
