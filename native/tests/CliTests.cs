// CliTests.cs — Terminal Milo (Cli.cs / CliConsole.cs): argument parsing, routing terminal commands to the Commands.cs
// handlers through a console context, what you get when Milo isn't running, the bridge client (with a fake transport)
// and the bridge's /cli gate, the read-only journal next to a writer, and the shared daily budget across two processes.
// Journals and usage files live under %TEMP%; settings are in-memory; the brain is always a fake (no test can reach the API).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Milo.Tests
{
    static class CliTests
    {
        static readonly long T0 = Journal.ToUnix(new DateTime(2026, 12, 12, 15, 0, 0, DateTimeKind.Utc));

        static string TempDir()
        {
            string d = Path.Combine(Path.GetTempPath(), "milo-cli-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(d);
            return d;
        }

        static void Delete(string dir) { try { Directory.Delete(dir, true); } catch { } }

        static CliArgs Args(params string[] a) { var l = new List<string> { @"C:\Milo\Milo.exe" }; l.AddRange(a); return CliArgs.Parse(l, 1); }

        /// <summary>A local (no Milo) source over a temp journal path; settings in memory; the brain is a recorder.</summary>
        static CliLocal Local(string journalPath, Settings s, List<string> asked)
        {
            var l = new CliLocal(journalPath, new OfflineMemoryStore(true));
            l.LoadSettings = delegate { return s ?? new Settings(); };
            l.AskBrain = delegate (Settings S, string q) { if (asked != null) asked.Add(q); return "answer: " + q; };
            l.RecapBrainFor = delegate { return null; };
            l.Clock = delegate { return Journal.FromUnix(T0).ToLocalTime(); };
            return l;
        }

        sealed class FakeLink : IMiloLink
        {
            public LinkResult Result = LinkResult.Of(LinkOutcome.NotRunning, "Milo isn't running");
            public readonly List<string> Sent = new List<string>();
            public LinkResult Send(string line) { Sent.Add(line); return Result; }
        }

        // ------------------------------------------------------------------ arguments
        [Test]
        static void Args_OnlyAFirstCliOrTuiSwitchCounts()
        {
            Assert.Equal(CliMode.None, Args().Mode, "no arguments = the pet");
            Assert.Equal(CliMode.None, Args("--voice-test").Mode, "other switches");
            Assert.Equal(CliMode.None, Args("--connect-claude", "--cli").Mode, "only the first argument counts");
            var a = Args("--cli", "shift");
            Assert.Equal(CliMode.Cli, a.Mode, "--cli"); Assert.Equal("shift", a.Line, "command");
            Assert.Equal("ask what's up?", Args("--cli", "ask", "what's up?").Line, "quoted words are joined");
            Assert.Equal("journal tail 5", Args("--CLI", "journal", "tail", "5").Line, "case-insensitive switch");
            Assert.Equal("", Args("--cli").Line, "nothing = help");
            Assert.Equal(CliMode.Tui, Args("--tui").Mode, "--tui");
            Assert.Equal(CliMode.Tui, Args("--cli", "tui").Mode, "milo tui");
            Assert.Equal(CliMode.None, CliArgs.Parse(null, 1).Mode, "null argv");
        }

        // ------------------------------------------------------------------ routing to the handlers (no Milo)
        [Test]
        static void Routing_HelpUnknownSlashAndKnown()
        {
            string dir = TempDir();
            using (var l = Local(Path.Combine(dir, "journal.db"), null, null))
            {
                var c = l.Context("Milo isn't running");
                string help = CliCommands.Run("help", c);
                foreach (var w in new[] { "resume", "recap", "shift", "meeting", "memory", "focus", "journal tail", "ask", "help" })
                    Assert.True(help.Contains("milo " + w), "help lists " + w);
                Assert.Equal(help, CliCommands.Run("", c), "empty = help");
                Assert.Equal(help, CliCommands.Run("--help", c), "--help");
                Assert.True(CliCommands.Run("dance", c).StartsWith("I don't know \"dance\""), "unknown");
                Assert.Equal(CliCommands.Run("shift", c), CliCommands.Run("/shift", c), "a leading slash is fine");
                Assert.True(CliCommands.IsKnown("shift") && CliCommands.IsKnown("/ask hi") && CliCommands.IsKnown(""), "known");
                Assert.False(CliCommands.IsKnown("private") || CliCommands.IsKnown("forget all"), "/private and /forget aren't terminal commands");
                Assert.True(CliCommands.Run("forget all", c).StartsWith("I don't know"), "forget is refused, nothing deleted");
            }
            Delete(dir);
        }

        [Test]
        static void Routing_NoMilo_JournalOnDisk_ReadOnlyEverywhere()
        {
            string dir = TempDir(), path = Path.Combine(dir, "journal.db");
            var w = new Journal(path);
            w.RecordEvent(new JournalEvent("shift", T0 - 600, "milo", "claude start") { Session = "abcdef12" });
            w.InsertSpan(T0 - 900, T0 - 300, "Code", "Cli.cs - milo - Visual Studio Code", "milo");
            int saves = 0;
            var S = new Settings { MeetingBriefs = true, FocusMinutesTotal = 70 };
            using (var l = Local(path, S, null))
            {
                var c = l.Context("Milo isn't running");
                c.Cmd.Save = delegate { saves++; };   // even if a handler tried, nothing may be saved from the terminal

                string shift = CliCommands.Run("shift", c);
                Assert.True(shift.StartsWith("Note: Milo isn't running"), "offline note: " + shift);
                Assert.True(shift.Contains("Claude Code started"), "journal rows still show: " + shift);
                Assert.True(CliCommands.Run("resume", c).StartsWith("Note: Milo isn't running"), "resume is marked as offline");
                Assert.True(CliCommands.Run("shift live", c).Contains("No Claude Code or Codex sessions"), "no live sessions without Milo");

                Assert.True(CliCommands.Run("meeting off", c).Contains("only previews"), "meeting on/off refused");
                Assert.True(S.MeetingBriefs, "setting unchanged");
                string mem = CliCommands.Run("memory", c);
                Assert.True(mem.Contains("off while Milo isn't running"), "memory status: " + mem);
                Assert.True(CliCommands.Run("memory forget the demo", c).Contains("Ctrl+M bar"), "memory forget refused");
                Assert.True(CliCommands.Run("memory list", c).Contains("Memory isn't on"), "memory list without Milo");

                Assert.True(CliCommands.Run("focus", c).StartsWith("No focus session: Milo isn't running"), "focus status");
                Assert.True(CliCommands.Run("focus", c).Contains("sprout"), "growth meter from settings");
                Assert.True(CliCommands.Run("focus start", c).Contains("can't start"), "no focus start without Milo");
                Assert.True(CliCommands.Run("focus stop", c).Contains("can't stop"), "no focus stop without Milo");
                Assert.True(CliCommands.Run("focus banana", c).StartsWith("Try milo focus"), "bad focus argument");

                string recap = CliCommands.Run("recap", c);
                Assert.True(recap.Length > 0 && !recap.Contains("didn't work"), "rule-based recap: " + recap);
                string panel = CliCommands.Run("panel", c);
                Assert.True(panel.StartsWith("Focus: off · sprout") && panel.Contains("Milo isn't running"), "panel: " + panel);

                Assert.True(c.Cmd.Recorder.Journal.ReadOnly, "the terminal's journal is read-only");
                Assert.Throws(delegate { c.Cmd.Recorder.Journal.InsertSpan(T0, T0, "x", "y", null); }, "and refuses writes");
            }
            Assert.Equal(0, saves, "nothing saved");
            Assert.Equal(1L, w.CountSpans(), "the journal is unchanged");
            w.Dispose();
            Delete(dir);
        }

        [Test]
        static void Ask_IsOneExplicitCall_QuotesStripped_EmptyRefused()
        {
            string dir = TempDir();
            var asked = new List<string>();
            using (var l = Local(Path.Combine(dir, "journal.db"), null, asked))
            {
                var c = l.Context("Milo isn't running");
                Assert.True(CliCommands.Run("ask", c).StartsWith("Ask what?"), "empty question");
                Assert.Equal(0, asked.Count, "no call for an empty question");
                Assert.Equal("answer: what's up?", CliCommands.Run("ask \"what's up?\"", c), "answer");
                Assert.Equal(1, asked.Count, "exactly one call");
                Assert.Equal("what's up?", asked[0], "quotes stripped");
                foreach (var cmd in new[] { "shift", "resume", "panel", "journal tail", "memory", "help" }) CliCommands.Run(cmd, c);
                Assert.Equal(1, asked.Count, "nothing else asks the brain");
            }
            Assert.True(CliCommands.SpendsOrWrites("ask hi") && CliCommands.SpendsOrWrites("recap") && CliCommands.SpendsOrWrites("focus start"), "spending / writing");
            Assert.False(CliCommands.SpendsOrWrites("focus") || CliCommands.SpendsOrWrites("focus status") || CliCommands.SpendsOrWrites("shift"), "reads");
            Delete(dir);
        }

        // ------------------------------------------------------------------ inside the running Milo (live context)
        [Test]
        static void Focus_Live_StartAndStopHopToTheUiThread_StatusDoesNot()
        {
            var S = new Settings();
            int uiHops = 0, saves = 0;
            var focus = new FocusController(S, delegate { return (Journal)null; }, delegate { saves++; }, null);
            var c = new CliContext
            {
                Cmd = new CommandContext { Settings = S, NowLocal = Journal.FromUnix(T0).ToLocalTime(), Focus = focus, Shift = new ShiftTracker() },
                Live = true,
                OnUi = delegate (Func<string> f) { uiHops++; return f(); }
            };
            Assert.True(CliCommands.Run("focus", c).StartsWith("No focus session is running"), "status when idle");
            Assert.Equal(0, uiHops, "status stays off the UI thread");
            Assert.True(CliCommands.Run("focus start 30", c).StartsWith("Focusing for 30 min"), "start");
            Assert.True(focus.Active, "running"); Assert.Equal(1, uiHops, "start hopped");
            Assert.True(CliCommands.Run("panel", c).StartsWith("Focusing:"), "the panel shows it");
            Assert.Equal("focus", CliFace.MoodFor(CliCommands.Run("panel", c), true), "and so does the face");
            Assert.True(CliCommands.Run("focus stop", c).StartsWith("Focus stopped"), "stop");
            Assert.False(focus.Active, "stopped"); Assert.Equal(2, uiHops, "stop hopped"); Assert.Equal(1, saves, "growth meter saved by Milo's own controller");
            Assert.Equal(25, int.Parse(CliCommands.Run("focus start", c).Split(' ')[2]), "start = 25 min");
        }

        [Test]
        static void Shift_Live_UsesTheTracker_AndApprovalMakesTheFaceAlert()
        {
            var tr = new ShiftTracker();
            var e = Bridge.Map(new Dictionary<string, object> { { "hook_event_name", "PermissionRequest" }, { "session_id", "abcdef1234" }, { "cwd", @"C:\code\milo" }, { "tool_name", "Bash" } });
            tr.Feed(e, T0);
            var c = new CliContext { Cmd = new CommandContext { Settings = new Settings(), NowLocal = Journal.FromUnix(T0 + 60).ToLocalTime(), Shift = tr }, Live = true };
            string live = CliCommands.Run("shift live", c);
            Assert.True(live.StartsWith("Agent shift · 1 needs approval"), "live panel: " + live);
            Assert.False(live.StartsWith("Note:"), "no offline note when live");
            Assert.Equal("alert", CliFace.MoodFor(CliCommands.Run("panel", c), true), "alert face");
            Assert.True(CliFace.Lines("alert")[1].Contains("O   O"), "alert eyes");
            Assert.Equal("sleep", CliFace.MoodFor("anything", false), "not live = asleep");
            Assert.Equal("happy", CliFace.MoodFor("Focus: off\nAgent shift · 2 running.", true), "happy");
        }

        // ------------------------------------------------------------------ journal tail
        [Test]
        static void JournalTail_OldestFirst_LimitAndTitlesOnlyWhenAsked()
        {
            string dir = TempDir(), path = Path.Combine(dir, "journal.db");
            var w = new Journal(path);
            for (int i = 0; i < 5; i++) w.InsertSpan(T0 - 3000 + i * 300, T0 - 2900 + i * 300, "Code", "secret-title-" + i, "milo");
            w.RecordEvent(new JournalEvent("commit", T0 - 100, "milo", null));
            w.Dispose();
            var ro = Journal.OpenReadOnly(path);
            string t = CliCommands.JournalTail(ro, true, 3, false, T0, TimeZoneInfo.Utc);
            var lines = t.Split('\n');
            Assert.Equal(4, lines.Length, "a heading and 3 entries: " + t);
            Assert.True(lines[3].Contains("[commit] milo"), "newest last: " + t);
            Assert.True(lines[1].Contains("Code · milo"), "span: " + lines[1]);
            Assert.False(t.Contains("secret-title"), "no titles by default");
            Assert.True(CliCommands.JournalTail(ro, true, 3, true, T0, TimeZoneInfo.Utc).Contains("secret-title-4"), "titles with --titles");
            Assert.True(CliCommands.JournalTail(null, true, 3, false, T0, TimeZoneInfo.Utc).StartsWith("There's no journal yet"), "no journal");
            ro.Dispose();
            using (var l = Local(path, null, null))
            {
                var c = l.Context(null);
                Assert.Equal(7, CliCommands.Run("journal tail", c).Split('\n').Length, "default tail: a heading and all 6 entries (fewer than 15)");
                Assert.True(CliCommands.Run("journal tail 2 --titles", c).Contains("secret-title-4"), "flag parsed");
                Assert.True(CliCommands.Run("journal 2", c).Split('\n').Length == 3, "'tail' is optional");
                Assert.True(CliCommands.Run("journal tail lots", c).StartsWith("Try milo journal"), "bad count");
            }
            Delete(dir);
        }

        // ------------------------------------------------------------------ live or local
        [Test]
        static void Session_NotRunning_FallsBackToTheFiles_LiveWhenMiloAnswers()
        {
            string dir = TempDir();
            var link = new FakeLink();
            using (var l = Local(Path.Combine(dir, "none", "journal.db"), null, null))
            {
                var s = new CliSession(link, l.Context);
                bool live;
                string shift = s.Run("shift", out live);
                Assert.False(live, "not live");
                Assert.True(shift.StartsWith("Note: Milo isn't running"), "says so: " + shift);
                Assert.True(s.Run("journal tail").StartsWith("There's no journal yet"), "no journal file");
                Assert.False(File.Exists(Path.Combine(dir, "none", "journal.db")), "reading never creates the journal");
                Assert.Equal("Milo isn't running", s.LastReason, "reason kept for the live view");

                link.Result = new LinkResult { Outcome = LinkOutcome.Ok, Text = "from Milo" };
                Assert.Equal("from Milo", s.Run("shift", out live), "live answer"); Assert.True(live, "live");
                Assert.Equal(null, s.LastReason, "no reason when live");

                link.Result = LinkResult.Of(LinkOutcome.Refused, BridgeLink.Older);
                Assert.True(s.Run("focus start").StartsWith("The running Milo is an older version"), "an older Milo: the reason is shown, nothing started");
            }
            Delete(dir);
        }

        [Test]
        static void Session_FailedAfterSending_NeverAsksTwice()
        {
            string dir = TempDir();
            var asked = new List<string>();
            var link = new FakeLink { Result = LinkResult.Of(LinkOutcome.Failed, "Milo didn't answer") };
            using (var l = Local(Path.Combine(dir, "journal.db"), null, asked))
            {
                var s = new CliSession(link, l.Context);
                Assert.True(s.Run("ask what now").Contains("nothing ran twice"), "not retried");
                Assert.Equal(0, asked.Count, "the local brain wasn't called");
                Assert.True(s.Run("focus start").Contains("nothing ran twice"), "focus not retried");
                Assert.True(s.Run("shift").StartsWith("Note: Milo didn't answer"), "reads still fall back");
                link.Result = LinkResult.Of(LinkOutcome.NotRunning, "Milo isn't running");
                Assert.Equal("answer: what now", s.Run("ask what now"), "not running: asked here, once");
                Assert.Equal(1, asked.Count, "one call");
            }
            Delete(dir);
        }

        // ------------------------------------------------------------------ the bridge client (fake transport)
        [Test]
        static void BridgeLink_SendsTokenAndJson_MapsEveryOutcome()
        {
            string path = null, token = null, body = null; int timeout = 0, calls = 0, status = 200; string reply = "{\"ok\":true,\"text\":\"Agent shift.\"}";
            bool listening = true; string tok = "t0k3n";
            var link = new BridgeLink(
                delegate (string p, string t, string b, int ms, out string resp) { calls++; path = p; token = t; body = b; timeout = ms; resp = reply; return status; },
                delegate { return tok; }, delegate { return listening; });

            var r = link.Send("shift");
            Assert.Equal(LinkOutcome.Ok, r.Outcome, "ok"); Assert.Equal("Agent shift.", r.Text, "text");
            Assert.Equal("/cli", path, "path"); Assert.Equal("t0k3n", token, "token header");
            Assert.Equal("{\"line\":\"shift\"}", body, "json body");
            Assert.Equal(BridgeLink.QuickTimeoutMs, timeout, "quick timeout");
            link.Send("ask \"why?\""); Assert.Equal(BridgeLink.BrainTimeoutMs, timeout, "ask waits for the brain");
            Assert.True(body.Contains("\\\"why?\\\""), "quotes escaped: " + body);

            status = 404; Assert.Equal(LinkOutcome.Refused, link.Send("shift").Outcome, "old Milo");
            status = 403; Assert.True(link.Send("shift").Reason.Contains("didn't accept"), "token refused");
            status = 503; Assert.Equal(LinkOutcome.Refused, link.Send("shift").Outcome, "busy");
            status = -1; Assert.Equal(LinkOutcome.NotRunning, link.Send("shift").Outcome, "connect failed");
            status = -2; Assert.Equal(LinkOutcome.Failed, link.Send("shift").Outcome, "sent, no answer");
            status = 200; reply = "not json"; Assert.Equal(LinkOutcome.Failed, link.Send("shift").Outcome, "garbage");

            int before = calls;
            listening = false; Assert.Equal(LinkOutcome.NotRunning, link.Send("shift").Outcome, "nothing listening");
            listening = true; tok = null; Assert.Equal(LinkOutcome.Refused, link.Send("shift").Outcome, "no token file");
            Assert.Equal(before, calls, "neither sent a request");

            var boom = new BridgeLink(delegate (string p, string t, string b, int ms, out string resp) { throw new IOException("reset"); },
                                      delegate { return "x"; }, delegate { return true; });
            Assert.Equal(LinkOutcome.Failed, boom.Send("ask hi").Outcome, "a transport exception after sending is a failure, not 'not running'");
        }

        // ------------------------------------------------------------------ the bridge's side of /cli
        static Dictionary<string, string> H(params string[] kv)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i + 1 < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
            return d;
        }

        [Test]
        static void BridgeGate_TokenJsonNoOriginSmallBody()
        {
            const string tok = "abc123";
            Assert.Equal(null, Bridge.CliGate("POST", H("X-Milo-Token", tok, "Content-Type", "application/json", "Content-Length", "20"), tok), "allowed");
            Assert.Equal(null, Bridge.CliGate("POST", H("x-milo-token", tok, "content-type", "application/json; charset=utf-8", "content-length", "20"), tok), "header case");
            Assert.Equal("403 Forbidden", Bridge.CliGate("POST", H("X-Milo-Token", tok, "Content-Type", "application/json", "Content-Length", "20", "Origin", "http://127.0.0.1:4317"), tok), "any Origin");
            Assert.Equal("405 Method Not Allowed", Bridge.CliGate("GET", H("X-Milo-Token", tok), tok), "GET");
            Assert.Equal("403 Forbidden", Bridge.CliGate("POST", H("Content-Type", "application/json", "Content-Length", "20"), tok), "no token");
            Assert.Equal("403 Forbidden", Bridge.CliGate("POST", H("X-Milo-Token", "abc124", "Content-Type", "application/json", "Content-Length", "20"), tok), "wrong token");
            Assert.Equal("403 Forbidden", Bridge.CliGate("POST", H("X-Milo-Token", "", "Content-Type", "application/json", "Content-Length", "20"), ""), "empty token never matches");
            Assert.Equal("415 Unsupported Media Type", Bridge.CliGate("POST", H("X-Milo-Token", tok, "Content-Type", "text/plain", "Content-Length", "20"), tok), "form/text posts");
            Assert.Equal("411 Length Required", Bridge.CliGate("POST", H("X-Milo-Token", tok, "Content-Type", "application/json", "Transfer-Encoding", "chunked"), tok), "chunked");
            Assert.Equal("413 Payload Too Large", Bridge.CliGate("POST", H("X-Milo-Token", tok, "Content-Type", "application/json", "Content-Length", "9000"), tok), "too big");
            Assert.True(Bridge.SameSecret("abc", "abc") && !Bridge.SameSecret("abc", "abd") && !Bridge.SameSecret("abc", "abcd") && !Bridge.SameSecret(null, "a"), "SameSecret");
        }

        [Test]
        static void BridgeBody_OneShortLineOrNothing()
        {
            Func<string, byte[]> B = Encoding.UTF8.GetBytes;
            Assert.Equal("shift", Bridge.ParseCliBody(B("{\"line\":\"shift\"}")), "line");
            Assert.Equal("ask a b", Bridge.ParseCliBody(B("{\"line\":\" ask a\\nb \"}")), "one line, trimmed");
            Assert.Equal("", Bridge.ParseCliBody(B("{\"line\":\"\"}")), "empty = help");
            Assert.Equal(null, Bridge.ParseCliBody(B("{\"line\":5}")), "not a string");
            Assert.Equal(null, Bridge.ParseCliBody(B("line=shift")), "not json");
            Assert.Equal(null, Bridge.ParseCliBody(B("{\"line\":\"" + new string('x', Bridge.MaxCliLine + 1) + "\"}")), "too long");
            Assert.Equal(null, Bridge.ParseCliBody(null), "no body");
            Assert.True(Bridge.CliReplyJson("a \"b\"\nc").Contains("\"text\":\"a \\\"b\\\"\\nc\""), "reply json");
        }

        /// <summary>One raw HTTP request (so a test can send what HttpWebRequest wouldn't, e.g. an Origin header). Returns the status line.</summary>
        static string Raw(int port, string request)
        {
            using (var c = new System.Net.Sockets.TcpClient("127.0.0.1", port))
            {
                c.ReceiveTimeout = 5000;
                var ns = c.GetStream();
                var b = Encoding.UTF8.GetBytes(request);
                ns.Write(b, 0, b.Length);
                using (var rd = new StreamReader(ns, Encoding.UTF8)) return rd.ReadLine();
            }
        }

        [Test]
        static void Bridge_Cli_EndToEnd_OverRealHttp_OnATestPort()
        {
            // a free port and a temp token file: the running Milo's port 4317 and bridge.token are never touched
            var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            probe.Start(); int port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
            string dir = TempDir(), tokenFile = Path.Combine(dir, "bridge.token");
            var lines = new List<string>();
            var b = new Bridge(port, tokenFile);
            b.CliHandler = delegate (string line) { lock (lines) lines.Add(line); return "you said: " + line + " · “ok”"; };
            b.Start();
            try
            {
                for (int i = 0; i < 100 && !File.Exists(tokenFile); i++) System.Threading.Thread.Sleep(30);
                Assert.True(File.Exists(tokenFile), "the token is written once the port is ours");
                string token = File.ReadAllText(tokenFile).Trim();
                Assert.True(token.Length >= 32, "a long random token");

                var r = BridgeLink.To(port, tokenFile).Send("shift live");
                Assert.Equal(LinkOutcome.Ok, r.Outcome, "ok over HTTP: " + r.Reason);
                Assert.Equal("you said: shift live · “ok”", r.Text, "UTF-8 both ways");

                string wrong = Path.Combine(dir, "wrong.token");
                File.WriteAllText(wrong, "not-the-token");
                Assert.True(BridgeLink.To(port, wrong).Send("shift").Reason.Contains("didn't accept"), "a wrong token is refused");

                string body = "{\"line\":\"ask x\"}";
                string head = "POST /cli HTTP/1.1\r\nHost: 127.0.0.1:" + port + "\r\nContent-Type: application/json\r\nContent-Length: " + body.Length + "\r\n" + Bridge.TokenHeader + ": " + token + "\r\n";
                Assert.True(Raw(port, head + "\r\n" + body).Contains("200"), "the raw request itself is fine");
                Assert.True(Raw(port, head + "Origin: http://evil.example\r\n\r\n" + body).Contains("403"), "a web page (Origin) is refused even with the token");
                Assert.True(Raw(port, head.Replace("Host: 127.0.0.1:" + port, "Host: evil.example:" + port) + "\r\n" + body).Contains("403"), "DNS rebinding (foreign Host) is refused");
                Assert.True(Raw(port, "GET /cli HTTP/1.1\r\nHost: 127.0.0.1:" + port + "\r\n" + Bridge.TokenHeader + ": " + token + "\r\n\r\n").Contains("405"), "GET is refused");
                lock (lines) Assert.Equal(2, lines.Count, "only the two accepted requests reached the handler");

                b.CliHandler = null;
                Assert.Equal(LinkOutcome.Refused, BridgeLink.To(port, tokenFile).Send("shift").Outcome, "no handler (an older Milo): 404, refused");
                var p2 = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                p2.Start(); int closed = ((System.Net.IPEndPoint)p2.LocalEndpoint).Port; p2.Stop();
                Assert.Equal(LinkOutcome.NotRunning, BridgeLink.To(closed, tokenFile).Send("shift").Outcome, "nobody listening");
            }
            finally { b.Stop(); }
            Assert.False(File.Exists(tokenFile), "the token file goes when the bridge stops");
            Delete(dir);
        }

        // ------------------------------------------------------------------ concurrent SQLite
        [Test]
        static void ReadOnlyJournal_ReadsBesideTheWriter_NeverWritesNeverCreates()
        {
            string dir = TempDir(), path = Path.Combine(dir, "journal.db");
            Assert.Equal(null, Journal.OpenReadOnly(path), "no file: null");
            Assert.False(File.Exists(path), "and not created");

            var w = new Journal(path);
            w.InsertSpan(T0, T0 + 60, "Code", "a", "milo");
            var ro = Journal.OpenReadOnly(path);
            Assert.True(ro.ReadOnly, "read-only");
            Assert.Equal(1, ro.Spans(0, long.MaxValue).Count, "sees committed rows");
            w.InsertSpan(T0 + 60, T0 + 120, "Code", "b", "milo");          // the writer keeps writing while the reader is open
            w.RecordEvent(new JournalEvent("commit", T0 + 500, "milo", null));
            Assert.Equal(2, ro.Spans(0, long.MaxValue).Count, "and new ones (WAL)");
            Assert.Throws(delegate { ro.RecordEvent(new JournalEvent("x", T0, null, null)); }, "a write through the reader");
            Assert.Throws(delegate { ro.Forget(0, long.MaxValue); }, "a forget through the reader");
            Assert.Equal(2L, w.CountSpans(), "nothing lost");
            int trimmed;
            Assert.Equal(1, w.Forget(T0 + 400, T0 + 600, out trimmed), "the writer can still forget (and checkpoint) with a reader open");
            Assert.Equal(0, ro.Events(0, long.MaxValue).Count, "the reader sees the forget");
            w.Dispose();
            Assert.Equal(2, ro.LatestSpans(10).Count, "still readable after Milo closes");
            Assert.Equal("b", ro.LatestSpans(1)[0].Title, "latest first, returned oldest first");
            ro.Dispose();

            string empty = Path.Combine(dir, "empty.db");
            File.WriteAllBytes(empty, new byte[0]);
            Assert.Equal(null, Journal.OpenReadOnly(empty), "a file without a schema has nothing to read");
            Delete(dir);
        }

        // ------------------------------------------------------------------ one budget, two processes
        [Test]
        static void Usage_IsShared_ReloadsWhenAnotherProcessWrote_AndNeverShrinks()
        {
            string dir = TempDir(), f = Path.Combine(dir, "usage.json");
            long oldTok = Usage.DailyBudget; double oldUsd = Usage.DailyDollarBudget;
            string today = DateTime.Now.ToString("yyyy-MM-dd");
            Action<long, long, DateTime> other = delegate (long tin, long tout, DateTime stamp)
            {
                File.WriteAllText(f, "{\"day\":\"" + today + "\",\"calls\":3,\"in\":" + tin + ",\"out\":" + tout + ",\"audio_usd\":0,\"voice_sec\":0}");
                File.SetLastWriteTimeUtc(f, stamp);
            };
            Usage.FileOverride = f; Usage.ResetForTests();
            try
            {
                Usage.DailyBudget = 1000; Usage.DailyDollarBudget = 1000;
                Assert.False(Usage.OverBudget, "fresh day");
                other(600, 300, DateTime.UtcNow.AddMinutes(-5));        // Milo spent 900 tokens
                Assert.False(Usage.OverBudget, "900 < 1000");
                Assert.True(Usage.Summary().Contains("900 tokens"), "picked up the other process: " + Usage.Summary());
                Usage.Record(50, 60, 1);                                 // the terminal's call
                Assert.True(Usage.OverBudget, "1010 >= 1000: one budget for both");
                string file = File.ReadAllText(f);
                Assert.True(file.Contains("\"in\":650") && file.Contains("\"out\":360") && file.Contains("\"calls\":4"), "merged, not overwritten: " + file);
                other(100, 100, DateTime.UtcNow.AddMinutes(-4));         // a stale/smaller file can't shrink what this process counted
                Usage.Record(1, 1, 1);
                file = File.ReadAllText(f);
                Assert.True(file.Contains("\"in\":651") && file.Contains("\"out\":361"), "never shrinks: " + file);
            }
            finally
            {
                Usage.FileOverride = null; Usage.ResetForTests();
                Usage.DailyBudget = oldTok; Usage.DailyDollarBudget = oldUsd;
                Delete(dir);
            }
        }

        // ------------------------------------------------------------------ the live view, plain (redirected)
        [Test]
        static void Plain_FaceAndPanelThenOneAnswerPerLine_QStops()
        {
            string dir = TempDir();
            using (var l = Local(Path.Combine(dir, "journal.db"), null, null))
            {
                var s = new CliSession(new FakeLink(), l.Context);
                var output = new StringWriter();
                Tui.RunPlain(s, new StringReader("help\n\nq\nshift\n"), output);
                string o = output.ToString();
                Assert.True(o.Contains("___|___") && o.Contains("u   u"), "a sleeping face (no Milo)");
                Assert.True(o.Contains("Focus: off"), "the panel");
                Assert.True(o.Contains("milo> help") && o.Contains("milo journal tail"), "help answered");
                Assert.False(o.Contains("milo> shift"), "stopped at q");
                var once = new StringWriter();
                Tui.RunPlain(s, null, once);
                Assert.True(once.ToString().Contains("Agent shift"), "no input: just the panel");
            }
            Assert.True(Tui.IsQuit(" Q ") && Tui.IsQuit("exit") && !Tui.IsQuit("quick"), "quit words");
            var wrapped = Tui.Wrap("one two three four five six seven eight nine ten eleven twelve", 20);
            Assert.True(wrapped.Count > 1 && wrapped.All(x => x.Length <= 20), "wrapped: " + string.Join("|", wrapped.ToArray()));
            Delete(dir);
        }
    }
}
