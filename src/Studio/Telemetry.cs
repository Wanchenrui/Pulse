using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pulse;

static partial class Studio
{
    // Keep non-zero sub-percent readings (DPC and stutter energy in
    // particular) in the snapshot and both rings. Normal Studio values
    // remain compact. Never change the settings or IPC serializers.
    static double DisplayNumber(double d) => Math.Abs(d) < .01 ? d : Math.Round(d, 3);
    sealed class StudioNumbers : JsonConverter<double>
    {
        public override double Read(ref Utf8JsonReader r, Type type, JsonSerializerOptions options) =>
            r.TokenType == JsonTokenType.Null ? double.NaN : r.GetDouble();
        public override void Write(Utf8JsonWriter w, double d, JsonSerializerOptions options)
        {
            if (double.IsFinite(d)) w.WriteNumberValue(DisplayNumber(d));
            else w.WriteNullValue();
        }
    }
    static readonly Lazy<Json> DisplayJson = new(() =>
    {
        var options = new JsonSerializerOptions(Json.Default.Options);
        options.Converters.Insert(0, new StudioNumbers());
        return new Json(options);
    });

    // Hold the sampler lock only to copy numeric ring slots. JSON encoding, I/O
    // and theme reads happen afterwards, even when loading the full 300 points.
    sealed class SeriesSlice
    {
        readonly int count, frameCount, mediaCount;
        readonly bool five, reset;
        readonly long[] times, power;
        readonly CpuPowerPoint[] cpuPower;
        readonly int[] signals;
        readonly double[] rooms;
        readonly float[] values;
        readonly int width = Catalog.All.Length;
        public readonly long Cursor;

        public SeriesSlice(TelemetryBlackboard board, bool slow, long after)
        {
            five = slow;
            var ring = slow ? board.Slow : board.Fast;
            var stamps = slow ? board.Times5 : board.Times;
            int end = slow ? board.Index5 : board.Index;
            int available = slow ? board.Count5 : board.Count;
            const int size = MetricRingBuffer.Size;
            frameCount = ring[Catalog.Map["fps"]].Count;
            mediaCount = ring[Catalog.Map["mediaFps"]].Count;
            Cursor = available > 0 ? (slow ? board.Cursor5 : board.Cursor) : 0;
            // The prior row must still belong to this exact ring. After a
            // wall-clock correction the same timestamp can occur twice.
            long distance = Cursor - after;
            reset = after > 0 && (distance < 0 || (distance & 1) != 0 || distance >= available * 2);
            count = reset || after <= 0 ? available : (int)(distance / 2);
            times = new long[count];
            signals = new int[count];
            rooms = new double[count];
            power = !five ? new long[count] : [];
            cpuPower = !five ? new CpuPowerPoint[count] : [];
            values = new float[count * width];
            for (int i = 0; i < count; i++)
            {
                int slot = (end + size - count + i) % size;
                times[i] = stamps[slot];
                signals[i] = (slow ? board.Signals5 : board.Signals)[slot];
                rooms[i] = (slow ? board.Room5 : board.Room)[slot];
                if (!five)
                {
                    power[i] = board.powerStamps[slot];
                    cpuPower[i] = board.cpuPowerPoints[slot];
                }
                for (int k = 0; k < width; k++)
                    values[i * width + k] = ring[k].At(count - 1 - i);
            }
        }

        void Cell(Utf8JsonWriter w, int i, int k)
        {
            var value = values[i * width + k];
            // A shortest round-tripping float keeps adjacent quantiles
            // distinct and avoids rounding a below-threshold value up to 95.
            if (float.IsFinite(value)) w.WriteNumberValue(value);
            else w.WriteNullValue();
        }

        void Room(Utf8JsonWriter w, int i)
        {
            if(double.IsFinite(rooms[i])) w.WriteNumberValue(rooms[i]); else w.WriteNullValue();
        }

        public void Write(Utf8JsonWriter w, bool tail)
        {
            w.WriteNumber("cursor", Cursor);
            // A new swap chain may invalidate frames even between two slow
            // rows. The client clears only expired frame data, leaving CPU etc.
            w.WriteNumber("frameTail", frameCount);
            w.WriteNumber("mediaTail", mediaCount);
            if (tail)
            {
                if (reset) w.WriteBoolean("reset", true);
                w.WriteStartArray("rows");
                for (int i = 0; i < count; i++)
                {
                    w.WriteStartArray();
                    w.WriteNumberValue(times[i]);
                    w.WriteNumberValue(five ? 0L : power[i]);
                    for (int k = 0; k < width; k++) Cell(w, i, k);
                    w.WriteNumberValue(signals[i]);
                    Room(w,i);
                    if (!five)
                    {
                        w.WriteNumberValue(cpuPower[i].Stamp);
                        w.WriteNumberValue(cpuPower[i].WindowMs);
                        w.WriteStringValue(cpuPower[i].Source);
                    }
                    w.WriteEndArray();
                }
                w.WriteEndArray();
                return;
            }
            w.WriteStartObject("series");
            w.WriteStartArray("signals");
            foreach (int eventFlags in signals) w.WriteNumberValue(eventFlags);
            w.WriteEndArray();
            w.WriteStartArray("room");
            for (int i = 0; i < count; i++) Room(w,i);
            w.WriteEndArray();
            w.WriteStartArray("time");
            foreach (var t in times) w.WriteNumberValue(t);
            w.WriteEndArray();
            if (!five)
            {
                w.WriteStartArray("cpuPowerStamp");
                foreach (var p in cpuPower) w.WriteNumberValue(p.Stamp);
                w.WriteEndArray();
                w.WriteStartArray("cpuPowerWindowMs");
                foreach (var p in cpuPower) w.WriteNumberValue(p.WindowMs);
                w.WriteEndArray();
                w.WriteStartArray("cpuPowerSource");
                foreach (var p in cpuPower) w.WriteStringValue(p.Source);
                w.WriteEndArray();
                w.WriteStartArray("gpuPowerStamp");
                foreach (var t in power) w.WriteNumberValue(t);
                w.WriteEndArray();
            }
            for (int k = 0; k < width; k++)
            {
                w.WriteStartArray(Catalog.All[k].Id);
                for (int i = 0; i < count; i++) Cell(w, i, k);
                w.WriteEndArray();
            }
            w.WriteEndObject();
        }
    }

