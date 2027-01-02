using System.Text.Json;

namespace Pulse;
internal static partial class Regression
{
    static void StudioViewChecks()
    {
        void Check(string name, bool ok) => Test("控制台视图", name, ok, ok ? "通过" : "检查偏好校验");
        var schema = StudioViewJson.Default.StudioView;
        var legacy = JsonSerializer.Deserialize("""{"appearance":"dark","restoreTracks":true,"tracks":["cpu","gpu"]}""", schema);
        Check("旧视图保留外观和曲线，新增字段默认为空",
            legacy.Valid() && legacy.Appearance == "dark" && legacy.RestoreTracks &&
            legacy.FavoriteTracks.Length == 0 && legacy.RecentCommands.Length == 0);
        var view = new StudioView
        {
            Tracks = ["gpuPower", "cpuPower", "disk1Probe2", "disk2Probe2", "disk1Probe3", "disk2Probe3"],
            FavoriteTracks = [["cpu","gpu"],["gpu","cpu"],["p99","fps","low","mediaP99","cpuTemp","gpuPower"]],
            RecentCommands = ["group:7","metric:disk2Probe3","samples","explain"]
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(view, schema);
        var restored = JsonSerializer.Deserialize(bytes, schema);
        Check("三个收藏组合和四条命令按顺序还原", bytes.Length <= 1024 && restored.Valid() &&
            restored.FavoriteTracks[1].SequenceEqual(view.FavoriteTracks[1]) &&
            restored.RecentCommands.SequenceEqual(view.RecentCommands));
        Check("收藏和自动跟随可并存，恢复曲线与跟随互斥",
            new StudioView { FollowScene=true, FavoriteTracks=view.FavoriteTracks }.Valid() &&
            !new StudioView { FollowScene=true, RestoreTracks=true, Tracks=view.Tracks }.Valid());
        string[][][] invalidSets = [null, [null], [[]], [["cpu"]], [["cpu",null]], [["cpu","cpu"]],
            [["gpu","guard"]], [["netTop","cpu"]], [["cpu","gpu"],["cpu","gpu"]],
            [["cpu","gpu","low","p99","p50","p95","fps"]],
            [["cpu","gpu"],["cpu","low"],["cpu","p99"],["cpu","p50"]]];
        Check("拒绝无效、重复或超限的收藏组合", invalidSets.All(sets => !new StudioView { FavoriteTracks=sets }.Valid()));
        string[][] invalidCommands = [null, [null], [""], ["live","live"], ["live","pill","csv","game","theme"],
            ["group:8"], ["group:03"], ["metric:clock"], ["metric:"], ["metric:unknown"], ["metric:cpu "],
            ["save"], ["resetlearn"], ["stutter"], ["sample-worker.exe"], ["查找记录"]];
        Check("拒绝任意文本、写操作、重复或超限的命令标识",
            invalidCommands.All(ids => !new StudioView { RecentCommands=ids }.Valid()));
        static bool Apply(StudioView target, string json)
        {
            using var fields = JsonDocument.Parse(json);
            return target.Apply(fields.RootElement);
        }
        var shared = new StudioView { Appearance = "dark" };
        Check("多个页面的收藏与命令按条合并，保留其他显示设置",
            Apply(shared,"""{"addFavorite":["cpu","gpu"]}""") &&
            Apply(shared,"""{"addFavorite":["gpu","cpu"]}""") &&
            Apply(shared,"""{"rememberCommand":"layout"}""") &&
            Apply(shared,"""{"research":true,"rememberCommand":"live"}""") &&
            Apply(shared,"""{"removeFavorite":["cpu","gpu"]}""") &&
            Apply(shared,"""{"rememberCommand":"layout"}""") &&
            shared.Appearance=="dark" && shared.Research && shared.FavoriteTracks.Length==1 &&
            shared.FavoriteTracks[0].SequenceEqual(new[]{"gpu","cpu"}) &&
            shared.RecentCommands.SequenceEqual(new[]{"layout","live"}));
        Check("重复字段、无效增量与混合重置不会被接受",
            !Apply(new(),"""{"research":true,"research":false}""") &&
            !Apply(new(),"""{"addFavorite":["cpu","bad"]}""") &&
            !Apply(new(),"""{"rememberCommand":"stutter"}""") &&
            !Apply(new(),"""{"recentCommands":[],"rememberCommand":"policy"}""") &&
            !Apply(new(),"""{"followScene":true,"tracks":["cpu","gpu"],"restoreTracks":true}"""));
    }
}
