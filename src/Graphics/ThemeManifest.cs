#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace Pulse;

// Old IDs remain valid so a v3 layout can be opened directly.
internal sealed class ThemeManifest
{
    internal static readonly string[] Ids = ["obsidian-glass", "porcelain-light", "tactical-oled"];
    internal readonly int Kind;
    internal uint Base, Rail, Accent, Primary, Secondary, Critical;
    internal float Opacity, Cut = 8f, Refraction = 1f, Stroke = 1.35f;
    internal string Heading = "Noto Sans SC", Number = "Bahnschrift", Unit = "Segoe UI";

    internal static int Index(string key) => key switch
    {
        "porcelain-light" => 1,
        "tactical-oled" or "nano" or "crt" => 2,
        _ => 0
    };

    internal ThemeManifest(int i)
    {
        Kind = i;
        switch (i)
        {
            case 1:
                Base = 0xF8FAFB; Rail = 0x185C75; Accent = 0x922449;
                Primary = 0x152A34; Secondary = 0x415C67; Critical = 0xA32416;
                Opacity = .98f;
                break;
            case 2:
                Base = 0x000000; Rail = 0xBBD8E1; Accent = 0xEED59F;
                Primary = 0xF3F5F3; Secondary = 0xB9C4C5; Critical = 0xFF9586;
                Cut = 6f;
                Opacity = 1f;
                break;
            default:
                Base = 0x10232D; Rail = 0x86D3E5; Accent = 0xFF9DB7;
                Primary = 0xEDF4F4; Secondary = 0xB2C7CD; Critical = 0xFF9586;
                Opacity = .96f;
                break;
        }
    }

    private static float Num(JsonElement root, string key, float def, float min, float max)
    {
        if (!root.TryGetProperty(key, out var p)) return def;
        if (!p.TryGetSingle(out float v) || !float.IsFinite(v)) throw new FormatException(key);
        return Math.Clamp(v, min, max);
    }

    private static uint Hex(JsonElement root, string key, uint def)
    {
        if (!root.TryGetProperty(key, out var p)) return def;
        string? s = p.GetString();
        if (s?.Length != 7 || s[0] != '#' ||
            !uint.TryParse(s.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint rgb))
            throw new FormatException(key);
        return rgb;
    }

    private static string Font(JsonElement root, string key, string def)
    {
        if (!root.TryGetProperty(key, out var p)) return def;
        string? s = p.GetString()?.Trim();
        if (string.IsNullOrEmpty(s) || s.Length > 64 || s.Contains('\0')) throw new FormatException(key);
        return s;
    }

    internal void Read(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (file.Length > 16384) throw new FormatException("主题配置超过 16 KiB");
        using var doc = JsonDocument.Parse(file, new JsonDocumentOptions { MaxDepth = 8, CommentHandling = JsonCommentHandling.Skip });
        JsonElement root = doc.RootElement;
        Base = Hex(root, "base", Base);
        Rail = Hex(root, "rail", Rail);
        Accent = Hex(root, "accent", Accent);
        Primary = Hex(root, "primary", Primary);
        Secondary = Hex(root, "secondary", Secondary);
        Critical = Hex(root, "critical", Critical);
        Opacity = Num(root, "opacity", Opacity, .18f, 1);
        Cut = Num(root, "cut", Cut, 0, 28);
        Refraction = Num(root, "refraction", Refraction, 0, 2);
        Stroke = Num(root, "stroke", Stroke, .6f, 3.2f);
        Heading = Font(root, "headingFont", Heading);
        Number = Font(root, "numberFont", Number);
        Unit = Font(root, "unitFont", Unit);
    }
}

// Reload on startup or explicit user request. UI threads only read immutable snapshots.
internal sealed class ThemeStore
{
    private static ThemeManifest[] manifests = [new(0), new(1), new(2)];
    internal ThemeManifest Get(string key) => Volatile.Read(ref manifests)[ThemeManifest.Index(key)];

    internal static void RefreshManifests()
    {
        var next = (ThemeManifest[])Volatile.Read(ref manifests).Clone();
        for (int i = 0; i < next.Length; i++)
        {
            try
            {
                var manifest = new ThemeManifest(i);
                manifest.Read(Path.Combine(AppContext.BaseDirectory, "themes", ThemeManifest.Ids[i] + ".json"));
                next[i] = manifest;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException or InvalidOperationException)
            {
                // Keep the last valid version if a file is missing or a save is in flight.
            }
        }
        Volatile.Write(ref manifests, next);
    }
}
