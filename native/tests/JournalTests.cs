// JournalTests.cs — the local work journal and its privacy controls. Every test uses its own temp journal.db under
// %TEMP%; none touches %LOCALAPPDATA%\Milo\journal.db or %APPDATA%\Milo\settings.json (CommandContext.Save is a no-op here).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Milo.Tests
{
    static class JournalTests
    {
        const long T0 = 1796000000;   // a fixed moment (Nov 2026), so tests never depend on the clock

        static Journal NewJournal()
        {
            string dir = Path.Combine(Path.GetTempPath(), "milo-journal-test-" + Guid.NewGuid().ToString("N"));
            return new Journal(Path.Combine(dir, "journal.db"));
        }

        static void Cleanup(Journal j)
        {
            j.Dispose();
            try { Directory.Delete(Path.GetDirectoryName(j.FilePath), true); } catch { }
        }

        static JournalRecorder Rec(Journal j) { return new JournalRecorder(j, JournalSampler.DefaultExclude, null); }

        static JournalSample At(long t, string app, string title, double idle = 1)
        {
            return new JournalSample { NowUtc = t, App = app, Title = title, IdleSeconds = idle };
        }

        static List<JournalSpan> AllSpans(Journal j) { return j.Spans(0, long.MaxValue); }
        static List<JournalEvent> AllEvents(Journal j) { return j.Events(0, long.MaxValue); }

        /// <summary>Every text value in every table.</summary>
        static List<string> AllText(Journal j)
        {
            var t = new List<string>();
            t.AddRange(j.Db.Query("SELECT app, title, COALESCE(project, '') FROM spans", r => r.Text(0) + "\u0001" + r.Text(1) + "\u0001" + r.Text(2)));
            t.AddRange(j.Db.Query("SELECT kind, COALESCE(project, ''), COALESCE(detail, ''), COALESCE(session, '') FROM events",
                                  r => r.Text(0) + "\u0001" + r.Text(1) + "\u0001" + r.Text(2) + "\u0001" + r.Text(3)));
            return t;
        }

        static bool FileContains(string path, string needle)
        {
            foreach (var p in new[] { path, path + "-wal" })
            {
                if (!File.Exists(p)) continue;
                byte[] hay;
                using (var fs = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var ms = new MemoryStream()) { fs.CopyTo(ms); hay = ms.ToArray(); }
                foreach (var enc in new Encoding[] { Encoding.UTF8, Encoding.Unicode })
                    if (IndexOf(hay, enc.GetBytes(needle)) >= 0) return true;
            }
            return false;
        }

        static int IndexOf(byte[] hay, byte[] needle)
        {
            for (int i = 0; i + needle.Length <= hay.Length; i++)
            {
                int k = 0;
                while (k < needle.Length && hay[i + k] == needle[k]) k++;
                if (k == needle.Length) return i;
            }
            return -1;
        }

        // ------------------------------------------------------------------ storage
        [Test]
        static void Migration_FreshFile_CreatesSchema_AndReopenKeepsData()
        {
            var j = NewJournal();
            string path = j.FilePath;
            try
            {
                Assert.Equal(Journal.SchemaVersion, j.UserVersion, "user_version on a fresh file");
                Assert.Equal("wal", j.Db.ScalarText("PRAGMA journal_mode"), "journal mode");
                Assert.Equal(1L, j.Db.ScalarInt64("PRAGMA secure_delete"), "secure_delete");
                j.InsertSpan(T0, T0 + 15, "Code", "a", "milo");
                j.Dispose();
                j = new Journal(path);
                Assert.Equal(Journal.SchemaVersion, j.UserVersion, "user_version after reopen");
                Assert.Equal(1L, j.CountSpans(), "rows survive reopen");
            }
            finally { Cleanup(j); }
        }

        [Test]
        static void Sqlite_RoundTripsUtf8_EmptyAndNull()
        {
            var j = NewJournal();
            try
            {
                j.InsertSpan(T0, T0, "Code", "caf\u00E9 \uD83D\uDE80 \u65E5\u672C 'quote\" ; DROP TABLE spans; --", null);
                j.InsertSpan(T0 + 1, T0 + 1, "explorer", "", null);
                var s = AllSpans(j);
                Assert.Equal(2, s.Count, "rows (the SQL-looking title is just data)");
                Assert.Equal("caf\u00E9 \uD83D\uDE80 \u65E5\u672C 'quote\" ; DROP TABLE spans; --", s[0].Title, "utf-8 title");
                Assert.Equal("", s[1].Title, "empty string stays empty (not NULL)");
                Assert.True(s[0].Project == null, "NULL project");
            }
            finally { Cleanup(j); }
        }

        // ------------------------------------------------------------------ sampling
        [Test]
        static void SameAppAndTitle_ExtendsOneSpan()
        {
            var j = NewJournal();
            try
            {
                var r = Rec(j);
                for (int i = 0; i < 8; i++) r.Tick(At(T0 + i * 15, "Code", "Journal.cs - milo - Visual Studio Code"));
                var s = AllSpans(j);
                Assert.Equal(1, s.Count, "one span");
                Assert.Equal(T0, s[0].StartUtc, "start");
                Assert.Equal(T0 + 105, s[0].EndUtc, "end = last sample");
            }
            finally { Cleanup(j); }
        }

        [Test]
        static void AppOrTitleChange_StartsNewSpan_PreviousEndsAtSwitch()
        {
            var j = NewJournal();
            try
            {
                var r = Rec(j);
                r.Tick(At(T0, "Code", "a.cs - milo"));
                r.Tick(At(T0 + 15, "Code", "a.cs - milo"));
                r.Tick(At(T0 + 30, "chrome", "Docs"));
                r.Tick(At(T0 + 45, "chrome", "Other tab"));
                var s = AllSpans(j);
                Assert.Equal(3, s.Count, "three spans");
                Assert.Equal(T0 + 30, s[0].EndUtc, "first span runs until the switch");
                Assert.Equal(T0 + 45, s[1].EndUtc, "second span runs until the title changed");
            }
            finally { Cleanup(j); }
        }

        [Test]
        static void GapLongerThanMax_StartsNewSpan()
        {
            var j = NewJournal();
            try
            {
                var r = Rec(j);
                r.Tick(At(T0, "Code", "x"));
                r.Tick(At(T0 + 15, "Code", "x"));
                r.Tick(At(T0 + 600, "Code", "x"));   // the PC slept in between
                var s = AllSpans(j);
                Assert.Equal(2, s.Count, "no span across the gap");
                Assert.Equal(T0 + 15, s[0].EndUtc, "first span ends at its last sample");
            }
            finally { Cleanup(j); }
        }

        [Test]
        static void TitleIsTruncatedTo200()
        {
            var j = NewJournal();
            try
            {
                Rec(j).Tick(At(T0, "Code", new string('x', 500)));
                Assert.Equal(200, AllSpans(j)[0].Title.Length, "title length");
            }
            finally { Cleanup(j); }
        }

        [Test]
        static void Idle_RecordsNoRows_EmitsIdleEvents_AndTrimsSpan()
        {
            var j = NewJournal();
            try
            {
                var r = Rec(j);
                const long lastInput = T0 + 160, back = T0 + 410;
                for (long t = T0; t <= T0 + 600; t += 15)
                {
                    double idle = t <= T0 + 150 ? 2 : t < back ? t - lastInput : Math.Min(t - back, 3);   // typing again after "back"
                    r.Tick(At(t, "Code", "x", idle));
                }
                var s = AllSpans(j);
                Assert.Equal(2, s.Count, "a span before and after the idle period");
                Assert.Equal(lastInput, s[0].EndUtc, "span trimmed back to the last input");
                Assert.True(s[1].StartUtc >= back, "second span starts after input resumed");
                var ev = AllEvents(j);
                Assert.Equal(2, ev.Count, "idle_start + idle_end");
                Assert.Equal("idle_start", ev[0].Kind, "first event");
                Assert.Equal(lastInput, ev[0].TsUtc, "idle_start at the last input");
                Assert.Equal("idle_end", ev[1].Kind, "second event");
                Assert.True(ev[1].TsUtc >= back && ev[1].TsUtc <= back + 15, "idle_end when input resumed");
            }
            finally { Cleanup(j); }
        }

        [Test]
        static void Locked_RecordsNothing()
        {
            var j = NewJournal();
            try
            {
                var r = Rec(j);
                for (int i = 0; i < 20; i++)
                {
                    var s = At(T0 + i * 15, "Code", "x", i * 15);   // idle keeps growing while locked: still no idle rows
                    s.Locked = true;
                    Assert.Equal(SampleAction.Skip, r.Tick(s).Action, "locked sample skipped");
                }
                r.Tick(At(T0 + 400, "LockApp", "Windows Default Lock Screen"));
                Assert.Equal(0L, j.CountSpans(), "no spans");
                Assert.Equal(0L, j.CountEvents(), "no events");
            }
            finally { Cleanup(j); }
        }

        [Test]
        static void Excluded_LeavesNoRow_AndNoTraceAnywhere()
        {
            var j = NewJournal();
            string path = j.FilePath;
            try
            {
                var r = Rec(j);
                r.Tick(At(T0, "Code", "a.cs - milo"));
                r.Tick(At(T0 + 15, "firefox", "TOPSECRET-ALPHA \u2014 Mozilla Firefox Private Browsing"));
                r.Tick(At(T0 + 30, "msedge", "TOPSECRET-GAMMA - [InPrivate] - Microsoft Edge"));
                r.Tick(At(T0 + 45, "KeePass", "TOPSECRET-BETA.kdbx"));
                r.Tick(At(T0 + 60, "1Password", "Vault"));
                r.Tick(At(T0 + 75, "Code", "a.cs - milo"));
                var s = AllSpans(j);
                Assert.Equal(2, s.Count, "only the two Code spans (the excluded windows ended the first one)");
                Assert.True(s.All(x => x.App == "Code"), "no excluded app recorded");
                foreach (var text in AllText(j))
                    foreach (var bad in new[] { "TOPSECRET", "KeePass", "firefox", "msedge", "1Password", "Private Browsing", "InPrivate" })
                        Assert.False(text.IndexOf(bad, StringComparison.OrdinalIgnoreCase) >= 0, "no trace of '" + bad + "' in any column");
                j.Dispose();
                Assert.False(FileContains(path, "TOPSECRET"), "excluded title bytes not in the database file");
                Assert.False(FileContains(path, "KeePass"), "excluded app bytes not in the database file");
            }
            finally { Cleanup(j); }
        }

        [Test]
        static void SelfAndNoWindow_RecordNothing()
        {
            var j = NewJournal();
            try
            {
                var r = Rec(j);
                var s = At(T0, "Milo", "Milo"); s.Self = true;
                Assert.Equal("self", r.Tick(s).Reason, "Milo's own window");
                Assert.Equal("none", r.Tick(At(T0 + 15, "", "")).Reason, "no foreground window");
                Assert.Equal(0L, j.CountSpans(), "no spans");
            }
            finally { Cleanup(j); }
        }

        [Test]
        static void Private_RecordsNothing_ButMarksThePause()
        {
            var j = NewJournal();
            try
            {
                bool priv = false;
                var r = new JournalRecorder(j, JournalSampler.DefaultExclude, t => priv);
                r.Tick(At(T0, "Code", "x"));
                priv = true; r.PrivacyMarker(true, T0 + 10);
                for (int i = 1; i <= 10; i++) Assert.Equal("private", r.Tick(At(T0 + i * 15, "Code", "PRIVATE-WORK")).Reason, "private sample skipped");
                Assert.False(r.Event(new JournalEvent("lock", T0 + 100, null, null)), "events dropped while private");
                Assert.False(r.Claude("working", "milo", "s1", T0 + 101), "claude dropped while private");
                priv = false; r.PrivacyMarker(false, T0 + 200);
                r.Tick(At(T0 + 210, "Code", "x"));
                var s = AllSpans(j);
                Assert.Equal(2, s.Count, "before + after only");
                Assert.True(s.All(x => x.Title != "PRIVATE-WORK"), "nothing from the private period");
                var kinds = AllEvents(j).Select(e => e.Kind).ToArray();
                Assert.Equal("private_on,private_off", string.Join(",", kinds), "only the pause markers");
            }
            finally { Cleanup(j); }
        }

        [Test]
        static void Private_Timed_ExpiresAndResumes()
        {
            var j = NewJournal();
            try
            {
                var st = new Settings();
                var ctx = new CommandContext { Settings = st, NowLocal = Journal.FromUnix(T0).ToLocalTime() };
                var r = new JournalRecorder(j, st.JournalExclude, t => st.JournalPausedAt(t));
                ctx.Recorder = r;
                string reply = Commands.Run("/private 30m", ctx);
                Assert.True(reply.StartsWith("Journal paused until"), "reply: " + reply);
                Assert.Equal(T0 + 1800, st.JournalPrivateUntilUtc, "until");
                r.Tick(At(T0 + 60, "Code", "x"));
                Assert.Equal(0L, j.CountSpans(), "nothing while private");
                r.Tick(At(T0 + 1815, "Code", "x"));
                Assert.Equal(1L, j.CountSpans(), "recording again after it ran out");
                Assert.Equal("private_on,private_off", string.Join(",", AllEvents(j).Select(e => e.Kind).ToArray()), "markers");
            }
            finally { Cleanup(j); }
        }

        [Test]
        static void HourOfWork_FewSpansCoveringTheHour()
        {
            var j = NewJournal();
            try
            {
                var r = Rec(j);
                string[][] apps = { new[] { "Code", "Journal.cs - milo - Visual Studio Code" }, new[] { "chrome", "SQLite docs - Google Chrome" }, new[] { "WindowsTerminal", "pwsh" } };
                for (int i = 0; i < 240; i++)
                {
                    var a = apps[(i / 40) % 3];   // a switch every 10 minutes
                    r.Tick(At(T0 + i * 15, a[0], a[1], i % 7));
                }
                var s = AllSpans(j);
                long total = s.Sum(x => x.Seconds);
                Assert.Equal(6, s.Count, "six spans for six 10-minute stretches");
                Assert.True(total >= 3500 && total <= 3600, "spans cover about an hour (got " + total + " s)");
                Assert.Equal(0L, j.CountEvents(), "no idle events");
            }
            finally { Cleanup(j); }
        }

        [Test]
        static void ProjectFromTitle_MatchesKnownRepoFolder()
        {
            var folders = new[] { "milo", "other" };
            Assert.Equal("milo", JournalSampler.ProjectFromTitle("Journal.cs - milo - Visual Studio Code", folders), "vs code title");
            Assert.True(JournalSampler.ProjectFromTitle("milo's blog - Google Chrome", folders) == null, "no partial-word match");
            Assert.True(JournalSampler.ProjectFromTitle("x", null) == null, "no folders");
        }

        // ------------------------------------------------------------------ /forget and retention
        [Test]
        static void Forget_DeletesInside_ClipsStraddlers_DeletesEventsInRange()
        {
            var j = NewJournal();
            try
            {
                j.InsertSpan(1000, 1100, "A", "a", null);   // before
                j.InsertSpan(1150, 1250, "B", "b", null);   // straddles the start
                j.InsertSpan(1300, 1400, "C", "c", null);   // inside
                j.InsertSpan(1450, 1600, "D", "d", null);   // straddles the end
                j.InsertSpan(1700, 1800, "E", "e", null);   // after
                j.InsertSpan(900, 2000, "F", "f", null);    // covers the whole range
                foreach (long t in new long[] { 1100, 1200, 1350, 1499, 1500, 1600 }) j.RecordEvent(new JournalEvent("commit", t, "p", null));
                int trimmed;
                int deleted = j.Forget(1200, 1500, out trimmed);
                Assert.Equal(4, deleted, "C + 3 events deleted");
                Assert.Equal(3, trimmed, "B, D clipped and F split");
                var s = AllSpans(j);
                foreach (var x in s) Assert.True(x.EndUtc <= 1200 || x.StartUtc >= 1500, x.App + " no longer overlaps the range");
                Assert.False(s.Any(x => x.App == "C"), "C gone");
                Assert.Equal(1200L, s.First(x => x.App == "B").EndUtc, "B clipped at the start");
                Assert.Equal(1500L, s.First(x => x.App == "D").StartUtc, "D clipped at the end");
                var f = s.Where(x => x.App == "F").OrderBy(x => x.StartUtc).ToList();
                Assert.Equal(2, f.Count, "F split in two");
                Assert.Equal("900-1200,1500-2000", f[0].StartUtc + "-" + f[0].EndUtc + "," + f[1].StartUtc + "-" + f[1].EndUtc, "F parts");
                Assert.Equal("1100,1500,1600", string.Join(",", AllEvents(j).Select(e => e.TsUtc.ToString()).ToArray()), "events outside the range kept");
            }
            finally { Cleanup(j); }
        }

        [Test]
        static void Forget_OpenSpanDoesNotGrowBackOverTheRange()
        {
            var j = NewJournal();
            try
            {
                var r = Rec(j);
                for (int i = 0; i <= 120; i++) r.Tick(At(T0 + i * 15, "Code", "x"));       // 30 minutes
                int trimmed;
                r.Forget(T0 + 900, T0 + 1801, T0 + 1800, out trimmed);                      // "/forget 15m" at T0+1800
                Assert.Equal("forgotten", r.Tick(At(T0 + 1800, "Code", "x")).Reason, "a sample captured before the forget is dropped");
                Assert.False(r.Event(new JournalEvent("commit", T0 + 1000, "milo", null)), "a late event inside the range is dropped");
                r.Tick(At(T0 + 1815, "Code", "x"));
                foreach (var x in AllSpans(j)) Assert.True(x.EndUtc <= T0 + 900 || x.StartUtc >= T0 + 1801, "no span covers the forgotten range");
                Assert.Equal(2, AllSpans(j).Count, "the next sample started a new span");
            }
            finally { Cleanup(j); }
        }

        [Test]
        static void ForgetAll_ErasesTheBytesFromTheFile()
        {
            var j = NewJournal();
            string path = j.FilePath;
            try
            {
                var r = Rec(j);
                for (int i = 0; i < 10; i++) r.Tick(At(T0 + i * 15, "Code", "SECRET-PROJECT-ZEBRA - notes"));
                r.Claude("working", "ZEBRA-REPO", "abcd1234", T0 + 5);
                int trimmed;
                var range = Commands.ParseRange("all", DateTime.Now);
                Assert.True(r.Forget(range.FromUtc, range.ToUtc, T0 + 200, out trimmed) >= 2, "rows deleted");
                r.Tick(At(T0 + 400, "Code", "after"));
                Assert.Equal(1L, j.CountSpans(), "/forget all doesn't stop recording afterwards");
                int t2; r.Forget(range.FromUtc, range.ToUtc, T0 + 500, out t2);
                Assert.Equal(0L, j.CountSpans() + j.CountEvents(), "tables empty");
                j.Dispose();
                Assert.False(FileContains(path, "SECRET-PROJECT-ZEBRA"), "title bytes erased (secure_delete + WAL checkpoint)");
                Assert.False(FileContains(path, "ZEBRA-REPO"), "project bytes erased");
            }
            finally { Cleanup(j); }
        }

        [Test]
        static void Purge_RemovesOlderThan30Days_KeepsNewer()
        {
            var j = NewJournal();
            try
            {
                long now = T0, day = 86400, cutoff = now - 30 * day;
                j.InsertSpan(now - 40 * day, now - 40 * day + 60, "old", "o", null);
                j.InsertSpan(cutoff - 100, cutoff + 100, "edge", "e", null);
                j.InsertSpan(now - day, now - day + 60, "new", "n", null);
                j.RecordEvent(new JournalEvent("commit", now - 31 * day, "p", null));
                j.RecordEvent(new JournalEvent("commit", now - 29 * day, "p", null));
                Assert.Equal(2, j.Purge(30, now), "one span + one event removed");
                var s = AllSpans(j);
                Assert.Equal("edge,new", string.Join(",", s.Select(x => x.App).ToArray()), "kept spans");
                Assert.Equal(cutoff, s[0].StartUtc, "span crossing the cutoff clipped to it");
                Assert.Equal(1L, j.CountEvents(), "newer event kept");
            }
            finally { Cleanup(j); }
        }

        // ------------------------------------------------------------------ ranges and commands
        [Test]
        static void ParseRange_Cases()
        {
            var now = new DateTime(2026, 12, 12, 16, 0, 0, DateTimeKind.Local);
            long n = Journal.ToUnix(now);
            var r = Commands.ParseRange("15m", now);
            Assert.Equal(n - 900, r.FromUtc, "15m from"); Assert.Equal(n + 1, r.ToUtc, "15m to (includes now)");
            Assert.Equal(n - 7200, Commands.ParseRange("2h", now).FromUtc, "2h");
            Assert.Equal(n - 7200, Commands.ParseRange("last 2 hours", now).FromUtc, "last 2 hours");
            Assert.Equal(n - 5400, Commands.ParseRange("90 min", now).FromUtc, "90 min");
            r = Commands.ParseRange("today", now);
            Assert.Equal(Journal.ToUnix(new DateTime(2026, 12, 12, 0, 0, 0, DateTimeKind.Local)), r.FromUtc, "today from");
            Assert.Equal(n + 1, r.ToUtc, "today to");
            r = Commands.ParseRange("Yesterday", now);
            Assert.Equal(Journal.ToUnix(new DateTime(2026, 12, 11, 0, 0, 0, DateTimeKind.Local)), r.FromUtc, "yesterday from");
            Assert.Equal(Journal.ToUnix(new DateTime(2026, 12, 12, 0, 0, 0, DateTimeKind.Local)), r.ToUtc, "yesterday to");
            r = Commands.ParseRange("all", now);
            Assert.Equal(0L, r.FromUtc, "all from"); Assert.Equal(long.MaxValue, r.ToUtc, "all to");
            foreach (var txt in new[] { "14:00-15:30", "14:00 - 15:30", "14.00\u201315.30", "14:00 to 15:30" })
            {
                r = Commands.ParseRange(txt, now);
                Assert.True(r != null, "parsed " + txt);
                Assert.Equal(Journal.ToUnix(new DateTime(2026, 12, 12, 14, 0, 0, DateTimeKind.Local)), r.FromUtc, txt + " from");
                Assert.Equal(Journal.ToUnix(new DateTime(2026, 12, 12, 15, 30, 0, DateTimeKind.Local)), r.ToUtc, txt + " to");
            }
            Assert.Equal(Journal.ToUnix(new DateTime(2026, 12, 12, 9, 0, 0, DateTimeKind.Local)), Commands.ParseRange("9-10", now).FromUtc, "9-10");
            foreach (var bad in new[] { "", "   ", "banana", "15:30-14:00", "25:00-26:00", "14:61-15:00", "-5m", "0m", "15", "15x", "all of it", null })
                Assert.True(Commands.ParseRange(bad, now) == null, "rejects '" + bad + "'");
        }

        static CommandContext Ctx(Journal j, Settings st, long now, List<int> saves)
        {
            return new CommandContext
            {
                Settings = st, NowLocal = Journal.FromUnix(now).ToLocalTime(), Save = delegate { saves.Add(1); },
                Recorder = j == null ? null : new JournalRecorder(j, st.JournalExclude, t => st.JournalPausedAt(t))
            };
        }

        [Test]
        static void Commands_Private_TogglesAndPersists()
        {
            var j = NewJournal();
            try
            {
                var st = new Settings(); var saves = new List<int>();
                var ctx = Ctx(j, st, T0, saves);
                Commands.Run("/private", ctx);
                Assert.True(st.JournalPrivate && st.JournalPrivateUntilUtc == 0, "untimed private on");
                Assert.True(st.IsPrivateAt(T0 + 365 * 86400L), "untimed private never runs out by itself");
                Assert.Equal(1, saves.Count, "saved (so a restart stays private)");
                ctx.Recorder.Tick(At(T0 + 15, "Code", "x"));
                Assert.Equal(0L, j.CountSpans(), "nothing recorded");
                Commands.Run("/private", ctx);                      // toggle back
                Assert.False(st.JournalPrivate, "toggled off");
                Commands.Run("/private on", ctx);
                Assert.Equal("Journal resumed.", Commands.Run("/PRIVATE off", ctx), "explicit off");
                Assert.True(Commands.Run("/private soon", ctx).StartsWith("Try /private"), "bad argument explained");
                Assert.False(st.JournalPrivate, "bad argument changes nothing");
                Assert.Equal("private_on,private_off,private_on,private_off", string.Join(",", AllEvents(j).Select(e => e.Kind).ToArray()), "markers");
            }
            finally { Cleanup(j); }
        }

        [Test]
        static void Commands_Forget_DeletesStatedRange_AndBadInputDeletesNothing()
        {
            var j = NewJournal();
            try
            {
                var st = new Settings(); var saves = new List<int>();
                var ctx = Ctx(j, st, T0, saves);
                j.InsertSpan(T0 - 600, T0 - 580, "Code", "recent", null);
                j.InsertSpan(T0 - 3600, T0 - 3500, "Code", "older", null);
                j.RecordEvent(new JournalEvent("commit", T0 - 300, "milo", null));
                foreach (var bad in new[] { "/forget", "/forget banana", "/forget 15:30-14:00" })
                {
                    string reply = Commands.Run(bad, ctx);
                    Assert.Equal(3L, j.CountSpans() + j.CountEvents(), "nothing deleted by '" + bad + "' (" + reply + ")");
                }
                string ok = Commands.Run("/forget 15m", ctx);
                Assert.True(ok.Contains("deleted 2 entries"), "reply: " + ok);
                Assert.Equal("older", string.Join(",", AllSpans(j).Select(x => x.Title).ToArray()), "older span kept");
                Assert.Equal(0L, j.CountEvents(), "event in range deleted");
                Assert.True(Commands.Run("/forget all", Ctx(null, st, T0, saves)).Contains("isn't available"), "no journal: says so");
                Assert.Equal(0, saves.Count, "forget never touches settings");
            }
            finally { Cleanup(j); }
        }

        [Test]
        static void Commands_UnknownShowsHelp_AndIsCommand()
        {
            var ctx = new CommandContext { Settings = new Settings(), NowLocal = DateTime.Now };
            string reply = Commands.Run("/frobnicate now", ctx);
            Assert.True(reply.StartsWith("I don't know /frobnicate."), "names the unknown command");
            Assert.True(reply.Contains("/private") && reply.Contains("/forget"), "lists the commands");
            Assert.True(Commands.Run("/", ctx).StartsWith("Commands"), "bare slash shows help");
            Assert.True(Commands.IsCommand("  /forget 2h"), "leading spaces");
            Assert.False(Commands.IsCommand("forget my birthday"), "plain text goes to the brain");
            Assert.False(Commands.IsCommand(null), "null");
        }

        // ------------------------------------------------------------------ git, Claude Code, AI gate
        static RepoInfo Repo(string branch, long commit) { return new RepoInfo { Name = "milo", Folder = "milo", Path = @"C:\code\milo", Branch = branch, LastCommitUtc = Journal.FromUnix(commit) }; }

        [Test]
        static void GitWatch_SeedsFirst_ThenEmitsCommitAndBranch()
        {
            var g = new GitWatch();
            Assert.Equal(0, g.Changes(new[] { Repo("main", T0) }, T0 + 10).Count, "first poll only seeds");
            Assert.Equal(0, g.Changes(new[] { Repo("main", T0) }, T0 + 20).Count, "no change, no event");
            var ev = g.Changes(new[] { Repo("main", T0 + 100) }, T0 + 200);
            Assert.Equal(1, ev.Count, "new commit");
            Assert.Equal("commit", ev[0].Kind, "kind"); Assert.Equal(T0 + 100, ev[0].TsUtc, "stamped with the commit time");
            Assert.Equal("milo", ev[0].Project, "project"); Assert.True(ev[0].Detail == null, "no message or hash");
            ev = g.Changes(new[] { Repo("feature/x", T0 + 50) }, T0 + 300);
            Assert.Equal(1, ev.Count, "branch switch (not also a commit)");
            Assert.Equal("branch", ev[0].Kind, "kind"); Assert.Equal("feature/x", ev[0].Detail, "new branch");
            var broken = Repo("other", T0 + 999); broken.Error = "offloaded to OneDrive";
            Assert.Equal(0, g.Changes(new[] { broken }, T0 + 400).Count, "repos with errors ignored");
            var other = new RepoInfo { Name = "new", Path = @"C:\code\new", Branch = "main", LastCommitUtc = Journal.FromUnix(T0) };
            Assert.Equal(0, g.Changes(new[] { Repo("feature/x", T0 + 50), other }, T0 + 500).Count, "a newly found repo only seeds");
        }

        [Test]
        static void Recorder_Repos_WritesGitEvents()
        {
            var j = NewJournal();
            try
            {
                var r = Rec(j);
                Assert.Equal(0, r.Repos(new List<RepoInfo> { Repo("main", T0) }, T0), "seed");
                Assert.Equal(1, r.Repos(new List<RepoInfo> { Repo("main", T0 + 60) }, T0 + 120), "commit row");
                Assert.Equal(1, j.Events(0, long.MaxValue, "commit").Count, "query by kind");
            }
            finally { Cleanup(j); }
        }

        [Test]
        static void Claude_OneRowPerStateChangePerSession()
        {
            var j = NewJournal();
            try
            {
                var r = Rec(j);
                Assert.True(r.Claude("working", "milo", "aaaa1111", T0), "first state");
                for (int i = 1; i < 20; i++) Assert.False(r.Claude("working", "milo", "aaaa1111", T0 + i), "repeated PreToolUse deduped");
                Assert.True(r.Claude("working", "other", "bbbb2222", T0 + 30), "another session tracked separately");
                Assert.True(r.Claude("done", "milo", "aaaa1111", T0 + 40), "change recorded");
                Assert.True(r.Claude("sleep", "milo", "aaaa1111", T0 + 50), "session end");
                Assert.True(r.Claude("idle", "milo", "aaaa1111", T0 + 60), "a new start after the end is recorded");
                var ev = j.Events(0, long.MaxValue, "claude");
                Assert.Equal(5, ev.Count, "rows");
                Assert.Equal("working", ev[0].Detail, "state in detail");
                Assert.Equal("milo", ev[0].Project, "project");
                Assert.Equal("aaaa1111", ev[0].Session, "session");
            }
            finally { Cleanup(j); }
        }

        [Test]
        static void Bridge_Map_KeepsOnlyFolderNameAndShortSession()
        {
            var p = new Dictionary<string, object>
            {
                { "hook_event_name", "PreToolUse" }, { "tool_name", "Bash" }, { "cwd", @"C:\Users\someone\code\milo\" },
                { "session_id", "0123456789abcdef-ffff" }, { "prompt", "secret prompt" }
            };
            var e = Bridge.Map(p);
            Assert.Equal("working", e.State, "state");
            Assert.Equal("milo", e.Project, "only the last folder");
            Assert.Equal("01234567", e.Session, "first 8 chars");
            Assert.Equal("proj", Bridge.ProjectOf("/home/me/proj"), "posix path");
            Assert.True(Bridge.ProjectOf("") == null && Bridge.ProjectOf(null) == null && Bridge.ShortSession(null) == null, "missing fields");
            p.Remove("cwd"); p.Remove("session_id");
            e = Bridge.Map(p);
            Assert.True(e.Project == null && e.Session == null, "payload without cwd/session still maps");
        }

        [Test]
        static void ForAI_HidesTitlesUnlessEnabled()
        {
            var span = new JournalSpan { StartUtc = T0, EndUtc = T0 + 60, App = "Code", Title = "secret.cs - milo", Project = "milo" };
            var st = new Settings();
            Assert.False(st.SendWindowTitles, "titles stay on the PC by default");
            var safe = Journal.ForAI(span, st);
            Assert.True(safe.Title == null, "title removed");
            Assert.Equal("Code", safe.App, "app kept"); Assert.Equal("milo", safe.Project, "project kept");
            Assert.Equal("secret.cs - milo", span.Title, "original untouched");
            st.SendWindowTitles = true;
            Assert.Equal("secret.cs - milo", Journal.ForAI(span, st).Title, "title only when enabled");
        }

        [Test]
        static void Settings_JournalDefaults()
        {
            var st = new Settings();
            Assert.True(st.Journal, "journal on");
            Assert.Equal(30, st.JournalRetentionDays, "30 days");
            Assert.False(st.JournalPrivate, "not private");
            foreach (var x in new[] { "InPrivate", "Incognito", "Private Browsing", "1Password", "KeePass", "Bitwarden", "LastPass", "Dashlane" })
                Assert.True(st.JournalExclude.Contains(x), "default exclude " + x);
            st.JournalPrivate = true; st.JournalPrivateUntilUtc = T0;
            Assert.True(st.IsPrivateAt(T0 - 1), "timed private before it ends");
            Assert.False(st.IsPrivateAt(T0), "timed private ends");
            st.JournalPrivate = false; st.Journal = false;
            Assert.True(st.JournalPausedAt(T0), "master switch off pauses");
        }
    }
}
