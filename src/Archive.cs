using System.Globalization;
using System.Text;
using System.Text.Json;
namespace Pulse;

// Both replay paths run only in the transient controller. The browser cannot
// supply a file name. Numeric fields are parsed directly from a bounded set of
// ranges in the current line; no per-cell strings survive a read.
internal readonly ref struct ReplayRow
{
    readonly ReadOnlySpan<char> line;
    readonly ReadOnlySpan<Range> cells;
    readonly ReadOnlySpan<int> columns;
    internal readonly long Time,PowerStamp;
    internal readonly CpuPowerPoint CpuPower;
    internal readonly double Room;
    internal readonly int Flags;
    internal readonly bool Legacy,Foreground,Compositor,GameScene,GameConfirmed;

    internal ReplayRow(ReadOnlySpan<char> text,ReadOnlySpan<Range> fields,ReadOnlySpan<int> map,
        long time,bool legacy,int scene,int source,int game,int powerIndex=-1,int roomIndex=-1,int maskIndex=-1,
        int cpuStamp=-1,int cpuWindow=-1,int cpuOrigin=-1)
    {
        line=text;cells=fields;columns=map;Time=time;Legacy=legacy;
        PowerStamp=powerIndex>=0 && powerIndex<fields.Length && long.TryParse(text[fields[powerIndex]],out var stamp)
            && Sample.ValidStamp(stamp,time,4000) ? stamp : 0;
        CpuPower=(uint)cpuStamp<fields.Length && (uint)cpuWindow<fields.Length && (uint)cpuOrigin<fields.Length &&
            long.TryParse(text[fields[cpuStamp]],out long cpuAt) && int.TryParse(text[fields[cpuWindow]],out int interval)
            ? CpuPowerPoint.Create(cpuAt,interval,text[fields[cpuOrigin]] switch {
                CpuPowerPoint.Rapl=>CpuPowerPoint.Rapl, CpuPowerPoint.Gadget=>CpuPowerPoint.Gadget,_=>null
            },time) : default;
        Room=roomIndex>=0 && roomIndex<fields.Length &&
            double.TryParse(text[fields[roomIndex]],NumberStyles.Float,CultureInfo.InvariantCulture,out var mib) &&
            double.IsFinite(mib) && mib>=0 ? mib/1024 : double.NaN;
        Flags=maskIndex>=0 && maskIndex<fields.Length && int.TryParse(text[fields[maskIndex]],out var flags) &&
            flags is >=0 and <67108864 ? flags : -1;
        Foreground=source>=0 && text[fields[source]].SequenceEqual("前台提交");
        Compositor=source>=0 && text[fields[source]].SequenceEqual("桌面合成");
        GameScene=scene>=0 && (text[fields[scene]].SequenceEqual("Competitive") || text[fields[scene]].SequenceEqual("HeavyGame"));
        GameConfirmed=game>=0 && text[fields[game]].SequenceEqual("1");
    }
    internal double Get(int metric)
    {
        int field=columns[metric];
        return field>=0 && double.TryParse(line[cells[field]],NumberStyles.Float,CultureInfo.InvariantCulture,out double value)
            && double.IsFinite(value) ? value : double.NaN;
    }
}

internal static class ReplayCsv
{
    internal delegate void Visit(ReplayRow row);
    static readonly Dictionary<string,string> previous=new(){
        ["CPU_pct"]="cpu",["CPU_C"]="cpuTemp",["GPU_pct"]="gpu",["GPU_C"]="gpuTemp",
        ["VRAM_used_GiB"]="vram",["VRAM_junction_C"]="vramTemp",["GPU_W"]="gpuPower",
        ["RAM_pct"]="memory",["Commit_pct"]="commit",["CD_C"]="disk1Temp",["E_C"]="disk2Temp",
        ["CD_ms"]="disk1Ms",["E_ms"]="disk2Ms",["DPC_pct"]="dpc",["Nonpaged_MiB"]="pool"
    };

