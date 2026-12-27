using System.Runtime.InteropServices;
namespace Pulse;

// CPU Direct2D on a private WIC bitmap. It uses the normal theme and vector
// layout, not GDI fonts. The HWND owns a redirected, non-layered client area.
// Only pixels produced here ever reach the paint DC.
internal sealed unsafe class BitmapPainter : VectorPainter
{
    [DllImport("ole32.dll")] static extern int CoInitializeEx(nint reserved, int flags);
    [DllImport("ole32.dll")] static extern void CoUninitialize();
    [DllImport("ole32.dll")] static extern int CoCreateInstance(Guid* cls, nint outer, uint flags, Guid* iid, nint* instance);
    [DllImport("d2d1.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int D2D1CreateFactory(int type, Guid* iid, nint options, nint* factory);
    [DllImport("dwrite.dll"), DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    static extern int DWriteCreateFactory(int type, Guid* iid, nint* factory);
    [DllImport("user32.dll")] static extern int RedrawWindow(nint hwnd, nint rect, nint rgn, uint flags);
    [DllImport("user32.dll")] static extern nint BeginPaint(nint hwnd, void* ps);
    [DllImport("user32.dll")] static extern int EndPaint(nint hwnd, void* ps);
    [DllImport("gdi32.dll")] static extern int SetDIBitsToDevice(nint dc, int x, int y, int w, int h, int sx, int sy,
        int first, int lines, void* pixels, int* info, int usage);

    bool initialized, pendingPaint;
    internal long Paints { get; private set; }
    internal bool Compact => height <= HudGeometry.Px(HudGeometry.PillHeight, scale);
    nint wic, d2d, write, bitmap;
    uint* material, pixels;
    protected override nint dwrite => write;

    static nint Retain(nint resource)
    {
        ((delegate* unmanaged[Stdcall]<nint,uint>)V(resource,1))(resource);
        return resource;
    }

    internal BitmapPainter(nint hwnd, BitmapPainter owner = null) : base(hwnd)
    {
        try
        {
            // Opening the drawer must not re-enter driver or font factory
            // creation while the acceleration worker is loading its device.
            // Both painters belong to the same UI thread and COM apartment.
            if (owner != null)
            {
                if (owner.disposed) throw new ObjectDisposedException(nameof(owner));
                wic = Retain(owner.wic);
                d2d = Retain(owner.d2d);
                write = Retain(owner.write);
                return;
            }
            int hr = CoInitializeEx(0, 6);
            initialized = hr >= 0;
            if (!initialized && hr != unchecked((int)0x80010106)) Check(hr, "CoInitializeEx");
            Guid cls = new("cacaf262-9370-4615-a13b-9f5539da4c0a");
            Guid iid = new("ec5ec8a9-c395-4314-9c77-54d7a935ff70");
            nint p = 0;
            Check(CoCreateInstance(&cls, 0, 1, &iid, &p), "WICImagingFactory");
            wic = p;
            iid = new("06152247-6f50-465a-9245-118bfd3b6007");
            Check(D2D1CreateFactory(0, &iid, 0, &p), "D2D1CreateFactory");
            d2d = p;
            iid = new("b859ee5a-d838-4b5b-a2e8-1adc7d93db48");
            Check(DWriteCreateFactory(0, &iid, &p), "DWriteCreateFactory");
            write = p;
        }
        catch { Dispose(); throw; }
    }

    protected override void Resize(int w, int h)
    {
        if (w < 1 || h < 1 || w > 16384 || h > 2048) throw new ArgumentOutOfRangeException(nameof(w));
        ReleaseSurface();
        Guid format = new("6fddc324-4e03-4bfe-b185-3d77768dc910"); // 32bppPBGRA
        nint p = 0;
        Check(((delegate* unmanaged[Stdcall]<nint,int,int,Guid*,uint,nint*,int>)V(wic,17))
            (wic,w,h,&format,2,&p), "IWICImagingFactory.CreateBitmap");
        bitmap = p;
        int* props = stackalloc int[7] { 1, GraphicsDeviceContext.Bgra8, 1, 0, 0, 0, 0 };
        Check(((delegate* unmanaged[Stdcall]<nint,nint,int*,nint*,int>)V(d2d,13))
            (d2d,bitmap,props,&p), "CreateWicBitmapRenderTarget");
        context = p;
        InitBrush();
        width=w; height=h;
        material=(uint*)NativeMemory.Alloc((nuint)(w*h),4);
        pixels=(uint*)NativeMemory.AllocZeroed((nuint)(w*h),4);
        visibility=-1;
    }

    void ReleaseSurface()
    {
        Release(ref brush);
        Release(ref context);
        Release(ref bitmap);
        NativeMemory.Free(pixels); pixels=null;
        NativeMemory.Free(material); material=null;
    }

    public override void Dispose()
    {
        if (disposed) return;
        disposed=true;
        ReleaseSurface();
        FreeText();
        Release(ref write);
        Release(ref d2d);
        Release(ref wic);
        if (initialized) CoUninitialize();
    }

    protected override void RenderMaterial(float cut, float highlight)
    {
        SurfaceMaterial.Bake(material, width, height, scale, theme, opacity, cut, highlight);
        // GDI redirection does not blend alpha with the desktop. Composite
        // against the theme itself, never against black or a screen capture.
        // This also gives the native rounded region a clean antialiased rim.
        uint matte=theme.Base;
        for (int i=0; i<width*height; i++)
        {
            uint px=material[i], inv=255-(px>>24);
            if (inv==0) continue;
            uint r=((matte>>16)*inv+127)/255;
            uint g=(((matte>>8)&255)*inv+127)/255;
            uint b=((matte&255)*inv+127)/255;
            material[i]=0xff000000u|((px&0x00ffffffu)+(r<<16)+(g<<8)+b);
        }
    }

    protected override void RestoreAll() => Restore(0,width);
    protected override void Restore(int x, int end)
    {
        if (x>=end) return;
        nint region=0;
        Check(((delegate* unmanaged[Stdcall]<nint,nint,uint,nint*,int>)V(bitmap,8))
            (bitmap,0,2,&region), "IWICBitmap.Lock");
        try
        {
            byte* output=null;
            uint stride=0, size=0;
            Check(((delegate* unmanaged[Stdcall]<nint,uint*,int>)V(region,4))(region,&stride), "GetStride");
            Check(((delegate* unmanaged[Stdcall]<nint,uint*,byte**,int>)V(region,5))(region,&size,&output), "GetDataPointer");
            if (output==null || stride<width*4 || (ulong)stride*(uint)(height-1)+4u*(uint)width>size)
                throw new InvalidOperationException("Invalid WIC buffer");
            for(int y=0;y<height;y++)
                NativeMemory.Copy(material+y*width+x,output+stride*y+x*4,(nuint)((end-x)*4));
        }
        finally { Release(ref region); }
    }

    protected override void Present(bool painted,float newVisibility)
    {
        if (!painted && visibility==newVisibility) return;
        visibility=newVisibility;
        Check(((delegate* unmanaged[Stdcall]<nint,nint,int,int,uint*,int>)V(bitmap,7))
            (bitmap,0,width*4,width*height*4,pixels), "WICBitmap.CopyPixels");
        if (hwnd==0) return;
        pendingPaint = true;
        Presents++;
    }

    internal void RefreshClient(bool force = false)
    {
        if (!pendingPaint && !force) return;
        pendingPaint = false;
        if (RedrawWindow(hwnd,0,0,0x101)==0) throw new InvalidOperationException("RedrawWindow");
    }

    internal void PaintClient()
    {
        byte* ps=stackalloc byte[80]; // PAINTSTRUCT, Win64
        nint dc=BeginPaint(hwnd,ps);
        try
        {
            if (dc==0 || disposed || pixels==null || visibility<0) return;
            int* info=stackalloc int[10] { 40,width,-height,0x00200001,0,0,0,0,0,0 };
            if (SetDIBitsToDevice(dc,0,0,width,height,0,0,0,height,pixels,info,0)>0) Paints++;
        }
        finally { EndPaint(hwnd,ps); }
    }

    internal void Export(Stream file)
    {
        ValidateExport(file,pixels!=null && visibility>=0);
        WritePixels(file,(byte*)pixels,width*4);
    }
}
