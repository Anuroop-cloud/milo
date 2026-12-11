// ClaudeSetup.cs — one-click "Connect Claude Code": adds Milo's HTTP hooks to %USERPROFILE%\.claude\settings.json.
// Rules: never touch a file we can't parse; keep every existing setting and hook; back up before writing;
// adding twice is a no-op; "disconnect" removes only Milo's own entries.
// Repair() is the startup auto-reconnect: it adds back only the events whose Milo group went missing.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace Milo
{
    public static class ClaudeSetup
    {
        public static readonly string Url = "http://127.0.0.1:" + Bridge.Port + "/hook";
        static readonly string[] ToolEvents = { "PreToolUse", "PostToolUse", "PostToolUseFailure" };
        static readonly string[] OtherEvents = { "SessionStart", "UserPromptSubmit", "Notification", "PermissionRequest",
                                                 "PreCompact", "SubagentStart", "Stop", "StopFailure", "SessionEnd" };

        public static string SettingsPath(string home)
        {
            return Path.Combine(home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "settings.json");
        }

        static Dictionary<string, object> Load(string path)
        {
            if (!File.Exists(path)) return new Dictionary<string, object>();
            string text = File.ReadAllText(path, Encoding.UTF8);
            if (text.Trim().Length == 0) return new Dictionary<string, object>();
            var d = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 }.DeserializeObject(text) as Dictionary<string, object>;
            if (d == null) throw new InvalidDataException("settings.json is not a JSON object");
            return d;
        }

        static List<object> AsList(object o)
        {
            var l = new List<object>();
            var e = o as IEnumerable;
            if (e != null && !(o is string) && !(o is IDictionary)) foreach (var x in e) l.Add(x);
            return l;
        }

        static bool GroupIsMilo(object group)
        {
            var g = group as Dictionary<string, object>;
            if (g == null || !g.ContainsKey("hooks")) return false;
            foreach (var h in AsList(g["hooks"]))
            {
                var hd = h as Dictionary<string, object>;
                object url;
                if (hd != null && hd.TryGetValue("url", out url) && Url.Equals(url as string)) return true;
            }
            return false;
        }

        public static bool IsConnected(string home)
        {
            try
            {
                var d = Load(SettingsPath(home));
                var hooks = d.ContainsKey("hooks") ? d["hooks"] as Dictionary<string, object> : null;
                if (hooks == null) return false;
                foreach (var kv in hooks) foreach (var g in AsList(kv.Value)) if (GroupIsMilo(g)) return true;
                return false;
            }
            catch { return false; }
        }

        static string[] AllEvents()
        {
            var all = new List<string>(ToolEvents); all.AddRange(OtherEvents);
            return all.ToArray();
        }

        static Dictionary<string, object> MiloGroup(string ev)
        {
            var hook = new Dictionary<string, object> { { "type", "http" }, { "url", Url }, { "timeout", 2 } };
            var group = new Dictionary<string, object>();
            if (Array.IndexOf(ToolEvents, ev) >= 0) group["matcher"] = "*";
            group["hooks"] = new List<object> { hook };
            return group;
        }

        // Backup (if the file exists), then write via a temp file so a crash never leaves a half-written settings.json.
        static void Save(string path, Dictionary<string, object> d)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            if (File.Exists(path)) File.Copy(path, path + ".milo-backup", true);
            string tmp = path + ".milo-tmp";
            File.WriteAllText(tmp, Json(d, 0) + "\n", new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
        }

        // Which of Milo's events have no Milo group in d. Throws if the "hooks" shape is something we'd have to overwrite.
        static List<string> Missing(Dictionary<string, object> d)
        {
            object h;
            Dictionary<string, object> hooks = null;
            if (d.TryGetValue("hooks", out h) && h != null)
            {
                hooks = h as Dictionary<string, object>;
                if (hooks == null) throw new InvalidDataException("\"hooks\" in settings.json is not a JSON object");
            }
            var missing = new List<string>();
            foreach (var ev in AllEvents())
            {
                object groups;
                if (hooks == null || !hooks.TryGetValue(ev, out groups) || groups == null) { missing.Add(ev); continue; }
                if (groups is string || groups is IDictionary || !(groups is IEnumerable))
                    throw new InvalidDataException("\"hooks." + ev + "\" in settings.json is not a JSON array");
                if (!AsList(groups).Exists(GroupIsMilo)) missing.Add(ev);
            }
            return missing;
        }

        /// <summary>Milo's events that have no Milo hook group. Throws if settings.json can't be parsed.</summary>
        public static List<string> MissingEvents(string home)
        {
            return Missing(Load(SettingsPath(home)));
        }

        /// <summary>Adds Milo's group only to the events that lack one; every other hook stays as it is.
        /// Returns the events it added (empty = nothing was missing: no write, no backup).
        /// Throws, without writing anything, if settings.json can't be parsed. Creates the file if there is none.</summary>
        public static List<string> Repair(string home)
        {
            string path = SettingsPath(home);
            var d = Load(path);
            var missing = Missing(d);
            if (missing.Count == 0) return missing;

            var hooks = d.ContainsKey("hooks") ? d["hooks"] as Dictionary<string, object> : null;
            if (hooks == null) { hooks = new Dictionary<string, object>(); d["hooks"] = hooks; }
            foreach (var ev in missing)
            {
                var groups = hooks.ContainsKey(ev) ? AsList(hooks[ev]) : new List<object>();
                groups.Add(MiloGroup(ev));
                hooks[ev] = groups;
            }
            Save(path, d);
            return missing;
        }

        /// <summary>The startup decision: repair only if the user hasn't chosen to disconnect.</summary>
        public static bool ShouldRepair(Settings s)
        {
            return s != null && s.AutoConnectClaude;
        }

        /// <summary>Menu / command-line connect or disconnect: edits the hooks and remembers the choice in s
        /// (disconnect turns startup auto-reconnect off, connect turns it back on). The caller saves s.</summary>
        public static string SetConnected(bool connect, string home, Settings s)
        {
            if (s != null) s.AutoConnectClaude = connect;
            return Apply(connect, home);
        }

        /// <summary>Adds (connect=true) or removes (false) Milo's hooks. Returns a message for the user.</summary>
        public static string Apply(bool connect, string home)
        {
            string path = SettingsPath(home);
            Dictionary<string, object> d;
            try { d = Load(path); }
            catch (Exception e) { return "Didn't change anything: couldn't read " + path + " (" + e.Message + ")."; }

            var hooks = d.ContainsKey("hooks") ? d["hooks"] as Dictionary<string, object> : null;
            if (hooks == null) { if (!connect) return "Claude Code wasn't connected."; hooks = new Dictionary<string, object>(); d["hooks"] = hooks; }

            foreach (var ev in AllEvents())
            {
                var groups = hooks.ContainsKey(ev) ? AsList(hooks[ev]) : new List<object>();
                groups.RemoveAll(GroupIsMilo);                       // idempotent: never add a second copy
                if (connect) groups.Add(MiloGroup(ev));
                if (groups.Count > 0) hooks[ev] = groups; else hooks.Remove(ev);
            }
            if (hooks.Count == 0) d.Remove("hooks");

            Save(path, d);
            return connect ? "Connected. Milo will react to Claude Code from the next prompt.\n(Backup: settings.json.milo-backup)"
                           : "Disconnected. Milo's hooks were removed; your other settings are untouched.";
        }

        // ------------------------------------------------------------------ small pretty-printer (2-space indent, like Claude Code's own file)
        public static string Json(object v, int depth)
        {
            string ind = new string(' ', depth * 2), ind2 = new string(' ', (depth + 1) * 2);
            if (v == null) return "null";
            if (v is string) return Quote((string)v);
            if (v is bool) return (bool)v ? "true" : "false";
            if (v is int || v is long || v is short || v is byte) return Convert.ToString(v, CultureInfo.InvariantCulture);
            if (v is decimal) return ((decimal)v).ToString(CultureInfo.InvariantCulture);
            if (v is double || v is float) return Convert.ToDouble(v).ToString("R", CultureInfo.InvariantCulture);
            var dict = v as IDictionary;
            if (dict != null)
            {
                if (dict.Count == 0) return "{}";
                var parts = new List<string>();
                foreach (DictionaryEntry kv in dict) parts.Add(ind2 + Quote(Convert.ToString(kv.Key)) + ": " + Json(kv.Value, depth + 1));
                return "{\n" + string.Join(",\n", parts) + "\n" + ind + "}";
            }
            var list = AsList(v);
            if (list.Count == 0) return "[]";
            var items = new List<string>();
            foreach (var x in list) items.Add(ind2 + Json(x, depth + 1));
            return "[\n" + string.Join(",\n", items) + "\n" + ind + "]";
        }

        static string Quote(string s)
        {
            var sb = new StringBuilder("\"");
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4")); else sb.Append(c);
                        break;
                }
            }
            return sb.Append('"').ToString();
        }
    }
}
