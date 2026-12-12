// MemoryTests.cs — long-term memory wired into the other features, against a fake IMemoryStore (no Python, no Ollama, no
// network): recall with the score bar, short timeouts and back-off; memories on the meeting brief and the /shift panel (and never
// in the AI facts or the JSON); the journal digest (no titles, apps or paths; /private stretches and secrets left out); the opt-in,
// once-a-day distiller; /memory (status + setup hint, list, forget, two-step clear, journal on/off, digest); /forget and the
// digest notes; degraded mode. Journals live under %TEMP%; nothing touches the real settings.json, journal or memory.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Milo.Tests
{
    sealed class FakeMemoryStore : IMemoryStore
    {
        public bool IsReady = true;
        public string StatusText = "ready";
        public readonly List<MemoryHit> Items = new List<MemoryHit>();
        public readonly List<string> Queries = new List<string>();
        public readonly List<int> Timeouts = new List<int>();
        public readonly List<string> Deleted = new List<string>();
        public readonly List<KeyValuePair<string, bool>> Adds = new List<KeyValuePair<string, bool>>();   // content, infer
        public readonly List<string> AddSources = new List<string>();
        public Func<string, List<MemoryHit>> OnSearch;   // null = score by shared words
        public Action AfterSearch;                       // e.g. advance a fake clock
        public List<string> AddReturns = new List<string>();
        public bool AddThrows;

        public bool Ready { get { return IsReady; } }
        public string Status { get { return StatusText; } }
        public int Count { get { return Items.Count; } }

        public FakeMemoryStore With(string id, string text) { Items.Add(new MemoryHit { Id = id, Text = text }); return this; }

        public List<MemoryHit> Search(string query, int limit, int timeoutMs)
        {
            Queries.Add(query); Timeouts.Add(timeoutMs);
            List<MemoryHit> r;
            if (OnSearch != null) r = OnSearch(query);
            else
            {
                var q = MeetingBrief.Words(query);
                r = Items.Select(m => new MemoryHit { Id = m.Id, Text = m.Text, Score = Math.Min(0.95, 0.2 + 0.3 * MeetingBrief.Words(m.Text).Count(q.Contains)) })
                         .OrderByDescending(m => m.Score).ToList();
            }
            if (AfterSearch != null) AfterSearch();
            return r.Take(limit).ToList();
        }

        public List<string> Add(IList<KeyValuePair<string, string>> messages, string source, bool infer)
        {
            if (AddThrows) throw new InvalidOperationException("memory service unreachable");
            foreach (var m in messages) Adds.Add(new KeyValuePair<string, bool>(m.Value, infer));
            AddSources.Add(source);
            return new List<string>(AddReturns);
        }

        public void Delete(string id) { Deleted.Add(id); Items.RemoveAll(m => m.Id == id); }
        public List<MemoryHit> All() { return Items.Select(m => new MemoryHit { Id = m.Id, Text = m.Text }).ToList(); }
    }

    static class MemoryTests
    {
        static readonly long T = Journal.ToUnix(new DateTime(2026, 12, 12, 15, 0, 0, DateTimeKind.Local));   // a fixed local afternoon
        static long At(int h, int m) { return Journal.ToUnix(new DateTime(2026, 12, 12, h, m, 0, DateTimeKind.Local)); }

        static Journal NewJournal()
        {
            string dir = Path.Combine(Path.GetTempPath(), "milo-memory-test-" + Guid.NewGuid().ToString("N"));
            return new Journal(Path.Combine(dir, "journal.db"));
        }

        static void Cleanup(Journal j)
        {
            j.Dispose();
            try { Directory.Delete(Path.GetDirectoryName(j.FilePath), true); } catch { }
        }

        static MeetingOccurrence Meeting(string title, params string[] people)
        {
            var e = new CalEvent { Uid = "m1", Summary = title };
            e.Attendees.AddRange(people);
            return new MeetingOccurrence { Event = e, StartUtc = T + 120, EndUtc = T + 1920 };
        }

        static CommandContext Ctx(FakeMemoryStore store, Settings s = null, long now = 0)
        {
            return new CommandContext { Settings = s ?? new Settings(), MemoryStore = store, NowLocal = Journal.FromUnix(now == 0 ? T : now).ToLocalTime(), Save = delegate { } };
        }

        // ------------------------------------------------------------------ recall
        [Test]
        static void Recall_KeepsOnlyRelevant_BestFirst_ShortTimeout()
        {
            var store = new FakeMemoryStore();
            store.OnSearch = q => new List<MemoryHit>
            {
                new MemoryHit { Id = "a", Text = "weak", Score = 0.29 }, new MemoryHit { Id = "b", Text = "good", Score = 0.6 },
                new MemoryHit { Id = "c", Text = "ok", Score = 0.3 }, new MemoryHit { Id = "d", Text = "", Score = 0.9 }
            };
            var r = new MemoryRecall(store).Relevant("capstone demo", 4);
            Assert.Equal("good|ok", string.Join("|", r.Select(h => h.Text).ToArray()), "score ≥ 0.3, best first, empty text dropped");
            Assert.Equal(MemoryRecall.TimeoutMs, store.Timeouts[0], "the short timeout, not the chat's 8 s");
            Assert.True(MemoryRecall.TimeoutMs <= 2000, "cards never wait long");
            Assert.Equal(0, new MemoryRecall(store).Relevant("   ", 3).Count, "blank query: nothing");
            Assert.Equal(1, store.Queries.Count, "blank query: no call");
        }

        [Test]
        static void Recall_NotSetUp_NoCalls_OneLineHint()
        {
            var store = new FakeMemoryStore { IsReady = false, StatusText = "not set up · run setup-memory.cmd" }.With("1", "Demo is on the 20th");
            var recall = new MemoryRecall(store);
            Assert.Equal(0, recall.Relevant("demo", 3).Count, "nothing");
            Assert.Equal(0, recall.ForProjects(new[] { "milo", "demo" }, 6).Count, "nothing per project");
            Assert.Equal(0, store.Queries.Count, "not one HTTP call while memory is off");
            Assert.Equal("Memory not set up · run setup-memory.cmd · /memory", recall.Hint(), "hint");
            Assert.Equal("Memory is off · /memory", MemoryRecall.Hint(new FakeMemoryStore { IsReady = false, StatusText = "off" }), "off");
            Assert.Equal("Memory is off · /memory", MemoryRecall.Hint(null), "no store");
            Assert.True(MemoryRecall.Hint(store).IndexOf('\n') < 0, "one line");
            Assert.True(new MemoryRecall(new FakeMemoryStore()).Hint() == null, "ready: no hint");
        }

        [Test]
        static void Recall_SlowAnswer_BacksOff_ThenTriesAgain()
        {
            long now = 1000;
            var store = new FakeMemoryStore().With("1", "milo demo is on the 20th");
            store.AfterSearch = delegate { now += MemoryRecall.TimeoutMs; };   // every call takes the whole timeout
            var recall = new MemoryRecall(store, () => now);
            recall.Relevant("milo demo", 2);
            Assert.False(recall.Available, "a timed-out call stops further asking");
            Assert.Equal(0, recall.ForProjects(new[] { "milo", "sentinel", "notes" }, 6).Count, "no searches while backing off");
            Assert.Equal(1, store.Queries.Count, "no waits pile up");
            Assert.Equal("Memory is slow to answer right now · /memory", recall.Hint(), "hint while backing off");
            now += MemoryRecall.BackoffMs + 1;
            store.AfterSearch = null;
            Assert.True(recall.Available, "asks again after the back-off");
            Assert.Equal(1, recall.Relevant("milo demo", 2).Count, "and answers");
        }

        [Test]
        static void ForProjects_OnePerProject_NeverTheSameMemoryTwice_Capped()
        {
            var store = new FakeMemoryStore().With("1", "milo demo is on the 20th").With("2", "sentinel graph needs a security review");
            var r = new MemoryRecall(store).ForProjects(new[] { "milo", "Milo", "sentinel", "milo demo", null, "", "other" }, 3);
            Assert.Equal("milo demo is on the 20th", r["milo"].Text, "milo");
            Assert.Equal("sentinel graph needs a security review", r["sentinel"].Text, "sentinel");
            Assert.False(r.ContainsKey("milo demo"), "the milo memory isn't repeated for another project");
            Assert.Equal(3, store.Queries.Count, "distinct names, at most 3 projects searched");
        }

        // ------------------------------------------------------------------ meeting brief
        [Test]
        static void MeetingBrief_ShowsUpToTwoMemories_NotInAiFacts()
        {
            var store = new FakeMemoryStore().With("1", "Priya owns the capstone backend").With("2", "Capstone demo is on December 20")
                                             .With("3", "Capstone slides need a demo video").With("4", "Likes tea");
            var o = Meeting("Capstone sync", "Priya Nair", "Anuroop Phukan");
            var m = MeetingBrief.Build(o, null, null, null, null, T, TimeZoneInfo.Local, "Anuroop");
            MeetingBrief.AttachMemories(m, new MemoryRecall(store), "Anuroop");
            Assert.Equal(2, m.Memories.Count, "at most 2");
            Assert.True(store.Queries.Count == 1 && store.Queries[0].Contains("Capstone sync") && store.Queries[0].Contains("Priya Nair"), "one search: title + attendees: " + store.Queries[0]);
            Assert.False(store.Queries[0].Contains("Anuroop"), "your own name left out");
            Assert.True(m.ToText().Contains("\nRemembered: "), "bar text: " + m.ToText());
            var rows = m.ToRows(null);
            Assert.True(rows.Any(r => r.Section == "Remembered"), "card section");
            string facts = m.AiFacts();
            foreach (var x in store.Items) Assert.False(facts.Contains(x.Text), "memories never go to the Summarize call");
            Assert.True(m.MemoryNote == null, "no hint when memory is on");
        }

        [Test]
        static void MeetingBrief_MemoryOff_StillWorks_WithHint()
        {
            var store = new FakeMemoryStore { IsReady = false, StatusText = "needs an OpenAI API key" };
            var m = MeetingBrief.Build(Meeting("Capstone sync"), null, null, null, null, T, TimeZoneInfo.Local, "");
            MeetingBrief.AttachMemories(m, new MemoryRecall(store), "");
            Assert.Equal(0, m.Memories.Count, "no memories");
            Assert.Equal(0, store.Queries.Count, "no call");
            Assert.True(m.ToText().EndsWith("\nMemory needs an OpenAI API key · /memory"), "one hint line: " + m.ToText());
            Assert.True(m.ToRows(null).Count(r => r.Main == m.MemoryNote) == 1, "one hint row");
            MeetingBrief.AttachMemories(m, null, "");   // no recall at all: unchanged, no crash
        }

        [Test]
        static void Command_Meeting_WithRecall_AddsMemories()
        {
            string dir = Path.Combine(Path.GetTempPath(), "milo-memory-cal-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
            try
            {
                string start = Journal.FromUnix(T + 3600).ToString("yyyyMMdd'T'HHmmss'Z'"), end = Journal.FromUnix(T + 5400).ToString("yyyyMMdd'T'HHmmss'Z'");
                File.WriteAllText(Path.Combine(dir, "cal.ics"), "BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:x\r\nSUMMARY:Capstone review\r\nDTSTART:" + start + "\r\nDTEND:" + end + "\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n");
                var store = new FakeMemoryStore().With("1", "Capstone demo is on December 20");
                var s = new Settings { CalendarIcsPaths = new[] { dir } };
                var ctx = Ctx(store, s); ctx.Recall = new MemoryRecall(store);
                string r = Commands.Run("/meeting", ctx);
                Assert.True(r.Contains("Remembered: Capstone demo is on December 20"), r);
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        // ------------------------------------------------------------------ /shift
        [Test]
        static void Shift_OneMemoryPerProject_OnCardAndText_NeverInJson()
        {
            var tracker = new ShiftTracker();
            tracker.Feed(new ClaudeEvent("idle", null) { Hook = "SessionStart", Session = "aaaa1111", Project = "milo" }, T);
            tracker.Feed(new ClaudeEvent("idle", null) { Hook = "SessionStart", Session = "bbbb2222", Project = "sentinel" }, T);
            var store = new FakeMemoryStore().With("1", "milo demo is on the 20th").With("2", "Likes tea");
            var m = ShiftView.Build(tracker.Snapshot(), null, T);
            ShiftView.AttachMemories(m, new MemoryRecall(store));
            Assert.Equal(1, m.Memories.Count, "only the relevant one");
            Assert.True(m.ToText().Contains("Remembered: milo: milo demo is on the 20th"), m.ToText());
            Assert.True(m.ToRows().Any(r => r.Section == "Remembered"), "card section");
            Assert.False(m.ToJson().Contains("demo is on"), "GET /sessions stays counts and names");
            Assert.Equal(2, store.Queries.Count, "one search per project");

            var off = ShiftView.Build(tracker.Snapshot(), null, T);
            ShiftView.AttachMemories(off, new MemoryRecall(new FakeMemoryStore { IsReady = false, StatusText = "not set up · run setup-memory.cmd" }));
            Assert.True(off.ToText().EndsWith("\nMemory not set up · run setup-memory.cmd · /memory"), "hint: " + off.ToText());
            Assert.Equal(0, off.Memories.Count, "none");
        }

        // ------------------------------------------------------------------ the digest
        [Test]
        static void Digest_ProjectsAndCounts_NoTitlesAppsOrPaths()
        {
            long day = RecapCompactor.DayStartUtc(T, TimeZoneInfo.Local);
            var spans = new List<JournalSpan>
            {
                new JournalSpan { StartUtc = At(9, 0), EndUtc = At(10, 30), App = "Code", Title = "secret-plan.md - milo - Visual Studio Code", Project = "milo" },
                new JournalSpan { StartUtc = At(11, 0), EndUtc = At(11, 40), App = "chrome", Title = "Bank of Somewhere - statement", Project = null },
                new JournalSpan { StartUtc = At(12, 0), EndUtc = At(12, 20), App = "Code", Title = "x", Project = "C:\\Users\\me\\sentinel" },
            };
            var events = new List<JournalEvent>
            {
                new JournalEvent("commit", At(10, 0), "milo", null), new JournalEvent("commit", At(10, 5), "milo", null),
                new JournalEvent("claude", At(9, 30), "milo", "working") { Session = "s1" }, new JournalEvent("claude", At(9, 40), "milo", "done") { Session = "s1" },
                new JournalEvent("shift", At(12, 5), "sentinel", "codex start") { Session = "c1" },
                new JournalEvent("meeting", At(13, 0), "milo", "Salary negotiation with HR"),
            };
            var focus = new List<FocusRecord> { new FocusRecord { StartUtc = At(9, 0), EndUtc = At(9, 25), FocusedMin = 25 } };
            string d = JournalDigest.Build(spans, events, focus, new[] { "My demo is on the 20th", "my api key is sk-abcdefghijklmnopqrstuv" }, day, T, TimeZoneInfo.Local);
            Assert.True(d != null, "a digest");
            Assert.True(d.Contains("worked on: milo 1 h 30 min, sentinel 20 min"), d);
            Assert.True(d.Contains("commits: milo 2"), d);
            Assert.True(d.Contains("coding-agent sessions: 2 (milo, sentinel)"), d);
            Assert.True(d.Contains("focused: 25 min") && d.Contains("meetings: 1"), d);
            Assert.True(d.Contains("my note: My demo is on the 20th"), d);
            foreach (var bad in new[] { "secret-plan", "Visual Studio", "Bank", "chrome", "Code", "Users", "C:", "\\", "Salary", "sk-" })
                Assert.False(d.Contains(bad), "leaves out '" + bad + "': " + d);
            Assert.True(d.Length <= JournalDigest.MaxChars, "bounded");
            Assert.True(JournalDigest.Build(null, null, null, null, day, T, TimeZoneInfo.Local) == null, "nothing → null");
        }

        [Test]
        static void Digest_LeavesOutPrivateStretches()
        {
            long day = RecapCompactor.DayStartUtc(T, TimeZoneInfo.Local);
            var spans = new List<JournalSpan>
            {
                new JournalSpan { StartUtc = At(9, 0), EndUtc = At(9, 30), Project = "milo" },
                new JournalSpan { StartUtc = At(10, 10), EndUtc = At(10, 50), Project = "hidden" },
                new JournalSpan { StartUtc = At(13, 10), EndUtc = At(13, 50), Project = "later" },
            };
            var events = new List<JournalEvent>
            {
                new JournalEvent("private_on", At(10, 0), null, null), new JournalEvent("commit", At(10, 20), "hidden", null),
                new JournalEvent("private_off", At(11, 0), null, null), new JournalEvent("private_on", At(13, 0), null, null),   // still private now
            };
            var st = JournalDigest.PrivateStretches(events, day, T);
            Assert.Equal(2, st.Count, "two stretches, the last open-ended");
            string d = JournalDigest.Build(spans, events, null, null, day, T, TimeZoneInfo.Local);
            Assert.True(d.Contains("milo 30 min"), d);
            Assert.False(d.Contains("hidden") || d.Contains("later") || d.Contains("commits"), "nothing from /private time: " + d);
            var offOnly = JournalDigest.PrivateStretches(new[] { new JournalEvent("private_off", At(8, 0), null, null) }, day, T);
            Assert.True(offOnly.Count == 1 && offOnly[0][0] == day, "an 'off' with no 'on' today: private since midnight");
        }

        // ------------------------------------------------------------------ the distiller
        [Test]
        static void Distiller_OptIn_OncePerDay_InferUnderBudget()
        {
            var j = NewJournal();
            try
            {
                j.InsertSpan(At(9, 0), At(10, 0), "Code", "notes.txt - milo", "milo");
                j.RecordEvent(new JournalEvent("commit", At(9, 30), "milo", null));
                var store = new FakeMemoryStore { AddReturns = new List<string> { "User worked on milo on December 12, 2026" } };
                var s = new Settings();
                var notes = new DigestNotes(); notes.Add(At(9, 10), "Demo is on the 20th"); notes.Add(At(9, 11), "password is hunter2");
                int saves = 0; Action save = delegate { saves++; };

                Assert.False(s.MemoryFromJournal, "off by default");
                var r = MemoryDistiller.Run(store, s, j, notes, T, TimeZoneInfo.Local, false, save);
                Assert.True(r.Reason == "off" && store.Adds.Count == 0, "off: nothing sent");

                s.MemoryFromJournal = true;
                r = MemoryDistiller.Run(store, s, j, notes, T, TimeZoneInfo.Local, true, save);
                Assert.True(r.Reason == "budget" && store.Adds.Count == 0, "over budget: nothing sent");

                s.JournalPrivate = true;
                r = MemoryDistiller.Run(store, s, j, notes, T, TimeZoneInfo.Local, false, save);
                Assert.True(r.Reason == "private" && store.Adds.Count == 0, "/private: nothing sent");
                s.JournalPrivate = false;

                var off = new FakeMemoryStore { IsReady = false, StatusText = "not set up · run setup-memory.cmd" };
                r = MemoryDistiller.Run(off, s, j, notes, T, TimeZoneInfo.Local, false, save);
                Assert.True(r.Reason == "not-ready" && r.Message.Contains("/memory"), "not set up: a hint, no exception");

                r = MemoryDistiller.Run(store, s, j, notes, T, TimeZoneInfo.Local, false, save);
                Assert.True(r.Sent && r.Added == 1, "sent: " + r.Message);
                Assert.Equal(1, store.Adds.Count, "one message");
                Assert.True(store.Adds[0].Value, "with infer (one compact extraction call)");
                Assert.Equal("journal", store.AddSources[0], "source");
                Assert.True(store.Adds[0].Key.Contains("milo 1 h") && store.Adds[0].Key.Contains("Demo is on the 20th"), store.Adds[0].Key);
                Assert.False(store.Adds[0].Key.Contains("notes.txt") || store.Adds[0].Key.Contains("hunter2"), "no titles, no secrets");
                Assert.Equal(MemoryDistiller.Today(T, TimeZoneInfo.Local), s.MemoryDigestDate, "today marked");
                Assert.Equal(1, saves, "saved once");

                r = MemoryDistiller.Run(store, s, j, notes, T + 600, TimeZoneInfo.Local, false, save);
                Assert.True(r.Reason == "done" && store.Adds.Count == 1, "at most once a day");
                r = MemoryDistiller.Run(store, s, j, notes, T + 86400, TimeZoneInfo.Local, false, save);
                Assert.True(r.Reason == "empty" && store.Adds.Count == 1, "tomorrow: today's journal is empty, nothing sent");

                var failing = new FakeMemoryStore { AddThrows = true }; s.MemoryDigestDate = null;
                r = MemoryDistiller.Run(failing, s, j, notes, T, TimeZoneInfo.Local, false, save);
                Assert.True(r.Reason == "error" && s.MemoryDigestDate == null, "a failed send isn't marked as done");
            }
            finally { Cleanup(j); }
        }

        [Test]
        static void Forget_DropsDigestNotes_InRange_AndRespectsForgottenJournal()
        {
            var j = NewJournal();
            try
            {
                var s = new Settings { MemoryFromJournal = true };
                var notes = new DigestNotes();
                notes.Add(T - 300, "Demo moved to the 21st");
                notes.Add(T - 7200, "Exam on Monday");
                j.InsertSpan(T - 600, T - 60, "Code", "x", "secretproj");
                j.InsertSpan(T - 7200, T - 6000, "Code", "y", "milo");
                var ctx = new CommandContext { Settings = s, Notes = notes, NowLocal = Journal.FromUnix(T).ToLocalTime(), Save = delegate { },
                                               Recorder = new JournalRecorder(j, s.JournalExclude, t => s.JournalPausedAt(t)) };
                string reply = Commands.Run("/forget 15m", ctx);
                Assert.True(reply.StartsWith("Forgot the last 15 min"), reply);
                Assert.Equal(1, notes.Count, "the note in the range is gone");
                var store = new FakeMemoryStore();
                var r = MemoryDistiller.Run(store, s, j, notes, T, TimeZoneInfo.Local, false, null);
                Assert.True(r.Sent, r.Message);
                Assert.False(store.Adds[0].Key.Contains("secretproj") || store.Adds[0].Key.Contains("21st"), "nothing from the forgotten range: " + store.Adds[0].Key);
                Assert.True(store.Adds[0].Key.Contains("milo") && store.Adds[0].Key.Contains("Exam on Monday"), store.Adds[0].Key);

                string again = Commands.Run("/forget 15m", ctx);
                Assert.True(again.Contains("already in memory") && again.Contains("/memory forget"), "says the digest already went: " + again);
            }
            finally { Cleanup(j); }
        }

        [Test]
        static void DigestNotes_SkipSecrets_AndShortOnes()
        {
            var n = new DigestNotes();
            n.Add(T, "ok"); n.Add(T, "my token is abc123"); n.Add(T, "ghp_abcdefghijklmnopqrstuvwx"); n.Add(T, "Capstone demo is on the 20th");
            Assert.Equal(1, n.Count, "only the real note");
        }

        // ------------------------------------------------------------------ /memory
        [Test]
        static void Command_Memory_Status_ReadyAndNotSetUp()
        {
            MemoryCommands.ResetForTests();
            var ready = Commands.Run("/memory", Ctx(new FakeMemoryStore().With("1", "a").With("2", "b")));
            Assert.True(ready.StartsWith("Memory is on: 2 things remembered"), ready);
            Assert.True(ready.Contains("Journal → memory: off"), "the opt-in is shown: " + ready);
            var notSet = Commands.Run("/memory status", Ctx(new FakeMemoryStore { IsReady = false, StatusText = "not set up · run setup-memory.cmd" }));
            Assert.True(notSet.StartsWith("Memory isn't on: not set up") && notSet.Contains("setup-memory.cmd") && notSet.Contains("Ollama"), notSet);
            var key = Commands.Run("/memory", Ctx(new FakeMemoryStore { IsReady = false, StatusText = "needs an OpenAI API key" }));
            Assert.True(key.Contains("API key"), key);
            Assert.True(Commands.Run("/memory list", Ctx(new FakeMemoryStore { IsReady = false, StatusText = "off" })).StartsWith("Memory isn't on"), "list while off: a hint");
            Assert.True(Commands.Run("/memory", new CommandContext { Settings = new Settings(), NowLocal = DateTime.Now }).Contains("isn't available"), "no store");
            Assert.True(Commands.HelpText().Contains("/memory"), "in /help");
        }

        [Test]
        static void Command_Memory_List_And_JournalToggle()
        {
            var store = new FakeMemoryStore();
            for (int i = 1; i <= 17; i++) store.With(i.ToString(), "fact " + i);
            string list = Commands.Run("/memory list", Ctx(store));
            Assert.True(list.StartsWith("I remember 17 things:") && list.Contains("\n15. fact 15") && !list.Contains("fact 16") && list.Contains("+2 more"), list);
            Assert.True(Commands.Run("/memory list", Ctx(new FakeMemoryStore())).StartsWith("Nothing yet"), "empty");

            var s = new Settings(); int saves = 0;
            var ctx = Ctx(store, s); ctx.Save = delegate { saves++; };
            Assert.True(Commands.Run("/memory journal on", ctx).StartsWith("Journal → memory on"), "on");
            Assert.True(s.MemoryFromJournal && saves == 1, "saved");
            Commands.Run("/memory journal off", ctx);
            Assert.False(s.MemoryFromJournal, "off");
            Assert.True(Commands.Run("/memory banana", ctx).StartsWith("Try /memory"), "unknown: usage");
        }

        [Test]
        static void Command_Memory_Forget_SubstringThenMeaning_NeverAWeakMatch()
        {
            var store = new FakeMemoryStore().With("1", "Capstone demo is on December 20").With("2", "DBMS exam is on Monday").With("3", "Exam hall is B-204");
            Assert.Equal("Forgotten: Capstone demo is on December 20", Commands.Run("/memory forget capstone", Ctx(store)), "the one containing the words");
            Assert.Equal("1", store.Deleted.Single(), "deleted it");

            string amb = Commands.Run("/memory forget exam", Ctx(store));
            Assert.True(amb.StartsWith("Which one? Nothing was deleted.") && amb.Contains("DBMS") && amb.Contains("B-204"), amb);
            Assert.Equal(1, store.Deleted.Count, "nothing deleted when it's ambiguous");

            store.OnSearch = q => new List<MemoryHit> { new MemoryHit { Id = "2", Text = "DBMS exam is on Monday", Score = 0.45 } };
            string weak = Commands.Run("/memory forget the database test", Ctx(store));
            Assert.True(weak.StartsWith("I don't remember anything like that"), "a weak match is never deleted: " + weak);
            Assert.Equal(1, store.Deleted.Count, "still nothing deleted");

            store.OnSearch = q => new List<MemoryHit> { new MemoryHit { Id = "2", Text = "DBMS exam is on Monday", Score = 0.8 }, new MemoryHit { Id = "3", Text = "Exam hall is B-204", Score = 0.4 } };
            Assert.Equal("Forgotten: DBMS exam is on Monday", MemoryCommands.ForgetText(store, "my database test"), "a close match by meaning (bar's \"forget …\")");
            Assert.True(Commands.Run("/memory forget", Ctx(store)).StartsWith("Forget what?"), "no words");
            Assert.True(MemoryCommands.ForgetText(store, "ab").StartsWith("I don't remember"), "too short to match anything");
        }

        [Test]
        static void Command_Memory_Clear_NeedsSecondYes_WithinTwoMinutes()
        {
            MemoryCommands.ResetForTests();
            var store = new FakeMemoryStore().With("1", "a fact").With("2", "another fact");
            Assert.True(Commands.Run("/memory clear yes", Ctx(store)).StartsWith("To delete everything"), "yes without asking first");
            Assert.Equal(2, store.Items.Count, "nothing deleted");

            string ask = Commands.Run("/memory clear", Ctx(store));
            Assert.True(ask.Contains("deletes all 2 memories") && ask.Contains("/memory clear yes"), ask);
            Assert.Equal(2, store.Items.Count, "asking deletes nothing");
            Assert.True(Commands.Run("/memory clear yes", Ctx(store, null, T + MemoryCommands.ClearConfirmSeconds + 1)).StartsWith("To delete everything"), "too late");
            Assert.Equal(2, store.Items.Count, "still nothing deleted");

            Commands.Run("/memory clear", Ctx(store));
            string done = Commands.Run("/memory clear yes", Ctx(store, null, T + 30));
            Assert.Equal("Cleared: deleted all 2 memories.", done, "confirmed");
            Assert.Equal(0, store.Items.Count, "all gone");
            Assert.True(Commands.Run("/memory clear yes", Ctx(store, null, T + 40)).StartsWith("To delete everything"), "one yes per ask");
            Assert.Equal("There's nothing in memory to clear.", Commands.Run("/memory clear", Ctx(store)), "empty");
        }

        [Test]
        static void Command_Memory_SlowWork_GoesToBackground()
        {
            var store = new FakeMemoryStore().With("1", "a fact");
            var queued = new List<Func<string>>();
            var ctx = Ctx(store); ctx.Background = w => queued.Add(w);
            Assert.True(Commands.Run("/memory list", ctx) == null, "replies later");
            Assert.Equal(1, queued.Count, "queued, not run on the caller's (UI) thread");
            Assert.True(queued[0]().StartsWith("I remember 1 thing"), "the reply");
            Assert.True(Commands.Run("/memory", ctx) != null, "status needs no HTTP: answered right away");
        }

        [Test]
        static void Command_Memory_Digest_UsesTheDistiller()
        {
            var j = NewJournal();
            try
            {
                j.InsertSpan(At(9, 0), At(10, 0), "Code", "t", "milo");
                var s = new Settings();
                var store = new FakeMemoryStore();
                var ctx = Ctx(store, s); ctx.Recorder = new JournalRecorder(j, s.JournalExclude, t => s.JournalPausedAt(t));
                ctx.OverBudget = () => false;
                Assert.True(Commands.Run("/memory digest", ctx).Contains("/memory journal on"), "off by default: says how to opt in");
                Assert.Equal(0, store.Adds.Count, "nothing sent");
                s.MemoryFromJournal = true;
                Assert.True(Commands.Run("/memory digest", ctx).StartsWith("Sent today's digest"), "sent");
                Assert.True(Commands.Run("/memory digest", ctx).StartsWith("Today's digest already went"), "once a day");
                ctx.OverBudget = () => true; s.MemoryDigestDate = null;
                Assert.True(Commands.Run("/memory digest", ctx).Contains("budget"), "over budget");
                Assert.Equal(1, store.Adds.Count, "one send in all");
            }
            finally { Cleanup(j); }
        }

        [Test]
        static void Settings_MemoryFromJournal_DefaultsOff()
        {
            var s = new Settings();
            Assert.False(s.MemoryFromJournal, "off");
            Assert.True(s.MemoryDigestDate == null, "never sent");
            var old = new System.Web.Script.Serialization.JavaScriptSerializer().Deserialize<Settings>("{\"Name\":\"x\"}");
            Assert.False(old.MemoryFromJournal, "an older settings.json stays off");
        }
    }
}
