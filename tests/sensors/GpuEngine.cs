using System.Buffers.Binary;
using System.Text;

namespace Pulse;

internal static partial class Checks
{
    static void EngineCounters()
    {
        static void U(Span<byte> b,int p,int v)=>BinaryPrimitives.WriteInt32LittleEndian(b[p..],v);
        static byte[] Frame(long ms,params (int id,string name,long time)[] rows)
        {
            var b=new byte[4096];
            int p=72;
            foreach(var (id,name,value) in rows)
            {
                int size=(8+Encoding.Unicode.GetByteCount(name)+2+7)&~7;
                U(b,p,size);U(b,p+4,id);Encoding.Unicode.GetBytes(name,b.AsSpan(p+8));
                p+=size;
                U(b,p,8);U(b,p+4,16);
                BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(p+8),value);
                p+=16;
            }
            U(b,0,p);U(b,4,1);U(b,52,4);U(b,56,p-48);U(b,64,p-64);U(b,68,rows.Length);
            BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(16),ms*10000);
            return b[..p];
        }
        const string dec="pid_17_luid_1_engtype_VideoDecode",enc="pid_18_luid_1_engtype_VideoEncode",
                     gpu="pid_19_luid_2_engtype_Compute_0",draw="pid_20_luid_2_engtype_3D";
        using var a=new ActivityCollector();
        var first=Frame(1000,(1,dec,1000),(2,enc,2000),(3,gpu,4000),(4,draw,9000));
        Check(a.ParseEngines(first,1000,out var warm)&&warm.Stamp==0&&double.IsNaN(warm.DecodePct),
            "GPU engine warmup does not certify inactivity");
        var second=Frame(2000,(4,draw,17000),(2,enc,502000),(1,dec,2501000),(3,gpu,104000));
        Check(a.ParseEngines(second,2000,out var s)&&s.Decode.SequenceEqual([17])&&s.Encode.SequenceEqual([18])&&
            s.Render.SequenceEqual([20])&&s.Compute.SequenceEqual([19])&&s.DecodePct==25&&s.EncodePct==5&&s.Stamp==2000,
            "GPU engine deltas follow instance identity across reordering and use the 100 ns timer");
        var swap=Frame(3000,(1,enc,5000000),(2,enc,502000),(3,gpu,104500),(4,draw,17000));
        Check(a.ParseEngines(swap,3000,out s)&&s.Encode.Length==0&&s.Decode.Length==0&&s.Compute.Length==0&&s.Render.Length==0,
            "GPU engine instance ID reuse never transfers rates to a new PID or engine");
        Check(a.ParseEngines(Frame(4000,(1,enc,6000000),(6,dec,9000000)),4000,out s)&&
            s.Encode.SequenceEqual([18])&&s.EncodePct==10&&s.Decode.Length==0,
            "New GPU engine needs two matching samples before reporting activity");
        Check(a.ParseEngines(Frame(12000,(1,enc,9000000)),12000,out s)&&s.Stamp==0&&
              a.ParseEngines(Frame(14000,(1,enc,10000000)),13000,out s)&&s.Stamp==0,
            "GPU engine sleep and clock steps reset the baseline");
        Check(!a.ParseEngines(Frame(15000,(1,enc,10)),14000,out _),
            "GPU engine counter reset with no comparable instances falls back to PDH");
        Check(!a.ParseEngines(Frame(15000,(1,enc,10100000),(1,dec,800000)),14000,out _),
            "Ambiguous GPU engine instance IDs fall back to PDH");
        bool rejected=true;
        for(int i=0;i<first.Length;i++)
            rejected&=!a.ParseEngines(first.AsSpan(0,i),1000,out _);
        Check(rejected,"Truncated GPU engine buffers are rejected");
        foreach(int field in new[]{0,4,48,52,56,64,68,72})
        {
            var malformed=first.ToArray();U(malformed,field,int.MaxValue);
            rejected&=!a.ParseEngines(malformed,15000,out _);
        }
        var bad=first.ToArray();
        int itemSize=BinaryPrimitives.ReadInt32LittleEndian(first.AsSpan(72));
        bad.AsSpan(80,itemSize-8).Fill(1);
        rejected&=!a.ParseEngines(bad,15000,out _);
        bad=first.ToArray();U(bad,72+itemSize,4);
        rejected&=!a.ParseEngines(bad,15000,out _);
        Check(rejected,"Invalid GPU engine headers, unterminated names and unexpected counter sizes are rejected");
    }
}
