// Focus.cs — /focus: Milo sits and works beside you for a set time, gives ONE gentle nudge when a distracting app comes
// to the front, and adds the focused minutes to a growth meter that never shrinks.
//
// Pure, testable parts: FocusNudger (is this app a distraction, and is a nudge allowed right now?), FocusSession (one
// session's clock: focused seconds minus idle), FocusGrowth (meter levels) and FocusController (/focus commands,
// persistence). The live glue (reading the foreground window every few seconds, the face, the bubble) is in Pet.cs.
//
// Privacy: the foreground app and title are looked at live, on this PC only, to decide about a nudge. Nothing about
// which app it was is stored: a focus session row is just times and counts (Journal.cs, focus_sessions).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Milo
{
    public sealed class FocusRecord
    {
        public long Id, StartUtc, EndUtc;
        public int PlannedMin, FocusedMin, Nudges;
        public bool Completed;
    }

    public enum FocusEvent { None, Nudge, Completed }

    // ====================================================================== nudges
    /// <summary>
    /// One nudge per distraction episode, and at most one nudge per 5 minutes overall. An episode starts when a listed app
    /// (or a window whose title matches a listed word) comes to the front, and ends only after you have been back on a
    /// non-listed app for 60 seconds straight; a quick peek at your editor in between doesn't start a new episode.
    /// While you're idle nothing changes (no nudge, and the episode doesn't end either).
    /// </summary>
    public sealed class FocusNudger
    {
        public const long EpisodeEndSeconds = 60;
        public const long CooldownSeconds = 300;

        public static readonly string[] DefaultApps = { "Discord", "steam", "steamwebhelper", "EpicGamesLauncher", "Spotify", "Telegram", "WhatsApp" };
        public static readonly string[] DefaultTitles = { "YouTube", "Netflix", "Reddit", "Twitter", "X.com", "Twitch", "Instagram" };

        readonly string[] apps, titles;
        bool inEpisode, episodeNudged;
        long backSince = -1, lastNudge = long.MinValue;

        public FocusNudger(IEnumerable<string> distractingApps, IEnumerable<string> distractingTitles)
        {
            apps = Clean(distractingApps);
            titles = Clean(distractingTitles);
        }

        static string[] Clean(IEnumerable<string> list)
        {
            return (list ?? new string[0]).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToArray();
        }

        public bool InEpisode { get { return inEpisode; } }

        /// <summary>App = process name without .exe (exact, case-insensitive); title = a listed word appears as a whole word.</summary>
        public bool IsDistraction(string app, string title)
        {
            if (!string.IsNullOrEmpty(app))
            {
                string a = app.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? app.Substring(0, app.Length - 4) : app;
                foreach (var x in apps) if (string.Equals(a, x, StringComparison.OrdinalIgnoreCase)) return true;
            }
            if (!string.IsNullOrEmpty(title))
                foreach (var x in titles) if (ContainsWord(title, x)) return true;
            return false;
        }

        // "X.com" must not match "dropbox.com": the match needs a non-letter/digit (or the edge) on both sides
        static bool ContainsWord(string hay, string word)
        {
            int from = 0;
            while (from <= hay.Length - word.Length)
            {
                int i = hay.IndexOf(word, from, StringComparison.OrdinalIgnoreCase);
                if (i < 0) return false;
                bool startOk = i == 0 || !char.IsLetterOrDigit(hay[i - 1]);
                int end = i + word.Length;
                bool endOk = end >= hay.Length || !char.IsLetterOrDigit(hay[end]);
                if (startOk && endOk) return true;
                from = i + 1;
            }
            return false;
        }

        /// <summary>Feed one look at the foreground window. Returns true if Milo should nudge now.</summary>
        public bool Tick(long nowUtc, string app, string title, bool idle)
        {
            if (idle) return false;
            if (IsDistraction(app, title))
            {
                backSince = -1;
                if (!inEpisode) { inEpisode = true; episodeNudged = false; }
                if (!episodeNudged && (lastNudge == long.MinValue || nowUtc - lastNudge >= CooldownSeconds))
                {
                    episodeNudged = true; lastNudge = nowUtc;
                    return true;
                }
                return false;
            }
            if (inEpisode)
            {
                if (backSince < 0) backSince = nowUtc;
                if (nowUtc - backSince >= EpisodeEndSeconds) { inEpisode = false; backSince = -1; }
            }
            return false;
        }
    }

    // ====================================================================== one session
    public sealed class FocusSession
    {
        public const double IdleThresholdSeconds = JournalSampler.IdleThresholdSeconds;   // same "away" as the journal: 2 minutes without input
        public const long MaxTickGapSeconds = 120;   // a longer gap between looks (sleep, a hung UI) counts as nothing

        public readonly long StartUtc;
        public readonly int PlannedMin;
        readonly FocusNudger nudger;
        long prev, endUtc;
        bool wasIdle, finished, completed;
        double focused, countedRun;   // countedRun = seconds counted since the last idle/gap, the most an idle stretch can take back
        int nudges;

        public FocusSession(long startUtc, int plannedMin, FocusNudger nudger)
        {
            StartUtc = startUtc; PlannedMin = Math.Max(1, plannedMin);
            this.nudger = nudger ?? new FocusNudger(null, null);
            prev = startUtc;
        }

        public long PlannedEndUtc { get { return StartUtc + PlannedMin * 60L; } }
        public bool Finished { get { return finished; } }
        public bool Completed { get { return completed; } }
        public int Nudges { get { return nudges; } }
        public double FocusedSeconds { get { return focused; } }
        public int FocusedMinutes { get { return (int)Math.Floor(focused / 60.0 + 1e-9); } }
        public long RemainingSeconds(long nowUtc) { return finished ? 0 : Math.Max(0, PlannedEndUtc - nowUtc); }

        /// <summary>One look at the foreground app (null = none / Milo himself) and the seconds since the last input.</summary>
        public FocusEvent Tick(long nowUtc, string app, string title, double idleSeconds)
        {
            if (finished) return FocusEvent.None;
            bool idleNow = idleSeconds >= IdleThresholdSeconds;
            Account(nowUtc, idleSeconds, idleNow);
            bool nudge = nowUtc < PlannedEndUtc && nudger.Tick(nowUtc, app, title, idleNow);
            if (nudge) nudges++;
            if (nowUtc >= PlannedEndUtc) { Finish(PlannedEndUtc, true); return FocusEvent.Completed; }
            return nudge ? FocusEvent.Nudge : FocusEvent.None;
        }

        void Account(long nowUtc, double idleSeconds, bool idleNow)
        {
            long t = Math.Min(nowUtc, PlannedEndUtc);
            if (t <= prev) return;
            long inputAt = nowUtc - (long)Math.Min(1e9, Math.Max(0, idleSeconds));
            double add;
            if (nowUtc - prev > MaxTickGapSeconds) { add = 0; countedRun = 0; }
            else if (idleNow)
            {
                if (!wasIdle)
                {
                    // idle is only known 2 minutes late: take back what was counted after the last input
                    double back = Math.Min(countedRun, Math.Max(0, prev - Math.Max(inputAt, StartUtc)));
                    focused -= back;
                }
                add = Math.Max(0, Math.Min(t, inputAt) - prev);
                countedRun = 0;
            }
            else if (wasIdle) add = Math.Max(0, t - Math.Max(prev, inputAt));   // back: only from the first new input on
            else add = t - prev;
            focused = Math.Max(0, focused + add);
            countedRun += add;
            wasIdle = idleNow;
            prev = t;
        }

        /// <summary>/focus stop (or Milo closing): counts up to now unless you were idle, and ends the session.</summary>
        public void Stop(long nowUtc)
        {
            if (finished) return;
            Account(nowUtc, wasIdle ? IdleThresholdSeconds + Math.Max(0, nowUtc - prev) : 0, wasIdle);
            Finish(Math.Min(Math.Max(nowUtc, StartUtc), PlannedEndUtc), nowUtc >= PlannedEndUtc);
        }

        void Finish(long end, bool done) { finished = true; completed = done; endUtc = end; }

        public FocusRecord ToRecord()
        {
            return new FocusRecord { StartUtc = StartUtc, EndUtc = finished ? endUtc : prev, PlannedMin = PlannedMin, FocusedMin = FocusedMinutes, Nudges = nudges, Completed = completed };
        }
    }

    // ====================================================================== the growth meter
    public static class FocusGrowth
    {
        public static readonly long[] Thresholds = { 0, 60, 300, 1500 };
        public static readonly string[] Names = { "seedling", "sprout", "plant", "tree" };

        public static int LevelIndex(long totalMin)
        {
            int i = 0;
            for (int k = 0; k < Thresholds.Length; k++) if (totalMin >= Thresholds[k]) i = k;
            return i;
        }

        public static string Level(long totalMin) { return Names[LevelIndex(totalMin)]; }

        /// <summary>"sprout · 85 min focused (215 more to plant)".</summary>
        public static string Meter(long totalMin)
        {
            totalMin = Math.Max(0, totalMin);
            int i = LevelIndex(totalMin);
            string s = Names[i] + " · " + totalMin.ToString(CultureInfo.InvariantCulture) + " min focused";
            if (i + 1 < Thresholds.Length) s += " (" + (Thresholds[i + 1] - totalMin).ToString(CultureInfo.InvariantCulture) + " more to " + Names[i + 1] + ")";
            return s;
        }
    }

    // ====================================================================== /focus + persistence
    public sealed class FocusTick
    {
        public FocusEvent Event;
        public string Message;   // bubble / balloon text for a nudge or a finished session
    }

    public sealed class FocusController
    {
        public const int DefaultMinutes = 25, MaxMinutes = 240;
        static readonly string[] NudgeLines = { "psst… back to it?", "still with me? {0} left", "the work misses you · {0} left" };

        readonly object gate = new object();
        readonly Settings S;
        readonly Func<Journal> journal;      // may return null (journal unavailable)
        readonly Action save;
        readonly Action<string> log;
        FocusSession cur;

        public FocusController(Settings settings, Func<Journal> journal, Action save, Action<string> log)
        {
            S = settings; this.journal = journal; this.save = save; this.log = log;
        }

        public bool Active { get { lock (gate) return cur != null && !cur.Finished; } }
        public FocusSession Current { get { lock (gate) return cur; } }

        public long RemainingSeconds(long nowUtc) { lock (gate) return cur == null ? 0 : cur.RemainingSeconds(nowUtc); }

        /// <summary>"/focus [minutes]" or "/focus stop". Returns the reply.</summary>
        public string Command(string args, long nowUtc)
        {
            string a = (args ?? "").Trim().ToLowerInvariant();
            lock (gate)
            {
                bool active = cur != null && !cur.Finished;
                if (a == "stop" || a == "off" || a == "end" || a == "cancel" || a == "done")
                    return active ? StopLocked(nowUtc) : "No focus session is running. /focus starts one (25 min).";
                if (a == "status" || active)
                    return active ? Status(nowUtc) : "No focus session is running. " + Growth();
                int minutes;
                if (!ParseMinutes(a, out minutes)) return "Try /focus (25 min), /focus 50, /focus 1h or /focus stop.";
                cur = new FocusSession(nowUtc, minutes, new FocusNudger(S.FocusDistractions, S.FocusDistractionTitles));
                return "Focusing for " + minutes + " min. I'll sit and work beside you. /focus stop ends it early.";
            }
        }

        public static bool ParseMinutes(string a, out int minutes)
        {
            minutes = DefaultMinutes;
            a = (a ?? "").Trim();
            if (a.Length == 0) return true;
            long n;
            if (!long.TryParse(a, NumberStyles.None, CultureInfo.InvariantCulture, out n))
            {
                long secs;
                if (!Commands.ParseDuration(a, out secs)) return false;
                n = secs / 60;
            }
            if (n < 1 || n > MaxMinutes) return false;
            minutes = (int)n;
            return true;
        }

        string Status(long nowUtc)
        {
            long left = cur.RemainingSeconds(nowUtc);
            return "Focusing: " + Left(left) + " left of " + cur.PlannedMin + " min (" + cur.FocusedMinutes + " min focused so far). /focus stop ends it.";
        }

        static string Left(long secs)
        {
            long m = (secs + 59) / 60;
            return m <= 1 ? (secs <= 0 ? "0 min" : "1 min") : m + " min";
        }

        string Growth() { return "Growth: " + FocusGrowth.Meter(S.FocusMinutesTotal) + "."; }

        /// <summary>One look at the foreground window (called every few seconds while a session runs).</summary>
        public FocusTick Tick(long nowUtc, string app, string title, double idleSeconds)
        {
            lock (gate)
            {
                var r = new FocusTick { Event = FocusEvent.None };
                if (cur == null || cur.Finished) return r;
                r.Event = cur.Tick(nowUtc, app, title, idleSeconds);
                if (r.Event == FocusEvent.Nudge)
                    r.Message = string.Format(CultureInfo.InvariantCulture, NudgeLines[(cur.Nudges - 1) % NudgeLines.Length], Left(cur.RemainingSeconds(nowUtc)));
                else if (r.Event == FocusEvent.Completed)
                    { Record(); r.Message = "Focus done: " + cur.FocusedMinutes + " of " + cur.PlannedMin + " min focused. " + Growth(); }
                return r;
            }
        }

        /// <summary>Milo is closing: keep what was done so far.</summary>
        public void Shutdown(long nowUtc) { lock (gate) { if (cur != null && !cur.Finished) StopLocked(nowUtc); } }

        string StopLocked(long nowUtc)
        {
            cur.Stop(nowUtc);
            Record();
            return (cur.Completed ? "Focus done: " : "Focus stopped: ") + cur.FocusedMinutes + " of " + cur.PlannedMin + " min focused. " + Growth();
        }

        // saves the finished session: minutes into the growth meter (settings), a row into the journal (unless paused)
        void Record()
        {
            var rec = cur.ToRecord();
            S.FocusMinutesTotal = Math.Max(0, S.FocusMinutesTotal) + rec.FocusedMin;
            if (save != null) save();
            try
            {
                var j = journal != null ? journal() : null;
                if (j != null && !S.JournalPausedAt(rec.EndUtc)) j.InsertFocusSession(rec);
            }
            catch (Exception ex) { if (log != null) log("focus: couldn't save the session: " + ex.GetType().Name); }
        }
    }
}
