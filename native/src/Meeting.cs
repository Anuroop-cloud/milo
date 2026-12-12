// Meeting.cs — the "meeting sidekick": a couple of minutes before a calendar event starts, a small card with the event
// (title, time, place / link, who's coming), the related recent work from the journal and what's still open.
// Calendars are local .ics files only (exported from Outlook / Google / anything), never a cloud account:
//   Ics              a small iCalendar reader: line unfolding, VEVENT, DTSTART/DTEND with TZID (Windows or IANA ids),
//                    UTC and all-day values, simple RRULE (DAILY / WEEKLY with BYDAY, COUNT, UNTIL, INTERVAL), EXDATE,
//                    RECURRENCE-ID overrides, STATUS:CANCELLED
//   CalendarSource   the configured files (settings "CalendarIcsPaths", or the auto-discovered drop folders), re-read only
//                    when a file's size or write time changes
//   MeetingWatcher   which occurrence is due now (start - lead <= now < start + grace), each fired once (UID + start)
//   MeetingBrief     the deterministic brief: matches journal spans / events and radar repos on project names, title
//                    words and attendee names over the last few days; open items from the radar and the agent shift
// No network and no brain here. The optional "Summarize" row (Pet.cs) makes one brain call, only when you click it.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Milo
{
    public sealed class CalEvent
    {
        public string Uid, Summary, Location, Description, Url, Link, Status, Organizer, RRule;
        public readonly List<string> Attendees = new List<string>();   // display names (CN), else the e-mail's local part
        public bool AllDay;
        public DateTime StartLocal;                                       // wall-clock time in Zone (Kind = Unspecified)
        public TimeZoneInfo Zone = TimeZoneInfo.Local;
        public long DurationSeconds;
        public readonly HashSet<long> ExDatesUtc = new HashSet<long>();
        public long RecurrenceIdUtc;                                      // != 0: this VEVENT replaces one occurrence of a series
        public bool Cancelled { get { return string.Equals(Status, "CANCELLED", StringComparison.OrdinalIgnoreCase); } }
        public long StartUtc { get { return Ics.ToUtc(StartLocal, Zone); } }
    }

    public sealed class MeetingOccurrence
    {
        public CalEvent Event;
        public long StartUtc, EndUtc;
        public string Key { get { return (Event.Uid ?? Event.Summary ?? "?") + "@" + StartUtc.ToString(CultureInfo.InvariantCulture); } }
        public string Title { get { return string.IsNullOrEmpty(Event.Summary) ? "(no title)" : Event.Summary; } }
        public bool Briefable { get { return !Event.AllDay && !Event.Cancelled; } }
    }

    // ====================================================================== the .ics reader (pure)
    public static class Ics
    {
        public const int MaxIterations = 100000;   // safety net for a runaway rule

        sealed class Prop { public string Name, Value; public Dictionary<string, string> Params; }

        /// <summary>RFC 5545 §3.1: a line starting with a space or tab continues the previous one.</summary>
        public static List<string> Unfold(string text)
        {
            var lines = new List<string>();
            if (string.IsNullOrEmpty(text)) return lines;
            if (text[0] == '﻿') text = text.Substring(1);
            foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                if (raw.Length > 0 && (raw[0] == ' ' || raw[0] == '\t') && lines.Count > 0) lines[lines.Count - 1] += raw.Substring(1);
                else if (raw.Length > 0) lines.Add(raw);
            }
            return lines;
        }

        static Prop ParseLine(string line)
        {
            bool q = false; int colon = -1;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '"') q = !q;
                else if (c == ':' && !q) { colon = i; break; }
            }
            if (colon <= 0) return null;
            var head = SplitOutsideQuotes(line.Substring(0, colon), ';');
            var p = new Prop { Name = head[0].Trim().ToUpperInvariant(), Value = line.Substring(colon + 1), Params = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) };
            for (int i = 1; i < head.Count; i++)
            {
                int eq = head[i].IndexOf('=');
                if (eq <= 0) continue;
                p.Params[head[i].Substring(0, eq).Trim()] = head[i].Substring(eq + 1).Trim().Trim('"');
            }
            return p;
        }

        static List<string> SplitOutsideQuotes(string s, char sep)
        {
            var parts = new List<string>(); var sb = new StringBuilder(); bool q = false;
            foreach (char c in s)
            {
                if (c == '"') q = !q;
                if (c == sep && !q) { parts.Add(sb.ToString()); sb.Clear(); } else sb.Append(c);
            }
            parts.Add(sb.ToString());
            return parts;
        }

        public static string Unescape(string v)
        {
            if (v == null) return null;
            var sb = new StringBuilder(v.Length);
            for (int i = 0; i < v.Length; i++)
            {
                if (v[i] == '\\' && i + 1 < v.Length)
                {
                    char n = v[++i];
                    sb.Append(n == 'n' || n == 'N' ? '\n' : n);
                }
                else sb.Append(v[i]);
            }
            return sb.ToString().Trim();
        }

        /// <summary>Every VEVENT in the text (recurring ones not expanded yet). Never throws for bad input; bad events are skipped.</summary>
        public static List<CalEvent> Parse(string text)
        {
            var raw = new List<List<Prop>>();
            var zones = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);   // VTIMEZONE TZID → TZOFFSETTO minutes
            var stack = new List<string>();
            List<Prop> cur = null; string tzId = null;
            foreach (var line in Unfold(text))
            {
                var p = ParseLine(line);
                if (p == null) continue;
                if (p.Name == "BEGIN")
                {
                    string comp = p.Value.Trim().ToUpperInvariant();
                    stack.Add(comp);
                    if (comp == "VEVENT" && stack.Count >= 1 && (stack.Count == 1 || stack[stack.Count - 2] == "VCALENDAR")) cur = new List<Prop>();
                    if (comp == "VTIMEZONE") tzId = null;
                    continue;
                }
                if (p.Name == "END")
                {
                    string comp = p.Value.Trim().ToUpperInvariant();
                    if (comp == "VEVENT" && cur != null && stack.Count > 0 && stack[stack.Count - 1] == "VEVENT") { raw.Add(cur); cur = null; }
                    int at = stack.LastIndexOf(comp);
                    if (at >= 0) stack.RemoveRange(at, stack.Count - at);
                    continue;
                }
                string top = stack.Count > 0 ? stack[stack.Count - 1] : null;
                if (top == "VEVENT" && cur != null) cur.Add(p);
                else if (top == "VTIMEZONE" && p.Name == "TZID") { tzId = p.Value.Trim(); if (!zones.ContainsKey(tzId)) zones[tzId] = new List<int>(); }
                else if ((top == "STANDARD" || top == "DAYLIGHT") && p.Name == "TZOFFSETTO" && tzId != null)
                {
                    int m; if (TryOffset(p.Value, out m)) zones[tzId].Add(m);
                }
            }

            var events = new List<CalEvent>();
            var cache = new Dictionary<string, TimeZoneInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var props in raw)
            {
                try { var e = Build(props, zones, cache); if (e != null) events.Add(e); }
                catch { /* one broken event never hides the rest */ }
            }
            return events;
        }

        static CalEvent Build(List<Prop> props, Dictionary<string, List<int>> zones, Dictionary<string, TimeZoneInfo> cache)
        {
            var e = new CalEvent();
            Prop start = null, end = null, dur = null;
            var exdates = new List<Prop>(); Prop recId = null;
            foreach (var p in props)
            {
                switch (p.Name)
                {
                    case "UID": e.Uid = p.Value.Trim(); break;
                    case "SUMMARY": e.Summary = Unescape(p.Value); break;
                    case "LOCATION": e.Location = Unescape(p.Value); break;
                    case "DESCRIPTION": e.Description = Unescape(p.Value); break;
                    case "URL": e.Url = p.Value.Trim(); break;
                    case "X-GOOGLE-CONFERENCE":
                    case "X-MICROSOFT-SKYPETEAMSMEETINGURL": if (e.Link == null) e.Link = p.Value.Trim(); break;
                    case "STATUS": e.Status = p.Value.Trim(); break;
                    case "RRULE": e.RRule = p.Value.Trim(); break;
                    case "DTSTART": start = p; break;
                    case "DTEND": end = p; break;
                    case "DURATION": dur = p; break;
                    case "EXDATE": exdates.Add(p); break;
                    case "RECURRENCE-ID": recId = p; break;
                    case "ATTENDEE": { string n = PersonName(p); if (n != null && !e.Attendees.Contains(n, StringComparer.OrdinalIgnoreCase)) e.Attendees.Add(n); break; }
                    case "ORGANIZER": e.Organizer = PersonName(p); break;
                }
            }
            if (start == null) return null;
            bool allDay; TimeZoneInfo zone;
            DateTime s;
            if (!ParseDate(start, null, zones, cache, out s, out allDay, out zone)) return null;
            e.StartLocal = s; e.AllDay = allDay; e.Zone = zone;
            long startUtc = ToUtc(s, zone);
            DateTime en; bool endAllDay; TimeZoneInfo endZone;
            long d;
            if (end != null && ParseDate(end, zone, zones, cache, out en, out endAllDay, out endZone)) e.DurationSeconds = Math.Max(0, ToUtc(en, endZone) - startUtc);
            else if (dur != null && TryDuration(dur.Value, out d)) e.DurationSeconds = Math.Max(0, d);
            else e.DurationSeconds = allDay ? 86400 : 0;
            foreach (var x in exdates)
            {
                foreach (var v in x.Value.Split(','))
                {
                    var one = new Prop { Name = x.Name, Value = v.Trim(), Params = x.Params };
                    DateTime xd; bool xAll; TimeZoneInfo xz;
                    if (!ParseDate(one, zone, zones, cache, out xd, out xAll, out xz)) continue;
                    if (xAll && !allDay) { xd = xd.Date + s.TimeOfDay; xz = zone; }   // a date-only EXDATE removes that day's occurrence
                    e.ExDatesUtc.Add(ToUtc(xd, xz));
                }
            }
            if (recId != null)
            {
                DateTime rd; bool rAll; TimeZoneInfo rz;
                if (ParseDate(recId, zone, zones, cache, out rd, out rAll, out rz)) e.RecurrenceIdUtc = ToUtc(rd, rz);
            }
            if (e.Link == null) e.Link = FindLink(e.Url, e.Location, e.Description);
            if (e.Organizer != null && !e.Attendees.Contains(e.Organizer, StringComparer.OrdinalIgnoreCase)) e.Attendees.Insert(0, e.Organizer);
            return e;
        }

        static string PersonName(Prop p)
        {
            string cn; p.Params.TryGetValue("CN", out cn);
            if (!string.IsNullOrWhiteSpace(cn)) return cn.Trim();
            string v = p.Value.Trim();
            if (v.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)) v = v.Substring(7);
            int at = v.IndexOf('@');
            if (at > 0) v = v.Substring(0, at);
            return v.Length == 0 ? null : v;
        }

        static readonly Regex LinkRx = new Regex(@"https?://[^\s<>""')\]]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly string[] MeetingHosts = { "teams.microsoft.com", "teams.live.com", "zoom.us", "meet.google.com", "webex.com", "whereby.com", "meet.jit.si", "gotomeeting.com", "chime.aws" };

        /// <summary>The meeting link: a known video-call link in URL / LOCATION / DESCRIPTION first, else URL, else the first link.</summary>
        public static string FindLink(string url, string location, string description)
        {
            var all = new List<string>();
            foreach (var t in new[] { url, location, description })
                if (!string.IsNullOrEmpty(t)) foreach (Match m in LinkRx.Matches(t)) all.Add(m.Value.TrimEnd('.', ',', ';', '>'));
            var known = all.FirstOrDefault(l => MeetingHosts.Any(h => l.IndexOf(h, StringComparison.OrdinalIgnoreCase) >= 0));
            if (known != null) return known;
            if (!string.IsNullOrEmpty(url) && LinkRx.IsMatch(url)) return url.Trim();
            return all.FirstOrDefault();
        }

        // ------------------------------------------------------------------ dates and zones
        static bool ParseDate(Prop p, TimeZoneInfo fallback, Dictionary<string, List<int>> zones, Dictionary<string, TimeZoneInfo> cache,
                              out DateTime value, out bool allDay, out TimeZoneInfo zone)
        {
            string v = p.Value.Trim();
            string type; p.Params.TryGetValue("VALUE", out type);
            allDay = string.Equals(type, "DATE", StringComparison.OrdinalIgnoreCase) || (v.Length == 8 && v.IndexOf('T') < 0);
            zone = fallback ?? TimeZoneInfo.Local;
            if (allDay)
            {
                zone = TimeZoneInfo.Local;   // all-day dates are floating
                return DateTime.TryParseExact(v.Substring(0, Math.Min(8, v.Length)), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
            }
            bool utc = v.EndsWith("Z", StringComparison.OrdinalIgnoreCase);
            if (utc) v = v.Substring(0, v.Length - 1);
            if (!DateTime.TryParseExact(v, new[] { "yyyyMMdd'T'HHmmss", "yyyyMMdd'T'HHmm" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out value)) return false;
            value = DateTime.SpecifyKind(value, DateTimeKind.Unspecified);
            string tzid;
            if (utc) zone = TimeZoneInfo.Utc;
            else if (p.Params.TryGetValue("TZID", out tzid)) zone = ResolveZone(tzid, zones, cache);
            else if (fallback == null) zone = TimeZoneInfo.Local;   // floating time
            return true;
        }

        public static long ToUtc(DateTime wall, TimeZoneInfo zone)
        {
            var w = DateTime.SpecifyKind(wall, DateTimeKind.Unspecified);
            if (zone == null || zone == TimeZoneInfo.Utc || zone.Id == "UTC") return Journal.ToUnix(DateTime.SpecifyKind(w, DateTimeKind.Utc));
            DateTime u;
            try { u = TimeZoneInfo.ConvertTimeToUtc(w, zone); }
            catch (ArgumentException) { u = TimeZoneInfo.ConvertTimeToUtc(w.AddHours(1), zone).AddHours(-1); }   // inside a spring-forward gap
            return Journal.ToUnix(DateTime.SpecifyKind(u, DateTimeKind.Utc));
        }

        public static DateTime ToWall(long utc, TimeZoneInfo zone)
        {
            return TimeZoneInfo.ConvertTimeFromUtc(Journal.FromUnix(utc), zone ?? TimeZoneInfo.Local);
        }

        static readonly Dictionary<string, string> IanaToWindows = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "America/New_York", "Eastern Standard Time" }, { "America/Detroit", "Eastern Standard Time" }, { "America/Toronto", "Eastern Standard Time" },
            { "America/Chicago", "Central Standard Time" }, { "America/Winnipeg", "Central Standard Time" }, { "America/Denver", "Mountain Standard Time" },
            { "America/Edmonton", "Mountain Standard Time" }, { "America/Phoenix", "US Mountain Standard Time" }, { "America/Los_Angeles", "Pacific Standard Time" },
            { "America/Vancouver", "Pacific Standard Time" }, { "America/Anchorage", "Alaskan Standard Time" }, { "Pacific/Honolulu", "Hawaiian Standard Time" },
            { "America/Halifax", "Atlantic Standard Time" }, { "America/St_Johns", "Newfoundland Standard Time" }, { "America/Mexico_City", "Central Standard Time (Mexico)" },
            { "America/Bogota", "SA Pacific Standard Time" }, { "America/Lima", "SA Pacific Standard Time" }, { "America/Santiago", "Pacific SA Standard Time" },
            { "America/Sao_Paulo", "E. South America Standard Time" }, { "America/Argentina/Buenos_Aires", "Argentina Standard Time" }, { "America/Buenos_Aires", "Argentina Standard Time" },
            { "Europe/London", "GMT Standard Time" }, { "Europe/Dublin", "GMT Standard Time" }, { "Europe/Lisbon", "GMT Standard Time" },
            { "Europe/Paris", "Romance Standard Time" }, { "Europe/Brussels", "Romance Standard Time" }, { "Europe/Madrid", "Romance Standard Time" }, { "Europe/Copenhagen", "Romance Standard Time" },
            { "Europe/Berlin", "W. Europe Standard Time" }, { "Europe/Amsterdam", "W. Europe Standard Time" }, { "Europe/Rome", "W. Europe Standard Time" },
            { "Europe/Vienna", "W. Europe Standard Time" }, { "Europe/Zurich", "W. Europe Standard Time" }, { "Europe/Stockholm", "W. Europe Standard Time" }, { "Europe/Oslo", "W. Europe Standard Time" },
            { "Europe/Prague", "Central Europe Standard Time" }, { "Europe/Budapest", "Central Europe Standard Time" }, { "Europe/Belgrade", "Central Europe Standard Time" },
            { "Europe/Warsaw", "Central European Standard Time" }, { "Europe/Zagreb", "Central European Standard Time" },
            { "Europe/Athens", "GTB Standard Time" }, { "Europe/Bucharest", "GTB Standard Time" }, { "Europe/Helsinki", "FLE Standard Time" }, { "Europe/Kiev", "FLE Standard Time" },
            { "Europe/Kyiv", "FLE Standard Time" }, { "Europe/Riga", "FLE Standard Time" }, { "Europe/Vilnius", "FLE Standard Time" }, { "Europe/Tallinn", "FLE Standard Time" },
            { "Europe/Istanbul", "Turkey Standard Time" }, { "Europe/Moscow", "Russian Standard Time" }, { "Asia/Jerusalem", "Israel Standard Time" },
            { "Africa/Cairo", "Egypt Standard Time" }, { "Africa/Johannesburg", "South Africa Standard Time" }, { "Africa/Lagos", "W. Central Africa Standard Time" }, { "Africa/Nairobi", "E. Africa Standard Time" },
            { "Asia/Dubai", "Arabian Standard Time" }, { "Asia/Riyadh", "Arab Standard Time" }, { "Asia/Tehran", "Iran Standard Time" }, { "Asia/Karachi", "Pakistan Standard Time" },
            { "Asia/Kolkata", "India Standard Time" }, { "Asia/Calcutta", "India Standard Time" }, { "Asia/Kathmandu", "Nepal Standard Time" }, { "Asia/Dhaka", "Bangladesh Standard Time" },
            { "Asia/Colombo", "Sri Lanka Standard Time" }, { "Asia/Bangkok", "SE Asia Standard Time" }, { "Asia/Jakarta", "SE Asia Standard Time" }, { "Asia/Ho_Chi_Minh", "SE Asia Standard Time" },
            { "Asia/Singapore", "Singapore Standard Time" }, { "Asia/Kuala_Lumpur", "Singapore Standard Time" }, { "Asia/Manila", "Singapore Standard Time" },
            { "Asia/Shanghai", "China Standard Time" }, { "Asia/Hong_Kong", "China Standard Time" }, { "Asia/Taipei", "Taipei Standard Time" },
            { "Asia/Tokyo", "Tokyo Standard Time" }, { "Asia/Seoul", "Korea Standard Time" }, { "Australia/Perth", "W. Australia Standard Time" },
            { "Australia/Adelaide", "Cen. Australia Standard Time" }, { "Australia/Darwin", "AUS Central Standard Time" }, { "Australia/Brisbane", "E. Australia Standard Time" },
            { "Australia/Sydney", "AUS Eastern Standard Time" }, { "Australia/Melbourne", "AUS Eastern Standard Time" }, { "Australia/Hobart", "Tasmania Standard Time" },
            { "Pacific/Auckland", "New Zealand Standard Time" }, { "Etc/UTC", "UTC" }, { "Etc/GMT", "UTC" }, { "UTC", "UTC" }, { "GMT", "UTC" }, { "Z", "UTC" },
        };

        /// <summary>
        /// A TZID → TimeZoneInfo: a Windows id (Outlook), an IANA id (Google, Apple) via a built-in table, a Windows display
        /// name, or a fixed-offset VTIMEZONE. Anything else is treated as this PC's local time.
        /// </summary>
        public static TimeZoneInfo ResolveZone(string tzid, Dictionary<string, List<int>> vtimezones = null, Dictionary<string, TimeZoneInfo> cache = null)
        {
            string id = (tzid ?? "").Trim().Trim('"');
            TimeZoneInfo hit;
            if (cache != null && cache.TryGetValue(id, out hit)) return hit;
            hit = ResolveZoneUncached(id, vtimezones);
            if (cache != null) cache[id] = hit;
            return hit;
        }

        static TimeZoneInfo ResolveZoneUncached(string id, Dictionary<string, List<int>> vtimezones)
        {
            if (id.Length == 0) return TimeZoneInfo.Local;
            string mapped;
            foreach (var cand in Candidates(id))
            {
                if (IanaToWindows.TryGetValue(cand, out mapped)) { var z = FindZone(mapped); if (z != null) return z; }
                var direct = FindZone(cand);
                if (direct != null) return direct;
            }
            foreach (var z in TimeZoneInfo.GetSystemTimeZones())
                if (string.Equals(z.DisplayName, id, StringComparison.OrdinalIgnoreCase) || string.Equals(z.StandardName, id, StringComparison.OrdinalIgnoreCase)) return z;
            List<int> offs;
            if (vtimezones != null && vtimezones.TryGetValue(id, out offs) && offs.Count > 0 && offs.Distinct().Count() == 1)
            {
                try { return TimeZoneInfo.CreateCustomTimeZone("ics:" + id, TimeSpan.FromMinutes(offs[0]), id, id); } catch { }
            }
            return TimeZoneInfo.Local;
        }

        static IEnumerable<string> Candidates(string id)
        {
            yield return id;
            // "/mozilla.org/20070129_1/Europe/Berlin" → "Europe/Berlin"
            var parts = id.Split('/');
            if (parts.Length >= 2) yield return parts[parts.Length - 2] + "/" + parts[parts.Length - 1];
            if (parts.Length >= 3) yield return parts[parts.Length - 3] + "/" + parts[parts.Length - 2] + "/" + parts[parts.Length - 1];
        }

        static TimeZoneInfo FindZone(string id)
        {
            if (string.Equals(id, "UTC", StringComparison.OrdinalIgnoreCase)) return TimeZoneInfo.Utc;
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch { return null; }
        }

        static bool TryOffset(string v, out int minutes)
        {
            minutes = 0; v = (v ?? "").Trim();
            if (v.Length < 5 || (v[0] != '+' && v[0] != '-')) return false;
            int h, m;
            if (!int.TryParse(v.Substring(1, 2), NumberStyles.None, CultureInfo.InvariantCulture, out h) ||
                !int.TryParse(v.Substring(3, 2), NumberStyles.None, CultureInfo.InvariantCulture, out m)) return false;
            minutes = (h * 60 + m) * (v[0] == '-' ? -1 : 1);
            return true;
        }

        static readonly Regex DurRx = new Regex(@"^([+-])?P(?:(\d+)W)?(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(\d+)S)?)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>"PT1H30M", "P1D", "-PT15M" → seconds.</summary>
        public static bool TryDuration(string v, out long seconds)
        {
            seconds = 0;
            var m = DurRx.Match((v ?? "").Trim());
            if (!m.Success) return false;
            Func<int, long> g = i => m.Groups[i].Success ? long.Parse(m.Groups[i].Value, CultureInfo.InvariantCulture) : 0;
            seconds = g(2) * 604800 + g(3) * 86400 + g(4) * 3600 + g(5) * 60 + g(6);
            if (m.Groups[1].Value == "-") seconds = -seconds;
            return true;
        }

        // ------------------------------------------------------------------ recurrence
        static readonly string[] DayCodes = { "SU", "MO", "TU", "WE", "TH", "FR", "SA" };   // index = (int)DayOfWeek

        /// <summary>
        /// The occurrences of these events that overlap [fromUtc, toUtc), sorted by start. Series are expanded (DAILY / WEEKLY;
        /// any other FREQ keeps just its first occurrence), EXDATEs removed, RECURRENCE-ID overrides applied.
        /// </summary>
        public static List<MeetingOccurrence> Expand(IEnumerable<CalEvent> events, long fromUtc, long toUtc)
        {
            var list = new List<CalEvent>(events ?? new CalEvent[0]);
            var overridden = new HashSet<string>(list.Where(e => e.RecurrenceIdUtc != 0 && e.Uid != null)
                                                     .Select(e => e.Uid + "@" + e.RecurrenceIdUtc.ToString(CultureInfo.InvariantCulture)), StringComparer.Ordinal);
            var result = new List<MeetingOccurrence>();
            foreach (var e in list)
            {
                if (e.RecurrenceIdUtc != 0) { AddIfOverlaps(result, e, e.StartUtc, fromUtc, toUtc); continue; }
                foreach (var o in ExpandOne(e, fromUtc, toUtc))
                    if (e.Uid == null || !overridden.Contains(e.Uid + "@" + o.StartUtc.ToString(CultureInfo.InvariantCulture))) result.Add(o);
            }
            return result.OrderBy(o => o.StartUtc).ThenBy(o => o.Key, StringComparer.Ordinal).ToList();
        }

        static void AddIfOverlaps(List<MeetingOccurrence> list, CalEvent e, long startUtc, long fromUtc, long toUtc)
        {
            long end = startUtc + Math.Max(0, e.DurationSeconds);
            if (startUtc < toUtc && (end > fromUtc || startUtc >= fromUtc))
                list.Add(new MeetingOccurrence { Event = e, StartUtc = startUtc, EndUtc = end });
        }

        public static List<MeetingOccurrence> ExpandOne(CalEvent e, long fromUtc, long toUtc)
        {
            var list = new List<MeetingOccurrence>();
            var rule = ParseRule(e.RRule);
            string freq; rule.TryGetValue("FREQ", out freq);
            if (freq != "DAILY" && freq != "WEEKLY")
            {
                long s = e.StartUtc;
                if (!e.ExDatesUtc.Contains(s)) AddIfOverlaps(list, e, s, fromUtc, toUtc);
                return list;
            }
            int interval = 1, count = 0;
            string v;
            if (rule.TryGetValue("INTERVAL", out v)) { int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out interval); if (interval < 1) interval = 1; }
            if (rule.TryGetValue("COUNT", out v)) { int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out count); if (count < 0) count = 0; }
            long untilUtc = long.MaxValue; DateTime? untilDate = null;
            if (rule.TryGetValue("UNTIL", out v))
            {
                v = v.Trim();
                DateTime ud;
                if (v.Length == 8 && DateTime.TryParseExact(v, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out ud)) untilDate = ud.Date;
                else
                {
                    bool z = v.EndsWith("Z", StringComparison.OrdinalIgnoreCase);
                    if (DateTime.TryParseExact(z ? v.Substring(0, v.Length - 1) : v, new[] { "yyyyMMdd'T'HHmmss", "yyyyMMdd'T'HHmm" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out ud))
                        untilUtc = ToUtc(ud, z ? TimeZoneInfo.Utc : e.Zone);
                }
            }
            var byDay = new List<DayOfWeek>();
            if (rule.TryGetValue("BYDAY", out v))
                foreach (var code in v.Split(','))
                {
                    string c = code.Trim().ToUpperInvariant();
                    if (c.Length >= 2) { int i = Array.IndexOf(DayCodes, c.Substring(c.Length - 2)); if (i >= 0 && !byDay.Contains((DayOfWeek)i)) byDay.Add((DayOfWeek)i); }
                }
            DayOfWeek wkst = DayOfWeek.Monday;
            if (rule.TryGetValue("WKST", out v)) { int i = Array.IndexOf(DayCodes, v.Trim().ToUpperInvariant()); if (i >= 0) wkst = (DayOfWeek)i; }

            DateTime start = e.StartLocal;
            TimeSpan tod = start.TimeOfDay;
            int seen = 0, steps = 0;
            // with no COUNT, nothing before the window matters: jump close to it (a daily series from 2015 isn't walked day by day)
            long skipDays = 0;
            if (count == 0)
            {
                long gap = (fromUtc - Math.Max(0, e.DurationSeconds) - e.StartUtc) / 86400 - 2;
                if (gap > 0) skipDays = gap;
            }

            if (freq == "DAILY")
            {
                long k0 = skipDays / interval;
                for (long k = k0; steps < MaxIterations; k++, steps++)
                {
                    DateTime day = start.Date.AddDays(k * interval);
                    if (byDay.Count > 0 && !byDay.Contains(day.DayOfWeek)) continue;
                    int r = Visit(list, e, day + tod, untilUtc, untilDate, count, ref seen, fromUtc, toUtc);
                    if (r < 0) break;
                }
            }
            else
            {
                if (byDay.Count == 0) byDay.Add(start.DayOfWeek);
                var ordered = byDay.OrderBy(d => ((int)d - (int)wkst + 7) % 7).ToList();
                DateTime weekStart = start.Date.AddDays(-(((int)start.DayOfWeek - (int)wkst + 7) % 7));
                long w0 = Math.Max(0, skipDays / 7 / interval - 1);
                bool stop = false;
                for (long w = w0; !stop && steps < MaxIterations; w++, steps++)
                {
                    DateTime ws = weekStart.AddDays(w * interval * 7);
                    foreach (var d in ordered)
                    {
                        DateTime cand = ws.AddDays(((int)d - (int)wkst + 7) % 7) + tod;
                        if (cand < start) continue;
                        if (Visit(list, e, cand, untilUtc, untilDate, count, ref seen, fromUtc, toUtc) < 0) { stop = true; break; }
                    }
                }
            }
            return list;
        }

        /// <summary>One candidate in order: -1 = the series (or the window) is over, 0 = carry on.</summary>
        static int Visit(List<MeetingOccurrence> list, CalEvent e, DateTime wall, long untilUtc, DateTime? untilDate, int count, ref int seen, long fromUtc, long toUtc)
        {
            if (untilDate.HasValue && wall.Date > untilDate.Value) return -1;
            long s = ToUtc(wall, e.Zone);
            if (s > untilUtc) return -1;
            seen++;
            if (count > 0 && seen > count) return -1;
            if (s >= toUtc) return -1;
            if (!e.ExDatesUtc.Contains(s)) AddIfOverlaps(list, e, s, fromUtc, toUtc);
            return 0;
        }

        static Dictionary<string, string> ParseRule(string rrule)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(rrule)) return d;
            foreach (var part in rrule.Split(';'))
            {
                int eq = part.IndexOf('=');
                if (eq > 0) d[part.Substring(0, eq).Trim().ToUpperInvariant()] = part.Substring(eq + 1).Trim().ToUpperInvariant();
            }
            return d;
        }
    }

    // ====================================================================== the calendar files (mtime cache)
    public sealed class CalendarSource
    {
        public const long MaxFileBytes = 20L * 1024 * 1024;

        sealed class Entry { public long Ticks, Length; public List<CalEvent> Events; }
        readonly object gate = new object();
        readonly string[] configured;
        readonly Dictionary<string, Entry> cache = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        public int Parses { get; private set; }   // how many times a file was actually read (tests check the cache)

        /// <summary>configured = settings "CalendarIcsPaths" (files, folders or wildcards); null or empty = the default drop spots.</summary>
        public CalendarSource(IEnumerable<string> configuredPaths)
        {
            var list = configuredPaths == null ? new string[0] : configuredPaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
            configured = list.Length > 0 ? list : DefaultPaths();
            IsDefault = list.Length == 0;
        }

        public bool IsDefault { get; private set; }
        public IList<string> Configured { get { return configured; } }

        /// <summary>%USERPROFILE%\calendar*.ics and every .ics in %APPDATA%\Milo\calendar\.</summary>
        public static string[] DefaultPaths()
        {
            return new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "calendar*.ics"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Milo", "calendar")
            };
        }

        /// <summary>The .ics files that exist right now (folders → their *.ics; wildcards in the file name are expanded).</summary>
        public List<string> Files()
        {
            var files = new List<string>();
            foreach (var p0 in configured)
            {
                try
                {
                    string p = Environment.ExpandEnvironmentVariables(p0.Trim().Trim('"'));
                    if (Directory.Exists(p)) files.AddRange(Directory.GetFiles(p, "*.ics").OrderBy(f => f, StringComparer.OrdinalIgnoreCase));
                    else if (p.IndexOf('*') >= 0 || p.IndexOf('?') >= 0)
                    {
                        string dir = Path.GetDirectoryName(p);
                        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                            files.AddRange(Directory.GetFiles(dir, Path.GetFileName(p)).OrderBy(f => f, StringComparer.OrdinalIgnoreCase));
                    }
                    else if (File.Exists(p)) files.Add(p);
                }
                catch { /* unreadable folder: skip it */ }
            }
            return files.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>All events of all files. A file is parsed again only when its size or last-write time changed.</summary>
        public List<CalEvent> Events()
        {
            var all = new List<CalEvent>();
            var files = Files();
            lock (gate)
            {
                foreach (var f in files)
                {
                    try
                    {
                        var fi = new FileInfo(f);
                        if (!fi.Exists || fi.Length > MaxFileBytes) continue;
                        Entry en;
                        if (!cache.TryGetValue(f, out en) || en.Ticks != fi.LastWriteTimeUtc.Ticks || en.Length != fi.Length)
                        {
                            string text;
                            using (var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                            using (var rd = new StreamReader(fs, Encoding.UTF8, true)) text = rd.ReadToEnd();
                            en = new Entry { Ticks = fi.LastWriteTimeUtc.Ticks, Length = fi.Length, Events = Ics.Parse(text) };
                            cache[f] = en; Parses++;
                        }
                        all.AddRange(en.Events);
                    }
                    catch { /* locked or half-written: try again next time */ }
                }
                foreach (var gone in cache.Keys.Where(k => !files.Contains(k, StringComparer.OrdinalIgnoreCase)).ToList()) cache.Remove(gone);
            }
            return all;
        }

        public List<MeetingOccurrence> Occurrences(long fromUtc, long toUtc) { return Ics.Expand(Events(), fromUtc, toUtc); }
    }

    // ====================================================================== when to fire
    public sealed class MeetingWatcher
    {
        public const long GraceSeconds = 5 * 60;          // still worth a brief up to 5 min after the start (Milo was asleep, you were away)
        public const long LookaheadSeconds = 8 * 86400;   // /meeting looks this far ahead

        readonly CalendarSource source;
        readonly Func<long> clock;
        readonly object gate = new object();
        readonly Dictionary<string, long> fired = new Dictionary<string, long>(StringComparer.Ordinal);   // key → start

        public MeetingWatcher(CalendarSource source, Func<long> clock) { this.source = source; this.clock = clock ?? new Func<long>(Journal.NowUnix); }

        public CalendarSource Source { get { return source; } }
        public long Now { get { return clock(); } }

        /// <summary>Occurrences to brief now: start - lead <= now < start + grace, not fired yet, not all-day, not cancelled. Earliest first.</summary>
        public static List<MeetingOccurrence> DueAmong(IEnumerable<MeetingOccurrence> occ, long nowUtc, int leadMinutes, Func<string, bool> alreadyFired)
        {
            long lead = Math.Max(0, leadMinutes) * 60L;
            return (occ ?? new MeetingOccurrence[0])
                .Where(o => o != null && o.Briefable && o.StartUtc - lead <= nowUtc && nowUtc < o.StartUtc + GraceSeconds && (alreadyFired == null || !alreadyFired(o.Key)))
                .OrderBy(o => o.StartUtc).ToList();
        }

        public List<MeetingOccurrence> Due(int leadMinutes)
        {
            long now = clock();
            var occ = source.Occurrences(now - GraceSeconds - 3600, now + Math.Max(0, leadMinutes) * 60L + 3600);
            return DueAmong(occ, now, leadMinutes, Fired);
        }

        public bool Fired(string key) { lock (gate) return fired.ContainsKey(key); }

        /// <summary>Remember it was shown, so it never fires twice. Keys of meetings that started over a day ago are dropped.</summary>
        public void MarkFired(MeetingOccurrence o)
        {
            long now = clock();
            lock (gate)
            {
                fired[o.Key] = o.StartUtc;
                foreach (var k in fired.Where(kv => kv.Value < now - 86400).Select(kv => kv.Key).ToList()) fired.Remove(k);
            }
        }

        /// <summary>The next briefable meeting: one that started under 5 min ago, else the next to start (within 8 days). Null if none.</summary>
        public MeetingOccurrence Next()
        {
            long now = clock();
            return NextAmong(source.Occurrences(now - GraceSeconds, now + LookaheadSeconds), now);
        }

        public static MeetingOccurrence NextAmong(IEnumerable<MeetingOccurrence> occ, long nowUtc)
        {
            return (occ ?? new MeetingOccurrence[0]).Where(o => o != null && o.Briefable && o.StartUtc + GraceSeconds > nowUtc)
                                                    .OrderBy(o => o.StartUtc).FirstOrDefault();
        }
    }

    // ====================================================================== the brief (pure, deterministic)
    public sealed class RelatedWork
    {
        public string Name, Path;
        public long Seconds, LastUtc;
        public int Commits, AgentEvents;
    }

    public sealed class OpenItem
    {
        public string Label, Detail, Path;
        public bool Dot;
    }

    public sealed class MeetingModel
    {
        public MeetingOccurrence Meeting;
        public long NowUtc;
        public TimeZoneInfo Zone = TimeZoneInfo.Local;
        public readonly List<RelatedWork> Related = new List<RelatedWork>();
        public readonly List<OpenItem> Open = new List<OpenItem>();
        public bool JournalOn = true;
        public string Summary;   // set after an explicit "Summarize" click
        // long-term memory (MemoryLink.cs): up to 2 memories about the title / attendees, local search only. Never part of AiFacts.
        public readonly List<MemoryHit> Memories = new List<MemoryHit>();
        public string MemoryNote;   // the one-line hint when memory isn't on

        public string Title { get { return Meeting.Title; } }

        /// <summary>"In 2 min · 14:00–14:30 (30 min)".</summary>
        public string When
        {
            get
            {
                var s = Ics.ToWall(Meeting.StartUtc, Zone); var e = Ics.ToWall(Meeting.EndUtc, Zone);
                string range = s.ToString("HH:mm", CultureInfo.InvariantCulture) + (Meeting.EndUtc > Meeting.StartUtc ? "–" + e.ToString("HH:mm", CultureInfo.InvariantCulture) : "");
                long len = Meeting.EndUtc - Meeting.StartUtc;
                return MeetingBrief.Relative(Meeting.StartUtc, NowUtc, Zone) + " · " + range + (len > 0 ? " (" + ResumeBuilder.Duration(len) + ")" : "");
            }
        }

        public string Message { get { return When + (Summary != null ? "\n" + Summary : ""); } }

        public string AttendeeLine
        {
            get
            {
                var a = Meeting.Event.Attendees;
                if (a.Count == 0) return null;
                var shown = a.Take(MeetingBrief.MaxAttendees).ToArray();
                return string.Join(", ", shown) + (a.Count > shown.Length ? " +" + (a.Count - shown.Length) : "");
            }
        }

        public static string WorkLine(RelatedWork w, long nowUtc, TimeZoneInfo zone)
        {
            var parts = new List<string>();
            if (w.Seconds >= 60) parts.Add(ResumeBuilder.Duration(w.Seconds));
            if (w.Commits > 0) parts.Add(w.Commits + (w.Commits == 1 ? " commit" : " commits"));
            if (w.AgentEvents > 0) parts.Add("agent sessions");
            if (w.LastUtc > 0) parts.Add("last " + MeetingBrief.DayTime(w.LastUtc, nowUtc, zone));
            return string.Join(" · ", parts.ToArray());
        }

        /// <summary>The bar's reply for /meeting.</summary>
        public string ToText()
        {
            var sb = new StringBuilder(Title).Append(" — ").Append(When).Append('.');
            var ev = Meeting.Event;
            if (!string.IsNullOrEmpty(ev.Location)) sb.Append("\nWhere: ").Append(OneLine(ev.Location));
            if (ev.Link != null && !string.Equals(ev.Link, ev.Location, StringComparison.OrdinalIgnoreCase)) sb.Append("\nLink: ").Append(ev.Link);
            if (AttendeeLine != null) sb.Append("\nWith: ").Append(AttendeeLine);
            if (Related.Count > 0)
                sb.Append("\nRelated work (last ").Append(MeetingBrief.LookbackDays).Append(" days): ")
                  .Append(string.Join("; ", Related.Select(w => w.Name + " (" + WorkLine(w, NowUtc, Zone) + ")").ToArray()));
            else sb.Append(JournalOn ? "\nNothing in the journal matches this meeting." : "\nThe journal is off, so no related work.");
            if (Open.Count > 0) sb.Append("\nOpen: ").Append(string.Join("; ", Open.Select(o => o.Label + " " + o.Detail).ToArray()));
            if (Memories.Count > 0) sb.Append("\nRemembered: ").Append(string.Join("; ", Memories.Select(x => MemoryRecall.Short(x.Text)).ToArray()));
            if (MemoryNote != null) sb.Append('\n').Append(MemoryNote);
            if (Summary != null) sb.Append("\nSummary: ").Append(Summary);
            return sb.ToString();
        }

        /// <summary>Rows for the card. The link row opens the meeting link; summarize (null = not offered) is the only AI path.</summary>
        public List<CardRow> ToRows(Action summarize)
        {
            var rows = new List<CardRow>();
            var ev = Meeting.Event;
            string where = !string.IsNullOrEmpty(ev.Location) && !Regex.IsMatch(ev.Location.Trim(), @"^https?://\S+$", RegexOptions.IgnoreCase) ? OneLine(ev.Location) : null;
            if (where != null || ev.Link != null)
            {
                string link = ev.Link;
                rows.Add(new CardRow
                {
                    Main = where ?? "Online", Sub = link != null ? "join: " + MeetingBrief.LinkHost(link) : null,
                    Click = link != null ? (Action)delegate { ResumeCard.OpenLink(link); } : null
                });
            }
            if (AttendeeLine != null) rows.Add(new CardRow { Main = "With " + AttendeeLine });
            rows.Add(new CardRow { Section = "Related work · last " + MeetingBrief.LookbackDays + " days" });
            if (Related.Count == 0)
                rows.Add(new CardRow { Main = JournalOn ? "Nothing related in the journal" : "The journal is off", Sub = JournalOn ? "matched on title words, people and project names" : null });
            foreach (var w in Related)
                rows.Add(new CardRow { Main = w.Name, Sub = WorkLine(w, NowUtc, Zone), Path = w.Path });
            if (Open.Count > 0)
            {
                rows.Add(new CardRow { Section = "Open items" });
                foreach (var o in Open) rows.Add(new CardRow { Main = o.Label, Sub = o.Detail, Path = o.Path, Dot = o.Dot });
            }
            if (Memories.Count > 0)
            {
                rows.Add(new CardRow { Section = "Remembered" });
                foreach (var x in Memories)
                {
                    string t = MemoryRecall.Short(x.Text, 160);   // a long memory wraps onto the row's second line
                    rows.Add(new CardRow { Main = t.Length > 70 ? t.Substring(0, 70) : t, Sub = t.Length > 70 ? t.Substring(70).Trim() : null });
                }
            }
            if (MemoryNote != null) rows.Add(new CardRow { Main = MemoryNote });
            if (summarize != null)
                rows.Add(new CardRow { Main = "Summarize", Sub = "one short AI call · counts toward today's budget", Click = summarize });
            return rows;
        }

        /// <summary>
        /// What "Summarize" sends: the meeting title and the related work / open items as names and counts. No attendees,
        /// no location or link, no description, no window titles.
        /// </summary>
        public string AiFacts()
        {
            var sb = new StringBuilder();
            sb.Append("meeting: ").Append(Cut(OneLine(Title), 80)).Append(" (").Append(MeetingBrief.Relative(Meeting.StartUtc, NowUtc, Zone)).Append(")\n");
            if (Related.Count > 0)
                sb.Append("related work: ").Append(string.Join("; ", Related.Select(w => Cut(w.Name, 40) + " " + WorkLine(w, NowUtc, Zone)).ToArray())).Append('\n');
            else sb.Append("related work: none found\n");
            if (Open.Count > 0) sb.Append("open: ").Append(string.Join("; ", Open.Select(o => Cut(o.Label, 40) + " " + o.Detail).ToArray())).Append('\n');
            return sb.ToString();
        }

        public const string AiSystem = "You brief the user just before a meeting. In at most 2 short sentences, say what they recently did that relates to it and what is still open. No greeting, no advice beyond that.";
        public const int AiMaxTokens = 80;

        static string OneLine(string s) { return Regex.Replace(s ?? "", @"\s+", " ").Trim(); }
        static string Cut(string s, int n) { s = s ?? ""; return s.Length > n ? s.Substring(0, n - 1) + "…" : s; }
    }

    public static class MeetingBrief
    {
        public const int LookbackDays = 3, MaxRelated = 4, MaxOpen = 5, MaxAttendees = 4;

        static readonly HashSet<string> Stop = new HashSet<string>(new[]
        {
            "the", "and", "for", "with", "from", "into", "about", "our", "your", "you", "are", "was", "will", "this", "that", "meeting", "meet",
            "call", "sync", "weekly", "daily", "monthly", "standup", "stand", "chat", "catch", "review", "discussion", "session", "team", "check",
            "update", "updates", "invite", "invitation", "online", "teams", "zoom", "google", "microsoft", "mailto", "com", "org", "net", "www", "http", "https"
        }, StringComparer.OrdinalIgnoreCase);

        /// <summary>Lower-case words of 3+ letters/digits that aren't filler ("sync", "weekly", ...).</summary>
        public static HashSet<string> Words(string text)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(text)) return set;
            foreach (Match m in Regex.Matches(text, @"[\p{L}\p{N}]+"))
            {
                string w = m.Value.ToLowerInvariant();
                if (w.Length >= 3 && !Stop.Contains(w) && !w.All(char.IsDigit)) set.Add(w);
            }
            return set;
        }

        /// <summary>Title words + attendee name words (your own name, from settings, left out).</summary>
        public static HashSet<string> Keywords(MeetingOccurrence o, string ownName)
        {
            var kw = Words(o.Event.Summary);
            var own = Words(ownName);
            foreach (var a in o.Event.Attendees) foreach (var w in Words(a.Replace('.', ' ').Replace('_', ' '))) if (!own.Contains(w)) kw.Add(w);
            return kw;
        }

        static string Norm(string s) { return Regex.Replace((s ?? "").ToLowerInvariant(), @"[^\p{L}\p{N}]", ""); }

        /// <summary>A project matches when one of its name's words is a keyword, or its whole name appears in the meeting title.</summary>
        public static bool ProjectMatches(string project, HashSet<string> keywords, string title)
        {
            if (string.IsNullOrEmpty(project)) return false;
            if (Words(project.Replace('-', ' ').Replace('_', ' ').Replace('.', ' ')).Any(keywords.Contains)) return true;
            string n = Norm(project);
            return n.Length >= 3 && Norm(title).Contains(n);
        }

        /// <summary>Reads the last few days of the journal (null or off = no related work) and builds the brief. Never throws for a missing journal.</summary>
        public static MeetingModel FromJournal(MeetingOccurrence o, Journal journal, bool journalOn, IList<RepoInfo> repos, IList<AgentSession> sessions,
                                               long nowUtc, TimeZoneInfo zone, string ownName)
        {
            List<JournalSpan> spans = null; List<JournalEvent> events = null;
            if (journal != null && journalOn)
            {
                long from = nowUtc - LookbackDays * 86400L;
                spans = journal.Spans(from, nowUtc + 1);
                events = journal.Events(from, nowUtc + 1);
            }
            var m = Build(o, spans, events, repos, sessions, nowUtc, zone, ownName);
            m.JournalOn = journal != null && journalOn;
            return m;
        }

        public static MeetingModel Build(MeetingOccurrence o, IList<JournalSpan> spans, IList<JournalEvent> events, IList<RepoInfo> repos,
                                         IList<AgentSession> sessions, long nowUtc, TimeZoneInfo zone, string ownName)
        {
            var m = new MeetingModel { Meeting = o, NowUtc = nowUtc, Zone = zone ?? TimeZoneInfo.Local };
            var kw = Keywords(o, ownName);
            string title = o.Event.Summary ?? "";
            long from = nowUtc - LookbackDays * 86400L;
            var byName = new Dictionary<string, RelatedWork>(StringComparer.OrdinalIgnoreCase);
            Func<string, RelatedWork> get = name =>
            {
                RelatedWork w;
                if (!byName.TryGetValue(name, out w)) { w = new RelatedWork { Name = name, Path = RepoPath(repos, name) }; byName[name] = w; }
                return w;
            };

            foreach (var s in spans ?? new JournalSpan[0])
            {
                if (s == null || s.EndUtc < from) continue;
                bool byProject = ProjectMatches(s.Project, kw, title);
                bool byTitle = !byProject && kw.Count > 0 && Words(s.Title).Any(kw.Contains);
                if (!byProject && !byTitle) continue;
                string name = !string.IsNullOrEmpty(s.Project) ? s.Project : (s.App ?? "?");
                var w = get(name);
                w.Seconds += Math.Max(0, Math.Min(s.EndUtc, nowUtc) - Math.Max(s.StartUtc, from));
                w.LastUtc = Math.Max(w.LastUtc, Math.Min(s.EndUtc, nowUtc));
            }
            foreach (var e in events ?? new JournalEvent[0])
            {
                if (e == null || e.TsUtc < from || !ProjectMatches(e.Project, kw, title)) continue;
                if (e.Kind == "commit") { var w = get(e.Project); w.Commits++; w.LastUtc = Math.Max(w.LastUtc, e.TsUtc); }
                else if (e.Kind == "shift" || e.Kind == "claude") { var w = get(e.Project); w.AgentEvents++; w.LastUtc = Math.Max(w.LastUtc, e.TsUtc); }
                else if (e.Kind == "branch") { var w = get(e.Project); w.LastUtc = Math.Max(w.LastUtc, e.TsUtc); }
            }
            m.Related.AddRange(byName.Values.Where(w => w.Seconds >= 60 || w.Commits > 0 || w.AgentEvents > 0)
                                            .OrderByDescending(w => w.Seconds + w.Commits * 600L + (w.AgentEvents > 0 ? 300 : 0))
                                            .ThenByDescending(w => w.LastUtc).ThenBy(w => w.Name, StringComparer.OrdinalIgnoreCase)
                                            .Take(MaxRelated));

            // open items: agents waiting for approval, then unpushed / uncommitted work (related repos first)
            foreach (var s in (sessions ?? new AgentSession[0]).Where(x => x != null && !x.Ended && x.NeedsApproval))
                m.Open.Add(new OpenItem { Label = ShiftView.Name(s), Detail = "needs your approval", Path = s.Cwd, Dot = true });
            var related = new HashSet<string>(m.Related.Select(w => w.Name), StringComparer.OrdinalIgnoreCase);
            Func<RepoInfo, bool> isRelated = r => related.Contains(r.Name) || related.Contains(r.Folder ?? "") || ProjectMatches(r.Name, kw, title);
            var list = (repos ?? new RepoInfo[0]).Where(r => r != null && r.Error == null && !r.Dormant).ToList();
            foreach (var r in list.Where(r => r.Unpushed).OrderBy(r => isRelated(r) ? 0 : 1).ThenByDescending(r => r.Ahead).ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase).Take(3))
                m.Open.Add(new OpenItem { Label = r.Name, Detail = r.Ahead + " unpushed" + (r.Branch != null ? " on " + r.Branch : ""), Path = r.Path });
            foreach (var r in list.Where(r => r.Dirty > 0 && !r.Unpushed && isRelated(r)).OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase))
                m.Open.Add(new OpenItem { Label = r.Name, Detail = r.Dirty + " uncommitted " + (r.Dirty == 1 ? "change" : "changes"), Path = r.Path });
            if (m.Open.Count > MaxOpen) m.Open.RemoveRange(MaxOpen, m.Open.Count - MaxOpen);
            return m;
        }

        /// <summary>Up to 2 relevant memories about the meeting (local search, short timeout; call it off the UI thread), or the hint.</summary>
        public static void AttachMemories(MeetingModel m, MemoryRecall recall, string ownName)
        {
            if (m == null || recall == null) return;
            m.Memories.Clear();
            m.MemoryNote = recall.Hint();
            if (m.MemoryNote == null) m.Memories.AddRange(recall.ForMeeting(m.Meeting, ownName));
        }

        static string RepoPath(IList<RepoInfo> repos, string name)
        {
            if (repos == null) return null;
            var r = repos.FirstOrDefault(x => x != null && (string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase) || string.Equals(x.Folder, name, StringComparison.OrdinalIgnoreCase)));
            return r != null ? r.Path : null;
        }

        /// <summary>"In 2 min", "Starting now", "Started 3 min ago", "today 16:00", "tomorrow 09:30", "Mon 14 Dec 10:00".</summary>
        public static string Relative(long startUtc, long nowUtc, TimeZoneInfo zone)
        {
            long d = startUtc - nowUtc;
            if (d > 0 && d < 3600) return "In " + Math.Max(1, (d + 59) / 60) + " min";
            if (d <= 0 && d > -60) return "Starting now";
            if (d <= -60) return "Started " + ResumeBuilder.Duration(-d) + " ago";
            return DayTime(startUtc, nowUtc, zone);
        }

        public static string DayTime(long utc, long nowUtc, TimeZoneInfo zone)
        {
            var t = Ics.ToWall(utc, zone); var n = Ics.ToWall(nowUtc, zone);
            string hm = t.ToString("HH:mm", CultureInfo.InvariantCulture);
            int days = (t.Date - n.Date).Days;
            if (days == 0) return "today " + hm;
            if (days == 1) return "tomorrow " + hm;
            if (days == -1) return "yesterday " + hm;
            return t.ToString("ddd d MMM", CultureInfo.InvariantCulture) + " " + hm;
        }

        /// <summary>/meeting with nothing coming up: says which files were read, or how to add one.</summary>
        public static string NoMeetingText(CalendarSource source)
        {
            var files = source != null ? source.Files() : new List<string>();
            if (files.Count == 0)
                return "No calendar files found. Export your calendar as .ics and put it in %APPDATA%\\Milo\\calendar\\ " +
                       "(or set \"CalendarIcsPaths\" in settings.json).";
            return "No meetings in the next " + MeetingWatcher.LookaheadSeconds / 86400 + " days in " + files.Count +
                   (files.Count == 1 ? " calendar file (" + Path.GetFileName(files[0]) + ")." : " calendar files.");
        }

        public static string LinkHost(string link)
        {
            Uri u;
            return Uri.TryCreate(link, UriKind.Absolute, out u) ? u.Host : link;
        }
    }
}
