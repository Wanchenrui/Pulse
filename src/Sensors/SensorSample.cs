namespace Pulse;

// Only these source labels may leave the live sample for historical
// series. A diagnostic string is not the origin of a valid watt reading.
internal readonly record struct CpuPowerPoint(long Stamp,int WindowMs,string Source)
{
    internal const string Rapl="Intel RAPL · PawnIO", Gadget="HWiNFO Gadget", Demo="模拟封装功耗";
    internal static CpuPowerPoint Create(long stamp,int window,string source,long time) =>
        source switch
        {
            Rapl or Demo when window is >=250 and <=3500 && Sample.ValidStamp(stamp,time,2500)
                => new(stamp,window,source),
            Gadget when window==0 && Sample.ValidStamp(stamp,time,3500) => new(stamp,0,Gadget),
            _ => default
        };
}

partial class Sample
{
    // Temperatures in °C, load/fan/life/volume/battery in %, power in W, clocks in MHz.
    // CpuStamp is the hardware query or original sensor export time in UTC Unix milliseconds. Zero = no validated fresh package and throttle pair.
    public long CpuStamp;
    // End of the energy interval (or export generation), independent of DTS.
    public long CpuPowerStamp;
    public int CpuPowerWindowMs;
    public string CpuPowerSource="";
    internal CpuPowerPoint PowerPoint(long time)=>double.IsFinite(CpuPower)
        ? CpuPowerPoint.Create(CpuPowerStamp,CpuPowerWindowMs,CpuPowerSource,time) : default;
    // Local diagnostics only. The native measurement uses the full QPC interval.
    internal uint CpuEnergyDelta;
    internal int CpuEnergyExponent;
    internal long CpuPowerElapsed;
    // UTC Unix ms. HWiNFO uses its export generation. Driver fields use query time, never log time.
    public long GpuLoadStamp, GpuPowerStamp, GpuTempStamp, GpuDriverStamp;
    public long GpuPowerAgeMs = -1;
    internal static bool ValidStamp(long stamp, long now, long budget) =>
        stamp > 0 && stamp <= now + 100 && now - stamp <= budget;
    internal void FinishGpuTime(long now)
    {
        if (double.IsFinite(GpuPower) && ValidStamp(GpuPowerStamp, now, 4000))
            GpuPowerAgeMs = Math.Max(0, now - GpuPowerStamp);
        else { GpuPower = double.NaN; GpuPowerStamp = 0; GpuPowerAgeMs = -1; }
    }
    public bool Throttled, GpuThrottled, Remote;
    // Display availability only. A missing thermal flag is not a negative reading.
    public bool GpuThrottleObserved;
    public double Cpu = double.NaN, CpuTemp = double.NaN, CpuPower = double.NaN, CpuMHz = double.NaN;
    public double PCore = double.NaN, ECore = double.NaN, Dpc = double.NaN;
    public string CpuSource = "", CpuClockSource = "";
    public double Gpu = double.NaN, GpuTemp = double.NaN, GpuPower = double.NaN, GpuMHz = double.NaN, MemMHz = double.NaN;
    public double VramUsed = double.NaN, VramTotal = double.NaN, VramTemp = double.NaN; // GiB, GiB, °C
    public double Fan = double.NaN, FanRpm = double.NaN, NvEnc = double.NaN, NvDec = double.NaN, GpuLimitMask = double.NaN;
    public string GpuSource = "", GpuLimit = "", VramTop = "";
    // Up to two distinct local disks, system volume first. DiskCount is the
    // number of populated slots, not a count of all devices on the machine.
    // Health = 0 clear, 1 warning, 2 severe. Mask = raw NVMe Critical Warning bits.
    // Timestamp owned by the storage worker. Republishing a cached sample must
    // never make it younger or count towards a consecutive low-pressure streak.
    internal long DiskSampleQpc;
    public int DiskCount;
    public string Disk1Label = "", Disk2Label = "";
    internal bool Disk1Nvme, Disk2Nvme;
    internal bool DiskCountersAvailable => DiskCount > 0 && double.IsFinite(Disk1Ops) &&
        (DiskCount < 2 || double.IsFinite(Disk2Ops));
    internal string DiskCaption(int slot)
    {
        string label=slot==1 ? Disk1Label : Disk2Label;
        return string.IsNullOrEmpty(label) ? (slot==1 ? "盘 1" : "盘 2") : label+" 盘";
    }

    // Rates in MiB/s, latency in ms/transfer, Ops in transfers/s.
    public double Disk1Mask = double.NaN, Disk2Mask = double.NaN;
    public string Disk1Name = "", Disk2Name = "", DiskSource = "";
    public double Disk1Temp = double.NaN, Disk1Probe2 = double.NaN, Disk1Probe3 = double.NaN;
    public double Disk1Life = double.NaN, Disk1Health = double.NaN, Disk1Read = double.NaN, Disk1Write = double.NaN;
    public double Disk1Ms = double.NaN, Disk1Ops = double.NaN, Disk1Queue = double.NaN;
    public double Disk2Temp = double.NaN, Disk2Probe2 = double.NaN, Disk2Probe3 = double.NaN;
    public double Disk2Life = double.NaN, Disk2Health = double.NaN, Disk2Read = double.NaN, Disk2Write = double.NaN;
    public double Disk2Ms = double.NaN, Disk2Ops = double.NaN, Disk2Queue = double.NaN;
    // Network rates KiB/s. ICMP RTT and mean absolute inter-probe jitter in ms. Loss in %.
    public double Down = double.NaN, Up = double.NaN, TunDown = double.NaN, TunUp = double.NaN;
    public double Ping = double.NaN, Jitter = double.NaN, Loss = double.NaN, ProxyPing = double.NaN, ProxyJitter = double.NaN, ProxyLoss = double.NaN;
    public string Tun = "", NetTop = "", NetSource = "", PingSource = "";
    public string Audio = "", Wireless = "", BatteryName = "";
    public double Volume = double.NaN, MicMuted = double.NaN, AudioMuted = double.NaN, Battery = double.NaN; // 1 = muted, 0 = open
    public double AudioPeak = double.NaN; // default output peak, %
    public bool Charging;
}
