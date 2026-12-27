#nullable enable
using System;
using System.Numerics;

namespace Pulse;

// Same DirectWrite layouts, grayscale glyph rasterization, typography and
// geometry for the D2D CPU bitmap and D2D GPU surface.
internal abstract unsafe class VectorPainter : WidgetPainter
{
    protected VectorPainter(nint hwnd) : base(hwnd) { }
    protected abstract nint dwrite { get; }
    protected nint context, brush;
    protected static nint V(nint p, int slot) => GraphicsDeviceContext.V(p, slot);
    protected static void Check(int hr, string call) => GraphicsDeviceContext.Check(hr, call);
    protected static void Release(ref nint p) => GraphicsDeviceContext.Release(ref p);
    protected static nint Create(nint obj, int slot, string api) => GraphicsDeviceContext.Create(obj, slot, api);
    protected virtual void MarkLost(int hr) { }

    protected void InitBrush()
    {
        ((delegate* unmanaged[Stdcall]<nint, int, void>)V(context, 34))(context, 2);
        Vector4 white = Vector4.One;
        nint p = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, Vector4*, nint, nint*, int>)V(context, 8))(context, &white, 0, &p), "CreateSolidColorBrush");
        brush = p;
    }
    private readonly nint[] formats = new nint[(int)Face.Count];
    private nint tabular;
    private struct Run
    {
        public string? Text;
        public Face Font;
        public int Offset, Length;
        public nint Layout;
        public float Width, Mid;
    }
    private readonly Run[] runs = new Run[MaxSlots * Columns];
    protected override void FreeText()
    {
        Release(ref tabular);
        for (int i = 0; i < runs.Length; i++)
        {
            Release(ref runs[i].Layout);
            runs[i] = default;
        }
        for (int i = 0; i < formats.Length; i++) Release(ref formats[i]);
    }

    private nint Format(Face face)
    {
        if (formats[(int)face] != 0) return formats[(int)face];
        FontSpec(face, out string family, out float size, out int weight);
        nint fmt = 0;
        fixed (char* name = family)
        fixed (char* lang = "zh-CN")
        {
            Check(((delegate* unmanaged[Stdcall]<nint, char*, nint, int, int, int, float, char*, nint*, int>)V(dwrite, 15))
                (dwrite, name, 0, weight, 0, 5, size, lang, &fmt), "CreateTextFormat");
        }
        formats[(int)face] = fmt;
        Check(((delegate* unmanaged[Stdcall]<nint, int, int>)V(fmt, 5))(fmt, 1), "SetWordWrapping");
        return fmt;
    }

    protected override float Measure(int column, string text, Face face, int offset = 0, int length = -1)
    {
        ref Run r = ref runs[firstRun + column];
        if (r.Text == text && r.Font == face && r.Offset == offset && r.Length == length) return r.Width;
        Release(ref r.Layout);
        r = default;
        if (string.IsNullOrEmpty(text)) return 0;
        int count = Math.Min(256, length < 0 ? text.Length - offset : length);
        if (count <= 0 || offset < 0 || offset > text.Length - count) return 0;
        nint fmt = Format(face), layout = 0;
        fixed (char* chars = text)
        {
            Check(((delegate* unmanaged[Stdcall]<nint, char*, int, nint, float, float, nint*, int>)V(dwrite, 18))
                (dwrite, chars + offset, count, fmt, 4096f, 64f, &layout), "CreateTextLayout");
        }
        r.Layout = layout;
        if (face is Face.Value or Face.Compact or Face.Pill or Face.Big)
        {
            if (tabular == 0)
            {
                tabular = Create(dwrite, 16, "CreateTypography");
                // DWRITE_FONT_FEATURE { 'tnum', 1 }, passed by value in the x64 ABI.
                Check(((delegate* unmanaged[Stdcall]<nint, ulong, int>)V(tabular, 3))
                    (tabular, 0x000000016D756E74UL), "AddFontFeature");
            }
            Check(((delegate* unmanaged[Stdcall]<nint, nint, ulong, int>)V(layout, 40))
                (layout, tabular, (ulong)count << 32), "SetTypography");
        }
        float* metrics = stackalloc float[9];
        Check(((delegate* unmanaged[Stdcall]<nint, float*, int>)V(layout, 60))(layout, metrics), "GetMetrics");
        r.Text = text;
        r.Offset = offset; r.Length = length;
        r.Font = face;
        r.Width = metrics[2];
        r.Mid = metrics[1] + metrics[4] * .5f;
        // Center on actual ink. This keeps mixed CJK, condensed numbers and small units aligned.
        float* overhang = stackalloc float[4];
        if (((delegate* unmanaged[Stdcall]<nint, float*, int>)V(layout, 61))(layout, overhang) >= 0)
        {
            float mid = (64f + overhang[3] - overhang[1]) * .5f;
            if (mid > 2 && mid < 27) r.Mid = mid;
        }
        return r.Width;
    }

    private static ulong Point(float x, float y) =>
        BitConverter.SingleToUInt32Bits(x) | ((ulong)BitConverter.SingleToUInt32Bits(y) << 32);

    private void Paint(uint c, float a)
    {
        Vector4 color = Rgba(c, a * contentAlpha);
        ((delegate* unmanaged[Stdcall]<nint, Vector4*, void>)V(brush, 8))(brush, &color);
    }

    protected override void Text(int column, float left, float mid, float widthLimit, uint color, int align = 0)
    {
        ref Run r = ref runs[firstRun + column];
        if (r.Layout == 0 || r.Width <= 0 || widthLimit <= 2) return;
        float x = left + MathF.Max(0, widthLimit - r.Width) * align * .5f;
        float y = mid - r.Mid;
        x = MathF.Round(x * scale) / scale;
        y = MathF.Round(y * scale) / scale;
        // A text run always uses the font's native aspect ratio. Fit() chooses
        // semantic abbreviations and ellipsizes long labels before this call.
        bool clip = r.Width > widthLimit + .1f;
        if (clip) Clip((int)MathF.Floor(left * scale), (int)MathF.Ceiling((left + widthLimit) * scale));
        if (opacity < .52f && !isLight)
        {
            Paint(0x000710, .88f);
            ((delegate* unmanaged[Stdcall]<nint, ulong, nint, nint, int, void>)V(context, 28))
                (context, Point(x, y + 1 / scale), r.Layout, brush, 0);
        }
        Paint(color, 1);
        ((delegate* unmanaged[Stdcall]<nint, ulong, nint, nint, int, void>)V(context, 28))
            (context, Point(x, y), r.Layout, brush, 0);
        if (clip) Unclip();
    }

    protected override void Line(float x, float y, float u, float v, uint c, float stroke = 1, float a = 1)
    {
        Paint(c, a);
        ((delegate* unmanaged[Stdcall]<nint, ulong, ulong, nint, float, nint, void>)V(context, 15))
            (context, Point(x, y), Point(u, v), brush, stroke, 0);
    }

    protected override void Box(float x, float y, float w, float h, uint c, float a = 1, float radius = 0)
    {
        if (w <= 0 || h <= 0) return;
        float* rect = stackalloc float[6] { x, y, x + w, y + h, radius, radius };
        Paint(c, a);
        ((delegate* unmanaged[Stdcall]<nint, float*, nint, void>)V(context, radius > 0 ? 19 : 17))(context, rect, brush);
    }

    protected override void Dot(float x, float y, float r, uint c, float a = 1)
    {
        float* ellipse = stackalloc float[4] { x, y, r, r };
        Paint(c, a);
        ((delegate* unmanaged[Stdcall]<nint, float*, nint, void>)V(context, 21))(context, ellipse, brush);
    }

    protected override void Begin()
    {
        ((delegate* unmanaged[Stdcall]<nint, void>)V(context, 48))(context);
        ((delegate* unmanaged[Stdcall]<nint, float, float, void>)V(context, 51))(context, 96 * scale, 96 * scale);
    }

    protected override void Clip(int left, int right)
    {
        float* rect = stackalloc float[4] { left / scale, 0, right / scale, height / scale };
        ((delegate* unmanaged[Stdcall]<nint, float*, int, void>)V(context, 45))(context, rect, 1);
    }

    protected override void Unclip() => ((delegate* unmanaged[Stdcall]<nint, void>)V(context, 46))(context);

    protected override void End()
    {
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint, nint, int>)V(context, 49))(context, 0, 0);
        if (hr < 0)
        {
            if (GraphicsDeviceContext.IsDeviceLostHr(hr)) MarkLost(hr);
            Check(hr, "EndDraw");
        }
    }
}
