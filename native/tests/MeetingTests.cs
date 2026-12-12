// MeetingTests.cs — the meeting sidekick: .ics parsing (folding, escapes, TZID / UTC / all-day, VTIMEZONE fallback),
// recurrence (RRULE DAILY / WEEKLY with BYDAY, COUNT, UNTIL, INTERVAL, EXDATE, RECURRENCE-ID, DST), the mtime cache,
// firing with an injected clock, the brief's content and /meeting. Calendar files and journals live under %TEMP%;
// nothing touches the real settings.json, journal or calendar folders.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Milo.Tests
{
    static class MeetingTests
    {
        static long U(int y, int mo, int d, int h, int mi) { return Journal.ToUnix(new DateTime(y, mo, d, h, mi, 0, DateTimeKind.Utc)); }

        static string Cal(params string[] events)
        {
            return "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//test//EN\r\n" + string.Join("", events) + "END:VCALENDAR\r\n";
        }

        static string Ev(params string[] lines) { return "BEGIN:VEVENT\r\n" + string.Join("\r\n", lines) + "\r\nEND:VEVENT\r\n"; }

        static CalEvent One(string ics)
        {
            var list = Ics.Parse(ics);
            Assert.Equal(1, list.Count, "one event");
            return list[0];
        }

        static string TempDir() { string d = Path.Combine(Path.GetTempPath(), "milo-meeting-test-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }

        // ------------------------------------------------------------------ parsing
        [Test]
        static void Parse_UnfoldsLines_Unescapes_AndReadsPeople()
        {
            var e = One(Cal(Ev("UID:a1", "SUMMARY:Milo demo\\, planning\\; and",
                               "  more words",
                               "DTSTART:20261214T100000Z", "DTEND:20261214T103000Z",
                               "DESCRIPTION:Join here:\\nhttps://teams.microsoft.com/l/meetup-join/abc",
                               "\tdef",
                               "LOCATION:Room 4",
                               "ORGANIZER;CN=\"Riya Sen\":mailto:riya@example.com",
                               "ATTENDEE;CN=Priya Nair;ROLE=REQ-PARTICIPANT:mailto:priya@example.com",
                               "ATTENDEE:mailto:sam.lee@example.com",
                               "BEGIN:VALARM", "DESCRIPTION:Reminder", "TRIGGER:-PT10M", "END:VALARM")));
            Assert.Equal("Milo demo, planning; and more words", e.Summary, "folded + unescaped summary");
            Assert.True(e.Description.StartsWith("Join here:\nhttps://"), "\\n unescaped, alarm's DESCRIPTION ignored: " + e.Description);
            Assert.Equal("https://teams.microsoft.com/l/meetup-join/abcdef", e.Link, "link across a tab-folded line");
            Assert.Equal("Room 4", e.Location, "location");
            Assert.Equal("Riya Sen|Priya Nair|sam.lee", string.Join("|", e.Attendees.ToArray()), "organizer first, CN or e-mail local part");
            Assert.Equal(U(2026, 12, 14, 10, 0), e.StartUtc, "UTC start");
            Assert.Equal(1800L, e.DurationSeconds, "30 min");
        }

        [Test]
        static void Parse_TimeZones_WindowsIanaUtcAndAllDay()
        {
            var ny = One(Cal(Ev("UID:ny", "SUMMARY:NY", "DTSTART;TZID=America/New_York:20261214T090000", "DTEND;TZID=America/New_York:20261214T100000")));
            Assert.Equal(U(2026, 12, 14, 14, 0), ny.StartUtc, "IANA id, EST = UTC-5");
            Assert.Equal(3600L, ny.DurationSeconds, "DTEND in the same zone");

            var ber = One(Cal(Ev("UID:b", "SUMMARY:Berlin", "DTSTART;TZID=\"/mozilla.org/20070129_1/Europe/Berlin\":20260710T100000", "DURATION:PT45M")));
            Assert.Equal(U(2026, 7, 10, 8, 0), ber.StartUtc, "mozilla-style IANA id, CEST = UTC+2");
            Assert.Equal(2700L, ber.DurationSeconds, "DURATION");

            var ind = One(Cal(Ev("UID:i", "SUMMARY:IST", "DTSTART;TZID=India Standard Time:20261214T093000", "DTEND;TZID=India Standard Time:20261214T100000")));
            Assert.Equal(U(2026, 12, 14, 4, 0), ind.StartUtc, "Windows id (Outlook export)");

            var custom = One("BEGIN:VCALENDAR\r\nBEGIN:VTIMEZONE\r\nTZID:Customized Time Zone 7\r\nBEGIN:STANDARD\r\nDTSTART:16010101T000000\r\n" +
                             "TZOFFSETFROM:+0330\r\nTZOFFSETTO:+0330\r\nEND:STANDARD\r\nEND:VTIMEZONE\r\n" +
                             Ev("UID:c", "SUMMARY:Custom", "DTSTART;TZID=Customized Time Zone 7:20261214T120000") + "END:VCALENDAR\r\n");
            Assert.Equal(U(2026, 12, 14, 8, 30), custom.StartUtc, "fixed-offset VTIMEZONE");

            var allDay = One(Cal(Ev("UID:d", "SUMMARY:Holiday", "DTSTART;VALUE=DATE:20261225", "DTEND;VALUE=DATE:20261226")));
            Assert.True(allDay.AllDay, "all-day");
            Assert.Equal(86400L, allDay.DurationSeconds, "one day");
            var occ = new MeetingOccurrence { Event = allDay, StartUtc = allDay.StartUtc, EndUtc = allDay.StartUtc + 86400 };
            Assert.False(occ.Briefable, "all-day events get no brief");

            var cancelled = One(Cal(Ev("UID:x", "SUMMARY:Gone", "STATUS:CANCELLED", "DTSTART:20261214T100000Z")));
            Assert.True(cancelled.Cancelled, "cancelled");
        }

        [Test]
        static void Parse_BadInputNeverThrows()
        {
            Assert.Equal(0, Ics.Parse(null).Count, "null");
            Assert.Equal(0, Ics.Parse("garbage\r\nmore").Count, "garbage");
            var list = Ics.Parse(Cal(Ev("UID:bad", "SUMMARY:No start"), Ev("UID:bad2", "DTSTART:notadate"), Ev("UID:ok", "SUMMARY:Ok", "DTSTART:20261214T100000Z")));
            Assert.Equal(1, list.Count, "broken events skipped, the good one kept");
            long s; Assert.True(Ics.TryDuration("P1DT2H3M4S", out s) && s == 93784, "duration");
        }

        // ------------------------------------------------------------------ recurrence
        [Test]
        static void Rrule_WeeklyByDay_Count_ExDate()
        {
            // Mon 14 Dec 2026, MO/WE/FR × 5 = 14, 16, 18, 21, 23 Dec; EXDATE removes the 16th but still counts toward COUNT
            var e = One(Cal(Ev("UID:w", "SUMMARY:Standup", "DTSTART:20261214T090000Z", "DTEND:20261214T091500Z",
                               "RRULE:FREQ=WEEKLY;BYDAY=MO,WE,FR;COUNT=5", "EXDATE:20261216T090000Z")));
            var occ = Ics.Expand(new[] { e }, U(2026, 12, 1, 0, 0), U(2027, 2, 1, 0, 0));
            Assert.Equal("14,18,21,23", string.Join(",", occ.Select(o => Journal.FromUnix(o.StartUtc).Day.ToString()).ToArray()), "days");
            Assert.Equal(U(2026, 12, 14, 9, 15), occ[0].EndUtc, "end = start + duration");
        }

        [Test]
        static void Rrule_DailyUntil_Interval_AndTzExDate()
        {
            var e = One(Cal(Ev("UID:d", "SUMMARY:Every other day", "DTSTART;TZID=Asia/Kolkata:20261201T100000",
                               "RRULE:FREQ=DAILY;INTERVAL=2;UNTIL=20261207T235959Z", "EXDATE;TZID=Asia/Kolkata:20261205T100000")));
            var occ = Ics.Expand(new[] { e }, U(2026, 11, 1, 0, 0), U(2027, 1, 1, 0, 0));
            Assert.Equal("1,3,7", string.Join(",", occ.Select(o => Journal.FromUnix(o.StartUtc).Day.ToString()).ToArray()), "1, 3, (5 excluded), 7");
            Assert.Equal(U(2026, 12, 1, 4, 30), occ[0].StartUtc, "10:00 IST = 04:30 UTC");

            var weekly2 = One(Cal(Ev("UID:w2", "SUMMARY:Biweekly", "DTSTART:20261214T120000Z", "RRULE:FREQ=WEEKLY;INTERVAL=2;UNTIL=20270111")));
            var o2 = Ics.Expand(new[] { weekly2 }, U(2026, 12, 1, 0, 0), U(2027, 3, 1, 0, 0));
            Assert.Equal("14/12,28/12,11/1", string.Join(",", o2.Select(o => Journal.FromUnix(o.StartUtc).ToString("d/M", System.Globalization.CultureInfo.InvariantCulture)).ToArray()), "every 2 weeks, date UNTIL inclusive");
        }

        [Test]
        static void Rrule_KeepsWallClockAcrossDst_AndSkipsAheadForOldSeries()
        {
            // 09:00 New York every Monday: 13:00 UTC in October (EDT), 14:00 UTC after 1 Nov 2026 (EST)
            var e = One(Cal(Ev("UID:ny", "SUMMARY:NY weekly", "DTSTART;TZID=America/New_York:20261026T090000", "RRULE:FREQ=WEEKLY")));
            var occ = Ics.Expand(new[] { e }, U(2026, 10, 20, 0, 0), U(2026, 11, 5, 0, 0));
            Assert.Equal(2, occ.Count, "26 Oct and 2 Nov");
            Assert.Equal(U(2026, 10, 26, 13, 0), occ[0].StartUtc, "EDT");
            Assert.Equal(U(2026, 11, 2, 14, 0), occ[1].StartUtc, "EST");

            // a daily series that began in 2015 (no COUNT) is not walked day by day, and still lands on the right day
            var old = One(Cal(Ev("UID:old", "SUMMARY:Old daily", "DTSTART:20150105T080000Z", "RRULE:FREQ=DAILY")));
            var o2 = Ics.Expand(new[] { old }, U(2026, 12, 14, 0, 0), U(2026, 12, 15, 0, 0));
            Assert.Equal(1, o2.Count, "one in the window");
            Assert.Equal(U(2026, 12, 14, 8, 0), o2[0].StartUtc, "08:00 on the 14th");
            var w = One(Cal(Ev("UID:oldw", "SUMMARY:Old weekly", "DTSTART:20150105T080000Z", "RRULE:FREQ=WEEKLY;INTERVAL=3")));
            var o3 = Ics.Expand(new[] { w }, U(2026, 12, 1, 0, 0), U(2027, 1, 1, 0, 0));
            Assert.True(o3.Count >= 1 && o3.All(o => (o.StartUtc - w.StartUtc) % (21 * 86400L) == 0), "old weekly series keeps its 3-week rhythm");
        }

        [Test]
        static void RecurrenceId_MovesOneOccurrence_AndCancelledOverrideHidesIt()
        {
            string ics = Cal(
                Ev("UID:s", "SUMMARY:Series", "DTSTART:20261214T090000Z", "DURATION:PT30M", "RRULE:FREQ=DAILY;COUNT=3"),
                Ev("UID:s", "SUMMARY:Series (moved)", "RECURRENCE-ID:20261215T090000Z", "DTSTART:20261215T150000Z", "DURATION:PT30M"),
                Ev("UID:s", "SUMMARY:Series", "RECURRENCE-ID:20261216T090000Z", "DTSTART:20261216T090000Z", "STATUS:CANCELLED"));
            var occ = Ics.Expand(Ics.Parse(ics), U(2026, 12, 1, 0, 0), U(2027, 1, 1, 0, 0));
            Assert.Equal(3, occ.Count, "three occurrences, one moved, one cancelled");
            Assert.Equal(U(2026, 12, 15, 15, 0), occ[1].StartUtc, "moved to 15:00");
            Assert.Equal("Series (moved)", occ[1].Title, "override's own title");
            Assert.False(occ[2].Briefable, "cancelled override: no brief");
        }

        // ------------------------------------------------------------------ files, cache and firing (injected clock)
        [Test]
        static void Watcher_FiresOnceInTheLeadWindow_AndCacheReadsOnlyChangedFiles()
        {
            string dir = TempDir();
            try
            {
                string f = Path.Combine(dir, "work.ics");
                File.WriteAllText(f, Cal(
                    Ev("UID:m1", "SUMMARY:Milo review", "DTSTART:20261214T100000Z", "DTEND:20261214T103000Z"),
                    Ev("UID:all", "SUMMARY:Holiday", "DTSTART;VALUE=DATE:20261214"),
                    Ev("UID:gone", "SUMMARY:Cancelled", "STATUS:CANCELLED", "DTSTART:20261214T100000Z")));
                File.WriteAllText(Path.Combine(dir, "notes.txt"), "not a calendar");
                long now = U(2026, 12, 14, 9, 57);
                var src = new CalendarSource(new[] { dir });
                var w = new MeetingWatcher(src, delegate { return now; });

                Assert.Equal(1, src.Files().Count, "only .ics files in a folder");
                Assert.Equal(0, w.Due(2).Count, "3 min before: not yet");
                now = U(2026, 12, 14, 9, 58);
                var due = w.Due(2);
                Assert.Equal(1, due.Count, "2 min before: due (all-day and cancelled never are)");
                Assert.Equal("m1@" + U(2026, 12, 14, 10, 0), due[0].Key, "key = UID + start");
                Assert.Equal(1, w.Due(2).Count, "still due until it's marked (e.g. a fullscreen app was in front)");
                w.MarkFired(due[0]);
                now = U(2026, 12, 14, 10, 1);
                Assert.Equal(0, w.Due(2).Count, "fired once only");
                Assert.Equal(1, src.Parses, "file parsed once across all those checks");

                var w2 = new MeetingWatcher(src, delegate { return now; });
                now = U(2026, 12, 14, 10, 6);
                Assert.Equal(0, w2.Due(2).Count, "over 5 min after the start: too late");
                now = U(2026, 12, 14, 10, 3);
                Assert.Equal(1, w2.Due(2).Count, "within the grace period (came back late)");
                Assert.Equal(1, w2.Due(0).Count, "lead 0 also fires at the start");

                now = U(2026, 12, 14, 8, 0);
                var next = w2.Next();
                Assert.True(next != null && next.Event.Uid == "m1", "Next = the upcoming timed meeting");

                File.WriteAllText(f, Cal(Ev("UID:m2", "SUMMARY:Later", "DTSTART:20261214T160000Z")));
                File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddMinutes(1));
                Assert.Equal("m2", w2.Next().Event.Uid, "changed file re-read");
                Assert.Equal(2, src.Parses, "second parse only after the change");
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        [Test]
        static void CalendarSource_WildcardsMissingPathsAndDefaults()
        {
            string dir = TempDir();
            try
            {
                File.WriteAllText(Path.Combine(dir, "calendar-work.ics"), Cal(Ev("UID:a", "DTSTART:20261214T100000Z")));
                File.WriteAllText(Path.Combine(dir, "other.ics"), Cal(Ev("UID:b", "DTSTART:20261214T110000Z")));
                var src = new CalendarSource(new[] { Path.Combine(dir, "calendar*.ics"), Path.Combine(dir, "missing.ics"), Path.Combine(dir, "other.ics"), "" });
                Assert.Equal(2, src.Files().Count, "wildcard + explicit file, missing ignored");
                Assert.Equal(2, src.Events().Count, "events from both");
                Assert.False(src.IsDefault, "configured");
                var def = new CalendarSource(null);
                Assert.True(def.IsDefault && def.Configured.Count == 2, "defaults: calendar*.ics in the profile and %APPDATA%\\Milo\\calendar");
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        // ------------------------------------------------------------------ the brief
        static MeetingOccurrence Meeting()
        {
            var e = One(Cal(Ev("UID:m", "SUMMARY:Milo launch plan", "DTSTART:20261214T100000Z", "DTEND:20261214T103000Z",
                               "LOCATION:https://zoom.us/j/123", "ATTENDEE;CN=Priya Nair:mailto:priya@example.com", "ATTENDEE;CN=Me Myself:mailto:me@example.com")));
            return new MeetingOccurrence { Event = e, StartUtc = e.StartUtc, EndUtc = e.StartUtc + e.DurationSeconds };
        }

        [Test]
        static void Brief_MatchesProjectsTitleWordsAndPeople_AndListsOpenItems()
        {
            var o = Meeting();
            long now = U(2026, 12, 14, 9, 58);
            var spans = new List<JournalSpan>
            {
                new JournalSpan { StartUtc = now - 7200, EndUtc = now - 3600, App = "Code", Title = "Bridge.cs - milo", Project = "milo" },
                new JournalSpan { StartUtc = now - 3000, EndUtc = now - 2400, App = "slack", Title = "Priya Nair (DM) - Slack", Project = null },
                new JournalSpan { StartUtc = now - 2000, EndUtc = now - 1000, App = "Code", Title = "x - unrelated", Project = "unrelated" },
                new JournalSpan { StartUtc = now - 10 * 86400, EndUtc = now - 9 * 86400, App = "Code", Title = "old", Project = "milo-old-launch" },
                new JournalSpan { StartUtc = now - 1000, EndUtc = now - 900, App = "Code", Title = "me myself notes", Project = null },
            };
            var events = new List<JournalEvent>
            {
                new JournalEvent("commit", now - 5000, "milo", null), new JournalEvent("commit", now - 4000, "milo", null),
                new JournalEvent("commit", now - 4000, "unrelated", null),
            };
            var repos = new List<RepoInfo>
            {
                new RepoInfo { Name = "milo", Folder = "milo", Path = @"C:\code\milo", Branch = "main", Ahead = 2, HasUpstream = true, LastTouchedUtc = DateTime.UtcNow },
                new RepoInfo { Name = "other", Folder = "other", Path = @"C:\code\other", Branch = "dev", Ahead = 1, HasUpstream = true, LastTouchedUtc = DateTime.UtcNow },
                new RepoInfo { Name = "unrelated", Folder = "unrelated", Path = @"C:\code\unrelated", Changed = 3, LastTouchedUtc = DateTime.UtcNow },
            };
            var sessions = new List<AgentSession> { new AgentSession { Key = "claude:1", Source = "claude", Session = "1", Project = "api", NeedsApproval = true, Cwd = @"C:\code\api" } };
            var m = MeetingBrief.Build(o, spans, events, repos, sessions, now, TimeZoneInfo.Utc, "Me Myself");

            Assert.Equal("milo|slack", string.Join("|", m.Related.Select(w => w.Name).ToArray()), "project (title word) + a window with an attendee's name; own name, unrelated and old work left out");
            Assert.Equal(3600L, m.Related[0].Seconds, "1 h on milo");
            Assert.Equal(2, m.Related[0].Commits, "2 milo commits");
            Assert.Equal(@"C:\code\milo", m.Related[0].Path, "clickable repo row");
            Assert.Equal("api · Claude Code|milo|other", string.Join("|", m.Open.Select(x => x.Label).ToArray()), "approval first, related unpushed before others, unrelated dirty left out");
            Assert.True(m.Open[0].Dot, "approval gets the dot");
            Assert.Equal("In 2 min · 10:00–10:30 (30 min)", m.When, "when");

            string text = m.ToText();
            Assert.True(text.Contains("Milo launch plan") && text.Contains("zoom.us/j/123") && text.Contains("Priya Nair") && text.Contains("2 unpushed on main"), "text: " + text);
            var rows = m.ToRows(delegate { });
            Assert.True(rows[0].Click != null && rows[0].Sub == "join: zoom.us", "link row opens the link");
            Assert.Equal("Summarize", rows[rows.Count - 1].Main, "summarize row last");
            Assert.False(m.ToRows(null).Any(r => r.Main == "Summarize"), "no summarize without a key / budget");

            string facts = m.AiFacts();
            Assert.True(facts.Contains("Milo launch plan") && facts.Contains("milo"), "facts: title + related work");
            Assert.False(facts.Contains("Priya") || facts.Contains("zoom") || facts.Contains("Slack (DM)") || facts.Contains(@"C:\"), "no attendees, link, window titles or paths go to the AI: " + facts);
        }

        [Test]
        static void Brief_FromJournal_Empty_AndRelativeTimes()
        {
            var o = Meeting();
            long now = U(2026, 12, 14, 9, 58);
            var off = MeetingBrief.FromJournal(o, null, true, null, null, now, TimeZoneInfo.Utc, "");
            Assert.True(off.ToText().Contains("journal is off"), "no journal");
            Assert.Equal("Starting now", MeetingBrief.Relative(now, now + 30, TimeZoneInfo.Utc), "now");
            Assert.Equal("Started 3 min ago", MeetingBrief.Relative(now, now + 180, TimeZoneInfo.Utc), "late");
            Assert.Equal("tomorrow 10:00", MeetingBrief.Relative(U(2026, 12, 15, 10, 0), now, TimeZoneInfo.Utc), "tomorrow");

            string dir = TempDir();
            var j = new Journal(Path.Combine(dir, "journal.db"));
            try
            {
                j.InsertSpan(now - 4000, now - 1000, "Code", "launch.md - milo", "milo");
                var m = MeetingBrief.FromJournal(o, j, true, null, null, now, TimeZoneInfo.Utc, "");
                Assert.Equal(1, m.Related.Count, "read from the journal");
                Assert.Equal(3000L, m.Related[0].Seconds, "50 min");
            }
            finally { j.Dispose(); try { Directory.Delete(dir, true); } catch { } }
        }

        // ------------------------------------------------------------------ /meeting and settings
        [Test]
        static void MeetingCommand_PreviewToggleAndNoCalendar()
        {
            string dir = TempDir();
            try
            {
                var S = new Settings();
                Assert.True(S.MeetingBriefs && S.MeetingLeadMinutes == 2 && S.CalendarIcsPaths == null, "defaults: on, 2 min, auto-discovered files");
                long now = U(2026, 12, 14, 8, 0);
                var ctx = new CommandContext { Settings = S, NowLocal = Journal.FromUnix(now).ToLocalTime(), Meetings = new MeetingWatcher(new CalendarSource(new[] { dir }), delegate { return now; }) };
                Assert.True(Commands.Run("/meeting", ctx).StartsWith("No calendar files found"), "no files: how to add one");
                File.WriteAllText(Path.Combine(dir, "cal.ics"), Cal(Ev("UID:m", "SUMMARY:Milo launch plan", "DTSTART:20261214T100000Z", "DTEND:20261214T103000Z")));
                string r = Commands.Run("/meeting", ctx);
                Assert.True(r.StartsWith("Milo launch plan — "), "preview of the next meeting: " + r);
                Assert.False(ctx.Meetings.Fired("m@" + U(2026, 12, 14, 10, 0)), "a preview doesn't use up the automatic brief");
                Assert.True(Commands.Run("/meeting off", ctx).StartsWith("Meeting briefs off"), "off");
                Assert.False(S.MeetingBriefs, "setting changed");
                Commands.Run("/meeting on", ctx);
                Assert.True(S.MeetingBriefs, "back on");
                Assert.True(Commands.HelpText().Contains("/meeting"), "listed in /help");
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }
    }
}
