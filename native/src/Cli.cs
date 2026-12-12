// Cli.cs — Terminal Milo: `milo shift`, `milo ask "..."`, `milo` (the live view). It is a mode of Milo.exe itself
// (`Milo.exe --cli <command>` / `Milo.exe --tui`, wrapped by milo.cmd), not a second program, and it never starts a second
// pet, tray icon, bridge or memory service, and never takes Milo's single-instance mutex. The pure, testable half:
//   CliArgs      the command line → mode + command
//   CliContext   a console CommandContext (+ ask, a hop to Milo's UI thread, live or not): the slash-command handlers in
//                Commands.cs run unchanged, they only see a different context
//   CliCommands  the terminal's commands → those handlers; plus journal tail, ask, help and the live view's panel
//   IMiloLink    the running Milo over its bridge (POST 127.0.0.1:4317/cli with the per-launch token, Bridge.cs)
//   CliLocal     no Milo answering: the journal on disk (read-only connection) and settings.json (read, never written)
//   CliSession   live from the running Milo when it answers, else local; spending or writing is never done twice
//   CliFace      the small ASCII Milo
// The console plumbing (AttachConsole, the live view's screen) is CliConsole.cs; the running Milo's side is in Pet.cs.
//
// Safety: the terminal never writes settings.json or the journal itself. Writes (focus start/stop) go through the running
// Milo, which owns both files; without him they're refused. `ask` and the AI-worded `recap` are one brain call each, only
// when you type them, against the same daily token and dollar caps (Usage.cs, shared across both processes).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Web.Script.Serialization;

namespace Milo
{
    public enum CliMode { None, Cli, Tui }

    // ====================================================================== the command line
    public sealed class CliArgs
    {
        public CliMode Mode;
        public string Line = "";

        /// <summary>
        /// <paramref name="argv"/> as Environment.GetCommandLineArgs() gives it, starting at <paramref name="from"/> (1 skips the
        /// exe). Only a FIRST argument of --cli or --tui counts, so Milo's other switches are never mistaken for it.
        /// "--cli tui" (what `milo tui` turns into) is the live view too.
        /// </summary>
        public static CliArgs Parse(IList<string> argv, int from)
        {
            var a = new CliArgs { Mode = CliMode.None };
            if (argv == null || from < 0 || argv.Count <= from) return a;
            string first = (argv[from] ?? "").Trim().ToLowerInvariant();
            if (first == "--tui") { a.Mode = CliMode.Tui; return a; }
            if (first != "--cli") return a;
            a.Mode = CliMode.Cli;
            var rest = new List<string>();
            for (int i = from + 1; i < argv.Count; i++) if (!string.IsNullOrEmpty(argv[i])) rest.Add(argv[i]);
            a.Line = string.Join(" ", rest.ToArray()).Trim();
            string l = a.Line.ToLowerInvariant();
            if (l == "tui" || l == "live" || l == "--tui") { a.Mode = CliMode.Tui; a.Line = ""; }
            return a;
        }
    }

    // ====================================================================== a console context
    public sealed class CliContext
    {
        public CommandContext Cmd;                 // what the Commands.cs handlers see (Save is null: the terminal never writes settings)
        public bool Live;                          // answered inside the running Milo (live sessions, focus, memory, repos)
        public string OfflineReason;               // when not live: why ("Milo isn't running", "... an older Milo ...")
        public Func<string, string> Ask;           // one brain call for `ask` (null = not available here)
        public Func<Func<string>, string> OnUi;    // run on Milo's UI thread (writes); null = run right here
    }

    // ====================================================================== the commands
    public static class CliCommands
    {
        public const int DefaultTail = 15, MaxTail = 200;
        static readonly string[] Known = { "help", "resume", "recap", "shift", "meeting", "memory", "focus", "journal", "ask", "search", "panel" };

