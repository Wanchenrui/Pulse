#nullable enable
using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace Pulse;

/// <summary>
/// HWiNFO SM2 read-only, optional. Use the published strides, the original (non-user)
/// English labels and a coherent stamp. No HWiNFO settings, launches or driver access.
/// A missing, renamed, duplicate or unsupported temperature/flag pair is unusable.
/// </summary>
internal sealed unsafe class HwInfoShared
{
    const int Header=44,MaxBytes=8*1024*1024;
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)] static extern nint OpenFileMappingW(uint access,bool inherit,string name);
    [DllImport("kernel32.dll")] static extern byte* MapViewOfFile(nint file,uint access,uint high,uint low,nuint bytes);
    [DllImport("kernel32.dll")] static extern bool UnmapViewOfFile(byte* ptr);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll")] static extern nuint VirtualQuery(byte* address,MemoryInfo* info,nuint length);
    [StructLayout(LayoutKind.Sequential)] struct MemoryInfo
    {
        public nint Base,AllocationBase;
        public uint AllocationProtect,Partition;
        public nuint RegionSize;
        public uint State,Protect,Type;
    }
    long next;
    static uint U(ReadOnlySpan<byte> b,int i)=>BinaryPrimitives.ReadUInt32LittleEndian(b[i..]);
    static ReadOnlySpan<byte> Z(ReadOnlySpan<byte> buffer)
    {
        int last=buffer.IndexOf((byte)0);
        return last>=0?buffer[..last]:default;
    }
    static bool Region(uint offset,uint length,uint count,int min,int bytes)=>
        offset>=Header&&length>=min&&length<=4096&&count is >=1 and <=16384&&(ulong)offset+(ulong)length*count<=(uint)bytes;
    internal static bool Parse(ReadOnlySpan<byte> b,long utc,out long stamp,out double temperature,out bool throttled)
    {
        stamp=0;temperature=double.NaN;throttled=false;
        if(b.Length is <Header or >MaxBytes||U(b,0) is not (0x53695748 or 0x48576953)||U(b,4) is not (1 or 2))return false;
        long seconds=BinaryPrimitives.ReadInt64LittleEndian(b[12..]);
        if(seconds<=0||seconds>long.MaxValue/1000||!Sample.ValidStamp(seconds*1000,utc,4000))return false;
        uint s0=U(b,20),ss=U(b,24),sn=U(b,28),r0=U(b,32),rs=U(b,36),rn=U(b,40);
        if(!Region(s0,ss,sn,264,b.Length)||!Region(r0,rs,rn,316,b.Length)||s0+(ulong)ss*sn>r0)return false;
        int index=-1;
        for(int i=0;i<sn;i++)
        {
            var original=Z(b.Slice((int)(s0+i*ss)+8,128));
            if(!original.StartsWith("CPU [#0]"u8)||!original.EndsWith(": DTS"u8))continue;
            if(index!=-1)return false;
            index=i;
        }
        if(index<0)return false;
        int temps=0,flags=0;
        for(int i=0;i<rn;i++)
        {
            var row=b.Slice((int)(r0+i*rs),(int)rs);
            if(U(row,4)!=index)continue;
            var name=Z(row.Slice(12,128));
            double v=BinaryPrimitives.ReadDoubleLittleEndian(row[284..]);
            if(name.SequenceEqual("CPU Package"u8))
            {
                var unit=Z(row.Slice(268,16));
                bool celsius=unit.SequenceEqual("°C"u8)||unit.SequenceEqual("C"u8)||unit is [0xB0,0x43];
                if(U(row,0)!=1||!celsius||!double.IsFinite(v)||v is <1 or >125)return false;
                temperature=v;temps++;
            }
            if(name.SequenceEqual("Package/Ring Thermal Throttling"u8)||name.SequenceEqual("Package Thermal Throttling"u8))
            {
                if(U(row,0)!=8||v is not (0 or 1))return false;
                throttled=v==1;flags++;
            }
        }
        if(temps!=1||flags!=1)return false;
        stamp=seconds*1000;
        return true;
    }
    internal void Read(Sample s,long now)
    {
        if(now<next)return;
        nint handle=OpenFileMappingW(4,false,@"Global\HWiNFO_SENS_SM2");
        if(handle==0){next=now+30000;return;}
        byte* view=null;
        try
        {
            view=MapViewOfFile(handle,4,0,0,0);
            MemoryInfo info=default;
            if(view==null||VirtualQuery(view,&info,(nuint)sizeof(MemoryInfo))==0||
                info.RegionSize is <Header or >MaxBytes||info.State!=0x1000||info.Base!=(nint)view)return;
            var data=new ReadOnlySpan<byte>(view,(int)info.RegionSize);
            Span<byte> header=stackalloc byte[Header];
            data[..Header].CopyTo(header);
            if(!Parse(data,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),out var stamp,out var temp,out bool trip))return;
            System.Threading.Thread.MemoryBarrier();
            if(!data[..Header].SequenceEqual(header))return;
            s.CpuStamp=stamp;s.CpuTemp=temp;s.Throttled=trip;s.CpuSource="HWiNFO SM2 · DTS";
        }
        finally{if(view!=null)UnmapViewOfFile(view);CloseHandle(handle);}
    }
}
