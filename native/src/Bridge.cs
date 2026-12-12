// Bridge.cs — lets Milo hear Claude Code.
//   Claude Code ──(HTTP hook, POST http://127.0.0.1:4317/hook)──▶ Milo
// A tiny HTTP/1.1 listener on the loopback interface only. It reads a few fields from each hook
// payload and ignores everything else:
//   hook_event_name, tool_name, agent_id  → Milo's mood
//   cwd        → its last folder name (the project) for the journal; the full path stays in memory for /shift's "open folder"
//   session_id → only its first 8 characters, so the journal can tell parallel sessions apart
//   for the agent shift panel (Shift.cs), kept in memory only, never journaled or sent anywhere:
//   the FILE NAME (not the path) of tool_input.file_path, the first 60 characters of a prompt, and whether a
//   Notification is a permission prompt.
// GET /sessions returns the shift panel as JSON (no prompts, no paths); requests with an Origin header are refused.
// POST /cli runs one Terminal Milo command (Cli.cs) and returns its text: never with an Origin header, only application/json,
// only with the per-launch token from %LOCALAPPDATA%\Milo\bridge.token (other Windows accounts share the loopback port).
// If another Milo already owns the port, this one listens to it over Server-Sent Events instead.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace Milo
{
    public class ClaudeEvent
    {
        public string State, Label;
        public string Project, Session;   // last folder of cwd, first 8 chars of session_id (both may be null)
        // for the shift panel (Shift.cs), in memory only:
        public string Hook, Tool, File;   // hook_event_name, tool_name, file name of tool_input's path (never the full path)
        public string Cwd, Prompt;        // full cwd (to open the folder), first 60 chars of the prompt
        public bool Approval;             // PermissionRequest, or a Notification that is a permission prompt
        public ClaudeEvent(string s, string l) { State = s; Label = l; }
    }

    public class Bridge
    {
        public const int Port = 4317;
        const int MaxBody = 1000000;

        /// <summary>Events arrive on a background thread; the UI drains this queue each frame.</summary>
        public readonly ConcurrentQueue<ClaudeEvent> Events = new ConcurrentQueue<ClaudeEvent>();
        public volatile string Status = "starting…";
        public volatile bool HeardFromClaude;
        /// <summary>GET /sessions body (set by Milo; null = 404). Called on a bridge thread, so it must be thread-safe.</summary>
        public volatile Func<string> SessionsJson;
        /// <summary>POST /cli: Terminal Milo's command line → the reply text (set by Milo; null = 404). Runs on a bridge thread.</summary>
        public volatile Func<string, string> CliHandler;

        // POST /cli needs this per-launch secret in X-Milo-Token. It's written to %LOCALAPPDATA%\Milo\bridge.token (only your
        // Windows account can read it), so other accounts on this PC (the loopback port is shared) and web pages can't use it.
        public const string TokenHeader = "X-Milo-Token";
        public const int MaxCliLine = 2000, MaxCliBody = 8192, MaxCliBusy = 4;
        public static string TokenPath { get { return Path.Combine(Journal.DefaultFolder, "bridge.token"); } }
        readonly string token = NewToken();
        readonly int port;              // Port, except in tests
        readonly string tokenFile;      // TokenPath, except in tests
        int cliBusy;

        public Bridge() : this(Port, null) { }

        /// <summary>Tests only: another port and token file, so they never touch the running Milo's.</summary>
        public Bridge(int port, string tokenFile) { this.port = port; this.tokenFile = tokenFile ?? TokenPath; }

        TcpListener listener;
        volatile bool running = true;

        static string NewToken()
        {
            var b = new byte[24];
            using (var rng = new System.Security.Cryptography.RNGCryptoServiceProvider()) rng.GetBytes(b);
            return BitConverter.ToString(b).Replace("-", "").ToLowerInvariant();
        }

        void WriteToken()
        {
            try { Directory.CreateDirectory(Path.GetDirectoryName(tokenFile)); File.WriteAllText(tokenFile, token, new UTF8Encoding(false)); }
            catch { /* the terminal then reads the journal itself */ }
        }

        public void Start()
        {
            var t = new Thread(Run) { IsBackground = true, Name = "milo-bridge" };
            t.Start();
        }

        public void Stop()
        {
            running = false;
            try { if (listener != null) listener.Stop(); } catch { }
            try { if (File.Exists(tokenFile) && File.ReadAllText(tokenFile).Trim() == token) File.Delete(tokenFile); } catch { }
        }

        void Run()
        {
            while (running)
            {
                try
                {
                    listener = new TcpListener(IPAddress.Loopback, port);
                    listener.Start();
                    Status = "listening on 127.0.0.1:" + port;
                    WriteToken();   // only the Milo that owns the port hands out its token
                    while (running)
                    {
                        var client = listener.AcceptTcpClient();
                        ThreadPool.QueueUserWorkItem(delegate { Handle(client); });
                    }
                }
                catch (SocketException)
                {
                    if (!running) return;
                    // port taken (another Milo / the Node bridge): follow it instead, retry owning it later
                    try { listener.Stop(); } catch { }
                    Status = "joined another Milo on port " + port;
                    FollowSse();
                    Thread.Sleep(3000);
                }
                catch (InvalidOperationException)
                {
                    if (!running) return;   // Stop() won the race with AcceptTcpClient (incl. ObjectDisposedException)
                    Thread.Sleep(1000);
                }
            }
        }

        // ------------------------------------------------------------------ HTTP server side
        void Handle(TcpClient client)
        {
            try
            {
                using (client)
                {
                    client.ReceiveTimeout = 3000; client.SendTimeout = 3000;
                    var ns = client.GetStream();
                    string head = ReadHead(ns);
                    if (head == null) return;
                    var lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
                    var req = lines[0].Split(' ');
                    if (req.Length < 2) { Reply(ns, "400 Bad Request", null); return; }
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 1; i < lines.Length; i++)
                    {
                        int c = lines[i].IndexOf(':');
                        if (c > 0) headers[lines[i].Substring(0, c).Trim()] = lines[i].Substring(c + 1).Trim();
                    }
                    // DNS-rebinding guard: a web page could point its own domain at 127.0.0.1. Only accept our own names.
                    string host;
                    headers.TryGetValue("Host", out host);
                    if (host != "127.0.0.1:" + port && host != "localhost:" + port) { Reply(ns, "403 Forbidden", null); return; }

                    if (req[0] == "GET" && req[1] == "/health")
                    {
                        string trace; lock (Recent) trace = string.Join(",", Recent.ConvertAll(x => "\"" + x + "\"").ToArray());
                        Reply(ns, "200 OK", "{\"ok\":true,\"app\":\"milo-native\",\"recent\":[" + trace + "]}");
                        return;
                    }
                    if (req[0] == "GET" && (req[1] == "/sessions" || req[1].StartsWith("/sessions?")))
                    {
                        // a web page's fetch carries an Origin header: it may not read what your agents are doing
                        if (headers.ContainsKey("Origin")) { Reply(ns, "403 Forbidden", null); return; }
                        var f = SessionsJson; string json = null;
                        try { if (f != null) json = f(); } catch { json = null; }
                        if (json == null) Reply(ns, "404 Not Found", null); else Reply(ns, "200 OK", json);
                        return;
                    }
                    if (req[1] == "/cli") { HandleCli(ns, req[0], headers); return; }
                    if (req[0] != "POST" || req[1] != "/hook") { Reply(ns, "404 Not Found", null); return; }   // incl. CORS preflight (OPTIONS): never approved

                    // Cross-site form/fetch posts from web pages carry an Origin header, and a page can't send
                    // application/json cross-site without a preflight we never approve. Refuse those, so no
                    // website you visit can puppet Milo. (Claude Code's own hook requests pass either way.)
                    string origin, ctype;
                    headers.TryGetValue("Content-Type", out ctype);
                    if (headers.TryGetValue("Origin", out origin) && (ctype == null || !ctype.StartsWith("application/json", StringComparison.OrdinalIgnoreCase)))
                    { Reply(ns, "403 Forbidden", null); return; }

                    byte[] body = ReadBody(ns, headers);
                    if (body == null) { Reply(ns, "413 Payload Too Large", null); return; }
                    Dictionary<string, object> payload;
                    try { payload = new JavaScriptSerializer { MaxJsonLength = MaxBody }.DeserializeObject(Encoding.UTF8.GetString(body)) as Dictionary<string, object>; }
                    catch { payload = null; }
                    if (payload == null) { Reply(ns, "400 Bad Request", null); return; }

                    var ev = Map(payload);
                    if (ev != null) { Events.Enqueue(ev); HeardFromClaude = true; Note(ev); }
                    // 204 + EMPTY body = "success, no output" to Claude Code. A text body counts as a hook
                    // error, and a JSON body would be read as hook output (which can block or steer Claude).
                    Reply(ns, "204 No Content", null);
                }
            }
            catch { /* a broken connection must never take Milo down */ }
        }

        static string ReadHead(Stream s)
        {
            var buf = new List<byte>(1024);
            int b, n = 0;
            while ((b = s.ReadByte()) >= 0)
            {
                buf.Add((byte)b);
                if (++n > 16384) return null;
                int c = buf.Count;
                if (c >= 4 && buf[c - 4] == 13 && buf[c - 3] == 10 && buf[c - 2] == 13 && buf[c - 1] == 10)
                    return Encoding.ASCII.GetString(buf.ToArray(), 0, c - 4);
            }
            return null;
        }

        static byte[] ReadBody(Stream s, Dictionary<string, string> headers)
        {
            string te, cl;
            if (headers.TryGetValue("Transfer-Encoding", out te) && te.IndexOf("chunked", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                var ms = new MemoryStream();
                while (true)
                {
                    string sizeLine = ReadLine(s);
                    if (sizeLine == null) return null;
                    int semi = sizeLine.IndexOf(';');
                    int size = Convert.ToInt32((semi >= 0 ? sizeLine.Substring(0, semi) : sizeLine).Trim(), 16);
                    if (size == 0) { ReadLine(s); break; }
                    if (ms.Length + size > MaxBody) return null;
                    var chunk = ReadExactly(s, size);
                    if (chunk == null) return null;
                    ms.Write(chunk, 0, chunk.Length);
                    ReadLine(s);
                }
                return ms.ToArray();
            }
            int len = 0;
            if (headers.TryGetValue("Content-Length", out cl)) int.TryParse(cl, out len);
            if (len < 0 || len > MaxBody) return null;
            return ReadExactly(s, len);
        }

        static string ReadLine(Stream s)
        {
            var sb = new StringBuilder(); int b;
            while ((b = s.ReadByte()) >= 0) { if (b == '\n') return sb.ToString().TrimEnd('\r'); sb.Append((char)b); if (sb.Length > 1024) return null; }
            return null;
        }

        static byte[] ReadExactly(Stream s, int len)
        {
            var buf = new byte[len]; int off = 0;
            while (off < len) { int r = s.Read(buf, off, len - off); if (r <= 0) return null; off += r; }
            return buf;
        }

        static void Reply(Stream s, string status, string json)
        {
            var body = json == null ? new byte[0] : Encoding.UTF8.GetBytes(json);
            var head = "HTTP/1.1 " + status + "\r\nConnection: close\r\nContent-Length: " + body.Length + "\r\n" +
                       (json != null ? "Content-Type: application/json\r\n" : "") + "\r\n";
            var hb = Encoding.ASCII.GetBytes(head);
            s.Write(hb, 0, hb.Length);
            if (body.Length > 0) s.Write(body, 0, body.Length);
            s.Flush();
        }

        // ------------------------------------------------------------------ POST /cli (Terminal Milo, Cli.cs)
        void HandleCli(Stream ns, string method, Dictionary<string, string> headers)
        {
            string refuse = CliGate(method, headers, token);
            if (refuse != null) { Reply(ns, refuse, null); return; }
            var h = CliHandler;
            if (h == null) { Reply(ns, "404 Not Found", null); return; }
            string line = ParseCliBody(ReadBody(ns, headers));
            if (line == null) { Reply(ns, "400 Bad Request", null); return; }
            if (Interlocked.Increment(ref cliBusy) > MaxCliBusy) { Interlocked.Decrement(ref cliBusy); Reply(ns, "503 Service Unavailable", null); return; }
            string text;
            try { text = h(line) ?? ""; }
            catch (Exception ex) { text = "That didn't work: " + ex.Message; }
            finally { Interlocked.Decrement(ref cliBusy); }
            Reply(ns, "200 OK", CliReplyJson(text));
        }

        /// <summary>
        /// Who may use POST /cli: null = allowed, else the HTTP status to refuse with. Never with an Origin header (no web page,
        /// not even same-origin); only POST with application/json; only with the per-launch token (constant-time compare);
        /// only a small Content-Length (no chunked bodies). The Host check (DNS rebinding) already ran.
        /// </summary>
        public static string CliGate(string method, IDictionary<string, string> headers, string token)
        {
            string v;
            if (headers == null) return "403 Forbidden";
            if (headers.ContainsKey("Origin")) return "403 Forbidden";
            if (method != "POST") return "405 Method Not Allowed";
            if (!headers.TryGetValue(TokenHeader, out v) || !SameSecret(v, token)) return "403 Forbidden";
            if (!headers.TryGetValue("Content-Type", out v) || !v.StartsWith("application/json", StringComparison.OrdinalIgnoreCase)) return "415 Unsupported Media Type";
            if (headers.ContainsKey("Transfer-Encoding")) return "411 Length Required";
            int len;
            if (!headers.TryGetValue("Content-Length", out v) || !int.TryParse(v, out len) || len < 0) return "411 Length Required";
            if (len > MaxCliBody) return "413 Payload Too Large";
            return null;
        }

        public static bool SameSecret(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b) || a.Length != b.Length) return false;
            int d = 0;
            for (int i = 0; i < a.Length; i++) d |= a[i] ^ b[i];
            return d == 0;
        }

        /// <summary>{"line":"shift"} → "shift" (one line, at most MaxCliLine characters); anything else → null.</summary>
        public static string ParseCliBody(byte[] body)
        {
            if (body == null || body.Length == 0 || body.Length > MaxCliBody) return null;
            try
            {
                var d = new JavaScriptSerializer().DeserializeObject(Encoding.UTF8.GetString(body)) as Dictionary<string, object>;
                object v;
                if (d == null || !d.TryGetValue("line", out v) || !(v is string)) return null;
                string line = ((string)v).Replace('\r', ' ').Replace('\n', ' ').Trim();
                return line.Length > MaxCliLine ? null : line;
            }
            catch { return null; }
        }

        public static string CliReplyJson(string text)
        {
            return new JavaScriptSerializer().Serialize(new Dictionary<string, object> { { "ok", true }, { "text", text ?? "" } });
        }

        // last few states (state + tool name only, never payloads), shown on GET /health so the loop can be tested from a shell
        readonly List<string> Recent = new List<string>();
        void Note(ClaudeEvent ev)
        {
            string label = (ev.State + (ev.Label != ev.State ? ":" + ev.Label : "")).Replace("\"", "").Replace("\\", "");
            lock (Recent) { Recent.Add(DateTime.Now.ToString("HH:mm:ss") + " " + label); if (Recent.Count > 12) Recent.RemoveAt(0); }
        }

        // ------------------------------------------------------------------ hook event → Milo state
        static string Str(Dictionary<string, object> p, string k)
        {
            object v; return p.TryGetValue(k, out v) && v is string ? (string)v : null;
        }

        /// <summary>"C:\Users\me\code\milo" → "milo". Only the folder name is ever kept, never the full path.</summary>
        public static string ProjectOf(string cwd)
        {
            if (string.IsNullOrEmpty(cwd)) return null;
            string t = cwd.Trim().TrimEnd('\\', '/');
            int cut = Math.Max(t.LastIndexOf('\\'), t.LastIndexOf('/'));
            string name = (cut >= 0 ? t.Substring(cut + 1) : t).Trim();
            if (name.Length == 0) return null;
            return name.Length > 80 ? name.Substring(0, 80) : name;
        }

        /// <summary>First 8 characters of a session id (letters, digits and dashes only).</summary>
        public static string ShortSession(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            var sb = new StringBuilder(8);
            foreach (char c in id) { if (sb.Length == 8) break; if ((char.IsLetterOrDigit(c) && c < 128) || c == '-') sb.Append(c); }
            return sb.Length == 0 ? null : sb.ToString();
        }

        public static ClaudeEvent Map(Dictionary<string, object> p)
        {
            var e = MapState(p);
            if (e == null) return null;
            string cwd = Str(p, "cwd");
            e.Project = ProjectOf(cwd); e.Session = ShortSession(Str(p, "session_id"));
            e.Hook = Str(p, "hook_event_name");
            e.Cwd = cwd != null && cwd.Length <= 260 ? cwd : null;
            string tool = Str(p, "tool_name");
            e.Tool = tool != null && tool.Length > 40 ? tool.Substring(0, 40) : tool;
            object ti; var input = p.TryGetValue("tool_input", out ti) ? ti as Dictionary<string, object> : null;
            if (input != null) e.File = FileNameOf(Str(input, "file_path") ?? Str(input, "notebook_path") ?? Str(input, "path"));
            if (e.Hook == "UserPromptSubmit") e.Prompt = Snippet(Str(p, "prompt"), 60);
            if (e.Hook == "PermissionRequest") e.Approval = true;
            else if (e.Hook == "Notification")
            {
                string kind = Str(p, "notification_type"), msg = Str(p, "message") ?? "";
                e.Approval = kind == "permission_prompt" || (kind == null && msg.IndexOf("permission", StringComparison.OrdinalIgnoreCase) >= 0);
                if (e.Approval && e.Tool == null)
                {
                    var m = System.Text.RegularExpressions.Regex.Match(msg, @"permission to use ([A-Za-z0-9_\-:.]{1,40})");
                    if (m.Success) e.Tool = m.Groups[1].Value;
                }
            }
            return e;
        }

        /// <summary>"C:\code\milo\src\Bridge.cs" → "Bridge.cs". Only the file name is ever kept.</summary>
        public static string FileNameOf(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            string t = path.Trim().TrimEnd('\\', '/');
            int cut = Math.Max(t.LastIndexOf('\\'), t.LastIndexOf('/'));
            string name = (cut >= 0 ? t.Substring(cut + 1) : t).Trim();
            if (name.Length == 0) return null;
            return name.Length > 80 ? name.Substring(0, 80) : name;
        }

        /// <summary>The first <paramref name="max"/> characters of a text on one line (control characters become spaces).</summary>
        public static string Snippet(string text, int max)
        {
            if (string.IsNullOrEmpty(text)) return null;
            var sb = new StringBuilder(Math.Min(text.Length, max + 1));
            bool space = false, cut = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                bool ws = char.IsWhiteSpace(c) || char.IsControl(c);
                if (ws) { if (!space && sb.Length > 0) sb.Append(' '); space = true; continue; }
                if (sb.Length >= max) { cut = true; break; }
                space = false; sb.Append(c);
            }
            string s = sb.ToString().Trim();
            if (s.Length == 0) return null;
            if (cut) { if (char.IsHighSurrogate(s[s.Length - 1])) s = s.Substring(0, s.Length - 1); s = s.TrimEnd() + "…"; }
            return s;
        }

        static ClaudeEvent MapState(Dictionary<string, object> p)
        {
            string ev = Str(p, "hook_event_name"), tool = Str(p, "tool_name");
            if (tool != null && tool.Length > 40) tool = tool.Substring(0, 40);
            bool subagent = Str(p, "agent_id") != null;
            switch (ev)
            {
                case "SessionStart": return new ClaudeEvent("idle", "session started");
                case "UserPromptSubmit": return new ClaudeEvent("thinking", "thinking");
                case "PreToolUse":
                case "PostToolUse": return new ClaudeEvent("working", tool ?? "working");
                case "PostToolUseFailure": return new ClaudeEvent("error", (tool ?? "tool") + " failed");
                case "SubagentStart": return new ClaudeEvent("working", "subagent");
                case "PreCompact": return new ClaudeEvent("thinking", "compacting");
                case "PermissionRequest":
                case "Notification": return new ClaudeEvent("attention", "needs you");
                case "Stop": return subagent ? null : new ClaudeEvent("done", "done");   // a subagent finishing ≠ the turn finishing
                case "StopFailure": return new ClaudeEvent("error", "API error");
                case "SessionEnd": return new ClaudeEvent("sleep", "session ended");
                default: return null;
            }
        }

        // ------------------------------------------------------------------ follower mode (port owned by someone else)
        void FollowSse()
        {
            try
            {
                var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + port + "/events");
                req.Proxy = null; req.Timeout = 3000; req.ReadWriteTimeout = Timeout.Infinite;
                using (var res = req.GetResponse())
                using (var rd = new StreamReader(res.GetResponseStream(), Encoding.UTF8))
                {
                    string line;
                    while (running && (line = rd.ReadLine()) != null)
                    {
                        if (!line.StartsWith("data: ")) continue;
                        var d = new JavaScriptSerializer().DeserializeObject(line.Substring(6)) as Dictionary<string, object>;
                        if (d == null) continue;
                        string st = Str(d, "state"), lb = Str(d, "label");
                        if (st != null) { Events.Enqueue(new ClaudeEvent(st, lb ?? st)); HeardFromClaude = true; }
                    }
                }
            }
            catch { /* the other side has no /events (or went away): Run() will retry owning the port */ }
        }
    }
}
