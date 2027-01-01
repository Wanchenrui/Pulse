using System;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Pulse;

internal abstract partial class WidgetPainter : IDisposable
{
    protected static Vector4 Rgba(uint c, float a = 1) =>
        new(((c >> 16) & 255) / 255f, ((c >> 8) & 255) / 255f, (c & 255) / 255f, a);

    protected enum Face : int { Heading, Caption, Value, Compact, Unit, Detail, Body, Title, Big, Pill, Narrow, PillSmall, PillTiny, PillUnit, Count }
    protected ThemeManifest theme = new(0);
    protected int firstRun;
    protected float opacity = 1;
    protected bool isLight;
    protected uint ink, secondary, rail, accent, critical;
    protected float contentAlpha = 1;

    protected const int Columns = 9, MaxSlots = 32;
    protected int width, height;
    protected float scale, visibility = -1;
    protected bool disposed;
    protected readonly nint hwnd;
    internal long Presents { get; private protected set; }
    internal long Commits { get; private protected set; }
    internal long Backpressure { get; private protected set; }
    internal long MaterialBuilds { get; private set; }

    protected void FontSpec(Face face, out string family, out float size, out int weight)
    {
        family = face switch
        {
            Face.Value or Face.Compact or Face.Pill or Face.PillSmall or Face.PillTiny or Face.Big => theme.Number,
            Face.Unit or Face.Caption or Face.PillUnit => theme.Unit,
            _ => theme.Heading
        };
        size = face switch
        {
            Face.Heading => 11.5f, Face.Caption => 12f,
            Face.Value => 18f, Face.Compact => 14.5f,
            Face.Unit => 11.5f, Face.Detail => 11.5f, Face.Body => 13f,
            Face.Title => 14f, Face.Big => 23f, Face.Pill => 15f, Face.PillSmall => 12f,
            Face.Narrow or Face.PillTiny => 10.5f, Face.PillUnit => 10f,
            _ => 12f
        };
        weight = face switch
        {
            Face.Detail or Face.Body or Face.Unit => 400,
            Face.Title => 600,
            _ => 500
        };
    }

    protected WidgetPainter(nint window) { hwnd = window; }
    public abstract void Dispose();
    // Keep short labels by value. Drawer scrubbing formats each changing
    // number and timestamp on the stack. Never retain pointers into it, or
    // use a lossy hash to decide if an old CPU/GPU reading can be reused.
    protected struct LabelKey
    {
        [InlineArray(48)] private struct Buffer { private char first; }
        private Buffer chars;
        private int length;
        public bool Matches(ReadOnlySpan<char> value) =>
            length > 0 && length == value.Length && value.SequenceEqual(chars[..length]);
        public void Remember(ReadOnlySpan<char> value)
        {
            // Longer labels are measured in full, but are not cached.
            length = value.TryCopyTo(chars) ? value.Length : 0;
        }
    }
    protected abstract float Measure(int column, ReadOnlySpan<char> text, Face face);
    protected abstract void Text(int column, float left, float mid, float widthLimit, uint color, int align = 0);
    protected abstract void Line(float x, float y, float u, float v, uint c, float stroke = 1, float a = 1);
    protected abstract void Box(float x, float y, float w, float h, uint c, float a = 1, float radius = 0);
    protected abstract void Dot(float x, float y, float r, uint c, float a = 1);
    protected abstract void Begin();
    protected abstract void Clip(int left, int right);
    protected abstract void Unclip();
    protected abstract void End();
    protected abstract void FreeText();
    protected abstract void Resize(int w, int h);
    protected abstract void RenderMaterial(float cut, float highlight);
    protected abstract void Present(bool painted, float newVisibility);
    protected abstract void Restore(int x, int end);
    protected abstract void RestoreAll();

    private readonly ThemeStore themes = new();
    private readonly CellState[] previous = new CellState[MaxSlots];
    private int lastCount = -1, lastMode = -1, lastSeverity = -1;
    private float lastRadius = -1, lastHighlight = -1, lastOpacity = -1, lastScale = -1;
    private bool drawing, validFrame;
    private bool lastHover, lastBottom;
    private string lastCapLabel = "", lastCapValue = "", lastCapSub = "", lastCapUnit = "";
    private PillReading lastPillLeft, lastPillRight;

    private struct CellState
    {
        public int X, Width, Percent, Severity;
        public bool Hover, Selected, IsGuard;
        public byte Channel;
        public ulong Chart;
        public string Label, Value, Unit, Sub, Style, CompactLabel;
        public bool Changed(BarSlot slot)
        {
            int percent = Quantize(slot.Percent);
            ulong chart = 0;
            if (slot.Style == "spark")
            {
                int count = HistoryCount(slot);
                for (int i = 0; i < count; i++)
                    chart = unchecked((chart ^ (uint)(Quantize(slot.History[i]) + 2)) * 1099511628211ul);
            }
            if (X == slot.X && Width == slot.Width && Percent == percent && Severity == slot.Severity &&
                Hover == slot.Hover && Selected == slot.Selected && IsGuard == slot.IsGuard && Channel == slot.Channel &&
                Chart == chart && Label == slot.Label && Value == slot.Value &&
                Unit == slot.Unit && Sub == slot.Sub && Style == slot.Style && CompactLabel == slot.CompactLabel) return false;
            X = slot.X; Width = slot.Width; Percent = percent; Severity = slot.Severity;
            Hover = slot.Hover; Chart = chart; Label = slot.Label; Value = slot.Value;
            Selected = slot.Selected; IsGuard = slot.IsGuard; Channel = slot.Channel;
            Unit = slot.Unit; Sub = slot.Sub; Style = slot.Style; CompactLabel = slot.CompactLabel;
            return true;
        }
    }

