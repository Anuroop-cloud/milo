// ShiftTests.cs — the agent shift panel: hook payload mapping, the session tracker (start / approval / finish, expiry),
// the two-line summary, Codex rollout parsing and scanning, the journal tie-in and /shift. Journals and Codex folders
// live under %TEMP%; nothing touches the real journal, settings.json or %USERPROFILE%\.codex.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Milo.Tests
{
    static class ShiftTests
    {
        static readonly long T0 = Journal.ToUnix(new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc));
        const long H = 3600;

        static Dictionary<string, object> P(params object[] kv)
        {
            var d = new Dictionary<string, object>();
            for (int i = 0; i + 1 < kv.Length; i += 2) d[(string)kv[i]] = kv[i + 1];
            return d;
        }

        static ClaudeEvent Hook(string hook, string session = "abcdef1234", string cwd = @"C:\code\milo", params object[] extra)
        {
            var kv = new List<object> { "hook_event_name", hook, "session_id", session, "cwd", cwd };
            kv.AddRange(extra);
            return Bridge.Map(P(kv.ToArray()));
        }

        // ------------------------------------------------------------------ bridge mapping
        [Test]
        static void Map_KeepsOnlyFileName_PromptSnippet_AndApprovalFlag()
        {
            var e = Hook("PreToolUse", extra: new object[] { "tool_name", "Edit", "tool_input", P("file_path", @"C:\code\milo\native\src\Bridge.cs", "old_string", "secret") });
            Assert.Equal("Bridge.cs", e.File, "file name only");
            Assert.Equal("Edit", e.Tool, "tool");
            Assert.Equal("milo", e.Project, "project");
            Assert.Equal("abcdef12", e.Session, "short session");
            Assert.Equal(@"C:\code\milo", e.Cwd, "cwd kept in memory");

            var p = Hook("UserPromptSubmit", extra: new object[] { "prompt", "please fix the login bug\nand then run every single one of the tests twice over" });
            Assert.True(p.Prompt.Length <= 61 && p.Prompt.EndsWith("…"), "prompt cut to 60 chars: " + p.Prompt);
            Assert.False(p.Prompt.Contains("\n"), "one line");

            Assert.True(Hook("PermissionRequest", extra: new object[] { "tool_name", "Bash" }).Approval, "PermissionRequest = approval");
            var n = Hook("Notification", extra: new object[] { "notification_type", "permission_prompt", "message", "Claude needs your permission to use Bash" });
            Assert.True(n.Approval, "permission prompt");
            Assert.Equal("Bash", n.Tool, "tool from the message");
            Assert.False(Hook("Notification", extra: new object[] { "notification_type", "idle_prompt", "message", "Claude is waiting for your input" }).Approval, "idle prompt is not approval");
            Assert.True(Hook("Notification", extra: new object[] { "message", "Claude needs your permission to use Write" }).Approval, "older payload without a type");
        }

        [Test]
        static void Snippet_And_FileNameOf_EdgeCases()
        {
            Assert.Equal("short", Bridge.Snippet("  short  ", 60), "no ellipsis when it fits");
            Assert.Equal("exactly10!", Bridge.Snippet("exactly10!", 10), "exact length: no ellipsis");
            Assert.Equal("abc…", Bridge.Snippet("abcdef", 3), "cut");
            Assert.Equal(null, Bridge.Snippet(" \n\t ", 10), "blank");
            Assert.Equal("a.txt", Bridge.FileNameOf("/home/me/a.txt"), "posix path");
            Assert.Equal(null, Bridge.FileNameOf(null), "null");
        }

        // ------------------------------------------------------------------ tracker
        [Test]
        static void Tracker_StartOnce_CountsTools_DistinctFiles_ApprovalOnce_FinishOnEnd()
        {
            var tr = new ShiftTracker();
            var ch = tr.Feed(Hook("SessionStart"), T0);
            Assert.Equal(1, ch.Count, "start"); Assert.Equal("start", ch[0].Kind, "kind");
            Assert.Equal(0, tr.Feed(Hook("UserPromptSubmit", extra: new object[] { "prompt", "add a shift panel" }), T0 + 5).Count, "no change");
            foreach (var f in new[] { "A.cs", "B.cs", "A.cs" })
                tr.Feed(Hook("PreToolUse", extra: new object[] { "tool_name", "Edit", "tool_input", P("file_path", @"C:\x\" + f) }), T0 + 10);
            tr.Feed(Hook("PreToolUse", extra: new object[] { "tool_name", "Bash", "tool_input", P("command", "ls") }), T0 + 20);

            var a1 = tr.Feed(Hook("PermissionRequest", extra: new object[] { "tool_name", "Bash" }), T0 + 30);
            var a2 = tr.Feed(Hook("Notification", extra: new object[] { "notification_type", "permission_prompt", "message", "Claude needs your permission to use Bash" }), T0 + 31);
            Assert.Equal(1, a1.Count + a2.Count, "approval reported once");
            Assert.Equal(1, tr.ApprovalCount, "needs approval");
            var s = tr.Snapshot()[0];
            Assert.Equal(4, s.ToolCalls, "tool calls"); Assert.Equal(3, s.Tools["Edit"], "edit count");
            Assert.Equal("A.cs,B.cs", string.Join(",", s.Files), "distinct files");
            Assert.Equal("add a shift panel", s.LastPrompt, "prompt");

            tr.Feed(Hook("PostToolUse", extra: new object[] { "tool_name", "Bash" }), T0 + 40);
            Assert.Equal(0, tr.ApprovalCount, "cleared once the tool ran");

            var end = tr.Feed(Hook("SessionEnd"), T0 + 50);
            Assert.Equal("finish", end.Single().Kind, "finish");
            Assert.Equal(0, tr.Feed(Hook("SessionEnd"), T0 + 51).Count, "finish once");
            Assert.Equal(0, tr.RunningCount, "not running");
            Assert.Equal("start", tr.Feed(Hook("UserPromptSubmit"), T0 + 60).Single().Kind, "resumed = a new start");
        }

        [Test]
        static void Tracker_IgnoresFollowerEvents_AndUnknownSessionEnd()
        {
            var tr = new ShiftTracker();
            Assert.Equal(0, tr.Feed(new ClaudeEvent("working", "Edit"), T0).Count, "no session, no project");
            Assert.Equal(0, tr.Feed(Hook("SessionEnd", "zzzz9999"), T0).Count, "end of a session never seen");
            Assert.Equal(0, tr.Count, "nothing tracked");
        }

        [Test]
        static void Tracker_Expires_Stale_KeepsApprovalsLonger_DropsFinished()
        {
            var tr = new ShiftTracker();
            tr.Feed(Hook("UserPromptSubmit", "aaaaaaaa"), T0);
            tr.Feed(Hook("PermissionRequest", "bbbbbbbb", @"C:\code\site", "tool_name", "Bash"), T0);
            tr.Feed(Hook("SessionStart", "cccccccc"), T0); tr.Feed(Hook("SessionEnd", "cccccccc"), T0 + 60);

            Assert.Equal(0, tr.Expire(T0 + 600).Count, "nothing stale yet");
            Assert.Equal(3, tr.Count, "finished session still shown at 10 min");
            Assert.Equal(0, tr.Expire(T0 + 20 * 60).Count, "no journal row for dropping a finished session");
            Assert.Equal(2, tr.Count, "finished one dropped after 15 min");
            var ch = tr.Expire(T0 + 3 * H + 1);
            Assert.Equal("aaaaaaaa", ch.Single().Session, "silent 3 h: finished");
            Assert.Equal(1, tr.ApprovalCount, "the one waiting for approval stays");
            Assert.Equal("finish", tr.Expire(T0 + 12 * H + 1).Single().Kind, "until 12 h");
            Assert.Equal(0, tr.Count, "empty");
        }

        [Test]
        static void Snapshot_OrdersApprovalFirst_AndNoteNamesTheProject()
        {
            var tr = new ShiftTracker();
            Assert.Equal(null, tr.AttentionNote(), "nothing to say");
            tr.Feed(Hook("PreToolUse", "aaaaaaaa", @"C:\code\alpha", "tool_name", "Read"), T0 + 100);
            tr.Feed(Hook("PermissionRequest", "bbbbbbbb", @"C:\code\beta", "tool_name", "Bash"), T0);
            Assert.Equal("beta", tr.Snapshot()[0].Project, "approval first even though older");
            Assert.True(tr.AttentionNote().StartsWith("beta (Claude Code) needs your approval"), tr.AttentionNote());
            tr.Feed(Hook("Notification", "aaaaaaaa", @"C:\code\alpha", "notification_type", "permission_prompt"), T0 + 200);
            Assert.Equal("2 agents need your approval · /shift", tr.AttentionNote(), "two");
        }

        [Test]
        static void Summary_IsTwoDeterministicLines_PromptOnlyOnThisPc()
        {
            var s = new AgentSession { Source = "claude", Project = "milo", State = "working", StartedUtc = T0, LastUtc = T0 + 600, LastPrompt = "fix it", Prompts = 2 };
            foreach (var t in new[] { "Edit", "Edit", "Bash", "Read", "Grep" }) s.AddTool(t);
            foreach (var f in new[] { "A.cs", "B.cs", "C.cs" }) s.AddFile(f);
            var l = ShiftView.Summary(s, true, T0 + 900);
            Assert.Equal(2, l.Length, "two lines");
            Assert.Equal("Working: Grep · \u201Cfix it\u201D", l[0], "line 1");
            Assert.Equal("3 files (C.cs, B.cs +1) · 5 tool calls (Edit 2, Bash 1, Grep 1) · 2 prompts · for 15 min", l[1], "line 2");
            Assert.Equal(string.Join("|", l), string.Join("|", ShiftView.Summary(s.Clone(), true, T0 + 900)), "same input, same lines");
            Assert.False(ShiftView.Summary(s, false, T0 + 900)[0].Contains("fix it"), "no prompt when asked not to");

            s.NeedsApproval = true; s.ApprovalTool = "Bash";
            Assert.True(ShiftView.Summary(s, false, T0)[0] == "Needs your approval for Bash", "approval line");
            var empty = new AgentSession { Source = "codex", Project = "x" };
            Assert.Equal("Nothing done yet", ShiftView.Summary(empty, true, T0)[1], "nothing yet");
        }

        [Test]
        static void Json_HasCountsButNoPromptsOrPaths()
        {
            var tr = new ShiftTracker();
            tr.Feed(Hook("UserPromptSubmit", extra: new object[] { "prompt", "my secret plan" }), T0);
            tr.Feed(Hook("PermissionRequest", extra: new object[] { "tool_name", "Bash" }), T0 + 1);
            string json = ShiftView.Build(tr.Snapshot(), null, T0 + 2).ToJson();
            Assert.False(json.Contains("secret"), "no prompt");
            Assert.False(json.Contains(@"C:\\code") || json.Contains(@"C:\code"), "no path");
            Assert.True(json.Contains("\"needsApproval\":1"), json);
            Assert.True(json.Contains("\"project\":\"milo\""), json);
        }

        // ------------------------------------------------------------------ Codex
        static readonly string[] NewFormat =
        {
            "{\"timestamp\":\"2026-12-12T10:00:00Z\",\"type\":\"session_meta\",\"payload\":{\"id\":\"0199aa11-2222-3333-4444-555566667777\",\"timestamp\":\"2026-12-12T10:00:00Z\",\"cwd\":\"C:\\\\code\\\\site\"}}",
            "{\"timestamp\":\"2026-12-12T10:00:01Z\",\"type\":\"response_item\",\"payload\":{\"type\":\"message\",\"role\":\"user\",\"content\":[{\"type\":\"input_text\",\"text\":\"<environment_context>cwd</environment_context>\"}]}}",
            "{\"timestamp\":\"2026-12-12T10:00:02Z\",\"type\":\"response_item\",\"payload\":{\"type\":\"message\",\"role\":\"user\",\"content\":[{\"type\":\"input_text\",\"text\":\"add dark mode\"}]}}",
            "{\"timestamp\":\"2026-12-12T10:00:02Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"user_message\",\"message\":\"add dark mode\"}}",
            "not json at all {",
            "{\"timestamp\":\"2026-12-12T10:00:03Z\",\"type\":\"response_item\",\"payload\":{\"type\":\"function_call\",\"name\":\"shell\",\"arguments\":\"{\\\"command\\\":[\\\"ls\\\"]}\"}}",
            "{\"timestamp\":\"2026-12-12T10:00:04Z\",\"type\":\"response_item\",\"payload\":{\"type\":\"custom_tool_call\",\"name\":\"apply_patch\",\"input\":\"*** Begin Patch\\n*** Update File: src/theme.css\\n@@\\n*** Add File: src\\\\dark.js\\n*** End Patch\"}}",
            "{\"timestamp\":\"2026-12-12T10:00:05Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"exec_approval_request\",\"command\":[\"rm\",\"-rf\",\"x\"]}}",
        };

        [Test]
        static void Codex_ParsesNewFormat_SkipsInjectedContext_AndBrokenLines()
        {
            var c = CodexRollout.Parse(NewFormat);
            Assert.Equal("0199aa11", c.Id, "short id");
            Assert.Equal(@"C:\code\site", c.Cwd, "cwd");
            Assert.Equal(1, c.Prompts, "one prompt, not the duplicate or the injected context");
            Assert.Equal("add dark mode", c.LastPrompt, "prompt");
            Assert.Equal(2, c.ToolCalls, "shell + apply_patch");
            Assert.Equal("theme.css,dark.js", string.Join(",", c.Files), "patched file names only");
            Assert.True(c.NeedsApproval, "pending approval");
            Assert.Equal("shell", c.ApprovalTool, "approval tool");
            Assert.Equal(CodexRollout.ParseTs("2026-12-12T10:00:05Z"), c.LastUtc, "last ts");

            var later = NewFormat.Concat(new[] { "{\"timestamp\":\"2026-12-12T10:00:09Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"exec_command_begin\"}}",
                                                 "{\"timestamp\":\"2026-12-12T10:00:10Z\",\"type\":\"event_msg\",\"payload\":{\"type\":\"task_complete\"}}" });
            var d = CodexRollout.Parse(later);
            Assert.False(d.NeedsApproval, "approved once the command ran");
            Assert.Equal("done", d.State, "task complete");
        }

        [Test]
        static void Codex_ParsesOldFormat_AndIdFromFileName()
        {
            var lines = new[]
            {
                "{\"id\":\"deadbeef-0000-1111-2222-333344445555\",\"timestamp\":\"2026-12-12T09:00:00Z\",\"instructions\":null}",
                "{\"type\":\"message\",\"role\":\"user\",\"content\":[{\"type\":\"input_text\",\"text\":\"hello\"}]}",
                "{\"type\":\"local_shell_call\",\"action\":{}}",
            };
            var c = CodexRollout.Parse(lines);
            Assert.Equal("deadbeef", c.Id, "id from header");
            Assert.Equal(1, c.Prompts, "prompt"); Assert.Equal(1, c.Tools["shell"], "shell");
            Assert.Equal("0199bb22", CodexRollout.Parse(new string[0], @"C:\x\rollout-2026-12-12T10-00-00-0199BB22-2222-3333-4444-555566667777.jsonl").Id, "id from file name");
            Assert.Equal(null, CodexRollout.Parse(null).Id, "nothing");
        }

        [Test]
        static void CodexScanner_FindsFreshFiles_OldOnesOnlyWhileCodexRuns()
        {
            string root = Path.Combine(Path.GetTempPath(), "milo-codex-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                long now = Journal.NowUnix();
                DateTime local = DateTime.Now;
                string day = Path.Combine(root, local.ToString("yyyy"), local.ToString("MM"), local.ToString("dd"));
                Directory.CreateDirectory(day);
                string fresh = Path.Combine(day, "rollout-a-0199aa11-2222-3333-4444-555566667777.jsonl");
                string older = Path.Combine(day, "rollout-b-0299aa11-2222-3333-4444-555566667777.jsonl");
                File.WriteAllLines(fresh, NewFormat);
                File.WriteAllLines(older, new[] { "{\"type\":\"session_meta\",\"payload\":{\"id\":\"0299aa11-2222-3333-4444-555566667777\",\"cwd\":\"C:\\\\code\\\\api\"}}" });
                File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddHours(-1));

                var sc = new CodexScanner(root);
                Assert.Equal("0199aa11", string.Join(",", sc.Scan(now, false).Select(s => s.Id)), "codex not running: only the fresh one");
                Assert.Equal(2, sc.Scan(now, true).Count, "codex running: the hour-old one too");
                Assert.Equal(0, new CodexScanner(Path.Combine(root, "missing")).Scan(now, true).Count, "no folder, no sessions");

                var tr = new ShiftTracker();
                var ch = tr.UpdateCodex(sc.Scan(now, true), now);
                Assert.Equal(2, ch.Count(x => x.Kind == "start"), "two starts");
                Assert.Equal(1, ch.Count(x => x.Kind == "approval"), "pending approval reported");
                Assert.Equal(0, tr.UpdateCodex(sc.Scan(now, true), now + 30).Count, "no repeats");
                var gone = tr.UpdateCodex(sc.Scan(now, false), now + 60);
                Assert.Equal("0299aa11", gone.Single().Session, "dropped out = finished");
                Assert.Equal("site", tr.Snapshot()[0].Project, "project from cwd");
            }
            finally { try { Directory.Delete(root, true); } catch { } }
        }

        // ------------------------------------------------------------------ journal + /shift
        [Test]
        static void Journal_RecordsTransitions_AndShiftCommandShowsThem()
        {
            string dir = Path.Combine(Path.GetTempPath(), "milo-shift-test-" + Guid.NewGuid().ToString("N"));
            var j = new Journal(Path.Combine(dir, "journal.db"));
            try
            {
                bool paused = false;
                var rec = new JournalRecorder(j, null, t => paused);
                var tr = new ShiftTracker();
                long now = Journal.NowUnix();
                foreach (var c in tr.Feed(Hook("SessionStart", "oldoldol", @"C:\code\old"), now - 600)) rec.Event(c.ToJournal());
                foreach (var c in tr.Feed(Hook("SessionEnd", "oldoldol", @"C:\code\old"), now - 500)) rec.Event(c.ToJournal());
                foreach (var c in tr.Feed(Hook("PreToolUse", extra: new object[] { "tool_name", "Edit", "tool_input", P("file_path", @"C:\code\milo\Shift.cs") }), now - 100)) rec.Event(c.ToJournal());
                foreach (var c in tr.Feed(Hook("PermissionRequest", extra: new object[] { "tool_name", "Bash" }), now - 50)) rec.Event(c.ToJournal());
                paused = true;
                foreach (var c in tr.Feed(Hook("SessionStart", "privpriv", @"C:\code\hidden"), now - 10)) Assert.False(rec.Event(c.ToJournal()), "nothing while /private");

                var rows = j.Events(now - 3600, now + 1, "shift");
                Assert.Equal("claude start,claude finish,claude start,claude approval", string.Join(",", rows.Select(r => r.Detail)), "rows");
                Assert.Equal("abcdef12", rows[3].Session, "session id");

                var m = ShiftView.FromJournal(j, true, tr.Snapshot(), now);
                Assert.Equal("abcdef12", m.Journal[0].Session, "the live session's rows come first");
                Assert.Equal("milo · Claude Code needed approval", m.ToRows().First(r => r.Section == null && r.Right != null && r.Sub == null).Main, "journal row");

                var ctx = new CommandContext { Recorder = rec, Shift = tr, NowLocal = Journal.FromUnix(now).ToLocalTime(), Settings = new Settings() };
                string text = Commands.Run("/shift", ctx);
                Assert.True(text.StartsWith("Agent shift · 1 needs approval."), text);
                Assert.True(text.Contains("Needs your approval for Bash") && text.Contains("1 file (Shift.cs)"), text);
                Assert.True(Commands.HelpText().Contains("/shift"), "listed in /help");

                var off = ShiftView.FromJournal(j, false, new List<AgentSession>(), now);
                Assert.Equal(0, off.Journal.Count, "journal switched off: no rows shown");
                Assert.True(off.Message != null, "says nothing is running");
            }
            finally { j.Dispose(); try { Directory.Delete(dir, true); } catch { } }
        }

        [Test]
        static void Card_CapsSessions()
        {
            var list = Enumerable.Range(0, 9).Select(i => new AgentSession { Source = "claude", Session = "s" + i, Project = "p" + i, LastUtc = T0 }).ToList();
            var rows = ShiftView.Build(list, null, T0).ToRows();
            Assert.Equal(ShiftView.MaxCardSessions, rows.Count(r => r.Section == null && r.Main.StartsWith("p")), "capped");
            Assert.True(rows.Any(r => r.Main == "+3 more"), "says how many more");
        }
    }
}
