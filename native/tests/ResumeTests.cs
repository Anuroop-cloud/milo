// ResumeTests.cs — "Where was I?": the card builder, waiting-agent logic, the morning variant, the away tracker, and speed
// over a 30-day journal. Journals live under %TEMP% (never %LOCALAPPDATA%\Milo); nothing reads or writes settings.json.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace Milo.Tests
{
    static class ResumeTests
    {
        static readonly long Day0 = Journal.ToUnix(new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc));   // a Thursday, UTC
        const long H = 3600, D = 86400;

        static Journal NewJournal()
        {
            string dir = Path.Combine(Path.GetTempPath(), "milo-resume-test-" + Guid.NewGuid().ToString("N"));
            return new Journal(Path.Combine(dir, "journal.db"));
        }

        static void Cleanup(Journal j)
        {
            j.Dispose();
            try { Directory.Delete(Path.GetDirectoryName(j.FilePath), true); } catch { }
        }

        static long nextId;
        static JournalSpan Sp(long start, long secs, string app, string title, string project)
        {
            return new JournalSpan { Id = ++nextId, StartUtc = start, EndUtc = start + secs, App = app, Title = title, Project = project };
        }

        static JournalEvent Cl(long ts, string session, string project, string state)
        {
            return new JournalEvent("claude", ts, project, state) { Session = session, Id = ++nextId };
        }

        static RepoInfo Repo(string name, int changed, int ahead, DateTime touched, string branch = "main")
        {
            return new RepoInfo { Name = name, Folder = name, Path = @"C:\code\" + name, Branch = branch, Changed = changed, Ahead = ahead, LastTouchedUtc = touched, HasUpstream = true };
        }

        static string Keys(IEnumerable<ResumeItem> items) { return string.Join(",", items.Select(i => i.Key).ToArray()); }

        // ------------------------------------------------------------------ last three things
        [Test]
        static void Builder_PicksLastThree_GroupsByProject_MostRecentFirst_IgnoresTinySpans()
        {
            long t = Day0 + 10 * H;
            var spans = new List<JournalSpan>
            {
                Sp(t,        400, "slack", "general", null),                                     // 4th most recent: dropped by the cap
                Sp(t + 400,  300, "Code", "Journal.cs - milo - Visual Studio Code", "milo"),
                Sp(t + 700,   30, "chrome", "Quick look - Google Chrome", null),                 // 30 s: not a "thing"
                Sp(t + 730,  200, "Code", "Resume.cs - milo - Visual Studio Code", "milo"),
                Sp(t + 930,  120, "Code", "index.html - site - Visual Studio Code", "site"),
                Sp(t + 1050,  50, "explorer", "Downloads", null),                                // 50 s: dropped
                Sp(t + 1100, 100, "chrome", "Docs - Google Chrome", null),
            };
            var repos = new List<RepoInfo> { Repo("milo", 0, 0, DateTime.UtcNow) };
            var m = ResumeBuilder.Build(spans, null, repos, t + 1300, ResumeKind.Normal, 0, TimeZoneInfo.Utc);
            Assert.Equal("chrome,site,milo", Keys(m.Last), "last three, most recent first");
            var milo = m.Last[2];
            Assert.Equal(500L, milo.Seconds, "milo's time adds up across both of its groups");
            Assert.Equal("Resume.cs", milo.Hint, "hint from milo's most recent group (the chrome glance split it in two)");
            Assert.Equal(@"C:\code\milo", milo.Path, "project row opens its repo folder");
            Assert.Equal("Docs", m.Last[0].Hint, "browser hint");
        }

        [Test]
        static void Builder_TitleHint_ComesFromTheLongestSpanOfTheMostRecentGroup()
        {
            long t = Day0 + 10 * H;
            var spans = new List<JournalSpan>
            {
                Sp(t,       900, "Code", "Old.cs - milo - Visual Studio Code", "milo"),
                Sp(t + 900,  60, "chrome", "News", null),
                Sp(t + 960,  50, "Code", "Short.cs - milo - Visual Studio Code", "milo"),
                Sp(t + 1010, 70, "Code", "Resume.cs - milo - Visual Studio Code", "milo"),
            };
            var m = ResumeBuilder.Build(spans, null, null, t + 1100, ResumeKind.Normal, 0, TimeZoneInfo.Utc);
            Assert.Equal("milo,chrome", Keys(m.Last), "order");
            Assert.Equal("Resume.cs", m.Last[0].Hint, "hint from the latest group, not the older 900 s span");
            Assert.Equal(1020L, m.Last[0].Seconds, "total time on milo");
            Assert.True(m.Last[0].Path == null, "no repo list → no folder to open");
        }

        [Test]
        static void Builder_TinySpansInOneGroupAddUp_AndUnknownProjectsGroupByApp()
        {
            long t = Day0 + 10 * H;
            var spans = new List<JournalSpan>
            {
                Sp(t,      40, "Code", "a.cs - milo", "milo"),
                Sp(t + 40, 40, "Code", "b.cs - milo", "milo"),          // 40 + 40 = 80 s in one consecutive group: kept
                Sp(t + 80, 30, "WINWORD", "Essay.docx - Word", null),
                Sp(t + 110, 35, "WINWORD", "Essay.docx - Word", null),  // 65 s by app: kept
            };
            var m = ResumeBuilder.Build(spans, null, null, t + 200, ResumeKind.Normal, 0, TimeZoneInfo.Utc);
            Assert.Equal("WINWORD,milo", Keys(m.Last), "both groups kept");
            Assert.Equal("Essay.docx", m.Last[0].Hint, "app name stripped from the hint");
            Assert.Equal(80L, m.Last[1].Seconds, "group total");
        }

        [Test]
        static void Builder_IsDeterministic_AndListsOpenReposByLastTouched()
        {
            long t = Day0 + 10 * H;
            var now = Journal.FromUnix(t);
            var repos = new List<RepoInfo>
            {
                Repo("clean", 0, 0, now.AddHours(-1)),
                Repo("old", 3, 0, now.AddDays(-5)),
                Repo("fresh", 2, 1, now.AddMinutes(-10), "feature/x"),
                Repo("pushme", 0, 4, now.AddDays(-1)),
                Repo("dormant", 9, 0, now.AddDays(-200)),
                new RepoInfo { Name = "broken", Path = @"C:\code\broken", Error = "git failed", Changed = 5 },
            };
            var a = ResumeBuilder.Build(new List<JournalSpan>(), null, repos, t, ResumeKind.Normal, 0, TimeZoneInfo.Utc);
            var b = ResumeBuilder.Build(new List<JournalSpan>(), null, repos.AsEnumerable().Reverse().ToList(), t, ResumeKind.Normal, 0, TimeZoneInfo.Utc);
            Assert.Equal("fresh,pushme,old", string.Join(",", a.Repos.Select(r => r.Name).ToArray()), "dirty or unpushed, most recently touched first");
            Assert.Equal(a.ToText(), b.ToText(), "input order doesn't change the card");
            Assert.Equal("2 uncommitted changes · 1 unpushed · feature/x", a.Repos[0].Detail, "repo detail");
            Assert.Equal(@"C:\code\fresh", a.Repos[0].Path, "repo row opens its folder");
        }

        // ------------------------------------------------------------------ agents waiting
        [Test]
        static void Agents_AttentionAndDoneWait_LaterActivityClears_Older12hIgnored()
        {
            long now = Day0 + 20 * H;
            var ev = new List<JournalEvent>
            {
                Cl(now - 3600, "aaaa", "milo", "thinking"), Cl(now - 1800, "aaaa", "milo", "attention"),      // waiting: needs you
                Cl(now - 600, "bbbb", "site", "done"),                                                        // waiting: finished
                Cl(now - 1000, "cccc", "api", "attention"), Cl(now - 900, "cccc", "api", "working"),          // you answered it
                Cl(now - 13 * H, "dddd", "old", "done"),                                                      // > 12 h: forgotten
                Cl(now - 500, "eeee", "tmp", "attention"), Cl(now - 400, "eeee", "tmp", "sleep"),             // session ended
                Cl(now - 300, "ffff", "x", "done"), Cl(now - 200, "ffff", "x", "thinking"),                   // started again
            };
            var repos = new List<RepoInfo> { Repo("milo", 0, 0, DateTime.UtcNow) };
            var m = ResumeBuilder.Build(null, ev, repos, now, ResumeKind.Normal, 0, TimeZoneInfo.Utc);
            Assert.Equal("milo:attention,site:done", string.Join(",", m.Agents.Select(a => a.Project + ":" + a.State).ToArray()), "waiting agents (needs-you first)");
            Assert.Equal(@"C:\code\milo", m.Agents[0].Path, "agent row opens the project folder");
            Assert.True(m.ToText().Contains("Waiting on you: milo (needs you)"), "plain text lists it");
        }

        [Test]
        static void Agents_FromARealJournal_OnlyTheLast12Hours()
        {
            var j = NewJournal();
            try
            {
                long now = Day0 + 20 * H;
                var r = new JournalRecorder(j, JournalSampler.DefaultExclude, null);
                r.Claude("attention", "milo", "aaaa", now - 13 * H);           // older than the window; nothing after it
                r.Claude("done", "site", "bbbb", now - 2 * H);
                var m = ResumeBuilder.FromJournal(j, null, now, ResumeKind.Normal, 0, true, TimeZoneInfo.Utc);
                Assert.Equal(1, m.Agents.Count, "one waiting agent");
                Assert.Equal("site", m.Agents[0].Project, "the recent one");
            }
            finally { Cleanup(j); }
        }

        // ------------------------------------------------------------------ morning
        [Test]
        static void Morning_PicksLastTaskBeforeTheOvernightGap()
        {
            var spans = new List<JournalSpan>
            {
                Sp(Day0 + 9 * H, 3 * H, "Code", "app.ts - site - Visual Studio Code", "site"),
                Sp(Day0 + 12 * H, 600, "chrome", "Lunch menu - Google Chrome", null),
                Sp(Day0 + 17 * H, H, "Code", "Resume.cs - milo - Visual Studio Code", "milo"),     // 4h50 after lunch: same day
                Sp(Day0 + D + 8 * H + 1800, 300, "OUTLOOK", "Inbox - Outlook", null),               // this morning: not "yesterday"
            };
            long now = Day0 + D + 9 * H;
            var m = ResumeBuilder.Build(spans, null, null, now, ResumeKind.Morning, 0, TimeZoneInfo.Utc);
            Assert.Equal("milo", m.LastTask.Key, "yesterday's last task");
            Assert.Equal("milo,chrome,site", Keys(m.Last), "the rest of that day, most recent first");
            Assert.Equal("yesterday", m.LastDayLabel, "day label");
            Assert.Equal("Good morning", m.Title, "title");
            Assert.True(m.ToText().Contains("You ended yesterday on: milo"), "plain text");
        }

        [Test]
        static void Morning_AfterAWeekend_SaysWhichDay_AndFallsBackToMidnightWithoutAGap()
        {
            var spans = new List<JournalSpan> { Sp(Day0 + 15 * H, H, "Code", "x - milo", "milo") };   // Thursday afternoon
            var m = ResumeBuilder.Build(spans, null, null, Day0 + 4 * D + 9 * H, ResumeKind.Morning, 0, TimeZoneInfo.Utc);   // Monday
            Assert.Equal("milo", m.LastTask.Key, "last working day's task");
            Assert.Equal("on Thursday", m.LastDayLabel, "label");

            // worked through the night: no 4-hour gap, so the day ends at local midnight
            var night = new List<JournalSpan>();
            for (long t = Day0 + 20 * H; t < Day0 + D + 3 * H; t += 1800) night.Add(Sp(t, 1800, "Code", "n - " + (t < Day0 + D ? "late" : "after"), t < Day0 + D ? "late" : "after"));
            var n = ResumeBuilder.Build(night, null, null, Day0 + D + 3 * H, ResumeKind.Morning, 0, TimeZoneInfo.Utc);
            Assert.Equal("late", n.LastTask.Key, "spans before midnight");
        }

        // ------------------------------------------------------------------ empty / off
        [Test]
        static void FromJournal_OffOrEmpty_GivesAFriendlyMessage()
        {
            long now = Day0 + 10 * H;
            var off = ResumeBuilder.FromJournal(null, null, now, ResumeKind.Normal, 0, false, TimeZoneInfo.Utc);
            Assert.True(off.Message != null && off.Message.Contains("switched off"), "journal off");
            var j = NewJournal();
            try
            {
                j.InsertSpan(now - 600, now - 300, "Code", "x - milo", "milo");
                var stillOff = ResumeBuilder.FromJournal(j, null, now, ResumeKind.Normal, 0, false, TimeZoneInfo.Utc);
                Assert.Equal(0, stillOff.Last.Count, "switched off: old rows aren't shown");
                j.Forget(0, long.MaxValue);
                var empty = ResumeBuilder.FromJournal(j, null, now, ResumeKind.Normal, 0, true, TimeZoneInfo.Utc);
                Assert.True(empty.IsEmpty && empty.Message != null && empty.Message.StartsWith("Nothing to pick up"), "empty journal");
            }
            finally { Cleanup(j); }
        }

        [Test]
        static void ResumeCommand_IsRegistered_AndRepliesWithPlainText()
        {
            var st = new Settings();
            var ctx = new CommandContext { Settings = st, Recorder = null, Save = delegate { }, NowLocal = new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Local) };
            string reply = Commands.Run("/resume", ctx);
            Assert.True(reply.StartsWith("Where was I?"), "plain-text card: " + reply);
            Assert.True(Commands.HelpText().Contains("/resume"), "listed in /help");
            bool called = false;
            ctx.ResumeAsync = delegate { called = true; };
            Assert.True(Commands.Run("/resume", ctx) == null && called, "inside Milo it builds off the UI thread and replies later");
        }

        // ------------------------------------------------------------------ away tracker
        static DateTime L(int day, int h, int m) { return new DateTime(2026, 12, day, h, m, 0, DateTimeKind.Local); }
        static long U(DateTime local) { return Journal.ToUnix(DateTime.SpecifyKind(local, DateTimeKind.Utc)); }   // any consistent clock works

        static ResumeTrigger Feed(AwayTracker a, string kind, DateTime local) { return a.Feed(kind, U(local), local); }

        [Test]
        static void Away_LockBased_9MinNothing_11MinCard()
        {
            var a = new AwayTracker("2026-12-12");
            Feed(a, "lock", L(12, 10, 0));
            Assert.Equal(ResumeTrigger.None, Feed(a, "unlock", L(12, 10, 9)), "9 min away");
            Feed(a, "lock", L(12, 11, 0));
            Assert.Equal(ResumeTrigger.Resume, Feed(a, "unlock", L(12, 11, 11)), "11 min away");
            Assert.Equal(660L, a.LastAwaySeconds, "away duration");
            Feed(a, "lock", L(12, 12, 0));
            Assert.Equal(ResumeTrigger.None, Feed(a, "unlock", L(12, 12, 10)), "exactly 10 min is not MORE than 10");
        }

        [Test]
        static void Away_IdleBased_AndIdleThenLock()
        {
            var a = new AwayTracker("2026-12-12");
            Feed(a, "idle_start", L(12, 14, 0));
            Assert.Equal(ResumeTrigger.None, Feed(a, "idle_end", L(12, 14, 9)), "9 min idle");
            Feed(a, "idle_start", L(12, 15, 0));
            Assert.Equal(ResumeTrigger.Resume, Feed(a, "idle_end", L(12, 15, 11)), "11 min idle");

            // idle for 5 min, then the screen locked; away counts from the last input
            Feed(a, "idle_start", L(12, 16, 0));
            Feed(a, "lock", L(12, 16, 5));
            Assert.Equal(ResumeTrigger.None, Feed(a, "idle_end", L(12, 16, 7)), "still locked: not back yet");
            Assert.Equal(ResumeTrigger.Resume, Feed(a, "unlock", L(12, 16, 12)), "12 min since the last input");
            Assert.Equal(720L, a.LastAwaySeconds, "measured from idle start");
            Assert.Equal(ResumeTrigger.None, Feed(a, "idle_end", L(12, 16, 12)), "the idle_end right after an unlock doesn't fire twice");
            Assert.Equal(ResumeTrigger.None, Feed(a, "unlock", L(12, 16, 30)), "a stray unlock without a lock");
        }

        [Test]
        static void Away_MorningOncePerDay_ThenNormalLogic()
        {
            var a = new AwayTracker("2026-12-11");
            Feed(a, "lock", L(11, 23, 0));
            Assert.Equal(ResumeTrigger.Morning, Feed(a, "unlock", L(12, 8, 0)), "first unlock of the day");
            Assert.Equal("2026-12-12", a.LastMorningDate, "remembered (the caller saves it to settings)");
            Feed(a, "lock", L(12, 12, 0));
            Assert.Equal(ResumeTrigger.Resume, Feed(a, "unlock", L(12, 12, 30)), "second unlock same day: normal card");
            Feed(a, "lock", L(12, 13, 0));
            Assert.Equal(ResumeTrigger.None, Feed(a, "unlock", L(12, 13, 5)), "second unlock same day, short: nothing");

            // a new day, but only a 3-minute pause that began after midnight: the morning card waits for a real absence
            var b = new AwayTracker("2026-12-11");
            Feed(b, "idle_start", L(12, 0, 30));
            Assert.Equal(ResumeTrigger.None, Feed(b, "idle_end", L(12, 0, 33)), "short pause after midnight");
            Feed(b, "lock", L(12, 0, 45));
            Assert.Equal(ResumeTrigger.Morning, Feed(b, "unlock", L(12, 1, 0)), "then the first real return");
        }

        [Test]
        static void Away_StartupOnANewDay_IsTheMorningCard_Once()
        {
            var a = new AwayTracker("2026-12-11");
            Assert.Equal(ResumeTrigger.Morning, a.Startup(L(12, 8, 30)), "first start of the day");
            Assert.Equal(ResumeTrigger.None, a.Startup(L(12, 9, 0)), "restart the same day");
            Feed(a, "lock", L(12, 9, 10));
            Assert.Equal(ResumeTrigger.Resume, Feed(a, "unlock", L(12, 9, 40)), "later returns use the normal rule");
            Assert.Equal(ResumeTrigger.Morning, new AwayTracker(null).Startup(L(12, 8, 0)), "never shown before");
        }

        // ------------------------------------------------------------------ speed
        [Test]
        static void Builder_Over30DayJournal_IsFast()
        {
            var j = NewJournal();
            try
            {
                long now = Day0 + 30 * D + 9 * H;
                string[] projects = { "milo", "site", "api", null, "notes" };
                j.Db.Transaction(delegate
                {
                    for (int d = 30; d >= 1; d--)
                        for (int i = 0; i < 240; i++)   // 8 h a day, a new window every 2 minutes
                        {
                            long t = now - d * D + i * 120;
                            string p = projects[(i / 7) % projects.Length];
                            j.InsertSpan(t, t + 115, p == null ? "chrome" : "Code", "file" + i + ".cs - " + (p ?? "web") + " - Visual Studio Code", p);
                            if (i % 5 == 0) j.RecordEvent(new JournalEvent("claude", t, p, i % 10 == 0 ? "working" : "done") { Session = "s" + (i % 3) });
                            if (i % 60 == 0) j.RecordEvent(new JournalEvent("idle_start", t, null, null));
                        }
                });
                Assert.True(j.CountSpans() >= 7000, "a month of rows");
                var repos = Enumerable.Range(0, 40).Select(i => Repo("repo" + i, i % 3, i % 4, Journal.FromUnix(now).AddHours(-i))).ToList();
                var sw = Stopwatch.StartNew();
                var m = ResumeBuilder.FromJournal(j, repos, now, ResumeKind.Normal, 900, true, TimeZoneInfo.Utc);
                long normalMs = sw.ElapsedMilliseconds;
                sw.Restart();
                var mm = ResumeBuilder.FromJournal(j, repos, now, ResumeKind.Morning, 0, true, TimeZoneInfo.Utc);
                long morningMs = sw.ElapsedMilliseconds;
                Assert.True(normalMs < 2000, "normal card built in " + normalMs + " ms");
                Assert.True(morningMs < 2000, "morning card built in " + morningMs + " ms");
                Assert.Equal(3, m.Last.Count, "three things");
                Assert.Equal(5, m.Repos.Count, "repo list capped");
                Assert.True(mm.LastTask != null && mm.LastDayLabel == "yesterday", "morning found yesterday");
                Console.WriteLine("     (resume: normal " + normalMs + " ms, morning " + morningMs + " ms over " + j.CountSpans() + " spans)");
            }
            finally { Cleanup(j); }
        }
    }
}
