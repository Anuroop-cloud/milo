// Shift.cs — the "agent shift lead": every running Claude Code / Codex session in one place, which one needs your
// approval, and two lines on what each one did. The pure, testable half:
//   ShiftTracker  per-session state from Claude Code hook events (Bridge.cs) and Codex rollout files (Codex.cs);
//                 stale sessions expire; start / needs-approval / finish come out as ShiftChanges for the journal
//   ShiftView     the panel (rows for the card, plain text for the bar, JSON for GET /sessions) + related journal entries
// No network, no brain, no clock reads: "now" is always passed in. The summary is built from counts and names only.
// Prompts (first 60 characters) appear only on this PC's own card and bar reply: never in the journal, the JSON or the AI.
// The wiring (hooks → tracker, the 30 s Codex scan, /shift, the card, the Ctrl+M note) is in Pet.cs and Commands.cs.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace Milo
{
    public sealed class AgentSession
    {
        public string Key, Source, Session, Project, Cwd;   // Source = "claude" | "codex"; Cwd stays in memory (to open the folder)
        public string State = "idle";                        // idle | thinking | working | done | attention | error | sleep
        public string LastTool, ApprovalTool, LastPrompt;
        public bool NeedsApproval, Waiting, Ended;            // Waiting = a Notification that isn't a permission prompt
        public long StartedUtc, LastUtc, EndedUtc;
        public int ToolCalls, Errors, Prompts;
        public Dictionary<string, int> Tools = new Dictionary<string, int>(StringComparer.Ordinal);
        public List<string> Files = new List<string>();      // file names only, distinct, in the order first touched

        public string SourceName { get { return Source == "codex" ? "Codex" : "Claude Code"; } }
        public bool NeedsYou { get { return !Ended && (NeedsApproval || Waiting); } }

        public AgentSession Clone()
        {
            var c = (AgentSession)MemberwiseClone();
            c.Tools = new Dictionary<string, int>(Tools, StringComparer.Ordinal);
            c.Files = new List<string>(Files);
            return c;
        }

        public void AddFile(string name)
        {
            if (string.IsNullOrEmpty(name)) return;
            if (Files.Contains(name, StringComparer.OrdinalIgnoreCase)) return;
            if (Files.Count < ShiftTracker.MaxFiles) Files.Add(name);
        }

        public void AddTool(string tool)
        {
            if (string.IsNullOrEmpty(tool)) return;
            ToolCalls++; LastTool = tool;
            int n; Tools.TryGetValue(tool, out n); Tools[tool] = n + 1;
        }
    }

    /// <summary>start | approval | finish, for the journal (kind "shift", detail "claude start", "codex finish", ...).</summary>
    public sealed class ShiftChange
    {
        public string Source, Kind, Project, Session;
        public long TsUtc;
        public JournalEvent ToJournal() { return new JournalEvent("shift", TsUtc, Project, Source + " " + Kind) { Session = Session }; }
    }

    // ====================================================================== the tracker (thread-safe)
    public sealed class ShiftTracker
    {
        public const long EndedKeepSeconds = 15 * 60;          // a finished session stays on the panel this long
        public const long StaleSeconds = 3 * 3600;             // no hook for this long: the session is gone (closed without SessionEnd)
        public const long ApprovalStaleSeconds = 12 * 3600;    // ...unless it's waiting for your approval
        public const int MaxSessions = 32, MaxFiles = 40;

        readonly object gate = new object();
        readonly Dictionary<string, AgentSession> sessions = new Dictionary<string, AgentSession>(StringComparer.Ordinal);

        static void Change(List<ShiftChange> list, AgentSession s, string kind, long ts)
        {
            list.Add(new ShiftChange { Source = s.Source, Kind = kind, Project = s.Project, Session = s.Session, TsUtc = ts });
        }

        /// <summary>One Claude Code hook event. Returns the journal-worthy transitions it caused (often none).</summary>
        public List<ShiftChange> Feed(ClaudeEvent e, long nowUtc)
        {
            var changes = new List<ShiftChange>();
            if (e == null || (e.Session == null && e.Project == null)) return changes;   // follower mode: nothing to tell sessions apart by
            string key = "claude:" + (e.Session ?? "p:" + e.Project);
            string hook = e.Hook;
            lock (gate)
            {
                AgentSession s;
                if (!sessions.TryGetValue(key, out s))
                {
                    if (hook == "SessionEnd") return changes;                           // never saw it running: nothing to finish
                    s = new AgentSession { Key = key, Source = "claude", Session = e.Session, StartedUtc = nowUtc };
                    sessions[key] = s;
                    s.Project = e.Project;
                    Change(changes, s, "start", nowUtc);
                    Trim();
                }
                else if (s.Ended && hook != "SessionEnd")
                {
                    // resumed (claude --resume / --continue keeps the id): a new stint
                    s.Ended = false; s.EndedUtc = 0; s.StartedUtc = nowUtc;
                    Change(changes, s, "start", nowUtc);
                }
                if (e.Project != null) s.Project = e.Project;
                if (e.Cwd != null) s.Cwd = e.Cwd;
                s.LastUtc = Math.Max(s.LastUtc, nowUtc);

                switch (hook)
                {
                    case "SessionStart": s.State = "idle"; break;
                    case "UserPromptSubmit":
                        s.Prompts++; if (e.Prompt != null) s.LastPrompt = e.Prompt;
                        ClearNeeds(s); s.State = "thinking"; break;
                    case "PreToolUse":
                        s.AddTool(e.Tool); s.AddFile(e.File);
                        ClearNeeds(s); s.State = "working"; break;
                    case "PostToolUse":
                        s.AddFile(e.File);   // the tool ran, so any approval was given
                        ClearNeeds(s); s.State = "working"; break;
                    case "PostToolUseFailure": s.Errors++; ClearNeeds(s); s.State = "error"; break;
                    case "PermissionRequest":
                    case "Notification":
                        if (e.Approval)
                        {
                            if (!s.NeedsApproval) Change(changes, s, "approval", nowUtc);
                            s.NeedsApproval = true; s.ApprovalTool = e.Tool ?? s.ApprovalTool;
                        }
                        else s.Waiting = true;
                        s.State = "attention"; break;
                    case "Stop": ClearNeeds(s); s.State = "done"; break;
                    case "StopFailure": s.Errors++; s.State = "error"; break;
                    case "SessionEnd":
                        ClearNeeds(s); s.State = "sleep";
                        if (!s.Ended) { s.Ended = true; s.EndedUtc = nowUtc; Change(changes, s, "finish", nowUtc); }
                        break;
                    default: if (e.State != null) s.State = e.State; break;
                }
            }
            return changes;
        }

        static void ClearNeeds(AgentSession s) { s.NeedsApproval = false; s.ApprovalTool = null; s.Waiting = false; }

        /// <summary>
        /// The live Codex sessions from the latest scan (Codex.cs). New ones start, ones that dropped out of the scan
        /// finish, and a pending approval request is reported once.
        /// </summary>
        public List<ShiftChange> UpdateCodex(IList<CodexSession> live, long nowUtc)
        {
            var changes = new List<ShiftChange>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            lock (gate)
            {
                foreach (var c in live ?? new CodexSession[0])
                {
                    if (c == null || string.IsNullOrEmpty(c.Id)) continue;
                    string key = "codex:" + c.Id;
                    seen.Add(key);
                    AgentSession s;
                    if (!sessions.TryGetValue(key, out s) || s.Ended)
                    {
                        s = new AgentSession { Key = key, Source = "codex", Session = c.Id, StartedUtc = c.StartedUtc > 0 ? c.StartedUtc : nowUtc };
                        s.Project = Bridge.ProjectOf(c.Cwd);
                        sessions[key] = s;
                        Change(changes, s, "start", nowUtc);
                        Trim();
                    }
                    s.Project = Bridge.ProjectOf(c.Cwd) ?? s.Project;
                    s.Cwd = c.Cwd ?? s.Cwd;
                    s.LastUtc = Math.Max(s.LastUtc, c.LastUtc);
                    s.State = c.State ?? s.State;
                    s.ToolCalls = c.ToolCalls; s.Errors = c.Errors; s.Prompts = c.Prompts;
                    s.Tools = new Dictionary<string, int>(c.Tools, StringComparer.Ordinal);
                    s.Files = c.Files.Take(MaxFiles).ToList();
                    s.LastTool = c.LastTool; s.LastPrompt = c.LastPrompt ?? s.LastPrompt;
                    if (c.NeedsApproval && !s.NeedsApproval) Change(changes, s, "approval", nowUtc);
                    s.NeedsApproval = c.NeedsApproval; s.ApprovalTool = c.NeedsApproval ? c.ApprovalTool : null;
                }
                foreach (var s in sessions.Values.Where(x => x.Source == "codex" && !x.Ended && !seen.Contains(x.Key)).ToList())
                {
                    s.Ended = true; s.EndedUtc = nowUtc; s.State = "sleep"; ClearNeeds(s);
                    Change(changes, s, "finish", nowUtc);
                }
            }
            return changes;
        }

        /// <summary>Drops finished sessions after 15 min and silent ones after 3 h (12 h while waiting for approval).</summary>
        public List<ShiftChange> Expire(long nowUtc)
        {
            var changes = new List<ShiftChange>();
            lock (gate)
            {
                foreach (var s in sessions.Values.ToList())
                {
                    if (s.Ended) { if (nowUtc - s.EndedUtc > EndedKeepSeconds) sessions.Remove(s.Key); continue; }
                    long limit = s.NeedsApproval ? ApprovalStaleSeconds : StaleSeconds;
                    if (nowUtc - s.LastUtc > limit)
                    {
                        Change(changes, s, "finish", nowUtc);
                        sessions.Remove(s.Key);
                    }
                }
            }
            return changes;
        }

        void Trim()
        {
            while (sessions.Count > MaxSessions)
            {
                var oldest = sessions.Values.OrderBy(x => x.Ended ? 0 : 1).ThenBy(x => x.LastUtc).First();
                sessions.Remove(oldest.Key);
            }
        }

        /// <summary>Copies, ordered: needs approval, needs you, running (latest first), finished.</summary>
        public List<AgentSession> Snapshot()
        {
            lock (gate)
                return sessions.Values.Select(s => s.Clone())
                               .OrderBy(s => s.Ended ? 3 : s.NeedsApproval ? 0 : s.Waiting ? 1 : 2)
                               .ThenByDescending(s => s.LastUtc).ThenBy(s => s.Key, StringComparer.Ordinal).ToList();
        }

        public int Count { get { lock (gate) return sessions.Count; } }
        public int ApprovalCount { get { lock (gate) return sessions.Values.Count(s => !s.Ended && s.NeedsApproval); } }
        public int RunningCount { get { lock (gate) return sessions.Values.Count(s => !s.Ended); } }

        /// <summary>The Ctrl+M bar's note when an agent needs approval ("milo needs your approval · /shift"), else null.</summary>
        public string AttentionNote()
        {
            List<AgentSession> waiting;
            lock (gate) waiting = sessions.Values.Where(s => !s.Ended && s.NeedsApproval).OrderByDescending(s => s.LastUtc).ToList();
            if (waiting.Count == 0) return null;
            if (waiting.Count == 1)
                return (waiting[0].Project ?? waiting[0].SourceName) + " (" + waiting[0].SourceName + ") needs your approval · /shift";
            return waiting.Count + " agents need your approval · /shift";
        }
    }

    // ====================================================================== the panel (pure)
    public sealed class ShiftModel
    {
        public long NowUtc;
        public readonly List<AgentSession> Sessions = new List<AgentSession>();
        public readonly List<JournalEvent> Journal = new List<JournalEvent>();   // related "shift" rows, newest first
        public string Message;
        // long-term memory (MemoryLink.cs): at most one remembered line per project, found by local search only; MemoryNote = the
        // one-line hint when memory isn't on. Shown on this PC's card and bar reply only, never in the JSON.
        public readonly Dictionary<string, MemoryHit> Memories = new Dictionary<string, MemoryHit>(StringComparer.OrdinalIgnoreCase);
        public string MemoryNote;

        public int Approvals { get { return Sessions.Count(s => !s.Ended && s.NeedsApproval); } }
        public int Running { get { return Sessions.Count(s => !s.Ended); } }

        public string Title
        {
            get
            {
                int a = Approvals, r = Running;
                if (a > 0) return "Agent shift · " + a + " need" + (a == 1 ? "s" : "") + " approval";
                if (r > 0) return "Agent shift · " + r + " running";
                return "Agent shift";
            }
        }

        /// <summary>The bar's reply for /shift.</summary>
        public string ToText()
        {
            var sb = new StringBuilder(Title).Append('.');
            if (Message != null) sb.Append(' ').Append(Message);
            foreach (var s in Sessions)
            {
                var l = ShiftView.Summary(s, true, NowUtc);
                sb.Append('\n').Append(s.NeedsYou ? "! " : "· ").Append(ShiftView.Name(s)).Append(" (").Append(ShiftView.Ago(s.LastUtc, NowUtc)).Append(")")
                  .Append(": ").Append(l[0]).Append(". ").Append(l[1]).Append('.');
            }
            if (Journal.Count > 0)
                sb.Append("\nJournal: ").Append(string.Join("; ", Journal.Select(ShiftView.JournalLine).ToArray()));
            if (Memories.Count > 0)
                sb.Append("\nRemembered: ").Append(string.Join("; ", Memories.Select(kv => kv.Key + ": " + MemoryRecall.Short(kv.Value.Text)).ToArray()));
            if (MemoryNote != null) sb.Append('\n').Append(MemoryNote);
            return sb.ToString();
        }

        /// <summary>Rows for the card (ResumeCard), at most MaxCardSessions sessions. Live sessions open their folder on click.</summary>
        public List<CardRow> ToRows()
        {
            var rows = new List<CardRow>();
            string section = null;
            foreach (var s in Sessions.Take(ShiftView.MaxCardSessions))
            {
                string sec = s.Ended ? "Finished" : s.NeedsApproval ? "Needs approval" : s.Waiting ? "Waiting on you" : "Running";
                if (sec != section) { rows.Add(new CardRow { Section = sec }); section = sec; }
                var l = ShiftView.Summary(s, true, NowUtc);
                rows.Add(new CardRow
                {
                    Main = ShiftView.Name(s), Sub = l[0], Sub2 = l[1], Right = ShiftView.Ago(s.LastUtc, NowUtc),
                    Path = s.Ended ? null : s.Cwd, Dot = s.NeedsYou
                });
            }
            if (Sessions.Count > ShiftView.MaxCardSessions)
                rows.Add(new CardRow { Main = "+" + (Sessions.Count - ShiftView.MaxCardSessions) + " more", Sub = "type /shift for the full list" });
            if (Journal.Count > 0)
            {
                rows.Add(new CardRow { Section = "From the journal" });
                foreach (var e in Journal)
                    rows.Add(new CardRow { Main = (e.Project ?? "?") + " · " + ShiftView.JournalPhrase(e.Detail), Right = global::Milo.Journal.LocalTime(e.TsUtc) });
            }
            if (Memories.Count > 0)
            {
                rows.Add(new CardRow { Section = "Remembered" });
                foreach (var kv in Memories) rows.Add(new CardRow { Main = kv.Key, Sub = MemoryRecall.Short(kv.Value.Text) });
            }
            if (MemoryNote != null) rows.Add(new CardRow { Main = MemoryNote });
            return rows;
        }

        /// <summary>GET /sessions: counts and names only (no prompts, no paths).</summary>
        public string ToJson()
        {
            var list = Sessions.Select(s =>
            {
                var l = ShiftView.Summary(s, false, NowUtc);
                return (object)new Dictionary<string, object>
                {
                    { "source", s.Source }, { "session", s.Session }, { "project", s.Project }, { "state", s.State },
                    { "needsApproval", s.NeedsApproval }, { "waiting", s.Waiting }, { "ended", s.Ended },
                    { "startedUtc", s.StartedUtc }, { "lastUtc", s.LastUtc }, { "toolCalls", s.ToolCalls }, { "errors", s.Errors },
                    { "prompts", s.Prompts }, { "tools", s.Tools }, { "files", s.Files.Count }, { "summary", l }
                };
            }).ToList();
            var root = new Dictionary<string, object> { { "ok", true }, { "nowUtc", NowUtc }, { "needsApproval", Approvals }, { "running", Running }, { "sessions", list } };
            return new JavaScriptSerializer().Serialize(root);
        }
    }

    public static class ShiftView
    {
        public const long JournalWindowSeconds = 12 * 3600;
        public const int MaxJournal = 5, MaxCardSessions = 6;

        /// <summary>Reads the related journal rows (may be null = unavailable) and builds the panel. Never throws for a missing journal.</summary>
        public static ShiftModel FromJournal(Journal journal, bool journalOn, IList<AgentSession> sessions, long nowUtc)
        {
            var events = new List<JournalEvent>();
            if (journal != null && journalOn) events = journal.Events(nowUtc - JournalWindowSeconds, nowUtc + 1, "shift");
            return Build(sessions, events, nowUtc);
        }

        public static ShiftModel Build(IList<AgentSession> sessions, IList<JournalEvent> shiftEvents, long nowUtc)
        {
            var m = new ShiftModel { NowUtc = nowUtc };
            if (sessions != null) m.Sessions.AddRange(sessions.Where(s => s != null));
            m.Journal.AddRange(Related(shiftEvents, m.Sessions, MaxJournal));
            if (m.Sessions.Count == 0)
                m.Message = "No Claude Code or Codex sessions running right now." +
                            (m.Journal.Count == 0 ? " (Claude Code shows up once it's connected; Codex once it writes a session file.)" : "");
            return m;
        }

        /// <summary>Journal "shift" rows, newest first: rows of sessions on the panel come first, then the rest.</summary>
        public static List<JournalEvent> Related(IList<JournalEvent> events, IList<AgentSession> sessions, int max)
        {
            if (events == null) return new List<JournalEvent>();
            var ids = new HashSet<string>((sessions ?? new AgentSession[0]).Where(s => s.Session != null).Select(s => s.Session), StringComparer.Ordinal);
            return events.Where(e => e != null && e.Kind == "shift")
                         .OrderBy(e => e.Session != null && ids.Contains(e.Session) ? 0 : 1)
                         .ThenByDescending(e => e.TsUtc).ThenByDescending(e => e.Id)
                         .Take(max).ToList();
        }

        public static string Name(AgentSession s) { return (s.Project ?? "?") + " · " + s.SourceName; }

        /// <summary>One relevant memory per project on the panel (local search, short timeout; call it off the UI thread), or the hint.</summary>
        public static void AttachMemories(ShiftModel m, MemoryRecall recall)
        {
            if (m == null || recall == null) return;
            m.Memories.Clear();
            m.MemoryNote = recall.Hint();
            if (m.MemoryNote != null) return;
            var projects = m.Sessions.Take(MaxCardSessions).Select(s => s.Project).Where(p => !string.IsNullOrEmpty(p));
            foreach (var kv in recall.ForProjects(projects, MaxCardSessions)) m.Memories[kv.Key] = kv.Value;
        }

        /// <summary>
        /// Two lines, deterministic: what it's doing now (and, on this PC only, the last prompt), then what it did
        /// (files touched, tool calls by tool, prompts, errors).
        /// </summary>
        public static string[] Summary(AgentSession s, bool includePrompt, long nowUtc)
        {
            string now;
            if (s.Ended) now = "Finished" + (s.EndedUtc > s.StartedUtc && s.StartedUtc > 0 ? " after " + ResumeBuilder.Duration(s.EndedUtc - s.StartedUtc) : "");
            else if (s.NeedsApproval) now = "Needs your approval" + (s.ApprovalTool != null ? " for " + s.ApprovalTool : "");
            else if (s.Waiting) now = "Waiting for your input";
            else switch (s.State)
                {
                    case "thinking": now = "Thinking"; break;
                    case "working": now = "Working" + (s.LastTool != null ? ": " + s.LastTool : ""); break;
                    case "done": now = "Done, waiting for you to look"; break;
                    case "error": now = "Hit an error"; break;
                    case "attention": now = "Needs you"; break;
                    default: now = "Idle"; break;
                }
            if (includePrompt && !string.IsNullOrEmpty(s.LastPrompt)) now += " · “" + s.LastPrompt + "”";

            var did = new List<string>();
            if (s.Files.Count > 0)
            {
                var names = s.Files.Skip(Math.Max(0, s.Files.Count - 2)).Reverse().ToList();   // the two most recent
                did.Add(s.Files.Count + (s.Files.Count == 1 ? " file" : " files") + " (" + string.Join(", ", names.ToArray()) +
                        (s.Files.Count > names.Count ? " +" + (s.Files.Count - names.Count) : "") + ")");
            }
            if (s.ToolCalls > 0)
            {
                var top = s.Tools.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).Take(3)
                                 .Select(kv => kv.Key + " " + kv.Value).ToArray();
                did.Add(s.ToolCalls + (s.ToolCalls == 1 ? " tool call" : " tool calls") + " (" + string.Join(", ", top) + ")");
            }
            if (s.Prompts > 0) did.Add(s.Prompts + (s.Prompts == 1 ? " prompt" : " prompts"));
            if (s.Errors > 0) did.Add(s.Errors + (s.Errors == 1 ? " error" : " errors"));
            if (did.Count == 0) did.Add("Nothing done yet");
            if (s.StartedUtc > 0 && !s.Ended) did.Add("for " + ResumeBuilder.Duration(Math.Max(0, nowUtc - s.StartedUtc)));
            return new[] { now, string.Join(" · ", did.ToArray()) };
        }

        public static string Ago(long tsUtc, long nowUtc)
        {
            long d = Math.Max(0, nowUtc - tsUtc);
            if (d < 60) return "now";
            return ResumeBuilder.Duration(d) + " ago";
        }

        /// <summary>"claude start" → "Claude Code started", "codex approval" → "Codex needed approval".</summary>
        public static string JournalPhrase(string detail)
        {
            string d = detail ?? "";
            int sp = d.IndexOf(' ');
            string src = sp > 0 ? d.Substring(0, sp) : "", kind = sp > 0 ? d.Substring(sp + 1) : d;
            string who = src == "codex" ? "Codex" : "Claude Code";
            switch (kind)
            {
                case "start": return who + " started";
                case "approval": return who + " needed approval";
                case "finish": return who + " finished";
                default: return who + " " + kind;
            }
        }

        public static string JournalLine(JournalEvent e)
        {
            return global::Milo.Journal.LocalTime(e.TsUtc) + " " + (e.Project ?? "?") + ": " + JournalPhrase(e.Detail);
        }
    }
}
