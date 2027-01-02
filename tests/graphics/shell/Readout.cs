using System.Diagnostics;
using static Pulse.Native;
namespace Pulse;

static unsafe partial class Shell
{
    static Sample MemoryAlarm(double remainingMiB = 450, double physicalMiB = 2560, double limitGiB = 32)
    {
        double used = limitGiB - remainingMiB / 1024;
        return new Sample
        {
            Time = 1000, Cpu = 11, Gpu = 31, Severity = 3, Warning = "内存告急",
            Limit = limitGiB, Committed = used, Commit = used / limitGiB * 100, Available = physicalMiB / 1024
        };
    }

    static void VerifyMemoryNotice()
    {
        var bar = new BarFrame();
        var alarm = MemoryAlarm();
        FillWhisper(bar, alarm, false);
        Check(bar.CapsuleLabel == "可提交" && bar.CapsuleValue == "450" && bar.CapsuleUnit == "MiB" &&
            bar.Severity == 3 && bar.CapsuleSub == "", "commit headroom takes precedence with 2.5 GiB physical available");
        var physical = MemoryAlarm(8192, 220);
        Check(physical.CapsuleMemory is ["物理可用", "220", "MiB"] &&
            MemoryAlarm(450, 200).CapsuleMemory is ["可提交", "450", "MiB"], "separate physical and simultaneous alarms");
        Check(MemoryAlarm(512, 2560, 8).CapsuleMemory is ["可提交", "512", "MiB"] &&
            MemoryAlarm(513, 2560, 8).CapsuleMemory == null, "512 MiB boundary even below 97 percent");
        Check(MemoryAlarm(1536, 2560, 64).CapsuleMemory is ["可提交", "1536", "MiB"] &&
            MemoryAlarm(12288, 2560, 512).CapsuleMemory is ["可提交", "12", "GiB"],
            "97 percent alarm on larger commit limits keeps the unit");
        Check(MemoryAlarm(0).CapsuleMemory is ["可提交", "<1", "MiB"] &&
            MemoryAlarm(1).CapsuleMemory is ["可提交", "1", "MiB"] &&
            MemoryAlarm(4096, .25).CapsuleMemory is ["物理可用", "<1", "MiB"], "never round sub-MiB to a false zero");
        var fraction = MemoryAlarm(.98);
        var wire = System.Text.Json.JsonSerializer.SerializeToElement(fraction, Json.Default.Sample);
        Check(wire.GetProperty("capsuleMemory")[1].GetString() == "<1", "Studio receives the native sub-MiB reading");
        var gap = MemoryAlarm();
        gap.Limit = gap.Available = double.NaN;
        gap.Commit = 98.8;
        Check(gap.CapsuleMemory is ["已提交", "98", "%"], "percent-only alarm never fabricates a balance");
        gap.Commit = double.NaN;
        Check(gap.CapsuleMemory == null, "missing memory values do not fabricate a zero");
        FillWhisper(bar, alarm, true);
        Check(bar.CapsuleSub == "采样中断" && bar.CapsuleLabel == "" && bar.CapsuleValue == "" &&
            bar.CapsuleUnit == "" && bar.Severity == 2, "sample timeout clears the memory reading");
        var other = MemoryAlarm();
        other.Warning = "热降频";
        Check(other.CapsuleMemory == null && !UnchangedWhisper(alarm, other, out bool urgent) && urgent,
            "same-level higher priority thermal alarm immediately retires memory text");
        other.Warning = "内存告急";
        other.BrainAlert = 4;
        Check(other.CapsuleMemory == null, "a higher priority scheduler alarm wins");
        other.BrainAlert = 0;
        other.Severity = 2;
        Check(other.CapsuleMemory == null, "advisories leave ordinary CPU and GPU readings alone");
        other.Severity = 3;
        other.Warning = "恢复观察";
        FillWhisper(bar, other, false);
        var ordinary = System.Text.Json.JsonSerializer.SerializeToElement(other, Json.Default.Sample);
        Check(ordinary.GetProperty("capsuleMemory").ValueKind == System.Text.Json.JsonValueKind.Null && bar.CapsuleUnit == "" &&
            bar.PillLeft == PillReading.Percent("CPU",11) && bar.PillRight == PillReading.Percent("GPU",31) && bar.Severity == 3,
            "recovery hold keeps its icon and explicitly clears the alarm in delta telemetry");
        var tinyChange = MemoryAlarm(450.2);
        tinyChange.Time += 1000;
        tinyChange.Cpu = tinyChange.Gpu = 100;
        Check(UnchangedWhisper(alarm, tinyChange), "hidden load changes and equal rounded balances skip layout");
        Check(!UnchangedWhisper(alarm, MemoryAlarm(425), out urgent) && !urgent,
            "ordinary balance changes respect the existing draw cadence");
        var plunge = MemoryAlarm(8);
        plunge.Time += 1000;
        Check(!UnchangedWhisper(alarm, plunge, out urgent) && urgent &&
            !UnchangedWhisper(plunge, alarm, out urgent) && !urgent &&
            !UnchangedWhisper(alarm, MemoryAlarm(225), out urgent) && urgent &&
            !UnchangedWhisper(alarm, MemoryAlarm(226), out urgent) && !urgent,
            "one-tick balance halving is shown even when the next sample rebounds");
        Check(!UnchangedWhisper(other, alarm, out urgent) && urgent &&
            !UnchangedWhisper(alarm, physical, out urgent) && urgent &&
            !UnchangedWhisper(alarm, fraction, out urgent) && urgent,
            "alarm onset, resource changes and sub-MiB warnings appear immediately");

        var profile = new Profile { Slots = [new("guard", "number"), new("memory", "gauge"),
            new("commit", "label"), new("spikes", "label")] };
        var board = new TelemetryBlackboard();
        alarm.Memory = 80;
        alarm.ForegroundFrames = true;
        alarm.FrameCount = 9;
        Layout(bar, profile, alarm, board, 1024);
        Check(bar.Slots[0] is { IsGuard: true, Style: "badge", Label: "可提交", Value: "450", Unit: "MiB", Severity: 3 } &&
            profile.Slots[0].Style == "number" && bar.Slots[1] is { Label: "物理内存", Severity: 0 } &&
            bar.Slots[2] is { Label: "内存提交", Severity: 2 },
            "expanded and peek layouts keep the balance without changing the profile or tinting physical memory");
        Check(bar.Slots[3].Label == "长帧" && bar.Slots[3].Value == "—" && Catalog.Info("spikes", alarm).Contains("长帧 —"),
            "long frames need at least ten intervals");
        physical.Memory = 98;
        physical.ForegroundFrames = true;
        physical.FrameCount = 10;
        physical.Spikes = 2;
        Layout(bar, profile, physical, board, 1024);
        Check(bar.Slots[0] is { Label: "物理可用", Value: "220", Unit: "MiB" } &&
            bar.Slots[1].Severity == 2 && bar.Slots[2].Severity == 0 && bar.Slots[3].Value == "2",
            "physical pressure and commit pressure have independent colours");
        Layout(bar, profile, other, board, 1024);
        Check(bar.Slots[0] is { Style: "number", Value: "恢复观察", Unit: "" },
            "the original guard presentation returns on recovery");
    }

