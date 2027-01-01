#nullable enable
using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace Pulse;

internal struct AudioReading
{
    internal string Name="";
    internal int[] Active=[], Sounding=[];
    internal bool SessionsReady;
    private bool attributed;
    private int endpointVersion, sessionVersion;
    // The sensor hub can consume this copy after a Core Audio callback. A previously
    // complete snapshot no longer vouches for the new endpoint or session set.
    internal readonly bool AttributionComplete => attributed && AudioCollector.Unchanged(endpointVersion, sessionVersion);
    internal void SetAttribution(bool complete, int endpoint, int session)
    {
        attributed=complete;
        endpointVersion=endpoint;
        sessionVersion=session;
    }
    internal double Volume=double.NaN, OutputMute=double.NaN, MicMute=double.NaN, Peak=double.NaN;
    public AudioReading() {}
    internal readonly void Publish(Sample s)
    {
        s.Audio=Name;s.Volume=Volume;s.AudioMuted=OutputMute;s.MicMuted=MicMute;s.AudioPeak=Peak;
    }
}

/// <summary>
/// Native Core Audio, one MTA owner for all actual work. The sinks are pinned for the process
/// lifetime, even if a driver sends a late callback. Callbacks only mark changes and signal the owner.
/// No capture stream is opened. Only the default microphone endpoint's mute bit is read.
/// </summary>
internal sealed unsafe class AudioCollector : IDisposable
{
    private static readonly Guid SessionManagerId=new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
    private static readonly Guid SessionControl2Id=new("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D");
    private static readonly Guid SessionNotificationId=new("641DD20B-4D41-49CC-ABA3-174B9477BB08");
    private static readonly Guid EnumeratorClass=new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid EnumeratorId=new("A95664D2-9614-4F35-A746-DE8DB63617E6");
    private static readonly Guid VolumeId=new("5CDF2C82-841E-4546-9722-0CF74078229A");
    private static readonly Guid MeterId=new("C02216F6-8C67-4B5B-9D00-D008E73E0064");
    private static readonly Guid VolumeSinkId=new("657804FA-D6AD-4496-8A60-352752AF4F89");
    private static readonly Guid DeviceSinkId=new("7991EEC9-7E89-4D85-8390-6C703CEC60C0");
    private static readonly Guid UnknownId=new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid FriendlyName=new("A45C254E-DF1C-4EFD-8020-67D146A850E0");

