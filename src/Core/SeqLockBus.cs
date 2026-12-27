#nullable enable
using System;
using System.Threading;

namespace Pulse;

/// <summary>
/// Single-writer, lock-free sequence-lock plane for unmanaged telemetry snapshots.
/// </summary>
internal sealed class SeqPlane<T> where T : unmanaged
{
    long sequence;
    T payload;

    public long Sequence => Volatile.Read(ref sequence);

    public void Publish(in T next)
    {
        // Strict single non-reentrant writer per plane.
        Interlocked.Increment(ref sequence); // odd: write in progress
        payload = next;
        Interlocked.Increment(ref sequence); // even: write committed
    }

    public bool TryRead(out T result) => TryRead(out result, out _);

    // A caller that coalesces updates must observe the sequence belonging to
    // this copy, not the sequence of a later, concurrently written plane.
    public bool TryRead(out T result, out long committed)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            long a = Volatile.Read(ref sequence);
            if (a <= 0 || (a & 1) != 0) continue;
            T copy = payload;
            Thread.MemoryBarrier();
            if (Volatile.Read(ref sequence) == a)
            {
                committed = a;
                result = copy;
                return true;
            }
        }
        committed = 0;
        result = default;
        return false;
    }
}

/// <summary>
/// 4-plane lock-free telemetry bus with zero-allocation bounded rings for UI commands and
/// disjoint 1-second FrameBlocks. Contains zero references to App/Shell/Studio/Brain/Graphics.
/// </summary>
internal sealed class SeqLockBus
{
    public const int CommandRingCapacity = 32;
    public const int FrameBlockRingCapacity = 16;

    public readonly SeqPlane<FastTelemetryPlane> Plane1Fast = new();
    public readonly SeqPlane<SensorTelemetryPlane> Plane2Sensors = new();
    public readonly SeqPlane<ForegroundPlane> Plane3Foreground = new();
    public readonly SeqPlane<BrainTelemetryPlane> Plane4Brain = new();

    public readonly AutoResetEvent BrainWake = new(false);
    public Action? WakeCallback;

    long currentLeaseEpoch;
    long currentForegroundEpoch;
    long nextRequestId;

    readonly object cmdLock = new();
    readonly UiCommand[] cmdRing = new UiCommand[CommandRingCapacity];
    int cmdHead, cmdCount;

    readonly object blockLock = new();
    readonly FrameBlock[] blockRing = new FrameBlock[FrameBlockRingCapacity];
    int blockHead, blockCount;

    readonly object childLock = new();
    int studioPid, keeperPid, hudPid;
    long studioBirth, keeperBirth, hudBirth;

    public ulong CurrentLeaseEpoch
    {
        get => (ulong)Volatile.Read(ref currentLeaseEpoch);
        set => Volatile.Write(ref currentLeaseEpoch, (long)value);
    }

    public ulong CurrentForegroundEpoch => (ulong)Volatile.Read(ref currentForegroundEpoch);
    internal void MirrorForeground(in ForegroundPlane value)
    {
        if(value.ForegroundEpoch<CurrentForegroundEpoch)return;
        Volatile.Write(ref currentForegroundEpoch,(long)value.ForegroundEpoch);
        Plane3Foreground.Publish(in value);
    }
    public ulong NextForegroundEpoch() => (ulong)Interlocked.Increment(ref currentForegroundEpoch);
    public ulong NextCommandRequestId() => (ulong)Interlocked.Increment(ref nextRequestId);

    public bool EnqueueCommand(in UiCommand cmd)
    {
        bool queued;
        lock (cmdLock)
        {
            if (cmdCount >= CommandRingCapacity)
            {
                queued = false;
            }
            else
            {
                int tail = (cmdHead + cmdCount) % CommandRingCapacity;
                cmdRing[tail] = cmd;
                cmdCount++;
                queued = true;
            }
        }
        if (queued)
        {
            BrainWake.Set();
            WakeCallback?.Invoke();
        }
        return queued;
    }

    public bool TryDequeueCommand(out UiCommand cmd)
    {
        lock (cmdLock)
        {
            if (cmdCount <= 0)
            {
                cmd = default;
                return false;
            }
            cmd = cmdRing[cmdHead];
            cmdHead = (cmdHead + 1) % CommandRingCapacity;
            cmdCount--;
            return true;
        }
    }

    public void PublishFrameBlock(in FrameBlock block)
    {
        lock (blockLock)
        {
            if (blockCount >= FrameBlockRingCapacity)
            {
                // Preserve newest disjoint evidence on overflow.
                blockRing[blockHead] = block;
                blockHead = (blockHead + 1) % FrameBlockRingCapacity;
            }
            else
            {
                int tail = (blockHead + blockCount) % FrameBlockRingCapacity;
                blockRing[tail] = block;
                blockCount++;
            }
        }
    }

    public bool TryDequeueFrameBlock(out FrameBlock block)
    {
        lock (blockLock)
        {
            if (blockCount <= 0)
            {
                block = default;
                return false;
            }
            block = blockRing[blockHead];
            blockHead = (blockHead + 1) % FrameBlockRingCapacity;
            blockCount--;
            return true;
        }
    }

    public void SetHudChild(int pid, long birth)
    {
        lock (childLock) { hudPid = pid; hudBirth = birth; }
    }

    public void GetStudioChild(out int pid, out long birth)
    {
        lock (childLock) { pid = studioPid; birth = studioBirth; }
    }

    public void SetStudioChild(int pid, long birth)
    {
        lock (childLock) { studioPid = pid; studioBirth = birth; }
    }

    public void SetKeeperChild(int pid, long birth)
    {
        lock (childLock) { keeperPid = pid; keeperBirth = birth; }
    }

    public bool IsOwnedChild(int pid, long birth)
    {
        if (pid <= 0 || birth <= 0) return false;
        lock (childLock)
        {
            return (pid == hudPid && birth == hudBirth) || (pid == studioPid && birth == studioBirth)
                || (pid == keeperPid && birth == keeperBirth);
        }
    }
}
