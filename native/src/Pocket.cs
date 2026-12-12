// Pocket.cs — Pocket Milo: a small read-only page for a phone on your home network. OFF by default: /pocket on.
//   phone (same Wi-Fi) ──(plain HTTP, GET http://<this PC>:4318/)──▶ Milo
// What the page shows: Milo's mood and focus, the agent shift panel (view only: no prompts, no paths), today's recap
// (the rule-based one: never an AI call), and the journal tail (app + project names, never window titles, never meeting
// titles). Everything is read live from the journal on each request, so /forget is respected; while /private is on the
// page says only "private".
//
// Safety, in the order a request meets it:
//   1. A separate TcpListener on its own port (PocketPort, default 4318). The bridge (127.0.0.1:4317, hooks, /cli) is never
//      reachable from here: this server has no route to it. TcpListener, not HttpListener: HttpListener on a non-loopback
//      address needs a `netsh http add urlacl` (a system change Milo never makes by itself).
//   2. The peer address: only loopback, 10/8, 172.16/12, 192.168/16, 169.254/16, IPv6 ULA (fc00::/7) and link-local
//      (fe80::/10). Anything else is closed before a byte is read, even if a port forward lets it reach the port.
//   3. Bounded parsing: 4 KB head, 40 header lines, 512-byte body (only the pairing form has one), no chunked bodies,
//      10 s to send the whole request, at most 16 connections at once, one request per connection.
//   4. Host must be an IP literal, localhost or this PC's name (DNS rebinding); a POST with a foreign Origin is refused.
//   5. Auth: /pocket pair shows a 6-digit code on the PC; it works once, for 5 minutes, and is burned after 5 wrong guesses.
//      Guesses are rate-limited per address and overall. The phone gets a 256-bit random token as an HttpOnly, SameSite=Strict
//      cookie; only its SHA-256 is stored (%LOCALAPPDATA%\Milo\pocket-phones.json), for 30 days. /pocket forget (or off) unpairs.
//   6. Every reply: Cache-Control no-store, CSP default-src 'self' (the page has no script at all, the CSS is /style.css),
//      nosniff, no framing, no referrer to other sites (Referrer-Policy same-origin, not no-referrer: with no-referrer
//      browsers send "Origin: null" on our own form posts). Nothing from a CDN or any other host.
// v0 is plain HTTP: someone on the same Wi-Fi who can sniff traffic could read the page and copy the cookie. Home network only.
// Windows Firewall may ask once, when Milo first listens, whether Milo may use private networks. Milo adds no firewall rule.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace Milo
{
    // ====================================================================== who may connect
    public static class PocketNet
    {
        /// <summary>Loopback and private / link-local LAN ranges only (IPv4-mapped IPv6 is judged as the IPv4 inside).</summary>
        public static bool IsAllowed(IPAddress a)
        {
            if (a == null) return false;
            if (a.AddressFamily == AddressFamily.InterNetworkV6 && a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
            var b = a.GetAddressBytes();
            if (a.AddressFamily == AddressFamily.InterNetwork && b.Length == 4)
            {
                if (b[0] == 127) return true;                                // loopback
                if (b[0] == 10) return true;                                 // 10/8
                if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;    // 172.16/12
                if (b[0] == 192 && b[1] == 168) return true;                 // 192.168/16
                if (b[0] == 169 && b[1] == 254) return true;                 // 169.254/16 link-local
                return false;                                                // incl. 100.64/10 (carrier NAT), 0.0.0.0, broadcast
            }
            if (a.AddressFamily == AddressFamily.InterNetworkV6 && b.Length == 16)
            {
                bool loop = b[15] == 1;
                for (int i = 0; i < 15 && loop; i++) loop = b[i] == 0;
                if (loop) return true;                                       // ::1
                if ((b[0] & 0xFE) == 0xFC) return true;                      // fc00::/7 unique local
                if (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) return true;      // fe80::/10 link-local
                return false;                                                // global, 6to4, NAT64, ... even if they embed a private IPv4
            }
            return false;
        }

        /// <summary>"http://192.168.1.5:4318/" for each private IPv4 address of a network adapter that is up (best effort).</summary>
        public static List<string> LanUrls(int port)
        {
            var urls = new List<string>();
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback || nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    foreach (var u in nic.GetIPProperties().UnicastAddresses)
                    {
                        var a = u.Address;
                        if (a.AddressFamily != AddressFamily.InterNetwork || !IsAllowed(a)) continue;
                        var b = a.GetAddressBytes();
                        if (b[0] == 127 || (b[0] == 169 && b[1] == 254)) continue;   // a phone can't use these
                        string url = "http://" + a + ":" + port + "/";
                        if (!urls.Contains(url)) urls.Add(url);
                    }
                }
            }
            catch { /* no adapters to list: the reply says to use this PC's address */ }
            return urls;
        }
    }

    // ====================================================================== pairing codes
    public enum PairResult { Ok, NoCode, Expired, Wrong, Burned, Malformed, RateLimited }

    /// <summary>One 6-digit code at a time: single use, 5 minutes, burned after 5 wrong guesses; guesses are rate-limited. Thread-safe.</summary>
    public sealed class PocketPairing
    {
        public const int CodeDigits = 6;
        public const long CodeLifetimeSeconds = 300;
        public const int MaxWrongPerCode = 5;
        public const long WindowSeconds = 60;
        public const int MaxAttemptsPerAddress = 5;     // per WindowSeconds, per peer address
        public const int MaxAttemptsOverall = 20;       // per WindowSeconds, all addresses together
        const int MaxTrackedAddresses = 256;

        readonly object gate = new object();
        string code; long expiresUtc; int wrong;
        readonly Dictionary<string, List<long>> byAddress = new Dictionary<string, List<long>>(StringComparer.Ordinal);
        readonly List<long> overall = new List<long>();

        /// <summary>A fresh code (any older one stops working).</summary>
        public string NewCode(long nowUtc)
        {
            lock (gate)
            {
                code = RandomDigits(CodeDigits); expiresUtc = nowUtc + CodeLifetimeSeconds; wrong = 0;
                return code;
            }
        }

        public void Cancel() { lock (gate) { code = null; expiresUtc = 0; wrong = 0; } }

        /// <summary>A code is waiting to be entered (not used, expired or burned).</summary>
        public bool HasCode(long nowUtc) { lock (gate) return code != null && nowUtc < expiresUtc; }

        public long ExpiresUtc { get { lock (gate) return code != null ? expiresUtc : 0; } }

        public PairResult Redeem(string attempt, string address, long nowUtc)
        {
            lock (gate)
            {
                string who = address ?? "?";
                Prune(nowUtc);
                List<long> mine;
                byAddress.TryGetValue(who, out mine);
                if (overall.Count >= MaxAttemptsOverall || (mine != null && mine.Count >= MaxAttemptsPerAddress)) return PairResult.RateLimited;
                if (mine == null)
                {
                    if (byAddress.Count >= MaxTrackedAddresses) return PairResult.RateLimited;   // a flood of addresses: stop listening to guesses
                    mine = new List<long>(); byAddress[who] = mine;
                }
                mine.Add(nowUtc); overall.Add(nowUtc);

                string a = Normalize(attempt);
                if (a == null) return PairResult.Malformed;
                if (code == null) return PairResult.NoCode;
                if (nowUtc >= expiresUtc) { code = null; return PairResult.Expired; }
                if (!Bridge.SameSecret(a, code))
                {
                    if (++wrong >= MaxWrongPerCode) { code = null; return PairResult.Burned; }
                    return PairResult.Wrong;
                }
                code = null; wrong = 0;   // single use
                return PairResult.Ok;
            }
        }

        void Prune(long nowUtc)
        {
            long cut = nowUtc - WindowSeconds;
            overall.RemoveAll(t => t <= cut);
            foreach (var k in byAddress.Keys.ToList())
            {
                var l = byAddress[k];
                l.RemoveAll(t => t <= cut);
                if (l.Count == 0) byAddress.Remove(k);
            }
        }

        /// <summary>"123 456" / "123-456" → "123456"; anything that isn't exactly 6 digits → null.</summary>
        public static string Normalize(string s)
        {
            if (s == null || s.Length > 32) return null;
            var sb = new StringBuilder(CodeDigits);
            foreach (char c in s)
            {
                if (c == ' ' || c == '-') continue;
                if (c < '0' || c > '9') return null;
                sb.Append(c);
            }
            return sb.Length == CodeDigits ? sb.ToString() : null;
        }

        internal static string RandomDigits(int n)   // also Cowork.cs's pairing codes
        {
            // uniform: reject the top sliver of uint values that would bias "% 10^n"
            uint range = 1; for (int i = 0; i < n; i++) range *= 10;
            uint limit = uint.MaxValue - (uint.MaxValue % range);
            var b = new byte[4];
            using (var rng = new RNGCryptoServiceProvider())
                while (true)
                {
                    rng.GetBytes(b);
                    uint v = BitConverter.ToUInt32(b, 0);
                    if (v < limit) return (v % range).ToString("D" + n, CultureInfo.InvariantCulture);
                }
        }
    }

    // ====================================================================== paired phones (only hashes are stored)
    public sealed class PocketPhone
    {
        public string Hash { get; set; }        // SHA-256 of the cookie token, lowercase hex
        public long CreatedUtc { get; set; }
    }

    public sealed class PocketTokens
    {
        public const string CookieName = "milo_pocket";
        public const long LifetimeSeconds = 30L * 86400;   // a phone pairs again after 30 days
        public const int MaxPhones = 8;                    // pairing a 9th drops the oldest
        public static string DefaultPath { get { return Path.Combine(Journal.DefaultFolder, "pocket-phones.json"); } }

        readonly object gate = new object();
        readonly string path;
        List<PocketPhone> phones = new List<PocketPhone>();

        public PocketTokens(string path)
        {
            this.path = path;
            try
            {
                if (path != null && File.Exists(path))
                {
                    var l = new JavaScriptSerializer().Deserialize<List<PocketPhone>>(File.ReadAllText(path, Encoding.UTF8));
                    if (l != null) phones = l.Where(p => p != null && IsHex(p.Hash, 64)).Take(MaxPhones).ToList();
                }
            }
            catch { phones = new List<PocketPhone>(); }   // corrupt file: no phone is paired (fails closed)
        }

        /// <summary>A new phone: returns the raw token (it goes into the cookie and is never stored or logged).</summary>
        public string Issue(long nowUtc)
        {
            var b = new byte[32];
            using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(b);
            string token = BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();
            lock (gate)
            {
                phones.RemoveAll(p => Expired(p, nowUtc));
                phones.Add(new PocketPhone { Hash = Hash(token), CreatedUtc = nowUtc });
                while (phones.Count > MaxPhones) phones.RemoveAt(0);
                Save();
            }
            return token;
        }

        public bool IsValid(string token, long nowUtc)
        {
            if (!WellFormed(token)) return false;
            string h = Hash(token);
            bool ok = false;
            lock (gate)
                foreach (var p in phones) if (Bridge.SameSecret(p.Hash, h) && !Expired(p, nowUtc)) ok = true;   // no early exit
            return ok;
        }

        public bool Revoke(string token)
        {
            if (!WellFormed(token)) return false;
            string h = Hash(token);
            lock (gate)
            {
                int n = phones.RemoveAll(p => Bridge.SameSecret(p.Hash, h));
                if (n > 0) Save();
                return n > 0;
            }
        }

        /// <summary>Unpairs every phone. Returns how many were paired (and not expired).</summary>
        public int RevokeAll(long nowUtc)
        {
            lock (gate)
            {
                int n = phones.Count(p => !Expired(p, nowUtc));
                phones.Clear();
                Save();
                return n;
            }
        }

        public int Count(long nowUtc) { lock (gate) return phones.Count(p => !Expired(p, nowUtc)); }

        static bool Expired(PocketPhone p, long nowUtc) { return nowUtc - p.CreatedUtc >= LifetimeSeconds || p.CreatedUtc > nowUtc + 86400; }

        void Save()
        {
            if (path == null) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, new JavaScriptSerializer().Serialize(phones), new UTF8Encoding(false));
            }
            catch { /* the pairing still works until Milo restarts */ }
        }

        public static string Hash(string token)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.ASCII.GetBytes(token ?? ""))).Replace("-", "").ToLowerInvariant();
        }

        public static bool WellFormed(string token) { return IsHex(token, 64); }

        static bool IsHex(string s, int len)
        {
            if (s == null || s.Length != len) return false;
            foreach (char c in s) if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            return true;
        }

        /// <summary>The value of our cookie in a Cookie header ("a=1; milo_pocket=…"), or null.</summary>
        public static string FromCookieHeader(string header)
        {
            if (string.IsNullOrEmpty(header) || header.Length > 4096) return null;
            foreach (var part in header.Split(';'))
            {
                int eq = part.IndexOf('=');
                if (eq <= 0) continue;
                if (part.Substring(0, eq).Trim() == CookieName)
                {
                    string v = part.Substring(eq + 1).Trim();
                    if (WellFormed(v)) return v;
                }
            }
            return null;
        }
    }

    // ====================================================================== one HTTP request, with hard limits
    public sealed class PocketRequest
    {
        public string Method, Target, Path;
        public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public byte[] Body = new byte[0];
        public string Error;    // null = a good request; "close" = hang up without a reply; else the status line to refuse with
        public string Header(string name) { string v; return Headers.TryGetValue(name, out v) ? v : null; }
    }

    public static class PocketHttp
    {
        public const int MaxHead = 4096, MaxHeaderLines = 40, MaxTarget = 512, MaxBody = 512;
        public const int ReadTimeoutMs = 5000, DeadlineMs = 10000;
        static readonly string[] Single = { "Host", "Content-Length", "Transfer-Encoding", "Cookie", "Origin", "Content-Type" };
        static readonly Encoding Latin1 = Encoding.GetEncoding(28591);

        /// <summary>Reads one request. Never reads more than MaxHead + MaxBody bytes, and gives up after deadlineMs.</summary>
        public static PocketRequest Read(Stream s, int deadlineMs)
        {
            var r = new PocketRequest();
            var sw = Stopwatch.StartNew();
            var buf = new byte[MaxHead + MaxBody];
            int have = 0, headEnd = -1;
            try
            {
                while (headEnd < 0)
                {
                    if (sw.ElapsedMilliseconds > deadlineMs) { r.Error = "408 Request Timeout"; return r; }
                    if (have >= MaxHead) { r.Error = "431 Request Header Fields Too Large"; return r; }
                    int n = s.Read(buf, have, MaxHead - have);
                    if (n <= 0) { r.Error = have == 0 ? "close" : "400 Bad Request"; return r; }
                    int from = Math.Max(0, have - 3);
                    have += n;
                    for (int i = from; i + 3 < have; i++)
                        if (buf[i] == 13 && buf[i + 1] == 10 && buf[i + 2] == 13 && buf[i + 3] == 10) { headEnd = i; break; }
                }
            }
            catch (IOException) { r.Error = "408 Request Timeout"; return r; }   // the socket's ReceiveTimeout ran out
            catch (ObjectDisposedException) { r.Error = "close"; return r; }

            r.Error = ParseHead(Latin1.GetString(buf, 0, headEnd), r);
            if (r.Error != null) return r;

            int len = 0;
            string cl = r.Header("Content-Length");
            if (r.Header("Transfer-Encoding") != null) { r.Error = "411 Length Required"; return r; }   // no chunked bodies, ever
            if (cl != null && !ParseLength(cl, out len)) { r.Error = "400 Bad Request"; return r; }
            if (r.Method == "POST" && cl == null) { r.Error = "411 Length Required"; return r; }
            if (r.Method != "POST" && len != 0) { r.Error = "400 Bad Request"; return r; }
            if (len > MaxBody) { r.Error = "413 Payload Too Large"; return r; }

            int start = headEnd + 4, already = have - start;
            if (already > len) { r.Error = "400 Bad Request"; return r; }   // a second request pipelined behind this one: refused
            var body = new byte[len];
            Buffer.BlockCopy(buf, start, body, 0, already);
            int off = already;
            try
            {
                while (off < len)
                {
                    if (sw.ElapsedMilliseconds > deadlineMs) { r.Error = "408 Request Timeout"; return r; }
                    int n = s.Read(body, off, len - off);
                    if (n <= 0) { r.Error = "400 Bad Request"; return r; }
                    off += n;
                }
            }
            catch (IOException) { r.Error = "408 Request Timeout"; return r; }
            catch (ObjectDisposedException) { r.Error = "close"; return r; }
            r.Body = body;
            return r;
        }

        static bool ParseLength(string v, out int len)
        {
            len = 0;
            if (v.Length == 0 || v.Length > 6) return false;
            foreach (char c in v) if (c < '0' || c > '9') return false;
            len = int.Parse(v, CultureInfo.InvariantCulture);
            return true;
        }

        /// <summary>The request line and headers; returns the refusal status or null.</summary>
        static string ParseHead(string head, PocketRequest r)
        {
            var lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
            foreach (var l in lines) if (l.IndexOf('\n') >= 0 || l.IndexOf('\r') >= 0 || l.IndexOf('\0') >= 0) return "400 Bad Request";
            var req = lines[0].Split(' ');
            if (req.Length != 3 || (req[2] != "HTTP/1.1" && req[2] != "HTTP/1.0")) return "400 Bad Request";
            r.Method = req[0];
            if (r.Method.Length == 0 || r.Method.Length > 10 || r.Method.Any(c => c < 'A' || c > 'Z')) return "400 Bad Request";
            r.Target = req[1];
            if (r.Target.Length > MaxTarget) return "414 URI Too Long";
            if (!r.Target.StartsWith("/") || r.Target.StartsWith("//")) return "400 Bad Request";   // origin-form only
            int q = r.Target.IndexOf('?');
            r.Path = q >= 0 ? r.Target.Substring(0, q) : r.Target;
            if (lines.Length - 1 > MaxHeaderLines) return "431 Request Header Fields Too Large";
            for (int i = 1; i < lines.Length; i++)
            {
                string l = lines[i];
                if (l.Length == 0 || l[0] == ' ' || l[0] == '\t') return "400 Bad Request";   // no obsolete line folding
                int c = l.IndexOf(':');
                if (c <= 0) return "400 Bad Request";
                string name = l.Substring(0, c);
                if (name.Any(ch => ch <= ' ' || ch >= 127 || "()<>@,;:\\\"/[]?={}".IndexOf(ch) >= 0)) return "400 Bad Request";
                string value = l.Substring(c + 1).Trim();
                if (r.Headers.ContainsKey(name))
                {
                    if (Single.Contains(name, StringComparer.OrdinalIgnoreCase)) return "400 Bad Request";   // two Hosts, two lengths: smuggling
                    r.Headers[name] = r.Headers[name] + ", " + value;
                }
                else r.Headers[name] = value;
            }
            if (r.Header("Host") == null && req[2] == "HTTP/1.1") return "400 Bad Request";
            return null;
        }

        /// <summary>
        /// DNS rebinding guard: a web page can point its own domain at this PC, but it can't make the browser send an IP literal
        /// or this PC's own name as Host. Accepted: an IP literal (v4, or [v6]), localhost, this PC's name (+ .local / .lan / .home).
        /// </summary>
        public static bool HostOk(string host, string machineName)
        {
            if (string.IsNullOrEmpty(host) || host.Length > 255) return false;
            string h = host.Trim();
            if (h.StartsWith("["))
            {
                int close = h.IndexOf(']');
                if (close < 0) return false;
                string rest = h.Substring(close + 1);
                if (rest.Length > 0 && !PortOk(rest)) return false;
                IPAddress v6;
                return IPAddress.TryParse(h.Substring(1, close - 1), out v6) && v6.AddressFamily == AddressFamily.InterNetworkV6;
            }
            int colon = h.LastIndexOf(':');
            if (colon >= 0) { if (!PortOk(h.Substring(colon))) return false; h = h.Substring(0, colon); }
            if (h.Length == 0) return false;
            IPAddress v4;
            if (h.All(ch => (ch >= '0' && ch <= '9') || ch == '.'))
                return h.Count(ch => ch == '.') == 3 && IPAddress.TryParse(h, out v4) && v4.AddressFamily == AddressFamily.InterNetwork;
            string name = h.ToLowerInvariant().TrimEnd('.');
            if (name == "localhost") return true;
            string me = (machineName ?? "").ToLowerInvariant();
            if (me.Length == 0) return false;
            return name == me || name == me + ".local" || name == me + ".lan" || name == me + ".home" || name == me + ".home.arpa";
        }

        static bool PortOk(string colonPort)
        {
            if (colonPort.Length < 2 || colonPort.Length > 6 || colonPort[0] != ':') return false;
            for (int i = 1; i < colonPort.Length; i++) if (colonPort[i] < '0' || colonPort[i] > '9') return false;
            return true;
        }

        /// <summary>"code=123+456&x=1" → the value of <paramref name="key"/> (URL-decoded), or null.</summary>
        public static string FormValue(byte[] body, string key)
        {
            if (body == null || body.Length == 0 || body.Length > MaxBody) return null;
            string s;
            try { s = Encoding.ASCII.GetString(body); } catch { return null; }
            foreach (var pair in s.Split('&'))
            {
                int eq = pair.IndexOf('=');
                if (eq <= 0 || pair.Substring(0, eq) != key) continue;
                try { return Uri.UnescapeDataString(pair.Substring(eq + 1).Replace('+', ' ')); }
                catch { return null; }
            }
            return null;
        }
    }

    // ====================================================================== the page (pure)
    /// <summary>What Milo looks like right now (from the UI thread's fields; any slightly stale value is fine).</summary>
    public sealed class PocketStatus
    {
        public string Mood;
        public bool Focusing;
        public long FocusLeftSeconds;
        public int FocusPlannedMin;
    }

    /// <summary>Everything the page reads, handed over per request by Milo (Pet.cs). Any field may be null.</summary>
    public sealed class PocketInputs
    {
        public Journal Journal;
        public Settings Settings;
        public IList<AgentSession> Sessions;
        public IList<RepoInfo> Repos;
        public PocketStatus Status;
    }

    public sealed class PocketSessionRow
    {
        public string Name, Now, Did, Ago;
        public bool NeedsApproval, NeedsYou, Ended;
    }

    public sealed class PocketModel
    {
        public bool Private;
        public long NowUtc;
        public string Mood, Focus, Updated;
        public int Approvals, Running;
        public readonly List<PocketSessionRow> Sessions = new List<PocketSessionRow>();
        public string[] Recap = new string[0];
        public readonly List<string> Journal = new List<string>();
        public string JournalNote;
    }

    public static class PocketPage
    {
        public const int TailEntries = 15, MaxSessions = 12, RefreshSeconds = 30;
        static readonly string[] DetailKinds = { "branch", "claude", "shift" };   // events whose detail is a name or a state: safe to show

        public static string Mood(string claudeState, bool sleeping, bool focusing)
        {
            if (sleeping) return "Napping";
            switch (claudeState)
            {
                case "thinking": return "Watching Claude Code think";
                case "working": return "Watching Claude Code work";
                case "attention": return "Claude Code needs you";
                case "done": return "Claude Code just finished";
                case "error": return "Claude Code hit an error";
            }
            return focusing ? "Focusing with you" : "Hanging out";
        }

        /// <summary>Reads live (journal, tracker) and builds the page. /private: nothing is read at all.</summary>
        public static PocketModel Build(PocketInputs inp, long nowUtc, TimeZoneInfo tz)
        {
            tz = tz ?? TimeZoneInfo.Local;
            inp = inp ?? new PocketInputs();
            var S = inp.Settings ?? new Settings();
            var m = new PocketModel { NowUtc = nowUtc, Updated = Clock(nowUtc, tz) };
            if (S.IsPrivateAt(nowUtc)) { m.Private = true; return m; }

            var st = inp.Status ?? new PocketStatus { Mood = "Hanging out" };
            m.Mood = st.Mood ?? "Hanging out";
            m.Focus = st.Focusing
                ? "Focusing: " + Math.Max(1, (st.FocusLeftSeconds + 59) / 60) + " min left" + (st.FocusPlannedMin > 0 ? " of " + st.FocusPlannedMin : "")
                : "Not in a focus session";

            foreach (var s in (inp.Sessions ?? new AgentSession[0]).Where(x => x != null).Take(MaxSessions))
            {
                var l = ShiftView.Summary(s, false, nowUtc);   // false: never the prompt snippet; paths are never in it
                m.Sessions.Add(new PocketSessionRow
                {
                    Name = ShiftView.Name(s), Now = l[0], Did = l[1], Ago = ShiftView.Ago(s.LastUtc, nowUtc),
                    NeedsApproval = !s.Ended && s.NeedsApproval, NeedsYou = s.NeedsYou, Ended = s.Ended
                });
            }
            m.Approvals = m.Sessions.Count(x => x.NeedsApproval);
            m.Running = m.Sessions.Count(x => !x.Ended);

            try
            {
                var d = RecapCompactor.Gather(inp.Journal, inp.Repos, S, nowUtc, tz);
                m.Recap = RecapCompactor.RuleBased(d);   // rule-based only: the page never calls the AI
            }
            catch { m.Recap = new[] { "The recap isn't available right now." }; }

            if (!S.Journal) m.JournalNote = "The journal is switched off.";
            else if (inp.Journal == null) m.JournalNote = "The journal isn't available right now.";
            else
            {
                try { m.Journal.AddRange(JournalTail(inp.Journal, TailEntries, nowUtc, tz)); }
                catch { m.JournalNote = "The journal isn't available right now."; }
                if (m.JournalNote == null && m.Journal.Count == 0) m.JournalNote = "Nothing in the journal yet.";
            }
            return m;
        }

        /// <summary>The latest spans and events, newest first. Never a window title; meeting titles are left out too.</summary>
        public static List<string> JournalTail(Journal j, int n, long nowUtc, TimeZoneInfo tz)
        {
            var items = new List<KeyValuePair<long, string>>();
            foreach (var s in j.LatestSpans(n))
            {
                string what = (string.IsNullOrEmpty(s.App) ? "?" : s.App) + (string.IsNullOrEmpty(s.Project) ? "" : " · " + s.Project);
                items.Add(new KeyValuePair<long, string>(s.StartUtc, Stamp(s.StartUtc, nowUtc, tz) + "  " + what + " · " + ResumeBuilder.Duration(s.Seconds)));
            }
            foreach (var e in j.LatestEvents(n))
            {
                string detail = DetailKinds.Contains(e.Kind) && !string.IsNullOrEmpty(e.Detail)
                    ? " · " + (e.Kind == "shift" ? ShiftView.JournalPhrase(e.Detail) : e.Detail) : "";
                items.Add(new KeyValuePair<long, string>(e.TsUtc, Stamp(e.TsUtc, nowUtc, tz) + "  " + (e.Kind ?? "?") +
                                                         (string.IsNullOrEmpty(e.Project) ? "" : " · " + e.Project) + detail));
            }
            return items.OrderByDescending(kv => kv.Key).Take(n).Select(kv => kv.Value).ToList();
        }

        static string Stamp(long ts, long nowUtc, TimeZoneInfo tz)
        {
            var t = TimeZoneInfo.ConvertTimeFromUtc(Journal.FromUnix(ts), tz);
            var today = TimeZoneInfo.ConvertTimeFromUtc(Journal.FromUnix(nowUtc), tz).Date;
            return t.ToString(t.Date == today ? "HH:mm" : "MMM d HH:mm", CultureInfo.InvariantCulture);
        }

        static string Clock(long ts, TimeZoneInfo tz) { return TimeZoneInfo.ConvertTimeFromUtc(Journal.FromUnix(ts), tz).ToString("HH:mm", CultureInfo.InvariantCulture); }

        /// <summary>HTML-escapes the five special characters (everything else stays readable UTF-8; the page is UTF-8).</summary>
        public static string H(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length + 16);
            foreach (char c in s)
                switch (c)
                {
                    case '&': sb.Append("&amp;"); break;
                    case '<': sb.Append("&lt;"); break;
                    case '>': sb.Append("&gt;"); break;
                    case '"': sb.Append("&quot;"); break;
                    case '\'': sb.Append("&#39;"); break;
                    default: sb.Append(char.IsControl(c) ? ' ' : c); break;
                }
            return sb.ToString();
        }

        static string Page(string body, bool refresh)
        {
            return "<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\">" +
                   "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">" +
                   (refresh ? "<meta http-equiv=\"refresh\" content=\"" + RefreshSeconds + "\">" : "") +
                   "<meta name=\"referrer\" content=\"same-origin\"><title>Pocket Milo</title>" +
                   "<link rel=\"stylesheet\" href=\"/style.css\"></head><body>" + body + "</body></html>";
        }

        public static string PrivateHtml() { return Page("<main><p class=\"private\">private</p></main>", true); }

        public static string PairHtml(string message)
        {
            return Page("<main><h1>Pocket Milo</h1>" +
                        (message != null ? "<p class=\"msg\">" + H(message) + "</p>" : "") +
                        "<p>On your PC, type <b>/pocket pair</b> in Milo's Ctrl+M bar, then enter the 6-digit code here.</p>" +
                        "<form method=\"post\" action=\"/pair\"><input name=\"code\" inputmode=\"numeric\" autocomplete=\"one-time-code\" " +
                        "maxlength=\"7\" pattern=\"[0-9 ]*\" required placeholder=\"123456\" aria-label=\"pairing code\">" +
                        "<button type=\"submit\">Pair this phone</button></form>" +
                        "<p class=\"small\">Home network only, plain HTTP.</p></main>", false);
        }

        public static string Html(PocketModel m)
        {
            if (m == null || m.Private) return PrivateHtml();
            var sb = new StringBuilder("<main><h1>Milo</h1>");
            sb.Append("<section><h2>Now</h2><p>").Append(H(m.Mood)).Append("</p><p>").Append(H(m.Focus)).Append("</p></section>");

            sb.Append("<section><h2>Agent shift");
            if (m.Approvals > 0) sb.Append(" <span class=\"badge\">").Append(m.Approvals).Append(" need").Append(m.Approvals == 1 ? "s" : "").Append(" approval</span>");
            sb.Append("</h2>");
            if (m.Sessions.Count == 0) sb.Append("<p class=\"small\">No Claude Code or Codex sessions right now.</p>");
            else
            {
                sb.Append("<ul class=\"sessions\">");
                foreach (var s in m.Sessions)
                    sb.Append("<li").Append(s.NeedsYou ? " class=\"needs\"" : s.Ended ? " class=\"ended\"" : "").Append("><b>").Append(H(s.Name))
                      .Append("</b> <span class=\"small\">").Append(H(s.Ago)).Append("</span><br>").Append(H(s.Now))
                      .Append("<br><span class=\"small\">").Append(H(s.Did)).Append("</span></li>");
                sb.Append("</ul>");
                if (m.Approvals > 0) sb.Append("<p class=\"small\">Approve or deny on your PC; this page is view only.</p>");
            }
            sb.Append("</section>");

            sb.Append("<section><h2>Today</h2>");
            foreach (var l in m.Recap ?? new string[0]) sb.Append("<p>").Append(H(l)).Append("</p>");
            sb.Append("</section>");

            sb.Append("<section><h2>Journal</h2>");
            if (m.JournalNote != null) sb.Append("<p class=\"small\">").Append(H(m.JournalNote)).Append("</p>");
            if (m.Journal.Count > 0)
            {
                sb.Append("<ul class=\"tail\">");
                foreach (var l in m.Journal) sb.Append("<li>").Append(H(l)).Append("</li>");
                sb.Append("</ul>");
            }
            sb.Append("</section>");

            sb.Append("<footer><p class=\"small\">Updated ").Append(H(m.Updated)).Append(" · refreshes every ").Append(RefreshSeconds).Append(" s</p>")
              .Append("<form method=\"post\" action=\"/unpair\"><button type=\"submit\" class=\"quiet\">Unpair this phone</button></form></footer></main>");
            return Page(sb.ToString(), true);
        }

        public const string Css =
            "body{margin:0;font:16px/1.45 system-ui,-apple-system,Segoe UI,Roboto,sans-serif;background:#f6f4ef;color:#222}" +
            "main{max-width:560px;margin:0 auto;padding:16px}h1{font-size:1.5em;margin:.2em 0 .6em}" +
            "h2{font-size:1.05em;margin:0 0 .4em}section{background:#fff;border-radius:12px;padding:12px 14px;margin:0 0 12px;box-shadow:0 1px 2px rgba(0,0,0,.08)}" +
            "p{margin:.25em 0}ul{list-style:none;margin:0;padding:0}li{padding:6px 0;border-top:1px solid #eee}li:first-child{border-top:0}" +
            ".small{color:#666;font-size:.88em}.badge{background:#c0392b;color:#fff;border-radius:9px;padding:1px 8px;font-size:.8em}" +
            "li.needs{border-left:4px solid #c0392b;padding-left:8px}li.ended{opacity:.6}.tail li{font-size:.9em;font-variant-numeric:tabular-nums}" +
            ".msg{background:#fdecea;border-radius:8px;padding:8px}.private{font-size:1.4em;text-align:center;margin-top:30vh;color:#666}" +
            "input{font-size:1.6em;letter-spacing:.2em;width:8em;padding:6px;margin:8px 0;display:block}" +
            "button{font-size:1em;padding:10px 16px;border-radius:8px;border:0;background:#2d6cdf;color:#fff}" +
            "button.quiet{background:#ddd;color:#333}footer{margin-top:8px}" +
            "@media (prefers-color-scheme:dark){body{background:#151515;color:#ddd}section{background:#222;box-shadow:none}li{border-color:#333}" +
            ".small{color:#999}button.quiet{background:#333;color:#ddd}.msg{background:#4a1f1a}}";
    }

    // ====================================================================== the server
    public sealed class PocketServer
    {
        public const int MaxConnections = 16;
        public const string Csp = "default-src 'self'; frame-ancestors 'none'; form-action 'self'; base-uri 'none'";

        readonly IPAddress bind;        // null = every interface (IPv6 + IPv4)
        readonly int port;
        readonly Settings S;
        readonly PocketPairing pairing;
        readonly PocketTokens tokens;
        readonly Func<PocketInputs> inputs;
        readonly Func<long> clock;
        readonly Func<IPAddress, bool> allow;
        readonly string machine = Environment.MachineName;
        TcpListener listener;
        volatile bool running;
        int active;

        public PocketServer(int port, IPAddress bind, Settings settings, PocketPairing pairing, PocketTokens tokens,
                            Func<PocketInputs> inputs, Func<long> clock, Func<IPAddress, bool> allow)
        {
            this.port = port; this.bind = bind; S = settings ?? new Settings(); this.pairing = pairing; this.tokens = tokens;
            this.inputs = inputs; this.clock = clock ?? new Func<long>(Journal.NowUnix); this.allow = allow ?? new Func<IPAddress, bool>(PocketNet.IsAllowed);
        }

        public bool Running { get { return running; } }
        public int Port { get { var l = listener; try { return l != null ? ((IPEndPoint)l.LocalEndpoint).Port : port; } catch { return port; } } }

        /// <summary>Binds now (so a taken port is reported right away), then accepts on a background thread. Throws SocketException.</summary>
        public void Start()
        {
            if (running) return;
            TcpListener l = null;
            if (bind == null)
            {
                try
                {
                    l = new TcpListener(IPAddress.IPv6Any, port);
                    l.Server.DualMode = true;                       // IPv4 phones arrive as ::ffff:a.b.c.d, judged as IPv4
                    l.ExclusiveAddressUse = true;                   // no other program can bind this port more specifically and listen in
                    l.Start();
                }
                catch (SocketException e)
                {
                    try { if (l != null) l.Stop(); } catch { }
                    if (e.SocketErrorCode == SocketError.AddressAlreadyInUse || e.SocketErrorCode == SocketError.AccessDenied) throw;
                    l = null;                                       // no IPv6 on this PC: IPv4 only
                }
            }
            if (l == null)
            {
                l = new TcpListener(bind ?? IPAddress.Any, port);
                l.ExclusiveAddressUse = true;
                l.Start();
            }
            listener = l;
            running = true;
            new Thread(Accept) { IsBackground = true, Name = "milo-pocket" }.Start();
        }

        public void Stop()
        {
            running = false;
            try { if (listener != null) listener.Stop(); } catch { }
        }

        void Accept()
        {
            var l = listener;
            while (running)
            {
                TcpClient c;
                try { c = l.AcceptTcpClient(); }
                catch (SocketException) { if (!running) return; Thread.Sleep(200); continue; }
                catch (InvalidOperationException) { return; }   // stopped (incl. ObjectDisposedException)
                IPAddress peer = null;
                try { peer = ((IPEndPoint)c.Client.RemoteEndPoint).Address; } catch { }
                if (!allow(peer)) { Close(c); continue; }            // not from this home network: hang up before reading a byte
                if (Interlocked.Increment(ref active) > MaxConnections) { Interlocked.Decrement(ref active); Close(c); continue; }
                ThreadPool.QueueUserWorkItem(delegate
                {
                    try { Handle(c, peer); }
                    finally { Interlocked.Decrement(ref active); }
                });
            }
        }

        static void Close(TcpClient c) { try { c.Client.LingerState = new LingerOption(true, 0); c.Close(); } catch { } }

        void Handle(TcpClient client, IPAddress peer)
        {
            try
            {
                using (client)
                {
                    client.ReceiveTimeout = PocketHttp.ReadTimeoutMs; client.SendTimeout = PocketHttp.ReadTimeoutMs;
                    var ns = client.GetStream();
                    var req = PocketHttp.Read(ns, PocketHttp.DeadlineMs);
                    if (req.Error == "close") return;
                    var res = req.Error != null ? PocketResponse.Plain(req.Error) : Respond(req, peer);
                    res.WriteTo(ns);
                }
            }
            catch { /* a broken connection must never take Milo down */ }
        }

        /// <summary>The route table. Public for tests; the socket side is in Handle.</summary>
        public PocketResponse Respond(PocketRequest req, IPAddress peer)
        {
            if (!PocketHttp.HostOk(req.Header("Host"), machine)) return PocketResponse.Plain("403 Forbidden");
            long now = clock();
            bool post = req.Method == "POST";
            if (post)
            {
                // a page on another site may not post here (it can't read the reply anyway, but it shouldn't burn codes or unpair you)
                string origin = req.Header("Origin");
                if (origin != null && !string.Equals(origin, "http://" + req.Header("Host"), StringComparison.OrdinalIgnoreCase)) return PocketResponse.Plain("403 Forbidden");
            }

            if (req.Path == "/style.css")
                return req.Method == "GET" ? PocketResponse.Text("200 OK", "text/css; charset=utf-8", PocketPage.Css) : PocketResponse.Plain("405 Method Not Allowed");

            string token = PocketTokens.FromCookieHeader(req.Header("Cookie"));
            bool paired = token != null && tokens.IsValid(token, now);

            if (req.Path == "/")
            {
                if (req.Method != "GET") return PocketResponse.Plain("405 Method Not Allowed");
                if (!paired) return PocketResponse.Html("200 OK", PocketPage.PairHtml(null));
                if (S.IsPrivateAt(now)) return PocketResponse.Html("200 OK", PocketPage.PrivateHtml());   // nothing is read
                PocketInputs inp = null;
                try { inp = inputs != null ? inputs() : null; } catch { inp = null; }
                if (inp == null) inp = new PocketInputs();
                if (inp.Settings == null) inp.Settings = S;
                return PocketResponse.Html("200 OK", PocketPage.Html(PocketPage.Build(inp, now, TimeZoneInfo.Local)));
            }
            if (req.Path == "/pair")
            {
                if (!post) return PocketResponse.Plain("405 Method Not Allowed");
                string ctype = req.Header("Content-Type") ?? "";
                if (!ctype.StartsWith("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase)) return PocketResponse.Plain("415 Unsupported Media Type");
                var r = pairing.Redeem(PocketHttp.FormValue(req.Body, "code"), peer != null ? peer.ToString() : "?", now);
                if (r == PairResult.Ok)
                {
                    string t = tokens.Issue(now);
                    var ok = PocketResponse.Redirect();
                    ok.Extra.Add("Set-Cookie: " + PocketTokens.CookieName + "=" + t + "; Path=/; Max-Age=" + PocketTokens.LifetimeSeconds + "; HttpOnly; SameSite=Strict");
                    return ok;
                }
                return PocketResponse.Html(r == PairResult.RateLimited ? "429 Too Many Requests" : "403 Forbidden", PocketPage.PairHtml(PairMessage(r)));
            }
            if (req.Path == "/unpair")
            {
                if (!post) return PocketResponse.Plain("405 Method Not Allowed");
                if (token != null) tokens.Revoke(token);
                var bye = PocketResponse.Redirect();
                bye.Extra.Add("Set-Cookie: " + PocketTokens.CookieName + "=; Path=/; Max-Age=0; HttpOnly; SameSite=Strict");
                return bye;
            }
            return PocketResponse.Plain("404 Not Found");
        }

        public static string PairMessage(PairResult r)
        {
            switch (r)
            {
                case PairResult.Wrong: return "That code didn't match. Check the code on your PC and try again.";
                case PairResult.Burned: return "Too many wrong tries for that code. Type /pocket pair on your PC for a new one.";
                case PairResult.Expired: return "That code expired. Type /pocket pair on your PC for a new one.";
                case PairResult.NoCode: return "There's no pairing code right now. Type /pocket pair on your PC.";
                case PairResult.Malformed: return "The code is 6 digits.";
                case PairResult.RateLimited: return "Too many tries. Wait a minute, then try again.";
                default: return null;
            }
        }
    }

    public sealed class PocketResponse
    {
        public string Status, ContentType;
        public byte[] Body = new byte[0];
        public readonly List<string> Extra = new List<string>();

        public static PocketResponse Plain(string status) { return Text(status, "text/plain; charset=utf-8", status + "\n"); }
        public static PocketResponse Html(string status, string html) { return Text(status, "text/html; charset=utf-8", html); }
        public static PocketResponse Text(string status, string type, string text)
        {
            return new PocketResponse { Status = status, ContentType = type, Body = Encoding.UTF8.GetBytes(text ?? "") };
        }
        public static PocketResponse Redirect()
        {
            var r = Plain("303 See Other");
            r.Extra.Add("Location: /");
            return r;
        }

        public string HeadText()
        {
            var sb = new StringBuilder("HTTP/1.1 ").Append(Status).Append("\r\n");
            sb.Append("Content-Type: ").Append(ContentType).Append("\r\n");
            sb.Append("Content-Length: ").Append(Body.Length).Append("\r\n");
            sb.Append("Cache-Control: no-store\r\nPragma: no-cache\r\n");
            sb.Append("Content-Security-Policy: ").Append(PocketServer.Csp).Append("\r\n");
            sb.Append("X-Content-Type-Options: nosniff\r\nX-Frame-Options: DENY\r\nReferrer-Policy: same-origin\r\n");
            sb.Append("Cross-Origin-Resource-Policy: same-origin\r\nConnection: close\r\n");
            foreach (var e in Extra) sb.Append(e).Append("\r\n");
            return sb.Append("\r\n").ToString();
        }

        public void WriteTo(Stream s)
        {
            var hb = Encoding.ASCII.GetBytes(HeadText());
            s.Write(hb, 0, hb.Length);
            if (Body.Length > 0) s.Write(Body, 0, Body.Length);
            s.Flush();
        }
    }

    // ====================================================================== /pocket on | off | pair | status | forget
    public sealed class PocketHost
    {
        public const int DefaultPort = 4318;
        readonly object gate = new object();
        readonly Settings S;
        readonly Func<PocketInputs> inputs;
        readonly IPAddress bind;
        readonly Func<long> clock;
        readonly Func<IPAddress, bool> allow;
        public readonly PocketPairing Pairing = new PocketPairing();
        public readonly PocketTokens Tokens;
        PocketServer server;
        string lastError;

        /// <summary>bind = null: every interface (the real thing). Tests pass loopback, a temp token file and their own clock.</summary>
        public PocketHost(Settings settings, Func<PocketInputs> inputs, string tokenPath = null, IPAddress bind = null,
                          Func<long> clock = null, Func<IPAddress, bool> allow = null)
        {
            S = settings ?? new Settings(); this.inputs = inputs; this.bind = bind; this.clock = clock ?? new Func<long>(Journal.NowUnix); this.allow = allow;
            Tokens = new PocketTokens(tokenPath ?? PocketTokens.DefaultPath);
        }

        public bool Running { get { lock (gate) return server != null && server.Running; } }
        public int Port { get { lock (gate) return server != null ? server.Port : S.PocketPort; } }

        /// <summary>Starts listening (null = fine, else why not). Doesn't change settings.</summary>
        public string Start()
        {
            lock (gate)
            {
                if (server != null && server.Running) return null;
                var srv = new PocketServer(S.PocketPort, bind, S, Pairing, Tokens, inputs, clock, allow);
                try { srv.Start(); server = srv; lastError = null; return null; }
                catch (SocketException e)
                {
                    lastError = e.SocketErrorCode == SocketError.AddressAlreadyInUse
                        ? "port " + S.PocketPort + " is already used by another program (set \"PocketPort\" in settings.json to another port, then /pocket on)"
                        : e.SocketErrorCode == SocketError.AccessDenied
                            ? "Windows won't let Milo use port " + S.PocketPort + " (it may be reserved; set \"PocketPort\" in settings.json to another port)"
                            : "couldn't listen on port " + S.PocketPort + " (" + e.SocketErrorCode + ")";
                    return lastError;
                }
            }
        }

        public void Stop()
        {
            lock (gate) { if (server != null) server.Stop(); server = null; }
        }

        string Urls()
        {
            int p = Port;
            var l = bind != null ? new List<string> { "http://" + (bind.AddressFamily == AddressFamily.InterNetworkV6 ? "[" + bind + "]" : bind.ToString()) + ":" + p + "/" }
                                 : PocketNet.LanUrls(p);
            return l.Count > 0 ? string.Join(" or ", l.Take(3).ToArray()) : "http://<this PC's IP address>:" + p + "/ (ipconfig shows it)";
        }

        public string Command(string args, Action save, long nowUtc)
        {
            string a = (args ?? "").Trim().ToLowerInvariant();
            if (a.Length == 0 || a == "status") return Status(nowUtc);
            if (a == "on" || a == "start")
            {
                if (Running) return "Pocket Milo is already on: " + Urls() + ". /pocket pair adds a phone.";
                string err = Start();
                if (err != null) { S.Pocket = false; if (save != null) save(); return "Pocket Milo couldn't start: " + err + "."; }
                S.Pocket = true; if (save != null) save();
                return "Pocket Milo is on: " + Urls() + " (home network only, plain HTTP, view only). /pocket pair adds a phone. " +
                       "If Windows Firewall asks, allow Milo on private networks only. /pocket off stops it and unpairs every phone.";
            }
            if (a == "off" || a == "stop")
            {
                bool was = Running;
                Stop();
                Pairing.Cancel();
                int n = Tokens.RevokeAll(nowUtc);
                S.Pocket = false; if (save != null) save();
                return (was ? "Pocket Milo is off." : "Pocket Milo was already off.") + (n > 0 ? " Unpaired " + Phones(n) + "." : "");
            }
            if (a == "pair")
            {
                if (!Running) return "Pocket Milo is off. /pocket on first, then /pocket pair.";
                string code = Pairing.NewCode(nowUtc);
                return "Pairing code: " + code + " (works once, for " + PocketPairing.CodeLifetimeSeconds / 60 + " min). On your phone, on the same Wi-Fi, open " +
                       Urls() + " and enter it.";
            }
            if (a == "forget" || a == "unpair")
            {
                Pairing.Cancel();
                int n = Tokens.RevokeAll(nowUtc);
                return n == 0 ? "No phone was paired." : "Unpaired " + Phones(n) + ". " + (n == 1 ? "It needs" : "They need") + " a new code (/pocket pair).";
            }
            return "Try /pocket on, /pocket pair, /pocket status, /pocket forget or /pocket off.";
        }

        string Status(long nowUtc)
        {
            int n = Tokens.Count(nowUtc);
            if (!Running)
                return "Pocket Milo is off" + (lastError != null ? " (" + lastError + ")" : "") + ". /pocket on shows your status, agent shift, recap and journal " +
                       "on a phone on your home network (view only, plain HTTP)." + (n > 0 ? " " + Phones(n) + " still paired." : "");
            return "Pocket Milo is on: " + Urls() + ". " + (n == 0 ? "No phone paired yet (/pocket pair)." : Phones(n) + " paired (/pocket forget unpairs).") +
                   (Pairing.HasCode(nowUtc) ? " A pairing code is waiting." : "");
        }

        static string Phones(int n) { return n + (n == 1 ? " phone" : " phones"); }
    }
}
