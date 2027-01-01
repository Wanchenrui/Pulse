using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Pulse;

internal static class App
{
    public static bool OwnSession=>false;
    public static string Channel=>"";
    public static bool Soak=>false;
}
partial class Sample
{
    public int FrameCount,Spikes;
    public int[] Bins=new int[7];
    public double Low=double.NaN,P99=double.NaN;
}

internal static partial class Checks
{
    private static int count;
    private static void Check(bool passed,string message)
    {
        if(!passed) throw new InvalidOperationException(message);
        Console.WriteLine($"PASS {++count:00}   {message}");
    }
    private static void Storage()
    {
        Span<int> map=stackalloc int[26];
        map.Fill(-1);
        Check(StorageCollector.SelectDisks(map,2)==(-1,-1) && StorageCollector.Letters(map,-1)=="",
            "Unmapped and spanned volumes do not invent physical disks");
        map['D'-'A']=map['G'-'A']=7;
        Check(StorageCollector.SelectDisks(map,'G'-'A')==(7,-1) && StorageCollector.Letters(map,7)=="D/G",
            "Multiple drive letters sharing a single disk occupy one slot");
        map['A'-'A']=4;map['P'-'A']=1;map['S'-'A']=1;
        Check(StorageCollector.SelectDisks(map,'G'-'A')==(7,1) && StorageCollector.Letters(map,1)=="P/S",
            "System disk first even when it is not C or disk zero; next disk deterministic");
        Check(StorageCollector.SelectDisks(map,-1)==(1,4) && StorageCollector.SelectDisks(map,42)==(1,4),
            "No system mapping falls back to the first two distinct physical numbers");
        var single=new StorageReading{System=new(){Number=7,Label="D/G",Nvme=true,Temp=43},A=new(){Operations=0}};
        var published=new Sample();
        single.Publish(published);
        Check(published.DiskCount==1 && published.DiskCaption(1)=="D/G 盘" && published.DiskCountersAvailable &&
              !published.Disk2Nvme && double.IsNaN(published.Disk2Temp) && double.IsNaN(published.Disk2Health),
              "A single disk needs no second set of counters or SMART readings");
        single.Extra=new(){Number=1,Label="P/S"};
        single.Publish(published);
        Check(published.DiskCount==2 && !published.DiskCountersAvailable && !published.Disk2Nvme,
              "Second mapped device requires I/O counters but non-NVMe never promises SMART");
        single.B=new(){Operations=10,Seconds=.002};
        single.Publish(published);
        Check(published.DiskCountersAvailable && published.Disk2Ms==2 && published.DiskCaption(2)=="P/S 盘",
              "Physical disk latency remains associated with its own label");

        byte[] descriptor=new byte[72];
        descriptor[0]=40;descriptor[4]=72;descriptor[12]=3;
        descriptor[26]=39;descriptor[40]=1;descriptor[42]=41;descriptor[56]=2;descriptor[58]=32;
        DriveData d=new();
        Check(StorageCollector.ParseTemperature(descriptor,ref d) && d.Temp==39 && d.Probe2==41 && d.Probe3==32,"Temperature descriptor maps each sensor index");
        descriptor[12]=4;
        Check(!StorageCollector.ParseTemperature(descriptor,ref d),"Truncated temperature descriptor rejected");
        descriptor[12]=1;descriptor[26]=0;descriptor[27]=128; d=new();
        Check(!StorageCollector.ParseTemperature(descriptor,ref d) && double.IsNaN(d.Temp),"Unsupported temperature never becomes zero");
        byte[] page=new byte[560];
        page[0]=page[4]=48;page[8]=3;page[12]=page[16]=2;page[24]=40;page[29]=2;
        Check(!StorageCollector.ParseHealth(page,ref d),"Empty NVMe log is not a healthy disk");
        page[51]=100;page[52]=10;page[53]=1;
        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(49),313);
        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(248),314);
        BinaryPrimitives.WriteUInt16LittleEndian(page.AsSpan(250),305);
        Check(StorageCollector.ParseHealth(page,ref d) && d.Temp==40 && d.Probe2==41 && d.Probe3==32 && d.Life==99 && d.Health==0,
              "NVMe SMART temperature, wear and probes decoded");
        page[48]=2;
        Check(StorageCollector.ParseHealth(page,ref d) && d.Health==1 && d.Mask==2,"A temperature warning is distinct from a media error");
        page[48]=8;page[53]=107;
        Check(StorageCollector.ParseHealth(page,ref d) && d.Health==2 && d.Life==0,"Read-only mode and wear over 100% handled");
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(24),uint.MaxValue);
        Check(!StorageCollector.ParseHealth(page,ref d),"Out-of-range NVMe protocol offset rejected");
        Check(double.IsNaN(new DiskRates{Operations=0,Seconds=123}.Latency),"Idle disk latency remains unknown");
    }

    private static void Identity()
    {
        Check(HwInfoCollector.Classify("CPU [#0]: Intel Core Different Model: DTS","CPU 封装")==HwInfoCollector.Kind.CpuTemp &&
              HwInfoCollector.Classify("CPU [#0]: Another Chip: DTS","CPU Package")==HwInfoCollector.Kind.CpuTemp,"Bilingual CPU package labels independent of model");
        Check(HwInfoCollector.Classify("CPU [#0]: Different Model","CPU Package")==HwInfoCollector.Kind.None &&
              HwInfoCollector.Classify("CPU [#0]: Different Model: DTS","Core Thermal Throttling")==HwInfoCollector.Kind.None,
              "Package temperature guard rejects non-DTS and unrelated flags");
        Check(HwInfoCollector.Classify("dGPU [#0]: NVIDIA GeForce TEST","GPU Core Load")==HwInfoCollector.Kind.GpuLoad &&
              HwInfoCollector.Classify("GPU [#0]: NVIDIA GeForce TEST","显存结温")==HwInfoCollector.Kind.VramTemp,
              "GPU slot classification independent of label order");
        Check(NvmlCollector.Describe(0x424).Contains("软件功率") && NvmlCollector.Describe(0x424).Contains("软件温控") &&
              NvmlCollector.Describe(0x424).Contains("可靠性"),"Multiple NVML limit reasons preserved");
        var s=new Sample{Gpu=42,VramTemp=66,GpuTemp=40};
        new GpuReading{Temperature=41}.Publish(s);
        Check(!s.GpuThrottleObserved&&!s.GpuThrottled,"A temperature alone does not verify GPU thermal throttling");
        new GpuReading{Reasons=0}.Publish(s);
        Check(s.GpuThrottleObserved&&!s.GpuThrottled,"Zero reason mask is an observed negative flag");
        new GpuReading{Temperature=43,Power=70,Reasons=0x400,Limits="可靠性策略"}.Publish(s);
        Check(!s.GpuThrottled && s.VramTemp==66 && s.Gpu==42 && s.GpuTemp==43 && s.GpuPower==70,"Missing GPU fields fall back independently");
        new GpuReading{Reasons=0x60}.Publish(s);
        Check(s.GpuThrottleObserved&&s.GpuThrottled,"Software and hardware thermal flags exposed");
    }

    private static void Wireless()
    {
        using var list=JsonDocument.Parse("""
        {"deviceInfos":[
          {"id":"sleep","state":"SLEEP","capabilities":{"hasBatteryStatus":true}},
          {"id":"bad/path","state":"ACTIVE","capabilities":{"hasBatteryStatus":true}},
          {"id":"sample","state":"ACTIVE","capabilities":{"hasBatteryStatus":true},"displayName":"test"},
          {"id":"nobattery","state":"ACTIVE","capabilities":{"hasBatteryStatus":false}}
        ]}
        """);
        var devices=new Peripheral[8];
        Check(GHubCollector.Devices(list.RootElement,devices,out bool sleeping)==1 && sleeping && devices[0].Name=="test",
            "G HUB device list excludes sleeping, unsupported and unsafe IDs");
        using var removed=JsonDocument.Parse("""{"percentage":88,"isBatteryRemoved":true}""");
        GHubCollector.Battery(removed.RootElement,ref devices[0]);
        Check(devices[0].Percent==-1,"Removed battery does not leak a cached reading");
        using var active=JsonDocument.Parse("""{"percentage":14.3,"charging":true,"batteryStateOfChargeSupport":"STATE_OF_CHARGE_SUPPORTED"}""");
        GHubCollector.Battery(active.RootElement,ref devices[0]);
        Check(devices[0].Percent==14 && devices[0].Charging,"Connected low battery and charging parsed");
        Check(SensorUtil.Backoff(0)==2000 && SensorUtil.Backoff(1)==5000 && SensorUtil.Backoff(2)==15000 &&
              SensorUtil.Backoff(3)==60000 && SensorUtil.Backoff(9)==60000,"Reconnect backoff is bounded");
    }

    private static void Network()
    {
        Check(SensorHub.ValidateTargets("","")==null && SensorHub.ValidateTargets("192.0.2.15","198.51.100.20:443")==null,
              "IPv4 echo, TCP and disabled targets accepted");
        foreach(string bad in new[]{"226.3.2.1","01.2.3.4","1.2.3.4:0","1.2.3.4:65536","example.org","::1","127.0.0.1:8/other","1.2.3.4\r\nbad"})
            if(SensorHub.ValidateTargets(bad,"")==null) throw new InvalidOperationException("Bad direct endpoint accepted");
        Check(SensorHub.ValidateTargets("","http://remote:80/1.1.1.1:443")!=null &&
              SensorHub.ValidateTargets("","http://127.0.0.1:80/127.0.0.1:443")!=null &&
              SensorHub.ValidateTargets("","http://127.0.0.1:80/1.1.1.1:443") == null,"Proxy validation rejects remote proxies and local CONNECT targets");
        var history=new ProbeHistory();
        history.Add(21);history.Add(24);history.Add(double.NaN);
        var h=history.Add(10);
        Check(h.Jitter==3 && h.Loss==25 && h.Rtt==10,"Jitter uses adjacent successes and loss includes failures");
        for(int i=0;i<20;i++) h=history.Add(22);
        Check(h.Jitter==0 && h.Loss==0 && h.Rtt==22,"Probe window trims old failures");
    }

    private static unsafe void Notifications()
    {
        AudioCollector.TestNotify();
        Check(AudioCollector.Changed.WaitOne(20) && !AudioCollector.Changed.WaitOne(0),
              "Core Audio callback wakes the owner once without changing audio settings");
        var provider=new Guid("7dd42a49-5329-4832-8dfd-43d979153a88");
        uint* fields=stackalloc uint[4];
        fields[0]=1999999992;fields[1]=1000000;
        fields[2]=0x0100007f;fields[3]=0x0100007f;
        NetworkTop.BeginReplay();
        try
        {
            NetworkTop.Observe(provider,10,(nint)fields,16); // ignored loopback
            fields[1]=1400;
            fields[2]=0x010200c0;fields[3]=0x020200c0;
            for(int i=0;i<4100;i++)
            {
                fields[0]=i%4==0?1999999996u:2000000000u;
                NetworkTop.Observe(provider,11,(nint)fields,16);
            }
            Check(NetworkTop.Saturated.WaitOne(10),"Network burst signals the hardware worker");
            long now=Environment.TickCount64;
            NetworkTop.Read(now,40000,out var mode,out var top);
            Check(mode.Contains("抽样") && top.Contains("75% 样本流量") && top.Contains("25% 样本流量") &&
                  !top.Contains("KiB/s") && !top.Contains("1999999992"),
                  "Burst mode ranks process shares, excludes loopback and avoids misleading byte rates");
            NetworkTop.Read(now+5000,40000,out _,out var cached);
            Check(cached==top,"Sampled rankings survive the reconnect window");
            fields[1]=3072;
            NetworkTop.Observe(provider,42,(nint)fields,16);
            NetworkTop.Read(now+8000,1,out mode,out top);
            Check(mode.Contains("TCP") && top.Contains("1 KiB/s") && !top.Contains("样本"),
                  "Ordinary rates resume on the next complete network sample");
        }
        finally { NetworkTop.EndReplay(); }
    }

    private static void LoopbackOnly()
    {
        // Both endpoints are loopback-only. The second listener is a local stub and never forwards CONNECT.
        using var first=new TcpListener(IPAddress.Loopback,0);
        using var second=new TcpListener(IPAddress.Loopback,0);
        first.Start();second.Start();
        string left="127.0.0.1:"+((IPEndPoint)first.LocalEndpoint).Port;
        string right="http://127.0.0.1:"+((IPEndPoint)second.LocalEndpoint).Port+"/192.0.2.123:443";
        using var probes=new ProbeWorker();
        probes.Tick(new Sample(),Environment.TickCount64,false,left,right);
        var timer=Stopwatch.StartNew();
        while(timer.ElapsedMilliseconds<1500 && !first.Pending()) Thread.Sleep(5);
        Check(first.Pending(),"Direct TCP probe reached the local listener");
        using (first.AcceptSocket()) {}
        while(timer.ElapsedMilliseconds<1800 && !second.Pending()) Thread.Sleep(5);
        if(!second.Pending()) throw new InvalidOperationException("Local proxy probe not received");
        using(var peer=second.AcceptSocket())
        {
            peer.ReceiveTimeout=500;
            Span<byte> request=stackalloc byte[512];
            int n=0;
            while(n<request.Length && !request[..n].EndsWith("\r\n\r\n"u8))
            {
                int r=peer.Receive(request[n..]);if(r<=0) break;n+=r;
            }
            Check(request[..n].SequenceEqual("CONNECT 192.0.2.123:443 HTTP/1.1\r\nHost: 192.0.2.123:443\r\n\r\n"u8),
                  "The local proxy stub received only the expected CONNECT headers");
            peer.Send("HTTP/1.1 200 Connection established\r\n\r\n"u8);
        }
        var sample=new Sample();
        while(timer.ElapsedMilliseconds<2000 && double.IsNaN(sample.ProxyPing))
        {
            Thread.Sleep(10);
            probes.Tick(sample,Environment.TickCount64,false,left,right);
        }
        Check(sample.Ping>=0 && sample.ProxyPing>=0 && sample.Loss==0 && sample.ProxyLoss==0,"Asynchronous dual RTT confirmed on loopback");
        sample=new Sample();probes.Tick(sample,Environment.TickCount64,true,left,right);
        Check(double.IsNaN(sample.Ping) && double.IsNaN(sample.ProxyPing),"Idle clears probe history");
        sample=new Sample();probes.Tick(sample,Environment.TickCount64,false,"","");
        Check(double.IsNaN(sample.Ping) && double.IsNaN(sample.ProxyPing),"Disabled probes expose no stale samples");
    }

    private static int Main(string[] args)
    {
        Console.OutputEncoding=Encoding.UTF8;
        try
        {
            if(args.Length==2 && args[0]=="--compare-engines" && int.TryParse(args[1],out int rounds) && rounds is >=1 and <=1800)
                return CompareEngines(rounds);
            if(args.Length>1 && args[0]=="--live" && int.TryParse(args[1],out int seconds) && seconds is >=22 and <=3600)
                return Live(seconds,args.Contains("--load"),args.Contains("--nvml"),args.Contains("--require-etw"));
            SharedSensors();EngineCounters();PresentListener.TestTimelines(Check);
            DirectTemperature();DirectPower();Identity();Storage();Wireless();Network();Notifications();LoopbackOnly();HubLoopback();
            Console.WriteLine($"Sensor invariants completed ({count})");
            return 0;
        }
        catch(Exception ex)
        {
            Console.Error.WriteLine("FAIL "+ex);
            return 1;
        }
    }
}
