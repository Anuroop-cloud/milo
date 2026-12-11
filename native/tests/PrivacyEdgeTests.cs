// PrivacyEdgeTests.cs — edge cases of the privacy controls and the commands around them: exclude-list matching (case,
// process name vs title, blank entries, an explicit empty list), /forget all through the command, unknown /commands
// never leaving the PC, and /recap and /resume with the journal switched off. Journals live under %TEMP%; nothing here
// touches %APPDATA%\Milo or %LOCALAPPDATA%\Milo (CommandContext.Save is a counter, the brain is a fake delegate).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Web.Script.Serialization;

namespace Milo.Tests
{
    static class PrivacyEdgeTests
    {
        const long T0 = 1796000000;   // a fixed moment (Nov 2026)

        static Journal NewJournal()
        {
            string dir = Path.Combine(Path.GetTempPath(), "milo-privacy-test-" + Guid.NewGuid().ToString("N"));
            return new Journal(Path.Combine(dir, "journal.db"));
        }

        static void Cleanup(Journal j)
        {
            j.Dispose();
            try { Directory.Delete(Path.GetDirectoryName(j.FilePath), true); } catch { }
        }

        static JournalSample At(long t, string app, string title) { return new JournalSample { NowUtc = t, App = app, Title = title, IdleSeconds = 1 }; }

        /// <summary>Settings as Settings.Load() would build them from this settings.json text (without reading any real file).</summary>
        static Settings FromJson(string json)
        {
            var fix = typeof(Settings).GetMethod("Fix", BindingFlags.NonPublic | BindingFlags.Static);
            Assert.True(fix != null, "Settings.Fix exists");
            return (Settings)fix.Invoke(null, new object[] { new JavaScriptSerializer().Deserialize<Settings>(json) });
        }

        // ------------------------------------------------------------------ exclude list
        [Test]
        static void Exclude_IsCaseInsensitive_AndMatchesProcessNameOrTitle()
        {
            var d = new JournalSampler(JournalSampler.DefaultExclude);
            Assert.True(d.IsExcluded("keepass", "Database.kdbx"), "process name, different case");
            Assert.True(d.IsExcluded("KEEPASSXC", "x"), "process name contains an entry");
            Assert.True(d.IsExcluded("chrome", "New tab - google chrome (incognito)"), "title, lower case");
            Assert.True(d.IsExcluded(null, "Private browsing - Firefox"), "title only, no process name");
            Assert.False(d.IsExcluded("Code", "privacy.md - milo"), "a near miss is not excluded");
            Assert.False(d.IsExcluded(null, null), "nothing to match");

            var custom = new JournalSampler(new[] { "slack" });
            Assert.True(custom.IsExcluded("Slack", "general"), "custom entry matches the process name");
            Assert.True(custom.IsExcluded("chrome", "Slack | general - Google Chrome"), "...or the window title");
            Assert.False(custom.IsExcluded("KeePass", "Database.kdbx"), "a custom list replaces the defaults");
        }

        [Test]
        static void Exclude_BlankEntriesAreIgnored_AndEntriesAreTrimmed()
        {
            var s = new JournalSampler(new[] { "", "   ", null, "  Discord  " });
            Assert.False(s.IsExcluded("Code", "a.cs - milo"), "an empty entry must not match every window");
            Assert.True(s.IsExcluded("Discord", "friends"), "a padded entry still matches");
            Assert.True(s.IsExcluded("chrome", "Discord | #general"), "...in titles too");
            Assert.False(new JournalSampler(null).IsExcluded("KeePass", "x"), "a null list excludes nothing (and doesn't throw)");
        }

        [Test]
        static void Exclude_MatchesTheFullTitle_NotOnlyTheStored200Chars()
        {
            var j = NewJournal();
            try
            {
                var r = new JournalRecorder(j, JournalSampler.DefaultExclude, null);
                string longTitle = new string('a', 300) + " - [InPrivate] - Microsoft Edge";
                var d = r.Tick(At(T0, "msedge", longTitle));
                Assert.Equal(SampleAction.Skip, d.Action, "skipped");
                Assert.Equal("excluded", d.Reason, "because it is excluded");
                Assert.Equal(0L, j.CountSpans(), "no row even though the marker is past the 200-char cut");
            }
            finally { Cleanup(j); }
        }

