using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Pulse;

// No listening socket in the resident process. A short-lived child serves embedded,
// same-origin files and can only request these explicit commands on its inherited pipes.
static partial class Studio
{
    [DllImport("kernel32.dll")]
    static extern bool GetProcessTimes(nint handle, out long creation, out long exit, out long kernel, out long user);

    static Process child;
    static readonly object gate = new();

    static long BirthOf(Process p)
    {
        try
        {
            if (GetProcessTimes(p.Handle, out long creation, out _, out _, out _)) return creation;
        }
        catch { }
        try { return p.StartTime.ToFileTimeUtc(); }
        catch { return 0; }
    }

    static int starting, nextView, requestedView, retryView;

    // A tray request navigates one existing instance. The browser acknowledges
    // after switching, so a reconnect or a hidden window cannot lose the request.
    public static void OpenUpdates()
    {
        Volatile.Write(ref requestedView, Interlocked.Increment(ref nextView));
        Open();
    }

    public static void Open()
    {
        // No process creation, pipe setup or blocking mutex on the window thread.
        if (App.Ending || Interlocked.CompareExchange(ref starting, 1, 0) != 0) return;
        if (Volatile.Read(ref child) != null)
        {
            if (Volatile.Read(ref requestedView) != 0) Interlocked.Exchange(ref retryView, 1);
            Interlocked.Exchange(ref starting, 0);
            Shell.StudioNotice();
            return;
        }
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { StartController(); }
            catch (Exception e) { App.Error("打开控制台", e); }
            finally { Interlocked.Exchange(ref starting, 0); }
        });
    }

    private static void StartController()
    {
        lock (gate)
        {
            if (App.Ending || child != null && !child.HasExited) return;
            Process p;
            // Serialize CreateProcessW against JobKeeper so temporary inheritable handles never leak.
            lock (ProcessGate.Sync)
            {
                p = Process.Start(new ProcessStartInfo(Environment.ProcessPath, "--studio " + Environment.ProcessId + (App.Testing ? " --test" : ""))
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    StandardInputEncoding = new UTF8Encoding(false),
                    StandardOutputEncoding = new UTF8Encoding(false)
                });
                if (p != null) App.Bus.SetStudioChild(p.Id, BirthOf(p));
            }
            if (p == null) return;
            child = p;
            new Thread(() => Bridge(p)) { IsBackground = true, Name = "Studio bridge" }.Start();
        }
    }

    public static void Close() { lock (gate) { try { child?.StandardInput.Close(); } catch { } } }

    static void Bridge(Process p)
    {
        try
        {
            while (!App.Ending && p.StandardOutput.ReadLine() is string line)
            {
                string reply;
                try { reply = Reply(line); }
                catch (Exception ex) { reply = Failure("请求失败，请检查设置"); App.Error("控制台请求", ex); }
                p.StandardInput.WriteLine(reply);
                p.StandardInput.Flush();
            }
        }
        catch (IOException) { }
        catch (Exception e) { if (!App.Ending) App.Error("控制台连接", e); }
        finally
        {
            bool reopen = false;
            lock (gate)
            {
                if (child == p)
                {
                    child = null;
                    App.Bus.SetStudioChild(0, 0);
                    // The old page may have detached during the 3 s reload grace.
                    reopen = Interlocked.Exchange(ref retryView, 0) == 1 && Volatile.Read(ref requestedView) != 0;
                }
            }
            p.Dispose();
            if (reopen && !App.Ending) Open();
        }
    }

    static string Failure(string error) => JsonSerializer.Serialize(new Dictionary<string, string> { { "error", error } }, Json.Default.DictionaryStringString);

    static unsafe string ReadFixedChars(char* ptr, int maxLen)
    {
        int n = 0;
        while (n < maxLen && ptr[n] != '\0') n++;
        return n > 0 ? new string(ptr, 0, n) : "";
    }

    static void WriteFinite(Utf8JsonWriter w, string name, double value)
    {
        if (double.IsFinite(value)) w.WriteNumber(name, DisplayNumber(value));
        else w.WriteNull(name);
    }

    static unsafe void WriteAetherTelemetry(Utf8JsonWriter w, Sample s)
    {
        bool hasFast = App.Bus.Plane1Fast.TryRead(out var fp);
        bool hasBrain = App.Bus.Plane4Brain.TryRead(out var bp);
        var caps = OsCapabilities.Current;

        w.WritePropertyName("aether");
        w.WriteStartObject();
        w.WriteNumber("osBuild", caps.BuildNumber);
        w.WriteBoolean("isWin11", caps.IsWin11);
        w.WriteBoolean("supportsBackdrop", caps.SupportsSystemBackdrop);
        w.WriteBoolean("hasFast", hasFast);
        w.WriteBoolean("currentFrames", s.HasCurrentFrames);
        w.WriteString("frameQuality", s.FrameCount >= 10 ? s.Evidence.ToString() : "Insufficient");
        w.WriteBoolean("hasBrain", hasBrain);
        w.WriteBoolean("lite", App.Config.Lite);

        if (hasBrain)
        {
            w.WriteString("authority", bp.Authority.ToString());
            w.WriteString("workload", bp.Workload.ToString());
            w.WriteNumber("thermalStage", (int)bp.ThermalStage);
            w.WriteBoolean("paused", bp.Paused != 0);
            w.WriteBoolean("spilloverActive", bp.SpilloverActive != 0);
            w.WriteBoolean("governorActive", bp.GovernorActive != 0);
            w.WriteNumber("activeLeases", bp.ActiveLeases);
            w.WriteNumber("packingCount", bp.PackingCount);
            w.WriteNumber("pendingCount", bp.PendingCount);
            w.WriteNumber("verifiedBlocks", bp.VerifiedBlocks);
            w.WriteBoolean("verifying", bp.Verifying != 0);
            w.WriteBoolean("waitingBaseline", bp.WaitingBaseline != 0);
            WriteFinite(w, "batchRisk", bp.MaxUtilityRisk);
            w.WriteNumber("healedCount", bp.HealedCount);
            w.WriteNumber("antiHijackCount", bp.AntiHijackCount);
            w.WriteNumber("shieldedCount", bp.ShieldedCount);
            w.WriteNumber("trimmedCount", bp.TrimmedCount);
            w.WriteNumber("governorRatePct", bp.GovernorRatePct > 0 ? bp.GovernorRatePct : 100);
            w.WriteNumber("pCoreCapMHz", bp.PCoreCapMHz);
            w.WriteNumber("eCoreCapMHz", bp.ECoreCapMHz);
            WriteFinite(w, "commitVelocity", bp.CommitVelocityPctPerSec);
            WriteFinite(w, "forecastTo95", bp.ForecastTo95Sec);
            WriteFinite(w, "sprtLambda", bp.SprtLogLambda);
            w.WriteNumber("topTargetPid", bp.TopTargetPid);
            w.WriteString("topTargetName", ReadFixedChars(bp.TopTargetName, 48));
            w.WriteString("statusShort", ReadFixedChars(bp.StatusShort, 32));
        }
        else
        {
            w.WriteString("authority", s.Authority);
            w.WriteString("workload", s.Scene);
            w.WriteNumber("thermalStage", s.ThermalGrade);
            w.WriteBoolean("paused", s.Paused);
            w.WriteBoolean("spilloverActive", s.SpilloverActive);
            w.WriteBoolean("governorActive", s.GovernorActive);
            w.WriteNumber("activeLeases", s.Leases);
            w.WriteNumber("packingCount", s.PackingCount);
            w.WriteNumber("pendingCount", s.PendingCount);
            w.WriteNumber("verifiedBlocks", s.VerifiedBlocks);
            w.WriteBoolean("verifying", s.Verifying);
            w.WriteBoolean("waitingBaseline", s.WaitingBaseline);
            WriteFinite(w, "batchRisk", s.BatchRisk);
            w.WriteNumber("healedCount", s.HealedCount);
            w.WriteNumber("antiHijackCount", s.AntiHijackCount);
            w.WriteNumber("shieldedCount", s.ShieldedCount);
            w.WriteNumber("trimmedCount", s.TrimmedCount);
            w.WriteNumber("governorRatePct", s.GovernorRatePct > 0 ? s.GovernorRatePct : 100);
            w.WriteNumber("pCoreCapMHz", s.PCoreCapMHz);
            w.WriteNumber("eCoreCapMHz", s.ECoreCapMHz);
            WriteFinite(w, "commitVelocity", s.CommitVelocity);
            WriteFinite(w, "forecastTo95", s.Forecast);
            WriteFinite(w, "sprtLambda", s.SprtLambda);
            w.WriteNumber("topTargetPid", 0);
            w.WriteString("topTargetName", s.Target);
            w.WriteString("statusShort", s.BrainStatus);
        }

        if (hasFast)
        {
            WriteFinite(w, "p50", fp.P50Ms);
            WriteFinite(w, "p95", fp.P95Ms);
            WriteFinite(w, "phiStutter", fp.PhiStutter);
            w.WriteBoolean("isLoadingScreen", fp.IsLoadingScreen != 0);
            w.WriteString("evidence", fp.Evidence.ToString());
            int n = Math.Clamp(fp.CoreCount, 0, 64);
            w.WriteNumber("coreCount", n);
            w.WriteStartArray("loads");
            for (int i = 0; i < n; i++)
            {
                float load = fp.CoreLoads[i];
                if (float.IsFinite(load)) w.WriteNumberValue(Math.Clamp((int)Math.Round(load), 0, 100));
                else w.WriteNullValue();
            }
            w.WriteEndArray();
            w.WriteStartArray("classes");
            for (int i = 0; i < n; i++) w.WriteNumberValue(fp.CoreEfficiencyClass[i]);
            w.WriteEndArray();
            w.WriteStartArray("parked");
            for (int i = 0; i < n; i++) w.WriteNumberValue(fp.CoreParked[i]);
            w.WriteEndArray();
        }
        else
        {
            WriteFinite(w, "p50", s.P50);
            WriteFinite(w, "p95", s.P95);
            WriteFinite(w, "phiStutter", s.PhiStutter);
            w.WriteBoolean("isLoadingScreen", s.IsLoadingScreen);
            w.WriteString("evidence", s.FrameCount >= 10 ? s.Evidence.ToString() : "Insufficient");
            w.WriteNumber("coreCount", caps.LogicalProcessorCount);
        }
        w.WriteEndObject();
    }

    // The unprivileged desktop bridge runs this read only on an explicit
    // request. The resident sensor loop and the game's fast loop do no work.
    static readonly CommitAccounts accounts = new();
    internal static string Reply(string line)
    {
        if (line.Length > 65536) return Failure("请求过长");
        if (line.StartsWith("viewed ", StringComparison.Ordinal) && int.TryParse(line.AsSpan(7), out int ticket))
        {
            Interlocked.CompareExchange(ref requestedView, 0, ticket);
            return "{}";
        }
        if (line is "undo" or "resume" or "resetlearn") { App.Command(line); return "{}"; }
        if (line == "stutter") { App.ReportStutter(); return "{}"; }
        if (line.StartsWith("protect ", StringComparison.Ordinal))
        {
            var sample = App.Latest;
            var current = sample.LearningTargetId;
            if (string.IsNullOrWhiteSpace(sample.LearningTarget) || current?.Length != 32
                || !line.AsSpan(8).Equals(current, StringComparison.Ordinal))
                return Failure("调度对象已变化，请核对最新目标后再操作");
            App.ProtectLastTarget(current);
            return "{}";
        }
        if (line == "togglepin")
        {
            var cmd = new UiCommand
            {
                RequestId = App.Bus.NextCommandRequestId(),
                ForegroundEpoch = App.Bus.CurrentForegroundEpoch,
                Kind = UiCommandKind.TogglePin
            };
            if (!App.Bus.EnqueueCommand(in cmd)) return Failure("调度器繁忙，稍后再试");
            App.Wake();
            return "{}";
        }
        if (line.StartsWith("viewprefs ", StringComparison.Ordinal)) return SaveView(line.AsSpan(10));
        if (line.StartsWith("save ", StringComparison.Ordinal))
        {
            Settings c;
            try { c = JsonSerializer.Deserialize(line.AsSpan(5), Json.Default.Settings); }
            catch (JsonException) { return Failure("请检查配置和数字格式"); }
            if (c == null) return Failure("配置缺失");
            var err = App.Save(c);
            return err == null ? JsonSerializer.Serialize(c, Json.Default.Settings) : Failure(err);
        }
        if (line.StartsWith("trial ", StringComparison.Ordinal)) return TryRule(line.AsSpan(6));
        if (line == "version") return UpdateService.Get();
        if (line == "checkupdate") return UpdateService.Check();
        if (line == "cancelupdate") return UpdateService.Cancel();
        if (line.StartsWith("upgrade ", StringComparison.Ordinal))
        {
            // Never install a different version from the one in the confirmation.
            using var report = JsonDocument.Parse(UpdateService.Get());
            var info = report.RootElement;
            if (info.TryGetProperty("canInstall",out var allowed) && !allowed.GetBoolean())
                return Failure("正在等待监控就绪，请稍后重试");
            if (!info.GetProperty("enabled").GetBoolean() || info.GetProperty("state").GetString() != "available"
                || line.Length <= 8 || line[8..] != info.GetProperty("latest").GetString())
                return Failure("可用版本已经变化，请重新检查更新");
            return UpdateService.Install(line[8..]);
        }
        if (line == "charge")
        {
            var current = App.Latest;
            var view = current?.Charges;
            if (view == null || current.Locked || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - view.Time is < 0 or > 13500)
                return "{}";
            if (view.Machine == null) view = view.With(accounts.Capture(), view.Care);
            if (App.Latest?.Locked != false) return "{}";
            return JsonSerializer.Serialize(view, Json.Default.ChargeView);
        }
        if (line == "config") return JsonSerializer.Serialize(App.Config, Json.Default.Settings);
        if (line.StartsWith("replay ", StringComparison.Ordinal) && long.TryParse(line.AsSpan(7), out var id))
            return (App.Events.FirstOrDefault(e => e.Record == id)?.Time ?? 0).ToString();
        if (line == "lastgame") { lock (App.Gate) return App.LastGame.Encode(false); }
        if (line == "audit" || line.StartsWith("audit ", StringComparison.Ordinal))
        {
            var entries = App.History();
            if (line.Length > 6 && long.TryParse(line.AsSpan(6), out var last)
                && (entries.Length == 0 ? 0 : entries[0].Time.ToUnixTimeMilliseconds()) == last)
                return "{\"unchanged\":true}";
            return JsonSerializer.Serialize(entries, Json.Default.DecisionTraceArray);
        }
        if (line is "init" or "live" or "slow" or "fast") return Snapshot(line, -1, -1);
        if (line.StartsWith("tail ", StringComparison.Ordinal))
        {
            var p = line.Split(' ');
            if (p.Length == 4 && p[1] is "fast" or "slow" && long.TryParse(p[2], out var cursor)
                && cursor >= 0 && long.TryParse(p[3], out var record))
                return Snapshot(p[1], cursor, record);
        }
        return Failure("未知操作");
    }
}