    static void VerifyAlertPriority()
    {
        var sample = new Sample
        {
            Time = 1000, Severity = 2, Warning = "内存紧张", Detail = "采样详情",
            BrainAlert = 3, BrainStatus = "恢复待查", BrainDetail = "调度详情", RuleFlags = 5
        };
        var profile = new Profile { Slots = [new("guard", "stack")] };
        var board = new TelemetryBlackboard();
        var expanded = new BarFrame();
        var cell = new BarSlot();
        void Verify(int level, string title, string message, string test)
        {
            var selected = Catalog.PrimaryAlert(sample);
            Catalog.Fill(cell, profile.Slots[0], sample, board);
            Layout(expanded, profile, sample, board, 1024);
            Check(selected.Level == level && selected.Label == title && selected.Message == message &&
                cell.Severity == level && cell.Value == title && cell.Sub == "" &&
                expanded.Slots[0].Value == title && Catalog.Info("clock", sample).Contains(message) &&
                Catalog.Info("guard", sample).StartsWith(message, StringComparison.Ordinal), test);
        }
        Verify(3, "恢复待查", "调度详情", "a scheduler alarm outranks a lower sensor warning on every native surface");
        sample.Severity = 3; sample.Warning = "热降频";
        Verify(3, "热降频", "采样详情", "sensor wins the severity tie without attaching a scheduler subtitle");
        sample.BrainAlert = 2; sample.Warning = ""; sample.Detail = "";
        Verify(3, "查看预警", "查看预警", "an incomplete high alarm never borrows the lower alarm's text");
        sample.Severity = 0; sample.BrainDetail = "";
        Verify(2, "恢复待查", "恢复待查", "a scheduler-only tray message falls back to its own label");
    }

