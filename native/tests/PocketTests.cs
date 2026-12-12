// PocketTests.cs — Pocket Milo (Pocket.cs): the LAN address filter, pairing codes (expiry, single use, wrong codes, rate limits),
// hashed phone tokens, the bounded request parser and Host guard, the page (private mode, no titles/prompts/paths, escaping),
// /pocket in Commands.cs, and an end-to-end run over a real socket. Every server here binds 127.0.0.1 on a free port with a
// temp token file, so the running Milo's ports and %LOCALAPPDATA%\Milo\pocket-phones.json are never touched (and loopback-only
// listening never makes Windows Firewall ask anything).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Milo.Tests
{
    static class PocketTests
    {
        static readonly long T0 = Journal.ToUnix(new DateTime(2026, 12, 12, 15, 0, 0, DateTimeKind.Utc));

        static string TempDir() { string d = Path.Combine(Path.GetTempPath(), "milo-pocket-test-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }
        static void Delete(string dir) { try { Directory.Delete(dir, true); } catch { } }

        // ------------------------------------------------------------------ the address filter
        [Test]
        static void IpFilter_OnlyLoopbackPrivateAndLinkLocal()
        {
            foreach (var ok in new[] { "127.0.0.1", "127.8.9.10", "10.0.0.1", "10.255.255.255", "172.16.0.1", "172.31.255.255", "192.168.0.1",
                                       "192.168.178.20", "169.254.1.1", "::1", "fd12:3456::1", "fc00::1", "fe80::1", "fe80::1%12", "febf::1",
                                       "::ffff:192.168.1.2", "::ffff:10.1.2.3" })
                Assert.True(PocketNet.IsAllowed(IPAddress.Parse(ok)), "allowed: " + ok);
            foreach (var no in new[] { "8.8.8.8", "172.15.255.255", "172.32.0.1", "192.169.0.1", "100.64.0.1", "11.0.0.1", "0.0.0.0", "255.255.255.255",
                                       "169.255.0.1", "2001:db8::1", "2606:4700::1111", "fec0::1", "ff02::1", "::", "::ffff:8.8.8.8",
                                       "2002:c0a8:0101::1", "64:ff9b::c0a8:0101" })
                Assert.False(PocketNet.IsAllowed(IPAddress.Parse(no)), "refused: " + no);
            Assert.False(PocketNet.IsAllowed(null), "no address");
            foreach (var u in PocketNet.LanUrls(4318))
                Assert.True(u.StartsWith("http://") && u.EndsWith(":4318/") && !u.Contains("127.0.0.1"), "a phone-usable URL: " + u);
        }

        // ------------------------------------------------------------------ pairing codes
        [Test]
        static void Pairing_SixDigits_SingleUse_Expires_NewCodeReplacesOld()
        {
            var p = new PocketPairing();
            Assert.Equal(PairResult.NoCode, p.Redeem("123456", "a", T0), "no code yet");
            string c = p.NewCode(T0);
            Assert.True(Regex.IsMatch(c, @"^\d{6}$"), "6 digits: " + c);
            Assert.True(p.HasCode(T0), "waiting");
            Assert.Equal(PairResult.Ok, p.Redeem(c.Substring(0, 3) + " " + c.Substring(3), "a", T0 + 10), "the right code (a space is fine)");
            Assert.Equal(PairResult.NoCode, p.Redeem(c, "b", T0 + 11), "single use");
            Assert.False(p.HasCode(T0 + 11), "gone");

            string c2 = p.NewCode(T0 + 100);
            Assert.Equal(PairResult.Expired, p.Redeem(c2, "c", T0 + 100 + PocketPairing.CodeLifetimeSeconds), "5 minutes later: expired");
            Assert.Equal(PairResult.NoCode, p.Redeem(c2, "c", T0 + 100 + PocketPairing.CodeLifetimeSeconds + 1), "and dropped");

            string old = p.NewCode(T0 + 1000), fresh = p.NewCode(T0 + 1001);
            if (old != fresh) Assert.Equal(PairResult.Wrong, p.Redeem(old, "d", T0 + 1002), "a new code replaces the old one");
            Assert.Equal(PairResult.Ok, p.Redeem(fresh, "d", T0 + 1003), "the new one works");

            p.NewCode(T0 + 2000); p.Cancel();
            Assert.False(p.HasCode(T0 + 2000), "cancelled");
            var codes = new HashSet<string>();
            for (int i = 0; i < 20; i++) codes.Add(p.NewCode(T0));
            Assert.True(codes.Count > 1, "random codes");
        }

        [Test]
        static void Pairing_WrongAndMalformedCodes_BurnAfterFiveWrong()
        {
            var p = new PocketPairing();
            string c = p.NewCode(T0);
            string wrong = c == "000000" ? "111111" : "000000";
            Assert.Equal(PairResult.Malformed, p.Redeem("12345", "a", T0), "5 digits");
            Assert.Equal(PairResult.Malformed, p.Redeem("12345a", "a", T0), "a letter");
            Assert.Equal(PairResult.Malformed, p.Redeem(null, "a", T0), "nothing");
            Assert.Equal(PairResult.Malformed, p.Redeem("１２３４５６", "a", T0), "full-width digits");
            Assert.True(p.HasCode(T0), "typos don't burn the code");
            for (int i = 1; i < PocketPairing.MaxWrongPerCode; i++)
                Assert.Equal(PairResult.Wrong, p.Redeem(wrong, "w" + i, T0 + i), "wrong " + i);
            Assert.Equal(PairResult.Burned, p.Redeem(wrong, "w5", T0 + 5), "the 5th wrong guess burns it");
            Assert.Equal(PairResult.NoCode, p.Redeem(c, "z", T0 + 6), "even the right code is useless now");
        }

        [Test]
        static void Pairing_RateLimitedPerAddressAndOverall()
        {
            var p = new PocketPairing();
            string c = p.NewCode(T0);
            for (int i = 0; i < PocketPairing.MaxAttemptsPerAddress; i++) p.Redeem("x", "192.168.1.66", T0 + i);
            Assert.Equal(PairResult.RateLimited, p.Redeem(c, "192.168.1.66", T0 + 6), "6th try in a minute: refused, even the right code");
            Assert.True(p.HasCode(T0 + 6), "refused tries don't touch the code");
            Assert.Equal(PairResult.RateLimited, p.Redeem(c, "192.168.1.66", T0 + PocketPairing.WindowSeconds - 1), "still within the minute");
            Assert.Equal(PairResult.Ok, p.Redeem(c, "192.168.1.66", T0 + PocketPairing.WindowSeconds + 5), "a minute later it may try again");

            var q = new PocketPairing();
            string c2 = q.NewCode(T0);
            for (int i = 0; i < PocketPairing.MaxAttemptsOverall; i++) Assert.Equal(PairResult.Malformed, q.Redeem("x", "10.0.0." + i, T0), "spread over addresses " + i);
            Assert.Equal(PairResult.RateLimited, q.Redeem(c2, "10.0.1.1", T0 + 1), "overall limit: a fresh address is refused too");
            Assert.Equal(PairResult.Ok, q.Redeem(c2, "10.0.1.1", T0 + PocketPairing.WindowSeconds + 1), "until the window passes");
        }

        // ------------------------------------------------------------------ phone tokens
        [Test]
        static void Tokens_HashedOnDisk_Validate_Expire_Revoke_Reload()
        {
            string dir = TempDir(), path = Path.Combine(dir, "pocket-phones.json");
            try
            {
                var t = new PocketTokens(path);
                string a = t.Issue(T0);
                Assert.True(PocketTokens.WellFormed(a) && a.Length == 64, "256-bit hex token");
                Assert.True(t.IsValid(a, T0 + 1), "valid");
                string disk = File.ReadAllText(path);
                Assert.False(disk.Contains(a), "the raw token is never written");
                Assert.True(disk.Contains(PocketTokens.Hash(a)), "only its SHA-256");
                Assert.False(t.IsValid(PocketTokens.Hash(a), T0 + 1), "the stored hash is not itself a token");
                Assert.False(t.IsValid(a.Substring(0, 63) + (a[63] == '0' ? "1" : "0"), T0), "one character off");
                Assert.False(t.IsValid(a.ToUpperInvariant(), T0), "not lowercase hex: malformed");
                Assert.False(t.IsValid(null, T0) || t.IsValid("", T0), "empty");

                Assert.True(new PocketTokens(path).IsValid(a, T0 + 5), "survives a restart");
                Assert.False(t.IsValid(a, T0 + PocketTokens.LifetimeSeconds), "30 days later: expired");

                string b = t.Issue(T0 + 10);
                Assert.Equal(2, t.Count(T0 + 10), "two phones");
                Assert.True(t.Revoke(b), "unpair one");
                Assert.False(t.IsValid(b, T0 + 11), "that one is out");
                Assert.True(t.IsValid(a, T0 + 11), "the other stays");
                Assert.Equal(1, t.RevokeAll(T0 + 12), "forget all");
                Assert.False(t.IsValid(a, T0 + 12), "nobody");
                Assert.False(new PocketTokens(path).IsValid(a, T0 + 12), "also after a restart");

                var many = new List<string>();
                for (int i = 0; i < PocketTokens.MaxPhones + 1; i++) many.Add(t.Issue(T0 + 20 + i));
                Assert.False(t.IsValid(many[0], T0 + 40), "the oldest is dropped past " + PocketTokens.MaxPhones);
                Assert.True(t.IsValid(many[many.Count - 1], T0 + 40), "the newest stays");

                File.WriteAllText(path, "{not json");
                Assert.Equal(0, new PocketTokens(path).Count(T0), "a corrupt file pairs nobody");

                Assert.Equal(a, PocketTokens.FromCookieHeader("x=1; " + PocketTokens.CookieName + "=" + a + "; y=2"), "cookie parsing");
                Assert.Equal(null, PocketTokens.FromCookieHeader(PocketTokens.CookieName + "=nope"), "malformed cookie");
                Assert.Equal(null, PocketTokens.FromCookieHeader("other_" + PocketTokens.CookieName + "=" + a), "another cookie's name");
            }
            finally { Delete(dir); }
        }

        // ------------------------------------------------------------------ request parsing limits
        static PocketRequest Parse(string raw) { return PocketHttp.Read(new MemoryStream(Encoding.ASCII.GetBytes(raw)), 2000); }

        /// <summary>Hands out one byte at a time, slowly, forever (a slowloris client).</summary>
        sealed class DripStream : Stream
        {
            public override int Read(byte[] buffer, int offset, int count) { System.Threading.Thread.Sleep(15); buffer[offset] = (byte)'a'; return 1; }
            public override bool CanRead { get { return true; } }
            public override bool CanSeek { get { return false; } }
            public override bool CanWrite { get { return false; } }
            public override long Length { get { throw new NotSupportedException(); } }
            public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
            public override void Flush() { }
            public override long Seek(long o, SeekOrigin s) { throw new NotSupportedException(); }
            public override void SetLength(long v) { throw new NotSupportedException(); }
            public override void Write(byte[] b, int o, int c) { throw new NotSupportedException(); }
        }

        [Test]
        static void Http_RequestParsing_Limits()
        {
            var ok = Parse("POST /pair?x=1 HTTP/1.1\r\nHost: 192.168.1.5:4318\r\nContent-Type: application/x-www-form-urlencoded\r\nContent-Length: 11\r\n\r\ncode=123456");
            Assert.Equal(null, ok.Error, "a good request");
            Assert.Equal("/pair", ok.Path, "path without the query");
            Assert.Equal("123456", PocketHttp.FormValue(ok.Body, "code"), "form value");
            Assert.Equal("12 34", PocketHttp.FormValue(Encoding.ASCII.GetBytes("a=b&code=12+34"), "code"), "+ is a space");

            Assert.Equal("close", Parse("").Error, "an empty connection: just hang up");
            Assert.Equal("400 Bad Request", Parse("GET / HTTP/1.1\r\nHost: a").Error, "cut off mid-head");
            Assert.Equal("431 Request Header Fields Too Large", Parse("GET / HTTP/1.1\r\nHost: a\r\nX: " + new string('x', 5000) + "\r\n\r\n").Error, "head over 4 KB");
            var lots = new StringBuilder("GET / HTTP/1.1\r\nHost: a\r\n");
            for (int i = 0; i < PocketHttp.MaxHeaderLines; i++) lots.Append("X-" + i + ": 1\r\n");
            Assert.Equal("431 Request Header Fields Too Large", Parse(lots + "\r\n").Error, "more than 40 header lines");
            Assert.Equal("413 Payload Too Large", Parse("POST /pair HTTP/1.1\r\nHost: a\r\nContent-Length: 600\r\n\r\n").Error, "body over 512 bytes");
            Assert.Equal("411 Length Required", Parse("POST /pair HTTP/1.1\r\nHost: a\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n0\r\n\r\n").Error, "no chunked bodies");
            Assert.Equal("411 Length Required", Parse("POST /pair HTTP/1.1\r\nHost: a\r\n\r\n").Error, "a POST needs a length");
            Assert.Equal("400 Bad Request", Parse("POST /pair HTTP/1.1\r\nHost: a\r\nContent-Length: -1\r\n\r\n").Error, "negative length");
            Assert.Equal("400 Bad Request", Parse("POST /pair HTTP/1.1\r\nHost: a\r\nContent-Length: 1\r\nContent-Length: 2\r\n\r\nab").Error, "two lengths (smuggling)");
            Assert.Equal("400 Bad Request", Parse("GET / HTTP/1.1\r\nHost: a\r\nHost: b\r\n\r\n").Error, "two hosts");
            Assert.Equal("400 Bad Request", Parse("GET / HTTP/1.1\r\nHost: a\r\nContent-Length: 3\r\n\r\nabc").Error, "a GET with a body");
            Assert.Equal("400 Bad Request", Parse("GET / HTTP/1.1\r\nHost: a\r\n\r\nGET / HTTP/1.1\r\nHost: a\r\n\r\n").Error, "pipelined requests");
            Assert.Equal("400 Bad Request", Parse("GET /\r\n\r\n").Error, "no version");
            Assert.Equal("400 Bad Request", Parse("GET / HTTP/2.0\r\nHost: a\r\n\r\n").Error, "unknown version");
            Assert.Equal("400 Bad Request", Parse("GET http://evil.example/ HTTP/1.1\r\nHost: a\r\n\r\n").Error, "absolute-form target");
            Assert.Equal("400 Bad Request", Parse("GET //evil.example/ HTTP/1.1\r\nHost: a\r\n\r\n").Error, "scheme-relative target");
            Assert.Equal("414 URI Too Long", Parse("GET /" + new string('a', 600) + " HTTP/1.1\r\nHost: a\r\n\r\n").Error, "long target");
            Assert.Equal("400 Bad Request", Parse("GET / HTTP/1.1\r\nHost: a\r\nX: 1\r\n  folded\r\n\r\n").Error, "obsolete line folding");
            Assert.Equal("400 Bad Request", Parse("GET / HTTP/1.1\r\nHost: a\r\nBad Name: 1\r\n\r\n").Error, "a space in a header name");
            Assert.Equal("400 Bad Request", Parse("get / HTTP/1.1\r\nHost: a\r\n\r\n").Error, "lowercase method");
            Assert.Equal("400 Bad Request", Parse("GET / HTTP/1.1\r\n\r\n").Error, "HTTP/1.1 without Host");

            var sw = System.Diagnostics.Stopwatch.StartNew();
            Assert.Equal("408 Request Timeout", PocketHttp.Read(new DripStream(), 300).Error, "a client dripping bytes runs into the deadline");
            Assert.True(sw.ElapsedMilliseconds < 3000, "and it doesn't take long: " + sw.ElapsedMilliseconds + " ms");
        }

        [Test]
        static void Http_HostGuard_AgainstDnsRebinding()
        {
            foreach (var ok in new[] { "192.168.1.5:4318", "192.168.1.5", "10.0.0.2:80", "127.0.0.1:4318", "[fe80::1]:4318", "[::1]", "localhost:4318",
                                       "MYPC:4318", "mypc.local", "MyPC.lan:4318", "mypc.home.arpa", "mypc.local." })
                Assert.True(PocketHttp.HostOk(ok, "MYPC"), "accepted: " + ok);
            foreach (var no in new[] { null, "", "evil.example", "evil.example:4318", "192.168.1.5.evil.example", "mypc.evil.example", "1.2.3", "1.2.3.4.5",
                                       "[fe80::1", "[1.2.3.4]", "192.168.1.5:43a8", "192.168.1.5:", "localhost.evil.example", "xn--mypc" })
                Assert.False(PocketHttp.HostOk(no, "MYPC"), "refused: " + (no ?? "null"));
        }

        // ------------------------------------------------------------------ the page
        static Journal SeededJournal(string dir, long now)
        {
            var j = new Journal(Path.Combine(dir, "journal.db"));
            j.InsertSpan(now - 3000, now - 1200, "Code", "SECRET-WINDOW-TITLE Bridge.cs", "milo");
            j.InsertSpan(now - 1200, now - 600, "chrome", "SECRET-TAB", "x<script>alert(1)</script>");
            j.RecordEvent(new JournalEvent("commit", now - 900, "milo", null));
            j.RecordEvent(new JournalEvent("branch", now - 800, "milo", "feature/pocket"));
            j.RecordEvent(new JournalEvent("meeting", now - 700, "milo", "SECRET-MEETING-TITLE board review"));
            j.RecordEvent(new JournalEvent("shift", now - 650, "milo", "claude approval") { Session = "abcd1234" });
            return j;
        }

        static List<AgentSession> Sessions(long now)
        {
            return new List<AgentSession>
            {
                new AgentSession { Key = "claude:abcd1234", Source = "claude", Session = "abcd1234", Project = "milo", State = "attention",
                                   NeedsApproval = true, ApprovalTool = "Bash", LastPrompt = "SECRET-PROMPT fix the bug", Cwd = @"C:\SECRET-PATH\milo",
                                   StartedUtc = now - 600, LastUtc = now - 30, ToolCalls = 3, Prompts = 1 },
                new AgentSession { Key = "codex:z", Source = "codex", Session = "z", Project = "site", State = "working", LastTool = "shell",
                                   StartedUtc = now - 300, LastUtc = now - 5 }
            };
        }

        [Test]
        static void Page_ShowsStatusShiftRecapJournal_NeverTitlesPromptsPaths_Escapes()
        {
            string dir = TempDir();
            long now = Journal.NowUnix();
            var j = SeededJournal(dir, now);
            try
            {
                var S = new Settings { SendWindowTitles = true };   // even then: the page is rule-based and never shows a title
                var inp = new PocketInputs { Journal = j, Settings = S, Sessions = Sessions(now),
                                             Status = new PocketStatus { Mood = PocketPage.Mood("idle", false, true), Focusing = true, FocusLeftSeconds = 600, FocusPlannedMin = 25 } };
                var m = PocketPage.Build(inp, now, TimeZoneInfo.Local);
                Assert.False(m.Private, "not private");
                Assert.Equal("Focusing with you", m.Mood, "mood");
                Assert.Equal("Focusing: 10 min left of 25", m.Focus, "focus");
                Assert.Equal(1, m.Approvals, "one needs approval");
                Assert.Equal(5, m.Recap.Length, "five recap lines (rule-based)");
                Assert.True(m.Journal.Count > 0, "journal tail");
                string html = PocketPage.Html(m);
                Assert.True(html.Contains("milo · Claude Code") && html.Contains("Needs your approval for Bash"), "the shift panel");
                Assert.True(html.Contains("view only"), "says approvals happen on the PC");
                Assert.True(html.Contains("Code · milo") && html.Contains("feature/pocket") && html.Contains("Claude Code needed approval"), "journal tail");
                foreach (var secret in new[] { "SECRET-WINDOW-TITLE", "SECRET-TAB", "SECRET-MEETING-TITLE", "SECRET-PROMPT", "SECRET-PATH" })
                    Assert.False(html.Contains(secret), "never on the page: " + secret);
                Assert.False(html.Contains("<script>"), "no raw markup from the journal");
                Assert.True(html.Contains("x&lt;script&gt;"), "escaped");
                Assert.False(html.Contains("http://") || html.Contains("https://"), "no external assets");
                Assert.True(html.Contains("href=\"/style.css\""), "the stylesheet comes from Milo itself");

                S.Journal = false;
                var off = PocketPage.Build(inp, now, TimeZoneInfo.Local);
                Assert.Equal(0, off.Journal.Count, "journal switched off: no tail");
                Assert.Equal("The journal is switched off.", off.JournalNote, "says so");
                S.Journal = true;

                j.Forget(0, long.MaxValue);
                var gone = PocketPage.Html(PocketPage.Build(inp, now, TimeZoneInfo.Local));
                Assert.False(gone.Contains("Code · milo") || gone.Contains("feature/pocket"), "/forget: read live, so it's gone from the page");
            }
            finally { j.Dispose(); Delete(dir); }
        }

        [Test]
        static void Page_PrivateMode_ShowsOnlyPrivate()
        {
            string dir = TempDir();
            long now = Journal.NowUnix();
            var j = SeededJournal(dir, now);
            try
            {
                var S = new Settings { JournalPrivate = true };
                var m = PocketPage.Build(new PocketInputs { Journal = j, Settings = S, Sessions = Sessions(now), Status = new PocketStatus { Mood = "Hanging out" } }, now, TimeZoneInfo.Local);
                Assert.True(m.Private, "private");
                Assert.True(m.Sessions.Count == 0 && m.Journal.Count == 0 && m.Recap.Length == 0 && m.Mood == null, "nothing was read");
                string html = PocketPage.Html(m);
                Assert.True(html.Contains(">private<"), "says private");
                foreach (var w in new[] { "milo", "Claude", "Journal", "Today", "Focus", "Hanging", "Unpair" }) Assert.False(html.Contains(w), "no data: " + w);

                S.JournalPrivateUntilUtc = now - 1;   // a timed /private that ran out
                Assert.False(PocketPage.Build(new PocketInputs { Journal = j, Settings = S }, now, TimeZoneInfo.Local).Private, "over: data again");
            }
            finally { j.Dispose(); Delete(dir); }
        }

        // ------------------------------------------------------------------ end to end over a real socket
        static int FreePort()
        {
            var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            probe.Start(); int port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
            return port;
        }

        /// <summary>One raw HTTP exchange; returns the whole response ("" if the server hung up without one).</summary>
        static string Raw(int port, string request)
        {
            using (var c = new System.Net.Sockets.TcpClient("127.0.0.1", port))
            {
                c.ReceiveTimeout = 5000;
                var ns = c.GetStream();
                var b = Encoding.UTF8.GetBytes(request);
                try { ns.Write(b, 0, b.Length); } catch (IOException) { return ""; }
                var ms = new MemoryStream(); var buf = new byte[4096];
                try { int n; while ((n = ns.Read(buf, 0, buf.Length)) > 0) ms.Write(buf, 0, n); }
                catch (IOException) { }
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        static string Get(int port, string path, string cookie, string host = null)
        {
            return Raw(port, "GET " + path + " HTTP/1.1\r\nHost: " + (host ?? "127.0.0.1:" + port) + "\r\n" + (cookie != null ? "Cookie: " + PocketTokens.CookieName + "=" + cookie + "\r\n" : "") + "\r\n");
        }

        static string Post(int port, string path, string body, string cookie, string origin = null)
        {
            return Raw(port, "POST " + path + " HTTP/1.1\r\nHost: 127.0.0.1:" + port + "\r\nContent-Type: application/x-www-form-urlencoded\r\nContent-Length: " + body.Length + "\r\n" +
                             (cookie != null ? "Cookie: " + PocketTokens.CookieName + "=" + cookie + "\r\n" : "") + (origin != null ? "Origin: " + origin + "\r\n" : "") + "\r\n" + body);
        }

        static string Status(string response) { int i = response.IndexOf("\r\n"); return i > 0 ? response.Substring(0, i) : response; }

        [Test]
        static void EndToEnd_PairThenRead_OverRealHttp_OnATestPort()
        {
            string dir = TempDir(), tokenFile = Path.Combine(dir, "pocket-phones.json");
            long now = Journal.NowUnix();
            var j = SeededJournal(dir, now);
            int port = FreePort();
            var S = new Settings { PocketPort = port };
            int saves = 0;
            long skew = 0;   // moves the server's clock past the pairing rate limit (5 tries a minute from one address) between pairings
            var host = new PocketHost(S, delegate { return new PocketInputs { Journal = j, Settings = S, Sessions = Sessions(Journal.NowUnix()), Status = new PocketStatus { Mood = "Hanging out" } }; },
                                      tokenFile, IPAddress.Loopback, delegate { return Journal.NowUnix() + skew; });
            Func<string, string> cmd = delegate (string line)
            {
                return Commands.Run(line, new CommandContext { Settings = S, Save = delegate { saves++; }, NowLocal = DateTime.Now, Pocket = host });
            };
            try
            {
                Assert.True(Commands.HelpText().Contains("/pocket"), "listed in /help");
                Assert.True(Commands.Run("/pocket on", new CommandContext { Settings = S, NowLocal = DateTime.Now }).Contains("isn't available"), "no host (Terminal Milo): not available");
                Assert.False(S.Pocket, "off by default");
                Assert.True(cmd("/pocket").Contains("is off"), "status: off");
                Assert.True(cmd("/pocket pair").Contains("/pocket on first"), "no code while off");
                string on = cmd("/pocket on");
                Assert.True(on.Contains("is on") && on.Contains("http://127.0.0.1:" + port + "/") && on.Contains("Firewall"), "on, with the URL: " + on);
                Assert.True(S.Pocket && saves == 1 && host.Running, "the setting is saved");

                string first = Get(port, "/", null);
                Assert.Equal("HTTP/1.1 200 OK", Status(first), "the pairing page");
                Assert.True(first.Contains("Pair this phone"), "a pairing form");
                Assert.True(first.Contains("Cache-Control: no-store") && first.Contains("Content-Security-Policy: default-src 'self'") &&
                            first.Contains("X-Content-Type-Options: nosniff") && first.Contains("X-Frame-Options: DENY") && first.Contains("Connection: close"), "strict headers");
                Assert.False(first.Contains("Claude Code") || first.Contains("feature/pocket"), "no data before pairing");

                Assert.True(Status(Post(port, "/pair", "code=123456", null)).Contains("403") , "no code yet");
                string pair = cmd("/pocket pair");
                var mc = Regex.Match(pair, @"\b(\d{6})\b");
                Assert.True(mc.Success && pair.Contains("5 min"), "shows a 6-digit code and how long it lasts: " + pair);
                string code = mc.Groups[1].Value, wrong = code == "000000" ? "111111" : "000000";
                Assert.True(cmd("/pocket status").Contains("code is waiting"), "status mentions the waiting code");

                string bad = Post(port, "/pair", "code=" + wrong, null);
                Assert.True(Status(bad).Contains("403") && bad.Contains("didn&#39;t match"), "a wrong code");
                Assert.True(Status(Post(port, "/pair", "code=" + code, null, "http://evil.example")).Contains("403"), "a post from another site is refused");
                Assert.True(Status(Raw(port, "POST /pair HTTP/1.1\r\nHost: 127.0.0.1:" + port + "\r\nContent-Type: text/plain\r\nContent-Length: 11\r\n\r\ncode=" + code)).Contains("415"), "only a form");

                string ok = Post(port, "/pair", "code=" + code, null, "http://127.0.0.1:" + port);
                Assert.Equal("HTTP/1.1 303 See Other", Status(ok), "paired: back to the page");
                var mt = Regex.Match(ok, "Set-Cookie: " + PocketTokens.CookieName + "=([0-9a-f]{64}); Path=/; Max-Age=\\d+; HttpOnly; SameSite=Strict");
                Assert.True(mt.Success, "an HttpOnly, SameSite=Strict cookie");
                string token = mt.Groups[1].Value;
                Assert.False(File.ReadAllText(tokenFile).Contains(token), "only the hash is on disk");
                Assert.True(Status(Post(port, "/pair", "code=" + code, null)).Contains("403"), "the code works once");

                string page = Get(port, "/", token);
                Assert.Equal("HTTP/1.1 200 OK", Status(page), "the page");
                Assert.True(page.Contains("milo · Claude Code") && page.Contains("Needs your approval") && page.Contains("Code · milo") && page.Contains("Today"), "status, shift, recap, journal");
                foreach (var secret in new[] { "SECRET-WINDOW-TITLE", "SECRET-MEETING-TITLE", "SECRET-PROMPT", "SECRET-PATH" }) Assert.False(page.Contains(secret), "not on the wire: " + secret);
                Assert.True(Get(port, "/style.css", null).Contains("Content-Type: text/css"), "the stylesheet");
                Assert.True(Status(Get(port, "/", token, "evil.example:" + port)).Contains("403"), "DNS rebinding (a foreign Host) is refused");
                Assert.True(Get(port, "/", new string('a', 64)).Contains("Pair this phone"), "a wrong cookie gets the pairing page");
                foreach (var path in new[] { "/cli", "/hook", "/sessions", "/health", "/events" })
                    Assert.True(Status(Get(port, path, token)).Contains("404"), "none of the bridge's endpoints: " + path);
                Assert.True(Status(Raw(port, "POST /cli HTTP/1.1\r\nHost: 127.0.0.1:" + port + "\r\nContent-Type: application/json\r\nContent-Length: 2\r\n\r\n{}")).Contains("404"), "POST /cli neither");
                Assert.True(Status(Raw(port, "DELETE / HTTP/1.1\r\nHost: 127.0.0.1:" + port + "\r\n\r\n")).Contains("405"), "other methods");

                S.JournalPrivate = true;
                string priv = Get(port, "/", token);
                Assert.True(priv.Contains(">private<") && !priv.Contains("Claude Code") && !priv.Contains("milo ·"), "/private: only \"private\"");
                S.JournalPrivate = false;

                j.Forget(0, long.MaxValue);
                Assert.False(Get(port, "/", token).Contains("Code · milo"), "/forget: gone from the page right away");

                Assert.Equal("HTTP/1.1 303 See Other", Status(Post(port, "/unpair", "", token)), "unpair this phone");
                Assert.True(Get(port, "/", token).Contains("Pair this phone"), "that cookie no longer works");

                skew += PocketPairing.WindowSeconds + 1;
                cmd("/pocket pair");
                string code2 = Regex.Match(cmd("/pocket pair"), @"\b(\d{6})\b").Groups[1].Value;
                string token2 = Regex.Match(Post(port, "/pair", "code=" + code2, null), PocketTokens.CookieName + "=([0-9a-f]{64})").Groups[1].Value;
                Assert.True(Get(port, "/", token2).Contains("Claude Code"), "paired again");
                Assert.True(cmd("/pocket forget").Contains("Unpaired 1 phone"), "/pocket forget");
                Assert.True(Get(port, "/", token2).Contains("Pair this phone"), "forgotten");

                skew += PocketPairing.WindowSeconds + 1;
                string code3 = Regex.Match(cmd("/pocket pair"), @"\b(\d{6})\b").Groups[1].Value;
                string token3 = Regex.Match(Post(port, "/pair", "code=" + code3, null), PocketTokens.CookieName + "=([0-9a-f]{64})").Groups[1].Value;
                string offReply = cmd("/pocket off");
                Assert.True(offReply.Contains("is off") && offReply.Contains("Unpaired 1 phone"), "/pocket off stops and unpairs: " + offReply);
                Assert.False(S.Pocket || host.Running, "off, saved");
                Assert.False(new PocketTokens(tokenFile).IsValid(token3, Journal.NowUnix()), "no phone left on disk");
                bool refused = false;
                try { Get(port, "/", token3); } catch (System.Net.Sockets.SocketException) { refused = true; }
                Assert.True(refused, "nothing listens any more");
            }
            finally { host.Stop(); j.Dispose(); Delete(dir); }
        }

        [Test]
        static void EndToEnd_PeerOutsideTheLan_IsClosedWithoutAReply()
        {
            string dir = TempDir();
            var S = new Settings { PocketPort = FreePort() };
            // the filter is the real one in Milo; here it pretends 127.0.0.1 is a stranger from the internet
            var host = new PocketHost(S, null, Path.Combine(dir, "pocket-phones.json"), IPAddress.Loopback, null, delegate (IPAddress a) { return false; });
            try
            {
                Assert.Equal(null, host.Start(), "listening");
                string r = Get(host.Port, "/", null);
                Assert.Equal("", r, "hung up before reading or answering anything");
            }
            finally { host.Stop(); Delete(dir); }
        }

        [Test]
        static void PortTaken_IsReported_SettingStaysOff()
        {
            string dir = TempDir();
            var squat = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
            squat.Start();
            try
            {
                var S = new Settings { PocketPort = ((IPEndPoint)squat.LocalEndpoint).Port };
                var host = new PocketHost(S, null, Path.Combine(dir, "pocket-phones.json"), IPAddress.Loopback);
                string r = Commands.Run("/pocket on", new CommandContext { Settings = S, NowLocal = DateTime.Now, Pocket = host });
                Assert.True(r.Contains("couldn't start"), "reported: " + r);
                Assert.False(S.Pocket || host.Running, "stays off");
                Assert.Equal(4318, new Settings().PocketPort, "default port, not the bridge's");
                Assert.False(new Settings().Pocket, "off by default");
            }
            finally { squat.Stop(); Delete(dir); }
        }
    }
}
