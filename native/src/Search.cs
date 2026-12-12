// Search.cs — /search <query>: Milo's own search over what's on this PC, answered with NO LLM call (stage 10).
//   SearchIndex       %LOCALAPPDATA%\Milo\search.db, a separate file from the journal (so /search clear can just delete it):
//                     docs + an FTS5 table (bm25 ranking) + embedding vectors as base64 float32. If winsqlite3 was built without
//                     FTS5 the index still works: lexical search degrades to LIKE and the result says so in one line.
//   IEmbedder         Ollama's nomic-embed-text on 127.0.0.1:11434 (the model setup-memory.cmd already pulls): local, $0, not a
//                     chat call. Short timeouts; when Ollama isn't running, search is lexical only and says so in one line.
//   SearchService     the live part: what gets indexed, incremental sync off the UI thread, lazy embeddings in small batches,
//                     the hybrid query (reciprocal rank fusion of lexical, semantic and optional mem0 hits) and /forget.
//   IWebSearchProvider  an interface only. The default is "none configured": Milo makes no web calls (see the README).
//   SearchView        results → a read-only canvas doc (Canvas.Show) or plain text (Terminal Milo).
//   SearchCommands    /search <q> | status | reindex | clear.
//
// What is indexed (and what never is):
//   journal  spans grouped per day + app + project (+ window title ONLY if SendWindowTitles is on, the same switch that guards
//            titles everywhere else), and commit / branch / Claude Code / agent shift / meeting events. Never idle, lock or
//            private markers. Rows that /forget deleted, or the 30-day purge removed, disappear at the next sync (the index
//            mirrors the journal), and /forget also deletes its range from search.db right away.
//   notes    your "remember ..." notes (not while /private is on; secrets-looking ones are skipped like the digest does).
//   files    canvas docs you opened with /canvas file or saved from the canvas (path + text), not while /private is on.
//   memory   mem0 hits at query time only, through the existing local recall (vector search, no LLM, short timeout).
// Nothing inside a /private stretch is ever indexed (and anything stamped inside one is purged at sync). Nothing is indexed at
// all until you first use /search: search.db doesn't exist before that, and /search clear goes back to that state.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace Milo
{
    // ====================================================================== embeddings
    /// <summary>Local embeddings. Returns one vector per text, or null when the embedder isn't answering (never throws).</summary>
    public interface IEmbedder
    {
        string Model { get; }
        List<float[]> Embed(IList<string> texts, int timeoutMs);
    }

    /// <summary>Ollama on this PC: POST /api/embed (batched); older Ollamas only have /api/embeddings (one text per call).</summary>
    public sealed class OllamaEmbedder : IEmbedder
    {
        public const string DefaultUrl = "http://127.0.0.1:11434", DefaultModel = "nomic-embed-text";
        readonly string url, model;
        public OllamaEmbedder(string url = DefaultUrl, string model = DefaultModel) { this.url = url.TrimEnd('/'); this.model = model; }
        public string Model { get { return model; } }

        public List<float[]> Embed(IList<string> texts, int timeoutMs)
        {
            if (texts == null || texts.Count == 0) return new List<float[]>();
            try
            {
                var d = Post("/api/embed", new Dictionary<string, object> { { "model", model }, { "input", texts.ToArray() } }, timeoutMs);
                var arr = d != null && d.ContainsKey("embeddings") ? d["embeddings"] as object[] : null;
                if (arr == null || arr.Length != texts.Count) return null;
                return arr.Select(ToVector).ToList();
            }
            catch (WebException ex)
            {
                var r = ex.Response as HttpWebResponse;
                if (r == null || r.StatusCode != HttpStatusCode.NotFound) return null;   // not running, timed out, ...
            }
            catch { return null; }
            try
            {
                // an Ollama from before /api/embed: one request per text
                var list = new List<float[]>();
                foreach (var t in texts)
                {
                    var d = Post("/api/embeddings", new Dictionary<string, object> { { "model", model }, { "prompt", t } }, timeoutMs);
                    var v = d != null && d.ContainsKey("embedding") ? ToVector(d["embedding"]) : null;
                    if (v == null) return null;
                    list.Add(v);
                }
                return list;
            }
            catch { return null; }
        }

        static float[] ToVector(object o)
        {
            var a = o as object[]; if (a == null || a.Length == 0) return null;
            var v = new float[a.Length];
            for (int i = 0; i < a.Length; i++) v[i] = Convert.ToSingle(a[i], CultureInfo.InvariantCulture);
            return v;
        }

        Dictionary<string, object> Post(string path, object body, int timeoutMs)
        {
            var req = (HttpWebRequest)WebRequest.Create(url + path);
            req.Method = "POST"; req.Proxy = null; req.Timeout = timeoutMs; req.ReadWriteTimeout = timeoutMs;
            var b = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(body));
            req.ContentType = "application/json"; req.ContentLength = b.Length;
            using (var s = req.GetRequestStream()) s.Write(b, 0, b.Length);
            using (var res = req.GetResponse())
            using (var rd = new StreamReader(res.GetResponseStream(), Encoding.UTF8))
                return new JavaScriptSerializer { MaxJsonLength = 64 * 1024 * 1024 }.DeserializeObject(rd.ReadToEnd()) as Dictionary<string, object>;
        }
    }

    // ====================================================================== web search: an interface, nothing configured
    public sealed class WebSearchResult { public string Title, Snippet, Url; }

    /// <summary>
    /// How a web provider would plug in: implement this (Search must honour <c>max</c>, use short timeouts, never throw, and read
    /// any key from its own config, never from Milo's settings.json), then pass it to SearchService instead of NoWebSearch.
    /// Its results join the fusion as one more ranked list, labelled with Name. Milo ships none: no accounts, no keys, no calls.
    /// </summary>
    public interface IWebSearchProvider
    {
        string Name { get; }
        bool Configured { get; }
        List<WebSearchResult> Search(string query, int max);
    }

    public sealed class NoWebSearch : IWebSearchProvider
    {
        public string Name { get { return "none configured"; } }
        public bool Configured { get { return false; } }
        public List<WebSearchResult> Search(string query, int max) { return new List<WebSearchResult>(); }
    }

    // ====================================================================== results
    public sealed class SearchHit
    {
        public string Source;        // journal | note | file | memory | web (or a provider's name)
        public long TsUtc;           // 0 = no time (memories, web)
        public string Title, Snippet, Link, Info;
        public double Score;         // the fused (RRF) score
        public bool Lexical, Semantic;
    }

    public sealed class SearchOutcome
    {
        public string Query;
        public readonly List<SearchHit> Hits = new List<SearchHit>();
        public readonly List<string> Notes = new List<string>();   // one-liners: "Ollama isn't running ...", "FTS5 isn't available ..."
        public bool Fts, Semantic, Memory;
    }

    // ====================================================================== storage
    public sealed class SearchDoc
    {
        public long Id;
        public string Key, Source, Title, Body, Link, Info, Hash;
        public long TsFrom, TsTo;
    }

    public sealed class SearchIndex : IDisposable
    {
        public const int SchemaVersion = 1, MaxBody = 64 * 1024;
        readonly SqliteDb db;
        public readonly string FilePath;
        public readonly bool Fts;          // false: winsqlite3 has no FTS5 (or a test said so): LIKE search instead
        Dictionary<long, float[]> vecCache;

        public static string DefaultPath { get { return Path.Combine(Journal.DefaultFolder, "search.db"); } }

        public SearchIndex(string path, bool allowFts = true)
        {
            FilePath = path;
            string dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            db = new SqliteDb(path);
            try
            {
                db.Exec("PRAGMA secure_delete=ON");   // deleted rows are zeroed, so /forget and /search clear really forget
                db.Exec("CREATE TABLE IF NOT EXISTS docs (id INTEGER PRIMARY KEY, key TEXT NOT NULL UNIQUE, source TEXT NOT NULL, ts_from INTEGER NOT NULL, " +
                        "ts_to INTEGER NOT NULL, title TEXT NOT NULL, body TEXT NOT NULL, link TEXT NULL, info TEXT NULL, hash TEXT NOT NULL)");
                db.Exec("CREATE INDEX IF NOT EXISTS docs_source ON docs(source)");
                db.Exec("CREATE INDEX IF NOT EXISTS docs_ts ON docs(ts_from, ts_to)");
                db.Exec("CREATE TABLE IF NOT EXISTS vecs (doc_id INTEGER PRIMARY KEY, model TEXT NOT NULL, hash TEXT NOT NULL, v TEXT NOT NULL)");
                db.Exec("CREATE TABLE IF NOT EXISTS meta (k TEXT PRIMARY KEY, v TEXT NULL)");
                bool fts = false;
                if (allowFts)
                {
                    try
                    {
                        db.Exec("CREATE VIRTUAL TABLE IF NOT EXISTS docs_fts USING fts5(title, body, tokenize='unicode61 remove_diacritics 2')");
                        fts = true;
                    }
                    catch (SqliteException) { fts = false; }   // "no such module: fts5"
                }
                Fts = fts;
                if (Fts && db.ScalarText("SELECT v FROM meta WHERE k='fts'") != "1")
                {
                    // first time with FTS5 (or the file was built by a LIKE-only run): fill it from docs
                    db.Transaction(delegate
                    {
                        db.Exec("DELETE FROM docs_fts");
                        db.Exec("INSERT INTO docs_fts(rowid, title, body) SELECT id, title, body FROM docs");
                        db.Exec("INSERT OR REPLACE INTO meta(k, v) VALUES('fts', '1')");
                    });
                }
                else if (!Fts) db.Exec("INSERT OR REPLACE INTO meta(k, v) VALUES('fts', '0')");
                db.Exec("PRAGMA user_version=" + SchemaVersion);
            }
            catch { db.Dispose(); throw; }
        }

        public void Dispose() { db.Dispose(); }

        public string Meta(string k) { return db.ScalarText("SELECT v FROM meta WHERE k=?", k); }
        public void SetMeta(string k, string v) { db.Exec("INSERT OR REPLACE INTO meta(k, v) VALUES(?, ?)", k, v); }

        public long Count(string source = null)
        {
            return source == null ? db.ScalarInt64("SELECT COUNT(*) FROM docs") : db.ScalarInt64("SELECT COUNT(*) FROM docs WHERE source=?", source);
        }
        public long VectorCount(string model) { return db.ScalarInt64("SELECT COUNT(*) FROM vecs WHERE model=?", model ?? ""); }

        static SearchDoc Map(SqliteRow r)
        {
            return new SearchDoc { Id = r.Int64(0), Key = r.Text(1), Source = r.Text(2), TsFrom = r.Int64(3), TsTo = r.Int64(4), Title = r.Text(5), Body = r.Text(6), Link = r.Text(7), Info = r.Text(8), Hash = r.Text(9) };
        }
        const string Cols = "id, key, source, ts_from, ts_to, title, body, link, info, hash";

        public SearchDoc Get(long id) { return db.Query("SELECT " + Cols + " FROM docs WHERE id=?", Map, id).FirstOrDefault(); }
        public List<SearchDoc> All(string source = null)
        {
            return source == null ? db.Query("SELECT " + Cols + " FROM docs", Map) : db.Query("SELECT " + Cols + " FROM docs WHERE source=?", Map, source);
        }

        /// <summary>Key → (id, hash) for one or more sources, for the incremental sync.</summary>
        public Dictionary<string, KeyValuePair<long, string>> Keys(params string[] sources)
        {
            var d = new Dictionary<string, KeyValuePair<long, string>>(StringComparer.Ordinal);
            foreach (var s in sources)
                foreach (var r in db.Query("SELECT key, id, hash FROM docs WHERE source=?", r => new { K = r.Text(0), Id = r.Int64(1), H = r.Text(2) }, s))
                    d[r.K] = new KeyValuePair<long, string>(r.Id, r.H);
            return d;
        }

        /// <summary>
        /// Inserts or updates by Key. Same text: only the times and info change in place (today's span group grows every minute
        /// and must not lose its vector each time). Changed text: a new row and id, so the old vector can never be reused.
        /// </summary>
        public long Put(SearchDoc d)
        {
            string body = d.Body ?? "";
            if (body.Length > MaxBody) body = body.Substring(0, MaxBody);
            d.Hash = Hash(d.Title + "\n" + body + "\n" + d.Link);
            var old = db.Query("SELECT id, hash FROM docs WHERE key=?", r => new KeyValuePair<long, string>(r.Int64(0), r.Text(1)), d.Key).FirstOrDefault();
            if (old.Key != 0 && old.Value == d.Hash)
            {
                db.Exec("UPDATE docs SET ts_from=?, ts_to=?, info=? WHERE id=?", d.TsFrom, Math.Max(d.TsFrom, d.TsTo), d.Info, old.Key);
                d.Id = old.Key;
                return old.Key;
            }
            if (old.Key != 0) Delete(old.Key);
            db.Exec("INSERT INTO docs(key, source, ts_from, ts_to, title, body, link, info, hash) VALUES(?, ?, ?, ?, ?, ?, ?, ?, ?)",
                    d.Key, d.Source, d.TsFrom, Math.Max(d.TsFrom, d.TsTo), d.Title ?? "", body, d.Link, d.Info, d.Hash);
            long id = db.LastInsertRowId;
            if (Fts) db.Exec("INSERT INTO docs_fts(rowid, title, body) VALUES(?, ?, ?)", id, d.Title ?? "", body);
            d.Id = id;
            return id;
        }

        public void Delete(long id)
        {
            db.Exec("DELETE FROM docs WHERE id=?", id);
            if (Fts) db.Exec("DELETE FROM docs_fts WHERE rowid=?", id);
            if (db.Exec("DELETE FROM vecs WHERE doc_id=?", id) > 0) vecCache = null;
        }

        /// <summary>Deletes every doc that overlaps [fromUtc, toUtc) (a /forget range). Returns docs removed.</summary>
        public int DeleteRange(long fromUtc, long toUtc)
        {
            var ids = db.Query("SELECT id FROM docs WHERE ts_from < ? AND ts_to >= ?", r => r.Int64(0), toUtc, fromUtc);
            if (ids.Count == 0) return 0;
            db.Transaction(delegate { foreach (var id in ids) Delete(id); });
            Compact();
            return ids.Count;
        }

        /// <summary>After deletes: merge the FTS segments so no old token lingers in a stale one (secure_delete zeroes the freed pages).</summary>
        public void Compact()
        {
            if (Fts) { try { db.Exec("INSERT INTO docs_fts(docs_fts) VALUES('optimize')"); } catch { } }
        }

        public void Transaction(Action body) { db.Transaction(body); }

        /// <summary>Everything but notes and files goes; FTS is rebuilt from what stays; every vector goes (they come back lazily).</summary>
        public void ResetDerived()
        {
            db.Transaction(delegate
            {
                db.Exec("DELETE FROM docs WHERE source NOT IN ('note', 'file')");
                db.Exec("DELETE FROM vecs");
                if (Fts) { db.Exec("DELETE FROM docs_fts"); db.Exec("INSERT INTO docs_fts(rowid, title, body) SELECT id, title, body FROM docs"); }
                db.Exec("DELETE FROM meta WHERE k NOT IN ('fts')");
            });
            vecCache = null;
            Compact();
        }

        // ---------------------------------------------------------------- lexical
        static readonly Regex TokenRx = new Regex(@"[\p{L}\p{N}_]+", RegexOptions.CultureInvariant);

        /// <summary>The words of a query (lowercased, at most 8, at least 2 characters unless it's a number).</summary>
        public static List<string> Tokens(string q)
        {
            return TokenRx.Matches((q ?? "").ToLowerInvariant()).Cast<Match>().Select(m => m.Value)
                          .Where(t => t.Length >= 2 || char.IsDigit(t[0])).Distinct().Take(8).ToList();
        }

        /// <summary>Doc ids, best first: FTS5 bm25 (title counts double), or the LIKE fallback ranked by words matched.</summary>
        public List<long> Lexical(string query, int limit)
        {
            var toks = Tokens(query);
            if (toks.Count == 0) return new List<long>();
            if (Fts)
            {
                // every token is quoted (no FTS syntax from the user ever reaches MATCH) and prefix-matched; OR + bm25 ranks
                // docs that match more words first
                string match = string.Join(" OR ", toks.Select(t => "\"" + t.Replace("\"", "") + "\"*").ToArray());
                return db.Query("SELECT rowid FROM docs_fts WHERE docs_fts MATCH ? ORDER BY bm25(docs_fts, 2.0, 1.0) LIMIT ?", r => r.Int64(0), match, (long)limit);
            }
            var where = string.Join(" OR ", toks.Select(t => "title LIKE ? ESCAPE '\\' OR body LIKE ? ESCAPE '\\'").ToArray());
            var args = new List<object>();
            foreach (var t in toks) { string p = "%" + t.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%"; args.Add(p); args.Add(p); }
            var rows = db.Query("SELECT id, title, body, ts_to FROM docs WHERE " + where, r => new { Id = r.Int64(0), T = (r.Text(1) ?? "").ToLowerInvariant(), B = (r.Text(2) ?? "").ToLowerInvariant(), Ts = r.Int64(3) }, args.ToArray());
            return rows.Select(r => new { r.Id, r.Ts, S = toks.Sum(t => (r.T.Contains(t) ? 2 : 0) + (r.B.Contains(t) ? 1 : 0)) })
                       .OrderByDescending(x => x.S).ThenByDescending(x => x.Ts).Take(limit).Select(x => x.Id).ToList();
        }

        // ---------------------------------------------------------------- vectors
        /// <summary>Docs with no vector for this model yet, newest first.</summary>
        public List<SearchDoc> Unembedded(string model, int limit)
        {
            return db.Query("SELECT d.id, d.key, d.source, d.ts_from, d.ts_to, d.title, d.body, d.link, d.info, d.hash FROM docs d " +
                            "LEFT JOIN vecs v ON v.doc_id = d.id AND v.model = ? WHERE v.doc_id IS NULL ORDER BY d.ts_to DESC LIMIT ?", Map, model ?? "", (long)limit);
        }

        /// <summary>Stores a vector only if the doc still exists with the same content (it may have been forgotten meanwhile).</summary>
        public bool PutVector(long docId, string hash, string model, float[] v)
        {
            if (v == null || v.Length == 0) return false;
            int n = db.Exec("INSERT OR REPLACE INTO vecs(doc_id, model, hash, v) SELECT ?, ?, ?, ? WHERE EXISTS(SELECT 1 FROM docs WHERE id = ? AND hash = ?)",
                            docId, model ?? "", hash, Pack(Normalize(v)), docId, hash);
            if (n > 0) vecCache = null;
            return n > 0;
        }

        /// <summary>(doc id, cosine) best first, at least <paramref name="minSim"/>. Brute force: fine for tens of thousands of docs.</summary>
        public List<KeyValuePair<long, double>> Nearest(float[] query, string model, int limit, double minSim)
        {
            var res = new List<KeyValuePair<long, double>>();
            if (query == null) return res;
            var q = Normalize(query);
            if (vecCache == null)
            {
                var c = new Dictionary<long, float[]>();
                foreach (var r in db.Query("SELECT doc_id, v FROM vecs WHERE model=?", r => new KeyValuePair<long, string>(r.Int64(0), r.Text(1)), model ?? ""))
                {
                    var v = Unpack(r.Value); if (v != null) c[r.Key] = v;
                }
                vecCache = c;
            }
            foreach (var kv in vecCache)
            {
                double s = Cosine(q, kv.Value);
                if (s >= minSim) res.Add(new KeyValuePair<long, double>(kv.Key, s));
            }
            return res.OrderByDescending(x => x.Value).Take(limit).ToList();
        }

        // ---------------------------------------------------------------- helpers (public for tests)
        public static double Cosine(float[] a, float[] b)
        {
            if (a == null || b == null || a.Length != b.Length || a.Length == 0) return 0;
            double dot = 0, na = 0, nb = 0;
            for (int i = 0; i < a.Length; i++) { dot += a[i] * b[i]; na += a[i] * a[i]; nb += b[i] * b[i]; }
            return na == 0 || nb == 0 ? 0 : dot / (Math.Sqrt(na) * Math.Sqrt(nb));
        }

        public static float[] Normalize(float[] v)
        {
            double n = 0; foreach (var x in v) n += x * x;
            n = Math.Sqrt(n);
            if (n == 0) return (float[])v.Clone();
            var r = new float[v.Length];
            for (int i = 0; i < v.Length; i++) r[i] = (float)(v[i] / n);
            return r;
        }

        public static string Pack(float[] v)
        {
            var b = new byte[v.Length * 4];
            Buffer.BlockCopy(v, 0, b, 0, b.Length);
            return Convert.ToBase64String(b);
        }

        public static float[] Unpack(string s)
        {
            try
            {
                var b = Convert.FromBase64String(s ?? "");
                if (b.Length == 0 || b.Length % 4 != 0) return null;
                var v = new float[b.Length / 4];
                Buffer.BlockCopy(b, 0, v, 0, b.Length);
                return v;
            }
            catch { return null; }
        }

        public static string Hash(string s)
        {
            using (var sha = System.Security.Cryptography.SHA1.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(s ?? ""))).Replace("-", "").Substring(0, 16);
        }
    }

    // ====================================================================== the live part
    public sealed class SearchService : IDisposable
    {
        public const int Rrf_K = 60, MaxResults = 25, ListDepth = 50;
        public const int QueryEmbedTimeoutMs = 1500, BatchEmbedTimeoutMs = 10000, BatchSize = 32, MaxBatchesPerTick = 4;
        public const int TickSeconds = 60, SyncEverySeconds = 60, QuerySyncSeconds = 15, EmbedBackoffSeconds = 120;
        public const double MinSim = 0.5;      // nomic-embed-text, measured here: related ~0.55-0.6, unrelated ~0.33-0.46
        public const int MaxNoteChars = 300, EmbedChars = 1000;
        static readonly HashSet<string> EventKinds = new HashSet<string> { "commit", "branch", "claude", "shift", "meeting" };

        readonly string path;
        readonly Settings S;
        readonly Func<Journal> journal;
        readonly IEmbedder embedder;
        readonly MemoryRecall recall;
        readonly IWebSearchProvider web;
        readonly bool allowFts;
        readonly object gate = new object();
        SearchIndex index;
        Timer timer;
        int ticking;
        long lastSync, embedDownUntil = long.MinValue;   // lastSync 0 = never (now - MinValue would overflow)
        volatile bool disposed;

        public SearchService(string path, Settings settings, Func<Journal> journal, IEmbedder embedder, MemoryRecall recall = null,
                             IWebSearchProvider web = null, bool allowFts = true)
        {
            this.path = path; S = settings ?? new Settings(); this.journal = journal ?? (() => null);
            this.embedder = embedder; this.recall = recall; this.web = web ?? new NoWebSearch(); this.allowFts = allowFts;
        }

        public string FilePath { get { return path; } }
        public IWebSearchProvider Web { get { return web; } }

        /// <summary>True once /search has been used (search.db exists). Until then nothing at all is indexed.</summary>
        public bool Exists { get { lock (gate) return index != null || File.Exists(path); } }

        /// <summary>Starts the background indexer: every minute, if the index exists, sync + a few embedding batches (pool thread).</summary>
        public void Start()
        {
            if (timer != null) return;
            timer = new Timer(delegate { Tick(Journal.NowUnix()); }, null, TickSeconds * 1000, TickSeconds * 1000);
        }

        public void Dispose()
        {
            disposed = true;
            try { if (timer != null) timer.Dispose(); } catch { }
            lock (gate) { if (index != null) { index.Dispose(); index = null; } }
        }

        /// <summary>One background step (never throws, never overlaps itself).</summary>
        public void Tick(long nowUtc)
        {
            if (disposed || Interlocked.Exchange(ref ticking, 1) == 1) return;
            try
            {
                if (!Exists) return;
                lock (gate) { if (nowUtc - lastSync >= SyncEverySeconds) SyncLocked(nowUtc); }
                for (int i = 0; i < MaxBatchesPerTick && !disposed; i++)
                {
                    var t0 = DateTime.UtcNow;
                    if (EmbedPending(nowUtc, BatchSize) < BatchSize) break;
                    if ((DateTime.UtcNow - t0).TotalSeconds > 3) break;   // a slow PC: the rest waits for the next minute
                }
            }
            catch (Exception ex) { JournalService.Log("search: " + ex.GetType().Name + ": " + ex.Message); }
            finally { Interlocked.Exchange(ref ticking, 0); }
        }

        SearchIndex Index(bool create)
        {
            if (index == null && (create || File.Exists(path))) index = new SearchIndex(path, allowFts);
            return index;
        }

        // ---------------------------------------------------------------- what goes in
        /// <summary>Mirrors the journal into the index (incremental by content hash) and drops expired / private notes and files.</summary>
        public void Sync(long nowUtc) { lock (gate) SyncLocked(nowUtc); }

        void SyncLocked(long nowUtc)
        {
            var ix = Index(true);
            lastSync = nowUtc;
            int days = Math.Max(1, S.JournalRetentionDays);
            long from = nowUtc - days * 86400L;
            var j = journal();
            List<long[]> priv = new List<long[]>();
            var desired = new Dictionary<string, SearchDoc>(StringComparer.Ordinal);
            bool haveJournal = false;
            if (j != null)
            {
                try
                {
                    var spans = j.Spans(from, nowUtc + 1);
                    var events = j.Events(from, nowUtc + 1);
                    priv = JournalDigest.PrivateStretches(events, from, nowUtc);
                    foreach (var d in JournalDocs(spans, events, priv, S.SendWindowTitles, TimeZoneInfo.Local)) desired[d.Key] = d;
                    haveJournal = true;
                }
                catch (ObjectDisposedException) { }
            }
            long cutoff = from;
            ix.Transaction(delegate
            {
                if (haveJournal)
                {
                    // the index mirrors the journal: whatever /forget or the purge removed there goes here too
                    foreach (var kv in ix.Keys("span", "event"))
                    {
                        SearchDoc want;
                        if (!desired.TryGetValue(kv.Key, out want)) ix.Delete(kv.Value.Key);
                    }
                    foreach (var d in desired.Values) ix.Put(d);
                }
                foreach (var d in ix.All("note").Concat(ix.All("file")))
                    if (d.TsTo < cutoff || priv.Any(p => d.TsFrom < p[1] && d.TsTo >= p[0])) ix.Delete(d.Id);
            });
        }

        /// <summary>Journal rows → docs: spans grouped per local day + app + project (+ title when allowed), and the meaningful events.</summary>
        public static List<SearchDoc> JournalDocs(IEnumerable<JournalSpan> spans, IEnumerable<JournalEvent> events, List<long[]> priv, bool titles, TimeZoneInfo tz)
        {
            tz = tz ?? TimeZoneInfo.Local;
            priv = priv ?? new List<long[]>();
            Func<long, bool> inPriv = ts => priv.Any(p => ts >= p[0] && ts < p[1]);
            var docs = new List<SearchDoc>();
            var groups = new Dictionary<string, SearchDoc>(StringComparer.Ordinal);
            var secs = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var raw in spans ?? new JournalSpan[0])
            {
                if (raw == null || inPriv(raw.StartUtc)) continue;
                var s = Journal.ForAI(raw, titles);   // the window title stays out unless SendWindowTitles is on
                string app = s.App ?? "", project = s.Project ?? "", title = s.Title ?? "";
                if (app.Length == 0) continue;
                string day = TimeZoneInfo.ConvertTimeFromUtc(Journal.FromUnix(s.StartUtc), tz).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                string key = "span:" + day + ":" + SearchIndex.Hash(app + "\n" + project + "\n" + title);
                SearchDoc d;
                if (!groups.TryGetValue(key, out d))
                {
                    d = new SearchDoc { Key = key, Source = "span", TsFrom = s.StartUtc, TsTo = s.EndUtc, Title = app + (project.Length > 0 ? " · " + project : ""),
                                        Body = (title.Length > 0 ? title + "\n" : "") + "app " + app + (project.Length > 0 ? "\nproject " + project : "") };
                    groups[key] = d;
                }
                d.TsFrom = Math.Min(d.TsFrom, s.StartUtc); d.TsTo = Math.Max(d.TsTo, s.EndUtc);
                long n; secs.TryGetValue(key, out n); secs[key] = n + s.Seconds;
            }
            foreach (var kv in groups) { kv.Value.Info = ResumeBuilder.Duration(secs[kv.Key]); docs.Add(kv.Value); }
            foreach (var e in events ?? new JournalEvent[0])
            {
                if (e == null || !EventKinds.Contains(e.Kind ?? "") || inPriv(e.TsUtc)) continue;
                string p = e.Project ?? "", det = e.Detail ?? "", title, body;
                switch (e.Kind)
                {
                    case "commit": title = "Commit" + (p.Length > 0 ? " · " + p : ""); body = "git commit in " + (p.Length > 0 ? p : "a repo"); break;
                    case "branch": title = "Branch " + det + (p.Length > 0 ? " · " + p : ""); body = "switched " + (p.Length > 0 ? p : "a repo") + " to branch " + det; break;
                    case "claude": title = "Claude Code " + det + (p.Length > 0 ? " · " + p : ""); body = "Claude Code agent " + det + (p.Length > 0 ? " in " + p : ""); break;
                    case "shift": title = "Agent " + det + (p.Length > 0 ? " · " + p : ""); body = "agent shift " + det + (p.Length > 0 ? " in " + p : ""); break;
                    default: title = "Meeting" + (det.Length > 0 ? ": " + det : ""); body = "meeting " + det; break;
                }
                docs.Add(new SearchDoc { Key = "event:" + e.Id, Source = "event", TsFrom = e.TsUtc, TsTo = e.TsUtc, Title = title, Body = body });
            }
            return docs;
        }

        /// <summary>A "remember ..." note. Skipped while /private is on, before /search was first used, or when it looks like a secret.</summary>
        public bool AddNote(long tsUtc, string text)
        {
            string t = MemoryRecall.Short(text, MaxNoteChars);
            if (t.Length < 3 || JournalDigest.LooksSecret(t) || S.IsPrivateAt(tsUtc) || !Exists) return false;
            lock (gate)
            {
                var ix = Index(false); if (ix == null) return false;
                ix.Put(new SearchDoc { Key = "note:" + tsUtc + ":" + SearchIndex.Hash(t), Source = "note", TsFrom = tsUtc, TsTo = tsUtc, Title = t.Length > 80 ? t.Substring(0, 79) + "…" : t, Body = t });
                return true;
            }
        }

        /// <summary>A canvas doc you opened from a file or saved: path + text. Same rules as notes; the newest version replaces the old.</summary>
        public bool IndexFile(string filePath, string text, long tsUtc)
        {
            string full = CanvasLinks.LocalPath(filePath);
            if (full == null || S.IsPrivateAt(tsUtc) || !Exists) return false;
            lock (gate)
            {
                var ix = Index(false); if (ix == null) return false;
                ix.Put(new SearchDoc { Key = "file:" + full.ToLowerInvariant(), Source = "file", TsFrom = tsUtc, TsTo = tsUtc, Title = Path.GetFileName(full), Body = text ?? "", Link = full });
                return true;
            }
        }

        /// <summary>/forget: everything overlapping the range leaves search.db now (the next sync can't bring back what the journal lost).</summary>
        public int Forget(long fromUtc, long toUtc)
        {
            if (toUtc <= fromUtc) return 0;
            lock (gate)
            {
                var ix = Index(false);
                return ix == null ? 0 : ix.DeleteRange(fromUtc, toUtc);
            }
        }

        /// <summary>/search clear: deletes search.db. Nothing is indexed again until the next /search.</summary>
        public string Clear()
        {
            lock (gate)
            {
                if (index != null) { index.Dispose(); index = null; }
                lastSync = 0;
                bool had = false;
                foreach (var f in new[] { path, path + "-journal", path + "-wal", path + "-shm" })
                {
                    try { if (File.Exists(f)) { File.Delete(f); had = true; } }
                    catch (Exception ex) { return "Couldn't delete " + Path.GetFileName(f) + ": " + ex.Message; }
                }
                return had ? "Search index cleared (search.db deleted, with its notes and file copies; the journal itself is untouched). Nothing is indexed until you /search again."
                           : "There's no search index to clear.";
            }
        }

        /// <summary>/search reindex: journal docs and every vector are rebuilt; notes stay, file copies are re-read from disk.</summary>
        public int Reindex(long nowUtc)
        {
            lock (gate)
            {
                var ix = Index(true);
                ix.ResetDerived();
                foreach (var d in ix.All("file"))
                {
                    string full = CanvasLinks.LocalPath(d.Link);
                    if (full == null || !File.Exists(full)) { ix.Delete(d.Id); continue; }
                    try
                    {
                        if (new FileInfo(full).Length > CanvasDoc.MaxFileBytes) { ix.Delete(d.Id); continue; }
                        d.Body = File.ReadAllText(full, Encoding.UTF8);
                        ix.Put(d);
                    }
                    catch { }
                }
                SyncLocked(nowUtc);
                return (int)ix.Count();
            }
        }

        /// <summary>Embeds up to <paramref name="max"/> docs that have no vector yet (the network call runs outside the lock). Returns how many.</summary>
        public int EmbedPending(long nowUtc, int max)
        {
            if (embedder == null || nowUtc < embedDownUntil) return 0;
            List<SearchDoc> todo;
            lock (gate) { var ix = Index(false); if (ix == null) return 0; todo = ix.Unembedded(embedder.Model, max); }
            if (todo.Count == 0) return 0;
            var vecs = embedder.Embed(todo.Select(d => "search_document: " + EmbedText(d)).ToList(), BatchEmbedTimeoutMs);
            if (vecs == null || vecs.Count != todo.Count) { embedDownUntil = nowUtc + EmbedBackoffSeconds; return 0; }
            int n = 0;
            lock (gate)
            {
                var ix = Index(false); if (ix == null) return 0;   // cleared meanwhile
                ix.Transaction(delegate { for (int i = 0; i < todo.Count; i++) if (ix.PutVector(todo[i].Id, todo[i].Hash, embedder.Model, vecs[i])) n++; });
            }
            return n;
        }

        static string EmbedText(SearchDoc d)
        {
            string t = (d.Title ?? "") + "\n" + (d.Body ?? "");
            return t.Length > EmbedChars ? t.Substring(0, EmbedChars) : t;
        }

        public string Status()
        {
            lock (gate)
            {
                var ix = Index(false);
                if (ix == null) return "Search: no index yet. The first /search builds it (search.db in %LOCALAPPDATA%\\Milo) · web search: " + web.Name + ".";
                long total = ix.Count(), vec = embedder != null ? ix.VectorCount(embedder.Model) : 0;
                return "Search index: " + total + " items (journal " + (ix.Count("span") + ix.Count("event")) + ", notes " + ix.Count("note") + ", files " + ix.Count("file") + ") · " +
                       (ix.Fts ? "FTS5" : "LIKE (no FTS5 in this Windows SQLite)") + " · embeddings " + vec + "/" + total +
                       (embedder != null ? " (" + embedder.Model + " via Ollama)" : "") + " · web search: " + web.Name + ".";
            }
        }

        // ---------------------------------------------------------------- the query
        /// <summary>Hybrid search, no LLM: lexical + semantic (+ mem0, + a web provider if one is configured), fused with RRF.</summary>
        public SearchOutcome Search(string query, long nowUtc, int max = MaxResults)
        {
            var o = new SearchOutcome { Query = (query ?? "").Trim() };
            if (o.Query.Length == 0) return o;
            List<long> lexical; List<KeyValuePair<long, double>> semantic = new List<KeyValuePair<long, double>>();
            float[] qv = null;
            bool tried = false;
            if (embedder != null && nowUtc >= embedDownUntil)
            {
                tried = true;
                var r = embedder.Embed(new[] { "search_query: " + o.Query }, QueryEmbedTimeoutMs);
                if (r != null && r.Count == 1 && r[0] != null) qv = r[0];
                else embedDownUntil = nowUtc + EmbedBackoffSeconds;
            }
            var docs = new Dictionary<long, SearchDoc>();
            lock (gate)
            {
                var ix = Index(true);
                if (nowUtc - lastSync >= QuerySyncSeconds) SyncLocked(nowUtc);
                o.Fts = ix.Fts;
                lexical = ix.Lexical(o.Query, ListDepth);
                if (qv != null)
                {
                    o.Semantic = true;
                    semantic = ix.Nearest(qv, embedder.Model, ListDepth, MinSim);
                }
                foreach (var id in lexical.Concat(semantic.Select(s => s.Key)).Distinct()) { var d = ix.Get(id); if (d != null) docs[id] = d; }
                if (o.Semantic && ix.VectorCount(embedder.Model) < ix.Count()) o.Notes.Add("Embeddings are still being built (" + ix.VectorCount(embedder.Model) + " of " + ix.Count() + "), so meaning-based matches are partial for now.");
            }
            if (!o.Fts) o.Notes.Add("FTS5 isn't available in this Windows SQLite, so this is a simpler word match.");
            if (qv == null) o.Notes.Add(tried || embedder == null ? "Ollama isn't answering on 127.0.0.1:11434, so this is lexical only (no meaning-based matches)."
                                                                 : "Ollama didn't answer a moment ago, so this is lexical only for now.");

            // mem0, at query time only (local vector search through the same recall the cards use: short timeout, backs off)
            var mems = new List<MemoryHit>();
            if (recall != null && recall.Available) { try { mems = recall.Relevant(o.Query, 5); o.Memory = true; } catch { } }
            var webHits = new List<WebSearchResult>();
            if (web.Configured) { try { webHits = web.Search(o.Query, 10) ?? webHits; } catch { } }

            var lists = new List<IList<string>>
            {
                lexical.Select(id => "d" + id).ToList(),
                semantic.Select(s => "d" + s.Key).ToList(),
                mems.Select((m, i) => "m" + i).ToList(),
                webHits.Select((w, i) => "w" + i).ToList()
            };
            var fused = Fuse(lists, Rrf_K);
            var lexSet = new HashSet<long>(lexical); var semSet = new HashSet<long>(semantic.Select(s => s.Key));
            var toks = SearchIndex.Tokens(o.Query);
            foreach (var kv in fused)
            {
                SearchHit h = null;
                if (kv.Key[0] == 'd')
                {
                    long id = long.Parse(kv.Key.Substring(1), CultureInfo.InvariantCulture);
                    SearchDoc d; if (!docs.TryGetValue(id, out d)) continue;
                    // a span's body is its window title (only if titles are allowed) + "app …" / "project …" lines the title already shows
                    string snip = d.Source == "span" ? ((d.Body ?? "").StartsWith("app ") ? "" : (d.Body ?? "").Split('\n')[0])
                                : d.Source == "event" ? "" : Snippet(d.Body, toks);
                    h = new SearchHit { Source = Label(d.Source), TsUtc = d.TsFrom, Title = d.Title, Link = d.Link, Info = d.Info, Snippet = snip, Lexical = lexSet.Contains(id), Semantic = semSet.Contains(id) };
                }
                else if (kv.Key[0] == 'm')
                {
                    var m = mems[int.Parse(kv.Key.Substring(1), CultureInfo.InvariantCulture)];
                    h = new SearchHit { Source = "memory", Title = MemoryRecall.Short(m.Text, 80), Snippet = MemoryRecall.Short(m.Text, 240), Semantic = true };
                }
                else
                {
                    var w = webHits[int.Parse(kv.Key.Substring(1), CultureInfo.InvariantCulture)];
                    h = new SearchHit { Source = web.Name, Title = w.Title, Snippet = w.Snippet, Link = w.Url };
                }
                h.Score = kv.Value;
                o.Hits.Add(h);
            }
            // equal fused scores: the newer one first
            var ordered = o.Hits.OrderByDescending(h => h.Score).ThenByDescending(h => h.TsUtc).Take(max).ToList();
            o.Hits.Clear(); o.Hits.AddRange(ordered);
            return o;
        }

        static string Label(string source) { return source == "span" || source == "event" ? "journal" : source; }

        /// <summary>Reciprocal rank fusion: score(item) = Σ over lists of 1 / (k + rank), rank from 1. Best first; ties keep first-seen order.</summary>
        public static List<KeyValuePair<string, double>> Fuse(IList<IList<string>> rankings, int k = Rrf_K)
        {
            var score = new Dictionary<string, double>(StringComparer.Ordinal);
            var order = new List<string>();
            foreach (var list in rankings ?? new List<IList<string>>())
            {
                if (list == null) continue;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < list.Count; i++)
                {
                    string key = list[i];
                    if (key == null || !seen.Add(key)) continue;
                    double s; if (!score.TryGetValue(key, out s)) order.Add(key);
                    score[key] = s + 1.0 / (k + i + 1);
                }
            }
            return order.Select((key, i) => new { key, i }).OrderByDescending(x => score[x.key]).ThenBy(x => x.i)
                        .Select(x => new KeyValuePair<string, double>(x.key, score[x.key])).ToList();
        }

        /// <summary>~200 characters around the first query word (or the start), whitespace collapsed.</summary>
        public static string Snippet(string body, IList<string> tokens, int width = 200)
        {
            string t = Regex.Replace(body ?? "", @"\s+", " ").Trim();
            if (t.Length <= width) return t;
            int at = -1;
            foreach (var tok in tokens ?? new string[0]) { int i = t.IndexOf(tok, StringComparison.OrdinalIgnoreCase); if (i >= 0 && (at < 0 || i < at)) at = i; }
            int start = at < 0 ? 0 : Math.Max(0, at - width / 3);
            int len = Math.Min(width, t.Length - start);
            return (start > 0 ? "…" : "") + t.Substring(start, len).Trim() + (start + len < t.Length ? "…" : "");
        }
    }

    // ====================================================================== showing results
    public static class SearchView
    {
        public static string When(long tsUtc)
        {
            return tsUtc <= 0 ? "" : Journal.FromUnix(tsUtc).ToLocalTime().ToString("ddd d MMM HH:mm", CultureInfo.InvariantCulture);
        }

        static string Mode(SearchOutcome o)
        {
            var parts = new List<string> { o.Fts ? "words" : "simple word match" };
            if (o.Semantic) parts.Add("meaning (Ollama)");
            if (o.Memory) parts.Add("memory");
            return string.Join(" + ", parts.ToArray());
        }

        static string Detail(SearchHit h)
        {
            var bits = new List<string>();
            string w = When(h.TsUtc); if (w.Length > 0) bits.Add(w);
            if (!string.IsNullOrEmpty(h.Info)) bits.Add(h.Info);
            string head = string.Join(" · ", bits.ToArray());
            string snip = h.Snippet ?? "";
            if (snip == h.Title) snip = "";
            return head.Length == 0 ? snip : snip.Length == 0 ? head : head + " — " + snip;
        }

        /// <summary>The canvas doc: "Search: q", one summary line (+ the one-line notes), and one result row per hit. Milo-made, so read-only.</summary>
        public static CanvasDoc ToCanvas(SearchOutcome o)
        {
            var sb = new StringBuilder();
            sb.Append(o.Hits.Count == 0 ? "No results for **" : "**" + o.Hits.Count + (o.Hits.Count == 1 ? " result** for **" : " results** for **"))
              .Append(CanvasMarkdown.EscapeInline(o.Query)).Append("** · ").Append(Mode(o)).Append(" · no AI call\n");
            foreach (var n in o.Notes) sb.Append("\n> ").Append(CanvasMarkdown.EscapeInline(n)).Append('\n');
            var doc = CanvasDoc.FromText(sb.ToString(), "Search: " + o.Query, null);   // author null = Milo made it: opens to read
            foreach (var h in o.Hits)
                doc.Items.Add(new CanvasItem { Title = h.Title, Snippet = Detail(h), Link = h.Link, Source = h.Source });
            return doc;
        }

        /// <summary>Plain text for Terminal Milo.</summary>
        public static string ToText(SearchOutcome o)
        {
            var sb = new StringBuilder();
            sb.Append("Search \"").Append(o.Query).Append("\": ").Append(o.Hits.Count == 0 ? "no results" : o.Hits.Count + (o.Hits.Count == 1 ? " result" : " results"))
              .Append(" (").Append(Mode(o)).Append(", no AI call)");
            foreach (var n in o.Notes) sb.Append("\nNote: ").Append(n);
            int i = 0;
            foreach (var h in o.Hits)
            {
                sb.Append('\n').Append(++i).Append(". [").Append(h.Source).Append("] ").Append(h.Title);
                string d = Detail(h); if (d.Length > 0) sb.Append("\n   ").Append(d);
                if (!string.IsNullOrEmpty(h.Link)) sb.Append("\n   ").Append(h.Link);
            }
            return sb.ToString();
        }
    }

    // ====================================================================== /search
    public static class SearchCommands
    {
        public const string Usage = "/search <words>  ·  /search status | reindex | clear";

        public static string Run(string args, CommandContext ctx)
        {
            var svc = ctx.Search;
            if (svc == null) return "Search answers through the running Milo (the Ctrl+M bar, or milo search while Milo runs).";
            string a = (args ?? "").Trim(), low = a.ToLowerInvariant();
            if (a.Length == 0) return "Search what? " + Usage + ". It looks through your journal, \"remember\" notes, canvas files and memory, on this PC, with no AI call.";
            if (low == "status") return svc.Status();
            if (low == "clear") return svc.Clear();
            long now = ctx.NowUtc;
            if (low == "reindex")
                return Later(ctx, delegate
                {
                    int n = svc.Reindex(now);
                    return "Search index rebuilt: " + n + " items. Embeddings fill in over the next minutes while Ollama runs.";
                });
            string q = a.Length > 1 && ((a[0] == '"' && a[a.Length - 1] == '"') || (a[0] == '\'' && a[a.Length - 1] == '\'')) ? a.Substring(1, a.Length - 2).Trim() : a;
            if (q.Length > 300) q = q.Substring(0, 300);
            if (SearchIndex.Tokens(q).Count == 0) return "Give me a word or two to look for.";
            var show = ctx.ShowCanvas;
            return Later(ctx, delegate
            {
                var o = svc.Search(q, now);
                if (show == null) return SearchView.ToText(o);
                show(SearchView.ToCanvas(o));
                string line = o.Hits.Count == 0 ? "Nothing found for \"" + q + "\"." : o.Hits.Count + (o.Hits.Count == 1 ? " result" : " results") + " for \"" + q + "\" on the canvas.";
                return line + (o.Semantic ? "" : " (Lexical only: Ollama isn't answering.)");
            });
        }

        // the bar: off the UI thread, reply later; elsewhere (tests, the terminal's bridge thread): right here
        static string Later(CommandContext ctx, Func<string> work)
        {
            if (ctx.Background != null) { ctx.Background(work); return null; }
            return work();
        }
    }
}