    static void VerifyFrameFreshness()
    {
        var board = new TelemetryBlackboard();
        var bar = new BarFrame();
        var profile = new Profile { Slots = [
            new("fps"), new("low"), new("p50"), new("p95"), new("p99"), new("spikes"), new("phiStutter"),
            new("hz"), new("desktop"), new("mediaFps"), new("mediaP99")
        ] };
        var sample = new Sample {
            ForegroundFrames=true, FrameSource="synthetic.exe", FrameCount=140, Fps=143, Low=110, P50=7, P95=9, P99=12, Spikes=1, PhiStutter=.16,
            Hz=144, Desktop=120, MediaPresenterPid=13, MediaFps=30, MediaP99=34
        };
        foreach (int width in new[] { 590, 1920 })
        {
            foreach (string scenario in new[] { "fresh", "expired", "switch", "unconfirmed", "empty" })
            {
                sample.Time += 1000;
                sample.FrameCount = scenario == "empty" ? 0 : 140;
                sample.InvalidContext = scenario == "unconfirmed";
                sample.FrameTimingExpired = scenario == "expired";
                sample.Evidence = scenario == "switch" ? FrameEvidence.ForegroundChanged : FrameEvidence.Valid;
                board.Push(sample);
                Layout(bar, profile, sample, board, width);
                bool valid = scenario == "fresh", ok = true;
                for (int i = 0; i < bar.Count; i++)
                {
                    var cell = bar.Slots[i];
                    ok &= valid || i >= 7 ? cell.Value != "—" :
                        cell.Value == "—" && cell.Count == 0 && cell.Sub == "" && float.IsNaN(cell.Percent);
                }
                Check(ok, $"bar width={width} {scenario} foreground validity remains independent from desktop and media");
                string expected = scenario switch
                {
                    "expired" => "前台帧读数已过期",
                    "empty" => "前台画面缺测",
                    _ => "前台已变化，等待新采样"
                };
                bool accurate = true;
                foreach (var slot in profile.Slots.Take(9))
                {
                    string detail = Catalog.Info(slot.Id, sample);
                    accurate &= valid ? detail.Contains("synthetic.exe") && detail.Contains("110 FPS") : detail == expected;
                }
                Check(accurate, $"bar width={width} {scenario} detail text never names a stale application or its rates");
            }
        }
        profile.Slots = [new("phiStutter"), new("dpc")];
        sample.FrameCount = 120; sample.PhiStutter = .073; sample.Dpc = .24;
        Layout(bar, profile, sample, board, 480);
        Check(bar.Slots[0].Value == "0.073" && bar.Slots[1].Value == "0.24", "HUD keeps fractional stutter energy and DPC");
        Check(Catalog.Info("fps", sample).Contains("Φ 0.073") && Catalog.Info("cpu", sample).Contains("DPC 0.24%"),
            "foreground and processor details preserve fractional readings");
        sample.PhiStutter = .0003; sample.Dpc = .002;
        Layout(bar, profile, sample, board, 480);
        Check(bar.Slots[0].Value == "<0.001" && bar.Slots[1].Value == "<0.01", "a tiny nonzero result never looks like a measured zero");
        Check(Catalog.Info("phiStutter", sample).Contains("Φ <0.001") && Catalog.Info("dpc", sample).Contains("DPC <0.01%"),
            "tiny results match their bar labels in detail text");
        sample.FrameCount = 10; sample.Dpc = sample.PhiStutter = 0;
        Layout(bar, profile, sample, board, 480);
        Check(bar.Slots[0].Value == "0" && bar.Slots[1].Value == "0" && Catalog.Info("fps", sample).EndsWith("Φ 0")
            && Catalog.Info("cpu", sample).Contains("DPC 0%"), "true zeros remain visible at the ten-frame threshold");
        sample.PhiStutter = .52;
        sample.FrameCount = 9; sample.Dpc = double.NaN;
        Layout(bar, profile, sample, board, 480);
        Check(bar.Slots[0].Value == "—" && bar.Slots[1].Value == "—", "insufficient frame count and missing DPC remain blank");
        Check(Catalog.Info("fps", sample).EndsWith("长帧 — · Φ —") && Catalog.Info("cpu", sample).Contains("DPC —\n"),
            "insufficient or missing readings stay blank in supplementary details");
    }

