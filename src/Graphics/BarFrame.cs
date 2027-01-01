using System;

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
    public string CapsuleLabel = "—", CapsuleValue = "—", CapsuleSub = "", CapsuleUnit = "";
    public bool CapsuleHover;
    public HudBladeFrame Drawer;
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
