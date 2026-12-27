using System.Text;
using System.Text.Json;
namespace Pulse;

// A single foreground run, independent of the general ring that is invalidated
// on application changes. Only numeric measurements are exposed, never the PID.
sealed class GameHistory
{
    const int Capacity=300;
    static readonly string[] names=["fps","low","p99","spikes","hz","cpu","gpu","memory","commit","cpuTemp","gpuTemp","vramTemp",
        "disk1Temp","disk2Temp","down","up","ping","proxyPing","disk1Read","disk1Write","disk2Read","disk2Write",
        "pCore","eCore","workerCores","dpc","disk1Ms","disk2Ms","gpuPower"];
    readonly long[] times=new long[Capacity];
    readonly float[] slots=new float[Capacity*names.Length];
    readonly int[] map=names.Select(n=>Catalog.Map[n]).ToArray();
    int pos,pid,recorded;
    long last,saved,retryAt;
    const int SnapshotMagic=0x31534c50; // PLS1, fixed little-endian metric order
    static string Snapshot=>Path.Combine(App.Data,"last-game.bin");
    public int Count{get;private set;}
    public void Push(Sample s,bool recording=true){
        if(!recording)recorded=0;
        if(s.Scene is not ("HeavyGame" or "Competitive")||!s.GamePresent||!s.ForegroundFrames||s.ForegroundPid<=0||s.Locked||
            !double.IsFinite(s.Fps)||s.FrameCount<10)return;
        // Disregard the one-tick scene hysteresis when focus has moved to a non-game.
        if(!s.GameForeground)return;
        if(pid!=s.ForegroundPid||s.Time<last||s.Time-last>90000){Count=recorded=0;saved=0;}
        pid=s.ForegroundPid;
        if(Count>0&&s.Time-last<450)return;
        for(int j=0;j<map.Length;j++)slots[pos*names.Length+j]=(float)Catalog.All[map[j]].Get(s);
        Commit(s.Time);
        if(recording)recorded=Math.Min(Count,recorded+1);
    }
    // No per-frame disk I/O. The sampler is the sole writer of this ring.
    // Preserve a single numeric tail when the game has left, or on clean shutdown.
    public void SaveIfIdle(Sample s,bool recording,bool ending=false){
        if(!recording||recorded==0||last==saved||(!ending&&(s.Locked||s.GamePresent||s.GameForeground||s.Time-last<8000||s.Time<retryAt)))return;
        string path=Snapshot,temporary=path+".tmp";
        try{
            using(var file=new FileStream(temporary,FileMode.Create,FileAccess.Write,FileShare.None,16384))
            using(var writer=new BinaryWriter(file)){
                writer.Write(SnapshotMagic);writer.Write(names.Length);writer.Write(recorded);
                for(int i=recorded;i>0;i--){
                    int index=(pos+Capacity-i)%Capacity;
                    writer.Write(times[index]);
                    for(int j=0;j<names.Length;j++)writer.Write(slots[index*names.Length+j]);
                }
            }
            File.Move(temporary,path,true);saved=last;retryAt=0;
        }
        catch(IOException ex) when(RecordingSpace.Full(ex)){retryAt=s.Time+60000;throw;}
        catch(Exception ex){retryAt=s.Time+60000;App.Error("保存游戏回放",ex);}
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
            return h.last>=floor?h:null;
        }catch(IOException){return null;}catch(UnauthorizedAccessException){return null;}
    }
    void Commit(long t){
        times[pos]=t;last=t;pos=(pos+1)%Capacity;Count=Math.Min(Capacity,Count+1);
    }
    public string Encode(bool logged,bool restored=false){
        if(Count==0)return "{\"samples\":0}";
        using var bytes=new MemoryStream(65536);
        using(var w=new Utf8JsonWriter(bytes)){
            w.WriteStartObject();w.WriteBoolean("game",true);w.WriteBoolean("logged",logged);w.WriteBoolean("restored",restored);w.WriteNumber("samples",Count);
            w.WriteStartObject("series");w.WriteStartArray("time");
            for(int i=Count;i>0;i--)w.WriteNumberValue(times[(pos+Capacity-i)%Capacity]);
            w.WriteEndArray();
            for(int j=0;j<names.Length;j++){
                w.WriteStartArray(names[j]);
                for(int i=Count;i>0;i--){
                    float v=slots[((pos+Capacity-i)%Capacity)*names.Length+j];
                    if(float.IsFinite(v))w.WriteNumberValue(Math.Round(v,2));else w.WriteNullValue();
                }
                w.WriteEndArray();
            }
            w.WriteEndObject();w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(bytes.GetBuffer(),0,(int)bytes.Length);
    }
    // File replay runs in the short-lived controller only. Restrict scans to
    // our own daily files and never accept a file path from the client.
    public static string Fallback(){
        var h=new GameHistory();
        void Collect(ReplayRow row){
            if(!row.GameConfirmed || !row.GameScene || !row.Foreground || row.Time<=h.last)return;
            double rate=row.Get(h.map[0]),p99=row.Get(h.map[2]);
            if(!(rate>0 && rate<=float.MaxValue && p99>0 && p99<=float.MaxValue))return;
            if(row.Time-h.last>30000)h.Count=0;
            for(int i=0;i<h.map.Length;i++)h.slots[h.pos*names.Length+i]=(float)row.Get(h.map[i]);
            h.Commit(row.Time);
        }
        var today=DateTime.Today;
        ReplayCsv.Day(today.AddDays(-1),Collect,true);
        ReplayCsv.Day(today,Collect,true);
        var precise=Restore(Math.Max(h.last,new DateTimeOffset(today.AddDays(-1)).ToUnixTimeMilliseconds()));
        return precise!=null?precise.Encode(false,true):h.Encode(true);
    }
}
