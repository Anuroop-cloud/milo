// Usage.cs — every token Milo spends, counted from the API's own `usage` numbers, with a hard daily budget.
// The budget is a circuit breaker: if a bug ever made Milo call the LLM in a loop, it stops at the cap instead of
// quietly spending. There are no automatic retries anywhere (a retry loop is the classic way small bills get big).
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace Milo
{
    public static class Usage
    {
        // $/MTok (in, out) for the cost estimate only; the budget itself counts tokens, so an unknown model still has a cap.
        //   gpt-4o-mini: $0.15 in / $0.60 out (developers.openai.com/api/docs/pricing, Dec 2026)
        //   Claude Haiku 5.5, prompts ≤ 100K tokens: $0.10 in / $0.50 out (claude.com/pricing, Dec 2026)
        static readonly Dictionary<string, double[]> Prices = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase)
        {
            { "gpt-4o-mini", new[] { 0.15, 0.60 } },
            { "claude-haiku-5-5", new[] { 0.10, 0.50 } },
        };
        static double InPerM = double.NaN, OutPerM = double.NaN;   // NaN = price unknown: show tokens, no dollars

        /// <summary>Call once at startup with the configured model so the $ estimate uses its price.</summary>
        public static void SetModel(string model)
        {
            double[] p;
            if (model != null && Prices.TryGetValue(model, out p)) { InPerM = p[0]; OutPerM = p[1]; }
            else InPerM = OutPerM = double.NaN;
        }
        public static long DailyBudget = 200000;            // tokens/day (in + out); set from settings
        // Audio is billed per second, not per token, so voice is metered in dollars. The budget trips on whichever cap
        // is hit first: chat tokens, or total dollars (chat + audio).
        public static double DailyDollarBudget = 0.05;      // $/day; set from settings

        static readonly object L = new object();
        static string day; static long calls, inTok, outTok; static double audioUsd, voiceSec;
        static DateTime fileStamp = DateTime.MinValue;       // usage.json's last-write time when it was last read or written here
        /// <summary>Tests only: another usage.json (so they never touch the real one). Null = %APPDATA%\Milo\usage.json.</summary>
        public static string FileOverride;
        static string FilePath { get { return FileOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Milo", "usage.json"); } }
        // Two processes can spend from the same budget (Milo and Terminal Milo, Cli.cs): the file is the shared truth. It's read
        // again whenever another process changed it, and every Record is read-add-write under this cross-process mutex.
        const string MutexName = @"Local\Milo.Usage";

        static DateTime Stamp() { try { return File.GetLastWriteTimeUtc(FilePath); } catch { return DateTime.MinValue; } }

        static void Load() { Load(false); }

        static void Load(bool force)
        {
            string today = DateTime.Now.ToString("yyyy-MM-dd");
            DateTime stamp = Stamp();
            if (!force && day == today && stamp == fileStamp) return;
            day = today; calls = inTok = outTok = 0; audioUsd = voiceSec = 0; fileStamp = stamp;
            try
            {
                var d = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(FilePath)) as Dictionary<string, object>;
                if (d != null && today.Equals(d["day"])) { calls = Convert.ToInt64(d["calls"]); inTok = Convert.ToInt64(d["in"]); outTok = Convert.ToInt64(d["out"]);
                    if (d.ContainsKey("audio_usd")) audioUsd = Convert.ToDouble(d["audio_usd"]); if (d.ContainsKey("voice_sec")) voiceSec = Convert.ToDouble(d["voice_sec"]); }
            }
            catch { }
        }

        /// <summary>Tests only: forget what was loaded, so the next read comes from the file.</summary>
        public static void ResetForTests() { lock (L) { day = null; fileStamp = DateTime.MinValue; } }

        public static void Record(long input, long output, long n) { Record(input, output, n, 0, 0); }

        /// <summary>Audio call: seconds of speech heard or spoken, and its cost in dollars.</summary>
        public static void RecordAudio(double seconds, double usd) { Record(0, 0, 1, seconds, usd); }

        static void Record(long input, long output, long n, double seconds, double usd)
        {
            Mutex m = null; bool owned = false;
            try
            {
                try { m = new Mutex(false, MutexName); owned = m.WaitOne(2000); }
                catch (AbandonedMutexException) { owned = true; }   // the other process died holding it: the file is still whole
                catch { }                                           // no mutex: count anyway (never lose a call over this)
                lock (L)
                {
                    string d0 = day; long c0 = calls, i0 = inTok, o0 = outTok; double a0 = audioUsd, v0 = voiceSec;   // what this process knows
                    Load(true);   // + what the other process added since we last looked
                    if (d0 == day)
                    {
                        // a write of ours that failed is only in memory: never let a reload shrink the count
                        calls = Math.Max(calls, c0); inTok = Math.Max(inTok, i0); outTok = Math.Max(outTok, o0);
                        audioUsd = Math.Max(audioUsd, a0); voiceSec = Math.Max(voiceSec, v0);
                    }
                    calls += n; inTok += Math.Max(0, input); outTok += Math.Max(0, output); voiceSec += Math.Max(0, seconds); audioUsd += Math.Max(0, usd);
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                        File.WriteAllText(FilePath, new JavaScriptSerializer().Serialize(new Dictionary<string, object> { { "day", day }, { "calls", calls }, { "in", inTok }, { "out", outTok }, { "audio_usd", audioUsd }, { "voice_sec", Math.Round(voiceSec, 1) } }), Encoding.UTF8);
                        fileStamp = Stamp();
                    }
                    catch { }
                }
            }
            finally
            {
                if (m != null) { if (owned) { try { m.ReleaseMutex(); } catch { } } m.Dispose(); }
            }
        }

        public static bool OverBudget { get { lock (L) { Load(); return inTok + outTok >= DailyBudget || Dollars() >= DailyDollarBudget; } } }

        // unknown chat price counts as $0 here (the token cap still holds), so audio alone can still trip the $ cap
        static double Dollars() { double chat = inTok * InPerM / 1e6 + outTok * OutPerM / 1e6; return (double.IsNaN(chat) ? 0 : chat) + audioUsd; }

        public static double TodayDollars { get { lock (L) { Load(); return Dollars(); } } }

        public static string Summary()
        {
            lock (L)
            {
                Load();
                long t = inTok + outTok;
                double usd = Dollars();
                return "Today: " + calls + (calls == 1 ? " call" : " calls") + " · " + (t >= 1000 ? (t / 1000.0).ToString("0.#") + "k" : t.ToString()) +
                       " tokens" + (voiceSec > 0 ? " · " + voiceSec.ToString("0") + "s voice" : "") + " · ~$" + usd.ToString("0.0000");
            }
        }
    }
}
