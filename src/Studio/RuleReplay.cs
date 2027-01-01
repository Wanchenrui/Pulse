using System.Text;
using System.Text.Json;

namespace Pulse;

static partial class Studio
{
    // Local to the existing desktop process. The capability exposed to the page
    // accepts one draft, never samples, process names, or paths. The small ring
    // is independent of chart resets and disappears at shutdown.
    readonly record struct Moment(long Wall, RuleReading Values);
    static readonly Moment[] recent = new Moment[MetricRingBuffer.Size];
    static int filled, write;
    // One bounded, immutable snapshot for successive edits of a rule. When
    // another window takes a new snapshot the old view must explicitly refresh.
    static Moment[] frozen = [];
    static long trialSerial, trialUntil;

    internal static void Remember(Sample sample)
    {
        // Called inside App.Gate, alongside TelemetryBlackboard.Push.
        recent[write] = new(sample.Time, new(sample));
        write = (write + 1) % recent.Length;
        filled = Math.Min(recent.Length, filled + 1);
    }

    static string TryRule(ReadOnlySpan<char> json)
    {
        int separator = json.IndexOf(' ');
        if (separator is <=0 or >20 || !long.TryParse(json[..separator], out long requested) || requested<0)
            return Failure("请重新取样后试算");
        json=json[(separator+1)..];
        if (json.Length > 4096) return Failure("请每次试算一条规则");
        BrainConfig draft;
        try { draft = JsonSerializer.Deserialize(json, Json.Default.BrainConfig); }
        catch (JsonException) { return Failure("请检查规则中的数字和名称"); }
        if (draft?.Rules is not { Length: 1 }) return Failure("请每次试算一条规则");
        var error = RuleBook.Validate(draft);
        if (error != null) return Failure(error);
        var rule = draft.Rules[0];
        if (!rule.Enabled) return Failure("先在草稿里启用这条规则，无需应用");
        Moment[] rows;
        long serial;
        lock (App.Gate)
        {
            if (requested == 0)
            {
                var snapshot = new Moment[filled];
                for (int i = 0; i < filled; i++)
                    snapshot[i] = recent[(write + recent.Length - filled + i) % recent.Length];
                frozen = snapshot;
                trialSerial++;
                trialUntil = Environment.TickCount64 + 600000;
            }
            else if (requested != trialSerial || Environment.TickCount64 > trialUntil)
                return Failure("这组采样已失效，请点「重新取样」");
            serial = trialSerial;
            rows = frozen;
        }
        var timer = new RuleBook.Timer();
        int opens=0, closes=0, valid=0, applicable=0, active=0, missing=0, repeats=0, skipped=0, inhibited=0;
        long longest=0; // Longest pre-hit run, capped once the rule opens.
        using var bytes = new MemoryStream(12288);
        using (var w = new Utf8JsonWriter(bytes))
        {
            w.WriteStartObject();
            w.WriteNumber("serial", serial);
            w.WriteStartArray("points");
            foreach (var row in rows)
            {
                var sample = row.Values;
                bool applies = sample.Eligible && (rule.Scene == "Any" || rule.Scene == sample.Scene);
                if (applies) applicable++;
                // The mode affects the timer reset, never access to actuators.
                bool simulate = draft.DryRun || rule.DryRun || sample.Inhibited;
                if (sample.Skipped) skipped++;
                if (applies && sample.Inhibited && !draft.DryRun && !rule.DryRun) inhibited++;
                string ended = timer.Advance(rule, simulate, sample, out bool usable, out bool opened);
                if (opened) opens++;
                if (ended != null) closes++;
                if (timer.Active) active++;
                if (usable) valid++;
                else if (applies && timer.Last >= 0) repeats++;
                else if (applies) missing++;
                if (usable && timer.Hit >= 0 && (!timer.Active || opened))
                    longest = Math.Max(longest, sample.Now - timer.Hit);
                int phase = timer.Active ? timer.Safe >= 0 ? 4 : 3 : !usable ? 0 : timer.Hit >= 0 ? 2 : 1;
                w.WriteStartArray();
                w.WriteNumberValue(row.Wall);
                if (usable) w.WriteNumberValue(sample.Get(rule.Metric)); else w.WriteNullValue();
                w.WriteNumberValue(phase);
                w.WriteBooleanValue(opened);
                w.WriteBooleanValue(ended != null);
                w.WriteBooleanValue(sample.Skipped);
                w.WriteEndArray();
            }
            w.WriteEndArray();
            w.WriteNumber("opens", opens);
            w.WriteNumber("closes", closes);
            w.WriteNumber("valid", valid);
            w.WriteNumber("applicable", applicable);
            w.WriteNumber("active", active);
            w.WriteNumber("longest", longest);
            w.WriteNumber("missing", missing);
            w.WriteNumber("repeats", repeats);
            w.WriteNumber("skipped", skipped);
            w.WriteNumber("inhibited", inhibited);
            w.WriteBoolean("atEnd", timer.Active);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(bytes.GetBuffer(), 0, (int)bytes.Length);
    }
}
