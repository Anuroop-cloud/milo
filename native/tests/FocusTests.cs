// FocusTests.cs — /focus: focused minutes (minus idle), one nudge per distraction episode with a 5-minute cooldown,
// stopping early, the growth meter, and the journal's v1 → v2 migration. Journals live under %TEMP%; settings are
// in-memory only (the save callback just counts), so nothing touches %APPDATA%\Milo or %LOCALAPPDATA%\Milo.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Milo.Tests
{
    static class FocusTests
    {
        const long T0 = 1796000000;

        static Journal NewJournal()
        {
            string dir = Path.Combine(Path.GetTempPath(), "milo-focus-test-" + Guid.NewGuid().ToString("N"));
            return new Journal(Path.Combine(dir, "journal.db"));
        }

        static void Cleanup(Journal j)
        {
            j.Dispose();
            try { Directory.Delete(Path.GetDirectoryName(j.FilePath), true); } catch { }
        }

        static FocusNudger DefaultNudger() { return new FocusNudger(FocusNudger.DefaultApps, FocusNudger.DefaultTitles); }

        /// <summary>Ticks every 15 s from start (exclusive) to end (inclusive); app/idle chosen per moment.</summary>
        static List<FocusEvent> Run(FocusSession s, long from, long to, Func<long, string> app, Func<long, double> idle)
        {
            var evs = new List<FocusEvent>();
            for (long t = from + 15; t <= to; t += 15) evs.Add(s.Tick(t, app(t), null, idle(t)));
            return evs;
        }

        // ------------------------------------------------------------------ minutes
        [Test]
        static void Session_25Minutes_LogsAll25_AndCompletesOnce()
        {
            var s = new FocusSession(T0, 25, DefaultNudger());
            var evs = Run(s, T0, T0 + 25 * 60 + 60, t => "Code", t => 1);
            Assert.Equal(25, s.FocusedMinutes, "focused minutes");
            Assert.Equal(1, evs.Count(e => e == FocusEvent.Completed), "completed exactly once");
            Assert.True(s.Finished && s.Completed, "finished and completed");
            Assert.Equal(0, s.Nudges, "no nudges while working");
            Assert.Equal(T0 + 1500, s.ToRecord().EndUtc, "ends at the planned end");
        }

        [Test]
        static void Session_IdleTimeDoesNotCount()
        {
            // no input from minute 10 to minute 15 (idle grows from 0); input again from minute 15
            long idleFrom = T0 + 600, idleTo = T0 + 900;
            var s = new FocusSession(T0, 25, DefaultNudger());
            Run(s, T0, T0 + 1500, t => "Code", t => t > idleFrom && t < idleTo ? t - idleFrom : 1);
            Assert.Equal(20, s.FocusedMinutes, "25 minutes minus 5 idle");
            Assert.True(s.Completed, "still completes");
        }

        [Test]
        static void Session_ShortPauseUnderTwoMinutes_StillCounts()
        {
            var s = new FocusSession(T0, 10, DefaultNudger());
            Run(s, T0, T0 + 600, t => "Code", t => t > T0 + 120 && t < T0 + 210 ? t - (T0 + 120) : 1);   // 90 s reading, no input
            Assert.Equal(10, s.FocusedMinutes, "a pause under the idle threshold is still focus");
        }

        [Test]
        static void Session_SleepGapCountsNothing()
        {
            var s = new FocusSession(T0, 60, DefaultNudger());
            Run(s, T0, T0 + 300, t => "Code", t => 1);
            s.Tick(T0 + 2400, "Code", null, 1);   // PC slept for 35 minutes
            Run(s, T0 + 2400, T0 + 2460, t => "Code", t => 1);
            Assert.Equal(6, s.FocusedMinutes, "5 min before + 1 min after; the gap counts nothing");
        }

        // ------------------------------------------------------------------ nudges
        [Test]
        static void Nudge_SwitchingBackAndForthWithinOneEpisode_NudgesExactlyOnce()
        {
            var s = new FocusSession(T0, 25, DefaultNudger());
            int nudges = 0;
            // Discord / Code / Discord / Code ... every 30 s for 10 minutes: never 60 s back on work, so one episode
            for (long t = T0 + 60; t <= T0 + 660; t += 15)
                if (s.Tick(t, ((t - T0) / 30) % 2 == 0 ? "Discord" : "Code", null, 1) == FocusEvent.Nudge) nudges++;
            Assert.Equal(1, nudges, "one nudge for the whole episode");
            Assert.Equal(1, s.Nudges, "session count");
        }

        [Test]
        static void Nudge_NewEpisodeAfter60sBack_RespectsTheFiveMinuteCooldown()
        {
            var n = DefaultNudger();
            Assert.True(n.Tick(T0, "Discord", null, false), "first distraction nudges");
            Assert.False(n.Tick(T0 + 15, "Discord", null, false), "same episode");
            Assert.False(n.Tick(T0 + 30, "Code", null, false), "back to work");
            Assert.False(n.Tick(T0 + 90, "Code", null, false), "60 s back: the episode ends");
            Assert.False(n.InEpisode, "episode over");
            Assert.False(n.Tick(T0 + 120, "Spotify", null, false), "new episode, but only 2 minutes since the last nudge");
            Assert.False(n.Tick(T0 + 285, "Spotify", null, false), "still inside the cooldown");
            Assert.True(n.Tick(T0 + 300, "Spotify", null, false), "cooldown over, this episode hasn't been nudged yet");
            Assert.False(n.Tick(T0 + 315, "Spotify", null, false), "and only once");
            // a fresh episode well after the cooldown nudges right away
            n.Tick(T0 + 330, "Code", null, false); n.Tick(T0 + 400, "Code", null, false);
            Assert.True(n.Tick(T0 + 700, "steam", null, false), "new episode after the cooldown");
        }

        [Test]
        static void Nudge_ShortPeekAtWorkDoesNotEndTheEpisode()
        {
            var n = DefaultNudger();
            Assert.True(n.Tick(T0, "Discord", null, false), "nudge");
            n.Tick(T0 + 15, "Code", null, false);
            n.Tick(T0 + 59, "Code", null, false);              // 44 s back: not enough
            n.Tick(T0 + 60, "Discord", null, false);
            Assert.True(n.InEpisode, "still the same episode");
            Assert.False(n.Tick(T0 + 1000, "Discord", null, false), "same episode never nudges twice, even after the cooldown");
        }

        [Test]
        static void Nudge_MatchesProcessNamesAndTitleWords_CaseInsensitive_NotWhileIdle()
        {
            var n = DefaultNudger();
            Assert.True(n.IsDistraction("discord", null), "process name, any case");
            Assert.True(n.IsDistraction("DISCORD.exe", null), ".exe tolerated");
            Assert.False(n.IsDistraction("DiscordHelperTool", null), "process names match exactly");
            Assert.True(n.IsDistraction("chrome", "lofi beats - YouTube - Google Chrome"), "title word");
            Assert.True(n.IsDistraction("msedge", "Home / x.com"), "X.com");
            Assert.False(n.IsDistraction("chrome", "Files - dropbox.com - Google Chrome"), "x.com inside another word doesn't count");
            Assert.False(n.IsDistraction("Code", "Journal.cs - milo - Visual Studio Code"), "work");
            Assert.False(n.IsDistraction(null, null), "nothing in front");
            Assert.False(n.Tick(T0, "Discord", null, true), "no nudge while idle");
            Assert.True(n.Tick(T0 + 15, "Discord", null, false), "nudge once you're active on it");
        }

        // ------------------------------------------------------------------ controller + persistence
        static FocusController Controller(Settings st, Journal j, List<int> saves)
        {
            return new FocusController(st, () => j, () => saves.Add(1), null);
        }

        [Test]
        static void Controller_FullSession_LogsRowAndGrowsTheMeter()
        {
            var j = NewJournal();
            try
            {
                var st = new Settings(); st.FocusMinutesTotal = 50; var saves = new List<int>();
                var c = Controller(st, j, saves);
                var ctx = new CommandContext { Settings = st, Focus = c, NowLocal = Journal.FromUnix(T0).ToLocalTime() };
                string start = Commands.Run("/focus", ctx);
                Assert.True(start.Contains("25 min"), "default 25 minutes: " + start);
                Assert.True(c.Active, "running");
                long s0 = ctx.NowUtc;
                FocusTick done = null;
                for (long t = s0 + 15; t <= s0 + 1500; t += 15) { var r = c.Tick(t, "Code", "x", 1); if (r.Event == FocusEvent.Completed) done = r; }
                Assert.True(done != null, "completed");
                Assert.True(done.Message.Contains("25 of 25") && done.Message.Contains("sprout"), "completion message has minutes and growth: " + done.Message);
                Assert.False(c.Active, "not running any more");
                Assert.Equal(75L, st.FocusMinutesTotal, "growth meter");
                Assert.Equal(1, saves.Count, "settings saved once");
                var rows = j.FocusSessions(0, long.MaxValue);
                Assert.Equal(1, rows.Count, "one row");
                Assert.Equal(25, rows[0].FocusedMin, "focused_min");
                Assert.Equal(25, rows[0].PlannedMin, "planned_min");
                Assert.True(rows[0].Completed, "completed");
                Assert.Equal(0, rows[0].Nudges, "nudges");
                Assert.Equal(s0, rows[0].StartUtc, "start");
            }
            finally { Cleanup(j); }
        }

        [Test]
        static void Controller_StopEarly_RecordsPartial_AndStatusShowsRemaining()
        {
            var j = NewJournal();
            try
            {
                var st = new Settings(); var saves = new List<int>();
                var c = Controller(st, j, saves);
                Assert.True(c.Command("50", T0).Contains("50 min"), "custom length");
                for (long t = T0 + 15; t <= T0 + 600; t += 15) c.Tick(t, t == T0 + 300 ? "Discord" : "Code", null, 1);
                string status = c.Command("", T0 + 600);
                Assert.True(status.Contains("40 min left"), "/focus while running reports what's left: " + status);
                Assert.True(c.Command("90", T0 + 600).Contains("left"), "a second /focus doesn't restart it");
                string stop = c.Command("stop", T0 + 610);
                Assert.True(stop.StartsWith("Focus stopped") && stop.Contains("10 of 50"), "stop reply: " + stop);
                var rows = j.FocusSessions(0, long.MaxValue);
                Assert.Equal(1, rows.Count, "row");
                Assert.Equal(10, rows[0].FocusedMin, "partial minutes");
                Assert.False(rows[0].Completed, "not completed");
                Assert.Equal(1, rows[0].Nudges, "the Discord moment nudged once");
                Assert.Equal(T0 + 610, rows[0].EndUtc, "ends when stopped");
                Assert.Equal(10L, st.FocusMinutesTotal, "partial minutes still grow the meter");
                Assert.True(c.Command("stop", T0 + 700).StartsWith("No focus"), "stop twice");
                Assert.True(c.Command("abc", T0 + 700).StartsWith("Try"), "bad argument");
                Assert.True(c.Command("0", T0 + 700).StartsWith("Try"), "zero minutes");
                Assert.True(c.Command("1h", T0 + 700).Contains("60 min"), "1h");
            }
            finally { Cleanup(j); }
        }

        [Test]
        static void Controller_WhileJournalPaused_NoRow_ButMeterStillGrows()
        {
            var j = NewJournal();
            try
            {
                var st = new Settings { JournalPrivate = true }; var saves = new List<int>();
                var c = Controller(st, j, saves);
                c.Command("5", T0);
                for (long t = T0 + 15; t <= T0 + 300; t += 15) c.Tick(t, "Code", null, 1);
                Assert.Equal(0, j.FocusSessions(0, long.MaxValue).Count, "/private: nothing written to the journal");
                Assert.Equal(5L, st.FocusMinutesTotal, "growth meter (settings) still counts");
                // no journal at all
                var c2 = new FocusController(st, () => null, null, null);
                c2.Command("1", T0); c2.Tick(T0 + 60, "Code", null, 1);
                Assert.Equal(6L, st.FocusMinutesTotal, "works without a journal");
            }
            finally { Cleanup(j); }
        }

        [Test]
        static void Command_WithoutController_SaysUnavailable()
        {
            var r = Commands.Run("/focus", new CommandContext { Settings = new Settings(), NowLocal = DateTime.Now });
            Assert.True(r.Contains("isn't available"), r);
        }

        // ------------------------------------------------------------------ growth
        [Test]
        static void Growth_Levels()
        {
            Assert.Equal("seedling", FocusGrowth.Level(0), "0");
            Assert.Equal("seedling", FocusGrowth.Level(59), "59");
            Assert.Equal("sprout", FocusGrowth.Level(60), "60");
            Assert.Equal("sprout", FocusGrowth.Level(299), "299");
            Assert.Equal("plant", FocusGrowth.Level(300), "300");
            Assert.Equal("plant", FocusGrowth.Level(1499), "1499");
            Assert.Equal("tree", FocusGrowth.Level(1500), "1500");
            Assert.Equal("tree", FocusGrowth.Level(99999), "lots");
            Assert.Equal("sprout · 85 min focused (215 more to plant)", FocusGrowth.Meter(85), "meter text");
            Assert.Equal("tree · 2000 min focused", FocusGrowth.Meter(2000), "top level has no next");
        }

        // ------------------------------------------------------------------ journal schema v2
        [Test]
        static void Migration_V1Database_UpgradesToV2_KeepingData()
        {
            string dir = Path.Combine(Path.GetTempPath(), "milo-focus-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, "journal.db");
            Journal j = null;
            try
            {
                // exactly the v1 schema as Milo shipped it
                using (var db = new SqliteDb(path))
                {
                    db.Exec("CREATE TABLE spans (id INTEGER PRIMARY KEY, start_utc INTEGER NOT NULL, end_utc INTEGER NOT NULL, app TEXT NOT NULL, title TEXT NOT NULL, project TEXT NULL)");
                    db.Exec("CREATE INDEX spans_start ON spans(start_utc)");
                    db.Exec("CREATE INDEX spans_end ON spans(end_utc)");
                    db.Exec("CREATE TABLE events (id INTEGER PRIMARY KEY, ts_utc INTEGER NOT NULL, kind TEXT NOT NULL, project TEXT NULL, detail TEXT NULL, session TEXT NULL)");
                    db.Exec("CREATE INDEX events_ts ON events(ts_utc)");
                    db.Exec("CREATE INDEX events_kind_ts ON events(kind, ts_utc)");
                    db.Exec("INSERT INTO spans(start_utc, end_utc, app, title, project) VALUES(?, ?, ?, ?, ?)", T0, T0 + 60, "Code", "a.cs - milo", "milo");
                    db.Exec("INSERT INTO events(ts_utc, kind, project, detail, session) VALUES(?, ?, ?, ?, ?)", T0 + 5, "commit", "milo", null, null);
                    db.Exec("PRAGMA user_version=1");
                }
                j = new Journal(path);
                Assert.Equal(2, j.UserVersion, "upgraded to v2");
                Assert.Equal(Journal.SchemaVersion, j.UserVersion, "current schema");
                Assert.Equal(1L, j.CountSpans(), "spans kept");
                Assert.Equal(1L, j.CountEvents(), "events kept");
                Assert.Equal("a.cs - milo", j.Spans(0, long.MaxValue)[0].Title, "span data intact");
                j.InsertFocusSession(new FocusRecord { StartUtc = T0, EndUtc = T0 + 1500, PlannedMin = 25, FocusedMin = 24, Nudges = 2, Completed = true });
                j.Dispose();
                j = new Journal(path);   // reopening a v2 file is a no-op migration
                Assert.Equal(2, j.UserVersion, "still v2");
                var rows = j.FocusSessions(0, long.MaxValue);
                Assert.Equal(1, rows.Count, "focus row survives reopen");
                Assert.Equal(24, rows[0].FocusedMin, "focused_min");
                Assert.Equal(2, rows[0].Nudges, "nudges");
            }
            finally
            {
                if (j != null) j.Dispose();
                try { Directory.Delete(dir, true); } catch { }
            }
        }

        [Test]
        static void Journal_ForgetAndPurge_AlsoRemoveFocusSessions()
        {
            var j = NewJournal();
            try
            {
                j.InsertFocusSession(new FocusRecord { StartUtc = T0, EndUtc = T0 + 600, PlannedMin = 10, FocusedMin = 10, Completed = true });
                j.InsertFocusSession(new FocusRecord { StartUtc = T0 + 5000, EndUtc = T0 + 5600, PlannedMin = 10, FocusedMin = 9 });
                Assert.Equal(1, j.Forget(T0 + 300, T0 + 400), "/forget over part of a session removes it");
                Assert.Equal(1, j.FocusSessions(0, long.MaxValue).Count, "the other one stays");
                j.Purge(1, T0 + 5600 + 2 * 86400);
                Assert.Equal(0, j.FocusSessions(0, long.MaxValue).Count, "retention purges old sessions");
            }
            finally { Cleanup(j); }
        }

        [Test]
        static void Settings_FocusAndRecapDefaults()
        {
            var s = new Settings();
            Assert.True(s.FocusDistractions.Contains("Discord"), "default apps");
            Assert.True(s.FocusDistractionTitles.Contains("YouTube"), "default titles");
            Assert.Equal(0L, s.FocusMinutesTotal, "meter starts at 0");
            Assert.Equal(400, s.RecapInputTokenBudget, "input budget");
            Assert.Equal(120, s.RecapOutputTokens, "output tokens");
        }
    }
}
