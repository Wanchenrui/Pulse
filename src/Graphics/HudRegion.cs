using System;
using System.Runtime.InteropServices;

namespace Pulse;

// The native hit region follows the visible shape, including transparent
// corners. It is updated only on geometry changes. Acrylic is never enabled.
internal static class HudRegion
{
    [DllImport("gdi32.dll")]
    private static extern nint CreateRoundRectRgn(int x1, int y1, int x2, int y2, int ellipseW, int ellipseH);
    [DllImport("gdi32.dll")] private static extern int DeleteObject(nint region);
    [DllImport("user32.dll")] private static extern int SetWindowRgn(nint hwnd, nint region, int redraw);

    internal static void Apply(nint hwnd, int width, int height, int radius)
    {
        int d = Math.Max(0, Math.Min(radius * 2, Math.Min(width, height)) - 2);
        if (d < 2) { SetWindowRgn(hwnd, 0, 0); return; }
        nint region = CreateRoundRectRgn(0, 0, width + 1, height + 1, d, d);
        if (region != 0 && SetWindowRgn(hwnd, region, 0) == 0) DeleteObject(region);
        // A successful SetWindowRgn transfers ownership to the window manager.
    }
}
