// Memory.cs — starts and talks to milo_memory.py (mem0) that setup-memory.cmd installed next to Milo.exe.
// The service gets your LLM key (OpenAI or Claude, whichever Brain uses) through its own environment (never a file, never the command line) and a
// fresh random token each launch, and it shuts itself down when Milo exits.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace Milo
{
    public class MemoryHit { public string Id, Text; public double Score; }

    /// <summary>
    /// The seam between Milo's features and the mem0 service: the real one is <see cref="Memory.Store"/>, tests use a fake.
    /// Every call but Ready/Status/Count is blocking HTTP: call them from background threads only.
    /// </summary>
    public interface IMemoryStore
    {
        bool Ready { get; }
        string Status { get; }      // "ready", "not set up · run setup-memory.cmd", "needs an OpenAI API key", ...
        int Count { get; }
        List<MemoryHit> Search(string query, int limit, int timeoutMs);   // never throws: an empty list when not ready or on error
        List<string> Add(IList<KeyValuePair<string, string>> messages, string source, bool infer);
        void Delete(string id);
        List<MemoryHit> All();
    }

    /// <summary>The real store: the static <see cref="Memory"/> client, unchanged, behind the interface.</summary>
    public sealed class MemoryService : IMemoryStore
    {
        public bool Ready { get { return Memory.Ready; } }
        public string Status { get { return Memory.Status; } }
        public int Count { get { return Memory.Count; } }
        public List<MemoryHit> Search(string query, int limit, int timeoutMs) { return Memory.Search(query, limit, timeoutMs); }
        public List<string> Add(IList<KeyValuePair<string, string>> messages, string source, bool infer) { return Memory.Add(messages, source, infer); }
        public void Delete(string id) { Memory.Delete(id); }
        public List<MemoryHit> All() { return Memory.All(); }
    }

    public static class Memory
    {
        public const int Port = 4318;
        static Process proc;
        static string token;
        static int restarts;
        public static volatile string Status = "off";
        public static volatile bool Ready;
        public static volatile int Count;

        static string Dir { get { return Path.GetDirectoryName(Application.ExecutablePath); } }
        static string Pythonw { get { return Path.Combine(Dir, "memory-env", "Scripts", "pythonw.exe"); } }
        static string Script { get { return Path.Combine(Dir, "milo_memory.py"); } }
        public static bool Installed { get { return File.Exists(Pythonw) && File.Exists(Script); } }

        public static void Start(string model)
        {
            if (proc != null && !proc.HasExited) return;
            if (!Installed) { Status = "not set up · run setup-memory.cmd"; return; }
            string key = Brain.KeyForChild();
            if (key == null) { Status = "needs an " + Brain.Provider.DisplayName + " API key"; return; }

            var bytes = new byte[24];
            using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(bytes);
            token = BitConverter.ToString(bytes).Replace("-", "");

            var psi = new ProcessStartInfo(Pythonw, "\"" + Script + "\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true, WorkingDirectory = Dir };
            psi.EnvironmentVariables.Remove("OPENAI_API_KEY"); psi.EnvironmentVariables.Remove("ANTHROPIC_API_KEY");   // only the active key
            psi.EnvironmentVariables[Brain.Provider.ChildKeyEnvVar] = key;
            psi.EnvironmentVariables["MILO_BRAIN_PROVIDER"] = Brain.Provider.Id;
            psi.EnvironmentVariables["MILO_MEMORY_TOKEN"] = token;
            psi.EnvironmentVariables["MILO_MEMORY_PORT"] = Port.ToString();
            psi.EnvironmentVariables["MILO_PARENT_PID"] = Process.GetCurrentProcess().Id.ToString();
            psi.EnvironmentVariables["MILO_BRAIN_MODEL"] = model;
            psi.EnvironmentVariables["MEM0_TELEMETRY"] = "False";
            psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";

            string logPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Milo", "memory.log");
            try { if (File.Exists(logPath) && new FileInfo(logPath).Length > 1000000) File.Delete(logPath); } catch { }
            DataReceivedEventHandler log = delegate (object s, DataReceivedEventArgs e)
            {
                if (e.Data == null) return;
                try { File.AppendAllText(logPath, DateTime.Now.ToString("s") + " " + e.Data + Environment.NewLine); } catch { }
            };
            try
            {
                proc = Process.Start(psi);
                proc.ErrorDataReceived += log; proc.OutputDataReceived += log;
                proc.BeginErrorReadLine(); proc.BeginOutputReadLine();
                proc.EnableRaisingEvents = true;
                proc.Exited += delegate
                {
                    Ready = false;
                    if (restarts++ < 3) { Status = "restarting…"; Thread.Sleep(20000); Start(model); }
                    else Status = "stopped · see %APPDATA%\\Milo\\memory.log";
                };
            }
            catch (Exception e) { Status = "couldn't start: " + e.Message; return; }

            Status = "waking up…";
            ThreadPool.QueueUserWorkItem(delegate
            {
                for (int i = 0; i < 60 && !Ready; i++)       // loading mem0 + Qdrant takes a few seconds
                {
                    Thread.Sleep(1000);
                    try { var h = Call("GET", "/health", null, 4000); Count = Convert.ToInt32(h["count"]); Ready = true; restarts = 0; }
                    catch { }
                }
                Status = Ready ? "ready" : "not answering · see %APPDATA%\\Milo\\memory.log";
            });
        }

        public static void Stop()
        {
            try { if (proc != null && !proc.HasExited) { proc.EnableRaisingEvents = false; proc.Kill(); } } catch { }
            Ready = false; Status = "off";
        }

        static Dictionary<string, object> Call(string method, string path, object body, int timeoutMs)
        {
            var req = (HttpWebRequest)WebRequest.Create("http://127.0.0.1:" + Port + path);
            req.Method = method; req.Proxy = null; req.Timeout = timeoutMs; req.ReadWriteTimeout = timeoutMs;
            req.Headers["X-Milo-Token"] = token;
            if (body != null)
            {
                var b = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(body));
                req.ContentType = "application/json"; req.ContentLength = b.Length;
                using (var s = req.GetRequestStream()) s.Write(b, 0, b.Length);
            }
            try
            {
                using (var res = req.GetResponse())
                using (var rd = new StreamReader(res.GetResponseStream(), Encoding.UTF8))
                    return (Dictionary<string, object>)new JavaScriptSerializer { MaxJsonLength = 4000000 }.DeserializeObject(rd.ReadToEnd());
            }
            catch (WebException e)
            {
                var r = e.Response as HttpWebResponse;
                if (r == null) throw new InvalidOperationException("memory service unreachable");
                string err; using (var rd = new StreamReader(r.GetResponseStream())) err = rd.ReadToEnd();
                throw new InvalidOperationException("memory error " + (int)r.StatusCode + ": " + err);
            }
        }

        static List<MemoryHit> Hits(Dictionary<string, object> d)
        {
            var list = new List<MemoryHit>();
            var arr = d.ContainsKey("results") ? d["results"] as object[] : null;
            if (arr == null) return list;
            foreach (var o in arr)
            {
                var m = o as Dictionary<string, object>; if (m == null) continue;
                object score; m.TryGetValue("score", out score);
                list.Add(new MemoryHit { Id = m["id"] as string, Text = m["memory"] as string, Score = score == null ? 0 : Convert.ToDouble(score) });
            }
            return list;
        }

        // ---- blocking calls: use from background threads only
        /// <summary>infer=false: store the text as given, zero LLM tokens. infer=true: one (compact, ~400-token) extraction call.</summary>
        public static List<string> Add(IList<KeyValuePair<string, string>> messages, string source, bool infer)
        {
            if (infer && Usage.OverBudget) return new List<string>();
            var msgs = messages.Select(m => new Dictionary<string, object> { { "role", m.Key }, { "content", m.Value } }).ToArray();
            var d = Call("POST", "/add", new Dictionary<string, object> { { "messages", msgs }, { "source", source }, { "infer", infer } }, 60000);
            var u = d.ContainsKey("usage") ? d["usage"] as Dictionary<string, object> : null;
            if (u != null) Usage.Record(Convert.ToInt64(u["input_tokens"]), Convert.ToInt64(u["output_tokens"]), Convert.ToInt64(u["calls"]));
            var added = (d.ContainsKey("added") ? d["added"] as object[] : null) ?? new object[0];
            Count += added.Length;
            return added.Select(x => x as string).Where(x => !string.IsNullOrEmpty(x)).ToList();
        }

        public static List<MemoryHit> Search(string query, int limit) { return Search(query, limit, 8000); }

        /// <summary>Same request as Search(query, limit), with a caller-chosen timeout (the brief / shift cards use a short one).</summary>
        public static List<MemoryHit> Search(string query, int limit, int timeoutMs)
        {
            if (!Ready) return new List<MemoryHit>();
            try { return Hits(Call("POST", "/search", new Dictionary<string, object> { { "query", query }, { "limit", limit } }, timeoutMs)); }
            catch { return new List<MemoryHit>(); }
        }

        /// <summary>The store the app uses (the interface over this static client).</summary>
        public static readonly IMemoryStore Store = new MemoryService();

        public static List<MemoryHit> All() { return Hits(Call("GET", "/all", null, 10000)); }

        public static void Delete(string id) { Call("POST", "/delete", new Dictionary<string, object> { { "id", id } }, 10000); Count = Math.Max(0, Count - 1); }
    }
}
