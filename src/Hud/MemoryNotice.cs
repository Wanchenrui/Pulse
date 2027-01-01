using System.Globalization;
using System.Text.Json.Serialization;

namespace Pulse;

partial class Sample
{
    // Send the native label exactly. An explicit null is essential on the
    // first reading after recovery, because unchanged fields are omitted
    // from subsequent Studio deltas.
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string[] CapsuleMemory
    {
        get
        {
            var notice = Shell.MemoryNotice.Read(this);
            return notice.Active ? [notice.Label, notice.Digits, notice.Unit] : null;
        }
    }
}

static unsafe partial class Shell
{
    // Keep the comparison allocation-free. Only a submitted frame needs text.
    internal readonly record struct MemoryNotice(string Label, int Value, string Unit)
    {
        internal bool Active => !string.IsNullOrEmpty(Unit);
        internal string Digits => Value < 0 ? "<1" : Unit == "GiB" ?
            (Value / 10d).ToString("0.#", CultureInfo.InvariantCulture) : Value.ToString(CultureInfo.InvariantCulture);

        static MemoryNotice Space(string label, double gib)
        {
            double mib = gib * 1024;
            if (mib < 1) return new(label, -1, "MiB");
            // Stay in MiB through 1 GiB, where a large commit limit can
            // otherwise make the unit alternate from one sample to the next.
            if (mib < 9999.5) return new(label, (int)Math.Floor(mib + .5), "MiB");
            return gib * 10 < int.MaxValue ? new(label, (int)Math.Floor(gib * 10 + .5), "GiB") : default;
        }

        internal static MemoryNotice Read(Sample s)
        {
            // Health.Step has already ranked disks, hardware and thermal
            // alarms. Its 30 s recovery hold can also have severity three.
            if (s.Severity != 3 || s.Warning != "内存告急" || s.BrainAlert > s.Severity) return default;
            double space = s.Limit - s.Committed;
            bool valid = s.Limit > 0 && double.IsFinite(s.Limit) && s.Committed >= 0 && space >= 0;
            if (valid && (space <= .5 || s.Committed / s.Limit >= .97)) return Space("可提交", space);
            if (s.Available is >= 0 and <= .35) return Space("物理可用", s.Available);
            // A percentage alone never implies a quantity in MiB.
            if (!valid && s.Commit is >= 97 and <= 100) return new("已提交", (int)s.Commit, "%");
            return default;
        }
    }

    static void FillWhisper(BarFrame f, Sample s, bool offline, Profile profile = null)
    {
        MemoryNotice memory = offline ? default : MemoryNotice.Read(s);
        f.CapsuleSub = offline ? "采样中断" : "";
        f.CapsuleUnit = memory.Unit ?? "";
        f.CapsuleLabel = memory.Label ?? "";
        f.CapsuleValue = memory.Active ? memory.Digits : "";
        f.PillLeft = offline || memory.Active ? default : ReadPill(profile?.PillLeft ?? "cpu", s);
        f.PillRight = offline || memory.Active ? default : ReadPill(profile?.PillRight ?? "gpu", s);
        f.Severity = offline ? 2 : Math.Max(s.Severity, s.BrainAlert);
    }

    internal static bool UnchangedWhisper(Sample old, Sample next) => UnchangedWhisper(old, next, out _);

    static bool UnchangedWhisper(Sample old, Sample next, out bool immediate, Profile profile = null)
    {
        immediate = old == null || next == null || old.Severity != next.Severity || old.BrainAlert != next.BrainAlert;
        if (immediate) return false;
        bool same;
        var before = MemoryNotice.Read(old);
        var after = MemoryNotice.Read(next);
        if (before.Active || after.Active)
        {
            // A one-tick plunge can occur wholly between the two normal
            // redraws. Give only the falling edge priority over that cadence.
            immediate = before.Label != after.Label || before.Unit != after.Unit ||
                (before.Value < 0) != (after.Value < 0) ||
                (after.Unit is "MiB" or "GiB") && after.Value > 0 && after.Value <= before.Value / 2;
            same = before == after;
        }
        else
        {
            // Both channels can independently require an immediate redraw.
            bool left = PillChanged(profile?.PillLeft ?? "cpu", old, next, ref immediate);
            bool right = PillChanged(profile?.PillRight ?? "gpu", old, next, ref immediate);
            same = !left && !right;
        }
        return same && next.Time > 0 && next.Time >= old.Time && next.Time - old.Time < 3000 &&
            next.Remote == old.Remote && next.Locked == old.Locked;
    }
}
