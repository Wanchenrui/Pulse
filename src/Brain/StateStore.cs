#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Pulse;

/// <summary>
/// Durable, same-directory replacement. The process, governor, and power journals use
/// user-scoped DPAPI. A torn, untrusted or malformed journal blocks new changes.
/// </summary>
internal static unsafe class BrainFile
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { internal int Length; internal byte* Data; }

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int MoveFileExW(string source, string dest, uint flags);
    [DllImport("crypt32.dll")]
    private static extern int CryptProtectData(ref Blob data, nint label, nint entropy, nint reserved, nint prompt, uint flags, out Blob result);
    [DllImport("crypt32.dll")]
    private static extern int CryptUnprotectData(ref Blob data, nint label, nint entropy, nint reserved, nint prompt, uint flags, out Blob result);
    [DllImport("kernel32.dll")] private static extern nint LocalFree(nint data);

    private static byte[] Protect(byte[] source, bool decrypt)
    {
        fixed (byte* p = source)
        {
            var input = new Blob { Data = p, Length = source.Length };
            Blob output;
            int ok = decrypt ? CryptUnprotectData(ref input, 0, 0, 0, 0, 1, out output)
                             : CryptProtectData(ref input, 0, 0, 0, 0, 1, out output);
            if (ok == 0 || output.Data == null) throw new InvalidDataException("本机凭据无法验证本地状态");
            try
            {
                if (output.Length is <= 0 or > 262144) throw new InvalidDataException();
                return new ReadOnlySpan<byte>(output.Data, output.Length).ToArray();
            }
            finally { LocalFree((nint)output.Data); }
        }
    }

    internal static void Replace(string path, byte[] content, bool protect)
    {
        byte[] bytes = protect ? Protect(content, false) : content;
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".new";
        try
        {
            using (var f = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                f.Write(bytes);
                f.Flush(true);
            }
            if (MoveFileExW(temporary, path, 1 | 8) == 0) throw new IOException("本地记录未能原子提交");
        }
        finally { try { File.Delete(temporary); } catch (IOException) { } }
    }

    internal static byte[] Read(string path)
    {
        var file = new FileInfo(path);
        if (file.Length is <= 0 or > 262144) throw new InvalidDataException();
        return Protect(File.ReadAllBytes(path), true);
    }
}

/// <summary>
/// Unified LeaseStore v3 (Magic 0x504C5303): stores at most one 3-value lease record
/// (Original, PreviousApplied, Intended) + PendingMask per (Pid, Birth) across all layers,
/// plus the persistent HealedInstances ledger (up to 256 live entries).
/// </summary>
internal sealed class LeaseStore
{
    internal const int Limit = 64;
    internal const int MaxHealed = 256;
    internal const int Magic = 0x504C5303;
    private readonly string file;
    internal bool Blocked { get; private set; }
    internal bool SchemaUnknown { get; private set; }
    internal readonly List<(int Pid, long Birth)> HealedInstances = new(32);

    internal LeaseStore(string directory) { file = Path.Combine(directory, "smart-leases.wal"); }

    private static void WriteIds(BinaryWriter writer, uint[] ids)
    {
        writer.Write((byte)ids.Length);
        foreach (uint id in ids) writer.Write(id);
    }

    private static uint[] ReadIds(BinaryReader reader)
    {
        int count = reader.ReadByte();
        if (count > 64) throw new InvalidDataException();
        if (count == 0) return Array.Empty<uint>();
        uint[] ids = new uint[count];
        for (int i = 0; i < count; i++) ids[i] = reader.ReadUInt32();
        return ids;
    }

    internal int SkippedExempt { get; private set; }
    internal bool Load(List<JobLease> leases) => Load(leases, null);

