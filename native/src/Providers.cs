// Providers.cs — the one place that knows how each LLM vendor's HTTP API is shaped.
// Brain.cs owns everything shared (key storage, budget check, HTTP, error wording); a provider only describes
// its endpoint, auth header, request body, and where the reply text and token usage live in the response.
// To add a vendor: implement IChatProvider and register it in Providers.All. Nothing else should need to change.
using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Web.Script.Serialization;

namespace Milo
{
    public interface IChatProvider
    {
        string Id { get; }              // value of "BrainProvider" in settings.json
        string DisplayName { get; }     // shown in menus and error messages
        string DefaultModel { get; }
        string KeyConsole { get; }      // where a person gets a key
        string ChildKeyEnvVar { get; }  // env var the memory service (mem0) reads the key from
        string Endpoint { get; }
        bool OwnsModel(string model);   // false = settings name another vendor's model; fall back to DefaultModel
        void Authorize(HttpWebRequest req, string key);
        Dictionary<string, object> Body(string model, string system, string user, int maxTokens);
        string ExtractText(Dictionary<string, object> response);
        void ExtractUsage(Dictionary<string, object> response, out long input, out long output);
    }

    public static class Providers
    {
        public static readonly IChatProvider[] All = { new OpenAIProvider(), new ClaudeProvider() };
        public const string DefaultId = "openai";

        public static IChatProvider Find(string id)
        {
            foreach (var p in All) if (string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) return p;
            return null;
        }

        internal static object Get(Dictionary<string, object> d, string k)
        {
            object v; return d != null && d.TryGetValue(k, out v) ? v : null;
        }
    }

    /// <summary>OpenAI Chat Completions (POST /v1/chat/completions).</summary>
    public class OpenAIProvider : IChatProvider
    {
        public string Id { get { return "openai"; } }
        public string DisplayName { get { return "OpenAI"; } }
        public string DefaultModel { get { return "gpt-4o-mini"; } }
        public string KeyConsole { get { return "platform.openai.com → API keys"; } }
        public string ChildKeyEnvVar { get { return "OPENAI_API_KEY"; } }
        public string Endpoint { get { return "https://api.openai.com/v1/chat/completions"; } }
        public bool OwnsModel(string m) { return m != null && !m.StartsWith("claude", StringComparison.OrdinalIgnoreCase); }

        public void Authorize(HttpWebRequest req, string key) { req.Headers["Authorization"] = "Bearer " + key; }

        public Dictionary<string, object> Body(string model, string system, string user, int maxTokens)
        {
            return new Dictionary<string, object>
            {
                { "model", model },
                // max_completion_tokens (not the older max_tokens) also works on newer/reasoning models, where it
                // includes hidden reasoning tokens — tiny caps like 30 may then need raising.
                { "max_completion_tokens", maxTokens },
                { "messages", new object[] {
                    new Dictionary<string, object> { { "role", "system" }, { "content", system } },
                    new Dictionary<string, object> { { "role", "user" }, { "content", user } } } }
            };
        }

        public string ExtractText(Dictionary<string, object> d)
        {
            var choices = Providers.Get(d, "choices") as object[];
            if (choices == null || choices.Length == 0) return "";
            var msg = Providers.Get(choices[0] as Dictionary<string, object>, "message") as Dictionary<string, object>;
            return ((Providers.Get(msg, "content") as string) ?? "").Trim();
        }

        public void ExtractUsage(Dictionary<string, object> d, out long input, out long output)
        {
            // prompt_tokens already includes cached tokens (prompt_tokens_details.cached_tokens is a subset), and
            // completion_tokens already includes any reasoning tokens — so these two are the full count.
            input = output = 0;
            var u = Providers.Get(d, "usage") as Dictionary<string, object>;
            if (u == null) return;
            var pin = Providers.Get(u, "prompt_tokens"); if (pin != null) input = Convert.ToInt64(pin);
            var pout = Providers.Get(u, "completion_tokens"); if (pout != null) output = Convert.ToInt64(pout);
        }
    }

    /// <summary>Claude Messages API (POST /v1/messages). Unchanged behaviour from the original Brain.cs.</summary>
    public class ClaudeProvider : IChatProvider
    {
        public string Id { get { return "claude"; } }
        public string DisplayName { get { return "Claude"; } }
        public string DefaultModel { get { return "claude-haiku-5-5"; } }
        public string KeyConsole { get { return "console.anthropic.com → API keys"; } }
        public string ChildKeyEnvVar { get { return "ANTHROPIC_API_KEY"; } }
        public string Endpoint { get { return "https://api.anthropic.com/v1/messages"; } }
        public bool OwnsModel(string m) { return m != null && m.StartsWith("claude", StringComparison.OrdinalIgnoreCase); }

        public void Authorize(HttpWebRequest req, string key)
        {
            req.Headers["x-api-key"] = key;
            req.Headers["anthropic-version"] = "2023-06-01";
        }

        public Dictionary<string, object> Body(string model, string system, string user, int maxTokens)
        {
            return new Dictionary<string, object>
            {
                { "model", model },
                { "max_tokens", maxTokens },
                { "system", system },
                { "messages", new object[] { new Dictionary<string, object> { { "role", "user" }, { "content", user } } } }
            };
        }

        public string ExtractText(Dictionary<string, object> d)
        {
            var sb = new StringBuilder();
            var content = Providers.Get(d, "content") as object[];
            if (content != null)
                foreach (var blk in content)
                {
                    var b = blk as Dictionary<string, object>;
                    if ("text".Equals(Providers.Get(b, "type"))) sb.Append(Providers.Get(b, "text") as string);
                }
            return sb.ToString().Trim();
        }

        public void ExtractUsage(Dictionary<string, object> d, out long input, out long output)
        {
            input = output = 0;
            var u = Providers.Get(d, "usage") as Dictionary<string, object>;
            if (u == null) return;
            foreach (var k in new[] { "input_tokens", "cache_creation_input_tokens", "cache_read_input_tokens" })
            { var v = Providers.Get(u, k); if (v != null) input += Convert.ToInt64(v); }
            var o = Providers.Get(u, "output_tokens"); if (o != null) output = Convert.ToInt64(o);
        }
    }
}