    const long MaxFileBytes=20_000_000;
    // A rollback followed by an upgrade can leave several valid shards on the
    // same day. Keep the previous two-archive byte budget, plus the active CSV.
    // File order only breaks ties. Both consumers compare the actual row times.
    static List<FileInfo> Archives(string stem)
    {
        string prefix=stem+".schema-",rotated=stem+".1";
        var files=new List<FileInfo>(17);
        long total=0;
        try{
            foreach(var file in new DirectoryInfo(App.Data).EnumerateFiles(stem+".*",SearchOption.TopDirectoryOnly)){
                string name=file.Name;
                if(name!=rotated){
                    if(name.Length!=prefix.Length+9 || !name.StartsWith(prefix,StringComparison.Ordinal))continue;
                    var suffix=name.AsSpan(prefix.Length);
                    if(suffix.IndexOfAnyExceptInRange('0','9')>=0 ||
                        !TimeOnly.TryParseExact(suffix,"HHmmssfff",CultureInfo.InvariantCulture,DateTimeStyles.None,out _))continue;
                }
                if((file.Attributes&FileAttributes.ReparsePoint)!=0 || file.Length is <=0 or >MaxFileBytes)continue;
                files.Add(file);
                total+=file.Length;
                files.Sort(static (a,b)=>{
                    int order=a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc);
                    return order!=0?order:string.CompareOrdinal(a.Name,b.Name);
                });
                while(files.Count>16 || total>2*MaxFileBytes){total-=files[0].Length;files.RemoveAt(0);}
            }
        }catch(IOException){}catch(UnauthorizedAccessException){}
        return files;
    }

    internal static void Day(DateTime date,Visit visit,bool gameOnly,long first=0,long last=long.MaxValue)
    {
        first=Math.Max(first,new DateTimeOffset(date.Date).ToUnixTimeMilliseconds());
        last=Math.Min(last,new DateTimeOffset(date.Date.AddDays(1)).ToUnixTimeMilliseconds()-1);
        if(first>last)return;
        string stem="hardware-"+date.ToString("yyyyMMdd",CultureInfo.InvariantCulture)+".csv";
        foreach(var file in Archives(stem))Read(file.FullName,false,gameOnly,visit,first,last);
        Read(Path.Combine(App.Data,stem),false,gameOnly,visit,first,last);
    }

    internal static void Read(string file,bool legacy,bool gameOnly,Visit visit,long first,long last)
    {
        try{
            var info=new FileInfo(file);
            if(!info.Exists || info.Length is <=0 or >MaxFileBytes || (info.Attributes&FileAttributes.ReparsePoint)!=0)return;
            using var input=new StreamReader(new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete,16384,FileOptions.SequentialScan),Encoding.UTF8);
            string[] keys=input.ReadLine()?.Split(',');
            if(keys==null || keys.Length is <2 or >125 || keys[0]!="Time" || new HashSet<string>(keys).Count!=keys.Length)return;
            int scene=legacy?-1:Array.IndexOf(keys,"Scene");
            int source=legacy?-1:Array.IndexOf(keys,"Source");
            int game=legacy?-1:Array.IndexOf(keys,"gameForeground");
            int powerIndex=legacy?-1:Array.IndexOf(keys,"gpuPowerStamp");
            int cpuStamp=legacy?-1:Array.IndexOf(keys,"cpuPowerStamp");
            int cpuWindow=legacy?-1:Array.IndexOf(keys,"cpuPowerWindowMs");
            int cpuOrigin=legacy?-1:Array.IndexOf(keys,"cpuPowerSource");
            int roomIndex=legacy?-1:Array.IndexOf(keys,"headroomMiB");
            int maskIndex=legacy?-1:Array.IndexOf(keys,"signalMask");
            if(!legacy && (source<0 || scene<0))return;
            // A prior build sometimes appended an extra flag under the old
            // header. Retain the named hardware fields, never infer game identity.
            bool oldHeader=!legacy && game<0 && (keys.Length==4+Catalog.All.Length || keys.Length==4+Catalog.Map["mediaFps"])
                && scene==1 && keys[2]=="Alert" && source==3;
            if(oldHeader)for(int i=0;i<keys.Length-4;i++)if(keys[i+4]!=Catalog.All[i].Id){oldHeader=false;break;}
            if(gameOnly && game<0)return;
            Span<int> map=stackalloc int[Catalog.All.Length];
            map.Fill(-1);
            for(int i=1;i<keys.Length;i++){
                string key=legacy?previous.GetValueOrDefault(keys[i]):keys[i];
                if(key!=null && Catalog.Map.TryGetValue(key,out int metric))map[metric]=i;
            }
            Span<Range> cells=stackalloc Range[128];
            while(input.ReadLine() is string text){
                if(gameOnly && (!text.Contains(",前台提交,",StringComparison.Ordinal) ||
                    !text.Contains(",Competitive,",StringComparison.Ordinal) && !text.Contains(",HeavyGame,",StringComparison.Ordinal)))continue;
                var line=text.AsSpan();
                int sep=line.IndexOf(',');
                if(sep<1 || !DateTimeOffset.TryParse(line[..sep],CultureInfo.InvariantCulture,DateTimeStyles.AssumeLocal,out var time))continue;
                long stamp=time.ToUnixTimeMilliseconds();
                if(stamp<first || stamp>last)continue;
                int n=line.Split(cells,',');
                if(n!=keys.Length && !(oldHeader && n==keys.Length+1 && line[cells[n-1]].Length==1 && (line[cells[n-1]][0] is '0' or '1')))continue;
                visit(new ReplayRow(line,cells[..n],map,stamp,legacy,scene,source,game,powerIndex,roomIndex,maskIndex,cpuStamp,cpuWindow,cpuOrigin));
            }
        }catch(IOException){}catch(UnauthorizedAccessException){}
    }
}

