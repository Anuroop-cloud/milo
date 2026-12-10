// Usage.cs — every token Milo spends, counted from the API's own `usage` numbers, with a hard daily budget.
// The budget is a circuit breaker: if a bug ever made Milo call Claude in a loop, it stops at the cap instead of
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
        // Claude Haiku 5.5, prompts ≤ 100K tokens: $0.10 / MTok in, $0.50 / MTok out (claude.com/pricing, Dec 2026)
        public const double InPerM = 0.10, OutPerM = 0.50;
        public static long DailyBudget = 200000;            // tokens/day (in + out); set from settings

        static readonly object L = new object();
        static string day; static long calls, inTok, outTok;
        static string FilePath { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Milo", "usage.json"); } }

        static void Load()
        {
            string today = DateTime.Now.ToString("yyyy-MM-dd");
            if (day == today) return;
            day = today; calls = inTok = outTok = 0;
            try
            {
                var d = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(FilePath)) as Dictionary<string, object>;
                if (d != null && today.Equals(d["day"])) { calls = Convert.ToInt64(d["calls"]); inTok = Convert.ToInt64(d["in"]); outTok = Convert.ToInt64(d["out"]); }
            }
            catch { }
        }

        public static void Record(long input, long output, long n)
        {
            lock (L)
            {
                Load();
                calls += n; inTok += Math.Max(0, input); outTok += Math.Max(0, output);
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(FilePath));
                    File.WriteAllText(FilePath, new JavaScriptSerializer().Serialize(new Dictionary<string, object> { { "day", day }, { "calls", calls }, { "in", inTok }, { "out", outTok } }), Encoding.UTF8);
                }
                catch { }
            }
        }

        public static bool OverBudget { get { lock (L) { Load(); return inTok + outTok >= DailyBudget; } } }

        public static double TodayDollars { get { lock (L) { Load(); return inTok * InPerM / 1e6 + outTok * OutPerM / 1e6; } } }

        public static string Summary()
        {
            lock (L)
            {
                Load();
                long t = inTok + outTok;
                return "Today: " + calls + (calls == 1 ? " call" : " calls") + " · " + (t >= 1000 ? (t / 1000.0).ToString("0.#") + "k" : t.ToString()) +
                       " tokens · ~$" + (inTok * InPerM / 1e6 + outTok * OutPerM / 1e6).ToString("0.0000");
            }
        }
    }
}
