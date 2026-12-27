#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Pulse;

internal enum LearningAction : byte { Observe, Yield, Efficiency }

/// <summary>
/// Ten bounded, dimensionless features. No PID, path, foreground caption, network address or wall clock
/// enters the regression. Treat missing sensor readings as missing, never as positive evidence of contention.
/// </summary>
internal readonly record struct DecisionContext(
    double Performance, double Efficiency, double Cpu, double Gpu, double Commit,
    double Competition, double Stutter, bool Game, bool Media)
{
    internal const int Size = 10;
    private static double Unit(double x) => double.IsFinite(x) ? Math.Clamp(x, 0, 1) : 0;
    internal static DecisionContext From(Sample s, double load) => new(
        Unit(s.PCore / 100), Unit(s.ECore / 100), Unit(s.Cpu / 100), Unit(s.Gpu / 100), Unit(s.Commit / 100),
        Unit(load / 8), Unit(s.PhiStutter / .15), s.GameForeground, s.MediaForeground);

    internal void CopyTo(Span<double> x)
    {
        x[0] = 1; x[1] = Performance; x[2] = Efficiency; x[3] = Cpu; x[4] = Gpu;
        x[5] = Commit; x[6] = Competition; x[7] = Stutter; x[8] = Game ? 1 : 0; x[9] = Media ? 1 : 0;
    }
}

internal readonly record struct Estimate(double Mean, double Uncertainty)
{
    internal double Low => Mean - 1.28 * Uncertainty;
    internal double High => Mean + 1.28 * Uncertainty;
}

/// <summary>
/// Disjoint, discounted contextual ridge models. Keep sufficient statistics, not an ever-growing
/// sample log. A = λI + Σ(w xxᵀ), b = Σ(w rx); only the data term decays. Cholesky is inexpensive
/// for ten features and also verifies positive definiteness at load. Confidence is a conservative
/// selection heuristic, not a confidence interval for a causal effect.
/// </summary>
internal sealed class ContextModel
{
    private const int N = DecisionContext.Size;
    private const double Discount = .995, Lambda = 1;
    private readonly double[] a = new double[N * N], b = new double[N];
    internal int Count { get; private set; }
    private double squaredErrors, mass;

    internal ContextModel() => Reset();
    internal void Reset()
    {
        Array.Clear(a);
        Array.Clear(b);
        for (int i = 0; i < N; i++) a[i * N + i] = Lambda;
        Count = 0; squaredErrors = mass = 0;
    }

    private bool Factor(Span<double> lower)
    {
        for (int i = 0; i < N; i++)
        {
            for (int j = 0; j <= i; j++)
            {
                double v = a[i * N + j];
                for (int k = 0; k < j; k++) v -= lower[i * N + k] * lower[j * N + k];
                if (!double.IsFinite(v) || i == j && v < 1e-8) return false;
                lower[i * N + j] = i == j ? Math.Sqrt(v) : v / lower[j * N + j];
            }
        }
        return true;
    }

    internal Estimate Predict(in DecisionContext context)
    {
        Span<double> lower = stackalloc double[N * N];
        Span<double> x = stackalloc double[N];
        Span<double> y = stackalloc double[N];
        if (!Factor(lower)) return new(0, 1);
        context.CopyTo(x);
        double mean = 0, variance = 0;
        // With A = LLᵀ, xᵀA⁻¹b = (L⁻¹x)ᵀ(L⁻¹b). No numerical matrix inverse.
        for (int i = 0; i < N; i++)
        {
            y[i] = b[i];
            for (int k = 0; k < i; k++)
            {
                x[i] -= lower[i * N + k] * x[k];
                y[i] -= lower[i * N + k] * y[k];
            }
            x[i] /= lower[i * N + i];
            y[i] /= lower[i * N + i];
            mean += x[i] * y[i];
            variance += x[i] * x[i];
        }
        double noise = Math.Clamp(Math.Sqrt((squaredErrors + .08) / (mass + 4)), .07, .40);
        return double.IsFinite(mean + variance)
            ? new(Math.Clamp(mean, -.5, .5), noise * Math.Sqrt(Math.Max(0, variance)))
            : new(0, 1);
    }

    internal bool Update(in DecisionContext context, double reward, double weight)
    {
        if (!double.IsFinite(weight + reward) || weight is <= 0 or > 1 || reward is < -.5 or > .5) return false;
        Span<double> x = stackalloc double[N];
        context.CopyTo(x);
        for (int i = 0; i < N; i++) if (!double.IsFinite(x[i]) || x[i] is < 0 or > 1) return false;
        double error = reward - Predict(context).Mean;
        squaredErrors = squaredErrors * Discount + weight * error * error;
        mass = mass * Discount + weight;
        for (int i = 0; i < N; i++)
        {
            b[i] = Discount * b[i] + weight * reward * x[i];
            for (int j = 0; j <= i; j++)
            {
                double v = Discount * a[i * N + j] + weight * x[i] * x[j] + (i == j ? (1 - Discount) * Lambda : 0);
                a[i * N + j] = a[j * N + i] = v;
            }
        }
        if (Count < int.MaxValue) Count++;
        return true;
    }