    internal bool Load(List<JobLease> leases, HashSet<(int Pid, long Birth)>? healedOut)
    {
        leases.Clear();
        HealedInstances.Clear();
        healedOut?.Clear();
        Blocked = SchemaUnknown = false;
        SkippedExempt = 0;
        if (!File.Exists(file)) return true;
        try
        {
            using var bytes = new MemoryStream(BrainFile.Read(file), false);
            using var reader = new BinaryReader(bytes, Encoding.UTF8);
            int magic = reader.ReadInt32();
            if (magic != Magic)
            {
                SchemaUnknown = true;
                Blocked = true;
                return false;
            }
            int count = reader.ReadInt32();
            if (count is < 0 or > Limit) throw new InvalidDataException();
            var unique = new HashSet<(int, long)>();
            for (int i = 0; i < count; i++)
            {
                var l = new JobLease
                {
                    Pid = reader.ReadInt32(),
                    Birth = reader.ReadInt64(),
                    Path = reader.ReadString(),
                    Kind = (LeaseKind)reader.ReadByte(),
                    OwnedMask = (JobChange)reader.ReadByte(),
                    PendingMask = (JobChange)reader.ReadByte(),
                    PreviousAppliedMask = (JobChange)reader.ReadByte(),
                    OriginalPriority = reader.ReadUInt32(),
                    PreviousPriority = reader.ReadUInt32(),
                    IntendedPriority = reader.ReadUInt32(),
                    OriginalMemory = reader.ReadUInt32(),
                    PreviousMemory = reader.ReadUInt32(),
                    IntendedMemory = reader.ReadUInt32(),
                    OriginalIo = reader.ReadUInt32(),
                    PreviousIo = reader.ReadUInt32(),
                    IntendedIo = reader.ReadUInt32(),
                    OriginalPowerCtrl = reader.ReadUInt32(),
                    OriginalPowerState = reader.ReadUInt32(),
                    PreviousPowerCtrl = reader.ReadUInt32(),
                    PreviousPowerState = reader.ReadUInt32(),
                    IntendedPowerCtrl = reader.ReadUInt32(),
                    IntendedPowerState = reader.ReadUInt32(),
                    OriginalCpuSets = ReadIds(reader),
                    PreviousCpuSets = ReadIds(reader),
                    IntendedCpuSets = ReadIds(reader),
                    Releasing = true
                };
                l.Name = Path.GetFileName(l.Path);
                // After a reboot or restart, self PID could match an old entry; never touch self.
                if (l.Pid == Environment.ProcessId) continue;
                // Old 3.0 memory adjustments may name newly protected helpers. Never open them
                // for mutation, even for recovery. Their process-local hints expire with the process.
                bool exempt = JobSafety.NewlyExempt(l.Name);
                if (!l.Valid(exempt) || !unique.Add((l.Pid, l.Birth))) throw new InvalidDataException();
                if (exempt) { SkippedExempt++; continue; }
                leases.Add(l);
            }
            int healedCount = reader.ReadInt32();
            if (healedCount is < 0 or > MaxHealed) throw new InvalidDataException();
            for (int i = 0; i < healedCount; i++)
            {
                int pid = reader.ReadInt32();
                long birth = reader.ReadInt64();
                if (pid <= 0 || birth <= 0) throw new InvalidDataException();
                HealedInstances.Add((pid, birth));
                healedOut?.Add((pid, birth));
            }
            if (bytes.Position != bytes.Length) throw new InvalidDataException();
            return true;
        }
        catch (Exception)
        {
            leases.Clear();
            HealedInstances.Clear();
            healedOut?.Clear();
            Blocked = true;
            return false;
        }
    }

    internal bool Save(List<JobLease> leases) => Save(leases, null);

