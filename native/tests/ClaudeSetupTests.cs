// ClaudeSetupTests.cs — hook auto-reconnect. Every test works in its own temp "home" folder; none touches the real
// %USERPROFILE%\.claude\settings.json (ClaudeSetup.SettingsPath(home) only falls back to the real profile when home is null).
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace Milo.Tests
{
    static class ClaudeSetupTests
    {
        static readonly string[] AllEvents = { "PreToolUse", "PostToolUse", "PostToolUseFailure", "SessionStart", "UserPromptSubmit",
            "Notification", "PermissionRequest", "PreCompact", "SubagentStart", "Stop", "StopFailure", "SessionEnd" };

        const string UserStopHook = "{ \"matcher\": \"\", \"hooks\": [ { \"type\": \"command\", \"command\": \"echo my-own-stop-hook\" } ] }";
        const string UserSubagentStopHook = "{ \"hooks\": [ { \"type\": \"command\", \"command\": \"echo my-subagent-hook\" } ] }";

        static string NewHome()
        {
            string home = Path.Combine(Path.GetTempPath(), "milo-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(home, ".claude"));
            return home;
        }

        static void Cleanup(string home) { try { Directory.Delete(home, true); } catch { } }

        static string PathOf(string home) { return Path.Combine(home, ".claude", "settings.json"); }

        static void Write(string home, string json) { File.WriteAllText(PathOf(home), json, new UTF8Encoding(false)); }

        static Dictionary<string, object> Hooks(string home)
        {
            var d = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(File.ReadAllText(PathOf(home)));
            return (Dictionary<string, object>)d["hooks"];
        }

        static int MiloGroups(Dictionary<string, object> hooks, string ev)
        {
            if (!hooks.ContainsKey(ev)) return 0;
            int n = 0;
            foreach (Dictionary<string, object> g in (object[])hooks[ev])
                foreach (Dictionary<string, object> h in (object[])g["hooks"])
                    if (ClaudeSetup.Url.Equals(h.ContainsKey("url") ? h["url"] as string : null)) n++;
            return n;
        }

        static int CommandHooks(Dictionary<string, object> hooks, string ev, string command)
        {
            if (!hooks.ContainsKey(ev)) return 0;
            int n = 0;
            foreach (Dictionary<string, object> g in (object[])hooks[ev])
                foreach (Dictionary<string, object> h in (object[])g["hooks"])
                    if (command.Equals(h.ContainsKey("command") ? h["command"] as string : null)) n++;
            return n;
        }

        [Test]
        static void MissingAll_RepairAddsEveryEvent_AndKeepsUserHooks()
        {
            string home = NewHome();
            try
            {
                // like the user's real file today: only their own Stop / SubagentStop command hooks, plus another setting
                Write(home, "{ \"theme\": \"dark\", \"hooks\": { \"Stop\": [ " + UserStopHook + " ], \"SubagentStop\": [ " + UserSubagentStopHook + " ] } }");
                Assert.Equal(AllEvents.Length, ClaudeSetup.MissingEvents(home).Count, "missing before repair");

                var added = ClaudeSetup.Repair(home);
                Assert.Equal(AllEvents.Length, added.Count, "events added");
                var hooks = Hooks(home);
                foreach (var ev in AllEvents) Assert.Equal(1, MiloGroups(hooks, ev), "Milo groups on " + ev);
                Assert.Equal(1, CommandHooks(hooks, "Stop", "echo my-own-stop-hook"), "user's Stop hook kept");
                Assert.Equal(2, ((object[])hooks["Stop"]).Length, "Stop has user group + Milo group");
                Assert.Equal(1, CommandHooks(hooks, "SubagentStop", "echo my-subagent-hook"), "user's SubagentStop hook kept");
                Assert.Equal(0, MiloGroups(hooks, "SubagentStop"), "Milo doesn't touch SubagentStop");
                var d = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(File.ReadAllText(PathOf(home)));
                Assert.Equal("dark", d["theme"], "other settings kept");
                Assert.True(File.Exists(PathOf(home) + ".milo-backup"), "backup written before changing the file");
                Assert.Equal(0, ClaudeSetup.MissingEvents(home).Count, "missing after repair");
                Assert.True(ClaudeSetup.IsConnected(home), "IsConnected after repair");
            }
            finally { Cleanup(home); }
        }

        [Test]
        static void Partial_RepairAddsOnlyMissing()
        {
            string home = NewHome();
            try
            {
                ClaudeSetup.Apply(true, home);
                // simulate a partial strip: drop Milo from PreToolUse and Stop, keep the rest
                var d = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(File.ReadAllText(PathOf(home)));
                var hooks = (Dictionary<string, object>)d["hooks"];
                hooks.Remove("PreToolUse");
                hooks["Stop"] = new JavaScriptSerializer().DeserializeObject("[" + UserStopHook + "]");
                Write(home, ClaudeSetup.Json(d, 0));

                var missing = ClaudeSetup.MissingEvents(home);
                Assert.Equal(2, missing.Count, "missing count");
                var added = ClaudeSetup.Repair(home);
                Assert.Equal(2, added.Count, "added count");
                Assert.True(added.Contains("PreToolUse") && added.Contains("Stop"), "added the right events");
                hooks = Hooks(home);
                foreach (var ev in AllEvents) Assert.Equal(1, MiloGroups(hooks, ev), "exactly one Milo group on " + ev);
                Assert.Equal(1, CommandHooks(hooks, "Stop", "echo my-own-stop-hook"), "user's Stop hook kept");
                var pre = (Dictionary<string, object>)((object[])hooks["PreToolUse"])[0];
                Assert.Equal("*", pre["matcher"], "tool events get matcher *");
            }
            finally { Cleanup(home); }
        }

        [Test]
        static void SecondRepair_IsNoOp_NoWriteNoBackup()
        {
            string home = NewHome();
            try
            {
                Write(home, "{ \"hooks\": { \"Stop\": [ " + UserStopHook + " ] } }");
                ClaudeSetup.Repair(home);
                File.Delete(PathOf(home) + ".milo-backup");
                byte[] before = File.ReadAllBytes(PathOf(home));
                DateTime stamp = File.GetLastWriteTimeUtc(PathOf(home));

                var added = ClaudeSetup.Repair(home);
                Assert.Equal(0, added.Count, "nothing added the second time");
                Assert.True(Convert.ToBase64String(before) == Convert.ToBase64String(File.ReadAllBytes(PathOf(home))), "file bytes unchanged");
                Assert.Equal(stamp, File.GetLastWriteTimeUtc(PathOf(home)), "file not rewritten");
                Assert.False(File.Exists(PathOf(home) + ".milo-backup"), "no backup when nothing is missing");
            }
            finally { Cleanup(home); }
        }

        [Test]
        static void Unparseable_FileUntouched()
        {
            string home = NewHome();
            try
            {
                const string broken = "{ \"hooks\": { \"Stop\": [ oops not json";
                Write(home, broken);
                Assert.Throws(delegate { ClaudeSetup.MissingEvents(home); }, "MissingEvents on broken file");
                Assert.Throws(delegate { ClaudeSetup.Repair(home); }, "Repair on broken file");
                Assert.Equal(broken, File.ReadAllText(PathOf(home)), "broken file left as is");
                Assert.False(File.Exists(PathOf(home) + ".milo-backup"), "no backup");
                Assert.False(File.Exists(PathOf(home) + ".milo-tmp"), "no temp file");

                // valid JSON but a "hooks" shape we would have to overwrite: also refused
                const string odd = "{ \"hooks\": [ 1, 2 ] }";
                Write(home, odd);
                Assert.Throws(delegate { ClaudeSetup.Repair(home); }, "Repair when hooks is not an object");
                Assert.Equal(odd, File.ReadAllText(PathOf(home)), "odd file left as is");
            }
            finally { Cleanup(home); }
        }

        [Test]
        static void NoSettingsFile_RepairCreatesItWithMiloHooksOnly()
        {
            string home = Path.Combine(Path.GetTempPath(), "milo-test-" + Guid.NewGuid().ToString("N"));   // no .claude folder at all
            try
            {
                var added = ClaudeSetup.Repair(home);
                Assert.Equal(AllEvents.Length, added.Count, "all events added");
                var d = (Dictionary<string, object>)new JavaScriptSerializer().DeserializeObject(File.ReadAllText(PathOf(home)));
                Assert.Equal(1, d.Count, "only the hooks key");
                var hooks = (Dictionary<string, object>)d["hooks"];
                Assert.Equal(AllEvents.Length, hooks.Count, "only Milo's events");
                foreach (var ev in AllEvents) Assert.Equal(1, MiloGroups(hooks, ev), "Milo group on " + ev);
                Assert.False(File.Exists(PathOf(home) + ".milo-backup"), "nothing to back up");
            }
            finally { Cleanup(home); }
        }

        [Test]
        static void Disconnect_TurnsOffAutoConnect_StartupSkips()
        {
            string home = NewHome();
            try
            {
                var s = new Settings();
                Assert.True(s.AutoConnectClaude, "new settings default to auto-connect");
                Assert.True(ClaudeSetup.ShouldRepair(s), "startup repairs by default");

                ClaudeSetup.SetConnected(true, home, s);
                ClaudeSetup.SetConnected(false, home, s);
                Assert.False(s.AutoConnectClaude, "disconnect turns auto-connect off");
                Assert.False(ClaudeSetup.ShouldRepair(s), "startup skips repair after disconnect");
                Assert.False(ClaudeSetup.IsConnected(home), "hooks removed");

                ClaudeSetup.SetConnected(true, home, s);
                Assert.True(ClaudeSetup.ShouldRepair(s), "connect turns auto-connect back on");
                Assert.False(ClaudeSetup.ShouldRepair(null), "no settings: no repair");
            }
            finally { Cleanup(home); }
        }

        [Test]
        static void OldSettingsFile_WithoutKey_DefaultsToAutoConnect()
        {
            var s = new JavaScriptSerializer().Deserialize<Settings>("{ \"Name\": \"x\", \"Hotkey\": \"Ctrl+M\" }");
            Assert.True(s.AutoConnectClaude, "missing key keeps the default (true)");
            var off = new JavaScriptSerializer().Deserialize<Settings>("{ \"AutoConnectClaude\": false }");
            Assert.False(off.AutoConnectClaude, "explicit false is kept");
        }
    }
}
