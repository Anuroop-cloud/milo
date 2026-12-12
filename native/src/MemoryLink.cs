// MemoryLink.cs — long-term memory (mem0, Memory.cs) fed into the other features, cheaply and safely:
//   MemoryRecall     local vector search only (no LLM, $0): up to 2 memories on a meeting brief, one per project on /shift.
//                    Short timeouts, and after a slow answer it stops asking for a while, so a sick service never piles up waits.
//   JournalDigest    (pure) today's journal as a few counted lines: project names, time, commits, agent sessions, focus
//                    minutes, meetings (a count) and your own "remember ..." notes. No window titles, no app names, no paths.
//   DigestNotes      today's "remember ..." notes, in memory only; /forget removes the ones in its range.
//   MemoryDistiller  opt-in ("MemoryFromJournal", default off): at most once a day, on /memory digest or at /recap time,
//                    sends the digest to mem0 with infer (one compact extraction call, counted in Usage, skipped over budget).
//                    Never while /private is on; it reads the journal at that moment, so /forget ranges are already gone.
//   MemoryCommands   /memory: status (and how to set it up), list, forget <text>, clear (+ "clear yes"), journal on|off, digest.
// Everything here works against IMemoryStore, so it's tested with a fake (tests\MemoryTests.cs) and degrades to a one-line
// hint when memory isn't set up.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Milo
{
    // ====================================================================== recall: local search, short timeouts
    public sealed class MemoryRecall
    {
        public const double MinScore = 0.3;            // same bar as the chat ("only memories that are actually relevant")
        public const int TimeoutMs = 1500;             // one local embedding + Qdrant lookup is ~50-200 ms
        public const int BackoffMs = 2 * 60 * 1000;    // after a slow answer, don't ask again for 2 minutes
        public const int MaxMeeting = 2, MaxQueryChars = 300, MaxTextChars = 120;

        readonly IMemoryStore store;
        readonly Func<long> clockMs;
        readonly object gate = new object();
        long backoffUntil = long.MinValue;
        static readonly Stopwatch Watch = Stopwatch.StartNew();

        public MemoryRecall(IMemoryStore store, Func<long> clockMs = null)
        {
            this.store = store;
            this.clockMs = clockMs ?? (() => Watch.ElapsedMilliseconds);
        }

        public IMemoryStore Store { get { return store; } }
        bool Backoff { get { lock (gate) return clockMs() < backoffUntil; } }
        public bool Available { get { return store != null && store.Ready && !Backoff; } }

        /// <summary>Memories scoring at least MinScore, best first. Empty when memory is off, slow or the query is blank. Never throws.</summary>
        public List<MemoryHit> Relevant(string query, int limit)
        {
            var none = new List<MemoryHit>();
            if (!Available || string.IsNullOrWhiteSpace(query) || limit < 1) return none;
            string q = query.Trim(); if (q.Length > MaxQueryChars) q = q.Substring(0, MaxQueryChars);
            long t0 = clockMs();
            List<MemoryHit> hits;
            try { hits = store.Search(q, limit, TimeoutMs) ?? none; }
            catch { hits = none; }
            if (clockMs() - t0 >= TimeoutMs * 8 / 10) lock (gate) backoffUntil = clockMs() + BackoffMs;   // (nearly) timed out
            return hits.Where(h => h != null && !string.IsNullOrEmpty(h.Text) && h.Score >= MinScore)
                       .OrderByDescending(h => h.Score).Take(limit).ToList();
        }

        /// <summary>Up to 2 memories about a meeting: one search over its title and attendees (your own name left out).</summary>
        public List<MemoryHit> ForMeeting(MeetingOccurrence o, string ownName)
        {
            if (o == null || o.Event == null) return new List<MemoryHit>();
            var own = MeetingBrief.Words(ownName);
            var people = o.Event.Attendees.Where(a => !string.IsNullOrEmpty(a) && !MeetingBrief.Words(a).Any(own.Contains)).Take(MeetingBrief.MaxAttendees);
            string q = ((o.Event.Summary ?? "") + " " + string.Join(" ", people.ToArray())).Trim();
            return Relevant(q, MaxMeeting + 2).Take(MaxMeeting).ToList();
        }

        /// <summary>At most one memory per project (the same memory is never shown twice), for at most maxProjects projects.</summary>
        public Dictionary<string, MemoryHit> ForProjects(IEnumerable<string> projects, int maxProjects)
        {
            var result = new Dictionary<string, MemoryHit>(StringComparer.OrdinalIgnoreCase);
            if (projects == null) return result;
            var used = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in projects.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).Take(Math.Max(0, maxProjects)))
            {
                if (!Available) break;                  // went slow mid-way: stop asking
                var hit = Relevant(p, 3).FirstOrDefault(h => !used.Contains(h.Id ?? h.Text));
                if (hit == null) continue;
                used.Add(hit.Id ?? hit.Text);
                result[p] = hit;
            }
            return result;
        }

        /// <summary>The one-line hint shown on a card when memory isn't answering; null when it is.</summary>
        public string Hint()
        {
            if (store != null && store.Ready) return Backoff ? "Memory is slow to answer right now · /memory" : null;
            return Hint(store);
        }

        public static string Hint(IMemoryStore store)
        {
            if (store != null && store.Ready) return null;
            string st = store != null ? store.Status : null;
            return "Memory " + (string.IsNullOrEmpty(st) || st == "off" ? "is off" : st) + " · /memory";
        }

        public static string Short(string text, int max = MaxTextChars)
        {
            string t = Regex.Replace(text ?? "", @"\s+", " ").Trim();
            return t.Length > max ? t.Substring(0, max - 1) + "…" : t;
        }
    }

    // ====================================================================== today's "remember ..." notes (in memory only)
    public sealed class DigestNotes
    {
        public const int Max = 10, MaxChars = 200;
        readonly object gate = new object();
        readonly List<KeyValuePair<long, string>> notes = new List<KeyValuePair<long, string>>();

        public void Add(long tsUtc, string text)
        {
            string t = MemoryRecall.Short(text, MaxChars);
            if (t.Length < 3 || JournalDigest.LooksSecret(t)) return;
            lock (gate)
            {
                notes.RemoveAll(n => tsUtc - n.Key > 2 * 86400);    // nothing older than a day or two is ever needed
                notes.Add(new KeyValuePair<long, string>(tsUtc, t));
                if (notes.Count > Max * 2) notes.RemoveRange(0, notes.Count - Max * 2);
            }
        }

        /// <summary>/forget: notes made in [fromUtc, toUtc) are dropped too.</summary>
        public int Forget(long fromUtc, long toUtc) { lock (gate) return notes.RemoveAll(n => n.Key >= fromUtc && n.Key < toUtc); }

        public List<KeyValuePair<long, string>> Since(long fromUtc, long toUtc)
        {
            lock (gate) return notes.Where(n => n.Key >= fromUtc && n.Key <= toUtc).ToList();
        }

        public int Count { get { lock (gate) return notes.Count; } }
    }

    // ====================================================================== the digest (pure, deterministic)
    public static class JournalDigest
    {
        public const int MaxChars = 900, MaxProjects = 6, MaxName = 40;

        // The service's zero-LLM path has the same guard (milo_memory.py): a note that looks like a secret never goes in.
        static readonly Regex Secret = new Regex(@"(sk-[A-Za-z0-9_\-]{16,}|ghp_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|AKIA[0-9A-Z]{16}|xox[abp]-[A-Za-z0-9-]{10,}" +
                                                 @"|-----BEGIN [A-Z ]*PRIVATE KEY|\b(password|passwd|pwd|passcode|pin|otp|api[ _-]?key|secret|token)\b\s*(is|=|:))",
                                                 RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        public static bool LooksSecret(string text) { return Secret.IsMatch(text ?? ""); }

        /// <summary>[from, to) stretches of /private today, from the private_on / private_off markers (open-ended = until now).</summary>
        public static List<long[]> PrivateStretches(IEnumerable<JournalEvent> events, long dayStartUtc, long nowUtc)
        {
            var list = new List<long[]>();
            long? on = null;
            foreach (var e in (events ?? new JournalEvent[0]).Where(x => x != null && (x.Kind == "private_on" || x.Kind == "private_off")).OrderBy(x => x.TsUtc).ThenBy(x => x.Id))
            {
                if (e.Kind == "private_on") { if (on == null) on = e.TsUtc; }
                else { list.Add(new[] { on ?? dayStartUtc, e.TsUtc }); on = null; }   // an "off" with no "on" today: private since before midnight
            }
            if (on != null) list.Add(new[] { on.Value, nowUtc + 1 });
            return list;
        }

        static bool InAny(long ts, List<long[]> stretches) { return stretches.Any(s => ts >= s[0] && ts < s[1]); }

        /// <summary>
        /// Today's digest, or null when there's nothing to say. Spans go through Journal.ForAI (no window titles) and only
        /// their project name is used (no app names, no paths); anything stamped inside a /private stretch is left out.
        /// </summary>
        public static string Build(IList<JournalSpan> spans, IList<JournalEvent> events, IList<FocusRecord> focus, IList<string> notes,
                                   long dayStartUtc, long nowUtc, TimeZoneInfo tz)
        {
            var priv = PrivateStretches(events, dayStartUtc, nowUtc);
            var secs = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in spans ?? new JournalSpan[0])
            {
                if (raw == null) continue;
                var s = Journal.ForAI(raw, false);
                string p = Clean(s.Project, MaxName);
                long a = Math.Max(s.StartUtc, dayStartUtc), b = Math.Min(s.EndUtc, nowUtc);
                if (p.Length == 0 || b <= a || InAny(s.StartUtc, priv)) continue;
                long n; secs.TryGetValue(p, out n); secs[p] = n + (b - a);
            }
            var ev = (events ?? new JournalEvent[0]).Where(e => e != null && e.TsUtc >= dayStartUtc && e.TsUtc <= nowUtc && !InAny(e.TsUtc, priv)).ToList();
            var commits = ev.Where(e => e.Kind == "commit").GroupBy(e => Clean(e.Project, MaxName), StringComparer.OrdinalIgnoreCase)
                            .Where(g => g.Key.Length > 0).Select(g => new KeyValuePair<string, int>(g.Key, g.Count()))
                            .OrderByDescending(k => k.Value).ThenBy(k => k.Key, StringComparer.OrdinalIgnoreCase).Take(MaxProjects).ToList();
            var agents = ev.Where(e => e.Kind == "claude" || (e.Kind == "shift" && (e.Detail ?? "").EndsWith(" start")))
                           .Select(e => new { Key = !string.IsNullOrEmpty(e.Session) ? "s:" + e.Session : "p:" + (e.Project ?? ""), Project = Clean(e.Project, MaxName) })
                           .GroupBy(x => x.Key, StringComparer.Ordinal).Select(g => g.First()).ToList();
            int meetings = ev.Count(e => e.Kind == "meeting");
            int focusMin = (focus ?? new FocusRecord[0]).Where(f => f != null && f.StartUtc >= dayStartUtc && !InAny(f.StartUtc, priv)).Sum(f => Math.Max(0, f.FocusedMin));
            var keptNotes = (notes ?? new string[0]).Select(n => MemoryRecall.Short(n, DigestNotes.MaxChars))
                                                     .Where(n => n.Length >= 3 && !LooksSecret(n)).Distinct(StringComparer.OrdinalIgnoreCase).Take(DigestNotes.Max).ToList();

            if (secs.Count == 0 && commits.Count == 0 && agents.Count == 0 && focusMin == 0 && keptNotes.Count == 0) return null;

            var day = TimeZoneInfo.ConvertTimeFromUtc(Journal.FromUnix(dayStartUtc + 3600), tz ?? TimeZoneInfo.Local);
            var sb = new StringBuilder("My work day on ").Append(day.ToString("dddd d MMMM yyyy", CultureInfo.InvariantCulture)).Append(" (from my work journal):");
            if (secs.Count > 0)
                sb.Append("\n- worked on: ").Append(string.Join(", ", secs.OrderByDescending(k => k.Value).ThenBy(k => k.Key, StringComparer.OrdinalIgnoreCase)
                                                                         .Take(MaxProjects).Select(k => k.Key + " " + ResumeBuilder.Duration(k.Value)).ToArray()));
            if (commits.Count > 0) sb.Append("\n- commits: ").Append(string.Join(", ", commits.Select(k => k.Key + " " + k.Value).ToArray()));
            if (agents.Count > 0)
            {
                var names = agents.Select(a => a.Project).Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxProjects).ToArray();
                sb.Append("\n- coding-agent sessions: ").Append(agents.Count).Append(names.Length > 0 ? " (" + string.Join(", ", names) + ")" : "");
            }
            if (focusMin > 0) sb.Append("\n- focused: ").Append(focusMin).Append(" min");
            if (meetings > 0) sb.Append("\n- meetings: ").Append(meetings);
            foreach (var n in keptNotes)
            {
                if (sb.Length + n.Length + 12 > MaxChars) break;
                sb.Append("\n- my note: ").Append(n);
            }
            string text = sb.ToString();
            return text.Length > MaxChars ? text.Substring(0, MaxChars - 1) + "…" : text;
        }

        static string Clean(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            foreach (char c in s) sb.Append(char.IsControl(c) ? ' ' : c);
            string t = sb.ToString().Trim();
            if (t.IndexOfAny(new[] { '\\', '/', ':' }) >= 0)   // a path never goes in, only its last part
                t = t.Split('\\', '/', ':').Select(x => x.Trim()).LastOrDefault(x => x.Length > 0) ?? "";
            return t.Length > max ? t.Substring(0, max - 1) + "…" : t;
        }
    }

    // ====================================================================== journal → memory, opt-in, once a day
    public sealed class DigestResult
    {
        public bool Sent;
        public string Reason;          // sent | off | not-ready | private | journal-off | done | budget | busy | empty | error
        public string Message;
        public int Added;
    }

    public static class MemoryDistiller
    {
        static int running;

        public static string Today(long nowUtc, TimeZoneInfo tz)
        {
            return TimeZoneInfo.ConvertTimeFromUtc(Journal.FromUnix(nowUtc), tz ?? TimeZoneInfo.Local).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        static DigestResult Skip(string reason, string message) { return new DigestResult { Reason = reason, Message = message }; }

        /// <summary>
        /// One digest of today's journal to mem0 (infer: one compact extraction call). Blocking: call it off the UI thread.
        /// Only with "MemoryFromJournal" on, memory ready, the journal on and not private, today's budget left, and not yet today.
        /// </summary>
        public static DigestResult Run(IMemoryStore store, Settings s, Journal journal, DigestNotes notes, long nowUtc, TimeZoneInfo tz, bool overBudget, Action save)
        {
            if (s == null || !s.MemoryFromJournal)
                return Skip("off", "Journal → memory is off. /memory journal on turns it on (once a day it sends a short digest: project names and counts, your own notes; no window titles or paths).");
            if (store == null || !store.Ready) return Skip("not-ready", "Memory isn't on (" + (store != null ? store.Status : "not available") + "), so nothing was sent. /memory shows how to set it up.");
            if (s.IsPrivateAt(nowUtc)) return Skip("private", "The journal is private right now, so nothing goes to memory.");
            if (!s.Journal || journal == null) return Skip("journal-off", "The journal is off, so there's no digest to send.");
            string today = Today(nowUtc, tz);
            if (s.MemoryDigestDate == today) return Skip("done", "Today's digest already went to memory (once a day).");
            if (overBudget) return Skip("budget", "Today's AI budget is used up, so the digest waits until tomorrow.");
            if (Interlocked.Exchange(ref running, 1) == 1) return Skip("busy", "Already sending today's digest…");
            try
            {
                long day = RecapCompactor.DayStartUtc(nowUtc, tz);
                var spans = journal.Spans(day, nowUtc + 1);
                var events = journal.Events(day, nowUtc + 1);
                var focus = journal.FocusSessions(day, nowUtc + 1);
                var priv = JournalDigest.PrivateStretches(events, day, nowUtc);
                var todays = notes == null ? new List<string>() : notes.Since(day, nowUtc).Where(n => !priv.Any(p => n.Key >= p[0] && n.Key < p[1])).Select(n => n.Value).ToList();
                string digest = JournalDigest.Build(spans, events, focus, todays, day, nowUtc, tz);
                if (digest == null) return Skip("empty", "Nothing in today's journal to remember yet.");
                List<string> added;
                try { added = store.Add(new[] { new KeyValuePair<string, string>("user", digest) }, "journal", true) ?? new List<string>(); }
                catch (Exception ex) { return Skip("error", "Couldn't send the digest to memory: " + ex.Message); }
                s.MemoryDigestDate = today;
                if (save != null) save();
                return new DigestResult
                {
                    Sent = true, Reason = "sent", Added = added.Count,
                    Message = added.Count > 0 ? "Saved from today's journal: " + string.Join("; ", added.Select(a => MemoryRecall.Short(a)).ToArray())
                                              : "Sent today's digest to memory; nothing new worth keeping."
                };
            }
            finally { Interlocked.Exchange(ref running, 0); }
        }
    }

    // ====================================================================== /memory
    public static class MemoryCommands
    {
        public const double ForgetMinScore = 0.5;      // deleting is for good: a weak match never counts
        public const long ClearConfirmSeconds = 120;
        public const int MaxList = 15;
        static long clearAskedUtc = long.MinValue;
        static readonly object gate = new object();

        public const string Usage = "/memory  ·  /memory list | forget <text> | clear | journal on|off | digest";

        /// <summary>The /memory handler. HTTP calls go through ctx.Background (Milo: a pool thread, reply later); none block the UI thread.</summary>
        public static string Run(string args, CommandContext ctx)
        {
            var store = ctx.MemoryStore;
            string a = (args ?? "").Trim(), lower = a.ToLowerInvariant();
            if (lower.Length == 0 || lower == "status") return StatusText(store, ctx.Settings);
            if (lower == "journal on" || lower == "journal off")
            {
                var S = ctx.Settings; if (S == null) return "Settings aren't available here.";
                S.MemoryFromJournal = lower == "journal on";
                if (ctx.Save != null) ctx.Save();
                return S.MemoryFromJournal
                    ? "Journal → memory on. Once a day (at /recap, or /memory digest) a short digest of today goes to memory: project names, times and counts, your own notes. No window titles or paths. Never while /private is on."
                    : "Journal → memory off. Nothing from the journal goes to memory.";
            }
            if (store == null) return "Memory isn't available here.";
            if (lower == "list" || lower == "forget" || lower.StartsWith("forget ") || lower == "clear" || lower == "clear yes" || lower == "digest")
                if (!store.Ready) return "Memory isn't on (" + store.Status + "). " + SetupHint(store.Status);

            if (lower == "list") return Later(ctx, delegate { return ListText(store.All()); });
            if (lower == "forget") return "Forget what? /memory forget <some words of it>. /memory list shows what I remember.";
            if (lower.StartsWith("forget ")) { string text = a.Substring(7).Trim(); return Later(ctx, delegate { return ForgetText(store, text); }); }
            if (lower == "clear")
            {
                lock (gate) clearAskedUtc = ctx.NowUtc;
                return Later(ctx, delegate
                {
                    int n = store.All().Count;
                    if (n == 0) { lock (gate) clearAskedUtc = long.MinValue; return "There's nothing in memory to clear."; }
                    return "This deletes all " + n + (n == 1 ? " memory" : " memories") + " for good. Type /memory clear yes within 2 minutes to confirm.";
                });
            }
            if (lower == "clear yes")
            {
                bool ok;
                lock (gate)
                {
                    ok = clearAskedUtc != long.MinValue && ctx.NowUtc >= clearAskedUtc && ctx.NowUtc - clearAskedUtc <= ClearConfirmSeconds;
                    clearAskedUtc = long.MinValue;   // one confirmation per ask, used or not
                }
                if (!ok) return "To delete everything I remember, type /memory clear first, then /memory clear yes.";
                return Later(ctx, delegate { return ClearAll(store); });
            }
            if (lower == "digest")
            {
                var S = ctx.Settings;
                var rec = ctx.Recorder;
                var notes = ctx.Notes; long now = ctx.NowUtc;
                bool over = ctx.OverBudget != null && ctx.OverBudget();
                return Later(ctx, delegate { return MemoryDistiller.Run(store, S, rec != null ? rec.Journal : null, notes, now, TimeZoneInfo.Local, over, ctx.Save).Message; });
            }
            return "Try " + Usage + ".";
        }

        static string Later(CommandContext ctx, Func<string> work)
        {
            if (ctx.Background == null) { try { return work(); } catch (Exception ex) { return "Memory didn't answer: " + ex.Message; } }
            ctx.Background(work);
            return null;
        }

        public static void ResetForTests() { lock (gate) clearAskedUtc = long.MinValue; }

        public static string StatusText(IMemoryStore store, Settings s)
        {
            string journal = s == null ? "" : s.MemoryFromJournal
                ? "\nJournal → memory: on (once a day at /recap or /memory digest" + (string.IsNullOrEmpty(s.MemoryDigestDate) ? "" : "; last " + s.MemoryDigestDate) + ")."
                : "\nJournal → memory: off (/memory journal on).";
            if (store == null) return "Memory isn't available here." + journal;
            if (store.Ready)
                return "Memory is on: " + store.Count + (store.Count == 1 ? " thing" : " things") + " remembered, stored on this PC (mem0, Ollama embeddings)." + journal +
                       "\n" + Usage;
            return "Memory isn't on: " + store.Status + ". " + SetupHint(store.Status) + journal;
        }

        public static string SetupHint(string status)
        {
            string st = (status ?? "").ToLowerInvariant();
            if (st.StartsWith("not set up")) return "To set it up: install Ollama (ollama.com), double-click setup-memory.cmd in Milo's folder, then restart Milo. Everything else works without it.";
            if (st.StartsWith("needs")) return "Right-click Milo → API key… and paste your key; memory starts by itself.";
            if (st.StartsWith("waking") || st.StartsWith("restarting")) return "It's starting up; try again in a few seconds.";
            if (st.StartsWith("stopped") || st.StartsWith("not answering") || st.StartsWith("couldn't")) return "Is Ollama running? Details are in %APPDATA%\\Milo\\memory.log.";
            return "Memory starts with Milo once it's set up (setup-memory.cmd).";
        }

        public static string ListText(List<MemoryHit> all)
        {
            all = (all ?? new List<MemoryHit>()).Where(m => m != null && !string.IsNullOrEmpty(m.Text)).ToList();
            if (all.Count == 0) return "Nothing yet. Tell me \"remember that …\" and I will.";
            var sb = new StringBuilder("I remember " + all.Count + (all.Count == 1 ? " thing:" : " things:"));
            int i = 0;
            foreach (var m in all.Take(MaxList)) sb.Append('\n').Append(++i).Append(". ").Append(MemoryRecall.Short(m.Text, 160));
            if (all.Count > MaxList) sb.Append("\n+").Append(all.Count - MaxList).Append(" more");
            sb.Append("\n/memory forget <words> removes one.");
            return sb.ToString();
        }

        /// <summary>
        /// The memory "forget X" means: the only one containing X (case-insensitive), else the closest by meaning if it scores
        /// at least ForgetMinScore. Several equally good candidates → nothing is deleted and they're listed. Null = no match.
        /// </summary>
        public static MemoryHit FindForForget(IMemoryStore store, string text, out List<MemoryHit> candidates)
        {
            candidates = new List<MemoryHit>();
            string t = Regex.Replace((text ?? "").Trim(), @"^(that|about|the memory|my)\s+", "", RegexOptions.IgnoreCase).Trim().TrimEnd('.', '!', '?');
            if (t.Length < 3) return null;
            var all = (store.All() ?? new List<MemoryHit>()).Where(m => m != null && !string.IsNullOrEmpty(m.Id) && !string.IsNullOrEmpty(m.Text)).ToList();
            var exact = all.Where(m => string.Equals(m.Text.Trim().TrimEnd('.'), t, StringComparison.OrdinalIgnoreCase)).ToList();
            if (exact.Count == 1) return exact[0];
            var subs = all.Where(m => m.Text.IndexOf(t, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            if (subs.Count == 1) return subs[0];
            if (subs.Count > 1) { candidates = subs.Take(3).ToList(); return null; }
            var hits = (store.Search(t, 3, 8000) ?? new List<MemoryHit>()).Where(h => h != null && !string.IsNullOrEmpty(h.Id) && h.Score >= ForgetMinScore)
                                                                            .OrderByDescending(h => h.Score).ToList();
            if (hits.Count == 0) return null;
            if (hits.Count > 1 && hits[0].Score - hits[1].Score < 0.03) { candidates = hits.Take(3).ToList(); return null; }
            return hits[0];
        }

        /// <summary>The reply for "/memory forget X" and for "forget X" in the bar.</summary>
        public static string ForgetText(IMemoryStore store, string text)
        {
            List<MemoryHit> cands;
            var hit = FindForForget(store, text, out cands);
            if (hit == null && cands.Count > 0)
                return "Which one? Nothing was deleted. " + string.Join("; ", cands.Select(c => "“" + MemoryRecall.Short(c.Text, 80) + "”").ToArray()) +
                       ". Say a few more words of it.";
            if (hit == null) return "I don't remember anything like that. (/memory list shows what I do.)";
            store.Delete(hit.Id);
            return "Forgotten: " + hit.Text;
        }

        static string ClearAll(IMemoryStore store)
        {
            var all = store.All().Where(m => m != null && !string.IsNullOrEmpty(m.Id)).ToList();
            int done = 0;
            foreach (var m in all)
            {
                try { store.Delete(m.Id); done++; }
                catch (Exception ex) { return "Deleted " + done + " of " + all.Count + ", then memory stopped answering (" + ex.Message + "). Try /memory clear again."; }
            }
            return done == 0 ? "There was nothing to clear." : "Cleared: deleted all " + done + (done == 1 ? " memory." : " memories.");
        }
    }
}
