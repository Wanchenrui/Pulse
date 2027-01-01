using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Pulse;

// Only Windows' already-free heap blocks in this copy of Pulse. This API
// cannot address another process. Never touch live allocations, force GC,
// empty a working set or issue an OS-wide cache command.
internal static class IdleHeap
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Options { internal uint Version, Flags; }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int HeapSetInformation(nint heap, int kind, ref Options options, nuint length);

    [StructLayout(LayoutKind.Explicit, Size = 96)]
    private struct Counters
    {
        [FieldOffset(0)] internal uint Size;
        [FieldOffset(72)] internal long Private;
        [FieldOffset(80)] internal long Resident;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int K32GetProcessMemoryInfo(nint process, ref Counters values, uint length);

    private static bool Read(out Counters c)
    {
        c = new Counters { Size = 96 };
        return K32GetProcessMemoryInfo(-1, ref c, c.Size) != 0 && c.Size == 96 &&
            c.Private >= 0 && c.Resident >= 0;
    }

    internal static string OptimizeSelf()
    {
        bool known = Read(out var first);
        var options = new Options { Version = 1 };
        long start = Stopwatch.GetTimestamp();
        // HeapOptimizeResources, HEAP_OPTIMIZE_RESOURCES_CURRENT_VERSION.
        bool ok = HeapSetInformation(0, 3, ref options, 8) != 0;
        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (!ok) return "unavailable";
        return known && Read(out var last) ?
            $"privateDeltaKiB={(last.Private - first.Private) / 1024},residentDeltaKiB={(last.Resident - first.Resident) / 1024},ms={ms:0.000}" :
            $"counters=unknown,ms={ms:0.000}";
    }

    internal struct Gate
    {
        private long first, previous, retry;
        private ulong epoch;

        internal bool Step(Sample s, BrainConfig config, long now, bool hud)
        {
            if (!Eligible(s, config)) { first = 0; return false; }
            if (first == 0 || epoch != s.FrameEpoch || now - previous is < 0 or > 2000) first = now;
            previous = now;
            epoch = s.FrameEpoch;
            // Stagger the two processes. Do not keep trying if there is no free cache.
            if (now < retry || now - first < (hud ? 18000 : 12000)) return false;
            retry = now + 15 * 60000;
            return true;
        }
    }

    private static bool Eligible(Sample s, BrainConfig c) =>
        s.GameForeground && !c.DryRun && c.Games && c.GameMemory && c.MemoryShield && !s.Paused &&
        s.Authority == "Active" && s.FrameEpoch > 0 && s.ComparableFrames &&
        s.PhiStutter is >= 0 and < .02 && !s.HardwareNoise && !s.AudioGlitch &&
        s.Available >= 0 && s.Available < GameMemory.Margin(s.Total, s.Commit);

    private static Gate gate;
    private static int attempts;
    private static volatile string last = "idle";
    internal static string Status => $"{Volatile.Read(ref attempts)},{last}";

    // Each process has exactly one caller, either sampler or desktop receiver.
    internal static void Observe(Sample s, bool hud)
    {
        if (!gate.Step(s, App.Config.Brain, Environment.TickCount64, hud)) return;
        ThreadPool.QueueUserWorkItem(static (ulong epoch) =>
        {
            var current = App.Latest;
            if (App.Ending || current.FrameEpoch != epoch || !Eligible(current, App.Config.Brain) ||
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - current.Time is < 0 or > 1800) return;
            try { last = OptimizeSelf(); }
            catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException) { last = "unavailable"; }
            Interlocked.Increment(ref attempts);
        }, s.FrameEpoch, preferLocal: false);
    }
}
