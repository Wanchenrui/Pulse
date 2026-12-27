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
    internal readonly bool Legacy,Foreground,Compositor,GameScene,GameConfirmed;

    internal ReplayRow(ReadOnlySpan<char> text,ReadOnlySpan<Range> fields,ReadOnlySpan<int> map,
        long time,bool legacy,int scene,int source,int game,int powerIndex=-1)
    {
        line=text;cells=fields;columns=map;Time=time;Legacy=legacy;
        PowerStamp=powerIndex>=0 && powerIndex<fields.Length && long.TryParse(text[fields[powerIndex]],out var stamp)
            && Sample.ValidStamp(stamp,time,4000) ? stamp : 0;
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

    // Only the most recent schema copy for the requested local date is eligible.
    // Validate all nine suffix characters even if Windows expands the wildcard.
    static string Schema(string prefix)
    {
        string latest=null;
        try{
            foreach(string path in Directory.EnumerateFiles(App.Data,prefix+"?????????",SearchOption.TopDirectoryOnly)){
                string name=Path.GetFileName(path);
                if(name.Length!=prefix.Length+9 || !name.StartsWith(prefix,StringComparison.Ordinal))continue;
                bool digits=true;
                for(int i=prefix.Length;i<name.Length;i++)if(!char.IsAsciiDigit(name[i])){digits=false;break;}
                if(digits && string.CompareOrdinal(name,latest)>0 && (File.GetAttributes(path)&FileAttributes.ReparsePoint)==0)latest=name;
            }
        }catch(IOException){}catch(UnauthorizedAccessException){}
        return latest==null?null:Path.Combine(App.Data,latest);
    }

    internal static void Day(DateTime date,Visit visit,bool gameOnly,long first=0,long last=long.MaxValue)
    {
        first=Math.Max(first,new DateTimeOffset(date.Date).ToUnixTimeMilliseconds());
        last=Math.Min(last,new DateTimeOffset(date.Date.AddDays(1)).ToUnixTimeMilliseconds()-1);
        if(first>last)return;
        string stem="hardware-"+date.ToString("yyyyMMdd",CultureInfo.InvariantCulture)+".csv";
        string current=Path.Combine(App.Data,stem);
        string rotated=current+".1",schema=Schema(stem+".schema-");
        // Either archive may predate the other. The active file comes last.
        if(schema!=null){
            try{
                if(File.GetLastWriteTimeUtc(schema)<File.GetLastWriteTimeUtc(rotated))(rotated,schema)=(schema,rotated);
            }catch(IOException){}catch(UnauthorizedAccessException){}
        }
        Read(rotated,false,gameOnly,visit,first,last);
        if(schema!=null)Read(schema,false,gameOnly,visit,first,last);
        Read(current,false,gameOnly,visit,first,last);
    }

    internal static void Read(string file,bool legacy,bool gameOnly,Visit visit,long first,long last)
    {
        try{
            var info=new FileInfo(file);
            if(!info.Exists || info.Length is <=0 or >20000000 || (info.Attributes&FileAttributes.ReparsePoint)!=0)return;
            using var input=new StreamReader(new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete,16384,FileOptions.SequentialScan),Encoding.UTF8);
            string[] keys=input.ReadLine()?.Split(',');
            if(keys==null || keys.Length is <2 or >125 || keys[0]!="Time" || new HashSet<string>(keys).Count!=keys.Length)return;
            int scene=legacy?-1:Array.IndexOf(keys,"Scene");
            int source=legacy?-1:Array.IndexOf(keys,"Source");
            int game=legacy?-1:Array.IndexOf(keys,"gameForeground");
            int powerIndex=legacy?-1:Array.IndexOf(keys,"gpuPowerStamp");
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
                visit(new ReplayRow(line,cells[..n],map,stamp,legacy,scene,source,game,powerIndex));
            }
        }catch(IOException){}catch(UnauthorizedAccessException){}
    }
}

static class Archive
{
    static string Old=>Path.Combine(App.Data,"legacy");
    static readonly int fps=Catalog.Map["fps"],low=Catalog.Map["low"],p99=Catalog.Map["p99"],spikes=Catalog.Map["spikes"],
        desktop=Catalog.Map["desktop"],hz=Catalog.Map["hz"];

    sealed class Bucket
    {
        internal readonly double[] Values=new double[Catalog.All.Length];
        readonly long[] updated=new long[Catalog.All.Length];
        long foregroundAt=-1;
        internal long PowerStamp;
        internal Bucket(){Array.Fill(Values,double.NaN);}
        internal bool Add(ReplayRow row)
        {
            bool any=false;
            for(int i=0;i<Values.Length;i++){
                if(Catalog.All[i].Frame || i==desktop || i==hz)continue;
                double value=row.Get(i);
                if(!double.IsFinite(value))continue;
                any=true;
                if(row.Time>=updated[i]){Values[i]=value;updated[i]=row.Time;if(Catalog.All[i].Id=="gpuPower")PowerStamp=row.PowerStamp;}
            }
            if(row.Legacy)return any;

            // Older Pulse logs copied the compositor fallback into fps. It
            // belongs exclusively to desktop, never to the application series.
            double composition=row.Get(desktop);
            if(!double.IsFinite(composition) && row.Compositor)composition=row.Get(fps);
            if(composition>=0 && row.Time>=updated[desktop]){
                Values[desktop]=composition;updated[desktop]=row.Time;any=true;
            }
            if(row.Foreground && (!row.GameScene || row.GameConfirmed) && row.Time>=foregroundAt){
                // Replace the entire pacing tuple, even when a later short
                // sample has no low/P99. Never splice one app's low into another.
                foregroundAt=row.Time;
                double rate=row.Get(fps);
                Values[fps]=rate>0?rate:double.NaN;
                Values[low]=rate>0?row.Get(low):double.NaN;
                Values[p99]=rate>0?row.Get(p99):double.NaN;
                Values[spikes]=rate>0?row.Get(spikes):double.NaN;
                Values[hz]=row.Get(hz);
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
            w.WriteStartArray("gpuPowerStamp");
            for(long i=center-60;i<=center+18;i++)w.WriteNumberValue(buckets.TryGetValue(i,out var power)?power.PowerStamp:0);
            w.WriteEndArray();
            for(int m=0;m<Catalog.All.Length;m++){
                w.WriteStartArray(Catalog.All[m].Id);
                for(long i=center-60;i<=center+18;i++){
                    if(buckets.TryGetValue(i,out var v)&&double.IsFinite(v.Values[m]))w.WriteNumberValue(v.Values[m]);else w.WriteNullValue();
                }
                w.WriteEndArray();
            }
            w.WriteEndObject();w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buf.GetBuffer(),0,(int)buf.Length);
    }
}