        public static string HelpText()
        {
            return "Terminal Milo: the same journal, settings and brain as Milo (nothing here starts a second Milo).\n" +
                   "  milo                      the live view: a small Milo, the agent shift panel, a prompt (q quits)\n" +
                   "  milo resume               where was I? last things, open repos, agents waiting\n" +
                   "  milo recap                today in five lines (one small AI call, under the daily budget)\n" +
                   "  milo shift [live]         every Claude Code / Codex session (live = only the panel, no journal)\n" +
                   "  milo meeting              the next meeting's brief from your .ics calendar (no AI)\n" +
                   "  milo memory [list]        memory status, or what Milo remembers\n" +
                   "  milo focus [start [min] | stop]   focus status; start and stop go through the running Milo\n" +
                   "  milo journal tail [n] [--titles]  the latest journal entries (window titles only with --titles)\n" +
                   "  milo ask \"question\"       ask Milo (one AI call, same brain and daily budget as the Ctrl+M bar)\n" +
                   "  milo search \"words\"      search the journal, notes, canvas files and memory (no AI; through the running Milo)\n" +
                   "  milo help                 this list\n" +
                   "In the live view, type the same commands without \"milo\". /private, /forget and settings stay in the Ctrl+M bar.";
        }

        static void Split(string line, out string name, out string args)
        {
            string l = (line ?? "").Trim();
            if (l.StartsWith("/")) l = l.Substring(1);
            int sp = 0;
            while (sp < l.Length && !char.IsWhiteSpace(l[sp])) sp++;
            name = l.Substring(0, sp).ToLowerInvariant(); args = l.Substring(sp).Trim();
            if (name == "-h" || name == "--help" || name == "?" || name == "commands") name = "help";
        }

        public static bool IsKnown(string line)
        {
            string n, a; Split(line, out n, out a);
            return n.Length == 0 || Known.Contains(n);
        }

        /// <summary>Spends tokens or changes something: never sent twice (if Milo got it but didn't answer, it isn't redone here).</summary>
        public static bool SpendsOrWrites(string line)
        {
            string n, a; Split(line, out n, out a);
            if (n == "ask" || n == "recap") return true;
            if (n != "focus") return false;
            string f = a.ToLowerInvariant();
            return !(f.Length == 0 || f == "status");
        }

        /// <summary>Runs one terminal command against the context and returns what to print. Never throws.</summary>
        public static string Run(string line, CliContext c)
        {
            string name, args;
            Split(line, out name, out args);
            try
            {
                switch (name)
                {
                    case "": case "help": return HelpText();
                    case "resume": return Offline(c, Commands.Run("/resume", c.Cmd));
                    case "recap": return Commands.Run("/recap", c.Cmd);
                    case "shift":
                        if (args.ToLowerInvariant() == "live") return ShiftLive(c);
                        if (args.Length > 0) return "Try milo shift or milo shift live.";
                        return Offline(c, Commands.Run("/shift", c.Cmd));
                    case "meeting":
                        if (args.Length > 0) return "The terminal only previews the next meeting (milo meeting). /meeting on|off is in Milo's Ctrl+M bar.";
                        return Commands.Run("/meeting", c.Cmd);
                    case "memory": return MemoryCmd(args, c);
                    case "focus": return FocusCmd(args, c);
                    case "journal": return JournalCmd(args, c);
                    case "ask": return AskCmd(args, c);
                    case "search": return SearchCmd(args, c);
                    case "panel": return Panel(c);
                    default: return "I don't know \"" + (name.Length > 24 ? name.Substring(0, 24) + "…" : name) + "\".\n" + HelpText();
                }
            }
            catch (Exception ex) { return name + " didn't work: " + ex.Message; }
        }

        static string Reason(CliContext c) { return string.IsNullOrEmpty(c.OfflineReason) ? "Milo isn't running" : c.OfflineReason; }
        static string Cap(string s) { return string.IsNullOrEmpty(s) ? s : char.ToUpperInvariant(s[0]) + s.Substring(1); }

        // things that are only fully known inside the running Milo (live sessions, repo status, memory) get a one-line note
        static string Offline(CliContext c, string text)
        {
            if (c.Live || text == null) return text;
            return "Note: " + Reason(c) + ". This comes from the journal on disk, without live agent sessions or repo status.\n" + text;
        }

