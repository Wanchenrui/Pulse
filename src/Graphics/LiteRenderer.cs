using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Pulse;

// Layered-window tier. The only two DCs are private memory DCs. Never acquires
// a screen DC, loads Direct3D, calls a screen capture API or keeps a desktop copy.
// The 32-bit top-down section is retained until the window dimensions change.
internal sealed unsafe class LiteRenderer : WidgetPainter
{
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint dc,int* bmi,uint usage,void** data,nint section,uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc,nint obj);
    [DllImport("gdi32.dll")] private static extern int DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern int DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern uint SetTextColor(nint dc,uint color);
    [DllImport("gdi32.dll")] private static extern uint SetBkColor(nint dc,uint color);
    [DllImport("gdi32.dll")] private static extern int GdiFlush();
    [DllImport("gdi32.dll",ExactSpelling=true)]
    private static extern nint CreateFontW(int height,int width,int angle,int orientation,int weight,uint italic,
        uint underline,uint strikeout,uint charset,uint output,uint clip,uint quality,uint flags,char* name);
    [DllImport("gdi32.dll",ExactSpelling=true)]
    private static extern int GetTextExtentPoint32W(nint dc,char* text,int count,int* size);
    [DllImport("gdi32.dll",ExactSpelling=true)]
    private static extern int ExtTextOutW(nint dc,int x,int y,uint options,int* rect,char* text,uint count,nint advances);
    [DllImport("user32.dll",SetLastError=true)]
    private static extern int UpdateLayeredWindow(nint window,nint dst,nint position,int* size,nint source,
        int* origin,uint key,uint* blend,uint flags);

    private struct Section
    {
        public nint Dc, Bitmap, Original;
        public uint* Pixels;
        public void Create(int w,int h)
        {
            Dc = CreateCompatibleDC(0);
            if (Dc==0) throw new InvalidOperationException("CreateCompatibleDC");
            int* header = stackalloc int[10] { 40,w,-h,0x00200001,0,0,0,0,0,0 };
            void* p = null;
            Bitmap = CreateDIBSection(Dc,header,0,&p,0,0);
            if (Bitmap==0 || p==null) throw new InvalidOperationException("CreateDIBSection");
            Original = SelectObject(Dc,Bitmap);
            if (Original==0 || Original==-1) throw new InvalidOperationException("SelectObject(bitmap)");
            Pixels = (uint*)p;
        }
        public void Free()
        {
            if (Dc!=0 && Original!=0 && Original!=-1) SelectObject(Dc,Original);
            if (Bitmap!=0) DeleteObject(Bitmap);
            if (Dc!=0) DeleteDC(Dc);
            this = default;
        }
    }

    private struct Glyph
    {
        public LabelKey Text;
        public Face Font;
        public byte* Coverage;
        public int Width, Height, Capacity;
    }

    private Section target, mask;
    private uint* background;
    private const int MaskWidth=1024, MaskHeight=160;
    private readonly nint[] fonts = new nint[(int)Face.Count];
    private readonly Glyph[] glyphs = new Glyph[MaxSlots*Columns];
    private int clipL, clipR;
    private float fontScale;

    public LiteRenderer(nint hwnd) : base(hwnd)
    {
        try
        {
            mask.Create(MaskWidth,MaskHeight);
            SetTextColor(mask.Dc,0xFFFFFF);
            SetBkColor(mask.Dc,0);
        }
        catch { Dispose(); throw; }
    }

    public static void WriteBmp(BarFrame frame,string path)
    {
        if (frame.Backdrop!=0) throw new ArgumentException("预览不允许写入桌面采样",nameof(frame));
        using var preview = new LiteRenderer(0);
        preview.Draw(frame);
        using var file=System.IO.File.Create(path);
        preview.Export(file);
    }

    internal void Export(System.IO.Stream file)
    {
        ValidateExport(file,target.Pixels!=null && target.Bitmap!=0 && target.Dc!=0 && background!=null);
        WritePixels(file,(byte*)target.Pixels,4*width);
    }

    // Deterministic readback for the built-in off-screen test only.
    internal ulong CheckPixels(int left,int right)
    {
        if (hwnd!=0 || disposed || left<0 || right>width || left>=right) throw new InvalidOperationException();
        ulong hash=14695981039346656037ul;
        for (int y=0;y<height;y++) for (int x=left;x<right;x++)
        {
            uint c=target.Pixels[y*width+x], a=c>>24;
            if ((c&255)>a || ((c>>8)&255)>a || ((c>>16)&255)>a)
                throw new InvalidOperationException("预乘透明度无效");
            hash=unchecked((hash^c)*1099511628211ul);
        }
        return hash;
    }

    protected override void Resize(int w,int h)
    {
        if (w<1 || h<1 || w>16384 || h>2048) throw new ArgumentOutOfRangeException(nameof(w));
        target.Free();
        NativeMemory.Free(background); background = null;
        target.Create(w,h);
        background = (uint*)NativeMemory.Alloc((nuint)(4*w*h));
        width=w; height=h;
        clipL=0; clipR=w;
        visibility=-1;
    }

    public override void Dispose()
    {
        if (disposed) return;
        disposed=true;
        FreeText(); mask.Free(); target.Free();
        NativeMemory.Free(background); background=null;
    }

    protected override void FreeText()
    {
        for (int i=0;i<fonts.Length;i++)
        {
            if (fonts[i]!=0) DeleteObject(fonts[i]);
            fonts[i]=0;
        }
        for (int i=0;i<glyphs.Length;i++)
        {
            NativeMemory.Free(glyphs[i].Coverage);
            glyphs[i]=default;
        }
    }

    private nint SelectFont(Face face)
    {
        ref nint font = ref fonts[(int)face];
        if (font==0)
        {
            FontSpec(face,out string name,out float size,out int weight);
            fixed (char* family=name)
            {
                int px=Math.Max(1,(int)MathF.Round(size*scale));
                font=CreateFontW(-px,0,0,0,weight,0,0,0,1,0,0,4,0,family);
            }
            if (font==0) throw new InvalidOperationException("CreateFontW");
        }
        nint prior=SelectObject(mask.Dc,font);
        if (prior==0 || prior==-1) throw new InvalidOperationException("SelectObject(font)");
        return prior;
    }

    protected override float Measure(int column,ReadOnlySpan<char> text,Face face)
    {
        ref Glyph run=ref glyphs[firstRun+column];
        if (run.Font==face && run.Text.Matches(text)) return run.Width/scale;
        run.Text=default; run.Width=run.Height=0;
        if (text.IsEmpty) return 0;
        nint previousFont=SelectFont(face);
        int w,h;
        try
        {
            fixed (char* chars=text)
            {
                int count=Math.Min(256,text.Length);
                int* size=stackalloc int[2];
                if (GetTextExtentPoint32W(mask.Dc,chars,count,size)==0) return 0;
                w=Math.Clamp(size[0]+4,1,MaskWidth);
                h=Math.Clamp(size[1]+2,1,MaskHeight);
                int* rect=stackalloc int[4] { 0,0,w,h };
                if (ExtTextOutW(mask.Dc,1,1,6,rect,chars,(uint)count,0)==0 || GdiFlush()==0) return 0;
            }
        }
        finally { SelectObject(mask.Dc,previousFont); }

        int l=w, r=-1, t=h, b=-1;
        for (int y=0;y<h;y++)
        {
            uint* row=mask.Pixels+y*MaskWidth;
            for (int x=0;x<w;x++) if ((row[x]&0xffffff)!=0)
            {
                l=Math.Min(x,l); r=Math.Max(x,r); t=Math.Min(y,t); b=Math.Max(y,b);
            }
        }
        if (l>r || t>b) return 0;
        w=r-l+1; h=b-t+1;
        if (w*h>run.Capacity)
        {
            int newSize=(int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(256,w*h));
            byte* p=(byte*)NativeMemory.Alloc((nuint)newSize);
            NativeMemory.Free(run.Coverage); run.Coverage=p; run.Capacity=newSize;
        }
        for (int y=0;y<h;y++)
        {
            uint* src=mask.Pixels+(t+y)*MaskWidth+l;
            byte* outRow=run.Coverage+y*w;
            for (int x=0;x<w;x++) outRow[x]=(byte)(src[x]>>8);
        }
        run.Width=w; run.Height=h; run.Text.Remember(text); run.Font=face;
        return w/scale;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Over(uint dst,uint src,int alpha)
    {
        if (alpha>=255) return src|0xff000000u;
        if (alpha<=0) return dst;
        uint k=(uint)alpha, inv=255-k;
        // Packed lanes are isolated by a byte. Exact division by 255 with rounding.
        uint rb=(dst&0x00ff00ffu)*inv+(src&0x00ff00ffu)*k+0x00800080u;
        uint ag=((dst>>8)&0x00ff00ffu)*inv+(((src>>8)&255u)|0x00ff0000u)*k+0x00800080u;
        rb+= (rb>>8)&0x00ff00ffu; ag+=(ag>>8)&0x00ff00ffu;
        return ((rb>>8)&0x00ff00ffu)|(ag&0xff00ff00u);
    }

    protected override void Text(int column,float left,float mid,float widthLimit,uint color,int align=0)
    {
        ref Glyph run=ref glyphs[firstRun+column];
        if (run.Width==0 || widthLimit<=2) return;
        int w=Math.Min(run.Width,(int)MathF.Round(widthLimit*scale));
        if (w<1) return;
        int x0=(int)MathF.Round(left*scale+(widthLimit*scale-w)*align*.5f);
        int y0=(int)MathF.Round(mid*scale-run.Height*.5f);
        int first=Math.Max(0,clipL-x0), end=Math.Min(w,clipR-x0);
        if (first>=end) return;
        bool shadow=opacity<.54f;
        for (int y=Math.Max(0,-y0);y<Math.Min(run.Height,height-y0);y++)
        {
            byte* src=run.Coverage+y*run.Width;
            uint* dst=target.Pixels+(y+y0)*width+x0;
            for (int x=first;x<end;x++)
            {
                int a=src[x];
                if (a<=0) continue;
                if (shadow && y+y0<height-1) dst[x+width]=Over(dst[x+width],0x000710,a*7/8);
                dst[x]=Over(dst[x],color,a);
            }
        }
    }

    protected override void Begin()
    {
        clipL=0; clipR=width;
        if (fontScale!=scale) { FreeText(); fontScale=scale; }
    }
    protected override void End() { }
    protected override void Clip(int left,int right) { clipL=left; clipR=right; }
    protected override void Unclip() { clipL=0; clipR=width; }

    protected override void Restore(int x,int end)
    {
        if (end<=x) return;
        nuint bytes=(nuint)((end-x)*4);
        for (int y=0;y<height;y++)
        {
            int offset=y*width+x;
            NativeMemory.Copy(background+offset,target.Pixels+offset,bytes);
        }
    }
    protected override void RestoreAll() => NativeMemory.Copy(background,target.Pixels,(nuint)(width*height*4));

    protected override void Present(bool painted,float newVisibility)
    {
        if (!painted && visibility==newVisibility) return;
        visibility=newVisibility;
        if (hwnd==0) return;
        CopyCurrentFrame(hwnd);
        Presents++;
    }

    // Used once to retain the already-rendered foreground pixels while the
    // window changes back to its non-layered style. No desktop readback.
    internal void CopyCurrentFrame(nint destination)
    {
        if(disposed || destination==0 || target.Dc==0) throw new InvalidOperationException();
        int* size=stackalloc int[2] { width,height };
        int* origin=stackalloc int[2] { 0,0 };
        uint blend=0x01000000u|((uint)MathF.Round(255*visibility)<<16);
        if (UpdateLayeredWindow(destination,0,0,size,target.Dc,origin,0,&blend,2)==0)
            throw new InvalidOperationException($"UpdateLayeredWindow ({Marshal.GetLastWin32Error()})");
    }

    protected override void Line(float x,float y,float u,float v,uint c,float stroke=1,float a=1)
    {
        x*=scale;y*=scale;u*=scale;v*=scale;
        float extent=stroke*scale*.5f+.5f;
        int x0=Math.Max(clipL,(int)MathF.Floor(MathF.Min(x,u)-extent));
        int x1=Math.Min(clipR,(int)MathF.Ceiling(MathF.Max(x,u)+extent));
        int y0=Math.Max(0,(int)MathF.Floor(MathF.Min(y,v)-extent));
        int y1=Math.Min(height,(int)MathF.Ceiling(MathF.Max(y,v)+extent));
        float dx=u-x,dy=v-y,inv=1/MathF.Max(.0001f,dx*dx+dy*dy);
        for (int j=y0;j<y1;j++)
        {
            uint* row=target.Pixels+j*width;
            for (int i=x0;i<x1;i++)
            {
                float px=i+.5f-x, py=j+.5f-y;
                float t=Math.Clamp((px*dx+py*dy)*inv,0,1);
                px-=t*dx; py-=t*dy;
                float f=extent-MathF.Sqrt(px*px+py*py);
                if (f>0) row[i]=Over(row[i],c,(int)(255*a*MathF.Min(1,f)+.5f));
            }
        }
    }

    protected override void Dot(float x,float y,float r,uint c,float a=1) => Line(x,y,x,y,c,r*2,a);
    protected override void Box(float x,float y,float w,float h,uint c,float a=1,float radius=0)
    {
        if (w<=0 || h<=0) return;
        x*=scale; y*=scale; w*=scale; h*=scale;
        float r=MathF.Max(0,MathF.Min(radius*scale,MathF.Min(w,h)*.5f));
        int l=Math.Max(clipL,(int)MathF.Floor(x)), end=Math.Min(clipR,(int)MathF.Ceiling(x+w));
        int top=Math.Max(0,(int)MathF.Floor(y)), bottom=Math.Min(height,(int)MathF.Ceiling(y+h));
        // Every fully covered column between the two corner arcs has the
        // same coverage on a scanline. Keep both antialiased edges per pixel.
        int first=Math.Max(l,(int)MathF.Ceiling(x+r)), stop=Math.Min(end,(int)MathF.Floor(x+w-r));
        for (int j=top;j<bottom;j++)
        {
            uint* row=target.Pixels+j*width;
            float b=MathF.Max(0,MathF.Min(1,MathF.Min(j+1-y,y+h-j)));
            float py=MathF.Max(0,r-MathF.Min(j+.5f-y,y+h-j-.5f));
            for (int i=l,next;i<end;i=next)
            {
                float f=b*MathF.Max(0,MathF.Min(1,MathF.Min(i+1-x,x+w-i)));
                if (r>0 && py>0)
                {
                    float px=MathF.Max(0,r-MathF.Min(i+.5f-x,x+w-i-.5f));
                    f=MathF.Min(f,r+.5f-MathF.Sqrt(px*px+py*py));
                }
                next=i==first && stop>i ? stop : i+1;
                if (f>0)
                {
                    int alpha=(int)(255*a*f+.5f);
                    for (int k=i;k<next;k++) row[k]=Over(row[k],c,alpha);
                }
            }
        }
    }

    protected override void RenderMaterial(float cut,float highlight) =>
        SurfaceMaterial.Bake(background, width, height, scale, theme, opacity, cut, highlight);
}
