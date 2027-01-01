#nullable enable
using System;
using System.Collections.Generic;

namespace Pulse;

// Keep one short numeric summary. Never store a PID or game title in the
// console response, the game replay file, the decision journal or the CSV.
internal sealed class MatchMemory
{
    private const int LifetimeMs = 30 * 60000;
    private int pid, actions;
    private long birth, lastTick = -1, lastTime, lowMs;
    private bool lastLow, live, ended;
    private double minimum, margin, commit, leagueUi, browser;

    internal void Observe(Sample s, ProcessBook book, long now)
    {
        if (s.Locked || now < lastTick || now - lastTick >= LifetimeMs) Clear();
        if (s.Locked) return;
        if (!s.GameForeground || s.InvalidContext || !book.Ready || !book.ForegroundKnown ||
            !book.All.TryGetValue(s.ForegroundPid, out var fg) || !(s.Available >= 0 && s.Available <= s.Total) ||
            !double.IsFinite(GameMemory.Margin(s.Total, s.Commit)) || s.Time <= 0)
        {
            live = lastLow = false;
            if (book.Ready && pid != 0 && (!book.All.TryGetValue(pid, out var old) || old.Birth != birth)) ended = true;
            return;
        }
        Observe(s, book.All, fg.Birth, now);
    }

    internal void Observe(Sample s, Dictionary<int, JobRecord> rows, long ownerBirth, long now)
    {
        if (ended || pid != s.ForegroundPid || birth != ownerBirth)
        {
            Clear();
            pid = s.ForegroundPid;
            birth = ownerBirth;
        }
        double line = GameMemory.Margin(s.Total, s.Commit);
        bool low = s.Available < line;
        if (live && lastLow && low && now - lastTick is > 0 and <= 2000) lowMs += now - lastTick;
        lastLow = low;
        live = true;
        lastTime = s.Time;
        lastTick = now;
        if (s.Available >= minimum) return;
        minimum = s.Available;
        margin = line;
        commit = s.Commit;
        leagueUi = browser = double.NaN;
        if (s.ProcessScanStamp <= 0 || now - s.ProcessScanStamp is < 0 or > 1500) return;
        double client = 0, web = 0;
        const StringComparison ci = StringComparison.OrdinalIgnoreCase;
        foreach (var r in rows.Values)
        {
            if (r.Id == pid) continue;
            double size = r.ResidentBytes < 0 ? double.NaN : r.ResidentBytes / 1048576d;
            if (r.Name.Equals("LeagueClientUx.exe", ci) || r.Name.Equals("LeagueClientUxRender.exe", ci)) client += size;
            else if (r.Name.Equals("chrome.exe", ci) || r.Name.Equals("msedge.exe", ci)) web += size;
        }
        leagueUi = client;
        browser = web;
    }

    private void Clear()
    {
        live = ended = lastLow = false;
        pid = actions = 0;
        birth = lastTime = lowMs = 0;
        lastTick = -1;
        minimum = double.PositiveInfinity;
        margin = commit = leagueUi = browser = double.NaN;
    }

    internal void CountAction() { if (live) actions++; }

    internal GameReview? Read(long now) => lastTick < 0 || now - lastTick is < 0 or >= LifetimeMs ? null : new()
    {
        Time = lastTime, Live = live, MinAvailableGiB = minimum, MarginGiB = margin,
        CommitPct = commit, LowSeconds = (int)(lowMs / 1000), Actions = actions,
        LeagueUiMiB = leagueUi, BrowserMiB = browser
    };
}
