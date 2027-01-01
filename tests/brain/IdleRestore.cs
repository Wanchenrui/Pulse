#nullable enable
using System.Diagnostics;

namespace Pulse;

internal static partial class Test
{
    // Windows write/read-back and startup recovery without a busy loop.
    // The only possible target is a private, stdin-blocked child of this run.
    // If this process exits, the input pipe closes and the child terminates.
    private static int IdleRestore()
    {
        var folder = Session(Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var interpreter = Interpreter();
        var info = new ProcessStartInfo(interpreter)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, WorkingDirectory = folder
        };
        foreach (string a in new[] { "-I", "-S", "-B", "-c", "import sys;print('waiting',flush=True);sys.stdin.buffer.read(1)" })
            info.ArgumentList.Add(a);
        using var child = Process.Start(info) ?? throw new InvalidOperationException("Cannot start private idle worker.");
        JobLease? lease = null;
        try
        {
            Check(child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult() == "waiting",
                "single pipe-blocked test child is ready");
            var born = child.StartTime.ToFileTimeUtc();
            var row = new JobRecord(child.Id, born, Path.GetFileName(interpreter));
            var priority = child.PriorityClass;
            Check(priority == ProcessPriorityClass.Normal && row.ImagePath().Equals(interpreter, StringComparison.OrdinalIgnoreCase),
                "process id, creation time, executable and original normal priority verified");
            var store = new LeaseStore(folder);
            var audit = new BrainAudit(folder);

            foreach (bool completed in new[] { false,true })
            {
                var fg = SceneClassifier.Foreground();
                Assert(fg > 0 && fg != child.Id && !child.HasExited, "a stable unrelated foreground window is required");
                lease = JobNative.Prepare(row, [], Environment.TickCount64, softOnly:true)
                    ?? throw new InvalidOperationException("This machine cannot prepare an ordinary priority hint for the private worker.");
                Assert(lease.Pid==child.Id && lease.Birth==born && lease.OwnedMask==JobChange.Priority &&
                    lease.Path.Equals(interpreter,StringComparison.OrdinalIgnoreCase), "unexpected target or control scope");
                lease.PendingAcquisition = true;
                Check(store.Save([lease]), "saved the priority-only intent to the isolated test directory");
                Check(JobNative.Apply(lease, 0)==JobResult.Manual && lease.Applied==JobChange.None,
                    "an unknown foreground is rejected before changing priority");
                Check(JobNative.Apply(lease,fg)==JobResult.Ok && JobNative.Inspect(lease)==JobResult.Ok,
                    "the production setter and read-back agree for the private test child");
                child.Refresh();
                Check(child.PriorityClass==ProcessPriorityClass.BelowNormal, "Windows independently reports BelowNormal");
                if (completed)
                {
                    lease.PendingAcquisition = false;
                    Check(store.Save([lease]), "committed journal persisted separately from the intent-only case");
                }
                using (var scheduler = new HybridJobScheduler(folder, audit))
                {
                    var listed = scheduler.ActiveLeases;
                    Check(scheduler.Count==1 && listed.Count==1 && listed[0].Pid==child.Id &&
                        listed[0].Birth==born && listed[0].OwnedMask==JobChange.Priority &&
                        listed[0].Path.Equals(interpreter,StringComparison.OrdinalIgnoreCase),
                        "startup receives only the owned child and its priority hint");
                    scheduler.RecoverStartupLeases();
                    var left = new List<JobLease>();
                    Check(scheduler.Count==0 && store.Load(left) && left.Count==0,
                        "startup recovery clears the journal for " + (completed ? "a completed lease" : "an interrupted acquisition"));
                }
                child.Refresh();
                Check(!child.HasExited && child.StartTime.ToFileTimeUtc()==born && child.PriorityClass==priority,
                    "the same live process returned to its original Windows priority");
                lease = null;
            }
        }
        finally
        {
            try { if (lease!=null && !child.HasExited) JobNative.Restore(lease); }
            finally
            {
                child.StandardInput.Close();
                Check(child.WaitForExit(5000) && child.ExitCode==0, "test child exited normally on pipe closure");
            }
        }
        return 0;
    }
}