static class Archive
{
    static string Old=>Path.Combine(App.Data,"legacy");
    static readonly int[] pacing=Enumerable.Range(0,Catalog.All.Length).Where(i=>Catalog.All[i].Frame).ToArray();
    static readonly int fps=Catalog.Map["fps"],mediaFps=Catalog.Map["mediaFps"],mediaP99=Catalog.Map["mediaP99"],
        desktop=Catalog.Map["desktop"],hz=Catalog.Map["hz"];

    sealed class Bucket
    {
        internal readonly double[] Values=new double[Catalog.All.Length];
        readonly long[] updated=new long[Catalog.All.Length];
        long foregroundAt=-1;
        internal long PowerStamp;
        internal CpuPowerPoint CpuPower;
        internal double Room=double.NaN;
        internal int CommitFlags=-1;
        internal long CommitStamp;
        internal Bucket(){Array.Fill(Values,double.NaN);}
        internal long RecordedAt(int i) => double.IsFinite(Values[i]) ? updated[i] : 0;
        internal bool Add(ReplayRow row)
        {
            bool any=false;
            for(int i=0;i<Values.Length;i++){
                if(Catalog.All[i].Frame || Catalog.All[i].MediaFrame || i==desktop || i==hz)continue;
                double value=row.Get(i);
                if(!double.IsFinite(value))continue;
                any=true;
                if(row.Time>=updated[i]){
                    Values[i]=value;updated[i]=row.Time;
                    if(Catalog.All[i].Id=="cpuPower")CpuPower=row.CpuPower;
                    if(Catalog.All[i].Id=="gpuPower")PowerStamp=row.PowerStamp;
                    if(Catalog.All[i].Id=="commit"){
                        Room=row.Room;CommitFlags=row.Flags;CommitStamp=row.Time;
                    }
                }
            }
            if(row.Legacy)return any;

            // The playback application can change independently of the
            // foreground. A new short playback sample has no inherited P99.
            double playback=row.Get(mediaFps);
            if(playback>=0 && row.Time>=updated[mediaFps]){
                updated[mediaFps]=updated[mediaP99]=row.Time;
                Values[mediaFps]=playback;
                Values[mediaP99]=playback>0?row.Get(mediaP99):double.NaN;
                any=true;
            }

            // Older Pulse logs copied the compositor fallback into fps. It
            // belongs exclusively to desktop, never to the application series.
            double composition=row.Get(desktop);
            if(!double.IsFinite(composition) && row.Compositor)composition=row.Get(fps);
            if(composition>=0 && row.Time>=updated[desktop]){
                Values[desktop]=composition;updated[desktop]=row.Time;any=true;
            }
            if(row.Foreground && (!row.GameScene || row.GameConfirmed) && row.Time>=foregroundAt){
                // Keep all foreground metrics on one record, including P50,
                // P95 and stutter energy. A later short sample clears them.
                foregroundAt=row.Time;
                double rate=row.Get(fps);
                foreach(int metric in pacing){
                    Values[metric]=rate>0?row.Get(metric):double.NaN;
                    updated[metric]=row.Time;
                }
                Values[hz]=row.Get(hz);updated[hz]=row.Time;
                any|=rate>0;
            }
            else if(row.Compositor && foregroundAt<0 && row.Time>=updated[hz]){
                Values[hz]=row.Get(hz);updated[hz]=row.Time;
            }
            return any;
        }
    }