    // Production window procedure and drawing surfaces, private synthetic
    // telemetry. Neither the system cursor nor any global input is touched.
    static void VerifyReadout()
    {
        if (!App.Testing || !App.Offscreen) throw new InvalidOperationException();
        VerifyMemoryNotice();
        VerifyAlertPriority();
        VerifyFrameFreshness();
        var previous = App.Latest;
        long start = 1_770_000_000_000;
        var heat = new Sample { CpuTemp = 62, CpuStamp = start, RuleFlags = 4 };
        Check(ThermalReadout(true, heat).Contains("只读"), "an uninitialized rule clock cannot report temperature control");
        heat.RuleFlags = 1;
        heat.ThermalGrade = 3;
        Check(ThermalReadout(true, heat).Contains("保留 G3"), "invalidated package reading preserves an existing thermal hold");
        heat.RuleFlags = 5;
        Check(ThermalReadout(true, heat).Contains("62°C") && ThermalReadout(false, heat).Contains("已关闭"),
            "only verified, enabled package control reports the measured stage");
        // Test-only package and hardware status. No driver or live sensor is opened.
        heat.CpuSource = "Intel DTS · PawnIO";
        heat.ThermalGrade = 0;
        string direct = ThermalReadout(true, heat), disabled = ThermalReadout(false, heat);
        Check(direct.Contains("62°C") && direct.Contains(heat.CpuSource) && direct.Contains("G0"),
            "a verified direct package identifies its source separately from the grade");
        Check(disabled.Contains("62°C") && disabled.Contains("已关闭") && !disabled.Contains("G0"),
            "turning off automatic thermal control preserves the reading without a control grade");
        heat.CpuStamp = 0;
        string observed = ThermalReadout(true, heat);
        Check(observed.Contains("62°C") && observed.Contains("只读") && !observed.Contains("G0"),
            "an unverified timestamp cannot authorize a control grade");
        heat.CpuTemp = double.NaN;
        heat.RuleFlags = 1;
        string lost = ThermalReadout(true, heat);
        Check(lost.Contains("只读") && !lost.Contains("°C") && !lost.Contains("G0"),
            "a missing package never becomes zero degrees or grade zero");
        foreach (float scale in new[] { 1f, 1.25f, 1.5f, 1.75f, 2f })
        {
            string mode = $"readout {scale * 100:0}%";
            int X(int id) => frame.Slots[id].X + frame.Slots[id].Width / 2;
            int Px(float n) => HudGeometry.Px(n, panelFrame.DpiScale);
            void Middle(int id, int target)
            {
                SendMessageW(BarWindow, 0x207, 16, Pos(X(id), 15));
                SendMessageW(BarWindow, 0x208, 0, Pos(X(target), 15));
                Flush();
            }
            void PointTo(float x, float y)
            {
                // The real pointer remains on the desktop, far from this
                // fixture. Supply leave explicitly, like the wheel tests.
                trackingPanel = true;
                SendMessageW(panel, 0x200, 0, Pos(Px(x), Px(y)));
                Flush();
            }
            void TapArea(HudBlade.Area a)
            {
                float x = a.X + a.W / 2, y = a.Y + a.H / 2;
                PointTo(x, y);
                Click(panel, Px(x), Px(y)); Flush();
            }
            void Scrub(int from, int to, int bottom)
            {
                float x0 = ScopeLayout.Position(from), x1 = ScopeLayout.Position(to);
                PointTo(x0, 95);
                SendMessageW(panel, 0x201, 1, Pos(Px(x0), Px(95)));
                SendMessageW(panel, 0x200, 1, Pos(Px(x1), Px(bottom)));
                Flush();
                SendMessageW(panel, 0x202, 0, Pos(Px(x1), Px(bottom)));
                Flush();
            }
            void ProbeWheel(int delta, bool control = true)
            {
                nuint w = (nuint)(ushort)(short)delta << 16;
                SendMessageW(panel, 0x20A, control ? w | 8 : w, 0);
                Flush();
            }
            void Push(int i, bool changed = false, bool expired = false, string noFrames = null)
            {
                var sample = new Sample
                {
                    Time = start + 1000L * i, Cpu = i % 100, Gpu = 100, Memory = 75, ForegroundFrames = noFrames == null,
                    VramUsed = 6, VramTotal = i == 59 ? double.NaN : 12,
                    FrameCount = noFrames == null ? 60 : 0, FrameTimingExpired=expired, ForegroundPid = changed ? 92 : 91, FrameEpoch = changed ? 502u : 501u,
                    FrameChain = changed ? 4u : 3u, FrameSource = changed ? "切换后" : "取样时", Backend = noFrames ?? "DXGI",
                    Fps = i == 41 ? 26 : 60, P99 = i == 41 ? 42 : 17, Low = i == 41 ? 13.4 : 52,
                    BrainStatus = "温控只读", Authority = "Active", RuleFlags = 1,
                    LearningTarget = "fixture.exe", LearningTargetId = "301ffcb3ab5940078d2e4c6d4f14d0ab",
                    BaselineWindows = 3127, YieldWindows = 8, EfficiencyWindows = 2, NegativeFeedback = 1,
                    CompetitionState = "watching", CompetitionMs = 2400, CompetitionRequiredMs = 5000,
                    CompetitionReason = "等待同一批任务下的第二段独立慢帧"
                };
                App.Board.Push(sample);
                App.Latest = sample;
            }
            Retreat();
            scales[0] = scale;
            App.Edit(c =>
            {
                c.Auto = false; c.Page = 0; c.Dodge = true; c.Horizon.Pinned = false; c.Brain.DryRun = false;
                c.Lite = scale == 1.5f; c.Profiles[0].Opacity = scale == 2f ? .75f : -1;
            });
            for (int i = 0; i < 60; i++) if (i != 14) Push(i);
            Notify(); Flush();
            Expand(); Flush();
            int revision = App.Config.Revision;
            revealUntil = 0;
            Check(state == HorizonState.Clarity && frame.Slots[0].Value == "温控只读" && frame.Slots[0].Sub == "",
                mode + " never labels missing temperature normal");
            Check(frame.Slots[4].Value == "6" && frame.Slots[4].Unit == "GiB" && frame.Slots[4].Sub == "" &&
                frame.Slots[4].Count == 0 && float.IsNaN(frame.Slots[4].Percent),
                mode + " a missing VRAM capacity keeps the quantity without inventing a gauge");
            Middle(2, 3);
            Check(!panelOpen, mode + " crossing a slot cancels middle click");
            SendMessageW(BarWindow, 0x207, 16, Pos(X(2), 15));
            SendMessageW(BarWindow, 0x200, 16, Pos(X(2) + 19, 15));
            SendMessageW(BarWindow, 0x208, 0, Pos(X(2), 15)); Flush();
            Check(!panelOpen, mode + " moving out and back cannot trigger a readout");
            Middle(2, 2);
            Check(panelShown && drawer.Tab == HudBlade.Metric && frame.Slots[2].Selected && drawer.CanInspect &&
                drawer.Metric == "CPU" && App.Config.Revision == revision && GetCapture() == 0,
                mode + " middle click selects measure, no global binding or settings write");
            PointTo(ScopeLayout.Position(14), 97);
            Check(drawer.Cursor == 14 && drawer.Times[14] == 0 && float.IsNaN(drawer.History[14]),
                mode + " missing time remains blank");
            SendMessageW(panel, 0x2A3, 0, 0); Flush();
            Check(drawer.Cursor == -1 && !overPanel, mode + " leaving a live plot clears its cursor");
            PointTo(ScopeLayout.Position(41), 97);
            long submitted = panelDraws;
            PointTo(ScopeLayout.Position(41), 100);
            Check(drawer.Cursor == 41 && drawer.History[41] == 41 && drawer.Times[41] == start + 41000 &&
                panelDraws == submitted, mode + " moving vertically over the same second adds no draw");
            int feedbackBefore = App.Feedback, exemptBefore = App.Exempt;
            Check(ScopeLayout.Hit(drawer, 120, 225) == -1 && ScopeLayout.Hit(drawer, 340, 225) == -1,
                mode + " readout detail rows cannot trigger a jump before freezing");
            Click(panel, Px(ScopeLayout.Position(41)), Px(97)); Flush();
            TapArea(ScopeLayout.MinCard);
            Check(drawer.Held && drawer.Cursor == 0 && drawer.History[0] == 0 && drawer.Times[0] == start,
                mode + " minimum card retains a true zero");
            TapArea(ScopeLayout.MaxCard);
            Check(drawer.Held && drawer.Cursor == 59 && drawer.History[59] == 59 &&
                ScopeLayout.Range(drawer, drawer.History).Count == 59, mode + " maximum card and valid count exclude gaps");
            Scrub(59, 14, 97);
            Check(drawer.Held && drawer.Cursor == 14 && drawer.Times[14] == 0 && float.IsNaN(drawer.History[14]) &&
                GetCapture() == 0, mode + " held drag can reach a gap and releases capture");
            ProbeWheel(60); ProbeWheel(60, false);
            Check(drawer.Held && drawer.Tab == HudBlade.Metric && drawer.Cursor == 14,
                mode + " fractional plot and tab wheel gestures cannot combine");
            ProbeWheel(60); ProbeWheel(60);
            Check(drawer.Cursor == 13 && drawer.History[13] == 13, mode + " Ctrl+wheel steps one second");
            ProbeWheel(-240);
            Check(drawer.Cursor == 15 && drawer.History[15] == 15, mode + " a two-step wheel message advances by two grid cells");
            ProbeWheel(-7200); ProbeWheel(7200);
            Check(drawer.Held && drawer.Cursor == 0 && drawer.Tab == HudBlade.Metric, mode + " a fast held wheel clamps at the edges");
            var resume = ScopeLayout.ResumeButton;
            float resumeX = resume.X + resume.W / 2, resumeY = resume.Y + resume.H / 2;
            PointTo(resumeX, resumeY);
            Check(drawer.Hover == HudBlade.Resume && drawer.Held && drawer.Cursor == 0,
                mode + " hovering the clock previews resume without moving a frozen second");
            SendMessageW(panel, 0x201, 1, Pos(Px(resumeX), Px(resumeY)));
            SendMessageW(panel, 0x202, 0, Pos(Px(215), Px(26))); Flush();
            Check(drawer.Held && drawer.Cursor == 0 && drawer.Tab == HudBlade.Metric && GetCapture() == 0,
                mode + " releasing a clock press on another button does not resume or change tabs");
            TapArea(resume);
            Check(!drawer.Held && drawer.Cursor == -1 && ScopeLayout.Hit(drawer, resumeX, resumeY) < 0 &&
                App.Config.Revision == revision && App.Feedback == feedbackBefore && App.Exempt == exemptBefore,
                mode + " frozen clock resumes the metric without a setting or scheduling action");
            TapArea(resume);
            Check(!drawer.Held && drawer.Tab == HudBlade.Metric, mode + " a live clock is inert");
            PointTo(ScopeLayout.Position(41), 97);
            Click(panel, Px(ScopeLayout.Position(41)), Px(97)); Flush();
            Check(drawer.Held && drawer.Cursor == 41, mode + " the metric can freeze again after a clock resume");
            Click(panel, Px(353), Px(26)); Flush();
            Check(drawer.Tab == HudBlade.Pacing && drawer.Cursor == -1 && drawer.CanInspect, mode + " tab resets the probe");
            TapArea(ScopeLayout.PeakButton);
            Check(drawer.Held && drawer.Cursor == 41 && drawer.P99History[41] == 42 &&
                drawer.FpsHistory[41] == 26, mode + " P99 jump freezes aligned readings from live");
            TapArea(ScopeLayout.PeakButton);
            Check(!drawer.Held && drawer.Cursor < 0, mode + " the peak shortcut also restores live");
            int px = Px(ScopeLayout.Position(41)), py = Px(175);
            PointTo(ScopeLayout.Position(41), 175);
            string captured = drawer.Clock;
            SendMessageW(panel, 0x201, 1, Pos(px, py));
            Push(60); Notify(); Flush();
            SendMessageW(panel, 0x202, 0, Pos(px, py)); Flush();
            Check(drawer.Held && drawer.Cursor == 41 && drawer.Clock == captured && drawer.FpsHistory[41] == 26 &&
                drawer.P99History[41] == 42 && Math.Abs(drawer.LowHistory[41] - 13.4f) < .001f,
                mode + " displayed FPS, P99 and Low freeze together across a racing sample");
            long frozenDraws = panelDraws;
            for (int i = 61; i < 135; i++) Push(i, true);
            Notify(); Flush();
            PointTo(ScopeLayout.Position(57), 88);
            Check(drawer.Held && drawer.Cursor == 41 && drawer.Times[41] == start + 41000 &&
                drawer.Clock == captured && drawer.Source.Contains("取样时") && drawer.LowHistory[41] == 13.4f &&
                panelDraws == frozenDraws, mode + " held sample and source survive a minute, changed presenter and pointer movement");
            Scrub(41, 25, 175);
            Check(drawer.Held && drawer.Cursor == 25 && drawer.Times[25] == start + 25000 && drawer.Clock == captured &&
                drawer.P99History[25] == 17 && drawer.Source.Contains("取样时"),
                mode + " cross-track scrub stays on the frozen application's minute");
            TapArea(ScopeLayout.PeakButton);
            Check(drawer.Held && drawer.Cursor == 41 && drawer.Clock == captured && drawer.P99History[41] == 42 &&
                App.Config.Revision == revision && App.Feedback == feedbackBefore && App.Exempt == exemptBefore,
                mode + " jumping back to the peak cannot report, exempt or change settings");
            int reports = App.Feedback;
            PointTo(62, 323);
            Check(drawer.Held && drawer.Cursor == 41 && drawer.Clock == captured && App.Feedback == reports &&
                drawer.Hint.Contains("点击前 15 秒") && drawer.Hint.Contains("不受定格影响") &&
                drawer.Hint.Contains("撤回让路并暂停 30 分钟") && drawer.Hint.Length * 13 <= 476,
                mode + " feedback hover explains the live interval without changing the frozen point or submitting");
            Click(panel, px, py); Flush();
            Check(!drawer.Held && drawer.Cursor == -1 && drawer.Clock == ScopeLayout.Clock(start + 134000) &&
                drawer.Source.Contains("切换后") && drawer.LowHistory[41] == 52 && drawer.Times[41] > start + 60000,
                mode + " unfreeze reads the current ring atomically");
            Check(ScopeLayout.JumpIndex(drawer, HudBlade.Peak) == 59,
                mode + " a tied peak selects the most recent second");
            PointTo(420, 284);
            SendMessageW(panel, 0x201, 1, Pos(Px(420), Px(284)));
            Push(135, true); Notify(); Flush();
            SendMessageW(panel, 0x202, 0, Pos(Px(420), Px(284))); Flush();
            Check(drawer.Held && drawer.Cursor == 59 && drawer.Times[59] == start + 134000,
                mode + " peak shortcut binds to the samples visible at mouse-down");
            TapArea(ScopeLayout.PeakButton);
            Check(!drawer.Held && drawer.Times[59] == start + 135000, mode + " live shortcut picks up a racing sample");
            TapArea(ScopeLayout.PeakButton);
            Scrub(59, 41, 175);
            TapArea(resume);
            Check(drawer.Tab == HudBlade.Pacing && !drawer.Held && drawer.Cursor == -1 &&
                drawer.Times[59] == start + 135000 && App.Feedback == reports && App.Exempt == exemptBefore,
                mode + " frozen clock also resumes both traces from a non-peak second");
            PointTo(62, 323);
            Check(!drawer.Held && drawer.Hint.Contains("刚才 15 秒") && !drawer.Hint.Contains("定格") &&
                App.Feedback == reports, mode + " leaving the held view restores the ordinary feedback hint");
            FastTelemetryPlane cores = default;
            cores.CoreCount = 28;
            cores.Header.ValidMask = 4;
            cores.CoreSampleQpc = Stopwatch.GetTimestamp();
            for (int i = 0; i < 28; i++)
            {
                cores.CoreEfficiencyClass[i] = (byte)(i < 16 ? 1 : 0);
                cores.CoreLoads[i] = i == 23 ? float.NaN : i;
                cores.CoreParked[i] = (byte)(i == 11 ? 1 : 0);
            }
            App.Bus.Plane1Fast.Publish(in cores);
            Click(panel, Px(279), Px(25)); Flush();
            bool matched = drawer.Tab == HudBlade.Cpu && drawer.CoreCount == 28;
            foreach (int id in new[]{0,11,15,16,23,27})
            {
                var cell = ScopeLayout.Cell(id, 16, 28);
                PointTo(cell.X + cell.W / 2, cell.Y + cell.H / 2);
                matched &= drawer.Core == id;
            }
            Check(matched && drawer.Parked[11] == 1 && float.IsNaN(drawer.CoreLoads[23]),
                mode + " logical processor identifiers, parked and missing states match the selected cell");
            Click(panel, Px(419), Px(25)); Flush();
            Check(drawer.Core == -1 && drawer.Tab == HudBlade.Brain && drawer.Intent.Contains("2.4 / 5 秒") &&
                drawer.Progress.Contains("样本段") && drawer.Progress.Contains("自然观测 3127") && drawer.Progress.Contains("移至能效核 2") &&
                drawer.FeedbackCount == "反馈 1 次" && drawer.Thermal.Contains("只读"),
                mode + " scheduler exposes observation counts, intervention counts and actual competition duration");
            Click(panel, Px(215), Px(25)); Flush();
            PointTo(ScopeLayout.Position(33), 92);
            Click(panel, Px(ScopeLayout.Position(33)), Px(92)); Flush();
            Check(drawer.Held, mode + " numeric metric can also freeze");
            lastSampleAt = Environment.TickCount64 - 10500; Flush();
            bool blank = true;
            for (int i = 1; i < frame.Count; i++) blank &= frame.Slots[i].Value == "—" && frame.Slots[i].Count == 0 &&
                float.IsNaN(frame.Slots[i].Percent) && !frame.Slots[i].Label.Contains("°C");
            Check(stale && drawer.Offline && !drawer.CanProtect && !drawer.Held && !drawer.CanInspect &&
                frame.Slots[0].Value == "采样中断" && blank, mode + " stalled telemetry clears data, trend, gauge, selection and exemption");
            Push(136, true); Notify(); Flush();
            Check(!stale && !drawer.Offline && drawer.CanProtect && drawer.CanInspect && drawer.History[^1] == 36,
                mode + " fresh sample restores the live readout");
            Check(frame.Slots[4].Percent == 50 && frame.Slots[4].Count > 0,
                mode + " valid VRAM capacity restores the gauge");
            int exempt = App.Exempt;
            const string nextTask = "97330b7a627b4a01ae599eb82c2fe0b0";
            var beforeGap = renderedTarget;
            SendMessageW(panel, 0x201, 1, Pos(Px(201), Px(323)));
            lastSampleAt = Environment.TickCount64 - SampleTimeoutMs;
            SendMessageW(panel, 0x202, 0, Pos(Px(201), Px(323)));
            Check(!stale && App.Exempt == exempt && drawer.Notice.Contains("采样中断"),
                mode + " expiration between down and up cannot submit before the next idle pass");
            Push(137, true); Notify(); Flush();
            Check(drawer.CanProtect && beforeGap != renderedTarget && !beforeGap.TryProtect(out _) && App.Exempt == exempt,
                mode + " a recovered worker cannot inherit an exemption gesture across a silent gap");
            PanelNotice("上一次操作的确认");
            PointTo(201, 323);
            Check(drawer.Hint == drawer.Target && drawer.Hint.Contains("fixture.exe"),
                mode + " hover exposes the current worker above an unrelated confirmation");
            SendMessageW(panel, 0x201, 1, Pos(Px(201), Px(323)));
            Check(drawer.Hint == drawer.Target, mode + " holding the button keeps the current worker visible");
            Push(138, true); App.Latest.LearningTargetId = nextTask; Notify(); Flush();
            Check(!drawer.CanProtect && drawer.Hint.Contains("移开") && drawer.Hint.Contains("fixture.exe"),
                mode + " a replacement task disarms an already pressed button");
            SendMessageW(panel, 0x202, 0, Pos(Px(201), Px(323)));
            Check(App.Exempt == exempt && drawer.Notice.Contains("目标已变化"),
                mode + " a new task with the same name between press and release is never exempted");
            Click(panel, Px(201), Px(323)); Flush();
            Check(App.Exempt == exempt && !drawer.CanProtect, mode + " retry without pointer movement remains disarmed");
            PointTo(60, 220); PointTo(201, 323);
            Check(drawer.CanProtect && drawer.Hint.Contains("fixture.exe") && !drawer.Hint.Contains("移开"),
                mode + " deliberate re-entry arms the new worker and reveals its name");

            // TrackPopupMenu dispatches the regular update message while the
            // outer loop is blocked. Exercise that path without a real menu.
            Push(139, true); Notify(); Flush();
            Check(!drawer.CanProtect && drawer.Hint.Contains("目标已变化"),
                mode + " changing tasks under a stationary pointer also requires re-entry");
            PointTo(60, 220); PointTo(201, 323);
            Click(panel, Px(201), Px(323)); Flush();
            Check(App.Exempt == exempt + 1 && drawer.Hint.Contains("已请求豁免") && drawer.Hint.Contains("fixture.exe"),
                mode + " confirmation naming the current worker remains visible");
            exempt = App.Exempt;
            PointTo(60, 220);
            var menuItem = renderedTarget;
            activeMenu = true;
            try
            {
                lastSampleAt = Environment.TickCount64 - 8000;
                Push(140, true); SendMessageW(Handle, Update, 0, 0);
                Check(Environment.TickCount64 - lastSampleAt < 1000 && FreshForAction(App.Latest) &&
                    menuItem == HudTarget.Read(App.Latest), mode + " an open menu receives new samples without redrawing");
                lastSampleAt = Environment.TickCount64 - SampleTimeoutMs;
                SendMessageW(Handle, Update, 0, 0);
                Check(!FreshForAction(App.Latest) && !menuItem.TryProtect(out string why) && why.Contains("采样中断") &&
                    App.Exempt == exempt, mode + " a duplicate update cannot prolong an expired tray item");
                Push(141, true); SendMessageW(Handle, Update, 0, 0);
                Check(FreshForAction(App.Latest) && !menuItem.TryProtect(out _) && App.Exempt == exempt,
                    mode + " same worker after a menu interruption requires a new selection");
                var previousTask = HudTarget.Read(App.Latest);
                Push(142, true); App.Latest.LearningTargetId = nextTask; SendMessageW(Handle, Update, 0, 0);
                Check(!previousTask.TryProtect(out _) && App.Exempt == exempt,
                    mode + " a menu item cannot transfer to the next episode");
            }
            finally { activeMenu = false; Flush(); }
            Click(panel, Px(488), Px(26)); Flush();
            Check(!panelOpen && !frame.Slots[2].Selected && drawer.Cursor == -1 && !drawer.Held,
                mode + " dismissal clears selection and probe");
            Push(143, true, true); Notify(); Flush();
            Click(BarWindow, X(1), 15); Flush();
            Check(drawer.Tab == HudBlade.Pacing && frame.Slots[1].Value == "—" && frame.Slots[1].Count == 0 &&
                drawer.FramesUnavailable && !drawer.CanInspect && drawer.Fps == "—" && drawer.P99 == "—" && drawer.Source.Contains("过期"),
                mode + " a stale foreground reading is cleared from the bar and the pacing drawer");
            Middle(1, 1);
            Check(drawer.Tab == HudBlade.Metric && drawer.Value == "—" && drawer.Details.Length == 1 &&
                drawer.Details[0].Contains("过期") && !drawer.CanInspect,
                mode + " middle click cannot reveal stale FPS or percentile details");
            Push(144, true); Notify(); Flush();
            Check(drawer.CanInspect && drawer.Value.Contains("60") && float.IsNaN(drawer.History[^2]),
                mode + " fresh FPS restores the metric with a gap at the expired second");
            Push(145, true, noFrames: "ETW 受限 (5)"); Notify(); Flush();
            Click(panel, Px(353), Px(26)); Flush();
            Check(drawer.FramesUnavailable && !drawer.CanInspect && drawer.Source == "前台帧采集受限" &&
                !drawer.Source.Contains("切换后") && ScopeLayout.Hit(drawer, 420, 284) < 0,
                mode + " capture restriction requires explicit backend evidence and has no hidden peak action");
            Push(146, true, noFrames: "DXGI / D3D9"); Notify(); Flush();
            Check(drawer.FramesUnavailable && drawer.Source == "前台画面缺测",
                mode + " an idle foreground is not described as a permission problem");
            Push(147, true); Notify(); Flush();
            Check(!drawer.FramesUnavailable && drawer.CanInspect && drawer.Source.Contains("切换后") &&
                drawer.Fps == "60" && App.Config.Revision == revision,
                mode + " valid submissions automatically replace the empty view");
            Click(panel, Px(488), Px(26)); Flush();
            App.Suppressed = true; Notify(); Flush();
            long draws = Draws;
            Middle(2, 2);
            Check(!shown && !panelShown && draws == Draws && App.Config.Revision == revision,
                mode + " protected screen ignores middle clicks");
            App.Suppressed = false; Notify(); Flush();
            start += 200000;
        }
        Monitors();
        App.Latest = previous;
        Retreat(); dirty = true; Flush();
    }
}
