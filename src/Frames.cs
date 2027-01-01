using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Pulse;

// Primitive-only snapshot so GraphicsProbe.csproj and SensorTests.csproj compile Frames.cs without Core/*.cs.
internal struct PresentSnapshot
{
    public double Fps, DesktopFps, Low, P50, P95, P99, PhiStutter;
    public int FrameCount, Spikes, PresenterPid, MediaPresenterPid;
    public double MediaFps,MediaP99;
    public ulong MediaChain;
    public long LastPresentQpc, LastArrivalQpc;
    public ulong DominantSwapChain;
    public byte ForegroundFrames, IsLoadingScreen, Evidence;
    public int Bin0, Bin1, Bin2, Bin3, Bin4, Bin5, Bin6;
}

internal struct PresentBlock
{
    public long BlockId, StartQpc, EndQpc;
    public ulong ForegroundEpoch, LeaseEpoch, SwapChain;
    public long Birth;
    public int Pid, FrameCount, Exceedances;
    public double Slowest1PctMeanMs, PhiBlock;
    public byte Evidence;
}

// Keep each (process, swap chain) separate. Only a successful foreground-family
// Present is an app frame. A compositor event or a guessed refresh rate is not.
internal sealed partial class PresentListener:IDisposable {
    static readonly Guid dxgi=new Guid("ca11c036-0102-4a2d-a6ad-f03cfed5d3c9"),d3d9=new Guid("783aca0a-790e-4d7f-8451-aa850511c6b9");
    static readonly Guid audio=new("ae4bd3be-f36f-45b6-8d21-bdd6fb832853");
    internal volatile bool AudioAvailable;
    internal long Glitches;
    static readonly Guid dwm=new Guid("9e9bba3c-2e38-40cb-99f4-9e8281425164");
    const uint ModeRealtime=0x100,ModeSmall=0x10000000,FlagGuid=0x20000,RawRecords=0x10001100;
    const uint PidFilter=0x80000004,IdFilter=0x80000200;
    const ulong Invalid=ulong.MaxValue;
    const int MaxQueue=4096;
    const int BlockRingSize=16;

    // FrameEvidence byte values matching Core/Contracts.cs
    const byte EvValid=0,EvInsufficient=1,EvDeliveryDelayed=2,EvEventLoss=3,EvForegroundChanged=4,EvSuspectedLoading=6,EvWindowTruncated=7;