    public static string Replay(long stamp){
        long center=stamp/10000;
        long first=(center-60)*10000,last=(center+19)*10000-1;
        var buckets=new Dictionary<long,Bucket>(79);
        var sources=new HashSet<string>();
        void Collect(ReplayRow row){
            long interval=row.Time/10000;
            if(!buckets.TryGetValue(interval,out var bucket))bucket=new Bucket();
            if(bucket.Add(row)){
                buckets[interval]=bucket;
                sources.Add(row.Legacy?"旧版":"Pulse");
            }
        }
        DateTime start=DateTimeOffset.FromUnixTimeMilliseconds(first).LocalDateTime.Date;
        DateTime end=DateTimeOffset.FromUnixTimeMilliseconds(last).LocalDateTime.Date;
        for(var day=start;day<=end;day=day.AddDays(1)){
            string date=day.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture);
            ReplayCsv.Read(Path.Combine(Old,"hardware-"+date+".csv"),true,false,Collect,first,last);
            ReplayCsv.Read(Path.Combine(Old,"stability-"+date+".csv"),true,false,Collect,first,last);
            ReplayCsv.Day(day,Collect,false,first,last);
        }
        using var buf=new MemoryStream();
        using(var w=new Utf8JsonWriter(buf)){
            w.WriteStartObject();w.WriteNumber("stamp",stamp);w.WriteString("source",string.Join(" / ",sources));w.WriteNumber("samples",buckets.Count);
            w.WriteStartObject("series");w.WriteStartArray("time");
            for(long i=center-60;i<=center+18;i++)w.WriteNumberValue(i*10000+5000);
            w.WriteEndArray();
            w.WriteStartArray("cpuPowerStamp");
            for(long i=center-60;i<=center+18;i++)w.WriteNumberValue(buckets.TryGetValue(i,out var at)?at.CpuPower.Stamp:0);
            w.WriteEndArray();
            w.WriteStartArray("cpuPowerWindowMs");
            for(long i=center-60;i<=center+18;i++)w.WriteNumberValue(buckets.TryGetValue(i,out var window)?window.CpuPower.WindowMs:0);
            w.WriteEndArray();
            w.WriteStartArray("cpuPowerSource");
            for(long i=center-60;i<=center+18;i++)w.WriteStringValue(buckets.TryGetValue(i,out var origin)?origin.CpuPower.Source:null);
            w.WriteEndArray();
            w.WriteStartArray("gpuPowerStamp");
            for(long i=center-60;i<=center+18;i++)w.WriteNumberValue(buckets.TryGetValue(i,out var power)?power.PowerStamp:0);
            w.WriteEndArray();
            w.WriteStartArray("room");
            for(long i=center-60;i<=center+18;i++){
                if(buckets.TryGetValue(i,out var b)&&double.IsFinite(b.Room))w.WriteNumberValue(b.Room);else w.WriteNullValue();
            }
            w.WriteEndArray();
            // Only one representative record per bucket. Keep its real time
            // separate from the grid midpoint shown on the common axis.
            w.WriteStartArray("commitStamp");
            for(long i=center-60;i<=center+18;i++){
                if(buckets.TryGetValue(i,out var b)&&b.CommitStamp>0)w.WriteNumberValue(b.CommitStamp);else w.WriteNullValue();
            }
            w.WriteEndArray();
            w.WriteStartArray("signals");
            for(long i=center-60;i<=center+18;i++){
                if(buckets.TryGetValue(i,out var b)&&b.CommitFlags>=0)w.WriteNumberValue(b.CommitFlags);else w.WriteNullValue();
            }
            w.WriteEndArray();
            for(int m=0;m<Catalog.All.Length;m++){
                w.WriteStartArray(Catalog.All[m].Id);
                for(long i=center-60;i<=center+18;i++){
                    if(buckets.TryGetValue(i,out var v)&&double.IsFinite(v.Values[m]))w.WriteNumberValue(v.Values[m]);else w.WriteNullValue();
                }
                w.WriteEndArray();
            }
            w.WriteEndObject();
            // The plot uses ten-second midpoints. Timing in the detail table
            // belongs to each retained row, never to that plotting coordinate.
            w.WriteStartObject("offsetMs");
            for(int m=0;m<Catalog.All.Length;m++){
                if(!buckets.Values.Any(b=>b.RecordedAt(m)>0))continue;
                w.WriteStartArray(Catalog.All[m].Id);
                for(long i=center-60;i<=center+18;i++){
                    long at=buckets.TryGetValue(i,out var bucket)?bucket.RecordedAt(m):0;
                    long offset=at-i*10000;
                    if(at>0 && offset is >=0 and <10000)w.WriteNumberValue(offset);else w.WriteNullValue();
                }
                w.WriteEndArray();
            }
            w.WriteEndObject();w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buf.GetBuffer(),0,(int)buf.Length);
    }
}