    internal bool Save(List<JobLease> leases, IReadOnlyCollection<(int Pid, long Birth)>? healed)
    {
        if (Blocked || leases.Count > Limit) return false;
        if (healed != null)
        {
            HealedInstances.Clear();
            int taken = 0;
            foreach (var h in healed)
            {
                if (h.Pid <= 0 || h.Birth <= 0) continue;
                HealedInstances.Add(h);
                if (++taken >= MaxHealed) break;
            }
        }
        try
        {
            using var bytes = new MemoryStream(4096);
            using var writer = new BinaryWriter(bytes, Encoding.UTF8);
            writer.Write(Magic);
            writer.Write(leases.Count);
            foreach (var l in leases)
            {
                if (!l.Valid()) return false;
                writer.Write(l.Pid);
                writer.Write(l.Birth);
                writer.Write(l.Path);
                writer.Write((byte)l.Kind);
                writer.Write((byte)l.OwnedMask);
                writer.Write((byte)l.PendingMask);
                writer.Write((byte)l.PreviousAppliedMask);
                writer.Write(l.OriginalPriority);
                writer.Write(l.PreviousPriority);
                writer.Write(l.IntendedPriority);
                writer.Write(l.OriginalMemory);
                writer.Write(l.PreviousMemory);
                writer.Write(l.IntendedMemory);
                writer.Write(l.OriginalIo);
                writer.Write(l.PreviousIo);
                writer.Write(l.IntendedIo);
                writer.Write(l.OriginalPowerCtrl);
                writer.Write(l.OriginalPowerState);
                writer.Write(l.PreviousPowerCtrl);
                writer.Write(l.PreviousPowerState);
                writer.Write(l.IntendedPowerCtrl);
                writer.Write(l.IntendedPowerState);
                WriteIds(writer, l.OriginalCpuSets);
                WriteIds(writer, l.PreviousCpuSets);
                WriteIds(writer, l.IntendedCpuSets);
            }
            writer.Write(HealedInstances.Count);
            foreach (var h in HealedInstances)
            {
                writer.Write(h.Pid);
                writer.Write(h.Birth);
            }
            writer.Flush();
            BrainFile.Replace(file, bytes.ToArray(), true);
            return true;
        }
        catch (Exception) { return false; }
    }
}

internal enum GovernorEntryState : byte
{
    AssignmentPending = 1,
    Assigned = 2,
    Terminated = 3
}

internal sealed class GovernorEntry
{
    internal int Pid;
    internal long Birth;
    internal string Path = "";
    internal GovernorEntryState State;
    internal bool MayBeCapped;
}

/// <summary>DPAPI pre-assignment journal for the Win32 Job Object PI Rate Governor (Magic 0x474F5603).</summary>
internal sealed class GovernorStore
{
    internal const int Magic = 0x474F5603;
    internal const int Limit = 64;
    private readonly string file;
    internal bool Blocked { get; private set; }
    internal bool SchemaUnknown { get; private set; }

    internal GovernorStore(string directory) { file = Path.Combine(directory, "governor.wal"); }

    internal bool Load(List<GovernorEntry> entries)
    {
        entries.Clear();
        Blocked = SchemaUnknown = false;
        if (!File.Exists(file)) return true;
        try
        {
            using var bytes = new MemoryStream(BrainFile.Read(file), false);
            using var reader = new BinaryReader(bytes, Encoding.UTF8);
            int magic = reader.ReadInt32();
            if (magic != Magic)
            {
                SchemaUnknown = true;
                Blocked = true;
                return false;
            }
            int count = reader.ReadInt32();
            if (count is < 0 or > Limit) throw new InvalidDataException();
            for (int i = 0; i < count; i++)
            {
                var e = new GovernorEntry
                {
                    Pid = reader.ReadInt32(),
                    Birth = reader.ReadInt64(),
                    Path = reader.ReadString(),
                    State = (GovernorEntryState)reader.ReadByte(),
                    MayBeCapped = reader.ReadBoolean()
                };
                if (e.Pid <= 0 || e.Birth <= 0 || e.Path.Length is < 4 or > 1024
                    || e.State is < GovernorEntryState.AssignmentPending or > GovernorEntryState.Terminated)
                    throw new InvalidDataException();
                entries.Add(e);
            }
            if (bytes.Position != bytes.Length) throw new InvalidDataException();
            return true;
        }
        catch (Exception)
        {
            entries.Clear();
            Blocked = true;
            return false;
        }
    }