        static string ShiftLive(CliContext c)
        {
            long now = c.Cmd.NowUtc;
            if (c.Live && c.Cmd.Shift != null) return ShiftView.Build(c.Cmd.Shift.Snapshot(), null, now).ToText();
            var j = c.Cmd.Recorder != null ? c.Cmd.Recorder.Journal : null;
            bool on = c.Cmd.Settings == null || c.Cmd.Settings.Journal;
            return Offline(c, ShiftView.FromJournal(j, on, new List<AgentSession>(), now).ToText());
        }

        /// <summary>The live view's panel: the focus line, then the agent shift (no journal or memory lookups when live: it refreshes every 2 s).</summary>
        static string Panel(CliContext c)
        {
            var S = c.Cmd.Settings ?? new Settings();
            long now = c.Cmd.NowUtc;
            string focus;
            if (c.Live && c.Cmd.Focus != null && c.Cmd.Focus.Active) focus = c.Cmd.Focus.Command("status", now);
            else focus = "Focus: off · " + FocusGrowth.Meter(S.FocusMinutesTotal) + (c.Live ? "" : " · " + Reason(c));
            string shift;
            if (c.Live && c.Cmd.Shift != null) shift = ShiftView.Build(c.Cmd.Shift.Snapshot(), null, now).ToText();
            else
            {
                var j = c.Cmd.Recorder != null ? c.Cmd.Recorder.Journal : null;
                shift = ShiftView.FromJournal(j, S.Journal, new List<AgentSession>(), now).ToText();
            }
            return focus + "\n" + shift;
        }

        static string MemoryCmd(string args, CliContext c)
        {
            string a = args.ToLowerInvariant();
            if (a.Length == 0 || a == "status") return Commands.Run("/memory", c.Cmd);
            if (a == "list") return Commands.Run("/memory list", c.Cmd);
            return "The terminal shows memory status and the list (milo memory, milo memory list). To forget or clear, use /memory in Milo's Ctrl+M bar.";
        }

        static string FocusCmd(string args, CliContext c)
        {
            string a = args.Trim().ToLowerInvariant(), slash;
            if (a.Length == 0 || a == "status") slash = "status";
            else if (a == "stop" || a == "off" || a == "end" || a == "done" || a == "cancel") slash = "stop";
            else if (a == "start") slash = "";
            else
            {
                string m = a.StartsWith("start ") ? a.Substring(6).Trim() : a;
                int minutes;
                if (!FocusController.ParseMinutes(m, out minutes) || m.Length == 0) return "Try milo focus, milo focus start, milo focus start 50 or milo focus stop.";
                slash = minutes.ToString(CultureInfo.InvariantCulture);
            }
            var S = c.Cmd.Settings ?? new Settings();
            if (!c.Live || c.Cmd.Focus == null)
            {
                if (slash == "status") return "No focus session: " + Reason(c) + ". Growth: " + FocusGrowth.Meter(S.FocusMinutesTotal) + ".";
                return Cap(Reason(c)) + ", so focus can't " + (slash == "stop" ? "stop" : "start") + " from here. Use /focus in Milo's Ctrl+M bar (start Milo first if he isn't running).";
            }
            Func<string> run = delegate { return Commands.Run("/focus " + slash, c.Cmd); };
            return slash != "status" && c.OnUi != null ? c.OnUi(run) : run();
        }

        static string SearchCmd(string args, CliContext c)
        {
            string a = args.Trim().ToLowerInvariant();
            if (a == "clear" || a == "reindex") return "The terminal only searches (milo search \"words\", milo search status). /search clear and reindex are in Milo's Ctrl+M bar.";
            if (!c.Live || c.Cmd.Search == null) return "Search answers through the running Milo: " + Reason(c) + ".";
            return Commands.Run("/search " + args, c.Cmd);   // the bar's handler; no canvas here, so it prints plain text
        }

        static string AskCmd(string args, CliContext c)
        {
            string q = args.Trim();
            if (q.Length >= 2 && ((q[0] == '"' && q[q.Length - 1] == '"') || (q[0] == '\'' && q[q.Length - 1] == '\''))) q = q.Substring(1, q.Length - 2).Trim();
            if (q.Length == 0) return "Ask what? milo ask \"what needs me?\"";
            if (q.Length > 1000) q = q.Substring(0, 1000);
            if (c.Ask == null) return "Asking isn't available here.";
            return c.Ask(q);
        }

