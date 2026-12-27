using System;
using System.Runtime.CompilerServices;
using System.Numerics;

namespace Pulse;

// A single, deterministic material for both tiers. The D3D path uploads it once
// to the retained material texture, the Lite path keeps the same premultiplied
// pixels in its DIB. No shader compiler, desktop DC or live backdrop is involved.
internal static unsafe class SurfaceMaterial
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Channel(float s, int alpha) =>
        (Math.Clamp((int)(s + .5f), 0, 255) * alpha + 127) / 255;

    private static readonly Vector<float> lanes = CreateLanes();
    private static Vector<float> CreateLanes()
    {
        Span<float> x = stackalloc float[Vector<float>.Count];
        for (int i = 0; i < x.Length; i++) x[i] = i;
        return new(x);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<int> Channels(Vector<float> color, Vector<int> alpha)
    {
        var rounded = Vector.ConvertToInt32(color + new Vector<float>(.5f));
        var clamped = Vector.Max(Vector<int>.Zero, Vector.Min(rounded, new Vector<int>(255)));
        // Exact nearest integer to channel * alpha / 255, without SIMD division.
        var scaled = clamped * alpha + new Vector<int>(128);
        return (scaled + (scaled >> 8)) >> 8;
    }

    private static readonly float[] noise = CreateGrain();
    private static float[] CreateGrain()
    {
        const int n = 64;
        var values = new float[n * n];
        var grain = new float[n * n];
        uint state = 0xB17E3D4u;
        for (int i = 0; i < values.Length; i++)
        {
            state ^= state << 13; state ^= state >> 17; state ^= state << 5;
            values[i] = (state & 255) * (1f / 127.5f) - 1f;
        }
        // High-pass the tiled sequence to suppress visible low-frequency clusters.
        for (int y = 0; y < n; y++)
        for (int x = 0; x < n; x++)
        {
            int i = y * n + x;
            float avg = (values[y * n + ((x + 1) & 63)] + values[y * n + ((x - 1) & 63)] +
                values[(i + n) & 4095] + values[(i - n) & 4095]) * .25f;
            grain[i] = (values[i] - avg) * 1.35f;
        }
        return grain;
    }

    internal static void Bake(uint* dest, int w, int h, float scale, ThemeManifest t, float opacity,
                              float cornerDip, float highlight)
    {
        int radius = Math.Clamp((int)MathF.Round(cornerDip * scale), 0, Math.Min(w, h) / 2);
        bool oled = t.Kind == 2, light = t.Kind == 1;
        float r = t.Base >> 16, g = (t.Base >> 8) & 255, b = t.Base & 255;
        float railR = (t.Rail >> 16) - r, railG = ((t.Rail >> 8) & 255) - g, railB = (t.Rail & 255) - b;
        float mintR = (t.Accent >> 16) - r, mintG = ((t.Accent >> 8) & 255) - g, mintB = (t.Accent & 255) - b;
        float invWidth = 1f / w;
        int alpha = Math.Clamp((int)MathF.Round(opacity * 255), 0, 255);
        int stride = Vector<float>.Count;
        var alphas = new Vector<int>(alpha);
        uint flat = ((uint)alpha << 24) | ((uint)Channel(r, alpha) << 16) |
                    ((uint)Channel(g, alpha) << 8) | (uint)Channel(b, alpha);
        for (int y = 0; y < h; y++)
        {
            uint* row = dest + y * w;
            int edgeY = Math.Min(y, h - y - 1);
            float dy = MathF.Max(0, radius - edgeY - .5f);
            float v = (y + .5f) / h;
            float sky = (1f - v) * (light ? .023f : .044f);
            float rim = (light ? .22f : .17f) * (.58f + 1f - v) * highlight;
            float grain = light ? .5f : 1;
            // The interior has uniform opacity and no rim. Align to the tile
            // before vectorizing so no load ever crosses its 64-pixel edge.
            int inset = dy > 0 ? radius : 1;
            int from = (inset + stride - 1) / stride * stride;
            int to = (w - inset) / stride * stride;
            bool fast = edgeY > 0 && to > from && Vector.IsHardwareAccelerated && 64 % stride == 0;
            for (int x = 0; x < w; x++)
            {
                if (fast && x == from)
                {
                    if (oled) new Span<uint>(row + x, to - x).Fill(flat);
                    else for (; x < to; x += stride)
                    {
                        var u0 = (lanes + new Vector<float>(x + .5f)) * invWidth;
                        var u1 = Vector<float>.One - u0;
                        var tint0 = new Vector<float>(sky) + .026f * u0 * u0;
                        var mint0 = .055f * u1 * u1 * (1f - v);
                        var n0 = new Vector<float>(noise, ((y & 63) << 6) + (x & 63)) * grain;
                        var rr = Channels(new Vector<float>(r) + railR * tint0 + mintR * mint0 + n0, alphas);
                        var gg = Channels(new Vector<float>(g) + railG * tint0 + mintG * mint0 + n0, alphas);
                        var bb = Channels(new Vector<float>(b) + railB * tint0 + mintB * mint0 + n0, alphas);
                        var pixels = (alphas << 24) | (rr << 16) | (gg << 8) | bb;
                        pixels.CopyTo(new Span<int>(row + x, stride));
                    }
                    x = to - 1;
                    continue;
                }
                int edgeX = Math.Min(x, w - x - 1);
                float d = Math.Min(edgeX, edgeY) + .5f;
                if (dy > 0 && edgeX < radius)
                {
                    float dx = radius - edgeX - .5f;
                    d = radius - MathF.Sqrt(dx * dx + dy * dy);
                    if (d <= -.5f) { row[x] = 0; continue; }
                }
                float border = Math.Clamp(1.5f - d, 0, 1) * rim;
                float u = (x + .5f) * invWidth;
                float tint = oled ? 0 : sky + .026f * u * u;
                float mint = oled ? 0 : .055f * (1 - u) * (1 - u) * (1 - v);
                float n = oled ? 0 : noise[((y & 63) << 6) + (x & 63)] * grain;
                int a = d < .5f ? (int)MathF.Round(alpha * (d + .5f)) : alpha;
                tint += border;
                uint red = (uint)Channel(r + railR * tint + mintR * mint + n, a);
                uint green = (uint)Channel(g + railG * tint + mintG * mint + n, a);
                uint blue = (uint)Channel(b + railB * tint + mintB * mint + n, a);
                row[x] = ((uint)a << 24) | (red << 16) | (green << 8) | blue;
            }
        }
    }
}