    internal bool Save(List<GovernorEntry> entries)
    {
        if (Blocked || entries.Count > Limit) return false;
        try
        {
            using var bytes = new MemoryStream(2048);
            using var writer = new BinaryWriter(bytes, Encoding.UTF8);
            writer.Write(Magic);
            writer.Write(entries.Count);
            foreach (var e in entries)
            {
                writer.Write(e.Pid);
                writer.Write(e.Birth);
                writer.Write(e.Path);
                writer.Write((byte)e.State);
                writer.Write(e.MayBeCapped);
            }
            writer.Flush();
            BrainFile.Replace(file, bytes.ToArray(), true);
            return true;
        }
        catch (Exception) { return false; }
    }

    internal int VerifyReleased()
    {
        var entries = new List<GovernorEntry>();
        if (!Load(entries)) return SchemaUnknown ? 37 : 33;
        foreach (var e in entries)
        {
            if (e.MayBeCapped && !JobSafety.Gone(e.Pid, e.Birth, e.Path)) return 35;
        }
        return 0;
    }
}

/// <summary>
/// Unified 7-slot power-overlay WAL record (Magic 0x50575203).
/// Slot indices: [0]=PROCFREQMAX, [1]=PROCFREQMAX1, [2]=PERFBOOSTMODE,
/// [3]=CPMINCORES, [4]=CPMINCORES1, [5]=SHORTSCHEDPOLICY, [6]=PERFCHECK.
/// </summary>
internal sealed class PowerOverlayState
{
    internal const int SlotCount = 7;
    internal const int Magic = 0x50575203;
    internal const uint ThermalMask = 0b0000_0111; // slots 0..2
    internal const uint OverlayMask = 0b0111_1000; // slots 3..6

    internal Guid SchemeGuid;
    internal ulong Generation;
    internal byte Phase;          // 0=Clean, 1=PendingWrite, 2=Active, 3=Releasing
    internal byte ReapplyPending; // 1 = PowerSetActiveScheme still needs verification
    internal uint SupportedMask;
    internal uint OwnedMask;
    internal uint PendingMask;
    internal byte PreviousThermalStage;
    internal byte IntendedThermalStage;
    internal readonly uint[] Baseline = new uint[SlotCount];
    internal readonly uint[] PreviousApplied = new uint[SlotCount];
    internal readonly uint[] Intended = new uint[SlotCount];

    internal PowerOverlayState Clone()
    {
        var c = new PowerOverlayState
        {
            SchemeGuid = SchemeGuid,
            Generation = Generation,
            Phase = Phase,
            ReapplyPending = ReapplyPending,
            SupportedMask = SupportedMask,
            OwnedMask = OwnedMask,
            PendingMask = PendingMask,
            PreviousThermalStage = PreviousThermalStage,
            IntendedThermalStage = IntendedThermalStage
        };
        Array.Copy(Baseline, c.Baseline, SlotCount);
        Array.Copy(PreviousApplied, c.PreviousApplied, SlotCount);
        Array.Copy(Intended, c.Intended, SlotCount);
        return c;
    }
}

internal sealed class PowerOverlayStore
{
    private readonly string file;
    internal bool Blocked { get; private set; }
    internal bool SchemaUnknown { get; private set; }

    internal PowerOverlayStore(string directory) { file = Path.Combine(directory, "power-overlay.wal"); }

