using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Pulse;

// One owner per writer loop. The JSON goes immediately after the existing
// five-byte prefix. Do not reuse the storage before the pipe write completes.
internal sealed class DesktopPacket : IDisposable
{
    internal const int MaxLength=256*1024;
    const int Prefix=5,Initial=16384;
    readonly MemoryStream bytes=new(Initial);
    Utf8JsonWriter json;
    internal DesktopPacket()=>json=new(bytes);
    internal int Length=>(int)bytes.Length-Prefix;
    internal ReadOnlySpan<byte> Body=>bytes.GetBuffer().AsSpan(Prefix,Length);

    void Begin()
    {
        // A single oversized history must not leave permanent scratch buffers.
        if(bytes.Capacity>MaxLength+Prefix)
        {
            json.Dispose();
            bytes.SetLength(0);
            bytes.Capacity=Initial;
            json=new(bytes);
        }
        bytes.SetLength(Prefix);
        bytes.Position=Prefix;
    }

    internal void Encode<T>(T value,JsonTypeInfo<T> type)
    {
        Begin();
        json.Reset();
        JsonSerializer.Serialize(json,value,type);
        json.Flush();
    }

    internal ReadOnlyMemory<byte> Frame(byte kind,ReadOnlySpan<byte> body)
    {
        if(body.Length>MaxLength)throw new InvalidDataException("界面消息过长");
        Begin();
        bytes.Write(body);
        return Frame(kind);
    }

    internal ReadOnlyMemory<byte> Frame(byte kind)
    {
        int n=Length;
        if((uint)n>MaxLength)throw new InvalidDataException("界面消息过长");
        var packet=bytes.GetBuffer();
        packet[0]=kind;
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(1),n);
        return packet.AsMemory(0,Prefix+n);
    }

    public void Dispose(){json.Dispose();bytes.Dispose();}
}