    internal void Write(BinaryWriter writer)
    {
        writer.Write(Count); writer.Write(squaredErrors); writer.Write(mass);
        for (int i = 0; i < N; i++)
        {
            writer.Write(b[i]);
            for (int j = 0; j <= i; j++) writer.Write(a[i * N + j]);
        }
    }

    internal void Read(BinaryReader reader)
    {
        Count = reader.ReadInt32(); squaredErrors = reader.ReadDouble(); mass = reader.ReadDouble();
        if (Count < 0 || !double.IsFinite(squaredErrors + mass) || squaredErrors is < 0 or > 201 ||
            mass is < 0 or > 201 || mass > Count + .01) throw new InvalidDataException();
        for (int i = 0; i < N; i++)
        {
            b[i] = reader.ReadDouble();
            if (!double.IsFinite(b[i]) || Math.Abs(b[i]) > mass * .5 + .01) throw new InvalidDataException();
            for (int j = 0; j <= i; j++)
            {
                double v = reader.ReadDouble();
                if (!double.IsFinite(v) || v < (i == j ? .999999 : 0) || v > mass + Lambda + .01)
                    throw new InvalidDataException();
                a[i * N + j] = a[j * N + i] = v;
            }
        }
        Span<double> lower = stackalloc double[N * N];
        if (!Factor(lower)) throw new InvalidDataException();
    }
}

internal sealed class ApplicationHistory
{
    internal long LastSeen, ExemptUntil, CpuCooldown, MemoryCooldown;
    internal int YieldWins, EfficiencyWins, Setbacks, MemoryRebounds, MemoryStable;
    // Beta(1, 4) prior. A single disrupted sample is not enough to infer a chronic problem.
    internal double ReboundRisk => (1d + MemoryRebounds) / (5d + MemoryRebounds + MemoryStable);

    internal void Write(BinaryWriter writer)
    {
        writer.Write(LastSeen); writer.Write(ExemptUntil); writer.Write(CpuCooldown); writer.Write(MemoryCooldown);
        writer.Write(YieldWins); writer.Write(EfficiencyWins); writer.Write(Setbacks);
        writer.Write(MemoryRebounds); writer.Write(MemoryStable);
    }

    internal static ApplicationHistory Read(BinaryReader reader, long utc)
    {
        var p = new ApplicationHistory
        {
            LastSeen = reader.ReadInt64(), ExemptUntil = reader.ReadInt64(),
            CpuCooldown = reader.ReadInt64(), MemoryCooldown = reader.ReadInt64(),
            YieldWins = reader.ReadInt32(), EfficiencyWins = reader.ReadInt32(), Setbacks = reader.ReadInt32(),
            MemoryRebounds = reader.ReadInt32(), MemoryStable = reader.ReadInt32()
        };
        if (p.LastSeen <= 0 || p.LastSeen > utc + 86400 || p.ExemptUntil < 0 || p.CpuCooldown < 0 ||
            p.MemoryCooldown < 0 || Math.Max(p.ExemptUntil, Math.Max(p.CpuCooldown, p.MemoryCooldown)) > utc + 31 * 86400 ||
            p.YieldWins is < 0 or > 1_000_000 || p.EfficiencyWins is < 0 or > 1_000_000 ||
            p.Setbacks is < 0 or > 1_000_000 || p.MemoryRebounds is < 0 or > 1_000_000 ||
            p.MemoryStable is < 0 or > 1_000_000) throw new InvalidDataException();
        return p;
    }
}

/// <summary>
/// The learner is deliberately independent from the mandatory write-ahead restoration journal.
/// A stale or corrupt model can never grant an aggressive action or authorize WAL recovery.
/// </summary>
internal sealed class AdaptiveModel
{
    private const uint Magic = 0x34444d50; // PMD4
    private const ushort Schema = 1;
    private const int Capacity = 256;
    private readonly Dictionary<Guid, ApplicationHistory> applications = new();
    private readonly ContextModel[] arms = [new(), new(), new()];
    internal int Windows { get; private set; }
    internal int FeedbackCount { get; private set; }
    internal int BadStreak { get; private set; }
    internal int Rollbacks { get; private set; }
    internal long SavedAt { get; private set; }
    internal Estimate Predict(LearningAction action, in DecisionContext x) => arms[(int)action].Predict(x);
    internal int Samples(LearningAction action) => arms[(int)action].Count;

