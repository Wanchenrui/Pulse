using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace Pulse;

internal sealed class PulseSnapshot
{
    public Sample Value;
    public ChargeView Charges;
    public bool Elevated;
    public long Tick,Elapsed,TotalCpu;
    public ulong Epoch,Chain,MediaChain;
    public long RuleTime,RuleFrameTime;
    public byte RuleFlags;
    public bool AudioGlitch,FrameTimingExpired;
    public FrameEvidence FrameQuality;
    public long[] Hidden=[];
    public string Warning="";
}
internal sealed class HudReport
{
    public int StudioPid;
    public long StudioBirth,Draws,DrawTicks,LastDraw,ObservedSample;
    public string Status="",Overlay="";
    public bool Locked,Off;
}

/// <summary>
/// The UI owns the pipe and settings. The producer only accepts typed commands, never file
/// names or scripts. The OS verifies the same session and installation in both directions.
/// Pipe operations are isolated from the WinEvent hook, sampler and window message loop.
/// </summary>
internal sealed class DesktopLink:IDisposable
{
    enum Kind:byte {Frame=1,Activity,Events,Audit,Focus,Settings,Report,Action,Command,Close,Ready}
    const int MaxLength=DesktopPacket.MaxLength;
    [DllImport("kernel32.dll")] static extern bool GetNamedPipeServerProcessId(SafePipeHandle handle,out int pid);
    [DllImport("kernel32.dll")] static extern bool GetNamedPipeClientProcessId(SafePipeHandle handle,out int pid);
    // Preserve the exact values used by rule comparisons in the local HUD
    // ring. Studio display and ordinary diagnostic JSON retain compact rounding.
    static readonly Lazy<Json> exact = new(() =>
    {
        var options = new JsonSerializerOptions(Json.Default.Options);
        options.Converters.Insert(0, new Numbers { Exact=true });
        return new Json(options);
    });
    internal static Json PacketJson => exact.Value;
    readonly PipeStream pipe;
    readonly bool producer;
    internal readonly SharedTelemetry Shared;
    Task reader,writer;
    readonly SemaphoreSlim ready=new(0,1);
    int wakePending;
    readonly ConcurrentQueue<(Kind type,byte[] data)> control=new();
    readonly int peer;
    volatile bool stopping;
    internal volatile HudReport Hud=new();
    readonly object reportReady=new();
    // Bounded wait on the diagnostic file writer only. The sampler, HUD and
    // control loop never wait for another process to update a runtime log.
    internal HudReport ForLog(long sampleTime)
    {
        if(Hud.ObservedSample>=sampleTime||App.Ending||stopping)return Hud;
        lock(reportReady)
        {
            long end=Environment.TickCount64+35;
            while(Hud.ObservedSample<sampleTime&&!App.Ending&&!stopping)
            {
                long left=end-Environment.TickCount64;
                if(left<=0||!Monitor.Wait(reportReady,(int)left))break;
            }
            return Hud;
        }
    }
    internal volatile bool Elevated;
    internal volatile DecisionTrace[] Audit=[];
    int focusChanged,sampleChanged,settingsChanged,reportChanged,outstanding;
    internal int HudPid=>producer?peer:Environment.ProcessId;
    internal int DaemonPid=>producer?Environment.ProcessId:peer;
    internal static string Name(Guid nonce)=>"Pulse4.Desktop."+nonce.ToString("N");
    DesktopLink(PipeStream stream,SharedTelemetry shared,bool owner,int partner)
    {
        pipe=stream;producer=owner;Shared=shared;peer=partner;
    }
    internal static DesktopLink CreateDaemon(bool open,bool viaExplorer)
    {
        var nonce=Guid.NewGuid();
        if(!DesktopLaunch.SameInstall(Environment.ProcessId,out long birth))throw new InvalidOperationException("无法确认启动程序");
        var shared=new SharedTelemetry(nonce,Environment.ProcessId,birth,true);
        var pipe=new NamedPipeClientStream(".",Name(nonce),PipeDirection.InOut,PipeOptions.Asynchronous,TokenImpersonationLevel.Anonymous);
        try
        {
            DesktopLaunch.Hud(nonce,open,viaExplorer);
            pipe.Connect(15000);
            if(!GetNamedPipeServerProcessId(pipe.SafePipeHandle,out int ui)||!DesktopLaunch.SameInstall(ui,out long uiBirth))
                throw new IOException("界面所属的安装或登录会话不匹配");
            App.Bus.SetHudChild(ui,uiBirth);
            return new(pipe,shared,true,ui);
        }
        catch{shared.Dispose();pipe.Dispose();throw;}
    }
    internal static DesktopLink CreateHud(Guid nonce,int parent)
    {
        if(DesktopLaunch.Elevated)throw new InvalidOperationException("请以标准用户启动界面");
        if(!DesktopLaunch.SameInstall(parent,out long birth))throw new IOException("后台身份或安装目录不匹配");
        using var me=WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        PipeSecurity access=new();
        access.SetAccessRuleProtection(true,false);
        access.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid,null),
                            PipeAccessRights.FullControl,AccessControlType.Deny));
        access.AddAccessRule(new PipeAccessRule(me.User,PipeAccessRights.FullControl,AccessControlType.Allow));
        var server=NamedPipeServerStreamAcl.Create(Name(nonce),PipeDirection.InOut,1,PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,16384,16384,access);
        try
        {
            using var timeout=new CancellationTokenSource(15000);
            server.WaitForConnectionAsync(timeout.Token).GetAwaiter().GetResult();
            if(!GetNamedPipeClientProcessId(server.SafePipeHandle,out int id)||id!=parent||
                !DesktopLaunch.SameInstall(id,out long current)||current!=birth)throw new IOException("后台会话不匹配");
            return new(server,new SharedTelemetry(nonce,parent,birth,false),false,id);
        }
        catch{server.Dispose();throw;}
    }
    internal void Start()
    {
        // Both ends open the pipe for overlapped I/O. Synchronous reads on an
        // overlapped handle build up temporary kernel wait handles between GCs.
        reader=Task.Run(Read);
        writer=Task.Run(Write);
        if(!producer){ConfigChanged();Report();Enqueue(Kind.Ready,[App.Testing?(byte)1:(byte)0]);}
    }
    internal void Focus(){Interlocked.Exchange(ref focusChanged,1);Signal();}
    internal void Sample(){Interlocked.Exchange(ref sampleChanged,1);Signal();}
    internal void ConfigChanged(){Interlocked.Exchange(ref settingsChanged,1);Signal();}
    internal void Report(){Interlocked.Exchange(ref reportChanged,1);Signal();}
    internal void Wake()=>Signal();
    void Signal()
    {
        if(Interlocked.Exchange(ref wakePending,1)==0)ready.Release();
    }
    static bool ValidProtection(string command)=>command.Length==40&&command.StartsWith("protect ",StringComparison.Ordinal)&&
        Guid.TryParseExact(command.AsSpan(8),"N",out var id)&&id!=Guid.Empty;
    internal void Action(string command)
    {
        if(command is "undo" or "resume" or "stutter" or "resetlearn" || ValidProtection(command))Enqueue(Kind.Action,Encoding.ASCII.GetBytes(command));
    }
    void Enqueue(Kind type,byte[] data)
    {
        if(stopping)return;
        if(Interlocked.Increment(ref outstanding)>64){Interlocked.Decrement(ref outstanding);App.ErrorText="控制请求过多，请稍后重试";return;}
        control.Enqueue((type,data));Signal();
    }
    readonly DesktopPacket outgoing=new();
    ValueTask Packet(Kind type,ReadOnlySpan<byte> body=default)=>pipe.WriteAsync(outgoing.Frame((byte)type,body));
    ValueTask SendEncoded(Kind type)=>pipe.WriteAsync(outgoing.Frame((byte)type));
    ValueTask SendCommand(UiCommand cmd)=>Packet(Kind.Command,MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref cmd,1)));
    long lastTick;
    HardwareEvent[] sentEvents;
    DecisionTrace sentEntry;
    async ValueTask WriteSample()
    {
        var s=App.Latest;
        if(s==null||s.Time==0)return;
        long tick=s.PublisherTick;
        if(tick<=lastTick)return;
        lastTick=tick;
        var packet=new PulseSnapshot{Value=s,Charges=s.Charges,Elevated=App.DaemonElevated,Tick=tick,Elapsed=App.TickMs,TotalCpu=App.TotalCpu,
            RuleTime=s.RuleTime,RuleFrameTime=s.RuleFrameTime,RuleFlags=s.RuleFlags,AudioGlitch=s.AudioGlitch,FrameQuality=s.Evidence,
            FrameTimingExpired=s.FrameTimingExpired,
            Epoch=s.FrameEpoch,Chain=s.FrameChain,MediaChain=s.MediaChain,Warning=App.Storage.Paused?App.Storage.Notice:App.ErrorText,Hidden=Array.ConvertAll(s.ProtectedMonitors,x=>(long)x)};
        outgoing.Encode(packet,PacketJson.PulseSnapshot);
        if(Shared.TrySnapshot(outgoing.Body))await Packet(Kind.Frame).ConfigureAwait(false);
        else await SendEncoded(Kind.Activity).ConfigureAwait(false);
        if(!ReferenceEquals(sentEvents,App.Events))
        {
            sentEvents=App.Events;
            outgoing.Encode(sentEvents,Json.Default.HardwareEventArray);
            await SendEncoded(Kind.Events).ConfigureAwait(false);
        }
        var trace=App.History(sentEntry);
        if(trace.Length>0)
        {
            sentEntry=trace[0];
            outgoing.Encode(trace,Json.Default.DecisionTraceArray);
            while(outgoing.Length>MaxLength&&trace.Length>1)
            {
                trace=trace[..(trace.Length/2)];
                outgoing.Encode(trace,Json.Default.DecisionTraceArray);
            }
            if(outgoing.Length<=MaxLength)await SendEncoded(Kind.Audit).ConfigureAwait(false);
        }
    }
    ValueTask WriteReport()
    {
        App.Bus.GetStudioChild(out int studio,out long birth);
        var report=new HudReport{ObservedSample=Volatile.Read(ref Shell.ReportedSample),StudioPid=studio,StudioBirth=birth,Draws=Shell.Draws,DrawTicks=Shell.DrawTicks,LastDraw=Shell.LastDraw,
            Status=Shell.Status(),Overlay=Shell.StudioOverlay,Locked=App.Locked,Off=App.Off};
        outgoing.Encode(report,Json.Default.HudReport);
        return SendEncoded(Kind.Report);
    }
    async Task Write()
    {
        try
        {
            while(!stopping)
            {
                await ready.WaitAsync().ConfigureAwait(false);
                Interlocked.Exchange(ref wakePending,0);
                if(stopping)break;
                if(!producer)
                {
                    if(Interlocked.Exchange(ref settingsChanged,0)!=0)
                    {
                        outgoing.Encode(App.Config,Json.Default.Settings);
                        await SendEncoded(Kind.Settings).ConfigureAwait(false);
                    }
                    if(Interlocked.Exchange(ref reportChanged,0)!=0)await WriteReport().ConfigureAwait(false);
                    while(App.Bus.TryDequeueCommand(out var cmd))
                    {
                        if(App.ClientCommand(in cmd))continue;
                        await SendCommand(cmd).ConfigureAwait(false);
                    }
                }
                while(control.TryDequeue(out var action))
                {
                    Interlocked.Decrement(ref outstanding);
                    await Packet(action.type,action.data).ConfigureAwait(false);
                }
                if(producer)
                {
                    if(Interlocked.Exchange(ref focusChanged,0)!=0)await Packet(Kind.Focus).ConfigureAwait(false);
                    if(Interlocked.Exchange(ref sampleChanged,0)!=0)await WriteSample().ConfigureAwait(false);
                }
            }
        }
        catch(Exception ex){Disconnect(ex);}
        finally{outgoing.Dispose();}
    }
    void CopyFocus()
    {
        if(!Shared.Read(SharedTelemetry.Focus,out ForegroundPlane fg)||fg.ForegroundEpoch==0)return;
        bool changed=!App.Bus.Plane3Foreground.TryRead(out var prior)||ForegroundHook.VisibilityChanged(in prior,in fg);
        App.Bus.MirrorForeground(in fg);
        if(changed)Shell.ForegroundChanged(fg);
    }
    readonly byte[] snapshot=new byte[SharedTelemetry.MaxSnapshot];
    void AcceptSample(ReadOnlySpan<byte> payload)
    {
        if(payload.IsEmpty)
        {
            int n=Shared.ReadSnapshot(snapshot);
            if(n==0)return;
            payload=snapshot.AsSpan(0,n);
        }
        var packet=JsonSerializer.Deserialize(payload,Json.Default.PulseSnapshot);
        if(packet?.Value==null||packet.Tick<=App.TickCount)return;
        Elevated=packet.Elevated;
        var s=packet.Value;
        s.Charges=packet.Charges;
        s.RuleTime=packet.RuleTime;s.RuleFrameTime=packet.RuleFrameTime;s.RuleFlags=packet.RuleFlags;
        s.AudioGlitch=packet.AudioGlitch;s.Evidence=packet.FrameQuality;s.FrameTimingExpired=packet.FrameTimingExpired;
        s.FrameEpoch=packet.Epoch;s.FrameChain=packet.Chain;s.MediaChain=packet.MediaChain;
        s.ProtectedMonitors=Array.ConvertAll(packet.Hidden,x=>(nint)x);
        CopyFocus();
        if(Shared.Read(SharedTelemetry.Fast,out FastTelemetryPlane fast))App.Bus.Plane1Fast.Publish(in fast);
        if(Shared.Read(SharedTelemetry.Sensors,out SensorTelemetryPlane slow))App.Bus.Plane2Sensors.Publish(in slow);
        if(Shared.Read(SharedTelemetry.Brain,out BrainTelemetryPlane brain))App.Bus.Plane4Brain.Publish(in brain);
        App.PeerWarning=packet.Warning??"";
        lock(App.Gate)
        {
            // A shared snapshot can replace an unread tick. A rule cannot
            // assume the skipped value satisfied its hold condition.
            if(App.TickCount>0&&packet.Tick!=App.TickCount+1)s.RuleFlags|=32;
            Studio.Remember(s);App.Board.Push(s);App.LastGame.Push(s,App.Config.Logging);
            App.TickMs=packet.Elapsed;App.TickCount=packet.Tick;App.TotalCpu=packet.TotalCpu;App.Latest=s;
        }
        IdleHeap.Observe(s, hud:true);
        Shell.Notify();
    }
    void ReceiveUi(Kind type,ReadOnlySpan<byte> payload)
    {
        switch(type)
        {
            case Kind.Ready when payload.Length==1&&payload[0]==(App.Testing?1:0):App.HudReady.Set();break;
            case Kind.Settings when payload.Length<=98304:
                var next=JsonSerializer.Deserialize(payload,Json.Default.Settings);
                if(next!=null&&next.Revision>=App.Config.Revision&&App.Valid(next)==null)
                {App.Config=next;App.Wake();}
                break;
            case Kind.Report when payload.Length<=8192:
                var status=JsonSerializer.Deserialize(payload,Json.Default.HudReport);
                if(status==null||status.Status==null||status.Status.Length>4096)break;
                if(status.StudioPid!=Hud.StudioPid||status.StudioBirth!=Hud.StudioBirth)
                {
                    if(status.StudioPid==0)App.Bus.SetStudioChild(0,0);
                    else if(DesktopLaunch.SameInstall(status.StudioPid,out long birth)&&birth==status.StudioBirth)
                        App.Bus.SetStudioChild(status.StudioPid,birth);
                }
                lock(reportReady){Hud=status;Monitor.PulseAll(reportReady);}
                if(App.Locked!=status.Locked||App.Off!=status.Off)
                {App.Locked=status.Locked;App.Off=status.Off;App.Wake();}
                break;
            case Kind.Action when payload.Length is >0 and <=40:
                var command=Encoding.ASCII.GetString(payload);
                if(command is "undo" or "resume" or "stutter" or "resetlearn" || ValidProtection(command))App.Command(command);
                break;
            case Kind.Command when payload.Length==System.Runtime.CompilerServices.Unsafe.SizeOf<UiCommand>():
                var cmd=MemoryMarshal.Read<UiCommand>(payload);
                if(cmd.Kind is UiCommandKind.UndoPauseYield or UiCommandKind.ResumeYield or UiCommandKind.ExemptProcess)
                    App.Bus.EnqueueCommand(in cmd);
                break;
            default:throw new InvalidDataException("意外的控制请求");
        }
    }
    void Receive(Kind type,ReadOnlySpan<byte> body)
    {
        if(producer)ReceiveUi(type,body);
        else if(type==Kind.Focus)CopyFocus();
        else if(type is Kind.Frame or Kind.Activity)AcceptSample(body);
        else if(type==Kind.Events)App.Events=JsonSerializer.Deserialize(body,Json.Default.HardwareEventArray)??[];
        else if(type==Kind.Audit)Audit=JsonSerializer.Deserialize(body,Json.Default.DecisionTraceArray)??[];
        else throw new InvalidDataException("未知遥测消息");
    }
    async Task Read()
    {
        try
        {
            byte[] head=new byte[5],buffer=new byte[16384];
            while(!stopping)
            {
                await pipe.ReadExactlyAsync(head).ConfigureAwait(false);
                Kind type=(Kind)head[0];
                int n=BinaryPrimitives.ReadInt32LittleEndian(head.AsSpan(1));
                if(n<0||n>MaxLength)throw new InvalidDataException("界面数据长度错误");
                if(buffer.Length<n)buffer=new byte[n];
                if(n>0)await pipe.ReadExactlyAsync(buffer.AsMemory(0,n)).ConfigureAwait(false);
                Receive(type,buffer.AsSpan(0,n));
            }
        }
        catch(Exception e){Disconnect(e);}
    }
    void Disconnect(Exception reason)
    {
        if(stopping||App.Ending)return;
        if(reason is not (EndOfStreamException or IOException or ObjectDisposedException))App.Error("进程通信",reason);
        App.Stop();
    }
    public void Dispose()
    {
        if(stopping)return;
        stopping=true;Signal();
        pipe.Dispose();
        if((reader==null||reader.Wait(1500))&&(writer==null||writer.Wait(1500)))
        {ready.Dispose();Shared.Dispose();}
    }
}
