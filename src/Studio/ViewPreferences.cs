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
    public string[][] FavoriteTracks { get; set; } = [];
    public string[] RecentCommands { get; set; } = [];

    static bool MetricId(string id) =>
        id != null && id is not ("clock" or "netTop" or "guard" or "limitMask") && Catalog.Map.ContainsKey(id);

    static bool TrackSet(string[] ids) =>
        ids is { Length: >= 2 and <= 6 } && ids.All(MetricId) &&
        ids.Distinct(StringComparer.Ordinal).Count() == ids.Length;

    // These are presentation shortcuts, never the search term, a command
    // payload, a device name or an operation to execute during restoration.
    static bool CommandId(string id) =>
        id is "live" or "layout" or "pill" or "thermal" or "policy" or "logs" or "filter" or "updates" or
              "recent" or "follow" or "pro" or "custom" or "pause" or "game" or "samples" or "charges" or
              "trial" or "theme" or "system" or "png" or "csv" or "guide" or "explain" or "keys" ||
        id is { Length: 7 } && id.StartsWith("group:", StringComparison.Ordinal) && id[6] is >= '0' and <= '7' ||
        id != null && id.StartsWith("metric:", StringComparison.Ordinal) && MetricId(id[7..]);

    internal bool Valid() =>
        Appearance is "system" or "light" or "dark" &&
        Backdrop is "system" or "light" or "dark" &&
        (Tracks is { Length: 0 } || TrackSet(Tracks)) &&
        (!RestoreTracks || !FollowScene && Tracks.Length >= 2) &&
        FavoriteTracks is { Length: <= 3 } && FavoriteTracks.All(TrackSet) &&
        FavoriteTracks.Select(ids => string.Join(',', ids)).Distinct(StringComparer.Ordinal).Count() == FavoriteTracks.Length &&
        RecentCommands is { Length: <= 4 } && RecentCommands.All(CommandId) &&
        RecentCommands.Distinct(StringComparer.Ordinal).Count() == RecentCommands.Length;

    // The bridge serializes writes from every tab. Apply only the fields the
    // user just changed, including list operations against the latest file.
    // Replacing a whole list remains available for an explicit reset.
    internal bool Apply(JsonElement fields)
    {
        if (fields.ValueKind != JsonValueKind.Object) return false;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in fields.EnumerateObject())
        {
            var value = field.Value;
            if (value.ValueKind == JsonValueKind.Null || !keys.Add(field.Name)) return false;
            switch (field.Name)
            {
                case "appearance": Appearance = value.GetString(); break;
                case "backdrop": Backdrop = value.GetString(); break;
                case "research": Research = value.GetBoolean(); break;
                case "followScene": FollowScene = value.GetBoolean(); break;
                case "restoreTracks": RestoreTracks = value.GetBoolean(); break;
                case "tracks": Tracks = value.Deserialize(StudioViewJson.Default.StringArray); break;
                case "favoriteTracks": FavoriteTracks = value.Deserialize(StudioViewJson.Default.StringArrayArray); break;
                case "recentCommands": RecentCommands = value.Deserialize(StudioViewJson.Default.StringArray); break;
                case "rememberCommand":
                    if (!keys.Add("recentCommands")) return false;
                    var id = value.GetString();
                    if (!CommandId(id)) return false;
                    RecentCommands = [id, .. RecentCommands.Where(x => x != id).Take(3)];
                    break;
                case "addFavorite":
                case "removeFavorite":
                    if (!keys.Add("favoriteTracks")) return false;
                    var set = value.Deserialize(StudioViewJson.Default.StringArray);
                    if (!TrackSet(set)) return false;
                    if (field.Name == "removeFavorite")
                        FavoriteTracks = FavoriteTracks.Where(item => !item.SequenceEqual(set)).ToArray();
                    else if (!FavoriteTracks.Any(item => item.SequenceEqual(set)))
                        FavoriteTracks = [.. FavoriteTracks, set];
                    break;
                default: return false;
            }
        }
        return keys.Count > 0 && Valid();
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(StudioView))]
internal partial class StudioViewJson : JsonSerializerContext { }

static partial class Studio
{
    static string ViewPath => Path.Combine(App.Data, "studio-view.json");
    const int MaxViewBytes = 1024;

    static StudioView LoadView(bool editing = false)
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
        catch (FileNotFoundException) { }
        catch (JsonException) { }
        catch (Exception ex) when (!editing && ex is IOException or UnauthorizedAccessException) { }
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
            using var fields = JsonDocument.Parse(payload.ToString());
            var view = LoadView(editing: true) ?? new StudioView();
            string first = view.RecentCommands.FirstOrDefault();
            if (!view.Apply(fields.RootElement)) return Failure(invalid);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(view, StudioViewJson.Default.StudioView);
            if (bytes.Length > MaxViewBytes) return Failure(invalid);
            // Repeating the most recent command still checks the file for
            // updates from other windows, but need not rewrite it on disk.
            if (first != null && fields.RootElement.TryGetProperty("rememberCommand", out var command) &&
                command.GetString() == first && fields.RootElement.EnumerateObject().Count() == 1)
                return System.Text.Encoding.UTF8.GetString(bytes);
            string target = ViewPath, temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    file.Write(bytes);
                File.Move(temp, target, true);
            }
            finally { try { File.Delete(temp); } catch (IOException) { } }
            return System.Text.Encoding.UTF8.GetString(bytes);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return Failure(invalid); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return Failure("已在当前页面生效，无法保存视图偏好"); }
    }
}
