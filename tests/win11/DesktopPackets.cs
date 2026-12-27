using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
namespace Pulse;

internal static partial class Regression
{
    static void DesktopPackets()
    {
        using var buffer=new DesktopPacket();
        bool Same<T>(byte kind,T value,JsonTypeInfo<T> type)
        {
            var direct=JsonSerializer.SerializeToUtf8Bytes(value,type);
            buffer.Encode(value,type);
            if(!buffer.Body.SequenceEqual(direct))return false;
            var packet=buffer.Frame(kind).Span;
            return packet.Length==5+direct.Length && packet[0]==kind &&
                BinaryPrimitives.ReadInt32LittleEndian(packet[1..])==direct.Length && packet[5..].SequenceEqual(direct);
        }

        var sample=new PulseSnapshot{Tick=3,Value=new Sample{MediaFps=23.9777,VideoEvidence="播放中",CpuTemp=double.NaN},
            Hidden=[1,2],Warning="采样中",Epoch=32,Chain=1,MediaChain=2};
        Test("桌面通信","共享区快照逐字节兼容",Same(2,sample,Json.Default.PulseSnapshot)&&
            buffer.Length<=SharedTelemetry.MaxSnapshot,$"{buffer.Length} 字节");
        sample.Warning=new string('x',SharedTelemetry.MaxSnapshot+1);
        Test("桌面通信","扩容后保留管道前缀和全部快照内容",Same(2,sample,Json.Default.PulseSnapshot)&&
            buffer.Length>SharedTelemetry.MaxSnapshot,$"{buffer.Length} 字节");
        bool types=Same(7,new HudReport{Status="Visible=True\nSamples=31",ObservedSample=31},Json.Default.HudReport) &&
            Same(6,new Settings(),Json.Default.Settings) &&
            Same(3,new[]{new HardwareEvent{Id=17,Source="模拟事件"}},Json.Default.HardwareEventArray);
        Test("桌面通信","报告、配置和事件复用后仍保持原编码",types,"依次切换三种消息");
        var entry=new DecisionTrace{Rule="USER_CONTEXT",Evidence=[new string('车',2100)],Result="反馈"};
        var entries=Enumerable.Repeat(entry,32).ToArray();
        buffer.Encode(entries,Json.Default.DecisionTraceArray);
        bool oversized=false;
        try { _=buffer.Frame(4); } catch(InvalidDataException) { oversized=true; }
        Test("桌面通信","长记录可截短重试，保留最新反馈",oversized&&Same(4,entries[..16],Json.Default.DecisionTraceArray),
            $"{buffer.Length} 字节");
        bool shortPacket=buffer.Frame(8,[41,42]).Span.SequenceEqual(new byte[]{8,2,0,0,0,41,42}) &&
            buffer.Frame(1,default).Span.SequenceEqual(new byte[]{1,0,0,0,0});
        Test("桌面通信","缩短消息没有上次的尾部",shortPacket,"原始命令和空通知");

        using var log=new BrainAudit(Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"))){Logging=false};
        bool initial=log.History().Length==0;
        for(int i=0;i<100;i++)log.Add("ONE","记录","",false,[]);
        var first=log.History();
        bool unchanged=first.Length==100&&log.History(first[0]).Length==0;
        for(int i=0;i<100;i++)log.Add("TWO","记录","",false,[]);
        var wrapped=log.History(first[0]);
        Test("桌面通信","审计未变化跳过复制，环形回绕后发送新记录",
            initial&&unchanged&&wrapped.Length==100&&wrapped.All(x=>x.Rule=="TWO")&&
            first.All(x=>x.Rule=="ONE")&&log.History(wrapped[0]).Length==0,"两批各 100 条");
    }
}