    internal bool Load(out PowerOverlayState? state)
    {
        state = null;
        Blocked = SchemaUnknown = false;
        if (!File.Exists(file)) return true;
        try
        {
            using var bytes = new MemoryStream(BrainFile.Read(file), false);
            using var reader = new BinaryReader(bytes, Encoding.UTF8);
            int magic = reader.ReadInt32();
            if (magic != PowerOverlayState.Magic)
            {
                SchemaUnknown = true;
                Blocked = true;
                return false;
            }
            var s = new PowerOverlayState
            {
                SchemeGuid = new Guid(reader.ReadBytes(16)),
                Generation = reader.ReadUInt64(),
                Phase = reader.ReadByte(),
                ReapplyPending = reader.ReadByte(),
                SupportedMask = reader.ReadUInt32(),
                OwnedMask = reader.ReadUInt32(),
                PendingMask = reader.ReadUInt32(),
                PreviousThermalStage = reader.ReadByte(),
                IntendedThermalStage = reader.ReadByte()
            };
            if (s.PreviousThermalStage > 4 || s.IntendedThermalStage > 4 || s.Phase > 3 || s.ReapplyPending > 1)
                throw new InvalidDataException();
            for (int i = 0; i < PowerOverlayState.SlotCount; i++) s.Baseline[i] = reader.ReadUInt32();
            for (int i = 0; i < PowerOverlayState.SlotCount; i++) s.PreviousApplied[i] = reader.ReadUInt32();
            for (int i = 0; i < PowerOverlayState.SlotCount; i++) s.Intended[i] = reader.ReadUInt32();
            if (bytes.Position != bytes.Length) throw new InvalidDataException();
            state = s;
            return true;
        }
        catch (Exception)
        {
            Blocked = true;
            return false;
        }
    }

    internal bool Save(PowerOverlayState state)
    {
        if (Blocked) return false;
        try
        {
            using var bytes = new MemoryStream(256);
            using var writer = new BinaryWriter(bytes, Encoding.UTF8);
            writer.Write(PowerOverlayState.Magic);
            writer.Write(state.SchemeGuid.ToByteArray());
            writer.Write(state.Generation);
            writer.Write(state.Phase);
            writer.Write(state.ReapplyPending);
            writer.Write(state.SupportedMask);
            writer.Write(state.OwnedMask);
            writer.Write(state.PendingMask);
            writer.Write(state.PreviousThermalStage);
            writer.Write(state.IntendedThermalStage);
            for (int i = 0; i < PowerOverlayState.SlotCount; i++) writer.Write(state.Baseline[i]);
            for (int i = 0; i < PowerOverlayState.SlotCount; i++) writer.Write(state.PreviousApplied[i]);
            for (int i = 0; i < PowerOverlayState.SlotCount; i++) writer.Write(state.Intended[i]);
            writer.Flush();
            BrainFile.Replace(file, bytes.ToArray(), true);
            return true;
        }
        catch (Exception) { return false; }
    }
}

internal sealed class AutoQuarantine
{
    private const long DaySeconds = 24L * 60 * 60;
    private const long CooldownSeconds = 5L * 60;
    private readonly Dictionary<string, long> entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> cooldowns = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> priorTrips = new(StringComparer.OrdinalIgnoreCase);
    private readonly string file;
    internal bool Failed { get; private set; }