        // ------------------------------------------------------------------ journal tail
        static string JournalCmd(string args, CliContext c)
        {
            var parts = args.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries).ToList();
            bool titles = parts.RemoveAll(p => p.Equals("--titles", StringComparison.OrdinalIgnoreCase)) > 0;
            if (parts.Count > 0 && parts[0].Equals("tail", StringComparison.OrdinalIgnoreCase)) parts.RemoveAt(0);
            int n = DefaultTail;
            if (parts.Count > 1 || (parts.Count == 1 && !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out n)))
                return "Try milo journal tail, milo journal tail 30 or milo journal tail --titles.";
            var S = c.Cmd.Settings ?? new Settings();
            var j = c.Cmd.Recorder != null ? c.Cmd.Recorder.Journal : null;
            return JournalTail(j, S.Journal, n, titles, c.Cmd.NowUtc, TimeZoneInfo.Local);
        }

        /// <summary>The latest spans and events, oldest first, one per line. Window titles only when asked for (--titles).</summary>
        public static string JournalTail(Journal j, bool journalOn, int n, bool titles, long nowUtc, TimeZoneInfo tz)
        {
            n = Math.Max(1, Math.Min(MaxTail, n));
            if (j == null) return "There's no journal yet (it lives in %LOCALAPPDATA%\\Milo\\journal.db and starts with Milo)." + (journalOn ? "" : " The journal is switched off in settings.");
            var items = new List<KeyValuePair<long, string>>();
            foreach (var s in j.LatestSpans(n))
            {
                string what = (string.IsNullOrEmpty(s.App) ? "?" : s.App) + (string.IsNullOrEmpty(s.Project) ? "" : " · " + s.Project);
                string line = Stamp(s.StartUtc, nowUtc, tz) + "  " + what + "  " + ResumeBuilder.Duration(s.Seconds);
                if (titles && !string.IsNullOrEmpty(s.Title)) line += "  “" + s.Title + "”";
                items.Add(new KeyValuePair<long, string>(s.StartUtc, line));
            }
            foreach (var e in j.LatestEvents(n))
            {
                string line = Stamp(e.TsUtc, nowUtc, tz) + "  [" + e.Kind + "]" + (string.IsNullOrEmpty(e.Project) ? "" : " " + e.Project) +
                              (string.IsNullOrEmpty(e.Detail) ? "" : " · " + e.Detail) + (string.IsNullOrEmpty(e.Session) ? "" : " (" + e.Session + ")");
                items.Add(new KeyValuePair<long, string>(e.TsUtc, line));
            }
            if (items.Count == 0) return "The journal is empty so far." + (journalOn ? "" : " (It's switched off in settings.)");
            var last = items.OrderBy(kv => kv.Key).Skip(Math.Max(0, items.Count - n)).Select(kv => kv.Value).ToArray();
            return "Journal, latest " + last.Length + (last.Length == 1 ? " entry" : " entries") + (journalOn ? "" : " (recording is switched off)") + ":\n" + string.Join("\n", last);
        }

        static string Stamp(long ts, long nowUtc, TimeZoneInfo tz)
        {
            var t = TimeZoneInfo.ConvertTimeFromUtc(Journal.FromUnix(ts), tz ?? TimeZoneInfo.Local);
            var today = TimeZoneInfo.ConvertTimeFromUtc(Journal.FromUnix(nowUtc), tz ?? TimeZoneInfo.Local).Date;
            return t.Date == today ? t.ToString("HH:mm", CultureInfo.InvariantCulture) + "      " : t.ToString("MMM dd HH:mm", CultureInfo.InvariantCulture);
        }
    }

    // ====================================================================== the running Milo, over its bridge
    public enum LinkOutcome { NotRunning, Refused, Failed, Ok }

    public sealed class LinkResult
    {
        public LinkOutcome Outcome;
        public string Text, Reason;
        public static LinkResult Of(LinkOutcome o, string reason) { return new LinkResult { Outcome = o, Reason = reason }; }
    }

    public interface IMiloLink
    {
        LinkResult Send(string line);
    }

    /// <summary>POST /cli on the running Milo. Transport and token are injectable, so it's tested with a fake.</summary>
    public sealed class BridgeLink : IMiloLink
    {
        /// <summary>One POST. Returns the HTTP status; -1 = couldn't connect (nothing was sent), -2 = sent, then no reply (timeout, reset).</summary>
        public delegate int HttpPost(string path, string token, string body, int timeoutMs, out string response);

        public const string Older = "the running Milo is an older version without the terminal link (install.cmd updates him)";
        public const int QuickTimeoutMs = 8000, BrainTimeoutMs = 45000;   // ask / recap wait for one brain call (30 s at most)
        readonly HttpPost post;
        readonly Func<string> readToken;
        readonly Func<bool> listening;

        public BridgeLink(HttpPost post, Func<string> readToken, Func<bool> listening)
        {
            this.post = post; this.readToken = readToken; this.listening = listening;
        }

        public static BridgeLink Default() { return To(Bridge.Port, Bridge.TokenPath); }

        /// <summary>The real transport to a bridge on <paramref name="port"/> with the token in <paramref name="tokenFile"/> (tests use their own).</summary>
        public static BridgeLink To(int port, string tokenFile)
        {
            return new BridgeLink(
                delegate (string path, string token, string body, int timeoutMs, out string response) { return RealPost(port, path, token, body, timeoutMs, out response); },
                delegate { return ReadTokenFile(tokenFile); },
                delegate { return PortListening(port); });
        }

        public LinkResult Send(string line)
        {
            try { if (listening != null && !listening()) return LinkResult.Of(LinkOutcome.NotRunning, "Milo isn't running"); }
            catch { }
            string token = null;
            try { token = readToken != null ? readToken() : null; } catch { }
            if (string.IsNullOrEmpty(token)) return LinkResult.Of(LinkOutcome.Refused, Older);
            string body = new JavaScriptSerializer().Serialize(new Dictionary<string, object> { { "line", line ?? "" } });
            string n, a; int status; string resp;
            Split(line, out n, out a);
            try { status = post("/cli", token, body, n == "ask" || n == "recap" ? BrainTimeoutMs : QuickTimeoutMs, out resp); }
            catch { status = -2; resp = null; }
            if (status == -1) return LinkResult.Of(LinkOutcome.NotRunning, "Milo isn't running");
            if (status == -2) return LinkResult.Of(LinkOutcome.Failed, "Milo didn't answer");
            if (status == 404) return LinkResult.Of(LinkOutcome.Refused, Older);
            if (status == 403) return LinkResult.Of(LinkOutcome.Refused, "Milo didn't accept the terminal's token (restarting Milo fixes it)");
            if (status == 503) return LinkResult.Of(LinkOutcome.Refused, "Milo is busy with other terminal requests");
            if (status != 200 || resp == null) return LinkResult.Of(LinkOutcome.Refused, "Milo answered " + status);
            try
            {
                var d = new JavaScriptSerializer().DeserializeObject(resp) as Dictionary<string, object>;
                object t;
                if (d != null && d.TryGetValue("text", out t) && t is string) return new LinkResult { Outcome = LinkOutcome.Ok, Text = (string)t };
            }
            catch { }
            return LinkResult.Of(LinkOutcome.Failed, "Milo's answer didn't make sense");
        }

        static void Split(string line, out string name, out string args)
        {
            string l = (line ?? "").Trim().TrimStart('/');
            int sp = 0; while (sp < l.Length && !char.IsWhiteSpace(l[sp])) sp++;
            name = l.Substring(0, sp).ToLowerInvariant(); args = l.Substring(sp);
        }

        static string ReadTokenFile(string file)
        {
            try { return File.Exists(file) ? File.ReadAllText(file).Trim() : null; } catch { return null; }
        }

        /// <summary>Is anything listening on that loopback port? (No connection attempt: a refused connect takes ~1 s on Windows.)</summary>
        static bool PortListening(int port)
        {
            foreach (var ep in IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners())
                if (ep.Port == port && (IPAddress.IsLoopback(ep.Address) || ep.Address.Equals(IPAddress.Any))) return true;
            return false;
        }

        static int RealPost(int port, string path, string token, string body, int timeoutMs, out string response)
        {
            response = null;
            var bytes = Encoding.UTF8.GetBytes(body ?? "");
            var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + path);
            req.Method = "POST"; req.Proxy = null; req.KeepAlive = false; req.ContentType = "application/json";
            req.ServicePoint.Expect100Continue = false;     // the bridge doesn't do "100 Continue"
            req.Headers[Bridge.TokenHeader] = token;
            req.Timeout = timeoutMs; req.ReadWriteTimeout = timeoutMs; req.ContentLength = bytes.Length;
            try
            {
                using (var s = req.GetRequestStream()) s.Write(bytes, 0, bytes.Length);
            }
            catch (WebException) { return -1; }             // never got the request out: nothing ran over there
            try
            {
                using (var res = (HttpWebResponse)req.GetResponse())
                using (var rd = new StreamReader(res.GetResponseStream(), Encoding.UTF8)) { response = rd.ReadToEnd(); return (int)res.StatusCode; }
            }
            catch (WebException e)
            {
                var r = e.Response as HttpWebResponse;
                return r != null ? (int)r.StatusCode : -2;
            }
        }
    }

    // ====================================================================== no Milo answering: the files on disk
    /// <summary>Memory runs inside Milo (the mem0 service he starts); from the terminal alone it's never started.</summary>
    public sealed class OfflineMemoryStore : IMemoryStore
    {
        readonly string status;
        public OfflineMemoryStore(bool installed) { status = installed ? "off while Milo isn't running" : "not set up · run setup-memory.cmd"; }
        public bool Ready { get { return false; } }
        public string Status { get { return status; } }
        public int Count { get { return 0; } }
        public List<MemoryHit> Search(string query, int limit, int timeoutMs) { return new List<MemoryHit>(); }
        public List<string> Add(IList<KeyValuePair<string, string>> messages, string source, bool infer) { throw new InvalidOperationException("Memory runs inside Milo."); }
        public void Delete(string id) { throw new InvalidOperationException("Memory runs inside Milo."); }
        public List<MemoryHit> All() { return new List<MemoryHit>(); }
    }

    public sealed class CliLocal : IDisposable
    {
        readonly string journalPath;
        readonly object gate = new object();
        Journal journal;
        public Func<Settings> LoadSettings = Settings.Load;   // read only: the terminal never saves settings.json
        public IMemoryStore Memory;
        public Func<Settings, string, string> AskBrain = AskWithoutMilo;     // tests swap these two, so no test can reach the API
        public Func<string, RecapAi> RecapBrainFor = RecapBrain;
        public Func<DateTime> Clock = () => DateTime.Now;

        public CliLocal(string journalPath, IMemoryStore memory)
        {
            this.journalPath = journalPath;
            Memory = memory ?? new OfflineMemoryStore(global::Milo.Memory.Installed);
        }

        /// <summary>The same brain and budgets as Milo: provider, model and daily caps from settings.</summary>
        public static void Configure(Settings S)
        {
            Brain.Provider = Providers.Find(S.BrainProvider) ?? Providers.Find(Providers.DefaultId);
            Usage.SetModel(S.BrainModel);
            Usage.DailyBudget = S.DailyTokenBudget; Usage.DailyDollarBudget = S.DailyDollarBudget;
        }

        /// <summary>The journal, read-only, opened once and kept (null while there is none or it can't be read).</summary>
        public Journal Journal
        {
            get
            {
                lock (gate)
                {
                    if (journal == null) { try { journal = Journal.OpenReadOnly(journalPath); } catch { journal = null; } }
                    return journal;
                }
            }
        }

        public CliContext Context(string offlineReason)
        {
            var S = LoadSettings() ?? new Settings();
            var j = Journal;
            var cmd = new CommandContext
            {
                Settings = S,
                // a recorder that never records: it's only the handlers' way to reach the (read-only) journal
                Recorder = j != null ? new JournalRecorder(j, S.JournalExclude, t => true) : null,
                Save = null, NowLocal = Clock(), Repos = null, Focus = null, Shift = null, Meetings = null,
                MemoryStore = Memory, Recall = null, Notes = null,
                OverBudget = delegate { return Usage.OverBudget; },
                RecapAi = RecapBrainFor != null ? RecapBrainFor(S.BrainModel) : null
            };
            return new CliContext
            {
                Cmd = cmd, Live = false, OfflineReason = offlineReason,
                Ask = delegate (string q)
                {
                    try { return AskBrain(S, q); }
                    catch (Exception ex) { return ex.Message; }
                }
            };
        }

        /// <summary>The brain for /recap's one call, or null (no key, or today's budget is used up) → the rule-based recap.</summary>
        public static RecapAi RecapBrain(string model)
        {
            if (!Brain.HasKey || Usage.OverBudget) return null;
            return delegate (string sys, string user, int max, int timeout, out long tin, out long tout)
            {
                return Brain.Ask(model, sys, user, max, timeout, out tin, out tout);
            };
        }

        /// <summary>`ask` with no Milo running: the same prompts, with the few facts known here (no repos, no agents).</summary>
        public static string AskWithoutMilo(Settings S, string question)
        {
            string facts = "now: " + DateTime.Now.ToString("ddd d MMM, h:mm tt", CultureInfo.InvariantCulture) + "\n" +
                           "milo app: not running, so repo and agent status aren't known right now\n" +
                           "not connected yet: GitHub, email, calendar";
            return Brain.Ask(S.BrainModel, Brain.SystemPrompt(S.Name), Brain.QuestionPrompt(facts, question), 180);
        }

        public void Dispose() { lock (gate) { if (journal != null) { journal.Dispose(); journal = null; } } }
    }

    // ====================================================================== live or local
    public sealed class CliSession
    {
        readonly IMiloLink link;
        readonly Func<string, CliContext> local;
        public volatile string LastReason;   // why the last answer wasn't live (null = it was)

        public CliSession(IMiloLink link, Func<string, CliContext> localContext) { this.link = link; local = localContext; }

        public string Run(string line) { bool live; return Run(line, out live); }

        public string Run(string line, out bool live)
        {
            LinkResult r;
            try { r = link != null ? link.Send(line) : LinkResult.Of(LinkOutcome.NotRunning, "Milo isn't running"); }
            catch { r = LinkResult.Of(LinkOutcome.Failed, "Milo didn't answer"); }
            if (r.Outcome == LinkOutcome.Ok) { live = true; LastReason = null; return r.Text ?? ""; }
            live = false;
            LastReason = r.Reason ?? "Milo isn't running";
            if (r.Outcome == LinkOutcome.Failed && CliCommands.SpendsOrWrites(line))
                return "Milo got that but didn't answer in time. I didn't try again here, so nothing ran twice.";
            return CliCommands.Run(line, local(LastReason));
        }
    }

    // ====================================================================== the face
    public static class CliFace
    {
        /// <summary>happy | alert (an agent needs approval) | focus | sleep (Milo isn't running).</summary>
        public static string MoodFor(string panel, bool live)
        {
            if (!live) return "sleep";
            string p = panel ?? "";
            if (p.Split('\n').Any(l => l.StartsWith("Agent shift · ", StringComparison.Ordinal) && l.Contains("approval"))) return "alert";
            if (p.StartsWith("Focusing", StringComparison.Ordinal)) return "focus";
            return "happy";
        }

        public static string[] Lines(string mood)
        {
            string eyes, mouth;
            switch (mood)
            {
                case "alert": eyes = "O   O"; mouth = "  !  "; break;
                case "focus": eyes = "-   -"; mouth = " --- "; break;
                case "sleep": eyes = "u   u"; mouth = "  z  "; break;
                default: eyes = "o   o"; mouth = " \\_/ "; break;
            }
            return new[]
            {
                "   ___|___   ",
                "  | " + eyes + " |  ",
                "  | " + mouth + " |  ",
                "  '-------'  "
            };
        }
    }
}
