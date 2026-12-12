// Journal.cs — Milo's local work journal: what you worked on, when, kept ONLY on this PC.
//
// Where:   %LOCALAPPDATA%\Milo\journal.db (Local AppData never roams and is not under OneDrive).
// What:    the foreground app + window title every 15 s (consecutive samples merge into one span), idle/lock periods,
//          git commits and branch switches (no messages, no diffs), Claude Code state changes per session, and /focus
//          sessions (times and counts only, schema v2).
// Never:   screenshots, keystrokes, clipboard, file contents. Excluded windows (private browsing, password managers)
//          leave no row at all. /private pauses everything; /forget deletes a time range; rows older than
//          JournalRetentionDays (30) are purged. Raw window titles never leave the PC unless SendWindowTitles is on:
//          anything that sends journal data to an AI must go through Journal.ForAI().
//
// This file holds the pure, testable parts (storage, sampling decisions, git change detection). The Win32 and
// timer glue is JournalService.cs; the /commands are Commands.cs.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Milo
{
    public sealed class JournalSpan
    {
        public long Id, StartUtc, EndUtc;
        public string App, Title, Project;
        public long Seconds { get { return Math.Max(0, EndUtc - StartUtc); } }
    }

    public sealed class JournalEvent
    {
        public long Id, TsUtc;
        public string Kind, Project, Detail, Session;
        public JournalEvent() { }
        public JournalEvent(string kind, long ts, string project, string detail) { Kind = kind; TsUtc = ts; Project = project; Detail = detail; }
    }

    // ====================================================================== storage
    public sealed class Journal : IDisposable
    {
        public const int SchemaVersion = 2;
        public const int MaxTitle = 200;

        readonly object gate = new object();
        SqliteDb db;
        public readonly string FilePath;

        public static string DefaultFolder { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Milo"); } }
        public static string DefaultPath { get { return Path.Combine(DefaultFolder, "journal.db"); } }

        public Journal(string path)
        {
            FilePath = path;
            string dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            db = new SqliteDb(path);
            try
            {
                db.Exec("PRAGMA journal_mode=WAL");
                db.Exec("PRAGMA synchronous=NORMAL");
                db.Exec("PRAGMA secure_delete=ON");    // deleted rows are overwritten with zeros, so /forget really forgets
                Migrate();
            }
            catch { db.Dispose(); db = null; throw; }
        }

        Journal(string path, SqliteDb readOnlyDb) { FilePath = path; db = readOnlyDb; ReadOnly = true; }

        /// <summary>True for a journal opened with <see cref="OpenReadOnly"/> (every write throws).</summary>
        public readonly bool ReadOnly;

        /// <summary>
        /// The journal as another process sees it (Terminal Milo, Cli.cs): a read-only connection that never creates the file,
        /// never migrates, never changes a pragma and can't write (SQLITE_OPEN_READONLY + query_only), with the usual 5 s busy
        /// timeout. In WAL mode it never blocks the running Milo's writer. Null when there is no journal file (or no schema yet).
        /// </summary>
        public static Journal OpenReadOnly(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            var d = new SqliteDb(path, true);
            try
            {
                d.Exec("PRAGMA query_only=1");
                if (d.ScalarInt64("PRAGMA user_version") < 1) { d.Dispose(); return null; }   // created but never set up: nothing to read
            }
            catch { d.Dispose(); throw; }
            return new Journal(path, d);
        }

        public void Dispose() { lock (gate) { if (db != null) { db.Dispose(); db = null; } } }

        internal SqliteDb Db { get { if (db == null) throw new ObjectDisposedException("Journal"); return db; } }

        public int UserVersion { get { lock (gate) return (int)Db.ScalarInt64("PRAGMA user_version"); } }

        void Migrate()
        {
            int v = (int)db.ScalarInt64("PRAGMA user_version");
            if (v < 1)
            {
                db.Transaction(delegate
                {
                    db.Exec("CREATE TABLE IF NOT EXISTS spans (id INTEGER PRIMARY KEY, start_utc INTEGER NOT NULL, end_utc INTEGER NOT NULL, " +
                            "app TEXT NOT NULL, title TEXT NOT NULL, project TEXT NULL)");
                    db.Exec("CREATE INDEX IF NOT EXISTS spans_start ON spans(start_utc)");
                    db.Exec("CREATE INDEX IF NOT EXISTS spans_end ON spans(end_utc)");
                    db.Exec("CREATE TABLE IF NOT EXISTS events (id INTEGER PRIMARY KEY, ts_utc INTEGER NOT NULL, kind TEXT NOT NULL, " +
                            "project TEXT NULL, detail TEXT NULL, session TEXT NULL)");
                    db.Exec("CREATE INDEX IF NOT EXISTS events_ts ON events(ts_utc)");
                    db.Exec("CREATE INDEX IF NOT EXISTS events_kind_ts ON events(kind, ts_utc)");
                    db.Exec("PRAGMA user_version=1");
                });
            }
            if (v < 2)
            {
                // v2: /focus sessions (no app names, no titles: just times and counts)
                db.Transaction(delegate
                {
                    db.Exec("CREATE TABLE IF NOT EXISTS focus_sessions (id INTEGER PRIMARY KEY, start_utc INTEGER NOT NULL, end_utc INTEGER NOT NULL, " +
                            "planned_min INTEGER NOT NULL, focused_min INTEGER NOT NULL, nudges INTEGER NOT NULL, completed INTEGER NOT NULL)");
                    db.Exec("CREATE INDEX IF NOT EXISTS focus_start ON focus_sessions(start_utc)");
                    db.Exec("PRAGMA user_version=2");
                });
            }
            // future: if (v < 3) { ... PRAGMA user_version=3 }
        }

        // ---------------------------------------------------------------- focus sessions (v2)
        public long InsertFocusSession(FocusRecord r)
        {
            lock (gate)
            {
                Db.Exec("INSERT INTO focus_sessions(start_utc, end_utc, planned_min, focused_min, nudges, completed) VALUES(?, ?, ?, ?, ?, ?)",
                        r.StartUtc, Math.Max(r.StartUtc, r.EndUtc), (long)r.PlannedMin, (long)r.FocusedMin, (long)r.Nudges, r.Completed ? 1L : 0L);
                return Db.LastInsertRowId;
            }
        }

        /// <summary>Focus sessions that started in [fromUtc, toUtc), oldest first.</summary>
        public List<FocusRecord> FocusSessions(long fromUtc, long toUtc)
        {
            lock (gate)
                return Db.Query("SELECT id, start_utc, end_utc, planned_min, focused_min, nudges, completed FROM focus_sessions WHERE start_utc >= ? AND start_utc < ? ORDER BY start_utc, id",
                    r => new FocusRecord { Id = r.Int64(0), StartUtc = r.Int64(1), EndUtc = r.Int64(2), PlannedMin = (int)r.Int64(3), FocusedMin = (int)r.Int64(4), Nudges = (int)r.Int64(5), Completed = r.Int64(6) != 0 },
                    fromUtc, toUtc);
        }

        // ---------------------------------------------------------------- writes
        public long InsertSpan(long startUtc, long endUtc, string app, string title, string project)
        {
            lock (gate)
            {
                Db.Exec("INSERT INTO spans(start_utc, end_utc, app, title, project) VALUES(?, ?, ?, ?, ?)",
                        startUtc, Math.Max(startUtc, endUtc), app ?? "", title ?? "", project);
                return Db.LastInsertRowId;
            }
        }

        /// <summary>Moves a span's end forward (never backward).</summary>
        public void ExtendSpan(long id, long endUtc)
        {
            lock (gate) Db.Exec("UPDATE spans SET end_utc = MAX(end_utc, ?) WHERE id = ?", endUtc, id);
        }

        /// <summary>Pulls a span's end back (never before its start). Used when idle is detected after the fact.</summary>
        public void TrimSpanEnd(long id, long endUtc)
        {
            lock (gate) Db.Exec("UPDATE spans SET end_utc = MAX(start_utc, MIN(end_utc, ?)) WHERE id = ?", endUtc, id);
        }

        public void RecordEvent(JournalEvent e)
        {
            lock (gate)
                Db.Exec("INSERT INTO events(ts_utc, kind, project, detail, session) VALUES(?, ?, ?, ?, ?)", e.TsUtc, e.Kind, e.Project, e.Detail, e.Session);
        }

        /// <summary>
        /// Deletes everything in [fromUtc, toUtc). Spans entirely inside are deleted; spans that straddle a boundary are
        /// clipped so no second of the range survives (a span covering the whole range is split in two). Events inside
        /// the range are deleted. Returns rows deleted; <paramref name="trimmed"/> = spans clipped or split.
        /// </summary>
        public int Forget(long fromUtc, long toUtc, out int trimmed)
        {
            int deleted = 0, clipped = 0;
            if (toUtc <= fromUtc) { trimmed = 0; return 0; }
            lock (gate)
            {
                Db.Transaction(delegate
                {
                    // 1. a span that covers the whole range: keep the part after it as a new row, then cut the original at fromUtc
                    clipped += Db.Exec("INSERT INTO spans(start_utc, end_utc, app, title, project) " +
                                       "SELECT ?, end_utc, app, title, project FROM spans WHERE start_utc < ? AND end_utc > ?", toUtc, fromUtc, toUtc);
                    Db.Exec("UPDATE spans SET end_utc = ? WHERE start_utc < ? AND end_utc > ?", fromUtc, fromUtc, toUtc);
                    // 2. entirely inside
                    deleted += Db.Exec("DELETE FROM spans WHERE start_utc >= ? AND end_utc <= ?", fromUtc, toUtc);
                    // 3. straddling the start / the end
                    clipped += Db.Exec("UPDATE spans SET end_utc = ? WHERE start_utc < ? AND end_utc > ?", fromUtc, fromUtc, fromUtc);
                    clipped += Db.Exec("UPDATE spans SET start_utc = ? WHERE start_utc < ? AND end_utc > ?", toUtc, toUtc, toUtc);
                    deleted += Db.Exec("DELETE FROM events WHERE ts_utc >= ? AND ts_utc < ?", fromUtc, toUtc);
                    deleted += Db.Exec("DELETE FROM focus_sessions WHERE start_utc < ? AND end_utc >= ?", toUtc, fromUtc);   // any overlap
                });
                Checkpoint();
            }
            trimmed = clipped;
            return deleted;
        }

        public int Forget(long fromUtc, long toUtc) { int t; return Forget(fromUtc, toUtc, out t); }

        /// <summary>Removes everything older than <paramref name="days"/> days (spans that cross the cutoff are clipped to it).</summary>
        public int Purge(int days, long nowUtc)
        {
            if (days < 1) days = 1;
            long cutoff = nowUtc - days * 86400L;
            int deleted = 0;
            lock (gate)
            {
                Db.Transaction(delegate
                {
                    deleted += Db.Exec("DELETE FROM spans WHERE end_utc < ?", cutoff);
                    Db.Exec("UPDATE spans SET start_utc = ? WHERE start_utc < ?", cutoff, cutoff);
                    deleted += Db.Exec("DELETE FROM events WHERE ts_utc < ?", cutoff);
                    deleted += Db.Exec("DELETE FROM focus_sessions WHERE end_utc < ?", cutoff);   // the growth meter lives in settings, so it never shrinks
                });
                Checkpoint();
            }
            return deleted;
        }

        // After a delete, copy the (zeroed) pages back into the main file and empty the WAL, so the old text doesn't
        // linger in journal.db-wal either.
        void Checkpoint() { try { Db.Exec("PRAGMA wal_checkpoint(TRUNCATE)"); } catch { } }

        // ---------------------------------------------------------------- reads (for later stages: recap, focus, ...)
        /// <summary>Spans that overlap [fromUtc, toUtc), oldest first.</summary>
        public List<JournalSpan> Spans(long fromUtc, long toUtc)
        {
            lock (gate)
                return Db.Query("SELECT id, start_utc, end_utc, app, title, project FROM spans WHERE end_utc >= ? AND start_utc < ? ORDER BY start_utc, id",
                    r => new JournalSpan { Id = r.Int64(0), StartUtc = r.Int64(1), EndUtc = r.Int64(2), App = r.Text(3), Title = r.Text(4), Project = r.Text(5) },
                    fromUtc, toUtc);
        }

        /// <summary>Events in [fromUtc, toUtc), oldest first; kind = null for all kinds.</summary>
        public List<JournalEvent> Events(long fromUtc, long toUtc, string kind = null)
        {
            Func<SqliteRow, JournalEvent> map = r => new JournalEvent { Id = r.Int64(0), TsUtc = r.Int64(1), Kind = r.Text(2), Project = r.Text(3), Detail = r.Text(4), Session = r.Text(5) };
            lock (gate)
                return kind == null
                    ? Db.Query("SELECT id, ts_utc, kind, project, detail, session FROM events WHERE ts_utc >= ? AND ts_utc < ? ORDER BY ts_utc, id", map, fromUtc, toUtc)
                    : Db.Query("SELECT id, ts_utc, kind, project, detail, session FROM events WHERE kind = ? AND ts_utc >= ? AND ts_utc < ? ORDER BY ts_utc, id", map, kind, fromUtc, toUtc);
        }

        /// <summary>The <paramref name="limit"/> most recent spans (by start), oldest first. For `milo journal tail`.</summary>
        public List<JournalSpan> LatestSpans(int limit)
        {
            lock (gate)
            {
                var l = Db.Query("SELECT id, start_utc, end_utc, app, title, project FROM spans ORDER BY start_utc DESC, id DESC LIMIT ?",
                    r => new JournalSpan { Id = r.Int64(0), StartUtc = r.Int64(1), EndUtc = r.Int64(2), App = r.Text(3), Title = r.Text(4), Project = r.Text(5) },
                    (long)Math.Max(0, limit));
                l.Reverse();
                return l;
            }
        }

        /// <summary>The <paramref name="limit"/> most recent events, oldest first.</summary>
        public List<JournalEvent> LatestEvents(int limit)
        {
            lock (gate)
            {
                var l = Db.Query("SELECT id, ts_utc, kind, project, detail, session FROM events ORDER BY ts_utc DESC, id DESC LIMIT ?",
                    r => new JournalEvent { Id = r.Int64(0), TsUtc = r.Int64(1), Kind = r.Text(2), Project = r.Text(3), Detail = r.Text(4), Session = r.Text(5) },
                    (long)Math.Max(0, limit));
                l.Reverse();
                return l;
            }
        }

        public long CountSpans() { lock (gate) return Db.ScalarInt64("SELECT COUNT(*) FROM spans"); }
        public long CountEvents() { lock (gate) return Db.ScalarInt64("SELECT COUNT(*) FROM events"); }

        // ---------------------------------------------------------------- the gate for anything that leaves the PC
        /// <summary>
        /// The ONLY form of a span that may be sent off this PC (e.g. to the brain for a recap): app + project, and the
        /// window title only when the user turned SendWindowTitles on.
        /// </summary>
        public static JournalSpan ForAI(JournalSpan s, bool sendWindowTitles)
        {
            if (s == null) return null;
            return new JournalSpan { Id = s.Id, StartUtc = s.StartUtc, EndUtc = s.EndUtc, App = s.App, Project = s.Project, Title = sendWindowTitles ? s.Title : null };
        }

        public static JournalSpan ForAI(JournalSpan s, Settings settings) { return ForAI(s, settings != null && settings.SendWindowTitles); }

        // ---------------------------------------------------------------- time helpers
        static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        public static long ToUnix(DateTime t) { return (long)Math.Floor((t.ToUniversalTime() - Epoch).TotalSeconds); }
        public static DateTime FromUnix(long secs) { return Epoch.AddSeconds(secs); }
        public static long NowUnix() { return ToUnix(DateTime.UtcNow); }
        public static string LocalTime(long secs) { return FromUnix(secs).ToLocalTime().ToString("HH:mm"); }
    }

    // ====================================================================== sampling decisions (pure, no Win32)
    public sealed class JournalSample
    {
        public long NowUtc;
        public string App, Title, Project;     // App = process name without .exe
        public double IdleSeconds;
        public bool Locked, Private, Self;     // Self = one of Milo's own windows
    }

    public enum SampleAction { Skip, Extend, Insert }

    public sealed class SampleDecision
    {
        public SampleAction Action;
        public string Reason;                  // why a sample was skipped: locked | private | idle | self | none | excluded
        public string App, Title, Project;     // only set for Extend / Insert
        public bool ContinuesPrevious;         // Insert straight after a recorded sample: the previous span ends now
        public long? TrimCurrentTo;            // idle detected: the open span really ended when input stopped
        public readonly List<JournalEvent> Events = new List<JournalEvent>();
    }

    public sealed class JournalSampler
    {
        public const int IntervalSeconds = 15;
        public const int IdleThresholdSeconds = 120;
        public const int MaxGapSeconds = 45;   // samples further apart than this (sleep, a stalled timer) never join one span

        public static readonly string[] DefaultExclude = { "InPrivate", "Incognito", "Private Browsing", "1Password", "KeePass", "Bitwarden", "LastPass", "Dashlane" };

        readonly string[] exclude;
        bool idle, inRun, open;
        long activeSinceUtc, lastRecordedUtc;
        string openApp, openTitle;

        public JournalSampler(IEnumerable<string> excludeList)
        {
            exclude = (excludeList ?? new string[0]).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToArray();
        }

        /// <summary>Forget the open span: the next recorded sample starts a new one.</summary>
        public void Reset() { open = false; }

        public bool IsExcluded(string app, string title)
        {
            foreach (var x in exclude)
                if ((app != null && app.IndexOf(x, StringComparison.OrdinalIgnoreCase) >= 0) ||
                    (title != null && title.IndexOf(x, StringComparison.OrdinalIgnoreCase) >= 0)) return true;
            return false;
        }

        public static string CleanTitle(string title)
        {
            if (string.IsNullOrEmpty(title)) return "";
            var sb = new StringBuilder(Math.Min(title.Length, Journal.MaxTitle + 8));
            foreach (char c in title) sb.Append(char.IsControl(c) ? ' ' : c);
            string t = sb.ToString().Trim();
            if (t.Length > Journal.MaxTitle)
            {
                int cut = Journal.MaxTitle;
                if (char.IsHighSurrogate(t[cut - 1])) cut--;           // don't split an emoji in half
                t = t.Substring(0, cut);
            }
            return t;
        }

        public SampleDecision Next(JournalSample s)
        {
            var d = new SampleDecision();
            long now = s.NowUtc;
            // Locked or private: record nothing at all, not even idle transitions. Lock/unlock events come from SessionSwitch.
            if (s.Locked || string.Equals(s.App, "LockApp", StringComparison.OrdinalIgnoreCase)) return Skip(d, "locked");
            if (s.Private) return Skip(d, "private");
            if (!inRun) { inRun = true; activeSinceUtc = now; }

            // idle: no input for 2 minutes. Timestamps never reach back before this run of observable samples began.
            bool nowIdle = s.IdleSeconds >= IdleThresholdSeconds;
            long inputAt = Math.Max(activeSinceUtc, now - (long)Math.Max(0, s.IdleSeconds));
            if (nowIdle && !idle)
            {
                idle = true;
                d.Events.Add(new JournalEvent("idle_start", inputAt, null, null));
                if (open) d.TrimCurrentTo = inputAt;
            }
            else if (!nowIdle && idle)
            {
                idle = false;
                d.Events.Add(new JournalEvent("idle_end", inputAt, null, null));
            }
            if (nowIdle) { open = false; d.Action = SampleAction.Skip; d.Reason = "idle"; return d; }

            if (open && now - lastRecordedUtc > MaxGapSeconds) open = false;
            if (s.Self) { open = false; d.Action = SampleAction.Skip; d.Reason = "self"; return d; }
            if (string.IsNullOrEmpty(s.App)) { open = false; d.Action = SampleAction.Skip; d.Reason = "none"; return d; }
            // excluded: no app, no title, no project. It only ends the current span.
            if (IsExcluded(s.App, s.Title)) { open = false; d.Action = SampleAction.Skip; d.Reason = "excluded"; return d; }

            string title = CleanTitle(s.Title);
            string app = s.App.Length > 100 ? s.App.Substring(0, 100) : s.App;
            d.App = app; d.Title = title; d.Project = s.Project;
            if (open && app == openApp && title == openTitle) d.Action = SampleAction.Extend;
            else
            {
                d.Action = SampleAction.Insert;
                d.ContinuesPrevious = open;
                open = true; openApp = app; openTitle = title;
            }
            lastRecordedUtc = now;
            return d;
        }

        SampleDecision Skip(SampleDecision d, string reason)
        {
            inRun = false; open = false;
            d.Action = SampleAction.Skip; d.Reason = reason;
            return d;
        }

        /// <summary>A window title like "Journal.cs - milo - Visual Studio Code" → "milo", if milo is a known repo folder.</summary>
        public static string ProjectFromTitle(string title, IEnumerable<string> projectFolders)
        {
            if (string.IsNullOrEmpty(title) || projectFolders == null) return null;
            var parts = title.Split(new[] { " - ", " — ", " – ", " | ", "\\", "/", " ● " }, StringSplitOptions.RemoveEmptyEntries)
                             .Select(x => x.Trim().TrimStart('●', '•', ' ')).ToList();
            foreach (var f in projectFolders)
                if (!string.IsNullOrEmpty(f) && parts.Any(x => string.Equals(x, f, StringComparison.OrdinalIgnoreCase))) return f;
            return null;
        }
    }

    // ====================================================================== git changes between radar polls (pure)
    public sealed class GitWatch
    {
        sealed class Seen { public string Branch; public DateTime LastCommitUtc; }
        readonly Dictionary<string, Seen> seen = new Dictionary<string, Seen>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Compares each repo with the previous poll. A repo seen for the first time (incl. everything on the first poll
        /// after startup) only seeds. Branch switch → "branch" (detail = new branch name); same branch with a newer HEAD
        /// commit → "commit" (no message, no hash). Repos with errors are ignored.
        /// </summary>
        public List<JournalEvent> Changes(IEnumerable<RepoInfo> repos, long nowUtc)
        {
            var events = new List<JournalEvent>();
            if (repos == null) return events;
            foreach (var r in repos)
            {
                if (r == null || r.Error != null || string.IsNullOrEmpty(r.Path)) continue;
                Seen before;
                var now = new Seen { Branch = r.Branch, LastCommitUtc = r.LastCommitUtc };
                if (seen.TryGetValue(r.Path, out before))
                {
                    if (!string.IsNullOrEmpty(now.Branch) && !string.IsNullOrEmpty(before.Branch) && now.Branch != before.Branch)
                        events.Add(new JournalEvent("branch", nowUtc, r.Name, now.Branch.Length > 100 ? now.Branch.Substring(0, 100) : now.Branch));
                    else if (now.LastCommitUtc > before.LastCommitUtc)
                    {
                        long ts = Journal.ToUnix(now.LastCommitUtc);
                        if (ts > nowUtc || ts < nowUtc - 86400) ts = nowUtc;   // clock skew or an old commit pulled in: use "now"
                        events.Add(new JournalEvent("commit", ts, r.Name, null));
                    }
                }
                seen[r.Path] = now;
            }
            return events;
        }
    }

    // ====================================================================== recorder: decisions → rows (testable with a temp DB)
    public sealed class JournalRecorder
    {
        readonly Journal journal;
        readonly JournalSampler sampler;
        readonly Func<long, bool> paused;      // private or journal switched off, at a given time
        readonly object gate = new object();
        readonly Dictionary<string, string> claudeLast = new Dictionary<string, string>();
        readonly GitWatch git = new GitWatch();
        long currentId, resumedAtUtc;
        long forgotFrom = long.MaxValue, forgotTo = long.MinValue;   // last /forget range, up to the moment it ran
        bool wasPaused;

        public JournalRecorder(Journal journal, IEnumerable<string> exclude, Func<long, bool> isPaused)
        {
            this.journal = journal;
            sampler = new JournalSampler(exclude);
            paused = isPaused ?? (t => false);
            wasPaused = paused(Journal.NowUnix());
        }

        public Journal Journal { get { return journal; } }

        public SampleDecision Tick(JournalSample s)
        {
            lock (gate)
            {
                if (Forgotten(s.NowUtc))
                {
                    // captured just before a /forget but applied after it: drop it, or it would re-create a row in the range
                    sampler.Reset(); currentId = 0;
                    return new SampleDecision { Action = SampleAction.Skip, Reason = "forgotten" };
                }
                bool p = paused(s.NowUtc);
                if (wasPaused && !p) { journal.RecordEvent(new JournalEvent("private_off", s.NowUtc, null, null)); resumedAtUtc = s.NowUtc; }   // a timed /private ran out
                wasPaused = p;
                if (p) { s.Private = true; claudeLast.Clear(); }
                try
                {
                    var d = sampler.Next(s);
                    foreach (var e in d.Events) journal.RecordEvent(e);
                    if (d.TrimCurrentTo.HasValue && currentId != 0) journal.TrimSpanEnd(currentId, d.TrimCurrentTo.Value);
                    switch (d.Action)
                    {
                        case SampleAction.Skip: currentId = 0; break;
                        case SampleAction.Extend:
                            if (currentId != 0) journal.ExtendSpan(currentId, s.NowUtc);
                            else currentId = journal.InsertSpan(s.NowUtc, s.NowUtc, d.App, d.Title, d.Project);
                            break;
                        case SampleAction.Insert:
                            if (d.ContinuesPrevious && currentId != 0) journal.ExtendSpan(currentId, s.NowUtc);
                            currentId = journal.InsertSpan(s.NowUtc, s.NowUtc, d.App, d.Title, d.Project);
                            break;
                    }
                    return d;
                }
                catch { sampler.Reset(); currentId = 0; throw; }
            }
        }

        /// <summary>
        /// lock, unlock, commit, branch, ... Dropped while paused, and so is anything stamped before the last resume
        /// (e.g. a commit made during /private but only noticed by the radar afterwards). Returns true if a row was written.
        /// </summary>
        public bool Event(JournalEvent e)
        {
            lock (gate)
            {
                if (paused(e.TsUtc) || e.TsUtc < resumedAtUtc || Forgotten(e.TsUtc)) return false;
                journal.RecordEvent(e);
                return true;
            }
        }

        /// <summary>private_on / private_off: written even though the journal is (about to be) paused, so a recap can say "paused".</summary>
        public void PrivacyMarker(bool on, long nowUtc)
        {
            lock (gate)
            {
                journal.RecordEvent(new JournalEvent(on ? "private_on" : "private_off", nowUtc, null, null));
                wasPaused = on;
                if (!on) resumedAtUtc = nowUtc;
                sampler.Reset(); currentId = 0; claudeLast.Clear();
            }
        }

        /// <summary>One row per state CHANGE per Claude Code session (not one per tool call).</summary>
        public bool Claude(string state, string project, string session, long nowUtc)
        {
            if (string.IsNullOrEmpty(state)) return false;
            lock (gate)
            {
                if (paused(nowUtc)) { claudeLast.Clear(); return false; }
                if (Forgotten(nowUtc)) return false;
                string key = session ?? "", last;
                if (claudeLast.TryGetValue(key, out last) && last == state) return false;
                if (claudeLast.Count > 64 && !claudeLast.ContainsKey(key)) claudeLast.Clear();   // forgotten sessions don't pile up
                claudeLast[key] = state;
                if (state == "sleep") claudeLast.Remove(key);                                    // session ended
                journal.RecordEvent(new JournalEvent("claude", nowUtc, project, state) { Session = session });
                return true;
            }
        }

        /// <summary>Git changes since the last radar poll (the first poll only seeds). Returns rows written.</summary>
        public int Repos(IEnumerable<RepoInfo> repos, long nowUtc)
        {
            lock (gate)
            {
                int n = 0;
                foreach (var e in git.Changes(repos, nowUtc)) if (Event(e)) n++;
                return n;
            }
        }

        /// <summary>
        /// Deletes [fromUtc, toUtc) and makes sure nothing grows back into it: the open span is closed, and samples or
        /// events stamped inside the range up to <paramref name="nowUtc"/> (captured before, delivered after) are dropped.
        /// </summary>
        public int Forget(long fromUtc, long toUtc, long nowUtc, out int trimmed)
        {
            lock (gate)
            {
                sampler.Reset(); currentId = 0; claudeLast.Clear();
                forgotFrom = fromUtc; forgotTo = Math.Min(toUtc, nowUtc + 1);
                return journal.Forget(fromUtc, toUtc, out trimmed);
            }
        }

        bool Forgotten(long ts) { return ts >= forgotFrom && ts < forgotTo; }

        public int Purge(int days, long nowUtc) { lock (gate) return journal.Purge(days, nowUtc); }
    }
}
