#nullable enable
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Pulse;

internal static partial class Test
{
    // Independent Windows read-back. The only direct setter below runs inside
    // the disposable child and targets itself, simulating an application change.
    private static class PageProbeApi
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern int GetProcessInformation(nint process, int key, out uint value, uint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern int SetProcessInformation(nint process, int key, ref uint value, uint size);

        internal static uint Read(nint process)
        {
            if (GetProcessInformation(process, 0, out uint priority, sizeof(uint)) == 0)
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
            return priority;
        }

        internal static int Worker(string id)
        {
            Assert(Guid.TryParseExact(id, "N", out _) && Console.IsInputRedirected && Console.IsOutputRedirected &&
                Path.GetFileName(Environment.ProcessPath) == $"PageProbe_{id}.exe", "expected the isolated page-priority worker");
            Console.WriteLine("ready");
            while (Console.ReadLine() is { } command)
            {
                Assert(command == "override", "unexpected page-priority command");
                uint value = 3;
                if (SetProcessInformation(-1, 0, ref value, sizeof(uint)) == 0)
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
                Console.WriteLine(Read(-1));
            }
            return 0;
        }
    }

    // Exercises the proposal, mutation and recovery paths only. No real game,
    // pressure, admission decision or measurement of reclaimed RAM is implied.
    private static int MemoryPriorityProbe(string[] args)
    {
        if (args is ["--memory-priority", "--worker", var token]) return PageProbeApi.Worker(token);
        Assert(args is ["--memory-priority"], "unexpected page-priority arguments");
        string id = Guid.NewGuid().ToString("N");
        string folder = Session(id);
        string image = Path.Combine(folder, $"PageProbe_{id}.exe");
        string host = Path.Combine(AppContext.BaseDirectory, "BrainTests.exe");
        Assert(File.Exists(host) && !Directory.Exists(folder) && JobSafety.AllowedImage(image),
            "run the Windows BrainTests apphost or native image in an ordinary test directory");
        Directory.CreateDirectory(folder);
        var copies = new List<string>();
        void Copy(string source, string target)
        {
            File.Copy(source, target, overwrite: false);
            copies.Add(target);
        }

        try
        {
            Copy(host, image);
            // A renamed .NET apphost still points to BrainTests.dll. The native
            // build needs only its executable.
            foreach (var suffix in new[] { ".dll", ".deps.json", ".runtimeconfig.json" })
            {
                string file = "BrainTests" + suffix;
                string source = Path.Combine(AppContext.BaseDirectory, file);
                if (File.Exists(source)) Copy(source, Path.Combine(folder, file));
            }
            var start = new ProcessStartInfo(image)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder,
                RedirectStandardInput = true, RedirectStandardOutput = true
            };
            foreach (string arg in new[] { "--memory-priority", "--worker", id }) start.ArgumentList.Add(arg);
            using var child = Process.Start(start) ?? throw new InvalidOperationException("Cannot start private page-priority worker.");
            string? Reply() => child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            uint Priority() => PageProbeApi.Read(child.Handle);
            JobLease? active = null;
            try
            {
                Assert(Reply() == "ready" && !child.HasExited, "private page-priority worker failed to start");
                long birth = child.StartTime.ToFileTimeUtc();
                var row = new JobRecord(child.Id, birth, Path.GetFileName(image));
                var store = new LeaseStore(folder);
                bool Owned(JobLease lease) => lease.Pid == child.Id && lease.Birth == birth &&
                    lease.Path.Equals(image, StringComparison.OrdinalIgnoreCase) && lease.Kind == LeaseKind.MemoryShield &&
                    lease.OwnedMask == JobChange.Memory && lease.OriginalMemory == 5 && lease.IntendedMemory == 4;
                Check(row.ImagePath().Equals(image, StringComparison.OrdinalIgnoreCase) && Priority() == 5,
                    "private child identity, executable and default page priority verified");

                foreach (string phase in new[] { "direct", "intent", "completed", "override" })
                {
                    active = MemoryShield.Proposal(row, true, Environment.TickCount64)
                        ?? throw new InvalidOperationException("Expected an eligible memory-only proposal.");
                    Assert(Owned(active) && !child.HasExited && active.PendingAcquisition &&
                        active.PendingMask == JobChange.Memory && active.Applied == JobChange.None,
                        "unexpected mutation scope or worker identity");
                    Assert(store.Save([active]), "cannot record the isolated memory-only intent");
                    if (phase == "direct")
                    {
                        Check(JobNative.Apply(active, 0) == JobResult.Manual &&
                            JobNative.Apply(active, child.Id) == JobResult.Manual &&
                            active.Applied == JobChange.None && Priority() == 5,
                            "unknown or target foreground rejected before the first write");
                    }
                    int foreground = SceneClassifier.Foreground();
                    Assert(foreground > 0 && foreground != child.Id && !child.HasExited,
                        "an unrelated foreground window is required for the memory test");
                    Check(JobNative.Apply(active, foreground, requireNotForeground: true) == JobResult.Ok &&
                        active.Applied == JobChange.Memory && active.PendingMask == JobChange.None && Owned(active) &&
                        JobNative.Inspect(active) == JobResult.Ok && Priority() == 4,
                        $"{phase}: Windows confirms page priority 5 -> 4 through the production setter");
                    active.PendingAcquisition = false;
                    if (phase != "intent") Assert(store.Save([active]), "cannot commit the memory-only lease");
                    if (phase == "override")
                    {
                        child.StandardInput.WriteLine("override");
                        Check(Reply() == "3" && Priority() == 3 && JobNative.Inspect(active) == JobResult.Manual &&
                            MemoryShield.Proposal(row, true, Environment.TickCount64) == null,
                            "the child's own new value is detected and blocks a second proposal");
                    }
                    uint expected = phase == "override" ? 3u : 5u;
                    if (phase is "direct" or "override")
                    {
                        Check(JobNative.Restore(active) == JobResult.Ok && Priority() == expected,
                            phase == "direct" ? "direct restore returned the live child to 5" : "direct restore preserved the child's 3");
                    }
                    if (phase == "direct") Assert(store.Save([]), "cannot clear the completed memory journal");
                    else
                    {
                        using var scheduler = new HybridJobScheduler(folder, new BrainAudit(folder));
                        var entries = scheduler.ActiveLeases;
                        Assert(entries.Count == 1 && Owned(entries[0]) &&
                            entries[0].PendingMask == (phase == "intent" ? JobChange.Memory : JobChange.None),
                            "startup must see only this run's child, original value and expected journal phase");
                        scheduler.RecoverStartupLeases();
                        Check(scheduler.Count == 0 && Priority() == expected,
                            $"{phase}: startup recovery completed with page priority {expected}");
                    }
                    var left = new List<JobLease>();
                    Assert(store.Load(left) && left.Count == 0 && !child.HasExited && child.StartTime.ToFileTimeUtc() == birth,
                        "incomplete recovery or changed child identity");
                    active = null;
                }
            }
            finally
            {
                try
                {
                    if (active is { Applied: JobChange.Memory } && !child.HasExited) JobNative.Restore(active);
                }
                finally
                {
                    child.StandardInput.Close();
                    Check(child.WaitForExit(5000) && child.ExitCode == 0, "page-priority worker exited on private pipe closure");
                }
            }
        }
        finally
        {
            foreach (var file in copies) File.Delete(file);
        }
        return 0;
    }
}
