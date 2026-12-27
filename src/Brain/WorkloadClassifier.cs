#nullable enable
using System;

namespace Pulse;

/// <summary>
/// L1 Behavioral 6-class workload classifier wrapping SceneClassifier.
/// Produces exact WorkloadClass (Daily/Competitive/HeavyGame/Media/Compute/Idle)
/// with Day-0 DXGI/D3D9 >= 24 FPS detection and strict companion/desktop exclusion.
/// </summary>
internal sealed class WorkloadClassifier
{
    private readonly SceneClassifier inner = new();

    internal WorkloadClass Current => inner.CurrentClass;
    internal bool EstablishedGame(ProcessBook book) => inner.EstablishedGame(book);

    internal static bool ClassifyBehavioralGame(
        string exeName,
        bool isProtected,
        bool isWorker,
        bool foregroundFrames,
        double fps,
        bool fullscreen,
        bool inLibrary,
        double gpuLoad,
        out WorkloadClass cls)
    {
        cls = WorkloadClass.Daily;
        if (isProtected || isWorker || SceneClassifier.IsPlayer(exeName) || SceneClassifier.IsDesktopUiTool(exeName)
            || JobSafety.IsShell(exeName) || JobSafety.Protected(exeName) || SceneClassifier.IsLauncher(exeName))
            return false;
        if (!foregroundFrames || !double.IsFinite(fps) || fps < 24.0) return false;
        if (!fullscreen && !inLibrary && !(double.IsFinite(gpuLoad) && gpuLoad >= 25.0)) return false;
        cls = SceneClassifier.Arena.Contains(exeName) || fps >= 120.0
            ? WorkloadClass.Competitive
            : WorkloadClass.HeavyGame;
        return true;
    }

    internal WorkloadClass Update(Sample s, ProcessBook book, long now)
    {
        inner.Update(s, book, now);
        return inner.CurrentClass;
    }
}