    [DllImport("ole32.dll")] private static extern int CoInitializeEx(nint reserved,uint mode);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("ole32.dll")] private static extern int CoCreateInstance(Guid* cls,nint outer,uint flags,Guid* id,nint* value);
    [DllImport("ole32.dll")] private static extern int PropVariantClear(Variant* value);
    [StructLayout(LayoutKind.Sequential)] private struct PropertyKey {public Guid Format;public uint Id;}
    [StructLayout(LayoutKind.Explicit,Size=24)]
    private struct Variant { [FieldOffset(0)] public ushort Type;[FieldOffset(8)] public char* Text; }
    private static nint Method(nint instance,int index) => (*(nint**)instance)[index];
    private static void Drop(ref nint instance)
    {
        if(instance!=0) ((delegate* unmanaged<nint,uint>)Method(instance,2))(instance);
        instance=0;
    }

    private static readonly nint[] Sinks=GC.AllocateArray<nint>(22,pinned:true);
    private static readonly nint DeviceSink, VolumeSink, SessionSink;
    private static int bindings, values, sessions;
    internal static bool Unchanged(int endpoint,int session) =>
        endpoint==Volatile.Read(ref bindings) && session==Volatile.Read(ref sessions);
    internal static readonly AutoResetEvent Changed=new(false);
    static AudioCollector()
    {
        fixed(nint* p=Sinks)
        {
            // Three immortal COM identities. Each consists of a vtable pointer, a ref count and its slots.
            DeviceSink=(nint)p;
            VolumeSink=(nint)(p+10);
            p[0]=(nint)(p+2);
            p[10]=(nint)(p+12);
            SessionSink=(nint)(p+16);
            p[16]=(nint)(p+18);
            p[1]=p[11]=p[17]=1;
            p[2]=p[12]=p[18]=(nint)(delegate* unmanaged<nint,Guid*,nint*,int>)&Query;
            p[3]=p[13]=p[19]=(nint)(delegate* unmanaged<nint,uint>)&Add;
            p[4]=p[14]=p[20]=(nint)(delegate* unmanaged<nint,uint>)&Release;
            p[5]=(nint)(delegate* unmanaged<nint,nint,uint,int>)&DeviceState;
            p[6]=p[7]=(nint)(delegate* unmanaged<nint,nint,int>)&DeviceChange;
            p[8]=(nint)(delegate* unmanaged<nint,int,int,nint,int>)&DefaultChanged;
            p[9]=(nint)(delegate* unmanaged<nint,nint,PropertyKey,int>)&PropertyChanged;
            p[15]=(nint)(delegate* unmanaged<nint,nint,int>)&VolumeChanged;
            p[21]=(nint)(delegate* unmanaged<nint,nint,int>)&SessionCreated;
        }
    }
    [UnmanagedCallersOnly]
    private static int Query(nint self,Guid* id,nint* output)
    {
        if(id==null || output==null) return unchecked((int)0x80004003);
        *output=0;
        if(*id!=UnknownId && *id!=(self==DeviceSink?DeviceSinkId:self==SessionSink?SessionNotificationId:VolumeSinkId)) return unchecked((int)0x80004002);
        *output=self;
        Interlocked.Increment(ref ((int*)self)[2]);
        return 0;
    }
    [UnmanagedCallersOnly] private static uint Add(nint self)=>(uint)Interlocked.Increment(ref ((int*)self)[2]);
    [UnmanagedCallersOnly] private static uint Release(nint self)=>(uint)Interlocked.Decrement(ref ((int*)self)[2]);
    private static int Notify(ref int version)
    {
        Interlocked.Increment(ref version);
        try {Changed.Set();} catch { } // Never unwind through a driver callback.
        return 0;
    }
    [UnmanagedCallersOnly] private static int DeviceChange(nint self,nint id)=>Notify(ref bindings);
    [UnmanagedCallersOnly] private static int DeviceState(nint self,nint id,uint state)=>Notify(ref bindings);
    [UnmanagedCallersOnly] private static int DefaultChanged(nint self,int flow,int role,nint id)=>Notify(ref bindings);
    [UnmanagedCallersOnly]
    private static int PropertyChanged(nint self,nint id,PropertyKey key)
    {
        if(key.Format==FriendlyName && key.Id==14) return Notify(ref bindings);
        return 0;
    }
    [UnmanagedCallersOnly] private static int SessionCreated(nint self,nint control)=>Notify(ref sessions);
    [UnmanagedCallersOnly] private static int VolumeChanged(nint self,nint info)=>Notify(ref values);

#if SENSOR_TEST
    internal static void TestNotify()
    {
        ((delegate* unmanaged<nint,nint,int>)Method(VolumeSink,3))(VolumeSink,0);
    }
