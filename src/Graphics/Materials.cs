using System;
using System.Runtime.CompilerServices;

namespace Pulse;

// A flat field and one physical pixel at its perimeter. The outline is the
// only part affected by the saved edge-strength setting. All renderers use
// the same premultiplied pixels, independent of desktop contents.
internal static unsafe class SurfaceMaterial
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static uint Channel(float value, int alpha) =>
        (uint)((Math.Clamp((int)(value + .5f), 0, 255) * alpha + 127) / 255);

    static uint Paint(uint color, uint edge, float mix, int alpha)
    {
        float inv = 1 - mix;
        uint r = Channel((color >> 16) * inv + (edge >> 16) * mix, alpha);
        uint g = Channel((color >> 8 & 255) * inv + (edge >> 8 & 255) * mix, alpha);
        uint b = Channel((color & 255) * inv + (edge & 255) * mix, alpha);
        return (uint)alpha << 24 | r << 16 | g << 8 | b;
    }

    internal static void Bake(uint* dest, int w, int h, float scale, ThemeManifest t, float opacity,
                              float cornerDip, float highlight)
    {
        int radius = Math.Clamp((int)MathF.Round(cornerDip * scale), 0, Math.Min(w, h) / 2);
        int alpha = Math.Clamp((int)MathF.Round(opacity * 255), 0, 255);
        float mix = Math.Clamp((t.Kind == 1 ? .36f : .27f) * highlight, 0, 1);
        uint field = Paint(t.Base, t.Secondary, 0, alpha);
        uint edge = Paint(t.Base, t.Secondary, mix, alpha);

        // Fill the interior in contiguous runs. Only the rounded corners
        // require per-pixel coverage, including when the top bar is resized.
        for (int y = 0; y < h; y++)
        {
            int row = Math.Min(y, h - y - 1);
            uint* line = dest + y * w;
            new Span<uint>(line, w).Fill(row == 0 ? edge : field);
            line[0] = line[w - 1] = edge;
            if (row >= radius) continue;
            float dy = radius - row - .5f;
            for (int x = 0; x < radius; x++)
            {
                float dx = radius - x - .5f;
                float d = radius - MathF.Sqrt(dx * dx + dy * dy);
                float stroke = Math.Clamp(1.5f - d, 0, 1) * mix;
                int a = (int)MathF.Round(alpha * Math.Clamp(d + .5f, 0, 1));
                line[x] = line[w - x - 1] = Paint(t.Base, t.Secondary, stroke, a);
            }
        }
    }
}
