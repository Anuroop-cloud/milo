// RecapTests.cs — /recap: no raw window title ever reaches the prompt unless SendWindowTitles is on, the prompt stays
// under the token budget even on a huge day, the rule-based recap is always exactly 5 lines, and a failing or slow brain
// falls back within 5 seconds. The brain is a fake delegate: no test makes a network call. Journals live under %TEMP%;
// the log callback collects lines in memory (nothing is written to %LOCALAPPDATA%\Milo\journal.log).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace Milo.Tests
{
    static class RecapTests
    {
        static readonly long Day0 = Journal.ToUnix(new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc));
        const long H = 3600;
        const string Secret = "ZQX-SECRET-TITLE-7731";

        static Journal NewJournal()
        {
            string dir = Path.Combine(Path.GetTempPath(), "milo-recap-test-" + Guid.NewGuid().ToString("N"));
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

        static RepoInfo Repo(string name, int changed, int ahead, long nowUtc)
        {
            return new RepoInfo { Name = name, Folder = name, Path = @"C:\code\" + name, Branch = "main", Changed = changed, Ahead = ahead, LastTouchedUtc = Journal.FromUnix(nowUtc - H), HasUpstream = true };
        }

        static List<JournalSpan> SecretSpans(long t)
        {
            return new List<JournalSpan>
            {
                Sp(t, 3600, "Code", "Journal.cs - milo - " + Secret, "milo"),
                Sp(t + 3600, 1800, "chrome", Secret + " - Google Chrome", null),
                Sp(t + 5400, 900, "WINWORD", "Essay " + Secret + ".docx - Word", null),
            };
        }

        static RecapData RichDay(long now)
        {
            long t = Day0 + 9 * H;
            var events = new List<JournalEvent>
            {
                new JournalEvent("commit", t + 600, "milo", null), new JournalEvent("commit", t + 900, "milo", null),
                new JournalEvent("commit", t + 1200, "site", null),
                new JournalEvent("branch", t + 1300, "milo", "feature/focus"),
                new JournalEvent("claude", t + 100, "milo", "working") { Session = "s1" },
                new JournalEvent("claude", t + 200, "milo", "done") { Session = "s1" },
                new JournalEvent("claude", t + 300, "site", "working") { Session = "s2" },
            };
            var focus = new List<FocusRecord> { new FocusRecord { StartUtc = t, EndUtc = t + 1500, FocusedMin = 25, PlannedMin = 25, Completed = true } };
            var repos = new List<RepoInfo> { Repo("milo", 5, 2, now), Repo("site", 0, 1, now), Repo("clean", 0, 0, now) };
            return RecapCompactor.Build(SecretSpans(t), events, focus, repos, false, Day0, now, TimeZoneInfo.Utc);
        }

        static bool AnyContains(IEnumerable<string> texts, string needle) { return texts.Any(x => x != null && x.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0); }

        // ------------------------------------------------------------------ privacy
        [Test]
        static void Compactor_NeverIncludesWindowTitles_WhenSendWindowTitlesIsOff()
        {
            long now = Day0 + 18 * H;
            var d = RichDay(now);
            int est, kept, dropped;
            string prompt = RecapCompactor.Compact(d, 4000, out est, out kept, out dropped);   // a huge budget: nothing is cut
            Assert.Equal(0, dropped, "nothing dropped with a big budget");
            Assert.False(prompt.Contains(Secret) || RecapCompactor.SystemPrompt.Contains(Secret), "title absent from the prompt");
            Assert.False(AnyContains(RecapCompactor.Facts(d).Select(f => f.Text), Secret), "title absent from the facts");
            Assert.False(AnyContains(RecapCompactor.RuleBased(d), Secret), "title absent from the rule-based recap");
            Assert.Equal(0, d.Titles.Count, "no titles collected");
            Assert.True(prompt.Contains("milo") && prompt.Contains("chrome"), "project and app names are there: " + prompt);
        }

        [Test]
        static void Compactor_FromJournal_RespectsTheSettingBothWays()
        {
            var j = NewJournal();
            try
            {
                long t = Day0 + 9 * H, now = Day0 + 18 * H;
                foreach (var s in SecretSpans(t)) j.InsertSpan(s.StartUtc, s.EndUtc, s.App, s.Title, s.Project);
                var off = new Settings { SendWindowTitles = false };
                var d = RecapCompactor.Gather(j, null, off, now, TimeZoneInfo.Utc);
                int est, kept, dropped;
                Assert.False(RecapCompactor.Compact(d, 4000, out est, out kept, out dropped).Contains(Secret), "off: no title");
                Assert.Equal(6300L, d.TrackedSeconds, "time still counted");

                var on = new Settings { SendWindowTitles = true };
                var d2 = RecapCompactor.Gather(j, null, on, now, TimeZoneInfo.Utc);
                Assert.True(d2.Titles.Count > 0 && AnyContains(d2.Titles.Select(x => x.Value), Secret), "on: titles may be used (positive control)");
            }
            finally { Cleanup(j); }
        }

        [Test]
        static void Compactor_LogLine_HasNumbersOnly()
        {
            long now = Day0 + 18 * H;
            var log = new List<string>();
            RecapAi ai = delegate (string sys, string user, int max, int to, out long i, out long o) { i = 210; o = 64; return "a\nb\nc\nd\ne"; };
            RecapService.Run(RichDay(now), 400, 120, ai, log.Add);
            Assert.Equal(1, log.Count, "one log line per recap");
            Assert.True(log[0].Contains("in=210") && log[0].Contains("out=64"), "API-reported tokens logged: " + log[0]);
            Assert.False(log[0].Contains(Secret) || log[0].Contains("milo"), "no titles or names in the log: " + log[0]);
        }

        // ------------------------------------------------------------------ budget
        [Test]
        static void Compactor_PromptFitsTheBudget_EvenWith500SpansAnd50Repos()
        {
            long now = Day0 + 23 * H;
            var spans = new List<JournalSpan>();
            for (int i = 0; i < 500; i++)
                spans.Add(Sp(Day0 + 60 + i * 120, 100 + (i % 7) * 10, "app" + (i % 60), "title " + i, i % 3 == 0 ? null : "project-with-a-rather-long-name-" + (i % 50)));
            var events = new List<JournalEvent>();
            var repos = new List<RepoInfo>();
            for (int r = 0; r < 50; r++)
            {
                string name = "repository-number-" + r + "-with-long-name";
                repos.Add(Repo(name, r + 1, r % 4, now));
                for (int k = 0; k < 4; k++) events.Add(new JournalEvent("commit", Day0 + 3600 + r * 60 + k, name, null));
                events.Add(new JournalEvent("branch", Day0 + 7200 + r, name, "feature/some-branch-" + r));
                events.Add(new JournalEvent("claude", Day0 + 9000 + r, name, "working") { Session = "s" + r });
            }
            var d = RecapCompactor.Build(spans, events, null, repos, true, Day0, now, TimeZoneInfo.Utc);
            foreach (int budget in new[] { 400, 250, RecapCompactor.MinInputBudget })
            {
                int est, kept, dropped;
                string user = RecapCompactor.Compact(d, budget, out est, out kept, out dropped);
                int real = RecapCompactor.EstimatePrompt(RecapCompactor.SystemPrompt, user);
                Assert.True(real <= budget, "estimate " + real + " <= budget " + budget);
                Assert.Equal(real, est, "reported estimate");
                Assert.True(dropped > 0, "facts were cut at budget " + budget);
                if (budget == 400) Assert.True(kept >= 5, "the most important facts survive: " + kept);
            }
            // the empty prompt always fits the smallest budget Settings allows
            Assert.True(RecapCompactor.EstimatePrompt(RecapCompactor.SystemPrompt, RecapCompactor.UserPrompt(new List<RecapFact>())) <= RecapCompactor.MinInputBudget, "base prompt fits");
            Assert.Equal(1, RecapCompactor.EstimateTokens("abc"), "ceil(3/3.5)");
            Assert.Equal(2, RecapCompactor.EstimateTokens("abcd"), "ceil(4/3.5)");
        }

        [Test]
        static void Compactor_CutsLowestPriorityFirst()
        {
            long now = Day0 + 18 * H;
            var d = RichDay(now);
            int est, kept, dropped;
            string small = RecapCompactor.Compact(d, 170, out est, out kept, out dropped);
            Assert.True(small.Contains("Tracked"), "the top fact is kept: " + small);
            Assert.False(small.Contains("Switched"), "branch switches (low priority) go first: " + small);
        }

        // ------------------------------------------------------------------ rule-based recap
        [Test]
        static void RuleBased_IsAlwaysExactlyFiveNonEmptyLines()
        {
            long now = Day0 + 18 * H;
            var cases = new List<RecapData>
            {
                RichDay(now),
                RecapCompactor.Build(null, null, null, null, false, Day0, now, TimeZoneInfo.Utc),
                new RecapData { JournalOn = false, Tz = TimeZoneInfo.Utc },
            };
            foreach (var d in cases)
            {
                var lines = RecapCompactor.RuleBased(d);
                Assert.Equal(5, lines.Length, "five lines");
                Assert.True(lines.All(l => !string.IsNullOrWhiteSpace(l) && !l.Contains("\n")), "non-empty single lines: " + string.Join(" | ", lines));
            }
            var rich = RecapCompactor.RuleBased(RichDay(now));
            Assert.True(rich[0].Contains("1 h 45 min"), "tracked time: " + rich[0]);
            Assert.True(rich[2].Contains("3 commits") && rich[2].Contains("milo 2"), "commits: " + rich[2]);
            Assert.True(rich[3].Contains("25 min") && rich[3].Contains("2 Claude Code sessions"), "focus + claude: " + rich[3]);
            Assert.True(rich[4].Contains("milo (5 uncommitted, 2 unpushed)") && !rich[4].Contains("clean"), "open repos: " + rich[4]);
        }

        [Test]
        static void ParseLines_AcceptsBulletsAndParagraphs_RejectsTooShort()
        {
            var a = RecapCompactor.ParseLines("1. One\n2) Two\n- Three\n* Four\n**Five**\nSix");
            Assert.True(a != null && a.Length == 5, "first five lines");
            Assert.Equal("One|Two|Three|Four|Five", string.Join("|", a), "bullets stripped");
            var b = RecapCompactor.ParseLines("You worked 6 h. Most of it on milo. Three commits. Focus 25 min. Two repos still open.");
            Assert.True(b != null && b.Length == 5, "a paragraph of five sentences becomes five lines");
            Assert.True(RecapCompactor.ParseLines("only\ntwo") == null, "too short");
            Assert.True(RecapCompactor.ParseLines("") == null, "empty");
        }

        // ------------------------------------------------------------------ the service
        [Test]
        static void Service_UsesTheAI_WithinBudgetAndOutputCap()
        {
            long now = Day0 + 18 * H;
            int seenMax = -1; string seenUser = null, seenSystem = null;
            RecapAi ai = delegate (string sys, string user, int max, int to, out long i, out long o)
            {
                seenSystem = sys; seenUser = user; seenMax = max; i = 180; o = 55;
                return "Long day on milo.\nThree commits.\nFocused 25 min.\nTwo Claude sessions.\nmilo still open.";
            };
            var r = RecapService.Run(RichDay(now), 400, 120, ai, null);
            Assert.True(r.UsedAI && r.Reason == "ai", "AI used: " + r.Reason);
            Assert.Equal(5, r.Lines.Length, "five lines");
            Assert.Equal(120, seenMax, "output token cap passed to the brain");
            Assert.True(RecapCompactor.EstimatePrompt(seenSystem, seenUser) <= 400, "prompt sent is within budget");
            Assert.Equal(180L, r.InputTokens, "input tokens reported");
            Assert.Equal(55L, r.OutputTokens, "output tokens reported");
        }

        [Test]
        static void Service_FallsBack_WhenTheBrainThrows()
        {
            long now = Day0 + 18 * H;
            RecapAi ai = delegate (string sys, string user, int max, int to, out long i, out long o) { throw new InvalidOperationException("No OpenAI API key yet."); };
            var sw = Stopwatch.StartNew();
            var r = RecapService.Run(RichDay(now), 400, 120, ai, null);
            Assert.True(sw.ElapsedMilliseconds < 5000, "fast");
            Assert.False(r.UsedAI, "rule-based");
            Assert.Equal("error", r.Reason, "reason");
            Assert.Equal(5, r.Lines.Count(l => l.Length > 0), "five lines");
        }

        [Test]
        static void Service_FallsBack_WhenTheBrainHangs_AndStillAnswersInUnder5Seconds()
        {
            long now = Day0 + 18 * H;
            RecapAi ai = delegate (string sys, string user, int max, int to, out long i, out long o) { Thread.Sleep(8000); i = o = 0; return "late"; };
            var sw = Stopwatch.StartNew();
            var r = RecapService.Run(RichDay(now), 400, 120, ai, null);   // the default timeout
            long ms = sw.ElapsedMilliseconds;
            Assert.True(ms < 5000, "answered in " + ms + " ms");
            Assert.Equal("timeout", r.Reason, "reason");
            Assert.Equal(5, r.Lines.Length, "five lines");
        }

        [Test]
        static void Service_FallsBack_OnBadShape_NoAI_OrEmptyDay()
        {
            long now = Day0 + 18 * H;
            RecapAi three = delegate (string sys, string user, int max, int to, out long i, out long o) { i = 100; o = 10; return "one\ntwo\nthree"; };
            var r = RecapService.Run(RichDay(now), 400, 120, three, null);
            Assert.Equal("shape", r.Reason, "too few lines → rule-based");
            Assert.Equal(5, r.Lines.Length, "five lines");
            Assert.Equal(100L, r.InputTokens, "tokens still reported (they were spent)");

            Assert.Equal("no-ai", RecapService.Run(RichDay(now), 400, 120, null, null).Reason, "no key / over budget → no call");

            int calls = 0;
            RecapAi counting = delegate (string sys, string user, int max, int to, out long i, out long o) { calls++; i = o = 0; return "a\nb\nc\nd\ne"; };
            var empty = RecapCompactor.Build(null, null, null, null, false, Day0, now, TimeZoneInfo.Utc);
            Assert.Equal("empty", RecapService.Run(empty, 400, 120, counting, null).Reason, "nothing to word");
            Assert.Equal(0, calls, "no tokens spent on an empty day");
        }

        [Test]
        static void Compactor_CountsOnlyToday()
        {
            long now = Day0 + 18 * H;
            var spans = new List<JournalSpan> { Sp(Day0 - 1800, 3600, "Code", "x", "milo") };   // 23:30 yesterday → 00:30 today
            var events = new List<JournalEvent> { new JournalEvent("commit", Day0 - 60, "milo", null), new JournalEvent("commit", Day0 + 60, "milo", null) };
            var d = RecapCompactor.Build(spans, events, null, null, false, Day0, now, TimeZoneInfo.Utc);
            Assert.Equal(1800L, d.TrackedSeconds, "only the part after midnight");
            Assert.Equal(1, d.TotalCommits, "yesterday's commit isn't today's");
            Assert.Equal(Day0, RecapCompactor.DayStartUtc(now, TimeZoneInfo.Utc), "local midnight");
        }

        [Test]
        static void Command_Recap_WithoutMilo_IsRuleBasedFiveLines()
        {
            var j = NewJournal();
            try
            {
                long now = Journal.NowUnix();
                j.InsertSpan(now - 600, now - 60, "Code", "a.cs - milo - " + Secret, "milo");
                var ctx = new CommandContext { Settings = new Settings(), Recorder = new JournalRecorder(j, null, null), NowLocal = Journal.FromUnix(now).ToLocalTime() };
                string r = Commands.Run("/recap", ctx);
                Assert.Equal(5, r.Split('\n').Length, "five lines: " + r);
                Assert.False(r.Contains(Secret), "no title");
                Assert.True(r.Contains("milo"), "project shown: " + r);
            }
            finally { Cleanup(j); }
        }
    }
}
