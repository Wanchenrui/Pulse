#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Pulse;

// PerfLib V2 exposes the same GPU Engine counter as PDH without formatting
// hundreds of zero-valued instances. Use only the verified, unscaled Windows
// 100 ns timer. Any incompatible registration or record layout falls back to PDH.
// https://learn.microsoft.com/windows/win32/perfctrs/using-the-perflib-functions-to-consume-counter-data
internal sealed unsafe partial class ActivityCollector
{
    [DllImport("advapi32.dll")] static extern uint PerfQueryCounterSetRegistrationInfo(nint computer,ref Guid set,uint code,
        uint counter,void* data,int capacity,out int actual);
    [DllImport("advapi32.dll")] static extern uint PerfOpenQueryHandle(nint computer,out nint handle);
    [DllImport("advapi32.dll")] static extern uint PerfAddCounters(nint handle,void* filter,int bytes);
    [DllImport("advapi32.dll")] static extern uint PerfQueryCounterData(nint handle,void* data,int capacity,out int actual);
    [DllImport("advapi32.dll")] static extern uint PerfCloseQueryHandle(nint handle);

    readonly record struct Engine(int Offset,int Bytes,long Ticks,int Pid,Work Kind);
    Dictionary<int,Engine> prior=new(),current=new();
    byte[] previous=[];
    long rawTime;
    nint raw;
    bool preferPdh;
    internal string Source=>preferPdh?"Windows GPU Engine · PDH":"Windows GPU Engine · PerfLib";

    bool OpenEngines()
    {
        var set=new Guid("978c167d-4764-4d9c-9824-14747351dc81"); // GPU Engine
        const uint id=2, timer=0x20510500;
        uint* fields=stackalloc uint[12];
        if(PerfQueryCounterSetRegistrationInfo(0,ref set,2,id,fields,48,out int n)!=0 || n!=48 ||
            fields[0]!=id || fields[1]!=timer || fields[5]!=0)return false;
        // PERF_COUNTER_IDENTIFIER plus a UTF-16 "*" and 8-byte alignment.
        new Span<uint>(fields,12).Clear();
        *(Guid*)fields=set;
        fields[5]=48;fields[6]=id;fields[7]=uint.MaxValue;fields[10]='*';
        return PerfOpenQueryHandle(0,out raw)==0 && raw!=0 &&
            PerfAddCounters(raw,fields,48)==0 && fields[4]==0;
    }

    void CloseEngines()
    {
        if(raw!=0)PerfCloseQueryHandle(raw);
        raw=0;rawTime=lastCollect=0;
        prior.Clear();current.Clear();previous=[];
    }

    bool TryEngines(long now,out GpuActivity activity)
    {
        activity=GpuActivity.Empty;
        if(raw==0&&!OpenEngines())return false;
        uint status=PerfQueryCounterData(raw,block,capacity,out int size);
        if(status==8 && size>capacity && size<=Limit) // ERROR_NOT_ENOUGH_MEMORY
        {
            capacity=Math.Min(Limit,size+32768);
            block=(byte*)NativeMemory.Realloc(block,(nuint)capacity);
            status=PerfQueryCounterData(raw,block,capacity,out size);
        }
        return status==0 && size>0 && size<=capacity && ParseEngines(new ReadOnlySpan<byte>(block,size),now,out activity);
    }

    static int I32(ReadOnlySpan<byte> data,int offset)=>BinaryPrimitives.ReadInt32LittleEndian(data[offset..]);
    static long I64(ReadOnlySpan<byte> data,int offset)=>BinaryPrimitives.ReadInt64LittleEndian(data[offset..]);

    internal bool ParseEngines(ReadOnlySpan<byte> data,long now,out GpuActivity activity)
    {
        activity=GpuActivity.Empty;
        // PERF_DATA_HEADER, one PERF_COUNTER_HEADER (PERF_MULTIPLE_INSTANCES),
        // then PERF_MULTI_INSTANCES. Validate lengths before slicing each block.
        if(data.Length is <72 or >Limit || I32(data,0)!=data.Length || I32(data,4)!=1 ||
           I32(data,48)!=0 || I32(data,52)!=4 || I32(data,56)!=data.Length-48 ||
           I32(data,64)!=data.Length-64)return false;
        int rows=I32(data,68);
        long stamp=I64(data,16);
        if(stamp<=0 || rows is <=0 or >16384 || rows>(data.Length-72)/32)return false;
        long ticks=stamp-rawTime,ms=now-lastCollect;
        bool pair=rawTime>0 && ms is >=200 and <=4500 && ticks is >=2000000 and <=45000000 &&
            Math.Abs(ticks-ms*10000)<=1000000;
        var frame=data;
        data=data[72..];
        current.Clear();
        if(prior.Count==0)
        {
            int initial=Math.Min(16384,rows+rows/4);
            prior.EnsureCapacity(initial);
            current.EnsureCapacity(initial);
        }
        dec.Clear();enc.Clear();comp.Clear();render.Clear();
        double decoder=0,encoder=0;
        bool matched=false;
        for(int i=0;i<rows;i++)
        {
            if(data.Length<32)return false;
            int size=I32(data,0),id=I32(data,4);
            if(size is <16 or >608 || (size&7)!=0 || size>data.Length-16 ||
               I32(data,size)!=8 || I32(data,size+4)!=16)return false;
            var name=MemoryMarshal.Cast<byte,char>(data[8..size]);
            int end=name.IndexOf('\0');
            long value=I64(data,size+8);
            if(end<=0 || value<0)return false;
            int offset=frame.Length-data.Length+8,bytes=end*2;
            data=data[(size+16)..];
            Engine row;
            if(prior.TryGetValue(id,out var old) && bytes==old.Bytes &&
               frame.Slice(offset,bytes).SequenceEqual(previous.AsSpan(old.Offset,bytes)))
            {
                row=old with {Offset=offset,Ticks=value};
                if(pair && value>=old.Ticks && old.Kind!=Work.Other)
                {
                    double load=(value-old.Ticks)*100d/ticks;
                    if(load<=120)
                    {
                        matched=true;
                        if(load>=.01)Count(row.Kind,row.Pid,load,ref decoder,ref encoder);
                    }
                }
            }
            else
            {
                // Instance numbers can be recycled or reordered. New identities
                // establish a baseline and must never inherit a previous PID's delta.
                Work kind=Parse(name[..end],out int pid);
                row=new Engine(offset,bytes,value,pid,kind);
            }
            if(!current.TryAdd(id,row))return false;
        }
        if(!data.IsEmpty || pair&&!matched)return false;
        // Retain one bounded snapshot rather than allocating a string for every
        // engine created by each new browser or compositor process.
        if(previous.Length<frame.Length)previous=new byte[Math.Min(Limit,frame.Length+32768)];
        frame.CopyTo(previous);
        (prior,current)=(current,prior);
        rawTime=stamp;lastCollect=now;
        if(pair)activity=Finish(now,decoder,encoder);
        else recent=GpuActivity.Empty;
        return true;
    }
}
