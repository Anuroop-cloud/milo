// Codex.cs — best-effort, read-only detection of OpenAI Codex CLI sessions for the agent shift panel (Shift.cs).
// Codex writes one "rollout" file per session: %CODEX_HOME%\sessions\YYYY\MM\DD\rollout-<time>-<uuid>.jsonl
// (CODEX_HOME defaults to %USERPROFILE%\.codex). Each line is a JSON record; newer versions wrap items as
// {"type":"session_meta"|"response_item"|"event_msg"|"turn_context","payload":{...}}, older ones write the items directly.
// Milo only reads these files (shared read, never locks or writes them), and keeps counts and names: the session id,
// the cwd, tool names, the FILE NAMES in apply_patch headers, and the first 60 characters of the last prompt (in
// memory only, for this PC's card). A session is "live" if its file changed in the last 20 minutes, or in the last
// 3 hours while a codex process is running. Approval requests show up only if Codex records them in the rollout.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace Milo
{
    public sealed class CodexSession
    {
        public string Id, Cwd, State, LastTool, ApprovalTool, LastPrompt, FilePath;
        public long StartedUtc, LastUtc;
        public int ToolCalls, Errors, Prompts;
        public bool NeedsApproval;
        public readonly Dictionary<string, int> Tools = new Dictionary<string, int>(StringComparer.Ordinal);
        public readonly List<string> Files = new List<string>();
    }

    public static class CodexRollout
    {
        static readonly Regex PatchFile = new Regex(@"^\*\*\* (?:Update|Add|Delete) File: (.+?)\s*$", RegexOptions.Multiline | RegexOptions.CultureInvariant);
        static readonly Regex UuidInName = new Regex(@"([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})\.jsonl$", RegexOptions.CultureInvariant);

        static string Str(Dictionary<string, object> p, string k) { object v; return p != null && p.TryGetValue(k, out v) ? v as string : null; }
        static Dictionary<string, object> Obj(Dictionary<string, object> p, string k) { object v; return p != null && p.TryGetValue(k, out v) ? v as Dictionary<string, object> : null; }

        public static long ParseTs(string iso)
        {
            DateTime t;
            if (string.IsNullOrEmpty(iso) || !DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out t)) return 0;
            return Journal.ToUnix(DateTime.SpecifyKind(t, DateTimeKind.Utc));
        }

        /// <summary>The session uuid from a rollout file name ("rollout-2026-12-12T10-00-00-&lt;uuid&gt;.jsonl"), or null.</summary>
        public static string IdFromFileName(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            var m = UuidInName.Match(path);
            return m.Success ? m.Groups[1].Value.ToLowerInvariant() : null;
        }

        /// <summary>
        /// Parses rollout lines (any order of versions; unknown or broken lines are skipped). Never throws.
        /// The id is the first 8 characters of the session uuid.
        /// </summary>
        public static CodexSession Parse(IEnumerable<string> lines, string fileName = null)
        {
            var c = new CodexSession { State = "idle" };
            var js = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };
            int eventPrompts = 0, itemPrompts = 0;
            string eventPrompt = null, itemPrompt = null;
            string fullId = null;
            foreach (var raw in lines ?? new string[0])
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                Dictionary<string, object> d;
                try { d = js.DeserializeObject(raw) as Dictionary<string, object>; } catch { continue; }
                if (d == null) continue;
                long ts = ParseTs(Str(d, "timestamp"));
                if (ts > c.LastUtc) c.LastUtc = ts;
                string type = Str(d, "type");
                var payload = Obj(d, "payload");
                if (type == "session_meta" && payload != null)
                {
                    fullId = Str(payload, "id") ?? fullId;
                    c.Cwd = Str(payload, "cwd") ?? c.Cwd;
                    long st = ParseTs(Str(payload, "timestamp"));
                    if (st > 0) c.StartedUtc = st; else if (c.StartedUtc == 0) c.StartedUtc = ts;
                    continue;
                }
                if (type == "turn_context" && payload != null) { c.Cwd = Str(payload, "cwd") ?? c.Cwd; continue; }
                if (type == "event_msg" && payload != null) { Event(c, payload, ref eventPrompts, ref eventPrompt); continue; }
                if (type == "response_item" && payload != null) { Item(c, payload, ref itemPrompts, ref itemPrompt); continue; }
                if (payload == null)
                {
                    // older format: the first line is the session header, then the items themselves
                    if (type == null && Str(d, "id") != null && fullId == null)
                    {
                        fullId = Str(d, "id");
                        long st = ParseTs(Str(d, "timestamp")); if (st > 0) c.StartedUtc = st;
                        continue;
                    }
                    if (type != null) Item(c, d, ref itemPrompts, ref itemPrompt);
                }
            }
            // newer versions log each prompt twice (as an item and as an event): prefer the events
            c.Prompts = eventPrompts > 0 ? eventPrompts : itemPrompts;
            c.LastPrompt = eventPrompts > 0 ? eventPrompt : itemPrompt;
            fullId = fullId ?? IdFromFileName(fileName);
            c.Id = Bridge.ShortSession(fullId);
            if (c.StartedUtc == 0) c.StartedUtc = c.LastUtc;
            return c;
        }

        static void Item(CodexSession c, Dictionary<string, object> p, ref int prompts, ref string prompt)
        {
            string t = Str(p, "type");
            switch (t)
            {
                case "message":
                    if (Str(p, "role") == "user")
                    {
                        string text = MessageText(p);
                        // Codex injects its own context as user messages wrapped in tags (<environment_context>, <user_instructions>)
                        if (text != null && !text.TrimStart().StartsWith("<")) { prompts++; prompt = Bridge.Snippet(text, 60); ClearApproval(c); c.State = "thinking"; }
                    }
                    else if (Str(p, "role") == "assistant") ClearApproval(c);
                    break;
                case "function_call":
                case "custom_tool_call":
                    {
                        string name = Str(p, "name") ?? "tool";
                        Tool(c, name);
                        FilesFrom(c, Str(p, "arguments"));
                        FilesFrom(c, Str(p, "input"));
                        ClearApproval(c); c.State = "working";
                        break;
                    }
                case "local_shell_call": Tool(c, "shell"); ClearApproval(c); c.State = "working"; break;
                case "function_call_output":
                case "custom_tool_call_output": ClearApproval(c); c.State = "working"; break;
            }
        }

        static void Event(CodexSession c, Dictionary<string, object> p, ref int prompts, ref string prompt)
        {
            string t = Str(p, "type");
            switch (t)
            {
                case "user_message":
                    {
                        string text = Str(p, "message");
                        if (text != null && !text.TrimStart().StartsWith("<")) { prompts++; prompt = Bridge.Snippet(text, 60); }
                        ClearApproval(c); c.State = "thinking";
                        break;
                    }
                case "task_started": ClearApproval(c); c.State = "working"; break;
                case "task_complete": ClearApproval(c); c.State = "done"; break;
                case "turn_aborted": ClearApproval(c); c.State = "idle"; break;
                case "error":
                case "stream_error": c.Errors++; c.State = "error"; break;
                case "exec_approval_request": c.NeedsApproval = true; c.ApprovalTool = "shell"; c.State = "attention"; break;
                case "apply_patch_approval_request": c.NeedsApproval = true; c.ApprovalTool = "apply_patch"; c.State = "attention"; break;
                case "exec_command_begin":
                case "exec_command_end":
                case "patch_apply_begin":
                case "patch_apply_end":
                    ClearApproval(c);
                    if (t == "patch_apply_end" && p.ContainsKey("success") && p["success"] is bool && !(bool)p["success"]) c.Errors++;
                    break;
            }
        }

        static void ClearApproval(CodexSession c) { c.NeedsApproval = false; c.ApprovalTool = null; }

        static void Tool(CodexSession c, string name)
        {
            if (name.Length > 40) name = name.Substring(0, 40);
            c.ToolCalls++; c.LastTool = name;
            int n; c.Tools.TryGetValue(name, out n); c.Tools[name] = n + 1;
        }

        static void FilesFrom(CodexSession c, string text)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf("*** ", StringComparison.Ordinal) < 0) return;
            // arguments are JSON-encoded strings: real newlines may arrive as "\n" escapes
            string t = text.IndexOf('\n') < 0 ? text.Replace("\\n", "\n") : text;
            foreach (Match m in PatchFile.Matches(t))
            {
                string name = Bridge.FileNameOf(m.Groups[1].Value.Trim().Trim('"'));
                if (name == null || c.Files.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                if (c.Files.Count < ShiftTracker.MaxFiles) c.Files.Add(name);
            }
        }

        static string MessageText(Dictionary<string, object> p)
        {
            object v;
            if (!p.TryGetValue("content", out v)) return null;
            if (v is string) return (string)v;
            var arr = v as object[];
            if (arr == null) { var al = v as System.Collections.ArrayList; if (al != null) arr = al.ToArray(); }
            if (arr == null) return null;
            var sb = new StringBuilder();
            foreach (var o in arr)
            {
                var part = o as Dictionary<string, object>;
                string text = part != null ? Str(part, "text") : null;
                if (text != null) { if (sb.Length > 0) sb.Append(' '); sb.Append(text); }
            }
            return sb.Length == 0 ? null : sb.ToString();
        }
    }

    /// <summary>Finds live Codex sessions on this PC. Cached per file (length + write time), so an idle scan reads nothing.</summary>
    public sealed class CodexScanner
    {
        public const long LiveSeconds = 20 * 60;              // file changed this recently: live, whatever the processes say
        public const long LiveWithProcessSeconds = 3 * 3600;  // ...or this recently while a codex process runs
        public const long MaxReadBytes = 1024 * 1024;         // big rollouts: only the head line and the last MB are read

        sealed class Cached { public long Length; public DateTime WriteUtc; public CodexSession Session; }
        readonly Dictionary<string, Cached> cache = new Dictionary<string, Cached>(StringComparer.OrdinalIgnoreCase);
        readonly string root;

        public CodexScanner(string sessionsRoot) { root = sessionsRoot; }

        public static string DefaultRoot
        {
            get
            {
                string home = Environment.GetEnvironmentVariable("CODEX_HOME");
                if (string.IsNullOrEmpty(home)) home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
                return Path.Combine(home, "sessions");
            }
        }

        /// <summary>True if any process named codex* is running (the CLI, or its platform binary).</summary>
        public static bool ProcessRunning()
        {
            try
            {
                foreach (var p in Process.GetProcesses())
                {
                    try { if (p.ProcessName.StartsWith("codex", StringComparison.OrdinalIgnoreCase)) return true; }
                    catch { }
                    finally { p.Dispose(); }
                }
            }
            catch { }
            return false;
        }

        /// <summary>Live sessions, newest first. Looks only at today's and yesterday's folders (local date) and the root itself.</summary>
        public List<CodexSession> Scan(long nowUtc, bool processRunning)
        {
            var result = new List<CodexSession>();
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return result;
            DateTime local = Journal.FromUnix(nowUtc).ToLocalTime();
            var dirs = new List<string> { root };
            foreach (var day in new[] { local.Date, local.Date.AddDays(-1) })
                dirs.Add(Path.Combine(root, day.ToString("yyyy", CultureInfo.InvariantCulture), day.ToString("MM", CultureInfo.InvariantCulture), day.ToString("dd", CultureInfo.InvariantCulture)));
            long window = processRunning ? LiveWithProcessSeconds : LiveSeconds;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var dir in dirs.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string[] files;
                try { if (!Directory.Exists(dir)) continue; files = Directory.GetFiles(dir, "rollout-*.jsonl"); }
                catch { continue; }
                foreach (var f in files)
                {
                    try
                    {
                        var fi = new FileInfo(f);
                        if ((fi.Attributes & (FileAttributes.Offline | (FileAttributes)0x400000 /* RECALL_ON_DATA_ACCESS */)) != 0) continue;   // cloud placeholder
                        long mtime = Journal.ToUnix(fi.LastWriteTimeUtc);
                        if (nowUtc - mtime > window) continue;
                        seen.Add(f);
                        Cached c;
                        if (!cache.TryGetValue(f, out c) || c.Length != fi.Length || c.WriteUtc != fi.LastWriteTimeUtc)
                        {
                            var s = CodexRollout.Parse(ReadLines(f, fi.Length), f);
                            s.FilePath = f;
                            c = new Cached { Length = fi.Length, WriteUtc = fi.LastWriteTimeUtc, Session = s };
                            cache[f] = c;
                        }
                        if (c.Session.Id == null) continue;
                        c.Session.LastUtc = Math.Max(c.Session.LastUtc, mtime);
                        result.Add(c.Session);
                    }
                    catch { /* a file being rotated or removed: skip it this round */ }
                }
            }
            foreach (var k in cache.Keys.Where(k => !seen.Contains(k)).ToList()) cache.Remove(k);
            return result.OrderByDescending(s => s.LastUtc).ToList();
        }

        /// <summary>Shared read (Codex keeps writing); a big file yields its first line plus the complete lines of its last MB.</summary>
        static List<string> ReadLines(string path, long length)
        {
            var lines = new List<string>();
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var rd = new StreamReader(fs, Encoding.UTF8, true, 64 * 1024))
            {
                if (length <= MaxReadBytes)
                {
                    string l; while ((l = rd.ReadLine()) != null) lines.Add(l);
                    return lines;
                }
                string first = rd.ReadLine();
                if (first != null && first.Length < 256 * 1024) lines.Add(first);
                fs.Seek(length - MaxReadBytes, SeekOrigin.Begin);
                rd.DiscardBufferedData();
                rd.ReadLine();   // a partial line
                string line; while ((line = rd.ReadLine()) != null) lines.Add(line);
            }
            return lines;
        }
    }
}
