// Canvas.cs — the canvas: an editable, local-only markdown document (/canvas, and later search results). This file is the
// pure part (no WinForms), all covered by tests/CanvasTests.cs; the window is CanvasCard.cs.
//   CanvasDoc / CanvasItem   what other features hand over: a title, a markdown body, optional result rows. Canvas.Show(doc) is
//                            the one entry point; the last doc stays IN MEMORY only (never on disk) for "/canvas". A doc opened
//                            with /canvas file remembers its path and is written back only when you click Save.
//   CanvasMarkdown           markdown → blocks (headings, paragraphs, bullet/numbered lists, quotes, fenced code, rules, images,
//                            GFM pipe tables; inline bold/italic/code/links) and blocks → markdown. Markdown is the source of truth:
//                            the window edits blocks and serializes them back. Comments ride along as <!-- milo-comment … -->
//                            lines after the block they belong to, so they survive Save/Export and are invisible elsewhere.
//   CanvasEdit               the editing operations (block type, lists, insert table/rule/image/code, delete, clear), pure.
//   CanvasLinks              what a link may open: only http/https pages and folders/files that exist on a local drive. Never
//                            another scheme (javascript:, ms-settings:, mailto:, …), never a network share (no NTLM leak), and a
//                            file that isn't a plain document type (.exe, .bat, .lnk, .ps1, …) is only shown selected in Explorer.
//   CanvasHtml               a standalone HTML export: inline CSS, local images embedded, nothing fetched from anywhere.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Milo
{
    // ====================================================================== the model other features use
    /// <summary>One result row (stage 10's search results): a click opens Link if CanvasLinks allows it.</summary>
    public sealed class CanvasItem
    {
        public string Title, Snippet, Link, Source;   // Link = an http(s) URL or a local path; Source = a short label ("journal", "repo")
    }

    /// <summary>A local comment, anchored to a block by its Id (ids live only in memory; on disk the comment sits after its block).</summary>
    public sealed class CanvasComment
    {
        public int BlockId;
        public string Author, Date, Text;             // Date = yyyy-MM-dd
    }

    /// <summary>
    /// What the canvas shows. Markdown is the source of truth (comments included as milo-comment lines); the window parses it
    /// once into Blocks/Comments, edits those and writes Markdown back after every change (Sync).
    /// </summary>
    public sealed class CanvasDoc
    {
        public const int MaxFileBytes = 512 * 1024;   // /canvas file: bigger files are refused, not cut (you'd miss the end silently)
        public string Title, Markdown, BaseDir;
        public string Author;                         // who made it: your Settings name; null = Milo made it
        public DateTime Created = DateTime.Now;
        public string FilePath;                       // /canvas file: Save writes back here; null = lives in memory only
        public bool Plain;                            // a .txt file: text as is, line breaks kept, no markdown
        public bool Bom;                              // the file started with a UTF-8 BOM (kept on Save)
        public bool Dirty;                            // edited since it was opened or saved
        public List<CanvasItem> Items = new List<CanvasItem>();

        // the working copy (null until first used)
        public List<CanvasBlock> Blocks;
        public List<CanvasComment> Comments;

        public string AuthorLabel { get { return string.IsNullOrEmpty(Author) ? "Milo" : Author; } }

        public static CanvasDoc FromText(string markdown, string title = "Canvas", string author = null)
        {
            return new CanvasDoc { Title = title, Markdown = markdown ?? "", Author = author };
        }

        static readonly string[] FileTypes = { ".md", ".markdown", ".txt" };

        /// <summary>A local .md / .markdown / .txt file under MaxFileBytes. Returns null with a reason for anything else.</summary>
        public static CanvasDoc FromFile(string path, out string error, string author = null)
        {
            error = null;
            string p = (path ?? "").Trim().Trim('"');
            if (p.Length == 0) { error = "Which file? /canvas file C:\\notes\\todo.md"; return null; }
            string full = CanvasLinks.LocalPath(p);
            if (full == null) { error = "I only open files on this PC's drives (no URLs or network shares)."; return null; }
            string ext = Path.GetExtension(full).ToLowerInvariant();
            if (!FileTypes.Contains(ext)) { error = "The canvas opens .md, .markdown and .txt files only."; return null; }
            if (!File.Exists(full)) { error = "I can't find " + full + "."; return null; }
            long len = new FileInfo(full).Length;
            if (len > MaxFileBytes) { error = Path.GetFileName(full) + " is " + (len / 1024) + " KB; the canvas takes files up to " + (MaxFileBytes / 1024) + " KB."; return null; }
            byte[] bytes;
            try { bytes = File.ReadAllBytes(full); }
            catch (Exception ex) { error = "I couldn't read " + Path.GetFileName(full) + ": " + ex.Message; return null; }
            bool bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
            string text = new UTF8Encoding(false).GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0));
            return new CanvasDoc { Title = Path.GetFileName(full), Markdown = text, BaseDir = Path.GetDirectoryName(full), FilePath = full, Plain = ext == ".txt", Bom = bom, Author = author };
        }

        /// <summary>Parses Markdown into Blocks/Comments the first time (no-op afterwards).</summary>
        public void EnsureBlocks()
        {
            if (Blocks != null) return;
            List<CanvasComment> c = null;
            Blocks = Plain ? CanvasMarkdown.ParsePlain(Markdown) : CanvasMarkdown.ParseDoc(Markdown, BaseDir, out c);
            Comments = Plain ? new List<CanvasComment>() : c;
        }

        /// <summary>After an edit: Markdown = the blocks (and comments) serialized again, and the doc is dirty.</summary>
        public void Sync()
        {
            EnsureBlocks();
            Markdown = CanvasMarkdown.Serialize(Blocks, Comments, Plain);
            Dirty = true;
        }

        /// <summary>Markdown to export or copy: the doc with its comments, then the result rows as a list of links.</summary>
        public string ExportMarkdown()
        {
            EnsureBlocks();
            var sb = new StringBuilder(CanvasMarkdown.Serialize(Blocks, Comments, false));
            var rows = Results();
            if (rows.Count > 0)
            {
                sb.Append("\n## Results\n\n");
                foreach (var r in rows)
                {
                    sb.Append("- ").Append(r.Target != null ? "[" + CanvasMarkdown.EscapeInline(r.Title) + "](" + CanvasMarkdown.LinkDest(r.Target.Value) + ")" : CanvasMarkdown.EscapeInline(r.Title));
                    if (r.Snippet.Length > 0) sb.Append(" — ").Append(CanvasMarkdown.EscapeInline(r.Snippet));
                    if (r.Source.Length > 0) sb.Append(" (").Append(CanvasMarkdown.EscapeInline(r.Source)).Append(')');
                    sb.Append('\n');
                }
            }
            return sb.ToString();
        }

        /// <summary>What Save writes back to FilePath: markdown with comments, or for a .txt only the text (comments stay in memory).</summary>
        public string SaveText()
        {
            EnsureBlocks();
            return CanvasMarkdown.Serialize(Blocks, Plain ? null : Comments, Plain);
        }

        /// <summary>Writes SaveText() back to FilePath (temp file + replace, so a failed write never leaves half a file).</summary>
        public string Save()
        {
            string full = CanvasLinks.LocalPath(FilePath);
            if (full == null) return "This canvas isn't a file on this PC. Use Share → Export instead.";
            try
            {
                var enc = new UTF8Encoding(Bom);
                string tmp = full + ".milo-tmp";
                File.WriteAllText(tmp, SaveText(), enc);
                if (File.Exists(full)) File.Replace(tmp, full, null); else File.Move(tmp, full);
                Dirty = false;
                Canvas.NotifyFile(this);   // /search may index the saved text (Search.cs), unless /private is on
                return null;
            }
            catch (Exception ex) { return "Couldn't save " + Path.GetFileName(full) + ": " + ex.Message; }
        }

        public List<CanvasResult> Results() { return CanvasResults.Build(Items, BaseDir); }
    }

    /// <summary>The one entry point. Remembers the last doc in memory (for "/canvas") and hands it to Milo's UI thread.</summary>
    public static class Canvas
    {
        static readonly object gate = new object();
        static CanvasDoc last;

        /// <summary>Set by Milo's window: opens the canvas on the UI thread. Null (tests, Terminal Milo) = remember only.</summary>
        public static Action<CanvasDoc> Presenter;

        public static CanvasDoc Last { get { lock (gate) return last; } }

        /// <summary>Show a doc (from any thread). Returns false if there's no window to show it in (it's still remembered).</summary>
        public static bool Show(CanvasDoc doc)
        {
            if (doc == null) return false;
            lock (gate) last = doc;
            var p = Presenter;
            if (p == null) return false;
            try { p(doc); return true; } catch { return false; }
        }

        public static void ForgetLast() { lock (gate) last = null; }

        /// <summary>Set by Milo's window: a file doc you opened (/canvas file) or saved, for /search (Search.cs). Null = nobody listens.</summary>
        public static Action<CanvasDoc> FileTouched;

        public static void NotifyFile(CanvasDoc doc)
        {
            var f = FileTouched;
            if (doc == null || doc.FilePath == null || f == null) return;
            try { f(doc); } catch { }
        }
    }

    // ====================================================================== the block model
    public enum CanvasBlockKind { Heading, Paragraph, Bullet, Numbered, Quote, Code, Rule, Image, Table }

    public sealed class CanvasSpan
    {
        public string Text;
        public bool Bold, Italic, Code;
        public string Link;              // the raw link as written (null = not a link)
        public CanvasTarget Target;      // what clicking it opens; null for a link CanvasLinks refused (then it's plain text)
    }

    public sealed class CanvasBlock
    {
        public int Id;                   // unique within a doc while it's open (comments point here)
        public CanvasBlockKind Kind;
        public int Level;                // heading 1-6; list nesting 0-3
        public int Number;               // numbered list item
        public string Raw = "";          // the block's own markdown: inline text (heading/paragraph/list/quote), the code (Code)
        public string Lang;              // code fence info string
        public string Alt, Src;          // image: as written
        public string ImagePath, ImageNote;   // image: a checked local file, or null and why
        public List<string[]> Rows;      // table: Rows[0] is the header; cells are inline markdown
        public string[] Align;           // table: "l", "c", "r" or "" per column
        public bool Literal;             // plain text: Raw is shown exactly as typed
        public List<CanvasSpan> Spans = new List<CanvasSpan>();

        public bool IsText { get { return Kind == CanvasBlockKind.Heading || Kind == CanvasBlockKind.Paragraph || Kind == CanvasBlockKind.Bullet || Kind == CanvasBlockKind.Numbered || Kind == CanvasBlockKind.Quote; } }
        public string PlainText
        {
            get
            {
                if (Kind == CanvasBlockKind.Code) return Raw;
                if (Kind == CanvasBlockKind.Table) return Rows == null ? "" : string.Join("\n", Rows.Select(r => string.Join(" | ", r.Select(c => CanvasMarkdown.Flat(c)).ToArray())).ToArray());
                if (Kind == CanvasBlockKind.Image) return Alt ?? "";
                return string.Concat(Spans.Select(s => s.Text).ToArray());
            }
        }
    }

    // ====================================================================== parser + serializer (pure)
    public static class CanvasMarkdown
    {
        public const int MaxChars = 200000, MaxBlocks = 3000, MaxTableCols = 20;
        public const string CutNote = "(The rest was cut: the canvas shows up to 200,000 characters.)";

        static readonly Regex HeadingRx = new Regex(@"^ {0,3}(#{1,6})(?:[ \t]+(.*?))?(?:[ \t]+#+)?[ \t]*$", RegexOptions.CultureInvariant);
        static readonly Regex RuleRx = new Regex(@"^ {0,3}([-*_])(?:[ \t]*\1){2,}[ \t]*$", RegexOptions.CultureInvariant);
        static readonly Regex BulletRx = new Regex(@"^( *)[-*+][ \t]+(.*)$", RegexOptions.CultureInvariant);
        static readonly Regex NumberRx = new Regex(@"^( *)(\d{1,9})[.)][ \t]+(.*)$", RegexOptions.CultureInvariant);
        static readonly Regex QuoteRx = new Regex(@"^ {0,3}>[ ]?(.*)$", RegexOptions.CultureInvariant);
        static readonly Regex FenceRx = new Regex(@"^ {0,3}(`{3,}|~{3,})[ \t]*([^`\s]*)", RegexOptions.CultureInvariant);
        static readonly Regex ImageLineRx = new Regex(@"^ {0,3}!\[((?:\\.|[^\]\\])*)\]\(\s*(?:<([^>\n]+)>|([^)\s]+))(?:\s+""[^""]*"")?\s*\)\s*$", RegexOptions.CultureInvariant);
        static readonly Regex DelimRx = new Regex(@"^ {0,3}\|?[ \t]*:?-+:?[ \t]*(\|[ \t]*:?-+:?[ \t]*)*\|?[ \t]*$", RegexOptions.CultureInvariant);
        static readonly Regex CommentRx = new Regex(@"^ {0,3}<!--\s*milo-comment(?:\s*\(([^,)]*),\s*([^)]*)\))?\s*:\s*(.*?)\s*-->\s*$", RegexOptions.CultureInvariant);

        static string Normalize(string md, out bool cut)
        {
            string s = (md ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Replace("\t", "    ");
            cut = s.Length > MaxChars;
            if (cut) s = s.Substring(0, MaxChars);
            return s;
        }

        /// <summary>Markdown → blocks (comments dropped). Never throws.</summary>
        public static List<CanvasBlock> Parse(string markdown, string baseDir = null)
        {
            List<CanvasComment> c;
            return ParseDoc(markdown, baseDir, out c);
        }

        static bool IsDelimRow(string line) { return line.Contains("-") && (line.Contains("|") || line.Trim().StartsWith(":")) && DelimRx.IsMatch(line) && !RuleRx.IsMatch(line); }

        /// <summary>Markdown → blocks + the milo-comment lines (each anchored to the block before it). Over MaxChars / MaxBlocks is cut with a note.</summary>
        public static List<CanvasBlock> ParseDoc(string markdown, string baseDir, out List<CanvasComment> comments)
        {
            bool cut;
            string[] lines = Normalize(markdown, out cut).Split('\n');
            var blocks = new List<CanvasBlock>();
            var cms = new List<CanvasComment>();
            comments = cms;
            CanvasBlock open = null; var openText = new StringBuilder();   // the paragraph / list item / quote still taking lines
            int id = 1;

            Action flush = delegate
            {
                if (open == null) return;
                open.Raw = openText.ToString().TrimEnd(' ');
                Refresh(open, baseDir);
                blocks.Add(open); open = null; openText.Length = 0;
            };
            Action<CanvasBlock> add = delegate (CanvasBlock b) { flush(); b.Id = id++; Refresh(b, baseDir); blocks.Add(b); };
            Action<CanvasBlock, string> start = delegate (CanvasBlock b, string text) { flush(); b.Id = id++; open = b; Append(openText, text); };

            for (int i = 0; i < lines.Length && blocks.Count < MaxBlocks; i++)
            {
                string line = lines[i];
                Match m;
                if (line.Trim().Length == 0) { flush(); continue; }

                if ((m = CommentRx.Match(line)).Success)
                {
                    flush();
                    cms.Add(new CanvasComment
                    {
                        BlockId = blocks.Count > 0 ? blocks[blocks.Count - 1].Id : 0,
                        Author = m.Groups[1].Success ? m.Groups[1].Value.Trim() : "", Date = m.Groups[2].Success ? m.Groups[2].Value.Trim() : "",
                        Text = UnescapeComment(m.Groups[3].Value)
                    });
                    continue;
                }
                if ((m = FenceRx.Match(line)).Success)
                {
                    string fence = m.Groups[1].Value;
                    var code = new List<string>();
                    for (i++; i < lines.Length; i++)
                    {
                        string t = lines[i].Trim();
                        if (t.Length >= fence.Length && t.Trim(fence[0]).Length == 0) break;
                        code.Add(lines[i]);
                    }
                    add(new CanvasBlock { Kind = CanvasBlockKind.Code, Raw = string.Join("\n", code.ToArray()), Lang = m.Groups[2].Value.Length > 0 ? m.Groups[2].Value : null });
                    continue;
                }
                if ((m = HeadingRx.Match(line)).Success)
                {
                    add(new CanvasBlock { Kind = CanvasBlockKind.Heading, Level = m.Groups[1].Value.Length, Raw = m.Groups[2].Success ? m.Groups[2].Value : "" });
                    continue;
                }
                if (line.Contains("|") && i + 1 < lines.Length && IsDelimRow(lines[i + 1]))
                {
                    var header = SplitRow(lines[i]);
                    int cols = Math.Min(MaxTableCols, header.Count);
                    var align = SplitRow(lines[i + 1]).Select(a => a.StartsWith(":") && a.EndsWith(":") ? "c" : a.EndsWith(":") ? "r" : a.StartsWith(":") ? "l" : "").ToList();
                    var rows = new List<string[]> { Fit(header, cols) };
                    for (i += 2; i < lines.Length && lines[i].Trim().Length > 0 && lines[i].Contains("|") && !CommentRx.IsMatch(lines[i]); i++) rows.Add(Fit(SplitRow(lines[i]), cols));
                    i--;
                    add(new CanvasBlock { Kind = CanvasBlockKind.Table, Rows = rows, Align = Fit(align, cols) });
                    continue;
                }
                if (RuleRx.IsMatch(line)) { add(new CanvasBlock { Kind = CanvasBlockKind.Rule }); continue; }
                if ((m = ImageLineRx.Match(line)).Success)
                {
                    add(new CanvasBlock { Kind = CanvasBlockKind.Image, Alt = Unescape(m.Groups[1].Value), Src = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value });
                    continue;
                }
                if ((m = BulletRx.Match(line)).Success)
                {
                    start(new CanvasBlock { Kind = CanvasBlockKind.Bullet, Level = Nest(m.Groups[1].Value.Length) }, m.Groups[2].Value);
                    continue;
                }
                if ((m = NumberRx.Match(line)).Success)
                {
                    int n; if (!int.TryParse(m.Groups[2].Value, out n)) n = 1;
                    start(new CanvasBlock { Kind = CanvasBlockKind.Numbered, Level = Nest(m.Groups[1].Value.Length), Number = n }, m.Groups[3].Value);
                    continue;
                }
                if ((m = QuoteRx.Match(line)).Success)
                {
                    if (open != null && open.Kind == CanvasBlockKind.Quote) Append(openText, m.Groups[1].Value);
                    else start(new CanvasBlock { Kind = CanvasBlockKind.Quote }, m.Groups[1].Value);
                    continue;
                }
                // plain text: continues whatever is open (a paragraph, or a list item's wrapped line), else starts a paragraph
                // (trailing spaces stay until the block ends: two of them are a hard break)
                if (open != null) Append(openText, line.TrimStart());
                else start(new CanvasBlock { Kind = CanvasBlockKind.Paragraph }, line.TrimStart());
            }
            flush();
            if (cut || blocks.Count >= MaxBlocks)
            {
                if (blocks.Count >= MaxBlocks) blocks.RemoveRange(MaxBlocks - 1, blocks.Count - (MaxBlocks - 1));
                var note = new CanvasBlock { Id = id++, Kind = CanvasBlockKind.Paragraph, Raw = "*" + CutNote + "*" };
                Refresh(note, baseDir);
                blocks.Add(note);
            }
            return blocks;
        }

        /// <summary>A .txt file: paragraphs split at blank lines, line breaks kept, nothing interpreted.</summary>
        public static List<CanvasBlock> ParsePlain(string text)
        {
            bool cut;
            string s = Normalize(text, out cut);
            var blocks = new List<CanvasBlock>();
            int id = 1;
            foreach (var para in Regex.Split(s, @"\n[ ]*\n"))
            {
                string p = para.Trim('\n');
                if (p.Trim().Length == 0) continue;
                if (blocks.Count >= MaxBlocks - 1) { cut = true; break; }
                var b = new CanvasBlock { Id = id++, Kind = CanvasBlockKind.Paragraph, Raw = p, Literal = true };
                Refresh(b, null);
                blocks.Add(b);
            }
            if (cut) { var n = new CanvasBlock { Id = id++, Kind = CanvasBlockKind.Paragraph, Raw = CutNote, Literal = true }; Refresh(n, null); blocks.Add(n); }
            return blocks;
        }

        /// <summary>Recomputes what a block shows from its markdown (after an edit): spans, a checked image path.</summary>
        public static void Refresh(CanvasBlock b, string baseDir)
        {
            if (b.Kind == CanvasBlockKind.Image)
            {
                string note;
                b.ImagePath = CanvasLinks.ImagePath(b.Src, baseDir, out note);
                b.ImageNote = note;
                b.Spans = new List<CanvasSpan>();
            }
            else if (b.IsText) b.Spans = b.Literal ? new List<CanvasSpan> { new CanvasSpan { Text = b.Raw ?? "" } } : ParseInline(b.Raw, baseDir);
            else b.Spans = new List<CanvasSpan>();
        }

        static int Nest(int spaces) { return Math.Min(3, spaces / 2); }

        static string[] Fit(List<string> cells, int n)
        {
            var r = new string[n];
            for (int i = 0; i < n; i++) r[i] = i < cells.Count ? cells[i] : "";
            return r;
        }

        // "| a | b \| c |" → ["a", "b \| c"] (escaped pipes and pipes inside `code` stay in the cell)
        static List<string> SplitRow(string line)
        {
            string s = line.Trim();
            if (s.StartsWith("|")) s = s.Substring(1);
            if (s.EndsWith("|") && !s.EndsWith("\\|")) s = s.Substring(0, s.Length - 1);
            var cells = new List<string>(); var cur = new StringBuilder(); bool code = false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\\' && i + 1 < s.Length) { cur.Append(c).Append(s[i + 1]); i++; continue; }
                if (c == '`') code = !code;
                if (c == '|' && !code) { cells.Add(cur.ToString().Trim()); cur.Length = 0; continue; }
                cur.Append(c);
            }
            cells.Add(cur.ToString().Trim());
            return cells;
        }

        // joining lines: a line ending in two spaces or a backslash is a hard break, otherwise lines join with a space
        static void Append(StringBuilder sb, string text)
        {
            if (sb.Length > 0)
            {
                string prev = sb.ToString();
                if (prev.EndsWith("  ")) { sb.Length = prev.TrimEnd(' ').Length; sb.Append('\n'); }
                else if (prev.EndsWith("\\") && !prev.EndsWith("\\\\")) { sb.Length -= 1; sb.Append('\n'); }
                else { sb.Length = prev.TrimEnd(' ').Length; sb.Append(' '); }
            }
            sb.Append(text);
        }

        // ------------------------------------------------------------------ serializer
        /// <summary>
        /// Blocks → markdown. Parse(Serialize(blocks)) gives the same blocks back (kinds, levels, text, table cells, comments).
        /// A text line that would otherwise start another block ("# ", "- ", "1. ", "> ", "```", "---", a table row) gets a
        /// backslash so it stays text. Plain (a .txt file) = the paragraphs as typed, blank lines between, no comments.
        /// </summary>
        public static string Serialize(IList<CanvasBlock> blocks, IList<CanvasComment> comments, bool plain = false)
        {
            var sb = new StringBuilder();
            if (blocks == null) return "";
            if (plain)
            {
                foreach (var b in blocks) { string t = b.Kind == CanvasBlockKind.Code ? b.Raw : (b.Raw ?? ""); if (t.Trim().Length == 0) continue; if (sb.Length > 0) sb.Append("\n\n"); sb.Append(t); }
                return sb.Length > 0 ? sb.Append('\n').ToString() : "";
            }
            var ids = new HashSet<int>(blocks.Select(b => b.Id));
            CanvasBlock prev = null;
            for (int bi = 0; bi < blocks.Count; bi++)
            {
                var b = blocks[bi];
                string md = BlockMarkdown(b);
                bool hasComments = comments != null && comments.Any(c => c.BlockId == b.Id);
                if (md == null && !hasComments) continue;
                if (md != null)
                {
                    if (sb.Length > 0) sb.Append(prev != null && IsList(prev) && IsList(b) && (prev.Kind == b.Kind || prev.Level != b.Level) && !LastWasComment(sb) ? "\n" : "\n\n");
                    sb.Append(md);
                    prev = b;
                }
                if (hasComments) foreach (var c in comments.Where(c => c.BlockId == b.Id)) { sb.Append(sb.Length > 0 ? "\n" : "").Append(CommentLine(c)); }
            }
            // comments whose block is gone (shouldn't happen: CanvasEdit.Delete moves them) go at the end rather than vanish
            if (comments != null)
                foreach (var c in comments.Where(c => !ids.Contains(c.BlockId))) sb.Append(sb.Length > 0 ? "\n" : "").Append(CommentLine(c));
            return sb.Length > 0 ? sb.Append('\n').ToString() : "";
        }

        static bool LastWasComment(StringBuilder sb) { string s = sb.ToString(); int nl = s.LastIndexOf('\n'); return CommentRx.IsMatch(nl >= 0 ? s.Substring(nl + 1) : s); }

        static bool IsList(CanvasBlock b) { return b.Kind == CanvasBlockKind.Bullet || b.Kind == CanvasBlockKind.Numbered; }

        /// <summary>One block's markdown (no trailing newline), or null for an empty text block (nothing to keep).</summary>
        public static string BlockMarkdown(CanvasBlock b)
        {
            string pad = new string(' ', Math.Max(0, Math.Min(3, b.Level)) * 2);
            switch (b.Kind)
            {
                case CanvasBlockKind.Heading:
                {
                    string t = Regex.Replace(b.Raw ?? "", @"\s*\n\s*", " ").Trim();
                    if (t.Length == 0) return null;
                    if (Regex.IsMatch(t, @"\s#+$")) t = t.Substring(0, t.Length - 1) + "\\#";   // "Issue #" keeps its #
                    return new string('#', Math.Max(1, Math.Min(6, b.Level))) + " " + t;
                }
                case CanvasBlockKind.Paragraph:
                    if ((b.Raw ?? "").Trim().Length == 0) return null;
                    return b.Literal ? b.Raw : TextLines(b.Raw, "", "");
                case CanvasBlockKind.Bullet:
                    if ((b.Raw ?? "").Trim().Length == 0) return null;
                    return pad + "- " + TextLines(b.Raw, "", pad + "  ");
                case CanvasBlockKind.Numbered:
                    if ((b.Raw ?? "").Trim().Length == 0) return null;
                    return pad + Math.Max(0, b.Number) + ". " + TextLines(b.Raw, "", pad + "   ");
                case CanvasBlockKind.Quote:
                    if ((b.Raw ?? "").Trim().Length == 0) return null;
                    return "> " + TextLines(b.Raw, "", "> ");
                case CanvasBlockKind.Code:
                {
                    string code = b.Raw ?? "";
                    int longest = 2;
                    foreach (Match m in Regex.Matches(code, "`+")) longest = Math.Max(longest, m.Length);
                    string fence = new string('`', longest + 1);
                    return fence + (b.Lang ?? "") + "\n" + code + (code.Length > 0 ? "\n" : "") + fence;
                }
                case CanvasBlockKind.Rule: return "---";
                case CanvasBlockKind.Image:
                {
                    string src = b.Src ?? "";
                    return "![" + (b.Alt ?? "").Replace("\\", "\\\\").Replace("]", "\\]").Replace("[", "\\[") + "](" + LinkDest(src) + ")";
                }
                case CanvasBlockKind.Table:
                {
                    if (b.Rows == null || b.Rows.Count == 0) return null;
                    int cols = Math.Max(1, b.Rows[0].Length);
                    var sb = new StringBuilder();
                    for (int r = 0; r < b.Rows.Count; r++)
                    {
                        if (r > 0) sb.Append('\n');
                        sb.Append('|');
                        for (int c = 0; c < cols; c++) sb.Append(' ').Append(Cell(c < b.Rows[r].Length ? b.Rows[r][c] : "")).Append(" |");
                        if (r == 0)
                        {
                            sb.Append("\n|");
                            for (int c = 0; c < cols; c++)
                            {
                                string a = b.Align != null && c < b.Align.Length ? b.Align[c] : "";
                                sb.Append(' ').Append(a == "c" ? ":---:" : a == "r" ? "---:" : a == "l" ? ":---" : "---").Append(" |");
                            }
                        }
                    }
                    return sb.ToString();
                }
            }
            return null;
        }

        // a table cell: one line, unescaped pipes escaped (pipes already written as \| stay as they are)
        static string Cell(string c)
        {
            string s = Regex.Replace(c ?? "", @"\s*\n\s*", " ").Trim();
            return Regex.Replace(s, @"(?<!\\)\|", "\\|");
        }

        public static string LinkDest(string src) { return src.IndexOfAny(new[] { ' ', '(', ')' }) >= 0 ? "<" + src + ">" : src; }

        static readonly Regex BlockStartRx = new Regex(@"^(\s*)(#{1,6}(\s|$)|[-*+]\s|\d{1,9}[.)]\s|>|`{3,}|~{3,}|<!--)", RegexOptions.CultureInvariant);

        // a text block's lines: hard breaks as "\" line ends; a line that would start another block gets a backslash in front
        static string TextLines(string raw, string first, string cont)
        {
            var lines = (raw ?? "").Replace("\r", "").Split('\n');
            var sb = new StringBuilder(first);
            for (int i = 0; i < lines.Length; i++)
            {
                string l = i == 0 ? lines[i].TrimEnd() : lines[i].Trim();
                if (i > 0) sb.Append(sb.ToString().EndsWith("\\") ? "  \n" : "\\\n").Append(cont);   // a line ending in \ breaks with two spaces instead
                if (l.Length > 0 && (BlockStartRx.IsMatch(l) || RuleRx.IsMatch(l) || IsDelimRow(l) || ImageLineRx.IsMatch(l)))
                {
                    var m = Regex.Match(l, @"^\d{1,9}(?=[.)])");
                    l = m.Success ? m.Value + "\\" + l.Substring(m.Length) : "\\" + l;
                }
                sb.Append(l);
            }
            return sb.ToString();
        }

        static string CommentLine(CanvasComment c)
        {
            string who = Regex.Replace(c.Author ?? "", @"[(),\n\r]", " ").Trim();
            string date = Regex.Replace(c.Date ?? "", @"[(),\n\r]", " ").Trim();
            return "<!-- milo-comment" + (who.Length > 0 || date.Length > 0 ? " (" + who + ", " + date + ")" : "") + ": " + EscapeComment(c.Text) + " -->";
        }

        // inside an HTML comment "--" isn't allowed and a newline would end the line: both get a stand-in, reversed on parse
        static string EscapeComment(string t) { return (t ?? "").Replace("\\", "\\\\").Replace("\r", "").Replace("\n", "\\n").Replace("--", "\\-\\-"); }
        static string UnescapeComment(string t)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < t.Length; i++)
            {
                if (t[i] == '\\' && i + 1 < t.Length) { char n = t[++i]; sb.Append(n == 'n' ? '\n' : n); continue; }
                sb.Append(t[i]);
            }
            return sb.ToString();
        }

        /// <summary>Text → inline markdown that shows exactly that text (for result titles and snippets in an export).</summary>
        public static string EscapeInline(string t) { return Regex.Replace(t ?? "", @"([\\`*_\[\]<>|])", "\\$1"); }

        static string Unescape(string t) { return Regex.Replace(t ?? "", @"\\(.)", "$1"); }

        /// <summary>A cell / inline text without its markdown marks (for outlines, plain text).</summary>
        public static string Flat(string inline) { return string.Concat(ParseInline(inline).Select(s => s.Text).ToArray()); }

        // ------------------------------------------------------------------ inline spans
        static readonly Regex AutoUrlRx = new Regex(@"\Ghttps?://[^\s<>()\[\]]+[^\s<>()\[\].,;:!?'""]", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        const string Escapable = "\\`*_{}[]()#+-.!<>|~\"'";

        /// <summary>Inline text → spans: `code`, **bold** / __bold__, *italic* / _italic_, [text](link), &lt;link&gt;, bare http(s) URLs, \ escapes.</summary>
        public static List<CanvasSpan> ParseInline(string text, string baseDir = null)
        {
            var spans = new List<CanvasSpan>();
            Inline(text ?? "", baseDir, false, false, null, spans);
            return Merge(spans);
        }

        static void Inline(string s, string baseDir, bool bold, bool italic, string link, List<CanvasSpan> outp)
        {
            var buf = new StringBuilder();
            Action emit = delegate
            {
                if (buf.Length == 0) return;
                outp.Add(MakeSpan(buf.ToString(), bold, italic, false, link, baseDir));
                buf.Length = 0;
            };
            int i = 0;
            while (i < s.Length)
            {
                char c = s[i];
                if (c == '\\' && i + 1 < s.Length && Escapable.IndexOf(s[i + 1]) >= 0) { buf.Append(s[i + 1]); i += 2; continue; }
                if (c == '`')
                {
                    int run = 0; while (i + run < s.Length && s[i + run] == '`') run++;
                    string tick = new string('`', run);
                    int close = s.IndexOf(tick, i + run, StringComparison.Ordinal);
                    while (close >= 0 && close + run < s.Length && s[close + run] == '`') close = s.IndexOf(tick, close + run + 1, StringComparison.Ordinal);
                    if (close > 0)
                    {
                        emit();
                        string code = s.Substring(i + run, close - i - run);
                        if (code.Length > 2 && code[0] == ' ' && code[code.Length - 1] == ' ') code = code.Substring(1, code.Length - 2);
                        outp.Add(MakeSpan(code, bold, italic, true, link, baseDir));
                        i = close + run; continue;
                    }
                    buf.Append(tick); i += run; continue;
                }
                if (c == '!' && i + 1 < s.Length && s[i + 1] == '[')
                {
                    // an image in the middle of text isn't drawn (only on a line of its own): its alt text stands in for it
                    string alt, target; int end;
                    if (LinkAt(s, i + 1, out alt, out target, out end)) { buf.Append("[image: ").Append(alt.Length > 0 ? alt : "untitled").Append(']'); i = end; continue; }
                }
                if (c == '[' && link == null)
                {
                    string label, target; int end;
                    if (LinkAt(s, i, out label, out target, out end))
                    {
                        emit();
                        Inline(label.Length > 0 ? label : target, baseDir, bold, italic, target, outp);
                        i = end; continue;
                    }
                }
                if (c == '<' && link == null)
                {
                    int close = s.IndexOf('>', i + 1);
                    if (close > i + 1)
                    {
                        string inner = s.Substring(i + 1, close - i - 1);
                        if (Regex.IsMatch(inner, @"^https?://[^\s<>]+$", RegexOptions.IgnoreCase))
                        {
                            emit(); outp.Add(MakeSpan(inner, bold, italic, false, inner, baseDir)); i = close + 1; continue;
                        }
                    }
                }
                if ((c == 'h' || c == 'H') && link == null && (i == 0 || !char.IsLetterOrDigit(s[i - 1])))
                {
                    var m = AutoUrlRx.Match(s, i);
                    if (m.Success) { emit(); outp.Add(MakeSpan(m.Value, bold, italic, false, m.Value, baseDir)); i += m.Length; continue; }
                }
                if (c == '*' || c == '_')
                {
                    bool dbl = i + 1 < s.Length && s[i + 1] == c;
                    string mark = dbl ? new string(c, 2) : c.ToString();
                    bool on = dbl ? bold : italic;
                    // "_" inside a word (snake_case) is just a character
                    bool wordy = c == '_' && i > 0 && char.IsLetterOrDigit(s[i - 1]) && i + mark.Length < s.Length && char.IsLetterOrDigit(s[i + mark.Length]);
                    if (!wordy && !on)
                    {
                        // opening: needs text right after it and a closing mark later
                        int close = i + mark.Length < s.Length && !char.IsWhiteSpace(s[i + mark.Length]) ? FindClose(s, i + mark.Length, mark) : -1;
                        if (close > 0)
                        {
                            emit();
                            Inline(s.Substring(i + mark.Length, close - i - mark.Length), baseDir, dbl || bold, !dbl || italic, link, outp);
                            i = close + mark.Length; continue;
                        }
                    }
                    buf.Append(mark); i += mark.Length; continue;
                }
                buf.Append(c); i++;
            }
            emit();
        }

        // the matching closing mark: not preceded by a space, and for "*" not part of a "**"
        static int FindClose(string s, int from, string mark)
        {
            for (int j = from; j <= s.Length - mark.Length; j++)
            {
                if (s[j] == '\\') { j++; continue; }
                if (s[j] == '`') { int e = s.IndexOf('`', j + 1); if (e > 0) { j = e; continue; } }
                if (string.CompareOrdinal(s, j, mark, 0, mark.Length) != 0) continue;
                if (char.IsWhiteSpace(s[j - 1])) continue;
                if (mark.Length == 2 && j + 2 < s.Length && s[j + 2] == mark[0]) return j + 1;   // "***": the italic closes first, bold after it
                if (mark.Length == 1)
                {
                    if (j + 1 < s.Length && s[j + 1] == mark[0]) { j++; continue; }   // "**" inside "*…*" belongs to bold
                    if (mark == "_" && j + 1 < s.Length && char.IsLetterOrDigit(s[j + 1])) continue;
                }
                return j;
            }
            return -1;
        }

        // [label](target "title") starting at s[i] == '['; brackets may nest, the target may be wrapped in <>
        static bool LinkAt(string s, int i, out string label, out string target, out int end)
        {
            label = target = null; end = i;
            int depth = 0, j = i;
            for (; j < s.Length; j++)
            {
                if (s[j] == '\\') { j++; continue; }
                if (s[j] == '[') depth++;
                else if (s[j] == ']' && --depth == 0) break;
            }
            if (j >= s.Length || j + 1 >= s.Length || s[j + 1] != '(') return false;
            string inside; int close;
            if (j + 2 < s.Length && s[j + 2] == '<')
            {
                int gt = s.IndexOf('>', j + 3);
                if (gt < 0) return false;
                close = s.IndexOf(')', gt);
                if (close < 0) return false;
                inside = s.Substring(j + 3, gt - j - 3);
            }
            else
            {
                close = s.IndexOf(')', j + 2);
                if (close < 0) return false;
                inside = s.Substring(j + 2, close - j - 2).Trim();
                int sp = inside.IndexOfAny(new[] { ' ', '\t' }); if (sp > 0) inside = inside.Substring(0, sp);
            }
            label = s.Substring(i + 1, j - i - 1);
            target = inside.Trim();
            end = close + 1;
            return target.Length > 0;
        }

        static CanvasSpan MakeSpan(string text, bool bold, bool italic, bool code, string link, string baseDir)
        {
            return new CanvasSpan { Text = text, Bold = bold, Italic = italic, Code = code, Link = link, Target = link != null ? CanvasLinks.Resolve(link, baseDir) : null };
        }

        static List<CanvasSpan> Merge(List<CanvasSpan> spans)
        {
            var r = new List<CanvasSpan>();
            foreach (var s in spans)
            {
                if (string.IsNullOrEmpty(s.Text)) continue;
                var p = r.Count > 0 ? r[r.Count - 1] : null;
                if (p != null && p.Bold == s.Bold && p.Italic == s.Italic && p.Code == s.Code && p.Link == null && s.Link == null) { p.Text += s.Text; continue; }
                r.Add(s);
            }
            return r;
        }

        /// <summary>The headings, for the outline down the left edge: (block index, level, text).</summary>
        public static List<Tuple<int, int, string>> Outline(IList<CanvasBlock> blocks)
        {
            var r = new List<Tuple<int, int, string>>();
            if (blocks == null) return r;
            for (int i = 0; i < blocks.Count; i++)
                if (blocks[i].Kind == CanvasBlockKind.Heading && blocks[i].PlainText.Trim().Length > 0)
                    r.Add(Tuple.Create(i, blocks[i].Level, CanvasResults.Clean(blocks[i].PlainText, 60)));
            return r;
        }
    }

    // ====================================================================== editing operations (pure)
    public static class CanvasEdit
    {
        public static int NextId(IList<CanvasBlock> blocks) { return blocks.Count == 0 ? 1 : blocks.Max(b => b.Id) + 1; }

        public static CanvasBlock NewText(IList<CanvasBlock> blocks, CanvasBlockKind kind, string raw = "", int level = 0)
        {
            var b = new CanvasBlock { Id = NextId(blocks), Kind = kind, Raw = raw ?? "", Level = kind == CanvasBlockKind.Heading ? Math.Max(1, level) : level, Number = 1 };
            CanvasMarkdown.Refresh(b, null);
            return b;
        }

        /// <summary>A rows × cols table (header row included) with "Column n" headings and empty cells.</summary>
        public static CanvasBlock NewTable(IList<CanvasBlock> blocks, int rows = 3, int cols = 3)
        {
            rows = Math.Max(2, Math.Min(50, rows)); cols = Math.Max(1, Math.Min(CanvasMarkdown.MaxTableCols, cols));
            var t = new CanvasBlock { Id = NextId(blocks), Kind = CanvasBlockKind.Table, Rows = new List<string[]>(), Align = Enumerable.Repeat("", cols).ToArray() };
            t.Rows.Add(Enumerable.Range(1, cols).Select(i => "Column " + i).ToArray());
            for (int r = 1; r < rows; r++) t.Rows.Add(Enumerable.Repeat("", cols).ToArray());
            return t;
        }

        /// <summary>An image block for a local PNG/JPG (null with a reason if CanvasLinks won't show it). Inside BaseDir it's stored relative.</summary>
        public static CanvasBlock NewImage(IList<CanvasBlock> blocks, string path, string baseDir, out string error)
        {
            error = null;
            string note, full = CanvasLinks.ImagePath(path, null, out note);
            if (full == null) { error = "That image can't go on the canvas: " + note + "."; return null; }
            string src = full;
            if (!string.IsNullOrEmpty(baseDir))
            {
                string b = baseDir.TrimEnd('\\') + "\\";
                if (full.StartsWith(b, StringComparison.OrdinalIgnoreCase)) src = full.Substring(b.Length).Replace('\\', '/');
            }
            var img = new CanvasBlock { Id = NextId(blocks), Kind = CanvasBlockKind.Image, Src = src, Alt = Path.GetFileNameWithoutExtension(full) };
            CanvasMarkdown.Refresh(img, baseDir);
            return img;
        }

        /// <summary>Inserts after index (or at the end when index is out of range); returns where it went.</summary>
        public static int InsertAfter(IList<CanvasBlock> blocks, int index, CanvasBlock b)
        {
            int at = index >= 0 && index < blocks.Count ? index + 1 : blocks.Count;
            blocks.Insert(at, b);
            Renumber(blocks);
            return at;
        }

        /// <summary>Paragraph / H1-H3 / quote / code / list: the text is kept. Tables, rules and images don't change kind (false).</summary>
        public static bool SetKind(IList<CanvasBlock> blocks, int i, CanvasBlockKind kind, int level, string baseDir)
        {
            if (i < 0 || i >= blocks.Count) return false;
            var b = blocks[i];
            if (!(b.IsText || b.Kind == CanvasBlockKind.Code) || !(kind == CanvasBlockKind.Paragraph || kind == CanvasBlockKind.Heading || kind == CanvasBlockKind.Quote || kind == CanvasBlockKind.Code || kind == CanvasBlockKind.Bullet || kind == CanvasBlockKind.Numbered)) return false;
            if (b.Kind == CanvasBlockKind.Code && kind != CanvasBlockKind.Code) b.Lang = null;
            if (kind == CanvasBlockKind.Heading) b.Raw = Regex.Replace(b.Raw ?? "", @"\s*\n\s*", " ");
            b.Kind = kind;
            b.Level = kind == CanvasBlockKind.Heading ? Math.Max(1, Math.Min(6, level)) : kind == CanvasBlockKind.Bullet || kind == CanvasBlockKind.Numbered ? Math.Max(0, Math.Min(3, b.Level)) : 0;
            if (kind != CanvasBlockKind.Bullet && kind != CanvasBlockKind.Numbered && kind != CanvasBlockKind.Heading) b.Level = 0;
            if (b.Literal && kind != CanvasBlockKind.Paragraph) b.Literal = false;
            CanvasMarkdown.Refresh(b, baseDir);
            Renumber(blocks);
            return true;
        }

        /// <summary>The list button: a paragraph becomes a list item; the same list kind again turns it back into a paragraph.</summary>
        public static bool ToggleList(IList<CanvasBlock> blocks, int i, bool numbered, string baseDir)
        {
            if (i < 0 || i >= blocks.Count) return false;
            var want = numbered ? CanvasBlockKind.Numbered : CanvasBlockKind.Bullet;
            return SetKind(blocks, i, blocks[i].Kind == want ? CanvasBlockKind.Paragraph : want, 0, baseDir);
        }

        /// <summary>Numbered items in a run (same level, no other block between) count up from the run's first number.</summary>
        public static void Renumber(IList<CanvasBlock> blocks)
        {
            var next = new Dictionary<int, int>();
            for (int i = 0; i < blocks.Count; i++)
            {
                var b = blocks[i];
                if (b.Kind == CanvasBlockKind.Numbered)
                {
                    int n;
                    if (next.TryGetValue(b.Level, out n)) b.Number = n; else if (b.Number < 0) b.Number = 1;
                    next[b.Level] = b.Number + 1;
                    foreach (var deeper in next.Keys.Where(l => l > b.Level).ToList()) next.Remove(deeper);
                }
                else if (b.Kind == CanvasBlockKind.Bullet) { foreach (var l in next.Keys.Where(l => l >= b.Level).ToList()) next.Remove(l); }
                else next.Clear();
            }
        }

        /// <summary>Deletes a block; its comments move to the block before it (or after it), so a comment is never lost silently.</summary>
        public static void Delete(IList<CanvasBlock> blocks, IList<CanvasComment> comments, int i)
        {
            if (i < 0 || i >= blocks.Count) return;
            int id = blocks[i].Id;
            blocks.RemoveAt(i);
            int heir = blocks.Count == 0 ? 0 : blocks[Math.Max(0, Math.Min(blocks.Count - 1, i - 1))].Id;
            if (comments != null) foreach (var c in comments) if (c.BlockId == id) c.BlockId = heir;
            Renumber(blocks);
        }

        /// <summary>The "more" menu's Clear: one empty paragraph, no comments.</summary>
        public static void Clear(IList<CanvasBlock> blocks, IList<CanvasComment> comments)
        {
            blocks.Clear();
            if (comments != null) comments.Clear();
            blocks.Add(NewText(blocks, CanvasBlockKind.Paragraph));
        }

        /// <summary>Replaces block i with whatever the markdown parses to (editing a table, rule or image as its source).</summary>
        public static int ReplaceWithMarkdown(IList<CanvasBlock> blocks, IList<CanvasComment> comments, int i, string markdown, string baseDir)
        {
            if (i < 0 || i >= blocks.Count) return -1;
            int oldId = blocks[i].Id, next = NextId(blocks);
            var parsed = CanvasMarkdown.Parse(markdown, baseDir);
            foreach (var p in parsed) p.Id = next++;
            blocks.RemoveAt(i);
            for (int k = 0; k < parsed.Count; k++) blocks.Insert(i + k, parsed[k]);
            int heir = parsed.Count > 0 ? parsed[0].Id : blocks.Count > 0 ? blocks[Math.Max(0, Math.Min(blocks.Count - 1, i - 1))].Id : 0;
            if (comments != null) foreach (var c in comments) if (c.BlockId == oldId) c.BlockId = heir;
            Renumber(blocks);
            return parsed.Count > 0 ? i : -1;
        }

        /// <summary>What Enter makes after a block: another item in a list, otherwise a paragraph.</summary>
        public static CanvasBlockKind NextKind(CanvasBlock b) { return b.Kind == CanvasBlockKind.Bullet || b.Kind == CanvasBlockKind.Numbered ? b.Kind : CanvasBlockKind.Paragraph; }
    }

    // ====================================================================== what a link may open
    public enum CanvasTargetKind { Web, Folder, File, Reveal }   // Reveal = a file that isn't safe to open: show it selected in Explorer

    public sealed class CanvasTarget
    {
        public CanvasTargetKind Kind;
        public string Value;             // the absolute URL or the full local path
        public override string ToString() { return Kind + ":" + Value; }
    }

    public static class CanvasLinks
    {
        public const long MaxImageBytes = 4 * 1024 * 1024;
        public const int MaxImagePixels = 4096 * 4096;

        // files the shell may open with their usual app: documents and pictures that can't run code by being opened
        static readonly HashSet<string> OpenTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { ".md", ".markdown", ".txt", ".log", ".csv", ".json", ".pdf", ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp", ".docx", ".xlsx", ".pptx", ".ics" };

        static readonly Regex DrivePathRx = new Regex(@"^[A-Za-z]:\\", RegexOptions.CultureInvariant);
        static readonly Regex SchemeRx = new Regex(@"^[A-Za-z][A-Za-z0-9+.\-]+:", RegexOptions.CultureInvariant);

        /// <summary>
        /// A link → what clicking it opens, or null when it may not open anything: http(s) URLs with a host; file:// URLs and
        /// paths (absolute, or relative to baseDir) to a folder or file that exists on a local drive. No other scheme, no UNC
        /// share, no device path, no alternate data stream. Files that aren't plain documents come back as Reveal.
        /// </summary>
        public static CanvasTarget Resolve(string link, string baseDir)
        {
            string l = (link ?? "").Trim();
            if (l.StartsWith("<") && l.EndsWith(">")) l = l.Substring(1, l.Length - 2).Trim();
            if (l.Length == 0 || l.Length > 2048) return null;
            Uri u;
            if (SchemeRx.IsMatch(l) && !DrivePathRx.IsMatch(l) && !Regex.IsMatch(l, @"^[A-Za-z]:/"))
            {
                if (!Uri.TryCreate(l, UriKind.Absolute, out u)) return null;
                if (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)
                    return string.IsNullOrEmpty(u.Host) || u.UserInfo.Length > 0 ? null : new CanvasTarget { Kind = CanvasTargetKind.Web, Value = u.AbsoluteUri };
                if (u.Scheme != Uri.UriSchemeFile || u.IsUnc || !string.IsNullOrEmpty(u.Host)) return null;
                return Local(u.LocalPath);
            }
            string p = l;
            try { p = Uri.UnescapeDataString(l); } catch { }
            if (!DrivePathRx.IsMatch(p.Replace('/', '\\')))
            {
                // relative: only against the doc's folder, never the process's current directory or a root-relative "\x"
                if (string.IsNullOrEmpty(baseDir) || p.StartsWith("/") || p.StartsWith("\\") || p.Contains(":")) return null;
                try { p = Path.Combine(baseDir, p.Replace('/', '\\')); } catch { return null; }
            }
            return Local(p);
        }

        static CanvasTarget Local(string path)
        {
            string full = LocalPath(path);
            if (full == null) return null;
            try
            {
                if (Directory.Exists(full)) return new CanvasTarget { Kind = CanvasTargetKind.Folder, Value = full };
                if (File.Exists(full))
                    return new CanvasTarget { Kind = OpenTypes.Contains(Path.GetExtension(full)) ? CanvasTargetKind.File : CanvasTargetKind.Reveal, Value = full };
            }
            catch { }
            return null;
        }

        /// <summary>A full path on a local drive letter (C:\…), or null: UNC shares, \\?\ device paths, wildcards and ":stream" are refused.</summary>
        public static string LocalPath(string path)
        {
            string p = (path ?? "").Trim().Replace('/', '\\');
            if (!DrivePathRx.IsMatch(p) || p.IndexOf(':', 2) >= 0 || p.IndexOfAny(new[] { '*', '?', '"', '<', '>', '|' }) >= 0) return null;
            try
            {
                string full = Path.GetFullPath(p);
                return DrivePathRx.IsMatch(full) && full.IndexOf(':', 2) < 0 ? full : null;
            }
            catch { return null; }
        }

        /// <summary>An image source → a local .png/.jpg/.jpeg file under MaxImageBytes, or null with a short reason. Never fetches anything.</summary>
        public static string ImagePath(string src, string baseDir, out string note)
        {
            note = null;
            string s = (src ?? "").Trim();
            if (Regex.IsMatch(s, @"^[A-Za-z][A-Za-z0-9+.\-]+://", RegexOptions.CultureInvariant) && !s.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            { note = "remote images aren't loaded"; return null; }
            var t = Resolve(s, baseDir);
            if (t == null || t.Kind == CanvasTargetKind.Web || t.Kind == CanvasTargetKind.Folder) { note = "not found on this PC"; return null; }
            string ext = Path.GetExtension(t.Value).ToLowerInvariant();
            if (ext != ".png" && ext != ".jpg" && ext != ".jpeg") { note = "only PNG and JPG images are shown"; return null; }
            try { if (new FileInfo(t.Value).Length > MaxImageBytes) { note = "bigger than " + (MaxImageBytes / (1024 * 1024)) + " MB"; return null; } }
            catch { note = "can't be read"; return null; }
            return t.Value;
        }

        /// <summary>The first bytes really are a PNG or a JPEG (a renamed file of another kind is never handed to the decoder).</summary>
        public static bool LooksLikeImage(byte[] b)
        {
            if (b == null || b.Length < 8) return false;
            bool png = b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47 && b[4] == 0x0D && b[5] == 0x0A && b[6] == 0x1A && b[7] == 0x0A;
            bool jpg = b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF;
            return png || jpg;
        }

        /// <summary>The bytes of a checked image (size cap, magic bytes), or null.</summary>
        public static byte[] ImageBytes(string path)
        {
            try
            {
                if (path == null || new FileInfo(path).Length > MaxImageBytes) return null;
                byte[] bytes = File.ReadAllBytes(path);
                return LooksLikeImage(bytes) ? bytes : null;
            }
            catch { return null; }
        }

        /// <summary>Loads a checked image (size cap, magic bytes, pixel cap) as a standalone Bitmap, or null.</summary>
        public static Bitmap LoadImage(string path)
        {
            var bytes = ImageBytes(path);
            if (bytes == null) return null;
            try
            {
                using (var ms = new MemoryStream(bytes))
                using (var img = Image.FromStream(ms, false, false))
                {
                    if ((long)img.Width * img.Height > MaxImagePixels || img.Width < 1 || img.Height < 1) return null;
                    return new Bitmap(img);   // a copy that doesn't need the stream
                }
            }
            catch { return null; }
        }

        /// <summary>Opens a resolved target off the UI thread: pages in the browser, folders in Explorer, files with their app,
        /// anything else selected in Explorer. Checked again right before opening (it may have changed since it was drawn).</summary>
        public static void Open(CanvasTarget t)
        {
            if (t == null) return;
            if (t.Kind == CanvasTargetKind.Web) { ResumeCard.OpenLink(t.Value); return; }
            var again = Resolve(t.Value, null);
            if (again == null || again.Kind == CanvasTargetKind.Web) return;
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    string q = "\"" + (again.Value.EndsWith("\\") ? again.Value + "." : again.Value) + "\"";
                    if (again.Kind == CanvasTargetKind.Folder) Process.Start(new ProcessStartInfo("explorer.exe", q) { UseShellExecute = true });
                    else if (again.Kind == CanvasTargetKind.File) Process.Start(new ProcessStartInfo(again.Value) { UseShellExecute = true });
                    else Process.Start(new ProcessStartInfo("explorer.exe", "/select," + q) { UseShellExecute = true });
                }
                catch { }
            });
        }

        /// <summary>How a target reads in a row: host + path for pages, the full path for local things.</summary>
        public static string Display(CanvasTarget t)
        {
            if (t == null) return null;
            if (t.Kind != CanvasTargetKind.Web) return t.Value;
            Uri u; return Uri.TryCreate(t.Value, UriKind.Absolute, out u) ? (u.Host + u.PathAndQuery).TrimEnd('/') : t.Value;
        }
    }

    // ====================================================================== the result list (stage 10's search results)
    public sealed class CanvasResult
    {
        public string Title, Snippet, Source, Hint;   // Hint = where a click goes (or why it goes nowhere)
        public CanvasTarget Target;                   // null = the row isn't clickable
    }

    public static class CanvasResults
    {
        public const int MaxItems = 200, MaxTitle = 160, MaxSnippet = 320, MaxSource = 24;

        /// <summary>Items → rows: trimmed and capped text, one line each (snippets keep words, lose line breaks), links checked.</summary>
        public static List<CanvasResult> Build(IEnumerable<CanvasItem> items, string baseDir)
        {
            var rows = new List<CanvasResult>();
            if (items == null) return rows;
            foreach (var it in items)
            {
                if (it == null) continue;
                if (rows.Count >= MaxItems) break;
                var t = string.IsNullOrEmpty(it.Link) ? null : CanvasLinks.Resolve(it.Link, baseDir);
                string title = Clean(it.Title, MaxTitle);
                if (title.Length == 0) title = t != null ? Clean(CanvasLinks.Display(t), MaxTitle) : Clean(it.Link, MaxTitle);
                if (title.Length == 0) title = "(untitled)";
                rows.Add(new CanvasResult
                {
                    Title = title, Snippet = Clean(it.Snippet, MaxSnippet), Source = Clean(it.Source, MaxSource), Target = t,
                    Hint = t != null ? CanvasLinks.Display(t) : string.IsNullOrEmpty(it.Link) ? null : "can't open this link"
                });
            }
            return rows;
        }

        public static string Clean(string s, int max)
        {
            string c = Regex.Replace(s ?? "", @"\s+", " ").Trim();
            return c.Length > max ? c.Substring(0, max - 1).TrimEnd() + "…" : c;
        }
    }

    // ====================================================================== standalone HTML export
    public static class CanvasHtml
    {
        static string E(string s) { return WebUtility.HtmlEncode(s ?? ""); }

        /// <summary>One self-contained HTML file: inline CSS, local images embedded (base64, same checks as the canvas), no scripts,
        /// no external links to assets. Only links CanvasLinks allows become &lt;a href&gt;; comments are a section at the end.</summary>
        public static string Build(CanvasDoc doc)
        {
            doc.EnsureBlocks();
            var sb = new StringBuilder();
            sb.Append("<!DOCTYPE html>\n<html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">")
              .Append("<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; img-src data:; style-src 'unsafe-inline'\">")
              .Append("<title>").Append(E(doc.Title)).Append("</title><style>")
              .Append("body{background:#0e0e0f;color:#d9d6d0;font:16px/1.65 'Segoe UI',system-ui,sans-serif;margin:0}")
              .Append("main{max-width:720px;margin:0 auto;padding:56px 24px 96px}h1,h2,h3,h4,h5,h6{font-family:Georgia,serif;font-weight:400;color:#f2efea;line-height:1.25}")
              .Append("a{color:#f0a060}code{font-family:Consolas,monospace;background:#1c1c1e;border-radius:4px;padding:1px 4px}")
              .Append("pre{background:#1a1a1c;border-radius:10px;padding:14px;overflow:auto}pre code{background:none;padding:0}")
              .Append("blockquote{border-left:3px solid #3a3a3d;margin:0;padding-left:14px;color:#bdb9b2}hr{border:0;border-top:1px solid #2c2c2f}")
              .Append("table{border-collapse:collapse;width:100%}th,td{border:1px solid #2c2c2f;padding:6px 10px;text-align:left}th{background:#1a1a1c}")
              .Append(".chips span{display:inline-block;background:#1f1f21;border-radius:999px;padding:2px 10px;margin-right:6px;font-size:13px;color:#a7a39c}")
              .Append(".comments{margin-top:48px;border-top:1px solid #2c2c2f;font-size:14px}.comments li{margin:8px 0}img{max-width:100%;border-radius:8px}")
              .Append("</style></head><body><main>\n");
            sb.Append("<div class=\"chips\"><span>").Append(E(doc.Created.ToString("MMM d, yyyy", CultureInfo.InvariantCulture))).Append("</span><span>").Append(E(doc.AuthorLabel)).Append("</span></div>\n");
            sb.Append("<h1>").Append(E(doc.Title)).Append("</h1>\n");
            var blocks = doc.Blocks;
            for (int i = 0; i < blocks.Count; i++)
            {
                var b = blocks[i];
                switch (b.Kind)
                {
                    case CanvasBlockKind.Heading: { int h = Math.Min(6, b.Level + 1); sb.Append("<h").Append(h).Append('>').Append(Spans(b.Spans)).Append("</h").Append(h).Append(">\n"); break; }
                    case CanvasBlockKind.Paragraph: sb.Append("<p>").Append(Spans(b.Spans)).Append("</p>\n"); break;
                    case CanvasBlockKind.Quote: sb.Append("<blockquote><p>").Append(Spans(b.Spans)).Append("</p></blockquote>\n"); break;
                    case CanvasBlockKind.Bullet:
                    case CanvasBlockKind.Numbered:
                    {
                        bool num = b.Kind == CanvasBlockKind.Numbered;
                        sb.Append(num ? "<ol start=\"" + b.Number + "\">" : "<ul>");
                        while (true)
                        {
                            sb.Append("<li style=\"margin-left:").Append(blocks[i].Level * 22).Append("px\">").Append(Spans(blocks[i].Spans)).Append("</li>");
                            if (i + 1 < blocks.Count && blocks[i + 1].Kind == b.Kind) i++; else break;
                        }
                        sb.Append(num ? "</ol>\n" : "</ul>\n");
                        break;
                    }
                    case CanvasBlockKind.Code: sb.Append("<pre><code>").Append(E(b.Raw)).Append("</code></pre>\n"); break;
                    case CanvasBlockKind.Rule: sb.Append("<hr>\n"); break;
                    case CanvasBlockKind.Image:
                    {
                        var bytes = b.ImagePath != null ? CanvasLinks.ImageBytes(b.ImagePath) : null;
                        if (bytes != null) sb.Append("<p><img alt=\"").Append(E(b.Alt)).Append("\" src=\"data:image/").Append(bytes[0] == 0x89 ? "png" : "jpeg").Append(";base64,").Append(Convert.ToBase64String(bytes)).Append("\"></p>\n");
                        else sb.Append("<p><em>[image: ").Append(E(b.Alt)).Append(" — ").Append(E(b.ImageNote ?? "not shown")).Append("]</em></p>\n");
                        break;
                    }
                    case CanvasBlockKind.Table:
                    {
                        sb.Append("<table>");
                        for (int r = 0; r < b.Rows.Count; r++)
                        {
                            sb.Append("<tr>");
                            foreach (var c in b.Rows[r]) sb.Append(r == 0 ? "<th>" : "<td>").Append(Spans(CanvasMarkdown.ParseInline(c, doc.BaseDir))).Append(r == 0 ? "</th>" : "</td>");
                            sb.Append("</tr>");
                        }
                        sb.Append("</table>\n");
                        break;
                    }
                }
            }
            var rows = doc.Results();
            if (rows.Count > 0)
            {
                sb.Append("<h2>Results</h2><ul>");
                foreach (var r in rows)
                    sb.Append("<li>").Append(Link(r.Target, E(r.Title))).Append(r.Snippet.Length > 0 ? " — " + E(r.Snippet) : "").Append(r.Source.Length > 0 ? " <em>(" + E(r.Source) + ")</em>" : "").Append("</li>");
                sb.Append("</ul>\n");
            }
            if (doc.Comments != null && doc.Comments.Count > 0)
            {
                sb.Append("<section class=\"comments\"><h3>Comments</h3><ul>");
                foreach (var c in doc.Comments)
                {
                    var on = blocks.FirstOrDefault(x => x.Id == c.BlockId);
                    sb.Append("<li><strong>").Append(E(c.Author)).Append("</strong> ").Append(E(c.Date)).Append(on != null ? " · on “" + E(CanvasResults.Clean(on.PlainText, 60)) + "”" : "")
                      .Append("<br>").Append(E(c.Text).Replace("\n", "<br>")).Append("</li>");
                }
                sb.Append("</ul></section>\n");
            }
            sb.Append("</main></body></html>\n");
            return sb.ToString();
        }

        static string Link(CanvasTarget t, string inner)
        {
            if (t == null) return inner;
            string href = t.Kind == CanvasTargetKind.Web ? t.Value : new Uri(t.Value).AbsoluteUri;
            return "<a href=\"" + E(href) + "\">" + inner + "</a>";
        }

        static string Spans(IEnumerable<CanvasSpan> spans)
        {
            var sb = new StringBuilder();
            foreach (var s in spans)
            {
                string t = E(s.Text).Replace("\n", "<br>");
                if (s.Code) t = "<code>" + t + "</code>";
                if (s.Italic) t = "<em>" + t + "</em>";
                if (s.Bold) t = "<strong>" + t + "</strong>";
                if (s.Link != null) t = Link(s.Target, t);
                sb.Append(t);
            }
            return sb.ToString();
        }
    }
}
