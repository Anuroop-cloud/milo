// Resume.cs — "Where was I?": the pure, testable half. ResumeBuilder turns journal rows + the radar's repo list into a
// ResumeModel (last three things, open repos, Claude Code sessions waiting on you); AwayTracker decides WHEN to show it
// (back after more than 10 minutes away, or the first return of a new local day = the morning card).
// No network, no brain, no clock reads: every input (including "now") is passed in, so the same rows give the same card.
// Window titles appear only as a short local hint on this PC's own card; nothing here sends anything anywhere.
// The card itself is ResumeCard.cs; the wiring (lock/unlock, idle, /resume) is in Pet.cs and Commands.cs.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Milo
{
    public enum ResumeKind { Normal, Morning }

    public sealed class ResumeItem
    {
        public string Key, Label, Hint, Project, Path;   // Key = project or app; Path = repo folder (null if unknown)
        public long Seconds, LastUtc;
    }

    public sealed class ResumeRepo
    {
        public string Name, Path, Branch;
        public int Dirty, Ahead;
        public DateTime LastTouchedUtc;
        public string Detail;                            // "5 changes · 2 unpushed · main"
    }

    public sealed class ResumeAgent
    {
        public string Project, Session, State, Path;     // State = "attention" | "done"
        public long TsUtc;
    }

    public sealed class ResumeModel
    {
        public ResumeKind Kind;
        public long NowUtc, AwaySeconds;                 // AwaySeconds = 0 for /resume
        public readonly List<ResumeItem> Last = new List<ResumeItem>();
        public readonly List<ResumeRepo> Repos = new List<ResumeRepo>();
        public readonly List<ResumeAgent> Agents = new List<ResumeAgent>();
        public string LastDayLabel;                      // morning: "yesterday", "on Thursday", ...
        public string Message;                           // friendly note when the journal is off or empty (null otherwise)
        public long BuildMs;

        public bool IsEmpty { get { return Last.Count == 0 && Repos.Count == 0 && Agents.Count == 0; } }
        public ResumeItem LastTask { get { return Last.Count > 0 ? Last[0] : null; } }

        public string Title
        {
            get
            {
                if (Kind == ResumeKind.Morning) return "Good morning";
                if (AwaySeconds > 0) return "Welcome back · away " + ResumeBuilder.Duration(AwaySeconds);
                return "Where was I?";
            }
        }

        public string LastHeading
        {
            get { return Kind == ResumeKind.Morning ? "You ended " + (LastDayLabel ?? "last time") + " on" : "Last things"; }
        }

        /// <summary>The plain-text version (the bar's reply for /resume).</summary>
        public string ToText()
        {
            var sb = new StringBuilder();
            sb.Append(Title).Append('.');
            if (Message != null) sb.Append(' ').Append(Message);
            if (Last.Count > 0)
            {
                sb.Append('\n').Append(LastHeading).Append(": ");
                sb.Append(string.Join("; ", Last.Select(i => i.Label + (i.Hint != null ? " (" + i.Hint + ")" : "") + " " + ResumeBuilder.Duration(i.Seconds)).ToArray()));
            }
            if (Repos.Count > 0)
                sb.Append("\nOpen repos: ").Append(string.Join("; ", Repos.Select(r => r.Name + " — " + r.Detail).ToArray()));
            if (Agents.Count > 0)
                sb.Append("\nWaiting on you: ").Append(string.Join("; ", Agents.Select(a => (a.Project ?? "Claude Code") + " (" + ResumeBuilder.AgentState(a.State) + ")").ToArray()));
            return sb.ToString();
        }
    }

    public static class ResumeBuilder
    {
        public const long MinItemSeconds = 60;              // a "thing" you spent less than a minute on isn't one
        public const long AgentWindowSeconds = 12 * 3600;   // a Claude Code session waiting longer than this is forgotten
        public const long OvernightGapSeconds = 4 * 3600;   // no activity this long before now = the last working day is over
        public const long DayBreakSeconds = 8 * 3600;       // ...and the day began after the previous gap this long (a long lunch doesn't split it)
        public const long MaxDaySeconds = 18 * 3600;        // a working day never reaches back further than this from its last span
        public const long WindowSeconds = 14 * 86400L;      // how far back the journal is read
        public const int MaxLast = 3, MaxRepos = 5, MaxAgents = 4;

        /// <summary>Reads the journal (may be null = unavailable) and builds the card. Never throws for an empty or missing journal.</summary>
        public static ResumeModel FromJournal(Journal journal, IList<RepoInfo> repos, long nowUtc, ResumeKind kind, long awaySeconds, bool journalOn, TimeZoneInfo tz)
        {
            List<JournalSpan> spans = new List<JournalSpan>();
            List<JournalEvent> claude = new List<JournalEvent>();
            if (journal != null && journalOn)   // switched off: old rows aren't shown either
            {
                spans = journal.Spans(nowUtc - WindowSeconds, nowUtc + 1);
                claude = journal.Events(nowUtc - AgentWindowSeconds, nowUtc + 1, "claude");
            }
            var m = Build(spans, claude, repos, nowUtc, kind, awaySeconds, tz);
            if (journal == null || !journalOn)
                m.Message = journalOn ? "The journal isn't available right now, so I only know about your repos."
                                      : "The journal is switched off, so I only know about your repos.";
            else if (m.IsEmpty) m.Message = "Nothing to pick up yet. I'll have more once the journal has watched you work for a bit.";
            else if (m.Last.Count == 0) m.Message = "No recent work in the journal.";
            return m;
        }

        public static ResumeModel Build(IList<JournalSpan> spans, IList<JournalEvent> events, IList<RepoInfo> repos, long nowUtc, ResumeKind kind, long awaySeconds, TimeZoneInfo tz)
        {
            tz = tz ?? TimeZoneInfo.Local;
            var m = new ResumeModel { Kind = kind, NowUtc = nowUtc, AwaySeconds = Math.Max(0, awaySeconds) };
            var ordered = (spans ?? new JournalSpan[0]).Where(s => s != null && s.StartUtc <= nowUtc)
                                                         .OrderBy(s => s.StartUtc).ThenBy(s => s.Id).ToList();
            if (kind == ResumeKind.Morning)
            {
                var day = LastWorkingDay(ordered, nowUtc, tz);
                m.Last.AddRange(LastThings(day, repos));
                if (day.Count > 0) m.LastDayLabel = DayLabel(day[day.Count - 1].EndUtc, nowUtc, tz);
            }
            else m.Last.AddRange(LastThings(ordered, repos));
            m.Repos.AddRange(OpenRepos(repos, nowUtc));
            m.Agents.AddRange(WaitingAgents(events, repos, nowUtc));
            return m;
        }

        // ------------------------------------------------------------------ last things
        sealed class Group { public string Key, Project, App; public long Seconds, LastUtc; public JournalSpan Longest; }

        /// <summary>
        /// Consecutive spans with the same project (or, without one, the same app) form one group; groups under a minute
        /// are dropped; the most recent group of each distinct project/app wins, with the total time on it in the window.
        /// </summary>
        public static List<ResumeItem> LastThings(IList<JournalSpan> orderedSpans, IList<RepoInfo> repos)
        {
            var groups = new List<Group>();
            Group cur = null;
            foreach (var s in orderedSpans)
            {
                string key = KeyOf(s);
                if (key == null) continue;
                if (cur == null || !string.Equals(cur.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    cur = new Group { Key = key, Project = string.IsNullOrEmpty(s.Project) ? null : s.Project, App = s.App };
                    groups.Add(cur);
                }
                cur.Seconds += s.Seconds;
                cur.LastUtc = Math.Max(cur.LastUtc, s.EndUtc);
                if (cur.Longest == null || s.Seconds >= cur.Longest.Seconds) cur.Longest = s;   // ties: the later one
            }
            var kept = groups.Where(g => g.Seconds >= MinItemSeconds).ToList();
            var items = new List<ResumeItem>();
            var byKey = new Dictionary<string, ResumeItem>(StringComparer.OrdinalIgnoreCase);
            for (int i = kept.Count - 1; i >= 0; i--)
            {
                var g = kept[i];
                ResumeItem it;
                if (byKey.TryGetValue(g.Key, out it)) { it.Seconds += g.Seconds; continue; }
                it = new ResumeItem
                {
                    Key = g.Key, Label = g.Key, Project = g.Project, Seconds = g.Seconds, LastUtc = g.LastUtc,
                    Hint = TitleHint(g.Longest != null ? g.Longest.Title : null, g.Project, g.App),
                    Path = g.Project != null ? RepoPath(repos, g.Project) : null
                };
                byKey[g.Key] = it;
                items.Add(it);
            }
            // most recent first; equal end times fall back to the key so the order never depends on hashing
            return items.OrderByDescending(x => x.LastUtc).ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase).Take(MaxLast).ToList();
        }

        static string KeyOf(JournalSpan s)
        {
            if (!string.IsNullOrEmpty(s.Project)) return s.Project;
            return string.IsNullOrEmpty(s.App) ? null : s.App;
        }

        /// <summary>"Journal.cs - milo - Visual Studio Code" → "Journal.cs": the first part of the title that isn't the project or the app.</summary>
        public static string TitleHint(string title, string project, string app)
        {
            if (string.IsNullOrEmpty(title)) return null;
            foreach (var raw in title.Split(new[] { " - ", " — ", " – ", " | " }, StringSplitOptions.RemoveEmptyEntries))
            {
                string p = raw.Trim().TrimStart('●', '•', ' ').Trim();
                if (p.Length == 0) continue;
                if (project != null && string.Equals(p, project, StringComparison.OrdinalIgnoreCase)) continue;
                if (app != null && string.Equals(p, app, StringComparison.OrdinalIgnoreCase)) continue;
                if (p.Length > 36) { int cut = 35; if (char.IsHighSurrogate(p[cut - 1])) cut--; p = p.Substring(0, cut).TrimEnd() + "…"; }
                return p;
            }
            return null;
        }

        // ------------------------------------------------------------------ morning
        /// <summary>
        /// The spans of the last working day. It ends at the last span before the most recent gap of 4+ hours (overnight)
        /// and starts after the previous gap of 8+ hours, at most 18 hours earlier. If there is no 4-hour gap at all (you
        /// worked through the night), it's the spans that started before local midnight, within the same 18 hours.
        /// </summary>
        public static List<JournalSpan> LastWorkingDay(IList<JournalSpan> orderedSpans, long nowUtc, TimeZoneInfo tz)
        {
            var s = orderedSpans;
            int end = -1;   // index of the last span before the overnight gap
            for (int i = s.Count - 1; i >= 0; i--)
            {
                long nextStart = i == s.Count - 1 ? nowUtc : s[i + 1].StartUtc;
                if (nextStart - s[i].EndUtc >= OvernightGapSeconds) { end = i; break; }
            }
            if (end < 0)
            {
                long midnight = LocalMidnightUtc(nowUtc, tz);
                for (int i = s.Count - 1; i >= 0; i--) if (s[i].StartUtc < midnight) { end = i; break; }
                if (end < 0) return new List<JournalSpan>();
            }
            long floor = s[end].EndUtc - MaxDaySeconds;
            int start = end;
            while (start > 0 && s[start].StartUtc - s[start - 1].EndUtc < DayBreakSeconds && s[start - 1].EndUtc > floor) start--;
            var day = new List<JournalSpan>();
            for (int i = start; i <= end; i++) day.Add(s[i]);
            return day;
        }

        static long LocalMidnightUtc(long nowUtc, TimeZoneInfo tz)
        {
            DateTime local = TimeZoneInfo.ConvertTimeFromUtc(Journal.FromUnix(nowUtc), tz).Date;
            return Journal.ToUnix(TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), tz));
        }

        public static string DayLabel(long utc, long nowUtc, TimeZoneInfo tz)
        {
            DateTime then = TimeZoneInfo.ConvertTimeFromUtc(Journal.FromUnix(utc), tz).Date;
            DateTime today = TimeZoneInfo.ConvertTimeFromUtc(Journal.FromUnix(nowUtc), tz).Date;
            int days = (int)(today - then).TotalDays;
            if (days <= 0) return "earlier today";
            if (days == 1) return "yesterday";
            if (days < 7) return "on " + then.ToString("dddd", CultureInfo.InvariantCulture);
            return "on " + then.ToString("d MMM", CultureInfo.InvariantCulture);
        }

        // ------------------------------------------------------------------ repos
        /// <summary>Uncommitted or unpushed repos (not dormant, no errors), most recently touched first.</summary>
        public static List<ResumeRepo> OpenRepos(IList<RepoInfo> repos, long nowUtc)
        {
            if (repos == null) return new List<ResumeRepo>();
            return repos.Where(r => r != null && r.Error == null && !string.IsNullOrEmpty(r.Path) && (r.Dirty > 0 || r.Ahead > 0) &&
                                    (Journal.FromUnix(nowUtc) - r.LastTouchedUtc).TotalDays < RepoInfo.DormantDays)
                        .OrderByDescending(r => r.LastTouchedUtc).ThenBy(r => r.Name ?? "", StringComparer.OrdinalIgnoreCase)
                        .Take(MaxRepos)
                        .Select(r => new ResumeRepo { Name = r.Name ?? r.Folder, Path = r.Path, Branch = r.Branch, Dirty = r.Dirty, Ahead = r.Ahead, LastTouchedUtc = r.LastTouchedUtc, Detail = RepoDetail(r) })
                        .ToList();
        }

        static string RepoDetail(RepoInfo r)
        {
            var parts = new List<string>();
            if (r.Dirty > 0) parts.Add(r.Dirty + (r.Dirty == 1 ? " uncommitted change" : " uncommitted changes"));
            if (r.Ahead > 0) parts.Add(r.Ahead + " unpushed");
            if (!string.IsNullOrEmpty(r.Branch)) parts.Add(r.Branch);
            return string.Join(" · ", parts.ToArray());
        }

        static string RepoPath(IList<RepoInfo> repos, string project)
        {
            if (repos == null || project == null) return null;
            foreach (var r in repos)
                if (r != null && (string.Equals(r.Folder, project, StringComparison.OrdinalIgnoreCase) || string.Equals(r.Name, project, StringComparison.OrdinalIgnoreCase)))
                    return r.Path;
            return null;
        }

        // ------------------------------------------------------------------ agents
        /// <summary>
        /// Claude Code sessions whose LAST recorded state is "attention" (needs you) or "done" (finished, unseen), within
        /// the last 12 hours. Any later state in the same session (thinking, working, ended, ...) means it's not waiting.
        /// </summary>
        public static List<ResumeAgent> WaitingAgents(IList<JournalEvent> events, IList<RepoInfo> repos, long nowUtc)
        {
            var last = new Dictionary<string, JournalEvent>(StringComparer.Ordinal);
            var order = (events ?? new JournalEvent[0]).Where(e => e != null && e.Kind == "claude" && e.TsUtc <= nowUtc)
                                                         .OrderBy(e => e.TsUtc).ThenBy(e => e.Id);
            foreach (var e in order)
            {
                string key = !string.IsNullOrEmpty(e.Session) ? "s:" + e.Session : "p:" + (e.Project ?? "");
                last[key] = e;
            }
            return last.Values.Where(e => (e.Detail == "attention" || e.Detail == "done") && nowUtc - e.TsUtc <= AgentWindowSeconds)
                       .OrderBy(e => e.Detail == "attention" ? 0 : 1).ThenByDescending(e => e.TsUtc).ThenBy(e => e.Session ?? "", StringComparer.Ordinal)
                       .Take(MaxAgents)
                       .Select(e => new ResumeAgent { Project = string.IsNullOrEmpty(e.Project) ? null : e.Project, Session = e.Session, State = e.Detail, TsUtc = e.TsUtc, Path = RepoPath(repos, e.Project) })
                       .ToList();
        }

        public static string AgentState(string state) { return state == "attention" ? "needs you" : "finished, waiting for you"; }

        // ------------------------------------------------------------------ formatting
        public static string Duration(long secs)
        {
            if (secs < 60) return secs + " s";
            long min = secs / 60;
            if (min < 60) return min + " min";
            long h = min / 60, rem = min % 60;
            if (h < 48) return rem == 0 ? h + " h" : h + " h " + rem + " min";
            return (h / 24) + " days";
        }

        public static string Ago(long utc, long nowUtc)
        {
            long d = Math.Max(0, nowUtc - utc);
            if (d < 120) return "just now";
            return Duration(d) + " ago";
        }
    }

    // ====================================================================== when to show it
    public enum ResumeTrigger { None, Resume, Morning }

    /// <summary>
    /// Watches lock/unlock and idle_start/idle_end (same meaning as the journal's: no input for 2 minutes, back-dated to
    /// the last input) and decides, when you come back, whether to show a card:
    ///   • the first return of a new local day → Morning (once per day, remembered in LastMorningDate),
    ///   • otherwise away for MORE than 10 minutes → Resume,
    ///   • otherwise nothing.
    /// "Away" starts at whichever came first (idle or lock) and ends when you are neither locked nor idle; unlocking
    /// counts as input, so it ends idle too. A morning card needs a real absence: more than 10 minutes, or one that began
    /// on an earlier day (so a 3-minute pause at 00:30 doesn't use up the morning card).
    /// </summary>
    public sealed class AwayTracker
    {
        public const long ThresholdSeconds = 600;

        bool locked, idle;
        long awaySince = -1;
        public string LastMorningDate;                     // "yyyy-MM-dd" (local), persisted by the caller
        public long LastAwaySeconds { get; private set; }

        public AwayTracker(string lastMorningDate) { LastMorningDate = lastMorningDate; }

        public bool Away { get { return awaySince >= 0; } }

        public static string DateKey(DateTime local) { return local.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture); }

        /// <summary>kind = lock | unlock | idle_start | idle_end. tsUtc = when it happened; localAt = that moment in local time.</summary>
        public ResumeTrigger Feed(string kind, long tsUtc, DateTime localAt)
        {
            switch (kind)
            {
                case "lock":
                    locked = true;
                    if (awaySince < 0) awaySince = tsUtc;
                    return ResumeTrigger.None;
                case "idle_start":
                    idle = true;
                    if (awaySince < 0) awaySince = tsUtc;
                    return ResumeTrigger.None;
                case "unlock":
                    if (!locked && !idle && awaySince < 0) return ResumeTrigger.None;
                    locked = false; idle = false;          // typing the password is input
                    return Back(tsUtc, localAt);
                case "idle_end":
                    if (!idle) return ResumeTrigger.None;
                    idle = false;
                    return locked ? ResumeTrigger.None : Back(tsUtc, localAt);
            }
            return ResumeTrigger.None;
        }

        /// <summary>Milo just started: the first start of a new local day shows the morning card.</summary>
        public ResumeTrigger Startup(DateTime localNow)
        {
            string today = DateKey(localNow);
            if (LastMorningDate == today) return ResumeTrigger.None;
            LastMorningDate = today;
            return ResumeTrigger.Morning;
        }

        ResumeTrigger Back(long tsUtc, DateTime localAt)
        {
            if (awaySince < 0) return ResumeTrigger.None;
            long away = Math.Max(0, tsUtc - awaySince);
            DateTime startedLocal = localAt.AddSeconds(-away);
            awaySince = -1;
            LastAwaySeconds = away;
            string today = DateKey(localAt);
            bool longEnough = away > ThresholdSeconds;
            if (LastMorningDate != today && (longEnough || startedLocal.Date < localAt.Date))
            {
                LastMorningDate = today;
                return ResumeTrigger.Morning;
            }
            return longEnough ? ResumeTrigger.Resume : ResumeTrigger.None;
        }
    }
}
