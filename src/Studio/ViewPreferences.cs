using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pulse;

// A new controller binds a fresh loopback port, so origin-local storage alone
// cannot restore the view. Keep only presentation choices beside this install's
// data, outside the revisioned scheduler/HUD configuration and sampling path.
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed class StudioView
{
    public string Appearance { get; set; } = "system";
    public string Backdrop { get; set; } = "system";
    public bool Research { get; set; }
    public bool FollowScene { get; set; }
    public bool RestoreTracks { get; set; }
    public string[] Tracks { get; set; } = [];

    internal bool Valid() =>
        Appearance is "system" or "light" or "dark" &&
        Backdrop is "system" or "light" or "dark" &&
        Tracks is { Length: 0 or >= 2 and <= 6 } &&
        (!RestoreTracks || !FollowScene && Tracks.Length >= 2) &&
        Tracks.All(k => k != null && k is not ("clock" or "netTop" or "guard" or "limitMask")
            && Catalog.Map.ContainsKey(k)) && Tracks.Distinct(StringComparer.Ordinal).Count() == Tracks.Length;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(StudioView))]
internal partial class StudioViewJson : JsonSerializerContext { }

static partial class Studio
{
    static string ViewPath => Path.Combine(App.Data, "studio-view.json");
    const int MaxViewBytes = 1024;

    static StudioView LoadView()
    {
        try
        {
            using var file = new FileStream(ViewPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length is > 0 and <= MaxViewBytes)
            {
                Span<byte> bytes = stackalloc byte[(int)file.Length];
                file.ReadExactly(bytes);
                var view = JsonSerializer.Deserialize(bytes, StudioViewJson.Default.StudioView);
                if (view?.Valid() == true) return view;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return null;
    }

    // Only the single Studio bridge writes these preferences. A failed write
    // must not replace a previous file or block monitoring or a settings save.
    static string SaveView(ReadOnlySpan<char> payload)
    {
        const string invalid = "控制台视图设置无效";
        if (payload.Length > MaxViewBytes) return Failure(invalid);
        try
        {
            var view = JsonSerializer.Deserialize(payload, StudioViewJson.Default.StudioView);
            if (view?.Valid() != true) return Failure(invalid);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(view, StudioViewJson.Default.StudioView);
            string target = ViewPath, temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    file.Write(bytes);
                File.Move(temp, target, true);
            }
            finally { try { File.Delete(temp); } catch (IOException) { } }
            return "{}";
        }
        catch (JsonException) { return Failure(invalid); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return Failure("已在当前页面生效，无法保存视图偏好"); }
    }
}