    static void ThemeTokens(Utf8JsonWriter w)
    {
        // Use the same validated, local manifests as the native HUD. Never
        // forward arbitrary files, paths, external URLs or style declarations.
        var store = new ThemeStore();
        w.WriteStartObject("themes");
        foreach (var id in new[] { "obsidian-glass", "porcelain-light", "tactical-oled" })
        {
            var t = store.Get(id);
            w.WriteStartObject(id);
            w.WriteString("base", $"#{t.Base:X6}");
            w.WriteString("rail", $"#{t.Rail:X6}");
            w.WriteString("accent", $"#{t.Accent:X6}");
            w.WriteString("primary", $"#{t.Primary:X6}");
            w.WriteString("secondary", $"#{t.Secondary:X6}");
            w.WriteString("critical", $"#{t.Critical:X6}");
            WriteFinite(w, "opacity", t.Opacity);
            WriteFinite(w, "cut", t.Cut);
            WriteFinite(w, "refraction", t.Refraction);
            w.WriteEndObject();
        }
        w.WriteEndObject();
    }

    static string Snapshot(string mode, long cursor, long newestEvent)
    {
        bool tail = cursor >= 0;
        Sample s;
        HardwareEvent[] events;
        SeriesSlice series;
        lock (App.Gate)
        {
            s = App.Latest;
            events = App.Events;
            series = mode == "live" ? null : new SeriesSlice(App.Board, mode == "slow", cursor);
        }
        var config = App.Config;
        using var buf = new MemoryStream(tail ? 8192 : 16384);
        using (var w = new Utf8JsonWriter(buf))
        {
            w.WriteStartObject();
            if (mode == "init")
            {
                w.WritePropertyName("view"); JsonSerializer.Serialize(w, LoadView(), StudioViewJson.Default.StudioView);
                w.WritePropertyName("config"); JsonSerializer.Serialize(w, config, Json.Default.Settings);
                w.WritePropertyName("labels"); JsonSerializer.Serialize(w, Catalog.Labels, Json.Default.DictionaryStringString);
                w.WriteStartArray("columns");
                foreach (var m in Catalog.All) w.WriteStringValue(m.Id);
                w.WriteEndArray();
                w.WriteStartObject("maximum");
                foreach (var m in Catalog.All) w.WriteNumber(m.Id, m.Max);
                w.WriteEndObject();
                w.WriteStartArray("frameFields");
                foreach (var m in Catalog.All) if (m.Frame) w.WriteStringValue(m.Id);
                w.WriteEndArray();
                int monitors = Math.Clamp(Shell.MonitorCount, 1, 17);
                w.WriteNumber("monitors", monitors);
                w.WriteStartArray("desktopWidths");
                for (int n = 0; n < monitors; n++) w.WriteNumberValue(Shell.DesktopWidth(n));
                w.WriteEndArray();
                w.WriteBoolean("testing", App.Testing);
                if (App.Channel == ".Demo") w.WriteBoolean("demo", true);
                ThemeTokens(w);
            }
            int view = Volatile.Read(ref requestedView);
            if (view != 0) w.WriteNumber("updateView", view);
            w.WriteNumber("page", config.Choose(s));
            w.WriteNumber("revision", config.Revision);
            w.WriteString("overlayState", Shell.StudioOverlay);
            w.WritePropertyName("sample"); JsonSerializer.Serialize(w, s, DisplayJson.Value.Sample);
            WriteAetherTelemetry(w, s);
            long eventId = events.Length > 0 ? events[0].Record : 0L;
            w.WriteNumber("eventId", eventId);
            if (!tail || newestEvent != eventId)
            {
                w.WritePropertyName("events"); JsonSerializer.Serialize(w, events, Json.Default.HardwareEventArray);
            }
            w.WriteString("errorText", App.ErrorText);
            if (App.Channel != ".Demo")
            {
                w.WriteNumber("gen2", GC.CollectionCount(2));
                w.WriteNumber("ws", Environment.WorkingSet);
                WriteFinite(w, "cpuMs", App.TotalCpu / 10000d / Math.Max(1, App.TickCount));
            }
            w.WriteNumber("tick", App.TickCount);
            series?.Write(w, tail);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buf.GetBuffer(), 0, (int)buf.Length);
    }
}
