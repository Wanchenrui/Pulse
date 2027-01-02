namespace Pulse;

// Check the exported framebuffer, not just the intended DIP coordinates. Two
// paths can match one another while both have a blurred grid or a stale cursor.
internal static class ScopePixels
{
    internal static void Run(WidgetPainter painter)
    {
        string tier = painter is BitmapPainter ? "bitmap" : painter is Renderer ? "gpu" : "lite";
        using var pixels = new MemoryStream();
        var d = new HudBladeFrame { Tab = HudBlade.Pacing, Clock = "12:16:18", CanInspect = true };
        for (int i = 0; i < ScopeLayout.Points; i++)
        {
            d.Times[i] = 1_770_000_000_000 + i * 1000;
            d.FpsHistory[i] = 60;
            d.P99History[i] = 17;
            d.LowHistory[i] = 52;
        }
        void Capture(BarFrame f)
        {
            painter.Draw(f);
            pixels.SetLength(0);
            if (painter is LiteRenderer lite) lite.Export(pixels);
            else if (painter is BitmapPainter cpu) cpu.Export(pixels);
            else ((Renderer)painter).Export(pixels);
        }
        foreach (float scale in new[]{1f, 1.25f, 1.5f, 1.75f, 2f})
        foreach (string key in ThemeManifest.Ids)
        {
            int Px(float dip) => HudGeometry.Px(dip, scale);
            var f = new BarFrame
            {
                Width = Px(HudGeometry.PillWidth), Height = Px(HudGeometry.PillHeight),
                DpiScale = scale, Theme = key, HorizonMode = 1,
                PillLeft = PillReading.Percent("CPU", 0), PillRight = PillReading.Percent("GPU", 100)
            };
            void Require(bool ok, string name)
            {
                if (!ok) throw new Exception($"{tier} {key} {scale}x: {name}");
            }
            int Delta(int x, int y, int dx, int dy)
            {
                var bmp = pixels.GetBuffer();
                int p = 54 + (x + y * f.Width) * 4;
                int q = p + (dx + dy * f.Width) * 4;
                int delta = 0;
                for (int i = 0; i < 3; i++) delta = Math.Max(delta, Math.Abs(bmp[p + i] - bmp[q + i]));
                return delta;
            }
            // A crisp rule differs from its neighbours, which must both be
            // bare background. Allow for the GPU and WIC compositing rounding.
            bool Rule(int x, int y, int dx, int dy, int threshold) =>
                Delta(x, y, dx, dy) >= threshold && Delta(x - dx, y - dy, dx * 2, dy * 2) <= 3;
            Capture(f);
            Require(Rule(Px(103), f.Height / 2, 1, 0, 22), "one-pixel compact pair separator");

            f.Width = Px(HudGeometry.PanelWidth);
            f.Height = Px(HudGeometry.PanelHeight);
            f.HorizonMode = 3;
            f.Drawer = d;
            Capture(f);
            var live = pixels.ToArray();
            Require(Rule(Px(150), Px(51), 0, 1, 22), "one-pixel header separator");
            var top = ScopeLayout.Fps;
            Require(Rule(Px(300), Px(top.Y + top.H / 2), 0, 1, 16), "one-pixel middle grid line");
            d.Held = true;
            d.Cursor = 22;
            int x = Px(ScopeLayout.Position(d.Cursor));
            Capture(f);
            Require(Rule(x, Px(97), 1, 0, 65) && Rule(x, Px(139), 1, 0, 45) && Rule(x, Px(185), 1, 0, 65),
                "shared crosshair from the FPS lane across the gap into P99");
            // A missing channel must alter its own value, never the other
            // channel or the alignment of the shared cursor.
            var held = pixels.ToArray();
            d.P99History[d.Cursor] = float.NaN;
            Capture(f);
            bool SameReading(int top, int bottom)
            {
                for (int y = Px(top); y < Px(bottom); y++)
                {
                    int offset = 54 + (Px(18) + y * f.Width) * 4;
                    int bytes = Px(120) * 4;
                    if (!pixels.GetBuffer().AsSpan(offset, bytes).SequenceEqual(held.AsSpan(offset, bytes))) return false;
                }
                return true;
            }
            Require(SameReading(91, 123) && !SameReading(178, 210) && Rule(x, Px(139), 1, 0, 45),
                "missing P99 does not clear FPS or displace the cursor");
            d.P99History[d.Cursor] = 17;
            d.Held = false;
            d.Cursor = -1;
            Capture(f);
            Require(pixels.GetBuffer().AsSpan(0, (int)pixels.Length).SequenceEqual(live),
                "resuming restores every pixel after inspection");
        }
        Console.WriteLine($"PASS {tier} physical rules, shared time cursor, isolated dropout and full recovery at five DPI levels in three themes");
    }
}
