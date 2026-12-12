// SearchTests.cs — /search (Search.cs) with no network: FTS5 indexing and queries, the LIKE fallback when FTS5 is missing
// (simulated), cosine and reciprocal rank fusion, /private and /forget exclusion (and the purge), window titles only when
// allowed, Ollama down → lexical only (a fake embedder), lazy embeddings, the web-provider interface default, the canvas doc
// and the /search command. Every index and journal lives under %TEMP%; nothing touches the real search.db or journal.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Milo.Tests
{
    /// <summary>A tiny "meaning" model: each word maps to a concept axis, so car and automobile land on the same one.</summary>
    sealed class FakeEmbedder : IEmbedder
    {
        public bool Down;
        public int Calls;
        static readonly Dictionary<string, int> Axis = new Dictionary<string, int>
        {
            { "car", 0 }, { "automobile", 0 }, { "vehicle", 0 }, { "garage", 0 },
            { "invoice", 1 }, { "bill", 1 }, { "payment", 1 },
            { "milo", 2 }, { "pet", 2 },
            { "dentist", 3 }, { "teeth", 3 },
        };
        public string Model { get { return "fake-embed"; } }
        public List<float[]> Embed(IList<string> texts, int timeoutMs)
        {
            Calls++;
            if (Down) return null;
            return texts.Select(t =>
            {
                var v = new float[6]; v[5] = 0.05f;   // a little shared noise so nothing is all zeros
                foreach (var w in SearchIndex.Tokens(t.Replace("search_query", " ").Replace("search_document", " ")))
                {
                    int a; if (Axis.TryGetValue(w, out a)) v[a] += 1;
                }
                return v;
            }).ToList();
        }
    }

    sealed class FakeWeb : IWebSearchProvider
    {
        public string Name { get { return "testweb"; } }
        public bool Configured { get { return true; } }
        public List<WebSearchResult> Search(string query, int max)
        {
            return new List<WebSearchResult> { new WebSearchResult { Title = "Web page about " + query, Snippet = "from the web", Url = "https://example.org/x" } };
        }
    }

    static class SearchTests
    {
        static readonly long T = Journal.NowUnix();

        static string TempDir()
        {
            string d = Path.Combine(Path.GetTempPath(), "milo-search-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(d);
            return d;
        }

        sealed class Rig : IDisposable
        {
            public string Dir;
            public Journal J;
            public Settings S = new Settings();
            public SearchService Svc;
            public FakeEmbedder Emb = new FakeEmbedder();
            public Rig(bool fts = true, IWebSearchProvider web = null, MemoryRecall recall = null, bool embedder = true)
            {
                Dir = TempDir();
                J = new Journal(Path.Combine(Dir, "journal.db"));
                Svc = new SearchService(Path.Combine(Dir, "search.db"), S, () => J, embedder ? Emb : null, recall, web, fts);
            }
            public CommandContext Ctx(Action<CanvasDoc> show = null)
            {
                return new CommandContext { Settings = S, Save = delegate { }, NowLocal = Journal.FromUnix(T).ToLocalTime(), Search = Svc, ShowCanvas = show,
                                            Recorder = new JournalRecorder(J, S.JournalExclude, t => S.JournalPausedAt(t)) };
            }
            public void Dispose()
            {
                try { Svc.Dispose(); } catch { }
                try { J.Dispose(); } catch { }
                try { Directory.Delete(Dir, true); } catch { }
            }
        }

        static List<string> Titles(SearchOutcome o) { return o.Hits.Select(h => h.Title).ToList(); }

        // ------------------------------------------------------------------ lexical
        [Test]
        static void Index_Fts_IndexesAndRanks_TitleAndMoreWordsFirst()
        {
            string dir = TempDir();
            try
            {
                using (var ix = new SearchIndex(Path.Combine(dir, "s.db")))
                {
                    ix.Put(new SearchDoc { Key = "a", Source = "note", TsFrom = T, TsTo = T, Title = "Groceries", Body = "buy milk and bread" });
                    ix.Put(new SearchDoc { Key = "b", Source = "note", TsFrom = T, TsTo = T, Title = "Quarterly invoice", Body = "send the invoice to the client" });
                    ix.Put(new SearchDoc { Key = "c", Source = "note", TsFrom = T, TsTo = T, Title = "Misc", Body = "client called about something" });
                    var ids = ix.Lexical("invoice client", 10);
                    Assert.Equal(2, ids.Count, "two docs mention a word (FTS=" + ix.Fts + ")");
                    Assert.Equal("Quarterly invoice", ix.Get(ids[0]).Title, "both words + title beats one word");
                    Assert.Equal(1, ix.Lexical("invo", 10).Count, "prefix match");
                    Assert.Equal(0, ix.Lexical("\" OR * NEAR(", 10).Count, "FTS syntax in the query is never passed through");
                    // same key, same text: updated in place (id kept); changed text: replaced
                    long id = ix.Lexical("milk", 1)[0];
                    Assert.Equal(id, ix.Put(new SearchDoc { Key = "a", Source = "note", TsFrom = T, TsTo = T + 60, Title = "Groceries", Body = "buy milk and bread" }), "same text keeps its id");
                    ix.Put(new SearchDoc { Key = "a", Source = "note", TsFrom = T, TsTo = T, Title = "Groceries", Body = "buy eggs" });
                    Assert.Equal(0, ix.Lexical("milk", 10).Count, "old text is gone from the index");
                    Assert.Equal(1, ix.Lexical("eggs", 10).Count, "new text is found");
                    Assert.Equal(3L, ix.Count(), "still three docs");
                }
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        [Test]
        static void Index_FtsIsAvailable_InWindowsSqlite()
        {
            // documents the runtime fact the fallback exists for: winsqlite3 on this machine has FTS5
            string dir = TempDir();
            try { using (var ix = new SearchIndex(Path.Combine(dir, "s.db"))) Assert.True(ix.Fts, "winsqlite3 " + SqliteDb.Version + " has FTS5"); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        [Test]
        static void NoFts_FallsBackToLike_AndSaysSo()
        {
            using (var r = new Rig(fts: false))
            {
                r.J.InsertSpan(T - 600, T - 300, "Code", "x", "milo");
                r.J.InsertSpan(T - 900, T - 700, "WINWORD", "x", "thesis_100%");
                var o = r.Svc.Search("milo", T);
                Assert.False(o.Fts, "FTS5 off");
                Assert.True(o.Notes.Any(n => n.Contains("FTS5 isn't available")), "one line says so");
                Assert.True(Titles(o).Contains("Code · milo"), "LIKE finds it: " + string.Join("|", Titles(o).ToArray()));
                Assert.Equal(0, r.Svc.Search("100_", T).Hits.Count(h => !h.Semantic), "LIKE wildcards in the query are escaped");
                Assert.True(r.Svc.Search("100%", T).Hits.Count > 0, "a literal % still matches");
            }
        }

        // ------------------------------------------------------------------ ranking
        [Test]
        static void Cosine_AndRrf()
        {
            Assert.True(Math.Abs(SearchIndex.Cosine(new float[] { 1, 2, 3 }, new float[] { 2, 4, 6 }) - 1) < 1e-6, "parallel = 1");
            Assert.True(Math.Abs(SearchIndex.Cosine(new float[] { 1, 0 }, new float[] { 0, 1 })) < 1e-9, "orthogonal = 0");
            Assert.Equal(0.0, SearchIndex.Cosine(new float[] { 1, 0 }, new float[] { 1, 0, 0 }), "different sizes = 0");
            var v = SearchIndex.Unpack(SearchIndex.Pack(new float[] { 0.5f, -1.25f }));
            Assert.True(v.Length == 2 && v[0] == 0.5f && v[1] == -1.25f, "pack round-trips");

            var fused = SearchService.Fuse(new List<IList<string>> { new[] { "a", "b", "c" }, new[] { "c", "d" } }, 60);
            Assert.Equal("c", fused[0].Key, "in both lists beats first in one list");
            Assert.Equal("a", fused[1].Key, "then the best single rank");
            Assert.True(Math.Abs(fused[0].Value - (1.0 / 63 + 1.0 / 61)) < 1e-12, "1/(k+rank) summed");
            Assert.Equal(4, fused.Count, "each item once");
        }

        [Test]
        static void Hybrid_SemanticFindsMeaning_AndBothListsRankFirst()
        {
            using (var r = new Rig())
            {
                r.Svc.Sync(T);
                r.Svc.AddNote(T - 100, "Book the car in at the garage on Friday");
                r.Svc.AddNote(T - 90, "Automobile insurance renewal is due");
                r.Svc.AddNote(T - 80, "Dentist appointment next week");
                Assert.Equal(3, r.Svc.EmbedPending(T, 32), "embedded lazily, in a batch");
                Assert.Equal(0, r.Svc.EmbedPending(T, 32), "nothing left");
                var o = r.Svc.Search("vehicle", T);
                Assert.True(o.Semantic, "semantic on");
                Assert.Equal(2, o.Hits.Count, "both car notes by meaning, not the dentist: " + string.Join("|", Titles(o).ToArray()));
                var o2 = r.Svc.Search("automobile", T);
                Assert.True(o2.Hits[0].Title.StartsWith("Automobile") && o2.Hits[0].Lexical && o2.Hits[0].Semantic, "the word + meaning match ranks first");
                Assert.True(o2.Hits.Any(h => h.Title.Contains("garage") && !h.Lexical && h.Semantic), "the meaning-only match is there too");
            }
        }

        [Test]
        static void OllamaDown_LexicalOnly_WithOneLine_AndBacksOff()
        {
            using (var r = new Rig())
            {
                r.Emb.Down = true;
                r.J.InsertSpan(T - 600, T - 300, "Code", "x", "milo");
                var o = r.Svc.Search("milo", T);
                Assert.False(o.Semantic, "no semantic");
                Assert.Equal(1, o.Notes.Count(n => n.Contains("lexical only")), "says so in one line");
                Assert.True(Titles(o).Contains("Code · milo"), "lexical still answers");
                int calls = r.Emb.Calls;
                Assert.Equal(0, r.Svc.EmbedPending(T + 1, 32), "batches wait while Ollama is down");
                r.Svc.Search("milo", T + 2);
                Assert.Equal(calls, r.Emb.Calls, "no new calls during the back-off");
                r.Emb.Down = false;
                Assert.True(r.Svc.EmbedPending(T + SearchService.EmbedBackoffSeconds + 1, 32) > 0, "comes back after the back-off");
            }
        }

        [Test]
        static void NoEmbedder_StillSearches()
        {
            using (var r = new Rig(embedder: false))
            {
                r.J.InsertSpan(T - 600, T - 300, "Code", "x", "milo");
                var o = r.Svc.Search("milo", T);
                Assert.True(o.Hits.Count == 1 && !o.Semantic, "lexical only");
            }
        }

        // ------------------------------------------------------------------ privacy
        [Test]
        static void WindowTitles_OnlyWhenAllowed()
        {
            using (var r = new Rig())
            {
                r.J.InsertSpan(T - 600, T - 300, "WINWORD", "salary-review.docx - Word", null);
                Assert.Equal(0, r.Svc.Search("salary", T).Hits.Count, "title not indexed by default");
                Assert.True(r.Svc.Search("winword", T + 100).Hits.Count == 1, "the app is");
                string raw;
                using (var fs = new FileStream(r.Svc.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var rd = new StreamReader(fs, System.Text.Encoding.GetEncoding(28591))) raw = rd.ReadToEnd();
                Assert.False(raw.Contains("salary"), "not even in the file");
                r.S.SendWindowTitles = true;
                var o = r.Svc.Search("salary", T + 200);
                Assert.Equal(1, o.Hits.Count, "indexed once allowed");
                Assert.Equal("salary-review.docx - Word", o.Hits[0].Snippet, "the title is the snippet");
                r.S.SendWindowTitles = false;
                Assert.Equal(0, r.Svc.Search("salary", T + 300).Hits.Count, "gone again when switched off");
            }
        }

        [Test]
        static void Private_NothingIndexed_AndStretchesPurged()
        {
            using (var r = new Rig())
            {
                r.Svc.Sync(T - 7200);   // the index exists (the user has searched before)
                r.J.RecordEvent(new JournalEvent("private_on", T - 3600, null, null));
                r.J.RecordEvent(new JournalEvent("commit", T - 3000, "secretrepo", null));   // can't happen via the recorder; defence in depth
                r.J.RecordEvent(new JournalEvent("private_off", T - 1800, null, null));
                r.J.RecordEvent(new JournalEvent("commit", T - 600, "openrepo", null));
                var docs = SearchService.JournalDocs(r.J.Spans(0, T + 1), r.J.Events(0, T + 1), JournalDigest.PrivateStretches(r.J.Events(0, T + 1), 0, T), false, TimeZoneInfo.Local);
                Assert.False(docs.Any(d => d.Title.Contains("secretrepo")), "an event inside /private is never a doc");
                Assert.False(docs.Any(d => d.Body.Contains("private")), "private markers aren't docs");

                // a note made while /private is on is refused
                r.S.JournalPrivate = true; r.S.JournalPrivateUntilUtc = 0;
                Assert.False(r.Svc.AddNote(T - 10, "Plan the surprise party"), "refused during /private");
                Assert.False(r.Svc.IndexFile(Path.Combine(r.Dir, "x.md"), "party plans", T - 10), "files too");
                r.S.JournalPrivate = false;
                Assert.Equal(0, r.Svc.Search("party", T).Hits.Count, "nothing to find");
                Assert.Equal(0, r.Svc.Search("secretrepo", T + 20).Hits.Count, "nothing from the stretch");
                Assert.Equal(1, r.Svc.Search("openrepo", T + 40).Hits.Count, "outside it is found");

                // anything stamped inside a stretch is purged at sync, whatever its source
                Assert.True(r.Svc.AddNote(T - 2500, "Stamped inside the stretch"), "added (not private now)");
                r.Svc.Sync(T + 60);
                Assert.Equal(0, r.Svc.Search("stretch", T + 61).Hits.Count, "purged at sync");
            }
        }

        [Test]
        static void NothingIndexed_BeforeFirstSearch()
        {
            using (var r = new Rig())
            {
                Assert.False(r.Svc.Exists, "no search.db yet");
                Assert.False(r.Svc.AddNote(T, "Remember the milk"), "notes wait for the first /search");
                r.Svc.Tick(T);
                Assert.False(File.Exists(r.Svc.FilePath), "the background tick doesn't create it either");
            }
        }

        [Test]
        static void Forget_RemovesRangeFromSearchDb_ViaCommand_AndJournalMirror()
        {
            using (var r = new Rig())
            {
                r.J.InsertSpan(T - 600, T - 120, "Code", "x", "secretproj");
                r.J.InsertSpan(T - 7200, T - 6000, "Code", "y", "milo");
                r.J.RecordEvent(new JournalEvent("commit", T - 300, "secretproj", null));
                r.Svc.Sync(T);
                r.Svc.AddNote(T - 200, "Secretproj launch date is the 3rd");
                r.Svc.AddNote(T - 7000, "Milo ideas: a hat");
                Assert.True(r.Svc.Search("secretproj", T).Hits.Count >= 3, "found before");

                var ctx = r.Ctx();
                string reply = Commands.Run("/forget 15m", ctx);
                Assert.True(reply.StartsWith("Forgot"), reply);
                Assert.Equal(0, r.Svc.Search("secretproj", T + 1).Hits.Count, "gone right after /forget (search.db too)");
                Assert.Equal(2, r.Svc.Search("milo", T + 2).Hits.Count, "outside the range stays");

                // the journal losing rows any other way (purge, an older Milo's /forget) is mirrored at the next sync
                r.J.Forget(T - 7200, T - 5000);
                r.Svc.Sync(T + 100);
                Assert.Equal(1, r.Svc.Search("milo", T + 101).Hits.Count, "the span is gone, the note (in the range) went with Forget only via search");
            }
        }

        [Test]
        static void Retention_PurgesOldNotesAndFiles()
        {
            using (var r = new Rig())
            {
                r.S.JournalRetentionDays = 30;
                r.Svc.Sync(T);
                r.Svc.AddNote(T - 31 * 86400L, "Ancient note about llamas");
                r.Svc.AddNote(T - 86400L, "Recent note about llamas");
                r.Svc.Sync(T + 10);
                var o = r.Svc.Search("llamas", T + 11);
                Assert.Equal(1, o.Hits.Count, "older than 30 days is gone");
                Assert.True(o.Hits[0].Title.StartsWith("Recent"), o.Hits[0].Title);
            }
        }

        [Test]
        static void ForgottenDoc_NeverGetsAVector()
        {
            using (var r = new Rig())
            {
                r.Svc.Sync(T);
                r.Svc.AddNote(T - 50, "Car service booked");
                r.Svc.Forget(T - 60, T);
                Assert.Equal(0, r.Svc.EmbedPending(T, 32), "nothing to embed");
                Assert.Equal(0, r.Emb.Calls, "no embedding call for a forgotten note");
            }
        }

        // ------------------------------------------------------------------ files, commands, canvas
        [Test]
        static void Files_IndexedWithPath_AndOpenThroughSafeLinks()
        {
            using (var r = new Rig())
            {
                r.Svc.Sync(T);
                string f = Path.Combine(r.Dir, "plan.md");
                File.WriteAllText(f, "# Plan\n\nMove the server to the basement on Tuesday.");
                Assert.True(r.Svc.IndexFile(f, File.ReadAllText(f), T - 5), "indexed");
                Assert.True(r.Svc.IndexFile(f, "# Plan\n\nMove it to the attic instead.", T - 1), "re-indexed on save");
                Assert.Equal(0, r.Svc.Search("basement", T).Hits.Count, "the saved version replaced the old text");
                var o = r.Svc.Search("attic", T + 1);
                Assert.Equal(1, o.Hits.Count, "found");
                Assert.True(o.Hits[0].Source == "file" && o.Hits[0].Link == Path.GetFullPath(f), "source file + full path");
                var doc = SearchView.ToCanvas(o);
                var res = doc.Results();
                Assert.True(res[0].Target != null && res[0].Target.Kind == CanvasTargetKind.File, "clickable through CanvasLinks");
                Assert.False(r.Svc.IndexFile(@"\\server\share\x.md", "net", T), "never a network share");
            }
        }

        [Test]
        static void CanvasDoc_FromOutcome()
        {
            var o = new SearchOutcome { Query = "milo *bold*", Fts = true, Semantic = false };
            o.Notes.Add("Ollama isn't answering on 127.0.0.1:11434, so this is lexical only (no meaning-based matches).");
            o.Hits.Add(new SearchHit { Source = "journal", TsUtc = T, Title = "Code · milo", Info = "1h 5m", Snippet = "" });
            o.Hits.Add(new SearchHit { Source = "note", TsUtc = T, Title = "A note", Snippet = "the whole note text" });
            o.Hits.Add(new SearchHit { Source = "web", Title = "Page", Snippet = "s", Link = "javascript:alert(1)" });
            var d = SearchView.ToCanvas(o);
            Assert.Equal("Search: milo *bold*", d.Title, "title");
            Assert.True(d.Author == null, "Milo made it: opens read-only");
            Assert.True(d.Markdown.Contains("**3 results** for **milo \\*bold\\***") && d.Markdown.Contains("no AI call"), d.Markdown);
            Assert.True(d.Markdown.Contains("lexical only"), "the note line");
            Assert.Equal(3, d.Items.Count, "one row per hit");
            Assert.Equal("journal", d.Items[0].Source, "source label");
            Assert.True(d.Items[0].Snippet.Contains("1h 5m") && d.Items[0].Snippet.Contains(SearchView.When(T)), "time + info: " + d.Items[0].Snippet);
            Assert.True(d.Results()[0].Target == null, "a journal row just shows its details");
            Assert.True(d.Results()[2].Target == null, "an unsafe link never opens");
            string text = SearchView.ToText(o);
            Assert.True(text.StartsWith("Search \"milo *bold*\": 3 results") && text.Contains("1. [journal] Code · milo"), text);
        }

        [Test]
        static void Command_Search_ShowsCanvas_StatusClearReindex()
        {
            using (var r = new Rig())
            {
                r.J.InsertSpan(T - 600, T - 300, "Code", "x", "milo");
                CanvasDoc shown = null;
                var ctx = r.Ctx(d => shown = d);
                string reply = Commands.Run("/search \"milo\"", ctx);
                Assert.True(reply.Contains("1 result") && reply.Contains("on the canvas"), reply);
                Assert.True(shown != null && shown.Title == "Search: milo" && shown.Items.Count == 1, "the canvas got the doc");

                string text = Commands.Run("/search milo", r.Ctx(null));
                Assert.True(text.StartsWith("Search \"milo\""), "no canvas here: plain text: " + text);

                Assert.True(Commands.Run("/search status", ctx).Contains("Search index: 1 items"), Commands.Run("/search status", ctx));
                Assert.True(Commands.Run("/search reindex", ctx).StartsWith("Search index rebuilt: 1 items"), "reindex");
                Assert.True(Commands.Run("/search", ctx).StartsWith("Search what?"), "usage");
                Assert.True(Commands.Run("/search ?!", ctx).StartsWith("Give me a word"), "no words");
                Assert.True(Commands.Run("/search clear", ctx).StartsWith("Search index cleared"), "clear");
                Assert.False(File.Exists(r.Svc.FilePath), "search.db is gone");
                Assert.False(r.Svc.Exists, "and nothing is indexed until the next /search");
                Assert.True(Commands.Run("/search", new CommandContext { NowLocal = DateTime.Now }).StartsWith("Search answers through the running Milo"), "no service here");
            }
        }

        [Test]
        static void Command_Search_RunsInBackground_InTheBar()
        {
            using (var r = new Rig())
            {
                Func<string> later = null;
                var ctx = r.Ctx(d => { });
                ctx.Background = w => later = w;
                Assert.True(Commands.Run("/search milo", ctx) == null, "the bar replies later");
                Assert.True(later != null && later().StartsWith("Nothing found"), "the work runs off the UI thread");
            }
        }

        [Test]
        static void Cli_Search_OnlyQueriesThroughLiveMilo()
        {
            using (var r = new Rig())
            {
                r.J.InsertSpan(T - 600, T - 300, "Code", "x", "milo");
                var live = new CliContext { Cmd = r.Ctx(null), Live = true };
                Assert.True(CliCommands.IsKnown("search milo"), "known");
                Assert.True(CliCommands.Run("search milo", live).StartsWith("Search \"milo\": 1 result"), CliCommands.Run("search milo", live));
                Assert.True(CliCommands.Run("search clear", live).Contains("Ctrl+M bar"), "no clear from the terminal");
                Assert.True(File.Exists(r.Svc.FilePath), "still there");
                var offline = new CliContext { Cmd = new CommandContext { NowLocal = DateTime.Now }, Live = false, OfflineReason = "Milo isn't running" };
                Assert.True(CliCommands.Run("search milo", offline).StartsWith("Search answers through the running Milo"), "offline");
            }
        }

        // ------------------------------------------------------------------ memory and web
        [Test]
        static void Memory_Joins_TheFusion()
        {
            var store = new FakeMemoryStore().With("m1", "Anu prefers dark roast coffee");
            using (var r = new Rig(recall: new MemoryRecall(store)))
            {
                var o = r.Svc.Search("coffee", T);
                Assert.True(o.Memory && o.Hits.Count == 1 && o.Hits[0].Source == "memory", "a mem0 hit");
                Assert.True(store.Timeouts.All(t => t <= MemoryRecall.TimeoutMs), "short timeout");
            }
        }

        [Test]
        static void WebProvider_DefaultIsNone_AndAProviderPlugsIn()
        {
            IWebSearchProvider none = new NoWebSearch();
            Assert.Equal("none configured", none.Name, "name");
            Assert.False(none.Configured, "not configured");
            Assert.Equal(0, none.Search("anything", 10).Count, "no results, no calls");
            using (var r = new Rig())
            {
                Assert.True(r.Svc.Web is NoWebSearch, "the default");
                Assert.True(r.Svc.Status().Contains("web search: none configured"), r.Svc.Status());
            }
            using (var r = new Rig(web: new FakeWeb()))
            {
                var o = r.Svc.Search("llamas", T);
                Assert.True(o.Hits.Count == 1 && o.Hits[0].Source == "testweb" && o.Hits[0].Link == "https://example.org/x", "a configured provider's results join, labelled");
            }
        }
    }
}
