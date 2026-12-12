// CanvasTests.cs — the canvas's pure parts (Canvas.cs): markdown → blocks, inline spans, markdown round trips (tables and
// comments included), which links may open (schemes, shares, executables), size caps, the result-list model, the editing
// operations, the HTML export, and that /canvas only works where the Ctrl+M bar wires it (never Terminal or Pocket Milo).
// Files live in a temp folder; no window is opened and nothing outside it is touched.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Milo.Tests
{
    static class CanvasTests
    {
        static string TempDir() { string d = Path.Combine(Path.GetTempPath(), "milo-canvas-test-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }
        static void Delete(string dir) { try { Directory.Delete(dir, true); } catch { } }

        static readonly byte[] Png = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13 };

        static string Kinds(List<CanvasBlock> bs) { return string.Join(",", bs.Select(b => b.Kind.ToString()).ToArray()); }

        // ------------------------------------------------------------------ blocks
        [Test]
        static void Parse_BlockKinds_LevelsNumbersAndCode()
        {
            var md = "# Title\n\nSome *text*\nwrapped here.\n\n- one\n  - nested\n- two\n\n3. three\n4. four\n\n> quoted\n> more\n\n```cs\nvar x = 1;\n\n# not a heading\n```\n\n---\n\n## Sub ##";
            var b = CanvasMarkdown.Parse(md);
            Assert.Equal("Heading,Paragraph,Bullet,Bullet,Bullet,Numbered,Numbered,Quote,Code,Rule,Heading", Kinds(b), "kinds");
            Assert.Equal(1, b[0].Level, "h1");
            Assert.Equal("Some text wrapped here.", b[1].PlainText, "paragraph lines join with a space");
            Assert.Equal(1, b[3].Level, "nested bullet");
            Assert.Equal(3, b[5].Number, "numbering kept");
            Assert.Equal("quoted more", b[7].PlainText, "quote lines join");
            Assert.Equal("var x = 1;\n\n# not a heading", b[8].Raw, "code is verbatim");
            Assert.Equal("cs", b[8].Lang, "fence info");
            Assert.Equal("Sub", b[10].PlainText, "closing #s dropped");
            Assert.Equal(2, b[10].Level, "h2");
            Assert.True(b.Select(x => x.Id).Distinct().Count() == b.Count, "ids are unique");
        }

        [Test]
        static void Parse_HardBreaks_EmptyAndOdd_NeverThrows()
        {
            var b = CanvasMarkdown.Parse("line one\\\nline two  \nline three");
            Assert.Equal("line one\nline two\nline three", b[0].PlainText, "backslash and two-space hard breaks");
            Assert.Equal(0, CanvasMarkdown.Parse("").Count, "empty");
            Assert.Equal(0, CanvasMarkdown.Parse(null).Count, "null");
            Assert.Equal("Paragraph", Kinds(CanvasMarkdown.Parse("#hashtag")), "#word isn't a heading");
            CanvasMarkdown.Parse("```\nnever closed");
            CanvasMarkdown.Parse("[[[[((((**__``");
            CanvasMarkdown.Parse("| a |\n|---|\n| b | c | d |");
        }

        [Test]
        static void Parse_Tables_CellsAlignAndEscapedPipes()
        {
            var b = CanvasMarkdown.Parse("Intro\n\n| Name | Count | Note |\n| :--- | ---: | :---: |\n| a | 1 | x \\| y |\n| `p|q` | 2 |\n\nAfter");
            Assert.Equal("Paragraph,Table,Paragraph", Kinds(b), "kinds");
            var t = b[1];
            Assert.Equal(3, t.Rows.Count, "header + 2 rows");
            Assert.Equal("Count", t.Rows[0][1], "header cell");
            Assert.Equal("l,r,c", string.Join(",", t.Align), "alignment");
            Assert.Equal("x \\| y", t.Rows[1][2], "escaped pipe stays in its cell");
            Assert.Equal("`p|q`", t.Rows[2][0], "a pipe inside code stays in its cell");
            Assert.Equal("", t.Rows[2][2], "short rows are padded");
            Assert.Equal("x | y", CanvasMarkdown.Flat(t.Rows[1][2]), "flat cell text");
            Assert.Equal("Paragraph", Kinds(CanvasMarkdown.Parse("a | b\nnot a delimiter")), "no delimiter row = text");
        }

        [Test]
        static void Parse_SizeCaps_CutWithANote()
        {
            var big = new string('a', CanvasMarkdown.MaxChars + 500);
            var b = CanvasMarkdown.Parse(big);
            Assert.True(b.Last().PlainText.Contains("cut"), "a note says it was cut");
            Assert.True(b[0].PlainText.Length <= CanvasMarkdown.MaxChars, "the text stops at the cap");
            var many = string.Join("\n\n", Enumerable.Range(0, CanvasMarkdown.MaxBlocks + 50).Select(i => "p" + i).ToArray());
            var mb = CanvasMarkdown.Parse(many);
            Assert.Equal(CanvasMarkdown.MaxBlocks, mb.Count, "block cap (note included)");
            Assert.True(mb.Last().PlainText.Contains("cut"), "block cap note");
            var plain = CanvasMarkdown.ParsePlain("a\nb\n\n\n# c *d*");
            Assert.Equal(2, plain.Count, "plain paragraphs");
            Assert.Equal("a\nb", plain[0].PlainText, "plain keeps line breaks");
            Assert.Equal("# c *d*", plain[1].PlainText, "plain interprets nothing");
        }

        // ------------------------------------------------------------------ inline spans
        [Test]
        static void Inline_BoldItalicCodeLinksAndEscapes()
        {
            var s = CanvasMarkdown.ParseInline("**Label:** plain *it* and `co*de*` \\*lit\\* snake_case_name __b__ _i_");
            Assert.True(s[0].Bold && s[0].Text == "Label:", "bold lead-in label");
            Assert.True(s.Any(x => x.Italic && !x.Bold && x.Text == "it"), "italic");
            Assert.True(s.Any(x => x.Code && x.Text == "co*de*"), "code is literal");
            Assert.True(s.Any(x => x.Text.Contains("*lit*")), "escaped stars are text");
            Assert.True(s.Any(x => x.Text.Contains("snake_case_name")), "underscores inside words are text");
            Assert.True(s.Any(x => x.Bold && x.Text == "b") && s.Any(x => x.Italic && x.Text == "i"), "underscore emphasis");
            var n = CanvasMarkdown.ParseInline("***both*** and **bold *inner***");
            Assert.True(n.Any(x => x.Bold && x.Italic && x.Text == "both"), "bold+italic");
            Assert.True(n.Any(x => x.Bold && x.Italic && x.Text == "inner"), "nested italic in bold");
            Assert.Equal("a * b ** c", string.Concat(CanvasMarkdown.ParseInline("a * b ** c").Select(x => x.Text).ToArray()), "lone stars stay");

            var l = CanvasMarkdown.ParseInline("see [the **docs**](https://example.com/a) or <https://x.org> or https://y.org/p. ![pic](a.png)");
            Assert.True(l.Any(x => x.Link == "https://example.com/a" && x.Text == "the "), "link text");
            Assert.True(l.Any(x => x.Link == "https://example.com/a" && x.Bold && x.Text == "docs"), "formatting inside a link");
            Assert.True(l.Any(x => x.Link == "https://x.org"), "autolink in <>");
            Assert.True(l.Any(x => x.Link == "https://y.org/p"), "bare URL, trailing period left out");
            Assert.True(l.Any(x => x.Text.Contains("[image: pic]")), "inline image shows as its alt text");
            Assert.True(l.Where(x => x.Link != null).All(x => x.Target != null && x.Target.Kind == CanvasTargetKind.Web), "web links resolve");
        }

        // ------------------------------------------------------------------ links
        [Test]
        static void Links_OnlyWebAndExistingLocalThings_NeverOtherSchemesSharesOrExecutables()
        {
            string d = TempDir();
            try
            {
                File.WriteAllText(Path.Combine(d, "notes.md"), "x");
                File.WriteAllText(Path.Combine(d, "run.exe"), "x");
                File.WriteAllText(Path.Combine(d, "go.bat"), "x");
                File.WriteAllText(Path.Combine(d, "my file.txt"), "x");
                Directory.CreateDirectory(Path.Combine(d, "sub"));

                Assert.Equal(CanvasTargetKind.Web, CanvasLinks.Resolve("https://example.com/x?y=1", null).Kind, "https");
                Assert.Equal(CanvasTargetKind.Web, CanvasLinks.Resolve("http://example.com", null).Kind, "http");
                foreach (var bad in new[] { "javascript:alert(1)", "JAVASCRIPT:alert(1)", "vbscript:x", "data:text/html,<b>", "mailto:a@b.c", "ms-settings:privacy",
                                            "file://server/share/x.md", "\\\\server\\share\\x.md", "//server/share", "\\\\?\\C:\\Windows\\notepad.exe",
                                            "https://user:pw@example.com", "http:///nohost", "", "   ", "C:\\nope\\missing.md", "notes.md:stream", "C:\\*.md" })
                    Assert.True(CanvasLinks.Resolve(bad, d) == null, "refused: " + bad);

                Assert.Equal(CanvasTargetKind.File, CanvasLinks.Resolve(Path.Combine(d, "notes.md"), null).Kind, "an existing document opens");
                Assert.Equal(CanvasTargetKind.Folder, CanvasLinks.Resolve(Path.Combine(d, "sub"), null).Kind, "a folder opens in Explorer");
                Assert.Equal(CanvasTargetKind.Reveal, CanvasLinks.Resolve(Path.Combine(d, "run.exe"), null).Kind, ".exe is only shown in Explorer");
                Assert.Equal(CanvasTargetKind.Reveal, CanvasLinks.Resolve(Path.Combine(d, "go.bat"), null).Kind, ".bat is only shown in Explorer");
                Assert.Equal(CanvasTargetKind.File, CanvasLinks.Resolve("notes.md", d).Kind, "relative to the doc's folder");
                Assert.Equal(CanvasTargetKind.File, CanvasLinks.Resolve("my%20file.txt", d).Kind, "percent-escaped relative path");
                Assert.True(CanvasLinks.Resolve("notes.md", null) == null, "relative needs a doc folder (never the process's current folder)");
                Assert.True(CanvasLinks.Resolve("\\notes.md", d) == null, "root-relative refused");
                Assert.Equal(CanvasTargetKind.File, CanvasLinks.Resolve(new Uri(Path.Combine(d, "notes.md")).AbsoluteUri, null).Kind, "file:/// on a local drive");
                Assert.True(CanvasLinks.LocalPath("\\\\server\\share") == null && CanvasLinks.LocalPath("relative") == null, "LocalPath: drive letters only");

                var spans = CanvasMarkdown.ParseInline("[x](javascript:alert(1)) [y](notes.md)", d);
                Assert.True(spans.First(s => s.Link != null).Target == null, "a refused link is plain text");
                Assert.True(spans.Last(s => s.Link != null).Target != null, "an allowed relative link resolves");
            }
            finally { Delete(d); }
        }

        [Test]
        static void Images_LocalPngJpgOnly_UnderTheCap_MagicBytesChecked()
        {
            string d = TempDir();
            try
            {
                File.WriteAllBytes(Path.Combine(d, "ok.png"), Png);
                File.WriteAllBytes(Path.Combine(d, "fake.png"), Encoding.ASCII.GetBytes("MZ not a png at all"));
                File.WriteAllBytes(Path.Combine(d, "pic.gif"), Encoding.ASCII.GetBytes("GIF89a"));
                using (var f = File.Create(Path.Combine(d, "huge.jpg"))) f.SetLength(CanvasLinks.MaxImageBytes + 1);
                string note;
                Assert.True(CanvasLinks.ImagePath("ok.png", d, out note) != null, "local png");
                Assert.True(CanvasLinks.ImagePath("https://example.com/a.png", d, out note) == null && note.Contains("remote"), "remote never fetched");
                Assert.True(CanvasLinks.ImagePath("pic.gif", d, out note) == null, "gif refused");
                Assert.True(CanvasLinks.ImagePath("huge.jpg", d, out note) == null && note.Contains("MB"), "size cap");
                Assert.True(CanvasLinks.ImagePath("missing.png", d, out note) == null, "missing");
                Assert.True(CanvasLinks.ImageBytes(Path.Combine(d, "fake.png")) == null, "wrong magic bytes never reach the decoder");
                Assert.True(CanvasLinks.LooksLikeImage(Png) && CanvasLinks.LooksLikeImage(new byte[] { 0xFF, 0xD8, 0xFF, 0, 0, 0, 0, 0 }), "png/jpeg magic");
                var b = CanvasMarkdown.Parse("![a cat](ok.png)\n\n![remote](https://example.com/x.png)", d);
                Assert.Equal("Image,Image", Kinds(b), "image lines");
                Assert.True(b[0].ImagePath != null && b[1].ImagePath == null && b[1].ImageNote != null, "checked path / reason");
            }
            finally { Delete(d); }
        }

        // ------------------------------------------------------------------ round trips
        [Test]
        static void RoundTrip_CanonicalMarkdownIsUnchanged()
        {
            string md = "# Plan\n\n**Goal:** ship *it*\n\n- one\n  - nested\n- two\n\n1. first\n2. second\n\n> a quote\n\n```js\nlet a = `x`;\n```\n\n---\n\n![pic](img/a.png)\n\n| A | B |\n| :--- | ---: |\n| 1 | x \\| y |\n\n## Done \\#\n";
            var b = CanvasMarkdown.Parse(md);
            Assert.Equal(md, CanvasMarkdown.Serialize(b, null), "canonical markdown comes back byte for byte");
        }

        [Test]
        static void RoundTrip_BlocksSurviveSerializeAndParse_EvenTrickyText()
        {
            var blocks = new List<CanvasBlock>();
            Func<CanvasBlockKind, string, CanvasBlock> add = delegate (CanvasBlockKind k, string raw) { var x = CanvasEdit.NewText(blocks, k, raw, k == CanvasBlockKind.Heading ? 2 : 0); blocks.Add(x); return x; };
            add(CanvasBlockKind.Heading, "Notes");
            add(CanvasBlockKind.Paragraph, "first line\n# not a heading\n- not a list\n1. not numbered\n> not a quote\n---\n```");
            add(CanvasBlockKind.Paragraph, "ends with a backslash \\\nnext");
            add(CanvasBlockKind.Bullet, "**Label:** item\nsecond line");
            add(CanvasBlockKind.Numbered, "n");
            add(CanvasBlockKind.Quote, "q1\nq2");
            blocks.Add(new CanvasBlock { Id = 99, Kind = CanvasBlockKind.Code, Raw = "has ``` inside\n```", Lang = "md" });
            blocks.Add(CanvasEdit.NewTable(blocks, 2, 2));
            blocks.Last().Rows[1][0] = "a|b";
            string md = CanvasMarkdown.Serialize(blocks, null);
            var back = CanvasMarkdown.Parse(md);
            Assert.Equal(Kinds(blocks), Kinds(back), "kinds survive:\n" + md);
            for (int i = 0; i < blocks.Count; i++)
                if (blocks[i].Kind != CanvasBlockKind.Table) Assert.Equal(blocks[i].PlainText, back[i].PlainText, "text of block " + i);
            Assert.Equal("a|b", CanvasMarkdown.Flat(back.Last().Rows[1][0]), "a pipe typed in a cell survives");
            Assert.Equal(md, CanvasMarkdown.Serialize(back, null), "serializing again is stable");
            Assert.Equal("", CanvasMarkdown.Serialize(new List<CanvasBlock> { CanvasEdit.NewText(new List<CanvasBlock>(), CanvasBlockKind.Paragraph) }, null), "empty blocks write nothing");
        }

        [Test]
        static void Comments_AnchoredToBlocks_RoundTrip_AndMoveWhenTheirBlockGoes()
        {
            List<CanvasComment> cs;
            var b = CanvasMarkdown.ParseDoc("# T\n\nPara one\n\nPara two\n", null, out cs);
            cs.Add(new CanvasComment { BlockId = b[1].Id, Author = "Anu (me)", Date = "2026-12-12", Text = "fix -- this\nplease -->" });
            cs.Add(new CanvasComment { BlockId = b[2].Id, Author = "Milo", Date = "2026-12-12", Text = "ok" });
            string md = CanvasMarkdown.Serialize(b, cs);
            Assert.True(md.Contains("<!-- milo-comment"), "comments are HTML comments");
            Assert.False(md.Replace("<!--", "").Replace("-->", "").Contains("--"), "no '--' inside a comment:\n" + md);
            List<CanvasComment> back;
            var b2 = CanvasMarkdown.ParseDoc(md, null, out back);
            Assert.Equal(3, b2.Count, "comment lines aren't blocks");
            Assert.Equal(2, back.Count, "both comments come back");
            Assert.Equal("fix -- this\nplease -->", back[0].Text, "text exact");
            Assert.Equal(b2[1].Id, back[0].BlockId, "anchored to Para one");
            Assert.Equal(b2[2].Id, back[1].BlockId, "anchored to Para two");
            Assert.Equal("Anu  me", back[0].Author, "author kept (brackets and commas can't break the line)");
            CanvasEdit.Delete(b2, back, 2);
            Assert.Equal(b2[1].Id, back[1].BlockId, "a deleted block's comment moves to the block before");
            Assert.Equal(md.Length > 0, CanvasMarkdown.Serialize(b2, back).Contains("milo-comment: ok") || CanvasMarkdown.Serialize(b2, back).Contains(": ok -->"), "still serialized");
        }

        // ------------------------------------------------------------------ editing
        [Test]
        static void Edit_KindsListsInsertsAndClear()
        {
            var b = CanvasMarkdown.Parse("Hello **world**\n\nsecond");
            Assert.True(CanvasEdit.SetKind(b, 0, CanvasBlockKind.Heading, 2, null), "to H2");
            Assert.Equal("## Hello **world**", CanvasMarkdown.BlockMarkdown(b[0]), "heading keeps its inline markdown");
            Assert.True(CanvasEdit.ToggleList(b, 1, true, null), "to numbered");
            Assert.Equal(CanvasBlockKind.Numbered, b[1].Kind, "numbered");
            Assert.True(CanvasEdit.ToggleList(b, 1, true, null) && b[1].Kind == CanvasBlockKind.Paragraph, "same button again = paragraph");
            Assert.True(CanvasEdit.SetKind(b, 1, CanvasBlockKind.Code, 0, null) && b[1].Kind == CanvasBlockKind.Code, "to code");
            int t = CanvasEdit.InsertAfter(b, 0, CanvasEdit.NewTable(b));
            Assert.Equal(1, t, "inserted after the selected block");
            Assert.False(CanvasEdit.SetKind(b, t, CanvasBlockKind.Paragraph, 0, null), "a table doesn't change kind");
            Assert.Equal(3, b[t].Rows.Count, "3 rows");
            Assert.Equal("Column 1", b[t].Rows[0][0], "header text");
            Assert.True(CanvasMarkdown.Serialize(b, null).Contains("| Column 1 | Column 2 | Column 3 |\n| --- | --- | --- |"), "GFM table out");
            Assert.True(b.Select(x => x.Id).Distinct().Count() == b.Count, "new ids are unique");

            var n = CanvasMarkdown.Parse("1. a\n1. b\n1. c");
            CanvasEdit.Renumber(n);
            Assert.Equal("1,2,3", string.Join(",", n.Select(x => x.Number.ToString()).ToArray()), "renumbered");
            int at = CanvasEdit.ReplaceWithMarkdown(n, null, 1, "- x\n- y", null);
            Assert.Equal("Numbered,Bullet,Bullet,Numbered", Kinds(n), "source edit replaces one block with what it parses to");
            Assert.Equal(1, at, "position");

            var cs = new List<CanvasComment> { new CanvasComment { BlockId = b[0].Id, Text = "x" } };
            CanvasEdit.Clear(b, cs);
            Assert.Equal(1, b.Count, "one empty paragraph");
            Assert.Equal(0, cs.Count, "comments gone");
        }

        [Test]
        static void Edit_LocalImageInsert_RelativeInsideTheDocFolder()
        {
            string d = TempDir();
            try
            {
                Directory.CreateDirectory(Path.Combine(d, "img"));
                File.WriteAllBytes(Path.Combine(d, "img", "a.png"), Png);
                var b = new List<CanvasBlock>();
                string err;
                var img = CanvasEdit.NewImage(b, Path.Combine(d, "img", "a.png"), d, out err);
                Assert.True(img != null && err == null, "made");
                Assert.Equal("img/a.png", img.Src, "relative to the doc");
                Assert.True(img.ImagePath != null, "resolves");
                Assert.True(CanvasEdit.NewImage(b, "https://example.com/a.png", d, out err) == null && err != null, "no remote images");
            }
            finally { Delete(d); }
        }

        // ------------------------------------------------------------------ docs, files, results
        [Test]
        static void Doc_FromFile_TypesSizeCapSaveOnlyOnRequest()
        {
            string d = TempDir();
            try
            {
                string md = Path.Combine(d, "n.md"), txt = Path.Combine(d, "t.txt"), big = Path.Combine(d, "big.md"), exe = Path.Combine(d, "x.exe");
                File.WriteAllText(md, "# Hi\n\ntext\n", new UTF8Encoding(true));
                File.WriteAllText(txt, "plain *text*\nline\n\npara 2");
                File.WriteAllText(big, new string('x', CanvasDoc.MaxFileBytes + 1));
                File.WriteAllText(exe, "MZ");
                string err;
                Assert.True(CanvasDoc.FromFile(exe, out err) == null && err.Contains(".md"), "only .md/.txt");
                Assert.True(CanvasDoc.FromFile(big, out err) == null && err.Contains("KB"), "size cap");
                Assert.True(CanvasDoc.FromFile("\\\\server\\share\\a.md", out err) == null, "no shares");
                Assert.True(CanvasDoc.FromFile(Path.Combine(d, "missing.md"), out err) == null, "missing");
                Assert.True(CanvasDoc.FromFile("", out err) == null, "empty");

                var doc = CanvasDoc.FromFile("\"" + md + "\"", out err, "Anu");
                Assert.True(doc != null && doc.Bom && doc.FilePath == md && doc.Title == "n.md" && doc.AuthorLabel == "Anu", "opened");
                doc.EnsureBlocks();
                doc.Blocks[1].Raw = "changed"; CanvasMarkdown.Refresh(doc.Blocks[1], doc.BaseDir);
                doc.Sync();
                Assert.True(doc.Dirty, "dirty after an edit");
                Assert.Equal("# Hi\n\ntext\n", File.ReadAllText(md), "the file isn't touched until Save");
                Assert.True(doc.Save() == null && !doc.Dirty, "saved");
                byte[] bytes = File.ReadAllBytes(md);
                Assert.True(bytes[0] == 0xEF, "BOM kept");
                Assert.Equal("# Hi\n\nchanged\n", File.ReadAllText(md), "written back");
                Assert.False(File.Exists(md + ".milo-tmp"), "no temp file left");

                var t = CanvasDoc.FromFile(txt, out err);
                Assert.True(t.Plain, "txt is plain");
                t.EnsureBlocks();
                t.Comments.Add(new CanvasComment { BlockId = t.Blocks[0].Id, Text = "memory only" });
                Assert.Equal("plain *text*\nline\n\npara 2\n", t.SaveText(), "txt saves as text, no comments, no markdown");
                Assert.True(t.ExportMarkdown().Contains("memory only"), "but the export has the comment");

                Assert.True(CanvasDoc.FromText("x").Save() != null, "a memory doc has nowhere to save");
                Assert.Equal("Milo", CanvasDoc.FromText("x").AuthorLabel, "no author = Milo made it");
            }
            finally { Delete(d); }
        }

        [Test]
        static void Results_ModelCapsCleansAndChecksLinks()
        {
            var items = new List<CanvasItem>
            {
                new CanvasItem { Title = "  Fix\nthe   bug ", Snippet = new string('s', 1000), Link = "https://github.com/a/b/pull/1", Source = "repo" },
                new CanvasItem { Title = "", Link = "https://example.com/page" },
                new CanvasItem { Title = "evil", Link = "javascript:alert(1)" },
                new CanvasItem { Title = "no link" },
                null
            };
            for (int i = 0; i < CanvasResults.MaxItems + 10; i++) items.Add(new CanvasItem { Title = "r" + i });
            var rows = CanvasResults.Build(items, null);
            Assert.Equal(CanvasResults.MaxItems, rows.Count, "item cap (nulls skipped)");
            Assert.Equal("Fix the bug", rows[0].Title, "whitespace cleaned");
            Assert.True(rows[0].Snippet.Length <= CanvasResults.MaxSnippet && rows[0].Snippet.EndsWith("…"), "snippet cap");
            Assert.Equal(CanvasTargetKind.Web, rows[0].Target.Kind, "clickable");
            Assert.Equal("github.com/a/b/pull/1", rows[0].Hint, "hint reads host + path");
            Assert.Equal("example.com/page", rows[1].Title, "a missing title falls back to the link");
            Assert.True(rows[2].Target == null && rows[2].Hint == "can't open this link", "refused link: not clickable, says so");
            Assert.True(rows[3].Target == null && rows[3].Hint == null, "no link: not clickable");

            var doc = CanvasDoc.FromText("# Search: bug", "Search", null);
            doc.Items.AddRange(items.Take(3));
            string md = doc.ExportMarkdown();
            Assert.True(md.Contains("## Results") && md.Contains("[Fix the bug](https://github.com/a/b/pull/1)"), "results in the export");
            Assert.False(md.Contains("javascript:"), "a refused link isn't exported as a link");
        }

        [Test]
        static void Html_SelfContained_EscapedAndOnlySafeLinks()
        {
            string d = TempDir();
            try
            {
                File.WriteAllBytes(Path.Combine(d, "a.png"), Png);
                var doc = CanvasDoc.FromText("# H <script>alert(1)</script>\n\n[ok](https://example.com) [bad](javascript:alert(1))\n\n![p](a.png)\n\n![r](https://example.com/x.png)", "T<i>", "Anu");
                doc.BaseDir = d;
                doc.EnsureBlocks();
                doc.Comments.Add(new CanvasComment { BlockId = doc.Blocks[0].Id, Author = "Anu", Date = "2026-12-12", Text = "<b>hi</b>" });
                string html = CanvasHtml.Build(doc);
                Assert.False(html.Contains("<script"), "no script tags");
                Assert.True(html.Contains("&lt;script&gt;"), "text escaped");
                Assert.True(html.Contains("href=\"https://example.com/\""), "safe link kept");
                Assert.False(html.Contains("javascript:"), "unsafe link dropped");
                Assert.True(html.Contains("data:image/png;base64,"), "local image embedded");
                Assert.False(html.Contains("src=\"http"), "no remote assets");
                Assert.True(html.Contains("&lt;b&gt;hi&lt;/b&gt;") && html.Contains("Comments"), "comments section, escaped");
                Assert.True(html.Contains("T&lt;i&gt;"), "title escaped");
            }
            finally { Delete(d); }
        }

        // ------------------------------------------------------------------ /canvas and Canvas.Show
        [Test]
        static void Command_OnlyWhereTheBarWiresIt_LastCanvasInMemory()
        {
            var saved = Canvas.Presenter;
            try
            {
                Canvas.Presenter = null; Canvas.ForgetLast();
                var noBar = new CommandContext { Settings = new Settings(), NowLocal = DateTime.Now };
                Assert.True(Commands.Run("/canvas # hi", noBar).Contains("only available"), "no ShowCanvas (Terminal / Pocket Milo) = refused");
                Assert.True(Canvas.Last == null, "and nothing was remembered");

                var shown = new List<CanvasDoc>();
                Canvas.Presenter = delegate (CanvasDoc doc) { shown.Add(doc); };
                var ctx = new CommandContext { Settings = new Settings { Name = "Anu" }, NowLocal = DateTime.Now, ShowCanvas = delegate (CanvasDoc doc) { Canvas.Show(doc); } };
                Assert.True(Commands.Run("/canvas", ctx).Contains("Nothing on the canvas"), "nothing yet");
                Commands.Run("/canvas **hello** world", ctx);
                Assert.Equal(1, shown.Count, "shown");
                Assert.Equal("**hello** world", shown[0].Markdown, "the text is the markdown");
                Assert.Equal("Anu", shown[0].AuthorLabel, "you made it");
                Assert.True(Commands.Run("/canvas", ctx).StartsWith("Reopened"), "reopen");
                Assert.True(ReferenceEquals(shown[0], shown[1]), "the same doc (edits included) comes back");
                Assert.True(Commands.Run("/canvas file C:\\nope\\missing.md", ctx).Contains("can't find"), "file errors are replies");
                Assert.True(Commands.Run("/canvas file", ctx).Contains("Which file"), "file needs a path");
                Assert.True(Commands.HelpText().Contains("/canvas"), "in /help");
                Assert.False(CliCommands.IsKnown("canvas"), "not a Terminal Milo command");
                Assert.False(Canvas.Show(null), "null doc");
            }
            finally { Canvas.Presenter = saved; Canvas.ForgetLast(); }
        }
    }
}
