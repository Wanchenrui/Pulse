using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Pulse;
sealed class HardwareEvent
{
    public long Time,Record;
    public int Id,Level;
    public string Source="",Device="",Bus="",Children="",Status="",StopCode="";
}
sealed unsafe class SystemEvents : IDisposable
{
    readonly ManualResetEvent signal=new(false);
    nint sub;
    double probe,reconcile;
    [DllImport("wevtapi.dll",CharSet=CharSet.Unicode)] static extern nint EvtSubscribe(nint session,nint signal,string channel,string query,nint bookmark,nint context,nint callback,uint flags);
    public void Dispose(){if(sub!=0){EvtClose(sub);sub=0;}signal.Dispose();}
    [DllImport("wevtapi.dll",CharSet=CharSet.Unicode)] static extern nint EvtQuery(nint session,string path,string query,int flags);
    [DllImport("wevtapi.dll",SetLastError=true)] static extern bool EvtNext(nint query,int max,out nint item,int timeout,int flags,out int got);
    [DllImport("wevtapi.dll")] static extern bool EvtRender(nint ctx,nint item,int flags,int size,void* buf,out int used,out int count);
    [DllImport("wevtapi.dll")] static extern bool EvtClose(nint handle);
    [DllImport("cfgmgr32.dll",CharSet=CharSet.Unicode)] static extern int CM_Locate_DevNodeW(out uint id,string path,int flags);
    [DllImport("cfgmgr32.dll")] static extern int CM_Get_Child(out uint child,uint parent,int flags);
    [DllImport("cfgmgr32.dll")] static extern int CM_Get_Sibling(out uint next,uint child,int flags);
    [DllImport("cfgmgr32.dll")] static extern int CM_Get_DevNode_Registry_PropertyW(uint id,int key,out uint type,char* buf,ref uint len,int flags);
    public WaitHandle Change=>signal;
    public volatile HardwareEvent[] Items=Array.Empty<HardwareEvent>();
    public volatile bool Available=true;
    double next;
    long latest;
    const string Filter="*[System[TimeCreated[timediff(@SystemTime)<=604800000] and (Level=1 or Level=2 or Level=3) and (Provider[@Name='Microsoft-Windows-WHEA-Logger'] or EventID=7 or EventID=9 or EventID=11 or EventID=15 or EventID=51 or EventID=55 or EventID=57 or EventID=98 or EventID=129 or EventID=137 or EventID=140 or EventID=153 or EventID=154 or EventID=157 or EventID=2004 or EventID=4101 or EventID=41 or EventID=6008 or EventID=1001)]]";
    static string Property(uint id,int key){
        char* p=stackalloc char[512]; uint n=1024;
        return CM_Get_DevNode_Registry_PropertyW(id,key,out _,p,ref n,0)==0 && n>=2 && n<=1024?new string(p,0,(int)n/2-1):"";
    }
    static string Children(string path){
        if(!path.StartsWith(@"PCI\VEN_",StringComparison.OrdinalIgnoreCase)||path.Contains("..")||path.Length>160)return "";
        try{
            using var k=Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\"+path);
            if(k==null)return "";
            var names=new List<string>();
            foreach(string key in k.GetSubKeyNames()){
                if(CM_Locate_DevNodeW(out var parent,path+@"\"+key,0)!=0||CM_Get_Child(out var id,parent,0)!=0)continue;
                do{var name=Property(id,13);if(name=="")name=Property(id,1);if(name!="")names.Add(name);}
                while(names.Count<12 && CM_Get_Sibling(out id,id,0)==0);
            }
            return string.Join(" · ",names);
        }catch{return "";}
    }
    static string Between(string xml,string tag,string end="<"){
        int a=xml.IndexOf(tag,StringComparison.Ordinal);if(a<0)return "";
        a+=tag.Length;int b=xml.IndexOf(end,a,StringComparison.Ordinal);
        return b>a?xml[a..b].Replace("&amp;","&"):"";
    }
    internal static HardwareEvent Parse(string xml){
        string Data(string k)=>Between(xml,"<Data Name='"+k+"'>");
        int start=xml.IndexOf("<EventID",StringComparison.Ordinal);
        if(start<0)return null;
        int close=xml.IndexOf('>',start),end=xml.IndexOf('<',close+1);
        if(close<0||end<=close||!long.TryParse(Between(xml,"<EventRecordID>"),out var record)||
           !int.TryParse(xml.AsSpan(close+1,end-close-1),out var id)||
           !DateTimeOffset.TryParse(Between(xml,"SystemTime='","'"),out var time))return null;
        var provider=Between(xml,"<Provider Name='","'");
        string key=provider.ToLowerInvariant();
        if(!WarningMonitor.Engine.Storage(key)&&key is not ("microsoft-windows-whea-logger" or "ntfs" or "microsoft-windows-ntfs" or "display" or "microsoft-windows-resource-exhaustion-detector" or "microsoft-windows-kernel-power" or "eventlog" or "microsoft-windows-wer-systemerrorreporting"))return null;
        int.TryParse(Between(xml,"<Level>"),out var level);
        var e=new HardwareEvent{Time=time.ToUnixTimeMilliseconds(),Record=record,Id=id,Source=provider,Level=level};
        if(id==17 && key.Contains("whea")){
            e.Device=Data("VendorID")+" / "+Data("DeviceID");
            string Pci(string k,string format){
                string v=Data(k);if(v.StartsWith("0x",StringComparison.OrdinalIgnoreCase))v=v[2..];
                return uint.TryParse(v,System.Globalization.NumberStyles.HexNumber,null,out var n)?n.ToString(format):"?";
            }
            e.Bus=Pci("Bus","X2")+":"+Pci("Device","X2")+"."+Pci("Function","X");
            e.Status=Data("CorrectableErrorStatus");e.Children=Children(Data("PrimaryDeviceName"));
        }
        if(id==41 && key=="microsoft-windows-kernel-power" &&
            uint.TryParse(Data("BugcheckCode"),out var code) && code!=0)
            e.StopCode="0x"+code.ToString("X8");
        return e;
    }
    public void Refresh(double now,WarningMonitor.Engine engine){
        bool initial=next==0;
        bool live=!initial&&sub!=0&&signal.WaitOne(0);
        if(!initial&&!live&&now<(sub!=0?probe:next))return;
        next=now+15;probe=now+60;nint query=0;
        try{
            if(sub==0)sub=EvtSubscribe(0,signal.SafeWaitHandle.DangerousGetHandle(),"System",Filter,0,0,0,1);
            // EvtNext on a pull subscription is valid only after its event is signalled.
            // A reverse read of a single unfiltered record checks service reachability.
            // Avoid scanning the complete log once a minute for a negative match.
            if(!live&&sub!=0&&Available&&!initial&&now<reconcile){
                query=EvtQuery(0,"System","*",0x201);
                if(query==0){Available=false;return;}
                if(EvtNext(query,1,out var newest,300,0,out _)){EvtClose(newest);Available=true;}
                else Available=Marshal.GetLastWin32Error()==259;
                return;
            }
            if(!live)reconcile=now+300;
            if(live)signal.Reset();
            string filter=initial?Filter:Filter.Replace("604800000","600000");
            query=live?sub:EvtQuery(0,"System",filter,0x201);
            if(query==0){Available=false;return;}
            var fresh=new List<HardwareEvent>();
            long max=latest;
            bool drained=false;
            Available=true;
            for(int i=0;i<256&&fresh.Count<64;i++){
                if(!EvtNext(query,1,out var ev,300,0,out _)){
                    int code=Marshal.GetLastWin32Error();Available=code==259;drained=true;
                    // Reset before draining, so a concurrent notification remains pending.
                    break;
                }
                try{
                    EvtRender(0,ev,1,0,null,out int n,out _);
                    if(n<=2||n>262144)continue;
                    var data=new char[n/2];
                    fixed(char* p=data){
                        if(!EvtRender(0,ev,1,n,p,out _,out _))continue;
                        var xml=new string(data,0,data.Length-1);
                        if(long.TryParse(Between(xml,"<EventRecordID>"),out var seq))max=Math.Max(max,seq);
                        var e=Parse(xml);
                        if(e!=null&&e.Record>latest)fresh.Add(e);
                    }
                }finally{EvtClose(ev);}
            }
            if(!Available)return;
            if(live&&!drained)signal.Set();
            latest=max;if(live)fresh.Reverse();
            if(fresh.Count==0)return;
            long stamp=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            for(int i=fresh.Count-1;i>=0;i--){
                var e=fresh[i];double age=(stamp-e.Time)/1000d;
                if(engine!=null&&age>=0&&age<=Math.Min(1800,now))engine.Observe(e.Source,e.Id,e.Level,now-age,e.Time.ToString());
            }
            fresh.AddRange(Items);Items=fresh.Take(64).ToArray();
        }catch{Available=false;}finally{
            if(query!=0&&query!=sub)EvtClose(query);
            if(!Available&&sub!=0){EvtClose(sub);sub=0;signal.Reset();}
        }
    }
}

// Avoid a blocking EvtQuery or the failure/timeout path of EvtNext on the control loop.
// One owner for both handles. Only immutable, fresh arrays cross the thread boundary.
sealed class EventSampler:IDisposable
{
    readonly ManualResetEvent stop=new(false);
    readonly SystemEvents source=new();
    readonly Thread thread;
    long seen;
    public HardwareEvent[] Items=>source.Items;
    public bool Available=>source.Available;
    public EventSampler()
    {
        thread=new Thread(Watch){Name="Pulse · event log",IsBackground=true,Priority=ThreadPriority.BelowNormal};
        thread.Start();
    }
    void Watch()
    {
        WaitHandle[] handles=[stop,source.Change];
        try
        {
            do
            {
                source.Refresh(Environment.TickCount64/1000d,null);
            }while(WaitHandle.WaitAny(handles,source.Available?60000:15000)!=0);
        }
        finally {source.Dispose();}
    }
    public bool Drain(double now,WarningMonitor.Engine engine)
    {
        long stamp=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var copy=source.Items;
        long prior=seen;
        bool noisy=false;
        for(int i=copy.Length-1;i>=0;i--)
        {
            var e=copy[i];
            double age=(stamp-e.Time)/1000d;
            if(age is >=0 and <=30 && (e.Id==4101||e.Source=="Microsoft-Windows-WHEA-Logger"))noisy=true;
            if(e.Record<=prior)continue;
            seen=Math.Max(seen,e.Record);
            if(age>=0&&age<=Math.Min(1800,now))engine.Observe(e.Source,e.Id,e.Level,now-age,e.Time.ToString());
        }
        return noisy;
    }
    public void Dispose(){stop.Set();if(thread.Join(1200))stop.Dispose();}
}