    private static int Quantize(float v) => float.IsFinite(v) ? (int)MathF.Round(Math.Clamp(v, 0, 100)) : -1;
    private static int HistoryCount(BarSlot s) => Math.Min(s.Count < 0 ? s.History.Length : s.Count, s.History.Length);
    private static float Limit(float value, float fallback, float min, float max) =>
        !float.IsFinite(value) || value < 0 ? fallback : Math.Clamp(value, min, max);

    public void Draw(BarFrame f)
    {
        if (disposed) throw new ObjectDisposedException(nameof(WidgetPainter));
        if (f.Backdrop != 0) throw new ArgumentException("不支持桌面采样", nameof(f));
        if (drawing) return;
        drawing = true;
        try { Render(f); validFrame = true; }
        catch { validFrame = false; throw; }
        finally { drawing = false; }
    }

    private void Render(BarFrame f)
    {
        bool resize = width != f.Width || height != f.Height;
        if (resize) Resize(f.Width, f.Height);
        ThemeManifest next = themes.Get(f.Theme);
        bool changed = theme != next;
        if (changed) { FreeText(); theme = next; }
        int mode = f.HorizonMode;
        float visible = Limit(f.Visibility, 1, 0, 1);
        float logicalHeight = mode == 1 ? HudGeometry.PillHeight : mode == 3 ? HudGeometry.PanelHeight : HudGeometry.BarHeight;
        scale = f.DpiScale > 0 && float.IsFinite(f.DpiScale) ? f.DpiScale : height / logicalHeight;
        opacity = mode == 3 ? MathF.Max(theme.Opacity, .98f) : Limit(f.Opacity, theme.Opacity, .18f, 1);
        if (f.Remote) opacity = MathF.Max(opacity, .95f);
        float radius = mode == 1 ? HudGeometry.FoldRadius :
            mode == 3 ? HudGeometry.PanelRadius : Limit(f.Cut, theme.Cut, 0, 24);
        float highlight = Limit(f.Refraction, theme.Refraction, 0, 2);
        isLight = theme.Kind == 1;
        ink = theme.Primary; secondary = theme.Secondary; rail = theme.Rail;
        accent = theme.Accent; critical = theme.Critical;
        contentAlpha = 1;
        bool fresh = !validFrame || resize || changed || lastMode != mode || lastRadius != radius ||
            lastOpacity != opacity || lastHighlight != highlight || lastScale != scale;
        if (fresh)
        {
            RenderMaterial(radius, highlight);
            MaterialBuilds++;
            lastMode = mode; lastRadius = radius; lastHighlight = highlight;
            lastOpacity = opacity; lastScale = scale;
        }

        if (mode == 1 || mode == 3)
        {
            bool paint = fresh || mode == 3 || lastSeverity != f.Severity || lastCapLabel != f.CapsuleLabel ||
                lastCapValue != f.CapsuleValue || lastCapSub != f.CapsuleSub || lastCapUnit != f.CapsuleUnit ||
                lastPillLeft != f.PillLeft || lastPillRight != f.PillRight ||
                lastHover != f.CapsuleHover ||
                lastBottom != f.BottomAnchored;
            if (paint)
            {
                RestoreAll();
                Begin();
                try
                {
                    firstRun = 0;
                    if (mode == 1) DrawCapsule(f);
                    else DrawDrawer(f.Drawer);
                }
                finally { End(); }
                lastCapLabel = f.CapsuleLabel; lastCapValue = f.CapsuleValue;
                lastCapSub = f.CapsuleSub; lastCapUnit = f.CapsuleUnit;
                lastPillLeft = f.PillLeft; lastPillRight = f.PillRight;
                lastHover = f.CapsuleHover; lastSeverity = f.Severity;
                lastBottom = f.BottomAnchored;
            }
            lastCount = -1;
            Present(paint, visible);
            return;
        }

        int n = Math.Min(f.Count < 0 ? f.Slots.Length : f.Count, f.Slots.Length);
        if (n > MaxSlots) throw new ArgumentOutOfRangeException(nameof(f.Slots));
        bool full = fresh || n != lastCount || lastSeverity != f.Severity;
        ulong dirty = 0;
        for (int i = 0; i < n; i++)
        {
            BarSlot s = f.Slots[i];
            ref CellState old = ref previous[i];
            full |= s.X != old.X || s.Width != old.Width;
            if (old.Changed(s)) dirty |= 1ul << i;
        }
        if (!full && dirty == 0) { Present(false, visible); return; }

        if (full) RestoreAll();
        else for (int i = 0; i < n; i++) if ((dirty & (1ul << i)) != 0)
        {
            var cell = f.Slots[i];
            Restore(Math.Clamp(cell.X, 0, width), Math.Clamp(cell.X + cell.Width, 0, width));
        }
        Begin();
        try
        {
            for (int i = 0; i < n; i++)
            {
                if (!full && (dirty & (1ul << i)) == 0) continue;
                var cell = f.Slots[i];
                int left = Math.Clamp(cell.X, 0, width), right = Math.Clamp(cell.X + cell.Width, 0, width);
                if (right <= left) continue;
                Clip(left, right);
                try
                {
                    firstRun = i * Columns;
                    DrawCell(cell, i, n, left / scale, (right - left) / scale, f.Severity);
                }
                finally { Unclip(); }
            }
        }
        finally { End(); }
        Present(true, visible);
        lastCount = n;
        lastSeverity = f.Severity;
    }
}
