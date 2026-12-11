// Usage.cs — every token Milo spends, counted from the API's own `usage` numbers, with a hard daily budget.
// The budget is a circuit breaker: if a bug ever made Milo call the LLM in a loop, it stops at the cap instead of
// quietly spending. There are no automatic retries anywhere (a retry loop is the classic way small bills get big).
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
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
        static string FilePath { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Milo", "usage.json"); } }

        static void Load()
        {
            string today = DateTime.Now.ToString("yyyy-MM-dd");
            if (day == today) return;
            day = today; calls = inTok = outTok = 0; audioUsd = voiceSec = 0;
            try
            {
                var d = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(FilePath)) as Dictionary<string, object>;
                if (d != null && today.Equals(d["day"])) { calls = Convert.ToInt64(d["calls"]); inTok = Convert.ToInt64(d["in"]); outTok = Convert.ToInt64(d["out"]);
                    if (d.ContainsKey("audio_usd")) audioUsd = Convert.ToDouble(d["audio_usd"]); if (d.ContainsKey("voice_sec")) voiceSec = Convert.ToDouble(d["voice_sec"]); }
            }
            catch { }
        }

        public static void Record(long input, long output, long n) { Record(input, output, n, 0, 0); }

        /// <summary>Audio call: seconds of speech heard or spoken, and its cost in dollars.</summary>
        public static void RecordAudio(double seconds, double usd) { Record(0, 0, 1, seconds, usd); }

        static void Record(long input, long output, long n, double seconds, double usd)
        {
            lock (L)
            {
                Load();
                calls += n; inTok += Math.Max(0, input); outTok += Math.Max(0, output); voiceSec += Math.Max(0, seconds); audioUsd += Math.Max(0, usd);
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                    File.WriteAllText(FilePath, new JavaScriptSerializer().Serialize(new Dictionary<string, object> { { "day", day }, { "calls", calls }, { "in", inTok }, { "out", outTok }, { "audio_usd", audioUsd }, { "voice_sec", Math.Round(voiceSec, 1) } }), Encoding.UTF8);
                }
                catch { }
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
