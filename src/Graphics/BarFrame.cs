using System;
using System.Globalization;

namespace Pulse;

// Buffers belong to the UI thread. Dimensions are physical pixels, layout is in DIPs.
internal sealed class BarFrame
{
    public int Width = 920, Height = 48;
    public string Theme = "obsidian-glass";
    public float Opacity = -1, Cut = -1, Refraction = -1;
    public float Visibility = 1;
    public int Severity;
    public bool Remote, ReduceMotion;
    public BarSlot[] Slots = Array.Empty<BarSlot>();
    public int Count = -1;
    // Kept to reject stale requests from preview clients. Never dereferenced.
    public nint Backdrop = 0;

    public float DpiScale;
    public int HorizonMode = 2; // 1 = capsule, 2 = expanded, 3 = independent drawer
    public bool BottomAnchored;
    // A notice takes the entire pill. Normal readings keep their own labels,
    // units and dial positions, even when the two numbers happen to match.
    public string CapsuleLabel = "", CapsuleValue = "", CapsuleSub = "", CapsuleUnit = "";
    internal PillReading PillLeft = PillReading.Missing("CPU"), PillRight = PillReading.Missing("GPU");
    public bool CapsuleHover;
    public HudBladeFrame Drawer;
}

internal enum PillNotation : byte { Missing, Number, Clock, UnderOne, UnderTenth, OverLimit }

// Value stores tenths of the displayed unit or local minutes since midnight.
// Round once before change detection and format into the painter's stack buffer.
internal readonly record struct PillReading(string Label, string Unit, int Value, int Dial,
    PillNotation Notation = PillNotation.Number)
{
    internal static PillReading Missing(string label) => new(label, "", 0, -1, PillNotation.Missing);
    internal static PillReading Percent(string label, int percent) => new(label, "%", percent * 10, percent);
    internal bool Measured => Notation != PillNotation.Missing;

    internal int Format(Span<char> text)
    {
        if (Notation == PillNotation.Number)
        {
            return (Value / 10d).TryFormat(text, out int size, "0.#", CultureInfo.InvariantCulture) ? size : 0;
        }
        if (Notation == PillNotation.Clock)
        {
            int hour = Value / 60, minute = Value % 60;
            hour.TryFormat(text, out _, "D2", CultureInfo.InvariantCulture);
            text[2] = ':';
            minute.TryFormat(text[3..], out _, "D2", CultureInfo.InvariantCulture);
            return 5;
        }
        string literal = Notation switch
        {
            PillNotation.UnderOne => "<1", PillNotation.UnderTenth => "<0.1",
            PillNotation.OverLimit => ">9999", _ => "—"
        };
        literal.AsSpan().CopyTo(text);
        return literal.Length;
    }
}

internal sealed class BarSlot
{
    public int X, Width, Severity;
    public string Label = "", Value = "", Unit = "", Sub = "", CompactLabel = "";
    public string Style = "label";
    public float Percent = float.NaN;
    public float[] History = Array.Empty<float>();
    public int Count = -1;
    public bool Hover;
    internal bool Selected, IsGuard;
    internal byte Channel;
}
