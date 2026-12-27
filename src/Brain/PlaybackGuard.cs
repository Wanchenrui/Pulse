#nullable enable
using System;

namespace Pulse;

/// <summary>
/// A separately presenting video can veto an upgrade or release a CPU intervention, but
/// its frame times are never used for pressure, reward, blacklisting or positive evidence.
/// Baselines contain only slow samples taken BEFORE an intervention on this same playback.
/// </summary>
internal sealed class PlaybackGuard
{
    private readonly record struct Reading(int Pid, long Birth, ulong Chain, double Fps, double P99)
    {
        internal bool Valid => Pid > 0 && Birth > 0 && Chain != 0 && Fps is >= 18 and <= 360 &&
            P99 is > 0 and <= 1000 && P99 >= .70 * 1000 / Fps;
        internal bool Steady => Valid && P99 <= Math.Max(1.8 * 1000 / Fps, 1000 / Fps + 8);
        internal bool Matches(Reading value) => value.Valid && Pid == value.Pid && Birth == value.Birth &&
            Chain == value.Chain && Math.Abs(value.Fps / Fps - 1) <= .15;
        internal bool StillLive() => JobSafety.ReadCreationTime(Pid, out long actual) && actual == Birth;
        internal bool Burst(Reading value) => Matches(value) &&
            value.P99 > Math.Max(2.25 * 1000 / Fps, Math.Max(P99 * 1.8, P99 + 12)) && StillLive();
    }

    private Reading reference;
    private long first, last, quietAfter;
    private int count;
    internal bool Armed { get; private set; }
    internal bool Mixed { get; private set; }

    internal void Clear()
    {
        Armed = false;
        count = 0;
        reference = default;
        first = last = 0;
    }

    internal bool Observe(Sample s, ProcessBook book, long now, bool adjusting)
    {
        // A brief pause or attribution gap cannot turn a mixed workload into an immediate
        // opportunity to promote a game policy. The ordinary foreground gate remains independent.
        bool concurrent = s.MediaPlayback && !s.MediaForeground;
        if (concurrent) quietAfter = now + 8000;
        Mixed = concurrent || quietAfter > now;
        if (!concurrent || !s.SecondaryPresenterVerified || !s.ActivityFresh(now) || s.InvalidContext ||
            s.Locked || s.HardwareNoise || s.AudioGlitch || s.MediaPresenterPid == s.ForegroundPid ||
            s.MediaPresenterPid == s.PresentPid || !book.All.TryGetValue(s.MediaPresenterPid, out var row) ||
            !row.MediaProtected)
        { Clear(); return false; }
        var value = new Reading(row.Id, row.Birth, s.MediaChain, s.MediaFps, s.MediaP99);
        if (adjusting)
        {
            if (!Armed || now - last is < 0 or > 1800 || !reference.Matches(value)) { Clear(); return false; }
            last = now;
            return reference.Burst(value);
        }
        if (Armed || !value.Steady) Clear();
        if (!value.Steady) return false;
        if (count == 0 || now - last is < 600 or > 1800 || !reference.Matches(value) ||
            Math.Abs(reference.P99 - value.P99) > Math.Max(5, reference.P99 * .30))
        {
            reference = value;
            first = now;
            count = 1;
        }
        else
        {
            count = Math.Min(5, count + 1);
            reference = value with
            {
                Fps = reference.Fps + (value.Fps - reference.Fps) / count,
                P99 = reference.P99 + (value.P99 - reference.P99) / count
            };
        }
        last = now;
        return false;
    }

    internal void Arm(long now)
    {
        Armed = last == now && count >= 3 && now - first >= 1800 && reference.Steady && reference.StillLive();
        if (!Armed) Clear();
    }

    internal bool Fast(in FastTelemetryPlane fast, long now)
    {
        if (!Armed) return false;
        var value = new Reading(fast.MediaPresenterPid, reference.Birth, fast.MediaChain, fast.MediaFps, fast.MediaP99);
        if (now - last is < 0 or > 1800 || !reference.Matches(value)) { Clear(); return false; }
        return reference.Burst(value);
    }
}