    internal bool Observe(LearningAction action, in DecisionContext x, double reward, double weight)
    {
        if (!arms[(int)action].Update(x, reward, weight)) return false;
        Windows = Math.Min(1_000_000_000, Windows + 1);
        if (action != LearningAction.Observe)
        {
            BadStreak = reward <= -.08 ? BadStreak + 1 : 0;
            if (BadStreak >= 3)
            {
                // Retain the natural drift baseline and all user exclusions. Drop positive promotion evidence.
                arms[1].Reset(); arms[2].Reset();
                foreach (var p in applications.Values) p.YieldWins = p.EfficiencyWins = 0;
                BadStreak = 0;
                Rollbacks++;
            }
        }
        return true;
    }

    internal void Negative() => FeedbackCount = Math.Min(1_000_000_000, FeedbackCount + 1);
    internal void ForgetResults(long utc)
    {
        foreach (var arm in arms) arm.Reset();
        Windows = 0;
        // User exclusions, setbacks, safety cooldowns, rebound estimates and the count of
        // manual feedback are independent of the CPU policy's promotion evidence.
        var expired = new List<Guid>();
        foreach (var pair in applications)
        {
            var p = pair.Value;
            p.YieldWins = p.EfficiencyWins = 0;
            if (p.ExemptUntil <= utc && p.CpuCooldown <= utc && p.MemoryCooldown <= utc &&
                p.Setbacks == 0 && p.MemoryRebounds == 0 && p.MemoryStable == 0)
                expired.Add(pair.Key);
        }
        foreach (var key in expired) applications.Remove(key);
    }
    internal ApplicationHistory? Find(Guid key) => applications.GetValueOrDefault(key);
    internal ApplicationHistory? Ensure(Guid key, long utc)
    {
        if (key == Guid.Empty) return null;
        if (!applications.TryGetValue(key, out var p))
        {
            if (applications.Count >= Capacity)
            {
                long oldest = long.MaxValue;
                Guid victim = default;
                foreach (var pair in applications)
                {
                    var a = pair.Value;
                    if (a.ExemptUntil <= utc && a.CpuCooldown <= utc && a.MemoryCooldown <= utc && a.LastSeen < oldest)
                    { oldest = a.LastSeen; victim = pair.Key; }
                }
                if (victim == Guid.Empty) return null; // Never evict a live opt-out.
                applications.Remove(victim);
            }
            applications.Add(key, p = new());
        }
        p.LastSeen = utc;
        return p;
    }

    private static uint Crc32C(ReadOnlySpan<byte> bytes)
    {
        uint crc = uint.MaxValue;
        foreach (byte b in bytes)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0x82F63B78u : 0u);
        }
        return ~crc;
    }

    internal byte[] Export(long utc)
    {
        using var stream = new MemoryStream(2048 + applications.Count * 68);
        using var writer = new BinaryWriter(stream);
        writer.Write(Magic); writer.Write(Schema); writer.Write((ushort)DecisionContext.Size);
        writer.Write(utc); writer.Write(Windows); writer.Write(FeedbackCount); writer.Write(BadStreak); writer.Write(Rollbacks);
        foreach (var a in arms) a.Write(writer);
        writer.Write(applications.Count);
        Span<byte> id = stackalloc byte[16];
        foreach (var pair in applications)
        {
            pair.Key.TryWriteBytes(id);
            writer.Write(id);
            pair.Value.Write(writer);
        }
        writer.Flush();
        writer.Write(Crc32C(stream.GetBuffer().AsSpan(0, (int)stream.Length)));
        writer.Flush();
        return stream.ToArray();
    }

    internal static AdaptiveModel Import(byte[] data, long utc)
    {
        if (data.Length is < 32 or > 49152 || BitConverter.ToUInt32(data, data.Length - 4) != Crc32C(data.AsSpan(0, data.Length - 4)))
            throw new InvalidDataException();
        using var stream = new MemoryStream(data, 0, data.Length - 4, false);
        using var reader = new BinaryReader(stream);
        if (reader.ReadUInt32() != Magic || reader.ReadUInt16() != Schema || reader.ReadUInt16() != DecisionContext.Size)
            throw new InvalidDataException();
        var model = new AdaptiveModel { SavedAt = reader.ReadInt64(), Windows = reader.ReadInt32(),
            FeedbackCount = reader.ReadInt32(), BadStreak = reader.ReadInt32(), Rollbacks = reader.ReadInt32() };
        if (model.SavedAt <= 0 || model.SavedAt > utc + 86400 || model.Windows is < 0 or > 1_000_000_000 ||
            model.FeedbackCount is < 0 or > 1_000_000_000 || model.BadStreak is < 0 or > 2 ||
            model.Rollbacks is < 0 or > 1_000_000) throw new InvalidDataException();
        bool stale = utc - model.SavedAt > 7 * 86400;
        foreach (var arm in model.arms)
        {
            arm.Read(reader);
            if (stale) arm.Reset();
        }
        int n = reader.ReadInt32();
        if (n is < 0 or > Capacity) throw new InvalidDataException();
        for (int i = 0; i < n; i++)
        {
            Guid id = new(reader.ReadBytes(16));
            var p = ApplicationHistory.Read(reader, utc);
            if (utc - p.LastSeen > 30 * 86400 && p.ExemptUntil <= utc) continue;
            if (stale || utc - p.LastSeen > 7 * 86400) p.YieldWins = p.EfficiencyWins = 0;
            if (id == Guid.Empty || !model.applications.TryAdd(id, p)) throw new InvalidDataException();
        }
        if (stream.Position != stream.Length) throw new InvalidDataException();
        return model;
    }
}

