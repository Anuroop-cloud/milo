// Commands.cs — slash commands typed in the Ctrl+M bar. Anything starting with "/" is handled right here on the PC
// and is never sent to the AI (not even when the command is unknown).
// Add a command: one Register(...) line in the static constructor plus a handler (string args, CommandContext) → reply.
// A handler may return null when it replies later by itself (the bar then shows "thinking" until it does).
// Skill packs (Packs.cs) add commands too, but only through CommandContext.Packs and only for names no built-in has:
// Run always looks the built-ins up first, so a pack can never replace one.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Milo
{
    public sealed class CommandContext
    {
        public Settings Settings;
        public JournalRecorder Recorder;    // null while the journal is unavailable (failed to open, or switched off with no file yet)
        public Action Save;                 // persists Settings (a no-op in tests, so they never touch the real settings.json)
        public DateTime NowLocal;
        public IList<RepoInfo> Repos;       // the radar's latest list (may be null)
        public Action ResumeAsync;          // Milo: build + show the "Where was I?" card off the UI thread and reply in the bar later
        public FocusController Focus;       // /focus (null = not available here)
        public Action RecapAsync;           // Milo: build the recap off the UI thread (one brain call, max 5 s) and reply in the bar later
        public ShiftTracker Shift;          // /shift: the live agent sessions (null = none known here)
        public Action ShiftAsync;           // Milo: build the shift panel off the UI thread, show the card and reply in the bar later
        public MeetingWatcher Meetings;     // /meeting: the calendar files (null = read the ones in Settings here)
        public Action MeetingAsync;         // Milo: build the next meeting's brief off the UI thread, show the card and reply later
        public IMemoryStore MemoryStore;    // /memory: long-term memory (null = not available here; tests pass a fake)
        public MemoryRecall Recall;         // memories on the /shift and /meeting text replies when built here (null = none)
        public DigestNotes Notes;           // today's "remember ..." notes for the journal digest (/forget drops the ones in its range)
        public Func<bool> OverBudget;       // today's AI budget is used up (null = no)
        public Action<Func<string>> Background;   // Milo: run this off the UI thread and reply in the bar later (null = run it here)
        public RecapAi RecapAi;             // /recap without RecapAsync (Terminal Milo, Cli.cs): the brain for its one call (null = rule-based)
        public PocketHost Pocket;           // /pocket: the home-network page (null = not available here, e.g. Terminal Milo)
        public CoworkHost Cowork;           // /cowork: co-working friends on the home network (Ctrl+M bar only; null in Terminal and Pocket Milo)
        public PackManager Packs;           // /packs, /skin and skill-pack commands: set only by the Ctrl+M bar (never Terminal or Pocket Milo)
        public Action<CanvasDoc> ShowCanvas;   // /canvas: opens the canvas window (Ctrl+M bar only; null in Terminal and Pocket Milo)
        public SearchService Search;        // /search (Search.cs): the running Milo's index (null = not available here); /forget clears its range too
        public long NowUtc { get { return Journal.ToUnix(NowLocal); } }
    }

    public sealed class TimeRange
    {
        public long FromUtc, ToUtc;         // [FromUtc, ToUtc)
        public string Label;
    }

    public static class Commands
    {
        sealed class Command { public string Name, Usage, Help; public Func<string, CommandContext, string> Run; }
        static readonly List<Command> registry = new List<Command>();

        static Commands()
        {
            Register("private", "/private  ·  /private 30m  ·  /private off", "pause the work journal (nothing is recorded)", Private);
            Register("forget", "/forget 15m | 2h | today | yesterday | all | 14:00-15:30", "delete journal entries in that time range", Forget);
            Register("resume", "/resume", "where was I? last things, open repos, agents waiting", Resume);
            Register("focus", "/focus [minutes]  ·  /focus stop", "focus with Milo (25 min by default); one gentle nudge if a distracting app comes up", FocusCmd);
            Register("recap", "/recap", "today in five lines (only app/project names and counts go to the AI)", Recap);
            Register("shift", "/shift", "every running Claude Code / Codex session: which one needs approval, what each did (no AI)", ShiftCmd);
            Register("meeting", "/meeting  ·  /meeting off | on", "preview the next meeting's brief from your .ics calendar (no AI); off/on = the automatic one", MeetingCmd);
            Register("memory", MemoryCommands.Usage, "what Milo remembers (mem0, on this PC): status and setup, list, forget one, clear all; journal → memory (off by default)", MemoryCommands.Run);
            Register("pocket", "/pocket on | off | pair | status | forget", "your status, agent shift, recap and journal on a phone on your home network (view only, off by default)", PocketCmd);
            Register("cowork", "/cowork on | off | pair | join <code> | friends | forget <name> | status", "co-working friends: paired Milos on your home network see your name and idle/working/focus/away (off by default)", CoworkCmd);
            Register("skin", PackManager.SkinUsage, "Milo's look: the built-in one or a skin pack", SkinCmd);
            Register("packs", PackManager.PacksUsage, "skin and skill packs from folders on this PC (data only, disabled until you enable them)", PacksCmd);
            Register("canvas", "/canvas  ·  /canvas <markdown>  ·  /canvas file <path>", "an editable black document window: the last canvas again, your text, or a local .md/.txt file (Save writes back only when you click it)", CanvasCmd);
            Register("search", SearchCommands.Usage, "search your journal, \"remember\" notes, canvas files and memory on this PC (no AI call; results on the canvas)", SearchCommands.Run);
            Register("help", "/help", "this list", delegate (string a, CommandContext ctx) { return HelpText() + PackHelp(ctx); });
        }

        public static void Register(string name, string usage, string help, Func<string, CommandContext, string> run)
        {
            registry.RemoveAll(c => c.Name == name);
            registry.Add(new Command { Name = name, Usage = usage, Help = help, Run = run });
        }

        public static bool IsCommand(string text) { return text != null && text.TrimStart().StartsWith("/"); }

        /// <summary>A name Milo's own commands use (case as typed is lowered by Run). Packs may never take one.</summary>
        public static bool IsBuiltIn(string name) { return name != null && registry.Any(c => c.Name == name.ToLowerInvariant()); }

        static string PackHelp(CommandContext ctx)
        {
            if (ctx == null || ctx.Packs == null) return "";
            var lines = ctx.Packs.HelpLines().ToList();
            return lines.Count == 0 ? "" : "\nFrom packs:\n" + string.Join("\n", lines.ToArray());
        }

        public static string HelpText()
        {
            var sb = new StringBuilder("Commands (handled on this PC, never sent to the AI):");
            foreach (var c in registry) sb.Append('\n').Append(c.Usage).Append(" — ").Append(c.Help);
            return sb.ToString();
        }

        /// <summary>Runs a "/command args" line and returns the reply to show. Never throws.</summary>
        public static string Run(string text, CommandContext ctx)
        {
            string line = (text ?? "").Trim();
            if (line.StartsWith("/")) line = line.Substring(1);
            int sp = 0;
            while (sp < line.Length && !char.IsWhiteSpace(line[sp])) sp++;
            string name = line.Substring(0, sp).ToLowerInvariant(), args = line.Substring(sp).Trim();
            var cmd = registry.FirstOrDefault(c => c.Name == name);
            if (cmd == null && ctx != null && ctx.Packs != null)
            {
                // only now, after every built-in: a skill pack's command (a templated reply or a fixed-args alias)
                try { string pr; if (ctx.Packs.TryRun(name, args, ctx, out pr)) return pr; }
                catch (Exception ex) { return "/" + Short(name) + " (a pack command) didn't work: " + ex.Message; }
            }
            if (cmd == null) return (name.Length == 0 ? "" : "I don't know /" + Short(name) + ". ") + HelpText() + PackHelp(ctx);
            try { return cmd.Run(args, ctx); }
            catch (Exception ex) { return "/" + name + " didn't work: " + ex.Message; }
        }

        static string Short(string s) { return s.Length > 24 ? s.Substring(0, 24) + "…" : s; }

        // ------------------------------------------------------------------ /private
        static string Private(string args, CommandContext ctx)
        {
            var S = ctx.Settings;
            long now = ctx.NowUtc;
            string a = args.ToLowerInvariant();
            bool isPrivate = S.IsPrivateAt(now);
            bool turnOn; long until = 0;
            if (a.Length == 0) turnOn = !isPrivate;
            else if (a == "off" || a == "stop" || a == "resume" || a == "end") turnOn = false;
            else if (a == "on" || a == "start") turnOn = true;
            else
            {
                long secs;
                if (!ParseDuration(a, out secs) || secs < 60) return "Try /private, /private 30m, /private 2h or /private off.";
                turnOn = true; until = now + Math.Min(secs, 30 * 86400L);
            }

            string note = S.Journal ? "" : " (The journal is switched off in settings anyway.)";
            if (!turnOn)
            {
                if (!isPrivate) { if (S.JournalPrivate) { S.JournalPrivate = false; S.JournalPrivateUntilUtc = 0; Save(ctx); } return "The journal isn't paused." + note; }
                S.JournalPrivate = false; S.JournalPrivateUntilUtc = 0; Save(ctx);
                if (ctx.Recorder != null && S.Journal) ctx.Recorder.PrivacyMarker(false, now);
                return "Journal resumed." + note;
            }
            S.JournalPrivate = true; S.JournalPrivateUntilUtc = until; Save(ctx);
            if (ctx.Recorder != null && S.Journal && !isPrivate) ctx.Recorder.PrivacyMarker(true, now);
            return (until == 0 ? "Journal paused. Nothing is recorded until you say /private off."
                               : "Journal paused until " + Journal.LocalTime(until) + ". Nothing is recorded until then (/private off resumes early).") + note;
        }

        static void Save(CommandContext ctx) { if (ctx.Save != null) ctx.Save(); }

        // ------------------------------------------------------------------ /resume
        static string Resume(string args, CommandContext ctx)
        {
            if (ctx.ResumeAsync != null) { ctx.ResumeAsync(); return null; }   // Milo shows the card and replies when it's built
            var m = ResumeBuilder.FromJournal(ctx.Recorder != null ? ctx.Recorder.Journal : null, ctx.Repos, ctx.NowUtc, ResumeKind.Normal, 0,
                                              ctx.Settings == null || ctx.Settings.Journal, TimeZoneInfo.Local);
            return m.ToText();
        }

        // ------------------------------------------------------------------ /focus
        static string FocusCmd(string args, CommandContext ctx)
        {
            if (ctx.Focus == null) return "Focus isn't available right now.";
            return ctx.Focus.Command(args, ctx.NowUtc);
        }

        // ------------------------------------------------------------------ /recap
        static string Recap(string args, CommandContext ctx)
        {
            if (ctx.RecapAsync != null) { ctx.RecapAsync(); return null; }   // Milo asks the brain off the UI thread and replies later
            // no Milo window here (tests, the terminal): built right here; the AI words it only if the context hands us the brain
            var d = RecapCompactor.Gather(ctx.Recorder != null ? ctx.Recorder.Journal : null, ctx.Repos, ctx.Settings, ctx.NowUtc, TimeZoneInfo.Local);
            var S = ctx.Settings ?? new Settings();
            return RecapService.Run(d, S.RecapInputTokenBudget, S.RecapOutputTokens, ctx.RecapAi, ctx.RecapAi != null ? (Action<string>)JournalService.Log : null).Text;
        }

        // ------------------------------------------------------------------ /shift
        static string ShiftCmd(string args, CommandContext ctx)
        {
            if (ctx.ShiftAsync != null) { ctx.ShiftAsync(); return null; }   // Milo shows the card and replies when it's built
            var sessions = ctx.Shift != null ? ctx.Shift.Snapshot() : new List<AgentSession>();
            var m = ShiftView.FromJournal(ctx.Recorder != null ? ctx.Recorder.Journal : null, ctx.Settings == null || ctx.Settings.Journal, sessions, ctx.NowUtc);
            if (ctx.Recall != null) ShiftView.AttachMemories(m, ctx.Recall);
            return m.ToText();
        }

        // ------------------------------------------------------------------ /meeting
        static string MeetingCmd(string args, CommandContext ctx)
        {
            var S = ctx.Settings ?? new Settings();
            string a = args.Trim().ToLowerInvariant();
            if (a == "off" || a == "on")
            {
                S.MeetingBriefs = a == "on"; Save(ctx);
                return a == "on" ? "Meeting briefs on: I'll show one " + S.MeetingLeadMinutes + " min before each meeting."
                                 : "Meeting briefs off. /meeting still previews the next one.";
            }
            if (a.Length > 0) return "Try /meeting, /meeting off or /meeting on.";
            if (ctx.MeetingAsync != null) { ctx.MeetingAsync(); return null; }   // Milo shows the card and replies when it's built
            var w = ctx.Meetings ?? new MeetingWatcher(new CalendarSource(S.CalendarIcsPaths), delegate { return ctx.NowUtc; });
            var next = w.Next();
            if (next == null) return MeetingBrief.NoMeetingText(w.Source);
            var m = MeetingBrief.FromJournal(next, ctx.Recorder != null ? ctx.Recorder.Journal : null, S.Journal, ctx.Repos,
                                             ctx.Shift != null ? ctx.Shift.Snapshot() : null, w.Now, TimeZoneInfo.Local, S.Name);
            if (ctx.Recall != null) MeetingBrief.AttachMemories(m, ctx.Recall, S.Name);
            return m.ToText();
        }

        // ------------------------------------------------------------------ /cowork (Cowork.cs)
        static string CoworkCmd(string args, CommandContext ctx)
        {
            // only the Ctrl+M bar sets ctx.Cowork: Terminal Milo's /cli and Pocket Milo can never pair, forget or switch it on
            if (ctx.Cowork == null) return "Co-working is only available in the Ctrl+M bar of the running Milo.";
            return ctx.Cowork.Command(args, ctx.Save, ctx.NowUtc, ctx.Background);
        }

        // ------------------------------------------------------------------ /pocket
        static string PocketCmd(string args, CommandContext ctx)
        {
            if (ctx.Pocket == null) return "Pocket Milo isn't available here (only in the Ctrl+M bar of the running Milo).";
            return ctx.Pocket.Command(args, ctx.Save, ctx.NowUtc);
        }

        // ------------------------------------------------------------------ /packs, /skin (Packs.cs)
        static string PacksCmd(string args, CommandContext ctx)
        {
            if (ctx.Packs == null) return "Packs are only available in the Ctrl+M bar of the running Milo.";
            return ctx.Packs.PacksCommand(args, ctx.Save);
        }

        static string SkinCmd(string args, CommandContext ctx)
        {
            if (ctx.Packs == null) return "Skins are only available in the Ctrl+M bar of the running Milo.";
            return ctx.Packs.SkinCommand(args, ctx.Save);
        }

        // ------------------------------------------------------------------ /canvas (Canvas.cs, CanvasCard.cs)
        static string CanvasCmd(string args, CommandContext ctx)
        {
            if (ctx.ShowCanvas == null) return "The canvas is only available in the Ctrl+M bar of the running Milo.";
            string a = args.Trim();
            string you = ctx.Settings != null && !string.IsNullOrEmpty(ctx.Settings.Name) ? ctx.Settings.Name : "You";
            if (a.Length == 0)
            {
                var last = Canvas.Last;   // in memory only: gone when Milo restarts
                if (last == null) return "Nothing on the canvas yet. Try /canvas # My notes, or /canvas file C:\\notes\\todo.md.";
                ctx.ShowCanvas(last);
                return "Reopened the canvas" + (string.IsNullOrEmpty(last.Title) ? "." : ": " + last.Title + ".");
            }
            if (a.Equals("file", StringComparison.OrdinalIgnoreCase) || a.StartsWith("file ", StringComparison.OrdinalIgnoreCase))
            {
                string err;
                var doc = CanvasDoc.FromFile(a.Substring(4), out err, you);
                if (doc == null) return err;
                ctx.ShowCanvas(doc);
                Canvas.NotifyFile(doc);   // /search may index it (path + text), unless /private is on
                return "Opened " + doc.Title + " on the canvas. It's only written back when you click Save (or Ctrl+S).";
            }
            ctx.ShowCanvas(CanvasDoc.FromText(a, "Canvas", you));
            return "On the canvas. Esc closes it; /canvas brings it back (until Milo restarts).";
        }

        // ------------------------------------------------------------------ /forget
        static string Forget(string args, CommandContext ctx)
        {
            if (args.Length == 0) return "Forget what? /forget 15m, 2h, today, yesterday, all, or a time range like 14:00-15:30.";
            var r = ParseRange(args, ctx.NowLocal);
            if (r == null) return "I didn't understand \"" + Short(args) + "\". Nothing was deleted. Try 15m, 2h, today, yesterday, all, or 14:00-15:30.";
            if (ctx.Notes != null) ctx.Notes.Forget(r.FromUtc, r.ToUtc);   // the journal digest's notes from that range go too
            string memNote = DigestNote(r, ctx);
            if (ctx.Recorder == null)
            {
                if (ctx.Search != null) ctx.Search.Forget(r.FromUtc, r.ToUtc);   // notes and files in search.db still go
                return "The journal isn't available right now, so there's nothing to forget." + memNote;
            }
            int trimmed;
            int n = ctx.Recorder.Forget(r.FromUtc, r.ToUtc, ctx.NowUtc, out trimmed);
            // search.db after the journal: a background sync between the two would otherwise copy the range back in (Search.cs)
            if (ctx.Search != null) ctx.Search.Forget(r.FromUtc, r.ToUtc);
            return "Forgot " + r.Label + ": deleted " + n + (n == 1 ? " entry" : " entries") +
                   (trimmed > 0 ? ", trimmed " + trimmed + " that overlapped" : "") + "." + memNote;
        }

        /// <summary>/forget can't reach into memory: if that day's journal digest already went there, say how to remove it.</summary>
        static string DigestNote(TimeRange r, CommandContext ctx)
        {
            var S = ctx.Settings;
            DateTime d;
            if (S == null || string.IsNullOrEmpty(S.MemoryDigestDate) ||
                !DateTime.TryParseExact(S.MemoryDigestDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d)) return "";
            long from = Journal.ToUnix(DateTime.SpecifyKind(d, DateTimeKind.Local)), to = Journal.ToUnix(DateTime.SpecifyKind(d.AddDays(1), DateTimeKind.Local));
            if (r.ToUtc <= from || r.FromUtc >= to) return "";
            return " That day's digest is already in memory: /memory list and /memory forget remove what you don't want kept.";
        }

        static readonly Regex DurationRx = new Regex(@"^(\d{1,5})\s*(s|secs?|seconds?|m|mins?|minutes?|h|hrs?|hours?|d|days?)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly Regex ClockRangeRx = new Regex(@"^(\d{1,2})(?:[:.](\d{2}))?\s*(?:-|–|—|to)\s*(\d{1,2})(?:[:.](\d{2}))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>"15m", "2h", "90 min", "1d" → seconds.</summary>
        public static bool ParseDuration(string text, out long seconds)
        {
            seconds = 0;
            var m = DurationRx.Match((text ?? "").Trim());
            if (!m.Success) return false;
            long n = long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            char u = char.ToLowerInvariant(m.Groups[2].Value[0]);
            seconds = n * (u == 's' ? 1 : u == 'm' ? 60 : u == 'h' ? 3600 : 86400);
            return n > 0;
        }

        /// <summary>
        /// "15m" / "2h" (the last …), "today", "yesterday", "all", "14:00-15:30" (today, local time) → a UTC range.
        /// Returns null for anything else. Ranges that end "now" include the current second.
        /// </summary>
        public static TimeRange ParseRange(string text, DateTime nowLocal)
        {
            string t = (text ?? "").Trim().ToLowerInvariant();
            if (t.StartsWith("the last ")) t = t.Substring(9).Trim();
            else if (t.StartsWith("last ")) t = t.Substring(5).Trim();
            if (t.Length == 0) return null;
            long nowUtc = Journal.ToUnix(nowLocal);
            DateTime midnight = nowLocal.Date;

            if (t == "all" || t == "everything") return new TimeRange { FromUtc = 0, ToUtc = long.MaxValue, Label = "everything" };
            if (t == "today") return new TimeRange { FromUtc = Journal.ToUnix(midnight), ToUtc = nowUtc + 1, Label = "today" };
            if (t == "yesterday") return new TimeRange { FromUtc = Journal.ToUnix(midnight.AddDays(-1)), ToUtc = Journal.ToUnix(midnight), Label = "yesterday" };

            long secs;
            if (ParseDuration(t, out secs))
            {
                if (secs > 3650L * 86400) return null;
                return new TimeRange { FromUtc = nowUtc - secs, ToUtc = nowUtc + 1, Label = "the last " + Human(secs) };
            }

            var m = ClockRangeRx.Match(t);
            if (m.Success)
            {
                int h1 = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), m1 = m.Groups[2].Success ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
                int h2 = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture), m2 = m.Groups[4].Success ? int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture) : 0;
                if (h1 > 23 || m1 > 59 || m2 > 59 || h2 > 24 || (h2 == 24 && m2 != 0)) return null;
                DateTime a = midnight.AddHours(h1).AddMinutes(m1), b = midnight.AddHours(h2).AddMinutes(m2);
                if (b <= a) return null;
                return new TimeRange { FromUtc = Journal.ToUnix(a), ToUtc = Journal.ToUnix(b), Label = a.ToString("HH:mm", CultureInfo.InvariantCulture) + "–" + (h2 == 24 ? "24:00" : b.ToString("HH:mm", CultureInfo.InvariantCulture)) + " today" };
            }
            return null;
        }

        static string Human(long secs)
        {
            if (secs % 86400 == 0) return secs / 86400 + (secs == 86400 ? " day" : " days");
            if (secs % 3600 == 0) return secs / 3600 + (secs == 3600 ? " hour" : " hours");
            if (secs % 60 == 0) return secs / 60 + " min";
            return secs + " s";
        }
    }
}