    internal AutoQuarantine(string directory)
    {
        file = Path.Combine(directory, "auto-quarantine.bin");
        if (!File.Exists(file)) return;
        try
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            using var reader = new BinaryReader(new MemoryStream(BrainFile.Read(file), false), Encoding.UTF8);
            int count = reader.ReadInt32();
            if (count is < 0 or > 512) throw new InvalidDataException();
            for (int i = 0; i < count; i++)
            {
                string exe = reader.ReadString();
                long until = reader.ReadInt64();
                if (exe.Length <= 260 && until > now && until <= now + DaySeconds + 3600) entries[exe] = until;
            }
        }
        catch (Exception) { Failed = true; }
    }

    internal bool Contains(string exe)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (entries.TryGetValue(exe, out long until))
        {
            if (until > now) return true;
            entries.Remove(exe);
        }
        if (cooldowns.TryGetValue(exe, out long cd))
        {
            if (cd > now) return true;
            cooldowns.Remove(exe);
        }
        return false;
    }

    internal bool IsQuarantined24h(string exe)
    {
        if (!entries.TryGetValue(exe, out long until)) return false;
        if (until > DateTimeOffset.UtcNow.ToUnixTimeSeconds()) return true;
        entries.Remove(exe);
        return false;
    }

    /// <summary>
    /// Graduated SPRT rollback (Contract §5.6):
    /// 1st trip -> 5-minute cooldown; 2nd trip within 24 h -> 24-hour persisted quarantine.
    /// Returns true if escalated to 24-hour quarantine.
    /// </summary>
    internal bool RecordSprtTrip(string exe)
    {
        if (exe.Length == 0) return false;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (priorTrips.TryGetValue(exe, out long firstAt) && now - firstAt <= DaySeconds)
        {
            priorTrips.Remove(exe);
            cooldowns.Remove(exe);
            Add(exe);
            return true;
        }
        priorTrips[exe] = now;
        cooldowns[exe] = now + CooldownSeconds;
        return false;
    }

    internal void Add(string exe)
    {
        if (exe.Length == 0 || IsQuarantined24h(exe)) return;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var expired = new List<string>();
        foreach (var pair in entries) if (pair.Value <= now) expired.Add(pair.Key);
        foreach (var key in expired) entries.Remove(key);
        if (entries.Count >= 512) { Failed = true; return; }
        entries[exe] = now + DaySeconds;
        try
        {
            using var bytes = new MemoryStream();
            using var writer = new BinaryWriter(bytes, Encoding.UTF8);
            writer.Write(entries.Count);
            foreach (var pair in entries) { writer.Write(pair.Key); writer.Write(pair.Value); }
            writer.Flush();
            BrainFile.Replace(file, bytes.ToArray(), true);
        }
        catch (Exception) { Failed = true; }
    }
}

/// <summary>In-memory circular timeline with bounded JSONL replay. Persist only sanitized decision evidence.</summary>
internal sealed class BrainAudit : IDisposable
{
    private const int Limit = 100;
    private const long MaxFile = 1024 * 1024;
    private readonly DecisionTrace?[] ring = new DecisionTrace?[Limit];
    private readonly object gate = new();
    private readonly Queue<DecisionTrace>? pending;
    private bool writing;
    private volatile bool failed, overflow;
    private readonly string file;
    private int index, count;
    internal bool Logging = true;
    internal bool Failed => failed || overflow;
    internal string Scene = "Daily";

    internal BrainAudit(string directory, bool buffered = false)
    {
        if (buffered) pending = new Queue<DecisionTrace>(32);
        file = Path.Combine(directory, "DecisionTrace.jsonl");
        try
        {
            if (!File.Exists(file)) return;
            using var input = File.OpenRead(file);
            long length = input.Length;
            if (length > MaxFile + 65536) return;
            // A normal UTF-8 tail contains more than a full ring. If large or
            // malformed rows leave gaps, replay from the beginning exactly once.
            const int tail = 96 * 1024;
            if (length > tail)
            {
                Replay(input, length - tail);
                if (count == Limit) return;
                index = count = 0;
                Array.Clear(ring);
            }
            Replay(input, 0);
        }
        catch (Exception) { failed = true; }
    }

    private void Replay(Stream input, long offset)
    {
        input.Position = offset;
        using var reader = new StreamReader(input, Encoding.UTF8, detectEncodingFromByteOrderMarks: offset == 0, leaveOpen: true);
        if (offset != 0) reader.ReadLine(); // Never interpret a partial first record.
        while (reader.ReadLine() is string line)
        {
            if (line.Length is < 2 or > 16384) continue;
            try
            {
                var entry = JsonSerializer.Deserialize(line, Json.Default.DecisionTrace);
                if (entry != null && entry.Evidence is { Length: <= 32 }) Push(entry);
            }
            catch (JsonException) { } // Ignore a torn final line after a crash.
        }
    }

