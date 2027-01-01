#if !REFERENCE420
using System.Diagnostics;

namespace Pulse;

internal sealed partial class PresentListener
{
    // Tests share the real accumulator and verifier. This overload exists only
    // in the offline test assembly and skips the session lookup and ETW thread.
    private readonly struct ReplayOnly { }
    private PresentListener(ReplayOnly _)
    {
        callback = OnEvent;
        ownSession = 0;
        sessionName = string.Empty;
        controller = null;
    }

    internal static void CheckBatches()
    {
        foreach (byte fault in new[] { EvEventLoss, EvWindowTruncated, EvDeliveryDelayed, EvSuspectedLoading })
        {
            VerifyBatch(fault, 250); // two complete one-second blocks and half of the next one
            VerifyBatch(fault, 200); // exact boundary must not taint the following clean batch
            VerifyBatch(fault, 50);  // a later clean batch closes a partially contaminated block
        }
    }

    private static void VerifyBatch(byte fault, int lastDirty)
    {
        var listener = new PresentListener(new ReplayOnly());
        try
        {
            var stamps = new long[401];
            for (int i = 0; i < stamps.Length; i++)
                stamps[i] = Stopwatch.Frequency + Stopwatch.Frequency * i / 100;
            listener.ResetBlock(157, 100000, 10, 12, 19, 0);
            listener.FeedBlocks(stamps, lastDirty + 1, stamps[lastDirty], 157, 100000, 10, 12, 19,
                fault == EvWindowTruncated, fault == EvEventLoss, fault, 0);
            // Snapshots overlap. Replayed timestamps must not produce another block.
            var clean = stamps[Math.Max(0, lastDirty - 80)..];
            listener.FeedBlocks(clean, clean.Length, clean[^1], 157, 100000, 10, 12, 19, false, false, EvValid, 0);

            var verifier = new SprtVerifier();
            verifier.Start(10, 12, 157, 100000, 19, ThermalStage.Normal, 10, "synthetic");
            int contaminated = (lastDirty + 99) / 100;
            for (int i = 1; i <= 4; i++)
            {
                if (!listener.TryDequeueBlock(out var source) || source.BlockId != i || source.FrameCount != 100 ||
                    source.StartQpc != stamps[100 * (i - 1)] || source.EndQpc != stamps[100 * i] ||
                    source.Evidence != (i <= contaminated ? fault : EvValid))
                    throw new InvalidOperationException($"Batch evidence {fault}/{lastDirty}, block {i}");
                var block = new FrameBlock
                {
                    BlockId = source.BlockId, StartQpc = source.StartQpc, EndQpc = source.EndQpc,
                    ForegroundEpoch = source.ForegroundEpoch, LeaseEpoch = source.LeaseEpoch, SwapChain = source.SwapChain,
                    Birth = source.Birth, Pid = source.Pid, FrameCount = source.FrameCount,
                    Slowest1PctMeanMs = source.Slowest1PctMeanMs, Evidence = (FrameEvidence)source.Evidence
                };
                if (verifier.Step(in block, ThermalStage.Normal) != SprtDecision.Pending ||
                    verifier.Blocks != Math.Max(0, i - contaminated))
                    throw new InvalidOperationException($"SPRT accepted invalid evidence {fault}/{lastDirty}, block {i}");
            }
            if (listener.TryDequeueBlock(out _)) throw new InvalidOperationException("Duplicate frame block");
        }
        finally
        {
            listener.controlWake.Dispose();
        }
    }
}
#endif
