using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
namespace Pulse;

// A single foreground run, independent of the general ring that is invalidated
// on application changes. Only numeric measurements are exposed, never the PID.
sealed class GameHistory
{
    const int Capacity=300;
    static readonly string[] names=["fps","low","p99","spikes","hz","cpu","gpu","memory","commit","cpuTemp","gpuTemp","vramTemp",
        "disk1Temp","disk2Temp","down","up","ping","proxyPing","disk1Read","disk1Write","disk2Read","disk2Write",
        "pCore","eCore","workerCores","dpc","disk1Ms","disk2Ms","gpuPower"];
    // Daily CSVs may contain additional pacing observations. They belong to
    // their source rows only and must never change the 29-column PLS1 layout.
    static readonly string[] loggedNames=[..names,"p50","p95","phiStutter","pool","forecast"];
    readonly long[] times=new long[Capacity];
    readonly float[] slots=new float[Capacity*names.Length];
    // Keep PLS1 byte-for-byte readable by earlier releases. These optional
    // measurements are valid only with the exact numeric run they accompany.
    readonly record struct Detail(double Available,double Room,float Pool,float Forecast,int Flags)
    {
        internal static Detail Missing=>new(double.NaN,double.NaN,float.NaN,float.NaN,-1);
        internal bool Valid=>ValidReading(Available)&&ValidReading(Room)&&ValidReading(Pool)&&ValidReading(Forecast)&&
            Flags is >=0 and <67108864;
        static bool ValidReading(double v)=>double.IsNaN(v)||double.IsFinite(v)&&v>=0;
    }
    readonly Detail[] details=new Detail[Capacity];
    internal GameHistory(){Array.Fill(details,Detail.Missing);}
    readonly int[] map=names.Select(n=>Catalog.Map[n]).ToArray();
    int pos,pid,recorded;
    long last,saved,retryAt;
    const int SnapshotMagic=0x31534c50; // PLS1, fixed little-endian metric order
    const int SupplementMagic=0x31584c50,DetailBytes=28; // PLX1
    static string Snapshot=>Path.Combine(App.Data,"last-game.bin");
    static string Supplement=>Path.Combine(App.Data,"last-game.extra");
    public int Count{get;private set;}
    public void Push(Sample s,bool recording=true){
        if(!recording)recorded=0;
        if(s.Scene is not ("HeavyGame" or "Competitive")||!s.GamePresent||!s.HasCurrentFrames||s.ForegroundPid<=0||s.Locked||
            !double.IsFinite(s.Fps)||s.FrameCount<10)return;
        // Disregard the one-tick scene hysteresis when focus has moved to a non-game.
        if(!s.GameForeground)return;
        if(pid!=s.ForegroundPid||s.Time<last||s.Time-last>90000){Count=recorded=0;saved=0;}
        pid=s.ForegroundPid;
        if(Count>0&&s.Time-last<450)return;
        for(int j=0;j<map.Length;j++)slots[pos*names.Length+j]=(float)Catalog.All[map[j]].Get(s);
        details[pos]=new(s.Available,TelemetryBlackboard.CommitRoom(s),(float)s.Pool,(float)s.Forecast,TelemetryBlackboard.Signal(s));
        Commit(s.Time);
        if(recording)recorded=Math.Min(Count,recorded+1);
    }
    // No per-frame disk I/O. The sampler is the sole writer of this ring.
    // Preserve a single numeric tail when the game has left, or on clean shutdown.
    public void SaveIfIdle(Sample s,bool recording,bool ending=false){
        if(!recording||recorded==0||last==saved||(!ending&&(s.Locked||s.GamePresent||s.GameForeground||s.Time-last<8000||s.Time<retryAt)))return;
        // A brief focus change can yield just one usable reading. Keep the
        // previous replay until there is another interval worth saving.
        if(recorded==1 && Restore(0) is {Count:>=2}){saved=last;return;}
        string path=Snapshot,temporary=path+".tmp";
        try{
            byte[] key;
            using(var file=new FileStream(temporary,FileMode.Create,FileAccess.ReadWrite,FileShare.None,16384))
            using(var writer=new BinaryWriter(file)){
                writer.Write(SnapshotMagic);writer.Write(names.Length);writer.Write(recorded);
                for(int i=recorded;i>0;i--){
                    int index=(pos+Capacity-i)%Capacity;
                    writer.Write(times[index]);
                    for(int j=0;j<names.Length;j++)writer.Write(slots[index*names.Length+j]);
                }
                writer.Flush();file.Position=0;key=SHA256.HashData(file);
            }
            File.Move(temporary,path,true);saved=last;retryAt=0;
            SaveSupplement(key);
        }
        catch(IOException ex) when(RecordingSpace.Full(ex)){retryAt=s.Time+60000;throw;}
        catch(Exception ex){retryAt=s.Time+60000;App.Error("保存游戏回放",ex);}
    }
    void SaveSupplement(byte[] key)
    {
        // Replace the leading digest with a checksum covering both the
        // primary file's digest and the entire extra payload. A missing,
        // damaged or mismatched companion does not invalidate the main run.
        var bytes=new byte[40+recorded*DetailBytes];
        using(var output=new MemoryStream(bytes))
        using(var writer=new BinaryWriter(output)){
            writer.Write(key);writer.Write(SupplementMagic);writer.Write(recorded);
            for(int i=recorded;i>0;i--){
                var v=details[(pos+Capacity-i)%Capacity];
                writer.Write(v.Available);writer.Write(v.Room);writer.Write(v.Pool);writer.Write(v.Forecast);writer.Write(v.Flags);
            }
        }
        SHA256.HashData(bytes).CopyTo(bytes,0);
        string path=Supplement,temporary=path+".tmp";
        using(var file=new FileStream(temporary,FileMode.Create,FileAccess.Write,FileShare.None))
            file.Write(bytes);
        File.Move(temporary,path,true);
    }
    void RestoreSupplement(Stream primary)
    {
        try{
            var extra=new FileInfo(Supplement);
            int size=40+Count*DetailBytes;
            if(!extra.Exists||extra.Length!=size||(extra.Attributes&FileAttributes.ReparsePoint)!=0)return;
            using var file=new FileStream(extra.FullName,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete);
            if(file.Length!=size)return;
            var bytes=new byte[size];
            file.ReadExactly(bytes);
            var savedChecksum=bytes.AsSpan(0,32).ToArray();
            primary.Position=0;SHA256.HashData(primary).CopyTo(bytes,0);
            if(!SHA256.HashData(bytes).AsSpan().SequenceEqual(savedChecksum))return;
            using var input=new MemoryStream(bytes);
            using var reader=new BinaryReader(input);
            input.Position=32;
            if(reader.ReadInt32()!=SupplementMagic||reader.ReadInt32()!=Count)return;
            var restored=new Detail[Count];
            for(int i=0;i<Count;i++){
                var v=new Detail(reader.ReadDouble(),reader.ReadDouble(),reader.ReadSingle(),reader.ReadSingle(),reader.ReadInt32());
                if(!v.Valid)return;
                restored[i]=v;
            }
            restored.CopyTo(details,0);
        }catch(IOException){}catch(UnauthorizedAccessException){}catch(CryptographicException){}
    }
    static GameHistory Restore(long floor){
        try{
            string path=Snapshot;
            var file=new FileInfo(path);
            if(!file.Exists||file.Length is <12 or >65536||(file.Attributes&FileAttributes.ReparsePoint)!=0)return null;
            using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read|FileShare.Delete,16384);
            using var reader=new BinaryReader(input);
            if(reader.ReadInt32()!=SnapshotMagic||reader.ReadInt32()!=names.Length)return null;
            int n=reader.ReadInt32();
            if(n is <1 or >Capacity||input.Length!=12+n*(8+names.Length*4))return null;
            var h=new GameHistory();
            long now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()+60000;
            for(int i=0;i<n;i++){
                long t=reader.ReadInt64();
                if(t<=0||t>now||i>0&&(t-h.last<450||t-h.last>90000))return null;
                for(int j=0;j<names.Length;j++){
                    float value=reader.ReadSingle();
                    if(float.IsInfinity(value)||j==0&&!(value>0))return null;
                    h.slots[h.pos*names.Length+j]=value;
                }
                h.Commit(t);
            }
            if(h.last<floor)return null;
            h.RestoreSupplement(input);
            return h;
        }catch(IOException){return null;}catch(UnauthorizedAccessException){return null;}
    }
    void Commit(long t){
        times[pos]=t;last=t;pos=(pos+1)%Capacity;Count=Math.Min(Capacity,Count+1);
    }
    public string Encode(bool logged,bool restored=false,int skippedSingles=0)=>
        EncodeCore(logged,restored,skippedSingles,null);
    string EncodeCore(bool logged,bool restored,int skippedSingles,Func<int,int,double> loggedValue){
        if(Count==0)return "{\"samples\":0}";
        using var bytes=new MemoryStream(65536);
        using(var w=new Utf8JsonWriter(bytes)){
            w.WriteStartObject();w.WriteBoolean("game",true);w.WriteBoolean("logged",logged);w.WriteBoolean("restored",restored);w.WriteNumber("samples",Count);
            if(skippedSingles>0)w.WriteNumber("skippedSingles",skippedSingles);
            w.WriteStartObject("series");w.WriteStartArray("time");
            for(int i=Count;i>0;i--)w.WriteNumberValue(times[(pos+Capacity-i)%Capacity]);
            w.WriteEndArray();
            void Supplementary(string name,Func<Detail,double> read,bool single=false){
                w.WriteStartArray(name);
                for(int i=Count;i>0;i--){
                    double v=read(details[(pos+Capacity-i)%Capacity]);
                    if(!double.IsFinite(v)||v<0)w.WriteNullValue();
                    else if(single)w.WriteNumberValue((float)v);
                    else w.WriteNumberValue(v);
                }
                w.WriteEndArray();
            }
            Supplementary("available",d=>d.Available);
            Supplementary("room",d=>d.Room);
            if(loggedValue==null){
                Supplementary("pool",d=>d.Pool,true);
                Supplementary("forecast",d=>d.Forecast,true);
            }
            Supplementary("signals",d=>d.Flags);
            var columns=loggedValue==null?names:loggedNames;
            for(int j=0;j<columns.Length;j++){
                w.WriteStartArray(columns[j]);
                for(int i=Count;i>0;i--){
                    if(loggedValue!=null){
                        double value=loggedValue(Count-i,j);
                        if(!double.IsFinite(value)||value<0&&columns[j] is "pool" or "forecast")w.WriteNullValue();
                        else w.WriteNumberValue(value);
                        continue;
                    }
                    // Retain the shortest round-trip float. Rounding two
                    // nearby P99 readings can move the selected worst frame.
                    float v=slots[((pos+Capacity-i)%Capacity)*names.Length+j];
                    if(float.IsFinite(v))w.WriteNumberValue(v);else w.WriteNullValue();
                }
                w.WriteEndArray();
            }
            w.WriteEndObject();w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(bytes.GetBuffer(),0,(int)bytes.Length);
    }
    // File replay runs in the short-lived controller only. Restrict scans to
    // our own daily files and never accept a file path from the client.
    public static string Fallback(string memory=null){
        long memoryStamp=0;
        if(memory!=null && memory!="{\"samples\":0}"){
            using var doc=JsonDocument.Parse(memory);
            var root=doc.RootElement;
            if(!root.TryGetProperty("samples",out var count) || count.GetInt32()!=1)return memory;
            memoryStamp=root.GetProperty("series").GetProperty("time")[0].GetInt64();
        }
        var h=new GameHistory();
        // Keep at most one ring's worth of complete tuples. Shards can overlap
        // or arrive out of order. A later copy replaces the entire observation.
        var times=new SortedList<long,int>(Capacity);
        int[] loggedMap=loggedNames.Select(n=>Catalog.Map[n]).ToArray();
        var values=new double[Capacity*loggedNames.Length];
        var extras=new Detail[Capacity];
        void Collect(ReplayRow row){
            if(!row.GameConfirmed || !row.GameScene || !row.Foreground ||
                times.Count==Capacity && row.Time<times.Keys[0])return;
            double rate=row.Get(h.map[0]),p99=row.Get(h.map[2]);
            if(!(rate>0 && rate<=float.MaxValue && p99>0 && p99<=float.MaxValue))return;
            if(!times.TryGetValue(row.Time,out int slot)){
                slot=times.Count;
                if(slot==Capacity){slot=times.Values[0];times.RemoveAt(0);}
                times.Add(row.Time,slot);
            }
            for(int i=0;i<loggedMap.Length;i++)values[slot*loggedNames.Length+i]=row.Get(loggedMap[i]);
            // CSV pool and forecast stay in their original numeric columns.
            extras[slot]=new(row.Get(Catalog.Map["available"]),row.Room,float.NaN,float.NaN,row.Flags);
        }
        const int gap=30000;
        int LastRun(){
            for(int i=times.Count-1;i>0;i--)if(times.Keys[i]-times.Keys[i-1]<=gap)return i;
            return -1;
        }
        var today=DateTime.Today;
        ReplayCsv.Day(today,Collect,true,last:DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()+60000);
        if(times.Count<Capacity && (LastRun()<0 || times.Keys[0]-new DateTimeOffset(today).ToUnixTimeMilliseconds()<gap))
            ReplayCsv.Day(today.AddDays(-1),Collect,true);
        var precise=Restore(new DateTimeOffset(today.AddDays(-1)).ToUnixTimeMilliseconds());
        int end=LastRun(),first=end;
        while(first>0 && times.Keys[first]-times.Keys[first-1]<=gap)first--;
        long csvEnd=end<0?0:times.Keys[end];
        long savedEnd=precise is {Count:>=2}?precise.last:0;
        long through=Math.Max(csvEnd,savedEnd);
        int skipped=0;
        if(through==0){
            // No source has an interval. Preserve the most recent singleton.
            long latest=times.Count==0?0:times.Keys[^1];
            if(memoryStamp>0 && memoryStamp>=Math.Max(latest,precise?.last??0))return memory;
            if(precise!=null && precise.last>=latest)return precise.Encode(false,true);
            if(times.Count==0)return h.Encode(true);
            first=end=times.Count-1;
        }else{
            for(int i=end+1;i<times.Count;i++)if(times.Keys[i]>through)skipped++;
            if(memoryStamp>through && !times.ContainsKey(memoryStamp))skipped++;
            if(precise is {Count:1} && precise.last>through && precise.last!=memoryStamp && !times.ContainsKey(precise.last))skipped++;
            // Prefer a dense snapshot for the same run, never in place of a
            // separate later game. Do not stitch measurements across sources.
            if(savedEnd>0 && (savedEnd>=csvEnd ||
                times.Keys[first]-savedEnd<=gap && precise.Count>=end-first+1))
                return precise.Encode(false,true,skipped);
        }
        for(int i=first;i<=end;i++){
            h.details[h.pos]=extras[times.Values[i]];
            h.Commit(times.Keys[i]);
        }
        double LoggedValue(int row,int column)=>values[times.Values[first+row]*loggedNames.Length+column];
        return h.EncodeCore(true,false,skipped,LoggedValue);
    }
}
