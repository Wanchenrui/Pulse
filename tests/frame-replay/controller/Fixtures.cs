#nullable enable
using System.Diagnostics;
using System.Text;

namespace Pulse;

// Each trial starts empty and ends before any restart. The production serializers
// still run, but there is no live journal, model or process to read or overwrite.
internal static class OfflineFiles
{
    internal static readonly string Root = Path.Combine(AppContext.BaseDirectory, "synthetic-" + Guid.NewGuid().ToString("N"));
    internal static readonly Dictionary<string, byte[]> Writes = new();
    private static void Store(string path, byte[] bytes)
    {
        if (Path.GetDirectoryName(path) != Root) throw new InvalidOperationException("Unexpected test output");
        Writes[path] = bytes;
    }

    internal static void Save(string path, byte[] bytes, bool protect) => Store(path, bytes);
    internal static void Append(string path, string value, Encoding encoding) => Store(path, encoding.GetBytes(value));
}

// Only reversible priority hints are simulated. More invasive changes fail the test.
internal static class JobNative
{
    internal const uint Normal = 0x20, YieldedIo = 1, DefaultIo = 2, ShieldMemory = 3, DefaultMemory = 5;
    internal static bool MemoryTest;
    internal static uint Original = 5;
    internal static int Prepared, Applied, Restored, ManualPid, RefusedPid, FailedPid;

    internal static void Clear() => Prepared = Applied = Restored = ManualPid = RefusedPid = FailedPid = 0;
    internal static uint[] EfficiencySets() => [];
    internal static JobResult RetargetCpuSets(JobLease lease, uint[] ids, Func<bool> checkpoint, out bool attemptedSet) =>
        throw new InvalidOperationException("Unexpected CPU set change");

    internal static JobChange ReadCurrentQos(int pid, long birth, string path, out uint priority, out uint memory,
        out uint io, out uint control, out uint power)
    {
        priority = 0x8000;
        memory = io = control = power = 0;
        if (MemoryTest)
        {
            priority = Normal;
            memory = Original;
            io = 2;
            return JobChange.Priority | JobChange.Memory | JobChange.Io;
        }
        return JobChange.Priority;
    }

    internal static JobLease? Prepare(JobRecord row, uint[] ids, long now, bool softOnly = false)
    {
        if (!softOnly) throw new InvalidOperationException("Unexpected escalation");
        Prepared++;
        if (RefusedPid == row.Id) return null;
        return new JobLease
        {
            Pid = row.Id, Birth = row.Birth, Name = row.Name, Path = row.ImagePath(),
            OwnedMask = JobChange.Priority, PendingMask = JobChange.Priority, Start = now, LastBusy = now
        };
    }

    internal static JobResult Apply(JobLease lease, int expectedForeground, bool requireNotForeground = true)
    {
        if (lease.Pid is < 900020 or > 900120 || lease.Pid == expectedForeground)
            throw new InvalidOperationException("Unexpected target");
        if (FailedPid == lease.Pid) return JobResult.Retry;
        Applied++;
        if (MemoryTest)
        {
            if (lease.Kind != LeaseKind.MemoryShield || lease.OwnedMask != JobChange.Memory ||
                lease.IntendedMemory != 4 || lease.OriginalMemory != 5 || !lease.PendingAcquisition ||
                !requireNotForeground || !lease.Valid()) throw new InvalidOperationException("Unexpected memory action");
            lease.PreviousMemory = lease.IntendedMemory;
            lease.PreviousAppliedMask = lease.Applied = JobChange.Memory;
            lease.PendingMask = 0;
            return JobResult.Ok;
        }
        lease.PreviousPriority = lease.IntendedPriority;
        lease.PreviousAppliedMask = lease.Applied = JobChange.Priority;
        lease.PendingMask = 0;
        return JobResult.Ok;
    }

    internal static JobResult Inspect(JobLease lease) => lease.Pid == ManualPid ? JobResult.Manual : JobResult.Ok;
    internal static JobResult Restore(JobLease lease) { Restored++; return JobResult.Ok; }
}

internal sealed partial class PresentListener
{
    private int left, right;
    private long time;
    internal int SyntheticBlocks { get; private set; }
    internal static PresentListener SyntheticSource() => new(new ReplayOnly());
    internal void CloseSyntheticSource() => controlWake.Dispose();

    // Copy the same raw presents as the policy sampler, but feed the accumulator
    // at <=100 ms intervals. Never reuse a rolling 3 s statistic as an SPRT block.
    internal void FeedSynthetic(double[] frames, int length, long sampleQpc, in ContextIdentity id,
        HybridJobScheduler scheduler, SeqLockBus bus)
    {
        long frequency = Stopwatch.Frequency;
        while (time < sampleQpc)
        {
            time = Math.Min(time + frequency / 10, sampleQpc);
            double now = time * 1000d / frequency;
            while (left < length && frames[left] < now - 3000) left++;
            while (right < length && frames[right] <= now) right++;
            int count = right - left;
            if (count < 3 || frames[right - 1] - frames[left] < 220) continue;
            // A common origin shift keeps the four seconds of pre-roll positive.
            for (int i = 0; i < count; i++) scratch[i] = (long)Math.Round((frames[left + i] + 5000) * frequency / 1000);
            FeedBlocks(scratch, count, time + 5 * frequency, id.Pid, id.Birth, id.Epoch, scheduler.LeaseEpoch,
                id.Chain, false, false, EvValid, 0);
            while (TryDequeueBlock(out var item))
            {
                if (item.Evidence != EvValid) throw new InvalidOperationException("Unexpected invalid raw block");
                SyntheticBlocks++;
                var block = new FrameBlock
                {
                    BlockId = item.BlockId, StartQpc = item.StartQpc, EndQpc = item.EndQpc,
                    ForegroundEpoch = item.ForegroundEpoch, LeaseEpoch = item.LeaseEpoch, SwapChain = item.SwapChain,
                    Birth = item.Birth, Pid = item.Pid, FrameCount = item.FrameCount, Exceedances = item.Exceedances,
                    Slowest1PctMeanMs = item.Slowest1PctMeanMs, PhiBlock = item.PhiBlock, Evidence = (FrameEvidence)item.Evidence
                };
                bus.PublishFrameBlock(block);
            }
            long saved = ControllerReplay.Clock;
            ControllerReplay.Clock = (long)Math.Round(now);
            scheduler.DrainSprtBlocks(id.Stage);
            ControllerReplay.Clock = saved;
        }
    }
}
