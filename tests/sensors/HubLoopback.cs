using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Pulse;

internal static partial class Checks
{
    private static void ServeHub(TcpListener listener, ManualResetEventSlim completed, bool stall)
    {
        var clock=Stopwatch.StartNew();
        while(!listener.Pending() && clock.ElapsedMilliseconds<3500 && !completed.IsSet) Thread.Sleep(5);
        if(!listener.Pending()) throw new InvalidOperationException("No G HUB connection");
        using var client=listener.AcceptTcpClient();
        client.ReceiveTimeout=1500;
        client.SendTimeout=1500;
        using var stream=client.GetStream();
        using var reader=new StreamReader(stream,Encoding.ASCII,false,512,true);
        string key=null;
        for(int i=0;i<64;i++)
        {
            var line=reader.ReadLine();
            if(string.IsNullOrEmpty(line)) break;
            if(line.StartsWith("Sec-WebSocket-Key:",StringComparison.OrdinalIgnoreCase))
                key=line[(line.IndexOf(':')+1)..].Trim();
        }
        if(key==null) throw new InvalidOperationException("Missing WebSocket handshake key");
        string accept=Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key+"258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        stream.Write(Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"+
            "Sec-WebSocket-Accept: "+accept+"\r\nSec-WebSocket-Protocol: json\r\n\r\n"));
        if(stream.ReadByte()!=0x81) throw new InvalidOperationException("G HUB client did not issue a text query");
        if(!stall)
        {
            // Unsolicited greeting and fragmented response, like an agent splitting a large device list.
            stream.Write(new byte[]{0x81,2,(byte)'{',(byte)'}'});
            byte[] body="""{"path":"/devices/list","result":{"code":"SUCCESS"},"payload":{"deviceInfos":[]}}"""u8.ToArray();
            stream.Write(new byte[]{0x01,10});
            stream.Write(body,0,10);
            stream.Write(new byte[]{0x80,(byte)(body.Length-10)});
            stream.Write(body,10,body.Length-10);
        }
        completed.Wait(2600);
    }

    private static void HubLoopback()
    {
        var hub=new GHubCollector();
        var devices=new Peripheral[4];
        foreach(bool stall in new[]{true,false})
        {
            using var listener=new TcpListener(IPAddress.Loopback,0);
            listener.Start();
            using var completed=new ManualResetEventSlim(false);
            Exception failure=null;
            var server=new Thread(()=>
            {
                try { ServeHub(listener,completed,stall); }
                catch(Exception error){failure=error;}
            }) {IsBackground=true};
            server.Start();
            int result;
            var timer=Stopwatch.StartNew();
            try { result=hub.TestLoopback((ushort)((IPEndPoint)listener.LocalEndpoint).Port,stall?450:1500,devices); }
            finally {timer.Stop();completed.Set();server.Join(4000);}
            if(failure!=null) throw failure;
            if(stall)
                Check(result<0 && timer.ElapsedMilliseconds is >=300 and <1650,
                    $"A silent local agent is cancelled within the G HUB budget ({timer.ElapsedMilliseconds} ms)");
            else
                Check(result==0,"The same G HUB collector reconnects and reads a fragmented response");
        }
    }
}