    private void Push(DecisionTrace entry)
    {
        lock (gate)
        {
            ring[index] = entry;
            index = (index + 1) % Limit;
            if (count < Limit) count++;
        }
    }

    internal DecisionTrace[] History(DecisionTrace? sent = null)
    {
        lock (gate)
        {
            // Compare identities under the same lock as the copy. Two decisions
            // may have equal timestamps, and the ring can wrap between samples.
            if (count == 0 || ReferenceEquals(sent, ring[(index + Limit - 1) % Limit])) return [];
            DecisionTrace[] result = new DecisionTrace[count];
            for (int i = 0; i < count; i++) result[i] = ring[(index + Limit - i - 1) % Limit]!;
            return result;
        }
    }

    internal static TracePoint Point(Sample s)
    {
        static double? Clean(double number) => double.IsFinite(number) ? Math.Round(number, 2) : null;
        return new TracePoint
        {
            Low = s.ForegroundFrames ? Clean(s.Low) : null,
            P99 = s.ForegroundFrames ? Clean(s.P99) : null,
            CpuTemp = Clean(s.CpuTemp),
            Dpc = Clean(s.Dpc)
        };
    }

    internal void Add(string rule, string action, string result, bool dry, string[] evidence,
        string target = "", int amount = 0, TracePoint? before = null, TracePoint? after = null,
        FeedbackReplay? replay = null)
    {
        var entry = new DecisionTrace
        {
            Time = DateTimeOffset.Now,
            Scene = Scene,
            Rule = rule,
            Action = action,
            Result = result,
            DryRun = dry,
            Evidence = evidence,
            Target = target,
            Count = amount,
            Replay = replay,
            Before = before,
            After = after
        };
        Push(entry);
        if (!Logging) return;
        if (pending == null) { Append(entry); return; }
        lock (pending)
        {
            // Only diagnostics use this buffer. Every change still commits its restoration
            // journal synchronously before a write, irrespective of diagnostic logging.
            if (pending.Count >= 256) { overflow = true; return; }
            pending.Enqueue(entry);
            if (writing) return;
            writing = true;
            ThreadPool.UnsafeQueueUserWorkItem(static (BrainAudit self) => self.Drain(), this, preferLocal: false);
        }
    }

    private void Drain()
    {
        while (true)
        {
            DecisionTrace item;
            lock (pending!)
            {
                if (pending.Count == 0) { writing = false; Monitor.PulseAll(pending); return; }
                item = pending.Dequeue();
            }
            Append(item);
        }
    }

    private void Append(DecisionTrace entry)
    {
        try
        {
            if (File.Exists(file) && new FileInfo(file).Length > MaxFile)
            {
                var tail = new Queue<string>(Limit);
                int size = 0;
                if (new FileInfo(file).Length < MaxFile + 65536)
                    foreach (string prior in File.ReadLines(file, Encoding.UTF8))
                    {
                        // The replay reader accepts up to 16 Ki characters. A
                        // longer diagnostic can be legitimate. Bound the whole
                        // retained tail in bytes and evict the oldest line first.
                        if (prior.Length is < 2 or > 16384) continue;
                        size += Encoding.UTF8.GetByteCount(prior) + 1;
                        while (tail.Count > 0 && (tail.Count >= Limit || size > MaxFile / 2))
                            size -= Encoding.UTF8.GetByteCount(tail.Dequeue()) + 1;
                        tail.Enqueue(prior);
                    }
                BrainFile.Replace(file, Encoding.UTF8.GetBytes(string.Join("\n", tail) + "\n"), false);
            }
            File.AppendAllText(file, JsonSerializer.Serialize(entry, Json.Default.DecisionTrace) + "\n", Encoding.UTF8);
            failed = false;
        }
        catch (Exception) { failed = true; }
    }

    public void Dispose()
    {
        if (pending == null) return;
        lock (pending) while (writing) Monitor.Wait(pending);
    }
}