        [Test]
        static void Settings_ExplicitEmptyExcludeList_IsKept_MissingListGetsDefaults()
        {
            var empty = FromJson("{\"JournalExclude\":[]}");
            Assert.Equal(0, empty.JournalExclude.Length, "an explicit [] is the user's choice");
            var missing = FromJson("{\"Name\":\"x\"}");
            Assert.Equal(JournalSampler.DefaultExclude.Length, missing.JournalExclude.Length, "a missing key gets the defaults");
            Assert.True(missing.JournalExclude.Contains("InPrivate"), "defaults include InPrivate");
            var mine = FromJson("{\"JournalExclude\":[\"Steam\"]}");
            Assert.Equal("Steam", string.Join(",", mine.JournalExclude), "a custom list is kept as is");

            var j = NewJournal();
            try
            {
                var r = new JournalRecorder(j, empty.JournalExclude, null);
                r.Tick(At(T0, "msedge", "page - [InPrivate] - Microsoft Edge"));
                Assert.Equal(1L, j.CountSpans(), "with an empty exclude list nothing is excluded");
            }
            finally { Cleanup(j); }
        }

        // ------------------------------------------------------------------ /forget all through the command
        [Test]
        static void Commands_ForgetAll_EmptiesEveryTable_AndRecordingContinues()
        {
            var j = NewJournal();
            try
            {
                var st = new Settings(); int saves = 0;
                var ctx = new CommandContext
                {
                    Settings = st, NowLocal = Journal.FromUnix(T0).ToLocalTime(), Save = delegate { saves++; },
                    Recorder = new JournalRecorder(j, st.JournalExclude, t => st.JournalPausedAt(t))
                };
                j.InsertSpan(T0 - 40 * 86400L, T0 - 40 * 86400L + 60, "Code", "old", "milo");
                j.InsertSpan(T0 - 600, T0 - 60, "Code", "recent", "milo");
                j.RecordEvent(new JournalEvent("commit", T0 - 300, "milo", null));
                j.InsertFocusSession(new FocusRecord { StartUtc = T0 - 3000, EndUtc = T0 - 1500, PlannedMin = 25, FocusedMin = 25, Completed = true });

                string reply = Commands.Run("/forget all", ctx);
                Assert.True(reply.StartsWith("Forgot everything"), "reply: " + reply);
                Assert.True(reply.Contains("deleted 4 entries"), "two spans, one event, one focus session: " + reply);
                Assert.Equal(0L, j.CountSpans() + j.CountEvents(), "spans and events gone");
                Assert.Equal(0, j.FocusSessions(0, long.MaxValue).Count, "focus sessions gone");
                Assert.Equal(0, saves, "settings untouched (the growth meter is not journal data)");

                Assert.True(Commands.Run("/forget everything", ctx).StartsWith("Forgot everything: deleted 0 entries"), "'everything' is the same, and is idempotent");
                ctx.Recorder.Tick(At(T0 + 60, "Code", "after"));
                Assert.Equal(1L, j.CountSpans(), "recording continues after /forget all");
            }
            finally { Cleanup(j); }
        }

        // ------------------------------------------------------------------ unknown /commands stay on the PC
        [Test]
        static void Commands_Unknown_NeverRunsAnythingAsync_AndAlwaysReplies()
        {
            var j = NewJournal();
            try
            {
                int resumes = 0, recaps = 0, saves = 0;
                var st = new Settings();
                var ctx = new CommandContext
                {
                    Settings = st, NowLocal = Journal.FromUnix(T0).ToLocalTime(), Save = delegate { saves++; },
                    Recorder = new JournalRecorder(j, st.JournalExclude, t => st.JournalPausedAt(t)),
                    ResumeAsync = delegate { resumes++; }, RecapAsync = delegate { recaps++; }
                };
                foreach (var text in new[] { "/what is the weather", "/rec", "/recapx", "/resume2", "/forgetall", "  /Tell me a joke", "//recap" })
                {
                    Assert.True(Commands.IsCommand(text), "'" + text + "' is a command, so the bar never sends it to the brain");
                    string reply = Commands.Run(text, ctx);
                    Assert.True(reply != null && reply.StartsWith("I don't know /"), "'" + text + "' gets a reply right away: " + reply);
                    Assert.True(reply.Contains("never sent to the AI"), "the help says so");
                }
                Assert.Equal(0, resumes + recaps, "no async work (no brain call, no card) for unknown commands");
                Assert.Equal(0, saves, "no settings written");
                Assert.Equal(0L, j.CountSpans() + j.CountEvents(), "nothing written to the journal");
                string longName = Commands.Run("/" + new string('x', 100), ctx);
                Assert.True(longName.StartsWith("I don't know /" + new string('x', 24) + "\u2026."), "a long unknown name is shortened: " + longName.Substring(0, 40));

                Assert.Equal(null, Commands.Run("/RECAP", ctx), "known names are case-insensitive (recap replies later)");
                Assert.Equal(1, recaps, "...and /RECAP ran the recap once");
            }
            finally { Cleanup(j); }
        }

