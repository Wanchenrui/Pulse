#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace Pulse;

internal sealed partial class PressureWatch
{
    // Group strictly by file name, including programs that started or
    // closed between scans. This is for reading only. An aggregate is
    // never an identity, a permission, or a scheduling target.
    private struct ChargeGroup
    {
        internal int Count;
        internal double Bytes, Before, Resident;
        internal bool Foreground;
        internal readonly double Delta => Bytes - Before;
    }

    private readonly Dictionary<string, ChargeGroup> byName = new(StringComparer.OrdinalIgnoreCase);
    private readonly string?[] largest = new string?[5], rising = new string?[5], physical = new string?[5];
    private ChargeView? lastView;
    private long inspected = -1;

    internal ChargeView? Inspect(long now, Dictionary<int,JobRecord> all, int foreground, bool visible)
    {
        if (!visible || all.Count == 0)
        {
            lastView = null;
            inspected = -1;
            return null;
        }
        if (inspected >= 0 && now - inspected is >= 0 and < 3000) return lastView;
        inspected = now;
        // Reuse the current session's existing snapshots. The actual time
        // between observations is part of the response, not assumed to be 60 s.
        Frame? prior = null;
        foreach (var f in frames)
        {
            if (f.At < 0 || now - f.At is < 10000 or > 90000) continue;
            if (prior == null || Math.Abs(now - f.At - 60000) < Math.Abs(now - prior.At - 60000)) prior = f;
        }

        double total = 0, resident = 0;
        byName.Clear();
        foreach (var r in all.Values)
        {
            ref var g = ref CollectionsMarshal.GetValueRefOrAddDefault(byName, r.Name, out _);
            g.Count++;
            g.Foreground |= r.Id == foreground && foreground > 0;
            double bytes = Math.Max(0, r.PrivateBytes);
            g.Bytes += bytes;
            total += bytes;
            double ram = r.ResidentBytes >= 0 ? r.ResidentBytes : double.NaN;
            g.Resident += ram;
            resident += ram;
        }
        if (prior != null)
        {
            foreach (var r in prior.Rows.Values)
            {
                ref var g = ref CollectionsMarshal.GetValueRefOrNullRef(byName, r.Name);
                if (!System.Runtime.CompilerServices.Unsafe.IsNullRef(ref g)) g.Before += Math.Max(0, r.Bytes);
            }
        }

        Array.Clear(largest);
        Array.Clear(rising);
        Array.Clear(physical);
        foreach (var pair in byName)
        {
            Insert(largest, pair.Key, pair.Value.Bytes, false);
            if (pair.Value.Resident > 0) Insert(physical, pair.Key, pair.Value.Resident, false);
            if (prior != null && pair.Value.Delta > 0) Insert(rising, pair.Key, pair.Value.Delta, true);
        }
        var rows = new List<ChargeLine>(largest.Length + rising.Length + physical.Length);
        foreach (var name in largest) if (name != null) rows.Add(Line(name, prior != null));
        foreach (var name in rising)
            if (name != null && Array.IndexOf(largest, name) < 0) rows.Add(Line(name, true));
        foreach (var name in physical)
            if (name != null && Array.IndexOf(largest, name) < 0 && Array.IndexOf(rising, name) < 0)
                rows.Add(Line(name, prior != null));
        var view = new ChargeView
        {
            Time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            PeriodMs = prior == null ? 0 : now - prior.At,
            SessionMiB = total / 1048576d, ResidentMiB = resident / 1048576d, Groups = byName.Count, Rows = rows.ToArray()
        };
        byName.Clear();
        Array.Clear(largest);
        Array.Clear(rising);
        Array.Clear(physical);
        return lastView = view;
    }

    private void Insert(string?[] slots, string key, double metric, bool change)
    {
        for (int j = 0; j < slots.Length; j++)
        {
            var other = slots[j];
            if (other != null)
            {
                var candidate = byName[other];
                double v = change ? candidate.Delta : slots == physical ? candidate.Resident : candidate.Bytes;
                if (metric < v || metric == v && StringComparer.OrdinalIgnoreCase.Compare(key, other) >= 0) continue;
            }
            for (int i = slots.Length - 1; i > j; i--) slots[i] = slots[i - 1];
            slots[j] = key;
            break;
        }
    }

    private ChargeLine Line(string name, bool hasPrior)
    {
        var g = byName[name];
        string label = name[(Math.Max(name.LastIndexOf('\\'), name.LastIndexOf('/')) + 1)..];
        // A malformed file name must not take over the whole IPC frame.
        if (label.Length > 72) label = label[..(char.IsHighSurrogate(label[67]) ? 67 : 68)] + "…";
        return new ChargeLine
        {
            Name = label, Count = g.Count, Foreground = g.Foreground,
            ResidentMiB = g.Resident / 1048576d,
            MiB = g.Bytes / 1048576d, Change = hasPrior ? g.Delta / 1048576d : 0
        };
    }
}