#endif

    private bool initialized,deviceRegistered,outputRegistered,micRegistered;
    private nint devices,output,mic,meter;
    private long nextTry, checkBindings, checkVolume;
    private int lastBinding, lastValue;
    private AudioReading reading=new();

    private static int Hook(nint owner,int index,nint sink) =>
        ((delegate* unmanaged<nint,nint,int>)Method(owner,index))(owner,sink);

    private static nint Activate(nint device,Guid id)
    {
        nint endpoint=0;
        int status=((delegate* unmanaged<nint,Guid*,uint,nint,nint*,int>)Method(device,3))(device,&id,23,0,&endpoint);
        return status>=0?endpoint:0;
    }

    private static string Name(nint device)
    {
        nint store=0;
        if(((delegate* unmanaged<nint,uint,nint*,int>)Method(device,4))(device,0,&store)<0 || store==0) return "";
        var key=new PropertyKey{Format=FriendlyName,Id=14};
        Variant text=default;
        try
        {
            if(((delegate* unmanaged<nint,PropertyKey*,Variant*,int>)Method(store,5))(store,&key,&text)<0 || text.Type!=31 || text.Text==null) return "";
            return SensorUtil.Short(new ReadOnlySpan<char>(text.Text,LimitedLength(text.Text)),56);
        }
        finally {PropVariantClear(&text);Drop(ref store);}
    }

    private static int LimitedLength(char* s)
    {
        int size=0;while(size<100 && s[size]!=0) size++;
        return size;
    }

    private void Bind(int flow,ref nint endpoint,ref bool subscribed)
    {
        nint device=0;
        int status=((delegate* unmanaged<nint,int,int,nint*,int>)Method(devices,4))(devices,flow,0,&device);
        if(status<0 || device==0) return;
        try
        {
            if(flow==0)
            {
                reading.Name=Name(device);
                meter=Activate(device,MeterId);
            }
            endpoint=Activate(device,VolumeId);
            if(endpoint!=0) subscribed=Hook(endpoint,3,VolumeSink)>=0;
        }
        finally {Drop(ref device);}
    }

    private static void Unbind(ref nint endpoint,ref bool registered)
    {
        if(endpoint!=0 && registered) Hook(endpoint,4,VolumeSink);
        registered=false;
        Drop(ref endpoint);
    }

    // Retain bounded render-session controls on the MTA owner. Creation callbacks just
    // wake it. State 1 means active, not necessarily audible. Keep the two lists separate.
    struct Session { internal nint Control, Meter; }
    readonly Session[] controls=new Session[96];
    readonly nint[] managers=new nint[12];
    readonly bool[] registered=new bool[12];
    int managerCount,controlCount,sessionVersion;
    bool allEndpoints,allControls;
    long refreshSessions;
    static nint Interface(nint ptr,Guid id)
    {
        nint instance=0;
        return ptr!=0 && ((delegate* unmanaged<nint,Guid*,nint*,int>)Method(ptr,0))(ptr,&id,&instance)>=0?instance:0;
    }
    void OpenSessions()
    {
        allEndpoints=false;
        nint endpoints=0;
        if(((delegate* unmanaged<nint,int,uint,nint*,int>)Method(devices,3))(devices,0,1,&endpoints)<0||endpoints==0)return;
        try
        {
            uint count=0;
            if(((delegate* unmanaged<nint,uint*,int>)Method(endpoints,3))(endpoints,&count)<0)return;
            bool complete=count>0 && count<=managers.Length;
            for(uint i=0;i<Math.Min(count,(uint)managers.Length);i++)
            {
                nint device=0;
                if(((delegate* unmanaged<nint,uint,nint*,int>)Method(endpoints,4))(endpoints,i,&device)<0||device==0)continue;
                try
                {
                    var manager=Activate(device,SessionManagerId);
                    if(manager==0)continue;
                    managers[managerCount]=manager;
                    registered[managerCount]=Hook(manager,6,SessionSink)>=0;
                    complete&=registered[managerCount++];
                }
                finally {Drop(ref device);}
            }
            allEndpoints=complete && managerCount==count;
        }
        finally {Drop(ref endpoints);}
        refreshSessions=0;
    }
    void ReleaseControls()
    {
        for(int i=0;i<controlCount;i++){Drop(ref controls[i].Meter);Drop(ref controls[i].Control);}
        controlCount=0;
    }
    void CloseSessions()
    {
        ReleaseControls();
        for(int i=0;i<managerCount;i++)
        {
            if(registered[i])Hook(managers[i],7,SessionSink);
            Drop(ref managers[i]);
        }
        managerCount=0;refreshSessions=0;allEndpoints=allControls=false;
    }
    void DiscoverSessions(long now)
    {
        sessionVersion=Volatile.Read(ref sessions);
        ReleaseControls();reading.SessionsReady=false;allControls=true;
        refreshSessions=now+15000;
        // Count remaining endpoints even at capacity. Exactly 96 sessions with
        // no further entries is a full snapshot, a 97th session is truncation.
        for(int i=0;i<managerCount;i++)
        {
            nint manager=managers[i],list=0;
            if(!registered[i])refreshSessions=now+3000;
            if(((delegate* unmanaged<nint,nint*,int>)Method(manager,5))(manager,&list)<0||list==0)
            {allControls=false;continue;}
            try
            {
                int count=0;
                if(((delegate* unmanaged<nint,int*,int>)Method(list,3))(list,&count)<0 || count<0)
                {allControls=false;continue;}
                reading.SessionsReady=true;
                if(count>controls.Length-controlCount)allControls=false;
                for(int j=0;j<Math.Min(count,128)&&controlCount<controls.Length;j++)
                {
                    nint raw=0;
                    if(((delegate* unmanaged<nint,int,nint*,int>)Method(list,4))(list,j,&raw)<0||raw==0)
                    {allControls=false;continue;}
                    try
                    {
                        nint ctl=Interface(raw,SessionControl2Id);
                        if(ctl==0){allControls=false;continue;}
                        controls[controlCount++]=new Session{Control=ctl,Meter=Interface(raw,MeterId)};
                    }
                    finally {Drop(ref raw);}
                }
            }
            finally {Drop(ref list);}
        }
    }
    static int[] Copy(ReadOnlySpan<int> set,int[] old)=>set.SequenceEqual(old)?old:set.ToArray();
    bool ReadSessions(long now)
    {
        if(now>=refreshSessions||sessionVersion!=Volatile.Read(ref sessions))DiscoverSessions(now);
        Span<int> active=stackalloc int[96],audible=stackalloc int[96];
        int a=0,b=0;
        bool complete=deviceRegistered && allEndpoints && allControls && reading.SessionsReady;
        for(int i=0;i<controlCount;i++)
        {
            nint ctl=controls[i].Control;
            int state=0,pid=0;
            int stateResult=((delegate* unmanaged<nint,int*,int>)Method(ctl,3))(ctl,&state);
            if(stateResult!=0 || state is <0 or >2)complete=false;
            if(stateResult<0 || state!=1)continue;
            int pidResult=((delegate* unmanaged<nint,int*,int>)Method(ctl,14))(ctl,&pid);
            // AUDCLNT_S_NO_SINGLE_PROCESS returns a positive success status and
            // only the creator's PID. Keep protecting it, but never infer exclusivity.
            if(pidResult!=0 || pid<=0)complete=false;
            if(pidResult<0 || pid<=0)continue;
            if(!active[..a].Contains(pid))active[a++]=pid;
            if(ReadScaled(controls[i].Meter,3)>0.02&&!audible[..b].Contains(pid))audible[b++]=pid;
        }
        reading.Active=Copy(active[..a],reading.Active);reading.Sounding=Copy(audible[..b],reading.Sounding);
        return complete;
    }

    private void Reset()
    {
        CloseSessions();
        Unbind(ref output,ref outputRegistered);
        Unbind(ref mic,ref micRegistered);
        Drop(ref meter);
        if(devices!=0 && deviceRegistered) Hook(devices,7,DeviceSink);
        deviceRegistered=false;
        Drop(ref devices);
        reading=new AudioReading();
    }

    private void Open(long now)
    {
        if(!initialized)
        {
            if(CoInitializeEx(0,0)<0) {nextTry=now+30000;return;}
            initialized=true;
        }
        Guid cls=EnumeratorClass,id=EnumeratorId;
        nint handle=0;
        if(CoCreateInstance(&cls,0,1,&id,&handle)<0 || handle==0) {nextTry=now+15000;return;}
        devices=handle;
        lastBinding=Volatile.Read(ref bindings);
        deviceRegistered=Hook(devices,6,DeviceSink)>=0;
        Bind(0,ref output,ref outputRegistered);
        Bind(1,ref mic,ref micRegistered);
        OpenSessions();
        checkVolume=0;
        checkBindings=now+(!deviceRegistered?5000:output==0?15000:180000);
    }

    private static double ReadMute(nint endpoint)
    {
        int muted=0;
        if(endpoint==0 || ((delegate* unmanaged<nint,int*,int>)Method(endpoint,15))(endpoint,&muted)<0) return double.NaN;
        return muted==0 ? 0 : 1;
    }
    private static double ReadScaled(nint endpoint,int slot)
    {
        float value=0;
        if(endpoint==0 || ((delegate* unmanaged<nint,float*,int>)Method(endpoint,slot))(endpoint,&value)<0 || !(value>=0 && value<=1)) return double.NaN;
        return value*100d;
    }

    internal AudioReading Read(long now,bool idle)
    {
        if(idle)
        {
            if(devices!=0) Reset();
            return new AudioReading();
        }
        if(now<nextTry) return new AudioReading();
        if(devices==0 || lastBinding!=Volatile.Read(ref bindings) || now>=checkBindings)
        {
            Reset();
            Open(now);
            if(devices==0) return reading;
        }
        if(now>=checkVolume || lastValue!=Volatile.Read(ref values))
        {
            lastValue=Volatile.Read(ref values);
            reading.MicMute=ReadMute(mic);
            reading.OutputMute=ReadMute(output);
            reading.Volume=ReadScaled(output,9);
            checkVolume=now+((output!=0 && !outputRegistered || mic!=0 && !micRegistered)?1000:30000);
            if(output!=0 && !double.IsFinite(reading.Volume) || mic!=0 && !double.IsFinite(reading.MicMute)) checkBindings=now+1000;
        }
        bool complete=ReadSessions(now);
        reading.Peak=ReadScaled(meter,3); // Previous render period only. Never samples the microphone.
        reading.SetAttribution(complete && (reading.Peak is >=0 and <.20 ||
            double.IsFinite(reading.Peak) && reading.Sounding.Length>0),lastBinding,sessionVersion);
        if(meter!=0 && !double.IsFinite(reading.Peak)) checkBindings=now+1000;
        return reading;
    }

    public void Dispose()
    {
        Reset();
        if(initialized){CoUninitialize();initialized=false;}
    }
}