        // ------------------------------------------------------------------ journal switched off
        static RepoInfo OpenRepo(string name, long nowUtc)
        {
            return new RepoInfo { Name = name, Folder = name, Path = @"C:\code\" + name, Branch = "main", Changed = 3, Ahead = 1, HasUpstream = true,
                                  LastTouchedUtc = Journal.FromUnix(nowUtc - 3600), LastCommitUtc = Journal.FromUnix(nowUtc - 3600) };
        }

        [Test]
        static void Recap_JournalOff_IgnoresExistingRows_AndNeverCallsTheAI()
        {
            var j = NewJournal();
            try
            {
                long now = Journal.ToUnix(new DateTime(2026, 12, 10, 18, 0, 0, DateTimeKind.Utc));
                j.InsertSpan(now - 7200, now - 3600, "Code", "a.cs - SECRETPROJ", "SECRETPROJ");
                j.RecordEvent(new JournalEvent("commit", now - 3000, "SECRETPROJ", null));
                j.RecordEvent(new JournalEvent("claude", now - 2000, "SECRETPROJ", "working") { Session = "abcd1234" });
                j.InsertFocusSession(new FocusRecord { StartUtc = now - 5000, EndUtc = now - 3500, PlannedMin = 25, FocusedMin = 25, Completed = true });
                var st = new Settings { Journal = false, SendWindowTitles = true };
                var repos = new List<RepoInfo> { OpenRepo("widget", now) };

                var d = RecapCompactor.Gather(j, repos, st, now, TimeZoneInfo.Utc);
                Assert.False(d.JournalOn, "journal off");
                Assert.Equal(0L, d.TrackedSeconds, "no tracked time from old rows");
                Assert.Equal(0, d.TotalCommits + d.ClaudeSessions + d.FocusMin, "no commits, sessions or focus from old rows");
                Assert.Equal(1, d.OpenRepos.Count, "repo status still known");

                int est, kept, dropped;
                string prompt = RecapCompactor.Compact(d, st.RecapInputTokenBudget, out est, out kept, out dropped);
                Assert.True(prompt.Contains("Journal off"), "the prompt says the journal is off");
                Assert.False(prompt.Contains("SECRETPROJ"), "nothing from the journal reaches the prompt");

                int calls = 0;
                RecapAi ai = delegate (string sys, string user, int max, int ms, out long i, out long o) { calls++; i = o = 0; return "a\nb\nc\nd\ne"; };
                var r = RecapService.Run(d, st.RecapInputTokenBudget, st.RecapOutputTokens, ai, null);
                Assert.Equal(0, calls, "no brain call when the journal is off and there is no activity to word");
                Assert.Equal("empty", r.Reason, "reason");
                Assert.Equal(5, r.Lines.Length, "still five lines");
                Assert.True(r.Lines[0].Contains("journal is off"), "says why: " + r.Lines[0]);
                Assert.True(r.Text.Contains("widget"), "and still reports open repos: " + r.Text);

                var none = RecapCompactor.Gather(null, null, new Settings(), now, TimeZoneInfo.Utc);
                Assert.False(none.JournalOn, "no journal at all counts as off");

                // through the command (no Milo: rule-based, no AI)
                var ctx = new CommandContext { Settings = st, Recorder = new JournalRecorder(j, null, null), Repos = repos, NowLocal = Journal.FromUnix(now).ToLocalTime() };
                string text = Commands.Run("/recap", ctx);
                Assert.Equal(5, text.Split('\n').Length, "five lines: " + text);
                Assert.False(text.Contains("SECRETPROJ"), "no journal data in the command reply");
            }
            finally { Cleanup(j); }
        }

        [Test]
        static void Resume_Command_JournalOff_ShowsOnlyRepos()
        {
            var j = NewJournal();
            try
            {
                long now = T0;
                j.InsertSpan(now - 3600, now - 600, "Code", "a.cs - SECRETPROJ", "SECRETPROJ");
                var st = new Settings { Journal = false };
                var ctx = new CommandContext { Settings = st, Recorder = new JournalRecorder(j, null, null), Repos = new List<RepoInfo> { OpenRepo("widget", now) },
                                               NowLocal = Journal.FromUnix(now).ToLocalTime() };
                string text = Commands.Run("/resume", ctx);
                Assert.True(text.Contains("switched off"), "says the journal is off: " + text);
                Assert.False(text.Contains("SECRETPROJ"), "old rows aren't shown");
                Assert.True(text.Contains("widget"), "open repos still listed: " + text);
            }
            finally { Cleanup(j); }
        }
    }
}
