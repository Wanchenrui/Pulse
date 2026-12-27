using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Pulse;

internal sealed unsafe partial class Renderer
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MappedTexture { public byte* Data; public int Pitch, SlicePitch; }

    // Off-screen target, same static material and DirectWrite layouts. The preview path never
    // reads a user window or accepts desktop pixels. BMP stores a neutral dark matte.
    public static void WriteBmp(BarFrame frame, string path)
    {
        if (frame.Backdrop != 0) throw new ArgumentException("预览不允许写入桌面采样",nameof(frame));
        using var preview = new Renderer(0);
        preview.Draw(frame);
        using var file=File.Create(path);
        preview.Export(file);
    }

    internal void Export(Stream file)
    {
        // Validate before staging, copying or mapping any native texture.
        ValidateExport(file,canvas!=0 && immediate!=0 && d3d!=0);
        nint stage = Texture(width,height,Bgra8,0,true);
        try
        {
            Copy(stage,canvas);
            MappedTexture map = default;
            Check(((delegate* unmanaged[Stdcall]<nint,nint,int,int,int,MappedTexture*,int>)V(immediate,14))
                (immediate,stage,0,1,0,&map),"Map");
            try
            {
                WritePixels(file,map.Data,map.Pitch);
            }
            finally { ((delegate* unmanaged[Stdcall]<nint,nint,int,void>)V(immediate,15))(immediate,stage,0); }
        }
        finally { Release(ref stage); }
    }
}

internal abstract partial class WidgetPainter
{
    protected void ValidateExport(Stream file, bool ready)
    {
        if (disposed) throw new ObjectDisposedException(nameof(WidgetPainter));
        if (hwnd!=0) throw new InvalidOperationException("仅允许离屏预览");
        if (!ready || drawing || !validFrame || width<=0 || height<=0)
            throw new InvalidOperationException("尚无完整预览帧");
        ArgumentNullException.ThrowIfNull(file);
        if (!file.CanWrite) throw new ArgumentException("需要可写的预览流",nameof(file));
    }

    protected unsafe void WritePixels(Stream file, byte* data, int pitch)
    {
        if (hwnd!=0 || disposed || data==null || pitch<4*width)
            throw new InvalidOperationException("离屏预览缓冲区无效");
        using var bmp = new BinaryWriter(file,System.Text.Encoding.UTF8,true);
        int size = 4*width*height;
        bmp.Write((ushort)0x4d42); bmp.Write(54+size); bmp.Write(0); bmp.Write(54);
        bmp.Write(40); bmp.Write(width); bmp.Write(-height);
        bmp.Write((ushort)1); bmp.Write((ushort)32); bmp.Write(0); bmp.Write(size);
        bmp.Write(3780); bmp.Write(3780); bmp.Write(0); bmp.Write(0);
        Span<byte> row = new byte[4*width];
        for (int y=0; y<height; y++)
        {
            byte* src = data + y*pitch;
            for (int i=0; i<row.Length; i+=4)
            {
                int inv = 255-src[i+3];
                row[i]=(byte)Math.Min(255,src[i]+inv*46/255);
                row[i+1]=(byte)Math.Min(255,src[i+1]+inv*33/255);
                row[i+2]=(byte)Math.Min(255,src[i+2]+inv*28/255);
                row[i+3]=255;
            }
            bmp.Write(row);
        }
    }
}