/// <summary>Coalescing single writer; model snapshots never block the fast loop on disk or DPAPI.</summary>
internal sealed class ModelStore : IDisposable
{
    private readonly object gate = new();
    private readonly string file;
    private byte[]? next;
    private long nextTime, lastBackupDay = -1;
    private bool writing, mirrorNext, resetNext, finishReset;
    internal volatile bool Failed, ResetPending, ResetFailed;
    internal bool Recovered { get; private set; }
    internal bool Invalid { get; private set; }

    internal ModelStore(string folder) => file = Path.Combine(folder, "brain-model.bin");
    private string Slot(long day) => file + "." + (day % 7);
    private string ResetMarker => file + ".reset";

    internal AdaptiveModel Load(long utc)
    {
        // At any point between the first and last durable replacement the reset marker is
        // authoritative. In particular, a pre-reset backup must never re-enable an escalation.
        if (File.Exists(ResetMarker))
        {
            try
            {
                var safe = AdaptiveModel.Import(BrainFile.Read(ResetMarker), utc);
                finishReset = Recovered = true;
                return safe;
            }
            catch (Exception)
            {
                Invalid = true;
                return new AdaptiveModel();
            }
        }
        bool invalid = false;
        if (File.Exists(file))
        {
            try { return AdaptiveModel.Import(BrainFile.Read(file), utc); }
            catch (Exception) { invalid = true; }
        }
        AdaptiveModel? best = null;
        for (int i = 0; i < 7; i++)
        {
            string copy = Slot(i);
            if (!File.Exists(copy)) continue;
            try
            {
                var model = AdaptiveModel.Import(BrainFile.Read(copy), utc);
                if (best == null || model.SavedAt > best.SavedAt) best = model;
            }
            catch (Exception) { invalid = true; }
        }
        Recovered = best != null;
        Invalid = invalid && !Recovered;
        return best ?? new AdaptiveModel();
    }

    internal void Enqueue(byte[] snapshot, long utc, bool mirror, bool reset = false)
    {
        lock (gate)
        {
            next = snapshot; nextTime = utc;
            // A later baseline update must not swallow a pending user exclusion.
            mirrorNext |= mirror;
            if (reset) { ResetPending = true; resetNext = true; }
            if (writing) return;
            writing = true;
            ThreadPool.UnsafeQueueUserWorkItem(static (ModelStore self) => self.Drain(), this, preferLocal: false);
        }
    }

    private void Drain()
    {
        while (true)
        {
            byte[] data;
            long utc;
            bool mirror, reset;
            lock (gate)
            {
                if (next == null) { writing = false; Monitor.PulseAll(gate); return; }
                data = next; next = null; utc = nextTime;
                mirror = mirrorNext; mirrorNext = false;
                reset = resetNext || finishReset;
                resetNext = false;
            }
            try
            {
                if (reset)
                {
                    finishReset = true;
                    BrainFile.Replace(ResetMarker, data, true);
                }
                BrainFile.Replace(file, data, true);
                long day = utc / 86400;
                if (reset)
                {
                    // Match every daily fallback to the new state before removing the marker.
                    // All writes run on this single background worker, including disposal drain.
                    for (int i = 0; i < 7; i++) BrainFile.Replace(Slot(i), data, true);
                    File.Delete(ResetMarker);
                    lastBackupDay = day;
                    finishReset = ResetFailed = false;
                }
                else if (mirror || day != lastBackupDay)
                {
                    BrainFile.Replace(Slot(day), data, true);
                    lastBackupDay = day;
                }
                Failed = false;
            }
            catch (Exception) { Failed = true; if (reset) ResetFailed = true; }
            finally
            {
                if (reset) lock (gate) ResetPending = resetNext;
            }
        }
    }

    public void Dispose()
    {
        lock (gate) while (writing) Monitor.Wait(gate);
    }
}