    [StructLayout(LayoutKind.Explicit,Size=120)]
    struct Properties{
        [FieldOffset(0)] public uint bytes;
        [FieldOffset(40)] public uint clock;
        [FieldOffset(44)] public uint flags;
        [FieldOffset(48)] public uint bufferKB;
        [FieldOffset(52)] public uint min;
        [FieldOffset(56)] public uint max;
        [FieldOffset(64)] public uint mode;
        [FieldOffset(68)] public uint flush;
        [FieldOffset(88)] public uint eventsLost;
        [FieldOffset(100)] public uint realTimeBuffersLost;
        [FieldOffset(116)] public uint nameOffset;
    }
    [StructLayout(LayoutKind.Explicit,Size=448)]
    struct Logfile {
        [FieldOffset(8)] public IntPtr name;
        [FieldOffset(28)] public uint mode;
        [FieldOffset(424)] public IntPtr handler;
    }
    [StructLayout(LayoutKind.Explicit,Size=112)]
    struct Record {
        [FieldOffset(4)] public ushort flags;
        [FieldOffset(8)] public uint tid;
        [FieldOffset(12)] public int pid;
        [FieldOffset(16)] public long time;
        [FieldOffset(24)] public Guid provider;
        [FieldOffset(40)] public ushort id;
        [FieldOffset(86)] public ushort length;
        [FieldOffset(96)] public IntPtr data;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Filter {public ulong address;public uint length,type;}
    [StructLayout(LayoutKind.Sequential)]
    struct Params {public uint version,property,control;public Guid source;public IntPtr filters;public uint count;}
    [UnmanagedFunctionPointer(CallingConvention.Winapi)] delegate void Observe(ref Record r);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode)] static extern uint StartTraceW(out ulong session,string name,IntPtr properties);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode)] static extern uint ControlTraceW(ulong session,string name,IntPtr properties,uint code);
    [DllImport("advapi32.dll")] static extern uint EnableTraceEx2(ulong session,ref Guid g,uint command,byte level,ulong any,ulong all,uint timeout,ref Params options);
    [DllImport("advapi32.dll",CharSet=CharSet.Unicode,SetLastError=true)] static extern ulong OpenTraceW(ref Logfile file);
    [DllImport("advapi32.dll")] static extern uint ProcessTrace([In] ulong[] consumer,uint count,IntPtr start,IntPtr stop);
    [DllImport("advapi32.dll")] static extern uint CloseTrace(ulong consumer);

    // Generation-owned unmanaged buffers: freed only after ProcessTrace actually exits (no Join(800) UAF).
    sealed class TraceGeneration
    {
        public readonly object Gate = new object();
        public IntPtr Props, Logger;
        public ulong Session, Reader = Invalid;
        public Thread Thread;
        public Observe Callback;
        public bool Running, Orphaned, Freed;

        public void FreeBuffersIfSafe()
        {
            IntPtr p, l;
            lock (Gate)
            {
                if (Freed || Running) return;
                Freed = true;
                p = Props; Props = IntPtr.Zero;
                l = Logger; Logger = IntPtr.Zero;
            }
            if (l != IntPtr.Zero) Marshal.FreeHGlobal(l);
            if (p != IntPtr.Zero) Marshal.FreeHGlobal(p);
            GC.KeepAlive(Callback);
        }
    }

    readonly object lifecycle=new object();
    readonly object dataLock=new object();
    readonly object blockLock=new object();
    readonly Observe callback;
    readonly string sessionName;
    readonly int ownSession;
    IntPtr props=IntPtr.Zero,logger=IntPtr.Zero;
    IntPtr queryProps=IntPtr.Zero;
    ulong session,reader=Invalid;
    TraceGeneration activeGen;
    Thread thread;
    int pid,desktopPid;
    internal int DesktopOwner=>Volatile.Read(ref desktopPid);
    internal volatile uint DesktopResult=uint.MaxValue;
    internal long DesktopRetired,DesktopIds,DesktopRejected;
    internal uint EventsLost=>Volatile.Read(ref lastEventsLost);
    internal uint BuffersLost=>Volatile.Read(ref lastBuffersLost);
    long lastCompositionId=long.MinValue;
    volatile bool disposed,running;
    long retry;
    int failures;
    readonly AutoResetEvent controlWake=new(false);
    readonly Thread controller;
    internal volatile string State="等待前台程序";
    // The sampler publishes a complete value under dataLock. Revisions, not new
    // object allocations, drive debounced provider changes on the control thread.
    readonly record struct Selection(int Owner,long Birth,int[] Extra,int[] Media,long[] ExtraBirth,long[] MediaBirth)
    {
        public bool Front(int value)=>value>0&&(value==Owner||Array.IndexOf(Extra,value)>=0);
        public bool Background(int value)=>value>0&&Array.IndexOf(Media,value)>=0;
    }
    Selection requested=new(0,0,[],[],[],[]);
    long revision;
    int[] family=[],secondary=[];
    long[] familyBirths=[],secondaryBirths=[];
    readonly Dictionary<int,long> frontJoined=new(8),videoJoined=new(8);
    long videoSince;
    long familyBirth;
    int familyRoot;
    long lossUntil;
    ulong nextChain;
    readonly Dictionary<(int pid,ulong pointer),ulong> chainIds=new(32);
    readonly Dictionary<ulong,int> chainOwners=new(32);
    readonly Dictionary<(int pid,ulong pointer),ulong> videoIds=new(8);
    readonly Dictionary<ulong,int> videoOwners=new(8);
    readonly Dictionary<ulong,Queue<long>> videoHistory=new(8);
    readonly long[] videoScratch=new long[MaxQueue];
    long nextDesktopCheck,lastDesktopEvent;
    long lastArrivalQpc,lastPresentQpc,lastTruncatedQpc,lastLossCheckQpc;
    uint lastEventsLost,lastBuffersLost;

    long loadingSinceQpc;
    bool hadSustainedStream;
    readonly Dictionary<ulong,Queue<long>> DesktopFrames=new Dictionary<ulong,Queue<long>>();
    readonly Dictionary<ulong,long> LastId=new Dictionary<ulong,long>();
    readonly Queue<long> DesktopPresents=new Queue<long>();
    long since;

    struct Item {internal ulong chain;internal long time;internal int owner;internal ushort stop;}
    readonly Dictionary<uint,Item> pending=new Dictionary<uint,Item>();
    readonly Dictionary<ulong,Queue<long>> history=new Dictionary<ulong,Queue<long>>();

    // Preallocated zero-allocation working buffers (accessed by single caller outside dataLock).
    readonly long[] scratch=new long[MaxQueue];
    readonly long[] desktopScratch=new long[MaxQueue];
    readonly double[] intervals=new double[MaxQueue];
    readonly int[] binsScratch=new int[7];

    // Non-overlapping 1.0s FrameBlock accumulator state.
    long blockStartQpc,blockLastTs,blockWatermarkQpc,blockId;
    int blockPid;
    long blockBirth;
    ulong blockFgEpoch,blockLeaseEpoch,blockChain;
    int blockIntervalCount;
    readonly double[] blockIntervals=new double[MaxQueue];
    bool blockTruncated,blockEventLoss,blockSuspectedLoading,blockDeliveryDelayed;
    readonly PresentBlock[] blockRing=new PresentBlock[BlockRingSize];
    int blockHead,blockCount;

    [DllImport("kernel32.dll")] static extern bool ProcessIdToSessionId(int processId,out int sessionId);
    static int CurrentSession(){
        // Keep the owner and the DWM filter in the same login session. Looking
        // up Process.SessionId via Process can collect the entire process list.
        if(ProcessIdToSessionId(Environment.ProcessId,out int id))return id;
        using var process=Process.GetCurrentProcess();
        return process.SessionId;
    }
    internal PresentListener(){
        callback=OnEvent;
        ownSession=CurrentSession();
        sessionName="Pulse4.Present."+ownSession+App.Channel;
        controller=new Thread(ControlLoop){IsBackground=true,Name="Pulse · ETW control",Priority=ThreadPriority.BelowNormal};
        controller.Start();
    }
    static IntPtr Zero(int n){var a=Marshal.AllocHGlobal(n);Marshal.Copy(new byte[n],0,a,n);return a;}
    void Start(){

        if(IntPtr.Size!=8){State="仅支持 x64";return;}
        int bytes=120+2048;
        var gen=new TraceGeneration{Callback=callback,Props=Zero(bytes)};
        props=gen.Props;
        // Only short, PID/event-filtered Present, composition and audio notices.
        // A full 32 KiB block can take nearly a second at video rates. Keep
        // enough small blocks for bursts without flushing from the sampler.
        var options=new Properties{bytes=(uint)bytes,clock=1,flags=FlagGuid,bufferKB=4,min=12,max=96,mode=ModeRealtime|ModeSmall,flush=1,nameOffset=120};
        Marshal.StructureToPtr(options,props,false);
        ulong owner;
        uint result=StartTraceW(out owner,sessionName,props);
        if(result==183 && App.OwnSession){ // Only while holding our per-session mutex, after unclean exit.
            ControlTraceW(0,sessionName,props,1);
            Marshal.StructureToPtr(options,props,false);
            result=StartTraceW(out owner,sessionName,props);
        }
        if(result!=0){
            State="ETW 受限 ("+result+")";
            gen.FreeBuffersIfSafe();
            props=IntPtr.Zero;
            return;
        }
        session=gen.Session=owner;
        gen.Logger=logger=Marshal.StringToHGlobalUni(sessionName);
        var logfile=new Logfile{name=logger,mode=RawRecords,handler=Marshal.GetFunctionPointerForDelegate(callback)};
        reader=gen.Reader=OpenTraceW(ref logfile);
        if(reader==Invalid){
            State="无法订阅 ("+Marshal.GetLastWin32Error()+")";
            activeGen=gen;
            Stop();
            return;
        }
        var captured=reader;
        lock(gen.Gate)gen.Running=true;
        thread=gen.Thread=new Thread(new ThreadStart(delegate{
            try{ProcessTrace(new ulong[]{captured},1,IntPtr.Zero,IntPtr.Zero);}catch{}
            finally{
                lock(dataLock){
                    if(ReferenceEquals(activeGen,gen))running=false;
                }
                bool orphaned;
                lock(gen.Gate){gen.Running=false;orphaned=gen.Orphaned;}
                if(orphaned)gen.FreeBuffersIfSafe();
            }
        })){IsBackground=true,Name="Foreground Present events",Priority=ThreadPriority.BelowNormal};
        activeGen=gen;
        FeedbackBoundary();
        lock(dataLock)running=true;
        AppDomain.CurrentDomain.ProcessExit+=Cleanup;
        thread.Start();
    }
    void Cleanup(object sender,EventArgs e){Dispose();}
    unsafe uint Select(Guid id,int target,ushort start,ushort end,int[] extra=null,int[] media=null)
    {
        var f=new Params{version=2};
        if(target<=0)return EnableTraceEx2(session,ref id,0,0,0,0,150,ref f);
        // The Windows PID filter accepts at most eight process IDs per provider.
        int* ids=stackalloc int[8];
        ids[0]=target;
        int count=1;
        if(extra!=null)foreach(int item in extra)
        {
            if(count==8)break;
            if(item>0&&!new ReadOnlySpan<int>(ids,count).Contains(item))ids[count++]=item;
        }
        if(media!=null)foreach(int item in media)
        {
            if(count==8)break;
            if(item>0&&!new ReadOnlySpan<int>(ids,count).Contains(item))ids[count++]=item;
        }
        // EVENT_FILTER_EVENT_ID starts with FilterIn + reserved + Count.
        // Include the paired DXGI multi-plane variant, not just regular Present.
        ushort* events=stackalloc ushort[]{1,(ushort)(id==dxgi?4:2),start,end,55,56};
        Filter* filters=stackalloc Filter[2];
        filters[0]=new(){address=(ulong)ids,length=(uint)(4*count),type=PidFilter};
        filters[1]=new(){address=(ulong)events,length=id==dxgi?12u:8u,type=IdFilter};
        f.filters=(nint)filters;f.count=2;
        return EnableTraceEx2(session,ref id,1,5,id==dwm?0x88UL:2UL,0,150,ref f);
    }
    // The Audio GlitchDetection channel need not be enabled in Event Viewer.
    // Only subscribe to the five engine/endpoint failure records. No audio is captured.
    unsafe bool EnableAudioNotices()
    {
        ushort* events=stackalloc ushort[]{1,5,33,37,41,44,48};
        Filter filter=new(){address=(ulong)events,length=14,type=IdFilter};
        var f=new Params{version=2,filters=(nint)(&filter),count=1};
        Guid provider=audio;
        return EnableTraceEx2(session,ref provider,1,5,0x0400000000000000UL,0,150,ref f)==0;
    }
    bool Push(Queue<long> q,long t,bool trackTruncation){
        bool truncated=false;
        long cutoff=Stopwatch.Frequency*3;
        while(q.Count>0 && (q.Count>=MaxQueue || t-q.Peek()>cutoff)){
            long evicted=q.Dequeue();
            if(trackTruncation && t-evicted<=cutoff)truncated=true;
        }
        q.Enqueue(t);
        return truncated;
    }
    void UpdateDesktop(){
        long tick=Stopwatch.GetTimestamp();
        if(tick<nextDesktopCheck)return;
        nextDesktopCheck=tick+Stopwatch.Frequency*30;
        if(desktopPid>0&&tick-Volatile.Read(ref lastDesktopEvent)<Stopwatch.Frequency*4)return;
        int target=0;
        foreach(var p in Process.GetProcessesByName("dwm"))using(p){
            try{if(p.SessionId==ownSession)target=p.Id;}catch{}
        }
        if(target==desktopPid)return;
        lock(dataLock){desktopPid=target;DesktopFrames.Clear();LastId.Clear();DesktopPresents.Clear();lastCompositionId=long.MinValue;}
        // Dwm-Core Scheduling/RetireFrame and DwmFrameRate/CurrentFrameId.
        // Some modern compositors only emit the latter. Never sum display rates.
        DesktopResult=Select(dwm,target,451,202);
        if(DesktopResult!=0)Volatile.Write(ref desktopPid,0);
    }
    void OnEvent(ref Record r){
        try{
            if(r.provider==audio)
            {
                if(r.id is 33 or 37 or 41 or 44 or 48)Interlocked.Increment(ref Glitches);
                return;
            }
            long arrival=Stopwatch.GetTimestamp();
            if(r.provider==dwm){
                lock(dataLock){
                    if(r.pid!=desktopPid||desktopPid==0)return;
                    Volatile.Write(ref lastDesktopEvent,r.time);
                    if(r.id==202 && r.data!=IntPtr.Zero && r.length>=36 && Marshal.ReadInt32(r.data,28)==0){
                        ulong output=(uint)Marshal.ReadInt32(r.data,8);
                        long number=Marshal.ReadInt64(r.data),prior;
                        if((!LastId.ContainsKey(output)&&LastId.Count>=32)||(LastId.TryGetValue(output,out prior)&&prior==number))return;
                        DesktopRetired++;
                        LastId[output]=number;
                        Queue<long> q;
                        if(!DesktopFrames.TryGetValue(output,out q))DesktopFrames[output]=q=new Queue<long>(128);
                        Push(q,r.time,false);
                    }else if(r.id==451 && r.data!=IntPtr.Zero && r.length>=8){
                        long number=Marshal.ReadInt64(r.data);
                        if(number==lastCompositionId)return;
                        lastCompositionId=number;DesktopIds++;
                        Push(DesktopPresents,r.time,false);
                    }else DesktopRejected++;
                }
                return;
            }
            if(r.data==IntPtr.Zero)return;
            bool dx=r.provider==dxgi;
            if(!dx&&r.provider!=d3d9)return;
            lock(dataLock){
                if(pid<=0)return;
                bool front=requested.Front(r.pid);
                bool video=requested.Background(r.pid);
                if(!front&&!video)return;
                long mainSince=Math.Max(since,frontJoined.GetValueOrDefault(r.pid));
                long mediaSince=Math.Max(videoSince,videoJoined.GetValueOrDefault(r.pid));
                front&=r.time>=mainSince;
                video&=r.time>=mediaSince;
                if(!front&&!video)return;
                if(front)Volatile.Write(ref lastArrivalQpc,arrival);
                if(dx?r.id is 42 or 55:r.id==1){
                    pending.Remove(r.tid);
                    int width=(r.flags&0x20)!=0?4:8;
                    if(r.length<width+4 || (dx&&(Marshal.ReadInt32(r.data,width)&1)!=0))return; // DXGI_PRESENT_TEST
                    ulong pointer=width==4?(uint)Marshal.ReadInt32(r.data):(ulong)Marshal.ReadInt64(r.data);
                    if(pointer==0)return;
                    if(pending.Count>=128)pending.Clear();
                    pending[r.tid]=new Item{time=r.time,chain=pointer,owner=r.pid,stop=(ushort)(r.id+1)};
                }else if(dx?r.id is 43 or 56:r.id==2){
                    Item item;if(!pending.TryGetValue(r.tid,out item))return;
                    pending.Remove(r.tid);
                    if(item.owner!=r.pid||item.stop!=r.id||r.length<4||Marshal.ReadInt32(r.data)!=0||r.time<item.time||r.time-item.time>Stopwatch.Frequency*2)return;
                    // The same presenter can be both in focus and playing.
                    // Keep the observational video stream independent of switches,
                    // never admitting its past frames to a new foreground epoch.
                    if(front&&item.time>=mainSince)RecordPresent(false,r.pid,item.chain,r.time);
                    if(video&&item.time>=mediaSince)RecordPresent(true,r.pid,item.chain,r.time);
                }
            }
        }catch{} // Never propagate a managed error through ETW.
    }
    // Only the full desktop app consumes these samples. Lightweight statistics
    // probes omit the partial implementation and incur no diagnostic work.
    partial void FeedbackPresent(ulong id,long qpc);
    partial void FeedbackBoundary();
    partial void FeedbackLoss(long qpc);
    void RecordPresent(bool video,int owner,ulong pointer,long time)
    {
        var ids=video?videoIds:chainIds;
        var owners=video?videoOwners:chainOwners;
        var timeline=video?videoHistory:history;
        var key=(owner,pointer);
        if(!ids.TryGetValue(key,out ulong id))
        {
            if(ids.Count>=64){timeline.Clear();owners.Clear();ids.Clear();}
            id=++nextChain;
            ids[key]=id;owners[id]=owner;
        }
        if(!timeline.TryGetValue(id,out var frames))timeline[id]=frames=new Queue<long>(256);
        bool truncated=Push(frames,time,!video);
        FeedbackPresent(id,time);
        if(!video)
        {
            if(truncated)Volatile.Write(ref lastTruncatedQpc,time);
            Volatile.Write(ref lastPresentQpc,time);
        }
    }
    void ResetForegroundHistory(long stamp)
    {
        foreach(var item in pending)
            if(!requested.Background(item.Value.owner))pending.Remove(item.Key);
        since=stamp;history.Clear();chainIds.Clear();chainOwners.Clear();
        lastPresentQpc=lastTruncatedQpc=lastArrivalQpc=loadingSinceQpc=0;
        hadSustainedStream=false;
    }
    // Only the single sampler writes the requested selection. Never call an ETW
    // control API, wait for an RPC, or delete native buffers on the sampling thread.
    internal void SetPresenters(int root,long birth,int[] additional,int[] background=null,long[] births=null,long[] mediaBirths=null)
    {
        familyRoot=root;familyBirth=birth;family=additional??[];secondary=background??[];
        familyBirths=births??[];secondaryBirths=mediaBirths??[];
    }
    internal void Suspend()
    {
        lock(lifecycle)if(!disposed){family=[];secondary=[];familyRoot=0;Request(0,0);}
    }
    // An unrelated helper can begin or stop rendering while the same swap chain
    // remains active. Retire only the departed identities. Never merge a recycled
    // PID or a delayed event from before a presenter joined this selection.
    static long BirthAt(long[] values,int i)=>i>=0&&i<values.Length?values[i]:0;
    void Adjust(int[] before,long[] oldBirth,int[] after,long[] newBirth,bool video,long stamp)
    {
        var ids=video?videoIds:chainIds;
        var owners=video?videoOwners:chainOwners;
        var timeline=video?videoHistory:history;
        var joined=video?videoJoined:frontJoined;
        for(int i=0;i<before.Length;i++)
        {
            int id=before[i],j=Array.IndexOf(after,id);
            if(j>=0&&BirthAt(oldBirth,i)==BirthAt(newBirth,j))continue;
            joined.Remove(id);
            foreach(var entry in pending)if(entry.Value.owner==id)pending.Remove(entry.Key);
            foreach(var entry in ids)
            {
                if(entry.Key.pid!=id)continue;
                timeline.Remove(entry.Value);owners.Remove(entry.Value);ids.Remove(entry.Key);
            }
        }
        for(int i=0;i<after.Length;i++)
        {
            int id=after[i],j=Array.IndexOf(before,id);
            if(j<0||BirthAt(oldBirth,j)!=BirthAt(newBirth,i))joined[id]=stamp;
        }
    }
    bool Request(int target,long birth)
    {
        bool matches=target>0&&target==familyRoot&&(familyBirth<=0||birth>0&&familyBirth==birth);
        int[] extra=matches?family:[],media=matches?secondary:[];
        long[] extraBirth=matches?familyBirths:[],mediaBirth=matches?secondaryBirths:[];
        bool foreground;
        long stamp=Stopwatch.GetTimestamp();
        lock(dataLock)
        {
            var current=requested;
            foreground=current.Owner!=target||current.Birth!=birth&&birth!=0;
            bool helpers=!current.Extra.AsSpan().SequenceEqual(extra)||!current.ExtraBirth.AsSpan().SequenceEqual(extraBirth);
            bool background=!current.Media.AsSpan().SequenceEqual(media)||!current.MediaBirth.AsSpan().SequenceEqual(mediaBirth);
            if(!foreground&&!background&&!helpers)return false;
            if(foreground)
            {
                pid=target;ResetForegroundHistory(stamp);frontJoined.Clear();
            }
            else if(helpers)Adjust(current.Extra,current.ExtraBirth,extra,extraBirth,false,stamp);
            if(background)
            {
                if(current.Media.Length==0||media.Length==0)
                {
                    videoSince=stamp;videoHistory.Clear();videoOwners.Clear();videoIds.Clear();videoJoined.Clear();
                    foreach(var item in pending)if(current.Background(item.Value.owner))pending.Remove(item.Key);
                }
                else Adjust(current.Media,current.MediaBirth,media,mediaBirth,true,stamp);
            }
            requested=new(target,birth,extra,media,extraBirth,mediaBirth);
            Interlocked.Increment(ref revision);
        }
        if(foreground)ResetBlock(target,birth,0,0,0,stamp);
        controlWake.Set();
        return foreground;
    }

    void ControlLoop()
    {
        long applied=-1;
        int timeout=Timeout.Infinite;
        try
        {
            while(!disposed)
            {
                bool changed=controlWake.WaitOne(timeout);
                if(disposed)break;
                if(changed)while(!disposed&&controlWake.WaitOne(75)){}
                if(disposed)break;
                Selection cur;long current;
                lock(dataLock){cur=requested;current=revision;}
                timeout=1000;
                if(cur.Owner<=0)
                {
                    if(session!=0)Stop();
                    applied=-1;timeout=Timeout.Infinite;State="等待前台程序";continue;
                }
                if(session==0||!running)
                {
                    if(Environment.TickCount64<retry)continue;
                    Stop();
                    applied=-1;desktopPid=0;nextDesktopCheck=0;lastDesktopEvent=0;DesktopResult=uint.MaxValue;
                    lastEventsLost=lastBuffersLost=0;
                    Volatile.Write(ref lossUntil,0);
                    lock(dataLock){DesktopFrames.Clear();DesktopPresents.Clear();LastId.Clear();}
                    Start();
                    if(session==0)
                    {
                        retry=Environment.TickCount64+(failures++ switch{0=>5000,1=>15000,_=>120000});
                        continue;
                    }
                    failures=0;retry=0;AudioAvailable=EnableAudioNotices();
                }
                if(applied!=current)
                {
                    uint a=Select(dxgi,cur.Owner,42,43,cur.Extra,cur.Media);
                    if(disposed||current!=Volatile.Read(ref revision))continue;
                    uint b=Select(d3d9,cur.Owner,1,2,cur.Extra,cur.Media);
                    if(disposed||current!=Volatile.Read(ref revision))continue;
                    State=a==0&&b==0?"DXGI / D3D9":a==0?"DXGI":b==0?"D3D9":"订阅受限 ("+a+"/"+b+")";
                    if(a==0||b==0)applied=current;
                    else timeout=5000;
                }
                // DWM events are independent and never enter app metrics.
                UpdateDesktop();
                PollEventLoss(Stopwatch.GetTimestamp());
            }
        }
        catch(Exception ex){State="ETW 停止 · "+ex.GetType().Name;}
        finally
        {
            Stop();
            if(queryProps!=IntPtr.Zero){Marshal.FreeHGlobal(queryProps);queryProps=IntPtr.Zero;}
        }
    }
    void PollEventLoss(long nowQpc){
        if(session==0 || nowQpc-lastLossCheckQpc<Stopwatch.Frequency)return;
        lastLossCheckQpc=nowQpc;
        if(queryProps==IntPtr.Zero)queryProps=Zero(4224);
        var q=new Properties{bytes=4224,nameOffset=120};
        Marshal.StructureToPtr(q,queryProps,false);
        if(ControlTraceW(session,null,queryProps,0)!=0)return;
        uint evLost=(uint)Marshal.ReadInt32(queryProps,88);
        uint bufLost=(uint)Marshal.ReadInt32(queryProps,100);
        if(evLost>lastEventsLost || bufLost>lastBuffersLost){
            FeedbackLoss(nowQpc);
            Volatile.Write(ref lossUntil,nowQpc+3*Stopwatch.Frequency);
        }
        lastEventsLost=evLost;
        lastBuffersLost=bufLost;
    }
    int CopyDominant(Dictionary<ulong,Queue<long>> chains,long[] dst,out ulong winnerChain,out double bestRate,out long latestEnd){
        winnerChain=0;bestRate=double.NaN;latestEnd=0;
        long now=Stopwatch.GetTimestamp(),freq=Stopwatch.Frequency;
        Queue<long> winner=null;
        int most=0;
        foreach(var kv in chains){
            var frames=kv.Value;
            if(frames.Count<2)continue;
            long end=0;
            foreach(long t in frames)end=t;
            if(now-end>freq*1.65 || end>now)continue;
            int n=0;long first=0;
            foreach(long t in frames){if(end-t>freq*1.15)continue;if(n==0)first=t;n++;}
            if(n<=most||n<2||end-first<freq*0.22)continue;
            double rate=(n-1.0)*freq/(end-first);
            if(rate>0&&rate<4000){bestRate=rate;most=n;winner=frames;winnerChain=kv.Key;latestEnd=end;}
        }
        if(winner==null)return 0;
        int count=0;
        foreach(long t in winner){
            if(count>=dst.Length)break;
            dst[count++]=t;
        }
        return count;
    }
    // NativeAOT's default generic Array.Sort allocates a comparer delegate per sort.
    static readonly Comparison<double> CompareInterval=static (x,y)=>x.CompareTo(y);
    // Nearest-rank P50/P95/P99. 1% low = 1000 / mean of slowest ceil(N/100) frame times (valid for N>=100).
    internal static void PacingFromIntervals(double[] buf,int n,out int spikes,out double p50,out double p95,out double p99,out double low,out double phi,Span<int> bins){
        spikes=0;p50=double.NaN;p95=double.NaN;p99=double.NaN;low=double.NaN;phi=0;
        bins.Clear();
        if(n<10)return;
        buf.AsSpan(0,n).Sort(CompareInterval);
        p50=buf[(n-1)/2];
        p95=buf[Math.Clamp((int)Math.Ceiling(n*.95)-1,0,n-1)];
        p99=buf[Math.Clamp((int)Math.Ceiling(n*.99)-1,0,n-1)];
        double cutoff=Math.Max(16.67,p50*2.5);
        int k=(n+99)/100;double slow=0,phiNum=0,phiDen=0;
        for(int i=0;i<n;i++){
            double t=buf[i];
            if(i>=n-k)slow+=t;
            if(t>cutoff){
                spikes++;
                double ex=t-cutoff;
                phiNum+=ex*ex;
            }
            phiDen+=t*t;
            bins[t<=4.2?0:t<=6.95?1:t<=8.34?2:t<=12?3:t<=16.67?4:t<=33.34?5:6]++;
        }
        if(n>=100 && slow>0)low=1000*k/slow;
        if(phiDen>0)phi=Math.Clamp(phiNum/phiDen,0,1);
    }
    // Preserved verbatim for Checks.cs and etw\Probe.cs (Probe's Sample stub lacks P50/P95/PhiStutter).
    internal static void Pacing(Queue<long> q,double[] buf,Sample s){
        int n=0;long last=0;
        foreach(long time in q){
            if(last!=0 && time>last && n<buf.Length)buf[n++]=(time-last)*1000d/Stopwatch.Frequency;
            last=time;
        }
        s.FrameCount=n;
        if(n<10)return;
        Span<int> bins=stackalloc int[7];
        PacingFromIntervals(buf,n,out int spikes,out _,out _,out double p99,out double low,out _,bins);
        s.P99=p99;
        s.Low=low;
        s.Spikes=spikes;
        for(int i=0;i<7;i++)s.Bins[i]+=bins[i];
    }
    internal double RateFor(int target,Sample s){
        lock(lifecycle){
            if(disposed)return double.NaN;
            int prior=pid;
            Request(target,0);
            if(session==0 || prior!=target)return double.NaN;
            int copied;double rate;ulong chain;long end;
            lock(dataLock){
                if(!running||pid<=0)return double.NaN;
                copied=CopyDominant(history,scratch,out chain,out rate,out end);
            }
            if(copied>0 && s!=null){
                int n=0;long last=0;
                for(int i=0;i<copied;i++){
                    long t=scratch[i];
                    if(last!=0 && t>last && n<intervals.Length)intervals[n++]=(t-last)*1000d/Stopwatch.Frequency;
                    last=t;
                }
                s.FrameCount=n;
                if(n>=10){
                    Span<int> bins=stackalloc int[7];
                    PacingFromIntervals(intervals,n,out int spikes,out _,out _,out double p99,out double low,out _,bins);
                    s.P99=p99;s.Low=low;s.Spikes=spikes;
                    for(int i=0;i<7;i++)s.Bins[i]+=bins[i];
                }
            }
            return rate;
        }
    }
    void ResetBlock(int p,long birth,ulong fgEpoch,ulong leaseEpoch,ulong chain,long watermarkQpc){
        blockStartQpc=0;blockLastTs=0;blockWatermarkQpc=watermarkQpc;blockIntervalCount=0;
        blockPid=p;blockBirth=birth;blockFgEpoch=fgEpoch;blockLeaseEpoch=leaseEpoch;blockChain=chain;
        blockTruncated=false;blockEventLoss=false;blockSuspectedLoading=false;blockDeliveryDelayed=false;
    }
    void EnqueueBlock(in PresentBlock block){
        lock(blockLock){
            if(blockCount>=BlockRingSize){
                blockRing[blockHead]=block;
                blockHead=(blockHead+1)%BlockRingSize;
            }else{
                blockRing[(blockHead+blockCount)%BlockRingSize]=block;
                blockCount++;
            }
        }
    }
    internal bool TryDequeueBlock(out PresentBlock block){
        lock(blockLock){
            if(blockCount<=0){block=default;return false;}
            block=blockRing[blockHead];
            blockHead=(blockHead+1)%BlockRingSize;
            blockCount--;
            return true;
        }
    }
    void FeedBlocks(long[] stamps,int count,long nowQpc,int target,long birth,ulong fgEpoch,ulong leaseEpoch,ulong chain,bool truncated,bool evLoss,byte snapEvidence,byte isLoading){
        long freq=Stopwatch.Frequency;
        if(target!=blockPid || birth!=blockBirth || fgEpoch!=blockFgEpoch || leaseEpoch!=blockLeaseEpoch || (chain!=0 && blockChain!=0 && chain!=blockChain)){
            long wm=count>0?Math.Max(nowQpc,stamps[count-1]):nowQpc;
            ResetBlock(target,birth,fgEpoch,leaseEpoch,chain,wm);
            return; // Never replay pre-transition 3s history frames into the new epoch/lease.
        }
        if(blockChain==0 && chain!=0)blockChain=chain;
        void MarkBatch(){
            if(truncated)blockTruncated=true;
            if(evLoss)blockEventLoss=true;
            if(snapEvidence==EvDeliveryDelayed)blockDeliveryDelayed=true;
            if(isLoading!=0 || snapEvidence==EvSuspectedLoading)blockSuspectedLoading=true;
        }
        MarkBatch();
        for(int i=0;i<count;i++){
            long t=stamps[i];
            if(t<=blockWatermarkQpc)continue;
            if(blockLastTs==0){blockLastTs=t;blockStartQpc=t;continue;}
            if(t<=blockLastTs)continue;
            // A late snapshot can supply several blocks. FinalizeBlock clears
            // the flags, so mark each new block only when its first interval
            // arrives. A batch ending on a boundary leaves the next block clean.
            if(blockIntervalCount==0)MarkBatch();
            double dtMs=(t-blockLastTs)*1000d/freq;
            if(dtMs>250.0)blockSuspectedLoading=true;
            blockLastTs=t;
            if(blockIntervalCount<blockIntervals.Length)blockIntervals[blockIntervalCount++]=dtMs;
            if(t-blockStartQpc>=freq){
                FinalizeBlock(t,EvValid);
            }
        }
        if(blockStartQpc!=0 && nowQpc-blockStartQpc>=freq*1.5 && blockIntervalCount>0){
            FinalizeBlock(nowQpc,EvValid);
        }
    }
    void FinalizeBlock(long endQpc,byte baseEvidence){
        int n=blockIntervalCount;
        byte ev=blockEventLoss?EvEventLoss:blockTruncated?EvWindowTruncated:blockDeliveryDelayed?EvDeliveryDelayed:blockSuspectedLoading?EvSuspectedLoading:n<10?EvInsufficient:baseEvidence;
        double slowMean=double.NaN,phi=0;int exceed=0;
        if(n>=10){
            Span<int> bins=stackalloc int[7];
            PacingFromIntervals(blockIntervals,n,out exceed,out _,out _,out _,out double low,out phi,bins);
            if(double.IsFinite(low) && low>0)slowMean=1000d/low;
            else{
                int k=(n+99)/100;double sum=0;
                for(int i=n-k;i<n;i++)sum+=blockIntervals[i];
                slowMean=sum/k;
            }
        }
        var b=new PresentBlock{
            BlockId=Interlocked.Increment(ref blockId),
            StartQpc=blockStartQpc,
            EndQpc=endQpc,
            ForegroundEpoch=blockFgEpoch,
            LeaseEpoch=blockLeaseEpoch,
            SwapChain=blockChain,
            Birth=blockBirth,
            Pid=blockPid,
            FrameCount=n,
            Exceedances=exceed,
            Slowest1PctMeanMs=slowMean,
            PhiBlock=phi,
            Evidence=ev
        };
        if(b.Pid>0 && b.FrameCount>0)EnqueueBlock(in b);
        blockStartQpc=endQpc;
        blockIntervalCount=0;
        blockTruncated=false;
        blockEventLoss=false;
        blockSuspectedLoading=false;
        blockDeliveryDelayed=false;
    }
    // Zero-alloc 100 ms fast-path sampler: copies timestamps under dataLock, computes everything outside.
    ulong sampleEpoch;
    long sampleBirth;
    internal static bool ResetWindow(ulong previousEpoch, ulong nextEpoch, long previousBirth, long nextBirth) =>
        previousEpoch!=nextEpoch || (previousBirth>0 && nextBirth>0 && previousBirth!=nextBirth);

    internal void SampleFast(int target,long targetBirth,ulong fgEpoch,ulong leaseEpoch,out PresentSnapshot snap){
        snap=new PresentSnapshot{Fps=double.NaN,DesktopFps=double.NaN,MediaFps=double.NaN,MediaP99=double.NaN,Low=double.NaN,P50=double.NaN,P95=double.NaN,P99=double.NaN,Evidence=EvInsufficient};
        lock(lifecycle){
            if(disposed)return;
            int prior=pid;
            bool selectionChanged=Request(target,targetBirth);
            long nowQpc=Stopwatch.GetTimestamp(),freq=Stopwatch.Frequency;
            bool changed=ResetWindow(sampleEpoch,fgEpoch,sampleBirth,targetBirth)||selectionChanged;
            if(changed || prior!=target || targetBirth>0)sampleBirth=targetBirth;
            sampleEpoch=fgEpoch;
            if(prior==target && changed&&!selectionChanged){
                lock(dataLock){
                    ResetForegroundHistory(nowQpc);
                }
                ResetBlock(target,targetBirth,fgEpoch,leaseEpoch,0,nowQpc);
            }
            if(prior!=target || changed)snap.Evidence=EvForegroundChanged;
            int copied=0,videoCount=0;ulong chain=0;double rate=double.NaN,desktop=double.NaN;long latestEnd=0;
            long arrivalQpc,presentQpc,truncQpc;
            lock(dataLock){
                if(!running)return;
                arrivalQpc=Volatile.Read(ref lastArrivalQpc);
                presentQpc=Volatile.Read(ref lastPresentQpc);
                truncQpc=Volatile.Read(ref lastTruncatedQpc);
                if(pid>0&&prior==target&&!changed)copied=CopyDominant(history,scratch,out chain,out rate,out latestEnd);
                snap.PresenterPid=chainOwners.GetValueOrDefault(chain);
                desktop=DesktopRateLocked();
                if(videoHistory.Count!=0)
                {
                    videoCount=CopyDominant(videoHistory,videoScratch,out var vChain,out double vRate,out long vEnd);
                    if(videoCount>0&&nowQpc-vEnd<=freq&&nowQpc>=Volatile.Read(ref lossUntil))
                    {
                        snap.MediaFps=vRate;snap.MediaChain=vChain;snap.MediaPresenterPid=videoOwners.GetValueOrDefault(vChain);
                    }
                }
            }
            if(snap.MediaPresenterPid>0&&videoCount>10)
            {
                int valid=0;
                for(int k=1;k<videoCount;k++)
                    if(videoScratch[k]>videoScratch[k-1]&&videoScratch[k-1]>=nowQpc-freq*3)
                        intervals[valid++]=(videoScratch[k]-videoScratch[k-1])*1000d/freq;
                if(valid>=10)
                {
                    intervals.AsSpan(0,valid).Sort(CompareInterval);
                    snap.MediaP99=intervals[(int)Math.Ceiling(.99*valid)-1];
                }
            }
            if(prior!=target||changed)return;
            snap.LastArrivalQpc=arrivalQpc;
            snap.LastPresentQpc=presentQpc;
            snap.DominantSwapChain=chain;
            snap.DesktopFps=desktop;
            bool truncated=truncQpc>0 && nowQpc-truncQpc<=freq*3;
            bool evLoss=nowQpc<Volatile.Read(ref lossUntil);
            long expiry=nowQpc-freq*3;
            int n=0;long last=0;
            for(int i=0;i<copied;i++){
                long t=scratch[i];
                if(t<expiry)continue;
                if(last!=0 && t>last && n<intervals.Length)intervals[n++]=(t-last)*1000d/freq;
                last=t;
            }
            snap.FrameCount=n;
            if(double.IsFinite(rate) && n>=1){
                snap.Fps=rate;
                snap.ForegroundFrames=1;
                if(n>=10){
                    Span<int> bins=binsScratch;
                    PacingFromIntervals(intervals,n,out int spikes,out double p50,out double p95,out double p99,out double low,out double phi,bins);
                    snap.Spikes=spikes;snap.P50=p50;snap.P95=p95;snap.P99=p99;snap.Low=low;snap.PhiStutter=phi;
                    snap.Bin0=bins[0];snap.Bin1=bins[1];snap.Bin2=bins[2];snap.Bin3=bins[3];snap.Bin4=bins[4];snap.Bin5=bins[5];snap.Bin6=bins[6];
                }
                if(n>=10 && rate>=15.0)hadSustainedStream=true;
                if(latestEnd>0 && nowQpc-latestEnd>freq*0.25){
                    if(nowQpc-arrivalQpc>=freq*0.20){
                        snap.Evidence=EvDeliveryDelayed;
                    }else if(hadSustainedStream && !evLoss){
                        if(loadingSinceQpc==0)loadingSinceQpc=latestEnd;
                        if(nowQpc-loadingSinceQpc>=freq*0.40){
                            snap.IsLoadingScreen=1;
                            snap.Evidence=EvSuspectedLoading;
                        }else snap.Evidence=EvInsufficient;
                    }else snap.Evidence=evLoss?EvEventLoss:EvInsufficient;
                }else{
                    loadingSinceQpc=0;
                    snap.Evidence=evLoss?EvEventLoss:truncated?EvWindowTruncated:n<10?EvInsufficient:EvValid;
                }
                FeedBlocks(scratch,copied,nowQpc,target,targetBirth,fgEpoch,leaseEpoch,chain,truncated,evLoss,snap.Evidence,snap.IsLoadingScreen);
                return;
            }
            // No fresh active dominant chain: only flag loading during a bounded stall after a sustained stream.
            if(hadSustainedStream && presentQpc>0 && nowQpc-presentQpc>freq*0.25 && nowQpc-presentQpc<=freq*10.0){
                if(nowQpc-arrivalQpc>=freq*0.20){
                    snap.Evidence=EvDeliveryDelayed;
                }else if(!evLoss){
                    if(loadingSinceQpc==0)loadingSinceQpc=presentQpc;
                    if(nowQpc-loadingSinceQpc>=freq*0.40){
                        snap.IsLoadingScreen=1;
                        snap.Evidence=EvSuspectedLoading;
                    }else snap.Evidence=EvInsufficient;
                }else snap.Evidence=EvEventLoss;
            }else{
                if(presentQpc==0 || nowQpc-presentQpc>freq*10.0)hadSustainedStream=false;
                loadingSinceQpc=0;
                snap.Evidence=evLoss?EvEventLoss:truncated?EvWindowTruncated:EvInsufficient;
            }
        }
    }
    double DesktopRateLocked(){
        if(!running||desktopPid==0||Stopwatch.GetTimestamp()<Volatile.Read(ref lossUntil))return double.NaN;
        if(DesktopFrames.Count>0){
            CopyDominant(DesktopFrames,desktopScratch,out _,out double rate,out _);
            if(double.IsFinite(rate))return rate;
        }
        if(DesktopPresents.Count<2)return double.NaN;
        fallback[0]=DesktopPresents;
        CopyDominant(fallback,desktopScratch,out _,out double fb,out _);
        return fb;
    }
    readonly Dictionary<ulong,Queue<long>> fallback=new(1);
    internal double DesktopRate(){
        lock(dataLock)return DesktopRateLocked();
    }
    void Stop(){
        AppDomain.CurrentDomain.ProcessExit-=Cleanup;
        var gen=activeGen;
        activeGen=null;running=false;AudioAvailable=false;
        if(session!=0){
            if(props!=IntPtr.Zero)ControlTraceW(session,null,props,1);
            session=0;
        }
        if(reader!=Invalid){CloseTrace(reader);reader=Invalid;}
        props=IntPtr.Zero;
        logger=IntPtr.Zero;
        if(gen!=null){
            var th=gen.Thread;
            if(th!=null && th.IsAlive){
                if(!th.Join(800)){
                    // Thread still inside ProcessTrace: let whichever finishes last free buffers.
                    lock(gen.Gate)gen.Orphaned=true;
                    gen.FreeBuffersIfSafe();
                    thread=null;
                    return;
                }
            }
            gen.FreeBuffersIfSafe();
        }
        thread=null;
    }
    public void Dispose(){
        lock(lifecycle){
            if(disposed)return;
            disposed=true;
            controlWake.Set();
            if(controller.Join(3000))controlWake.Dispose();
        }
    }
}
