// CanvasCard.cs — the canvas window: a black, Claude-Doc-style editable document over the pure model in Canvas.cs.
// Why a block editor and not a RichTextBox: RichTextBox speaks RTF, and turning RTF back into markdown loses or invents
// formatting (lists, tables, code fences, our comment anchors). Here the document is drawn by one owner-drawn surface from
// the block model, and only the block you click becomes a plain TextBox holding that block's own markdown ("**Label:** text",
// or a table's pipe rows). Commit → the block's markdown changes → the whole doc is serialized again (CanvasDoc.Sync), so
// markdown stays the source of truth and every edit round-trips through the tested parser/serializer.
// Focus: the window opens without activating (ShowWithoutActivation), so whatever you were typing into keeps the keyboard;
// until you click into it, Esc is noticed by polling (as on ResumeCard). Once you're in it, it's a normal window: Esc leaves
// the block you're editing, a second Esc closes. Ctrl+S saves a /canvas file doc; nothing is ever written anywhere else
// unless you pick Share → Export.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace Milo
{
    public class CanvasCard : Form
    {
        // ------------------------------------------------------------------ palette (black, light text, one orange accent)
        internal static readonly Color Bg = Color.FromArgb(14, 14, 15), PanelBg = Color.FromArgb(21, 21, 23), Ink = Color.FromArgb(242, 239, 234),
            Body = Color.FromArgb(214, 210, 203), Hint = Color.FromArgb(138, 134, 128), Line = Color.FromArgb(44, 44, 47), ChipBg = Color.FromArgb(31, 31, 33),
            CodeBg = Color.FromArgb(26, 26, 28), LinkInk = Color.FromArgb(240, 160, 96), Orange = Color.FromArgb(255, 122, 26), Hover = Color.FromArgb(28, 28, 31);

        /// <summary>Milo's active skin for the little face in the corner (set by Pet; null = his own look).</summary>
        public static Func<Skin> SkinSource;

        internal readonly CanvasDoc Doc;
        internal readonly float K;
        internal readonly string User;
        internal readonly string Serif, Sans, Mono;
        readonly Dictionary<string, Font> fonts = new Dictionary<string, Font>();
        readonly TopBar top;
        internal readonly DocSurface Surface;
        readonly OutlineBar outline;
        readonly CommentsPane comments;
        readonly Timer poll = new Timer { Interval = 50 };
        readonly Stopwatch clock = Stopwatch.StartNew();
        bool activatedOnce, escWasDown;
        internal bool Editing;
        internal string Status; internal long StatusUntil;

        public CanvasCard(CanvasDoc doc, float dpiScale, string userName)
        {
            Doc = doc ?? CanvasDoc.FromText("");
            Doc.EnsureBlocks();
            if (Doc.Blocks.Count == 0) Doc.Blocks.Add(CanvasEdit.NewText(Doc.Blocks, CanvasBlockKind.Paragraph));
            K = Math.Max(1f, dpiScale);
            User = string.IsNullOrEmpty(userName) ? "You" : userName;
            Serif = Pick("Georgia", "Cambria", "Times New Roman"); Sans = Pick("Segoe UI", "Arial"); Mono = Pick("Cascadia Mono", "Consolas");
            Editing = Doc.Author != null;   // your own docs open ready to type; what Milo made (e.g. search results) opens to read

            Text = "Milo · " + (string.IsNullOrEmpty(Doc.Title) ? "Canvas" : Doc.Title);
            BackColor = Bg; ForeColor = Body; KeyPreview = true; ShowInTaskbar = true; StartPosition = FormStartPosition.Manual;
            Font = F(Sans, 13, false, false);
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            Surface = new DocSurface(this) { Dock = DockStyle.Fill };
            top = new TopBar(this) { Dock = DockStyle.Top, Height = Px(52) };
            outline = new OutlineBar(this) { Dock = DockStyle.Left, Width = Px(210) };
            comments = new CommentsPane(this) { Dock = DockStyle.Right, Width = Px(300), Visible = false };
            Controls.Add(Surface); Controls.Add(outline); Controls.Add(comments); Controls.Add(top);   // Fill first: it docks last
            poll.Tick += delegate { Poll(); };
        }

        internal int Px(float v) { return (int)Math.Round(v * K); }

        static string Pick(params string[] names)
        {
            foreach (var n in names)
                if (FontFamily.Families.Any(f => string.Equals(f.Name, n, StringComparison.OrdinalIgnoreCase))) return n;
            return FontFamily.GenericSansSerif.Name;
        }

        internal Font F(string family, float px, bool bold, bool italic, bool underline = false)
        {
            string key = family + "|" + px + "|" + bold + italic + underline;
            Font f;
            if (!fonts.TryGetValue(key, out f))
            {
                var st = (bold ? FontStyle.Bold : 0) | (italic ? FontStyle.Italic : 0) | (underline ? FontStyle.Underline : 0);
                f = new Font(family, px * K, st, GraphicsUnit.Pixel);
                fonts[key] = f;
            }
            return f;
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try { int on = 1; DwmSetWindowAttribute(Handle, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref on, 4); } catch { }   // a dark title bar
        }

        // ================================================================== show / close
        /// <summary>About 72 % × 86 % of the work area it opens on, centered there, without taking the keyboard.</summary>
        public void ShowOn(Rectangle work)
        {
            int w = Math.Min(work.Width - Px(16), Math.Max(Px(760), (int)(work.Width * 0.72f)));
            int h = Math.Min(work.Height - Px(16), Math.Max(Px(520), (int)(work.Height * 0.86f)));
            Bounds = new Rectangle(work.Left + (work.Width - w) / 2, work.Top + (work.Height - h) / 2, w, h);
            escWasDown = (Native.GetAsyncKeyState(0x1B) & 0x8000) != 0;
            Show();
            Native.SetWindowPos(Handle, IntPtr.Zero /* HWND_TOP */, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            poll.Start();
        }

        protected override void OnActivated(EventArgs e) { base.OnActivated(e); activatedOnce = true; }

        // before you've clicked into it, the canvas has no focus: Esc is noticed by polling (it still reaches your app too)
        void Poll()
        {
            if (Status != null && Environment.TickCount > StatusUntil) { Status = null; top.Invalidate(); }
            if (activatedOnce) return;
            bool esc = (Native.GetAsyncKeyState(0x1B) & 0x8000) != 0;
            if (esc && !escWasDown && clock.Elapsed.TotalSeconds > 0.3) { Close(); return; }
            escWasDown = esc;
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            if (outline != null) outline.Visible = ClientSize.Width >= Px(980) && CanvasMarkdown.Outline(Doc.Blocks).Count > 0;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape)
            {
                e.Handled = e.SuppressKeyPress = true;
                if (Surface.IsEditing) Surface.CommitEdit(); else Close();
                return;
            }
            if (e.Control && e.KeyCode == Keys.S) { e.Handled = e.SuppressKeyPress = true; Save(); return; }
            base.OnKeyDown(e);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (Surface.IsEditing) Surface.CommitEdit();
            if (Doc.FilePath != null && Doc.Dirty && e.CloseReason == CloseReason.UserClosing)
            {
                var r = MessageBox.Show(this, "Save your changes to " + Path.GetFileName(Doc.FilePath) + "?\n\n(If you don't, they stay in memory: /canvas brings them back until Milo restarts.)",
                                        "Milo · canvas", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
                if (r == DialogResult.Cancel) { e.Cancel = true; return; }
                if (r == DialogResult.Yes && !Save()) { e.Cancel = true; return; }
            }
            base.OnFormClosing(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            poll.Stop(); poll.Dispose();
            Surface.FreeImages();
            base.OnFormClosed(e);
            foreach (var f in fonts.Values) f.Dispose();
        }

        // ================================================================== actions (top bar, toolbar, menus)
        /// <summary>After any change: markdown re-serialized, everything redrawn.</summary>
        internal void Changed()
        {
            Doc.Sync();
            Surface.Relayout();
            outline.Invalidate(); top.Invalidate(); comments.Rebuild();
            PerformLayout();
        }

        internal void Flash(string s) { Status = s; StatusUntil = Environment.TickCount + 4000; top.Invalidate(); }

        internal void SetEditing(bool on)
        {
            if (!on && Surface.IsEditing) Surface.CommitEdit();
            Editing = on; Surface.Relayout(); top.Invalidate();
        }

        internal void ToggleComments() { comments.Visible = !comments.Visible; comments.Rebuild(); top.Invalidate(); }
        internal bool CommentsOpen { get { return comments.Visible; } }

        internal bool Save()
        {
            if (Doc.FilePath == null) { Flash("This canvas lives in memory. Share → Export saves a copy."); return false; }
            if (Surface.IsEditing) Surface.CommitEdit();
            string err = Doc.Save();
            if (err != null) { MessageBox.Show(this, err, "Milo · canvas", MessageBoxButtons.OK, MessageBoxIcon.Warning); return false; }
            Surface.Happy(); Flash("Saved " + Path.GetFileName(Doc.FilePath)); top.Invalidate();
            return true;
        }

        internal void Export()
        {
            if (Surface.IsEditing) Surface.CommitEdit();
            string name = Regex.Replace(string.IsNullOrEmpty(Doc.Title) ? "canvas" : Path.GetFileNameWithoutExtension(Doc.Title), @"[\\/:*?""<>|]+", " ").Trim();
            using (var d = new SaveFileDialog { Filter = "Markdown (*.md)|*.md|Web page, self-contained (*.html)|*.html", FileName = name.Length > 0 ? name : "canvas", AddExtension = true, OverwritePrompt = true })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                string path = CanvasLinks.LocalPath(d.FileName);
                if (path == null) { MessageBox.Show(this, "Export saves to this PC's drives only.", "Milo · canvas"); return; }
                try
                {
                    bool html = path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".htm", StringComparison.OrdinalIgnoreCase);
                    File.WriteAllText(path, html ? CanvasHtml.Build(Doc) : Doc.ExportMarkdown(), new UTF8Encoding(false));
                    Flash("Exported to " + Path.GetFileName(path));
                }
                catch (Exception ex) { MessageBox.Show(this, "Couldn't export: " + ex.Message, "Milo · canvas"); }
            }
        }

        internal void CopyMarkdown()
        {
            if (Surface.IsEditing) Surface.CommitEdit();
            try { Clipboard.SetText(Doc.ExportMarkdown()); Flash("Markdown copied"); } catch (Exception ex) { Flash("Couldn't copy: " + ex.Message); }
        }

        internal void ClearAll()
        {
            if (MessageBox.Show(this, "Clear everything on this canvas, comments included?" + (Doc.FilePath != null ? "\nThe file itself only changes if you Save." : ""),
                                "Milo · canvas", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
            if (Surface.IsEditing) Surface.CancelEdit();
            CanvasEdit.Clear(Doc.Blocks, Doc.Comments);
            Surface.Selected = 0;
            Changed();
        }

        internal void AddComment(string text)
        {
            text = (text ?? "").Trim();
            if (text.Length == 0) return;
            var b = Surface.Selected >= 0 && Surface.Selected < Doc.Blocks.Count ? Doc.Blocks[Surface.Selected] : Doc.Blocks.FirstOrDefault();
            Doc.Comments.Add(new CanvasComment { BlockId = b != null ? b.Id : 0, Author = User, Date = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Text = text });
            Changed();
        }

        internal void RemoveComment(CanvasComment c) { Doc.Comments.Remove(c); Changed(); }

        internal void JumpToBlock(int i) { Surface.Selected = i; Surface.ScrollToBlock(i); }

        // the toolbar and menus act on the selected block (the one you're editing, or last clicked)
        internal void Apply(Func<int, bool> op, bool reEdit)
        {
            int i = Surface.Selected;
            bool was = Surface.IsEditing;
            if (was) Surface.CommitEdit();
            i = Math.Max(-1, Math.Min(Doc.Blocks.Count - 1, Surface.Selected >= 0 ? Surface.Selected : i));
            if (!op(i)) return;
            Changed();
            if (reEdit && was && Surface.Selected >= 0) Surface.BeginEdit(Surface.Selected, -1);
        }

        internal void SetKind(CanvasBlockKind kind, int level) { Apply(i => CanvasEdit.SetKind(Doc.Blocks, i, kind, level, Doc.BaseDir), true); }
        internal void ToggleList(bool numbered) { Apply(i => CanvasEdit.ToggleList(Doc.Blocks, i, numbered, Doc.BaseDir), true); }

        internal void Insert(CanvasBlock b, bool edit)
        {
            if (b == null) return;
            Apply(i => { Surface.Selected = CanvasEdit.InsertAfter(Doc.Blocks, i, b); return true; }, false);
            if (edit && Editing) Surface.BeginEdit(Surface.Selected, 0);
            else Surface.ScrollToBlock(Surface.Selected);
        }

        internal void InsertImage()
        {
            using (var d = new OpenFileDialog { Filter = "Images (*.png;*.jpg;*.jpeg)|*.png;*.jpg;*.jpeg", Title = "An image from this PC" })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                string err;
                var img = CanvasEdit.NewImage(Doc.Blocks, d.FileName, Doc.BaseDir, out err);
                if (img == null) { MessageBox.Show(this, err, "Milo · canvas"); return; }
                Insert(img, false);
            }
        }

        internal ContextMenuStrip DarkMenu(params object[] items)
        {
            var m = new ContextMenuStrip { Renderer = new ToolStripProfessionalRenderer(new DarkColors()), ShowImageMargin = false, BackColor = PanelBg, ForeColor = Ink, Font = F(Sans, 13, false, false) };
            for (int i = 0; i + 1 < items.Length; i += 2)
            {
                string label = (string)items[i]; var act = items[i + 1] as Action;
                if (label == "-") { m.Items.Add(new ToolStripSeparator()); continue; }
                var it = new ToolStripMenuItem(label) { ForeColor = act != null ? Ink : Hint, Enabled = act != null, Padding = new Padding(4, 3, 4, 3) };
                if (act != null) it.Click += delegate { act(); };
                m.Items.Add(it);
            }
            m.Closed += delegate { BeginInvoke((Action)m.Dispose); };
            return m;
        }

        internal void ShareMenu(Control c, Point at)
        {
            DarkMenu("Export Markdown or HTML…", (Action)Export, "Copy as Markdown", (Action)CopyMarkdown,
                 "-", null, "Local only — nothing is uploaded or shared", null).Show(c, at);
        }

        internal void MoreMenu(Control c, Point at)
        {
            DarkMenu("Export…", (Action)Export, "Copy as Markdown", (Action)CopyMarkdown, "-", null, "Clear…", (Action)ClearAll).Show(c, at);
        }

        internal void AddMenu(Control c, Point at)
        {
            DarkMenu("Table", (Action)delegate { Insert(CanvasEdit.NewTable(Doc.Blocks), false); },
                 "Divider", (Action)delegate { Insert(new CanvasBlock { Id = CanvasEdit.NextId(Doc.Blocks), Kind = CanvasBlockKind.Rule }, false); },
                 "Image from a file on this PC…", (Action)InsertImage,
                 "Code block", (Action)delegate { Insert(new CanvasBlock { Id = CanvasEdit.NextId(Doc.Blocks), Kind = CanvasBlockKind.Code, Raw = "" }, true); }).Show(c, at);
        }

        internal void TypeMenu(Control c, Point at)
        {
            DarkMenu("Paragraph", (Action)delegate { SetKind(CanvasBlockKind.Paragraph, 0); },
                 "Heading 1", (Action)delegate { SetKind(CanvasBlockKind.Heading, 1); },
                 "Heading 2", (Action)delegate { SetKind(CanvasBlockKind.Heading, 2); },
                 "Heading 3", (Action)delegate { SetKind(CanvasBlockKind.Heading, 3); },
                 "Code", (Action)delegate { SetKind(CanvasBlockKind.Code, 0); },
                 "Quote", (Action)delegate { SetKind(CanvasBlockKind.Quote, 0); }).Show(c, at);
        }

        internal static string KindLabel(CanvasBlock b)
        {
            if (b == null) return "Paragraph";
            switch (b.Kind)
            {
                case CanvasBlockKind.Heading: return "Heading " + Math.Min(6, b.Level);
                case CanvasBlockKind.Bullet: return "Bullet list";
                case CanvasBlockKind.Numbered: return "Numbered list";
                case CanvasBlockKind.Quote: return "Quote";
                case CanvasBlockKind.Code: return "Code";
                case CanvasBlockKind.Table: return "Table";
                case CanvasBlockKind.Image: return "Image";
                case CanvasBlockKind.Rule: return "Divider";
                default: return "Paragraph";
            }
        }

        sealed class DarkColors : ProfessionalColorTable
        {
            public override Color ToolStripDropDownBackground { get { return PanelBg; } }
            public override Color MenuBorder { get { return Line; } }
            public override Color MenuItemBorder { get { return Hover; } }
            public override Color MenuItemSelected { get { return Hover; } }
            public override Color SeparatorDark { get { return Line; } }
            public override Color SeparatorLight { get { return PanelBg; } }
            public override Color ImageMarginGradientBegin { get { return PanelBg; } }
            public override Color ImageMarginGradientMiddle { get { return PanelBg; } }
            public override Color ImageMarginGradientEnd { get { return PanelBg; } }
        }

        internal static GraphicsPath Pill(RectangleF r) { return Renderer.RoundRect(r.X, r.Y, r.Width, r.Height, r.Height / 2); }

        internal static void Prep(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        }

        internal static readonly StringFormat Typo = MakeTypo(true), Wrap = MakeTypo(false);
        static StringFormat MakeTypo(bool nowrap)
        {
            var f = (StringFormat)StringFormat.GenericTypographic.Clone();
            f.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces | (nowrap ? StringFormatFlags.NoWrap : 0);
            if (nowrap) f.Trimming = StringTrimming.EllipsisCharacter; else f.Trimming = StringTrimming.EllipsisWord;
            return f;
        }

        // ====================================================================== the top bar
        sealed class TopBar : Control
        {
            readonly CanvasCard o;
            RectangleF rEdit, rComments, rSave, rShare;
            public TopBar(CanvasCard owner)
            {
                o = owner;
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
                SetStyle(ControlStyles.Selectable, false);
                BackColor = Bg;
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics; Prep(g);
                g.Clear(Bg);
                float mid = Height / 2f, x = o.Px(16), ph = o.Px(30);
                var f = o.F(o.Sans, 13, false, false);

                // Editing toggle: a small switch + the word
                float tw = g.MeasureString("Editing", f, PointF.Empty, Typo).Width;
                rEdit = new RectangleF(x, mid - ph / 2, tw + o.Px(58), ph);
                using (var p = Pill(rEdit)) using (var b = new SolidBrush(ChipBg)) g.FillPath(b, p);
                var track = new RectangleF(rEdit.X + o.Px(10), mid - o.Px(8), o.Px(28), o.Px(16));
                using (var p = Pill(track)) using (var b = new SolidBrush(o.Editing ? Orange : Color.FromArgb(70, 70, 74))) g.FillPath(b, p);
                float kx = o.Editing ? track.Right - o.Px(14) : track.X + o.Px(2);
                using (var b = new SolidBrush(Ink)) g.FillEllipse(b, kx, track.Y + o.Px(2), o.Px(12), o.Px(12));
                using (var b = new SolidBrush(o.Editing ? Ink : Hint)) g.DrawString("Editing", f, b, track.Right + o.Px(8), mid - f.GetHeight(g) / 2, Typo);
                x = rEdit.Right + o.Px(8);

                int n = o.Doc.Comments != null ? o.Doc.Comments.Count : 0;
                string cl = n > 0 ? "Comments  " + n : "Comments";
                rComments = Button(g, cl, x, mid, ph, o.CommentsOpen);
                // the bubble icon in front of the label
                using (var pen = new Pen(o.CommentsOpen ? Ink : Hint, Math.Max(1.2f, o.K * 1.3f)))
                using (var p = Renderer.RoundRect(rComments.X + o.Px(10), mid - o.Px(6), o.Px(13), o.Px(10), o.Px(3)))
                { g.DrawPath(pen, p); g.DrawLine(pen, rComments.X + o.Px(13), mid + o.Px(4), rComments.X + o.Px(12), mid + o.Px(8)); }

                // right side: Share, and Save for a file doc
                float rx = Width - o.Px(16);
                var fs = o.F(o.Sans, 13, true, false);
                float sw = g.MeasureString("Share", fs, PointF.Empty, Typo).Width + o.Px(28);
                rShare = new RectangleF(rx - sw, mid - ph / 2, sw, ph);
                using (var p = Pill(rShare)) using (var b = new SolidBrush(Ink)) g.FillPath(b, p);
                using (var b = new SolidBrush(Bg)) g.DrawString("Share", fs, b, rShare.X + o.Px(14), mid - fs.GetHeight(g) / 2, Typo);
                rx = rShare.X - o.Px(8);
                rSave = RectangleF.Empty;
                if (o.Doc.FilePath != null)
                {
                    string sl = o.Doc.Dirty ? "Save" : "Saved";
                    float w = g.MeasureString(sl, f, PointF.Empty, Typo).Width + o.Px(28) + (o.Doc.Dirty ? o.Px(10) : 0);
                    rSave = new RectangleF(rx - w, mid - ph / 2, w, ph);
                    using (var p = Pill(rSave)) using (var b = new SolidBrush(ChipBg)) g.FillPath(b, p);
                    float lx = rSave.X + o.Px(14);
                    if (o.Doc.Dirty) { using (var b = new SolidBrush(Orange)) g.FillEllipse(b, lx, mid - o.Px(3), o.Px(6), o.Px(6)); lx += o.Px(10); }
                    using (var b = new SolidBrush(o.Doc.Dirty ? Ink : Hint)) g.DrawString(sl, f, b, lx, mid - f.GetHeight(g) / 2, Typo);
                    rx = rSave.X - o.Px(12);
                }
                if (o.Status != null)
                {
                    var fh = o.F(o.Sans, 12, false, false);
                    float left = rComments.Right + o.Px(16);
                    using (var b = new SolidBrush(Hint)) g.DrawString(o.Status, fh, b, new RectangleF(left, mid - fh.GetHeight(g) / 2, Math.Max(10, rx - left), fh.GetHeight(g) + 2), Typo);
                }
                using (var pen = new Pen(Line, Math.Max(1, o.K))) g.DrawLine(pen, 0, Height - 1, Width, Height - 1);
            }

            RectangleF Button(Graphics g, string label, float x, float mid, float ph, bool on)
            {
                var f = o.F(o.Sans, 13, false, false);
                float w = g.MeasureString(label, f, PointF.Empty, Typo).Width + o.Px(44);
                var r = new RectangleF(x, mid - ph / 2, w, ph);
                using (var p = Pill(r)) using (var b = new SolidBrush(on ? Hover : ChipBg)) g.FillPath(b, p);
                using (var b = new SolidBrush(on ? Ink : Body)) g.DrawString(label, f, b, r.X + o.Px(30), mid - f.GetHeight(g) / 2, Typo);
                return r;
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                Cursor = rEdit.Contains(e.Location) || rComments.Contains(e.Location) || rShare.Contains(e.Location) || rSave.Contains(e.Location) ? Cursors.Hand : Cursors.Default;
            }

            protected override void OnMouseUp(MouseEventArgs e)
            {
                base.OnMouseUp(e);
                if (e.Button != MouseButtons.Left) return;
                if (rEdit.Contains(e.Location)) o.SetEditing(!o.Editing);
                else if (rComments.Contains(e.Location)) o.ToggleComments();
                else if (rSave.Contains(e.Location)) o.Save();
                else if (rShare.Contains(e.Location)) o.ShareMenu(this, new Point((int)rShare.X, (int)rShare.Bottom + o.Px(4)));
            }
        }

        // ====================================================================== the outline down the left edge
        sealed class OutlineBar : Control
        {
            readonly CanvasCard o;
            readonly List<Tuple<RectangleF, int>> rows = new List<Tuple<RectangleF, int>>();
            int hover = -1;
            public OutlineBar(CanvasCard owner)
            {
                o = owner;
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
                SetStyle(ControlStyles.Selectable, false);
                BackColor = Bg;
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                var g = e.Graphics; Prep(g); g.Clear(Bg);
                rows.Clear();
                var heads = CanvasMarkdown.Outline(o.Doc.Blocks);
                float y = o.Px(40), x = o.Px(22);
                int current = o.Surface.CurrentHeading();
                var f = o.F(o.Sans, 12, false, false); float lh = o.Px(24);
                foreach (var h in heads)
                {
                    if (y + lh > Height - o.Px(16)) break;
                    float ind = Math.Min(3, h.Item2 - 1) * o.Px(12);
                    var r = new RectangleF(x, y, Width - x - o.Px(14), lh);
                    bool cur = h.Item1 == current;
                    // a thin tick per section, longer for the one you're reading
                    using (var b = new SolidBrush(cur ? Orange : Line)) g.FillRectangle(b, x - o.Px(10), y + lh / 2 - o.Px(1), cur ? o.Px(6) : o.Px(4), Math.Max(1, o.Px(2)));
                    if (hover == rows.Count) using (var p = Renderer.RoundRect(r.X - o.Px(2), r.Y, r.Width, r.Height, o.Px(6))) using (var b = new SolidBrush(Hover)) g.FillPath(b, p);
                    using (var b = new SolidBrush(cur ? Ink : Hint)) g.DrawString(h.Item3, f, b, new RectangleF(r.X + ind + o.Px(4), r.Y + (lh - f.GetHeight(g)) / 2, r.Width - ind - o.Px(6), f.GetHeight(g) + 2), Typo);
                    rows.Add(Tuple.Create(r, h.Item1));
                    y += lh;
                }
            }

            protected override void OnMouseMove(MouseEventArgs e)
            {
                base.OnMouseMove(e);
                int h = rows.FindIndex(r => r.Item1.Contains(e.Location));
                if (h != hover) { hover = h; Invalidate(); }
                Cursor = h >= 0 ? Cursors.Hand : Cursors.Default;
            }
            protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); if (hover >= 0) { hover = -1; Invalidate(); } }
            protected override void OnMouseUp(MouseEventArgs e)
            {
                base.OnMouseUp(e);
                int h = rows.FindIndex(r => r.Item1.Contains(e.Location));
                if (h >= 0) o.JumpToBlock(rows[h].Item2);
            }
        }

        // ====================================================================== comments (local only)
        sealed class CommentsPane : Panel
        {
            readonly CanvasCard o;
            readonly FlowLayoutPanel list;
            readonly TextBox input;
            readonly Button add;
            public CommentsPane(CanvasCard owner)
            {
                o = owner; BackColor = PanelBg; Padding = new Padding(o.Px(14), o.Px(12), o.Px(14), o.Px(12));
                list = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, BackColor = PanelBg };
                var bottom = new Panel { Dock = DockStyle.Bottom, Height = o.Px(118), BackColor = PanelBg };
                input = new TextBox { Multiline = true, Dock = DockStyle.Top, Height = o.Px(70), BackColor = ChipBg, ForeColor = Ink, BorderStyle = BorderStyle.None, Font = o.F(o.Sans, 13, false, false) };
                add = new Button { Text = "Comment on the selected block", Dock = DockStyle.Bottom, Height = o.Px(34), FlatStyle = FlatStyle.Flat, BackColor = ChipBg, ForeColor = Ink, Font = o.F(o.Sans, 12.5f, false, false) };
                add.FlatAppearance.BorderColor = Line;
                add.Click += delegate { o.AddComment(input.Text); input.Text = ""; };
                bottom.Controls.Add(input); bottom.Controls.Add(add);
                var head = new Label { Text = "Comments · on this PC only", Dock = DockStyle.Top, Height = o.Px(34), ForeColor = Ink, Font = o.F(o.Serif, 16, false, false), BackColor = PanelBg };
                Controls.Add(list); Controls.Add(bottom); Controls.Add(head);
            }

            public void Rebuild()
            {
                if (!Visible) return;
                list.SuspendLayout();
                foreach (Control c in list.Controls.Cast<Control>().ToList()) c.Dispose();
                list.Controls.Clear();
                int w = Math.Max(80, list.ClientSize.Width - o.Px(24));
                if (o.Doc.Comments.Count == 0)
                    list.Controls.Add(new Label { AutoSize = true, MaximumSize = new Size(w, 0), ForeColor = Hint, Text = "No comments yet. Click a block, write below, and press the button. Comments are saved in the file as hidden <!-- --> notes and in exports.", Margin = new Padding(0, o.Px(6), 0, 0) });
                foreach (var c in o.Doc.Comments)
                {
                    var cm = c;
                    int bi = o.Doc.Blocks.FindIndex(b => b.Id == cm.BlockId);
                    string on = bi >= 0 ? CanvasResults.Clean(o.Doc.Blocks[bi].PlainText, 50) : "";
                    var card = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, BackColor = ChipBg, Padding = new Padding(o.Px(10)), Margin = new Padding(0, 0, 0, o.Px(8)), Width = w };
                    card.Controls.Add(new Label { AutoSize = true, MaximumSize = new Size(w - o.Px(20), 0), ForeColor = Ink, Font = o.F(o.Sans, 12, true, false), Text = (cm.Author ?? "") + "  ·  " + (cm.Date ?? "") });
                    if (on.Length > 0) card.Controls.Add(new Label { AutoSize = true, MaximumSize = new Size(w - o.Px(20), 0), ForeColor = Hint, Font = o.F(o.Sans, 11.5f, false, true), Text = "on “" + on + "”" });
                    card.Controls.Add(new Label { AutoSize = true, MaximumSize = new Size(w - o.Px(20), 0), ForeColor = Body, Text = cm.Text, Margin = new Padding(0, o.Px(4), 0, o.Px(4)) });
                    var rm = new LinkLabel { AutoSize = true, Text = "Remove", LinkColor = Hint, ActiveLinkColor = Orange, LinkBehavior = LinkBehavior.HoverUnderline };
                    rm.LinkClicked += delegate { o.RemoveComment(cm); };
                    card.Controls.Add(rm);
                    EventHandler jump = delegate { if (bi >= 0) o.JumpToBlock(bi); };
                    card.Click += jump; foreach (Control ch in card.Controls) if (!(ch is LinkLabel)) ch.Click += jump;
                    card.Cursor = Cursors.Hand;
                    list.Controls.Add(card);
                }
                list.ResumeLayout();
            }

            protected override void OnVisibleChanged(EventArgs e) { base.OnVisibleChanged(e); if (Visible) Rebuild(); }
            protected override void OnResize(EventArgs e) { base.OnResize(e); if (Visible && IsHandleCreated) BeginInvoke((Action)Rebuild); }
        }
    }

    // ====================================================================== the document surface (owner-drawn, own scrolling)
    internal sealed class DocSurface : Control
    {
        // one thing to draw, in block-local coordinates (x from the column's left edge, y from the block's top)
        sealed class Op
        {
            public int Kind;               // 0 text, 1 wrapped text, 2 round rect, 3 line, 4 image, 5 dot, 6 rect outline
            public RectangleF R;
            public string Text; public Font Font; public Color Color;
            public Image Image;
        }
        sealed class Hit { public RectangleF R; public CanvasTarget Target; }
        sealed class Box { public float Top, H, Gap; public List<Op> Ops = new List<Op>(); public List<Hit> Hits = new List<Hit>(); }

        readonly CanvasCard o;
        readonly List<Box> boxes = new List<Box>();
        Box header = new Box(), results = new Box();
        readonly List<Tuple<RectangleF, CanvasTarget>> resultRows = new List<Tuple<RectangleF, CanvasTarget>>();
        readonly Dictionary<string, Image> images = new Dictionary<string, Image>(StringComparer.OrdinalIgnoreCase);
        float scroll, contentH, colX, colW;
        int hoverRow = -1; CanvasTarget hoverLink;
        bool dragging; float dragFrom, dragScroll;
        RectangleF titleRect;
        public int Selected = -1;
        int editIndex = -2;                // -2 none, -1 the title, ≥0 a block
        readonly EditBox editor;
        readonly FloatBar toolbar;
        readonly FaceBox face;

        public DocSurface(CanvasCard owner)
        {
            o = owner;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            BackColor = CanvasCard.Bg;
            editor = new EditBox { Visible = false, BorderStyle = BorderStyle.None, Multiline = true, WordWrap = true, AcceptsReturn = true, BackColor = CanvasCard.Bg, ForeColor = CanvasCard.Ink, ScrollBars = ScrollBars.None };
            editor.Keys = EditorKey;
            editor.TextChanged += delegate { if (editIndex != -2) { FitEditor(); } };
            editor.KeyUp += delegate { EnsureCaretVisible(); };
            toolbar = new FloatBar(o, this);
            face = new FaceBox(o);
            Controls.Add(editor); Controls.Add(toolbar); Controls.Add(face);
        }

        int Px(float v) { return o.Px(v); }
        CanvasDoc Doc { get { return o.Doc; } }
        public bool IsEditing { get { return editIndex != -2; } }
        float ViewH { get { return Height; } }
        float MaxScroll { get { return Math.Max(0, contentH - ViewH + Px(90)); } }   // room at the end for the floating toolbar
        public void Happy() { face.Happy(); }

        public void FreeImages() { foreach (var i in images.Values) i.Dispose(); images.Clear(); }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            Relayout();
        }

        // ================================================================== layout
        public void Relayout()
        {
            if (Width <= 0) return;
            colW = Math.Min(Px(720), Width - Px(96));
            colW = Math.Max(Px(240), colW);
            colX = (Width - colW) / 2f;
            using (var bmp = new Bitmap(1, 1)) using (var g = Graphics.FromImage(bmp))
            {
                // no grid fitting: words are measured and drawn one by one, and grid-fitted widths drift from the measured ones
                g.TextRenderingHint = TextRenderingHint.AntiAlias;
                header = LayoutHeader(g);
                boxes.Clear();
                for (int i = 0; i < Doc.Blocks.Count; i++) boxes.Add(LayoutBlock(g, Doc.Blocks[i]));
                results = LayoutResults(g);
            }
            Restack();
            PlaceChildren();
        }

        // tops from heights (cheap: the editing block's height changes on every keystroke, nothing else needs measuring again)
        void Restack()
        {
            float y = Px(44);
            header.Top = y; y += header.H;
            CanvasBlock prev = null;
            for (int i = 0; i < boxes.Count; i++)
            {
                var b = Doc.Blocks[i];
                bool listy = b.Kind == CanvasBlockKind.Bullet || b.Kind == CanvasBlockKind.Numbered;
                bool prevListy = prev != null && (prev.Kind == CanvasBlockKind.Bullet || prev.Kind == CanvasBlockKind.Numbered);
                float gap = prev == null ? 0 : listy && prevListy ? Px(4) : b.Kind == CanvasBlockKind.Heading ? Px(b.Level <= 1 ? 30 : 22) : Px(14);
                boxes[i].Gap = gap; y += gap;
                boxes[i].Top = y; y += boxes[i].H;
                prev = b;
            }
            results.Top = y + Px(24); y = results.Top + results.H;
            contentH = y + Px(40);
            scroll = Math.Max(0, Math.Min(MaxScroll, scroll));
            Invalidate();
        }

        void PlaceChildren()
        {
            toolbar.Visible = o.Editing;
            toolbar.Reflow();
            toolbar.Location = new Point((Width - toolbar.Width) / 2, Height - toolbar.Height - Px(18));
            face.Location = new Point(Width - face.Width - Px(14), Height - face.Height - Px(10));
            PlaceEditor();
        }

        float FontSize(CanvasBlock b)
        {
            if (b.Kind != CanvasBlockKind.Heading) return 15.5f;
            return b.Level == 1 ? 29 : b.Level == 2 ? 23 : b.Level == 3 ? 19 : 16.5f;
        }
        string Family(CanvasBlock b) { return b.Kind == CanvasBlockKind.Heading ? o.Serif : b.Kind == CanvasBlockKind.Code || b.Kind == CanvasBlockKind.Table && editIndex >= 0 ? o.Mono : o.Sans; }
        float LineH(Graphics g, string fam, float size) { return o.F(fam, size, false, false).GetHeight(g) * (fam == o.Serif ? 1.25f : 1.5f); }

        Box LayoutHeader(Graphics g)
        {
            var box = new Box();
            float y = 0, x = 0;
            var fc = o.F(o.Sans, 12, false, false);
            // chips: the date and the author
            foreach (var chip in new[] { Doc.Created.ToString("MMM d, yyyy", CultureInfo.InvariantCulture), Doc.AuthorLabel })
            {
                bool author = chip == Doc.AuthorLabel && x > 0;
                float w = g.MeasureString(chip, fc, PointF.Empty, CanvasCard.Typo).Width + Px(author ? 40 : 24), h = Px(26);
                box.Ops.Add(new Op { Kind = 2, R = new RectangleF(x, y, w, h), Color = CanvasCard.ChipBg });
                float tx = x + Px(12);
                if (author)
                {
                    // a tiny avatar: Milo's orange dot, or your initial
                    box.Ops.Add(new Op { Kind = 5, R = new RectangleF(x + Px(6), y + Px(4), Px(18), Px(18)), Color = Doc.Author == null ? CanvasCard.Orange : Color.FromArgb(70, 70, 76) });
                    string ini = Doc.AuthorLabel.Substring(0, 1).ToUpperInvariant();
                    var fi = o.F(o.Sans, 10.5f, true, false);
                    float iw = g.MeasureString(ini, fi, PointF.Empty, CanvasCard.Typo).Width;
                    box.Ops.Add(new Op { Kind = 0, R = new RectangleF(x + Px(15) - iw / 2, y + Px(13) - fi.GetHeight(g) / 2, iw + 2, fi.GetHeight(g) + 1), Text = ini, Font = fi, Color = CanvasCard.Ink });
                    tx = x + Px(30);
                }
                box.Ops.Add(new Op { Kind = 0, R = new RectangleF(tx, y + (h - fc.GetHeight(g)) / 2, w, fc.GetHeight(g) + 1), Text = chip, Font = fc, Color = CanvasCard.Body });
                x += w + Px(8);
            }
            y += Px(26) + Px(22);
            var ft = o.F(o.Serif, 36, false, false);
            string title = string.IsNullOrEmpty(Doc.Title) ? "Untitled" : Doc.Title;
            float th = editIndex == -1 ? editor.Height : Math.Max(ft.GetHeight(g), g.MeasureString(title, ft, (int)colW, CanvasCard.Wrap).Height);
            titleRect = new RectangleF(0, y, colW, th);
            if (editIndex != -1) box.Ops.Add(new Op { Kind = 1, R = new RectangleF(0, y, colW, th + 2), Text = title, Font = ft, Color = CanvasCard.Ink });
            y += th + Px(18);
            box.H = y;
            return box;
        }

        Box LayoutBlock(Graphics g, CanvasBlock b)
        {
            var box = new Box();
            int idx = Doc.Blocks.IndexOf(b);
            float y = 0;
            if (idx == editIndex)
            {
                box.H = editor.Height + Px(4);
                if (b.Kind == CanvasBlockKind.Bullet || b.Kind == CanvasBlockKind.Numbered) Marker(g, box, b);   // the bullet stays while you type
                return box;
            }
            switch (b.Kind)
            {
                case CanvasBlockKind.Heading:
                    if (b.Spans.Count == 0) Placeholder(g, box, "Heading", o.Serif, FontSize(b), ref y);
                    else Flow(g, box, b.Spans, 0, colW, ref y, o.Serif, FontSize(b), CanvasCard.Ink, false, false);
                    break;
                case CanvasBlockKind.Bullet:
                case CanvasBlockKind.Numbered:
                {
                    float ind = Marker(g, box, b);
                    if (b.Spans.Count == 0) Placeholder(g, box, "List item", o.Sans, 15.5f, ref y, ind);
                    else Flow(g, box, b.Spans, ind, colW - ind, ref y, o.Sans, 15.5f, CanvasCard.Body, false, false);
                    break;
                }
                case CanvasBlockKind.Quote:
                    Flow(g, box, b.Spans, Px(20), colW - Px(20), ref y, o.Sans, 15.5f, Color.FromArgb(190, 186, 178), true, false);
                    box.Ops.Add(new Op { Kind = 2, R = new RectangleF(0, 0, Px(3), y), Color = Color.FromArgb(70, 70, 74) });
                    break;
                case CanvasBlockKind.Code:
                {
                    var f = o.F(o.Mono, 13.5f, false, false);
                    float inner = colW - Px(32);
                    var bg = new Op { Kind = 2, Color = CanvasCard.CodeBg };
                    box.Ops.Add(bg);
                    y += Px(14);
                    foreach (var line in (b.Raw ?? "").Split('\n'))
                    {
                        string t = line.Length == 0 ? " " : line;
                        float h = Math.Max(f.GetHeight(g), g.MeasureString(t, f, (int)inner, CanvasCard.Wrap).Height);
                        box.Ops.Add(new Op { Kind = 1, R = new RectangleF(Px(16), y, inner, h + 1), Text = t, Font = f, Color = CanvasCard.Ink });
                        y += h;
                    }
                    y += Px(14);
                    bg.R = new RectangleF(0, 0, colW, y);
                    if (!string.IsNullOrEmpty(b.Lang))
                    {
                        var fl = o.F(o.Sans, 11, false, false);
                        float lw = g.MeasureString(b.Lang, fl, PointF.Empty, CanvasCard.Typo).Width;
                        box.Ops.Add(new Op { Kind = 0, R = new RectangleF(colW - lw - Px(12), Px(6), lw + 2, fl.GetHeight(g) + 1), Text = b.Lang, Font = fl, Color = CanvasCard.Hint });
                    }
                    break;
                }
                case CanvasBlockKind.Rule:
                    y += Px(10); box.Ops.Add(new Op { Kind = 3, R = new RectangleF(0, y, colW, 0), Color = CanvasCard.Line }); y += Px(10);
                    break;
                case CanvasBlockKind.Image:
                {
                    var img = ImageFor(b.ImagePath);
                    if (img == null)
                    {
                        Flow(g, box, new List<CanvasSpan> { new CanvasSpan { Text = "[image: " + (string.IsNullOrEmpty(b.Alt) ? "untitled" : b.Alt) + " — " + (b.ImageNote ?? "couldn't be shown") + "]", Italic = true } }, 0, colW, ref y, o.Sans, 13, CanvasCard.Hint, false, false);
                        break;
                    }
                    float w = Math.Min(colW, img.Width * o.K), h = img.Height * w / img.Width, maxH = Px(520);
                    if (h > maxH) { w = w * maxH / h; h = maxH; }
                    box.Ops.Add(new Op { Kind = 4, R = new RectangleF((colW - w) / 2, 0, w, h), Image = img });
                    y = h;
                    if (!string.IsNullOrEmpty(b.Alt))
                    {
                        var fa = o.F(o.Sans, 12, false, true);
                        y += Px(6);
                        box.Ops.Add(new Op { Kind = 0, R = new RectangleF(0, y, colW, fa.GetHeight(g) + 1), Text = b.Alt, Font = fa, Color = CanvasCard.Hint });
                        y += fa.GetHeight(g);
                    }
                    break;
                }
                case CanvasBlockKind.Table:
                    LayoutTable(g, box, b, ref y);
                    break;
                default:
                    if (b.Spans.Count == 0) Placeholder(g, box, Doc.Blocks.Count == 1 ? "Start writing…" : "", o.Sans, 15.5f, ref y);
                    else Flow(g, box, b.Spans, 0, colW, ref y, o.Sans, 15.5f, CanvasCard.Body, false, b.Literal);
                    break;
            }
            box.H = Math.Max(y, Px(4));
            return box;
        }

        // the bullet dot or "n." in front of a list item; returns the text's indent
        float Marker(Graphics g, Box box, CanvasBlock b)
        {
            float ind = Px(26) + b.Level * Px(24), lh = LineH(g, o.Sans, 15.5f);
            if (b.Kind == CanvasBlockKind.Bullet)
            {
                float d = Px(b.Level == 0 ? 6 : 5);
                box.Ops.Add(new Op { Kind = 5, R = new RectangleF(ind - Px(15), lh / 2 - d / 2, d, d), Color = b.Level == 0 ? CanvasCard.Body : CanvasCard.Hint });
            }
            else
            {
                string n = b.Number + ".";
                var f = o.F(o.Sans, 15.5f, false, false);
                float w = g.MeasureString(n, f, PointF.Empty, CanvasCard.Typo).Width;
                box.Ops.Add(new Op { Kind = 0, R = new RectangleF(ind - Px(8) - w, (lh - f.GetHeight(g)) / 2, w + Px(2), f.GetHeight(g) + 1), Text = n, Font = f, Color = CanvasCard.Hint });
            }
            return ind;
        }

        void Placeholder(Graphics g, Box box, string text, string fam, float size, ref float y, float x = 0)
        {
            float lh = LineH(g, fam, size);
            if (o.Editing && text.Length > 0)
            {
                var f = o.F(fam, size, false, false);
                box.Ops.Add(new Op { Kind = 0, R = new RectangleF(x, (lh - f.GetHeight(g)) / 2, colW - x, f.GetHeight(g) + 1), Text = text, Font = f, Color = Color.FromArgb(80, 80, 84) });
            }
            y += lh;
        }

        void LayoutTable(Graphics g, Box box, CanvasBlock b, ref float y)
        {
            if (b.Rows == null || b.Rows.Count == 0) return;
            int cols = b.Rows[0].Length;
            var fh = o.F(o.Sans, 14, true, false); var fb = o.F(o.Sans, 14, false, false);
            // column widths follow how much text each column has (header included), at least 70 px each
            var natural = new float[cols];
            for (int c = 0; c < cols; c++)
                natural[c] = Math.Max(Px(70), b.Rows.Max(r => c < r.Length ? g.MeasureString(CanvasMarkdown.Flat(r[c]), fb, PointF.Empty, CanvasCard.Typo).Width : 0) + Px(24));
            float sum = natural.Sum(), scale = sum > colW ? colW / sum : 1;
            var widths = natural.Select(w => w * scale).ToArray();
            float total = widths.Sum();
            float y0 = y;
            for (int r = 0; r < b.Rows.Count; r++)
            {
                float x = 0, rowTop = y, rowH = 0;
                var rowOps = new List<Op>();
                for (int c = 0; c < cols; c++)
                {
                    float cy = rowTop + Px(4);
                    var tmp = new Box();
                    var spans = CanvasMarkdown.ParseInline(c < b.Rows[r].Length ? b.Rows[r][c] : "", Doc.BaseDir);
                    if (r == 0) foreach (var s in spans) s.Bold = true;
                    float wcell = widths[c] - Px(20);
                    if (b.Align != null && c < b.Align.Length && b.Align[c] == "r" && spans.Count > 0)
                    {
                        float tw = spans.Sum(s => g.MeasureString(s.Text, r == 0 ? fh : fb, PointF.Empty, CanvasCard.Typo).Width);
                        if (tw < wcell) Flow(g, tmp, spans, x + Px(10) + wcell - tw, tw + 1, ref cy, o.Sans, 14, r == 0 ? CanvasCard.Ink : CanvasCard.Body, false, false);
                        else Flow(g, tmp, spans, x + Px(10), wcell, ref cy, o.Sans, 14, r == 0 ? CanvasCard.Ink : CanvasCard.Body, false, false);
                    }
                    else Flow(g, tmp, spans, x + Px(10), wcell, ref cy, o.Sans, 14, r == 0 ? CanvasCard.Ink : CanvasCard.Body, false, false);
                    rowOps.AddRange(tmp.Ops); box.Hits.AddRange(tmp.Hits);
                    rowH = Math.Max(rowH, cy + Px(2) - rowTop);
                    x += widths[c];
                }
                if (r == 0) box.Ops.Add(new Op { Kind = 2, R = new RectangleF(0, rowTop, total, rowH), Color = CanvasCard.CodeBg });
                box.Ops.AddRange(rowOps);
                y += rowH;
                box.Ops.Add(new Op { Kind = 3, R = new RectangleF(0, y, total, 0), Color = CanvasCard.Line });
            }
            float vx = 0;
            for (int c = 0; c < cols - 1; c++) { vx += widths[c]; box.Ops.Add(new Op { Kind = 3, R = new RectangleF(vx, y0, 0, y - y0), Color = CanvasCard.Line }); }
            box.Ops.Add(new Op { Kind = 6, R = new RectangleF(0, y0, total, y - y0), Color = CanvasCard.Line });
        }

        Box LayoutResults(Graphics g)
        {
            var box = new Box();
            resultRows.Clear();
            var rows = Doc.Results();
            if (rows.Count == 0) return box;
            float y = 0;
            var fc = o.F(o.Sans, 11.5f, true, false);
            box.Ops.Add(new Op { Kind = 0, R = new RectangleF(0, y, colW, fc.GetHeight(g) + 1), Text = "RESULTS · " + rows.Count, Font = fc, Color = CanvasCard.Hint });
            y += fc.GetHeight(g) + Px(10);
            var ft = o.F(o.Sans, 15, true, false); var fs = o.F(o.Sans, 13.5f, false, false); var fh = o.F(o.Sans, 12, false, false);
            foreach (var r in rows)
            {
                float y0 = y, x = Px(14), w = colW - Px(28);
                y += Px(10);
                float srcW = 0;
                if (r.Source.Length > 0)
                {
                    srcW = g.MeasureString(r.Source, fh, PointF.Empty, CanvasCard.Typo).Width + Px(20);
                    box.Ops.Add(new Op { Kind = 2, R = new RectangleF(x + w - srcW, y, srcW, Px(22)), Color = CanvasCard.ChipBg });
                    box.Ops.Add(new Op { Kind = 0, R = new RectangleF(x + w - srcW + Px(10), y + (Px(22) - fh.GetHeight(g)) / 2, srcW, fh.GetHeight(g) + 1), Text = r.Source, Font = fh, Color = CanvasCard.Hint });
                }
                box.Ops.Add(new Op { Kind = 0, R = new RectangleF(x, y, w - srcW - Px(8), ft.GetHeight(g) + 1), Text = r.Title, Font = ft, Color = r.Target != null ? CanvasCard.Ink : CanvasCard.Body });
                y += ft.GetHeight(g) + Px(4);
                if (r.Snippet.Length > 0)
                {
                    float h = Math.Min(fs.GetHeight(g) * 2 + 1, g.MeasureString(r.Snippet, fs, (int)w, CanvasCard.Wrap).Height + 1);
                    box.Ops.Add(new Op { Kind = 1, R = new RectangleF(x, y, w, h), Text = r.Snippet, Font = fs, Color = CanvasCard.Body });
                    y += h + Px(4);
                }
                if (r.Hint != null)
                {
                    box.Ops.Add(new Op { Kind = 0, R = new RectangleF(x, y, w, fh.GetHeight(g) + 1), Text = r.Hint, Font = fh, Color = r.Target != null ? CanvasCard.LinkInk : CanvasCard.Hint });
                    y += fh.GetHeight(g);
                }
                y += Px(10);
                resultRows.Add(Tuple.Create(new RectangleF(0, y0, colW, y - y0), r.Target));
                y += Px(4);
            }
            box.H = y;
            return box;
        }

        // word-wraps spans into [x0, x0 + width): one op per word, a hit box per word of a link that's allowed to open
        void Flow(Graphics g, Box box, List<CanvasSpan> spans, float x0, float width, ref float y, string fam, float size, Color color, bool italicAll, bool literal)
        {
            float lh = LineH(g, fam, size), x = x0, right = x0 + Math.Max(Px(30), width);
            bool lineEmpty = true;
            foreach (var s in spans)
            {
                bool link = s.Link != null && s.Target != null;
                var f = o.F(s.Code ? o.Mono : fam, s.Code ? size - 1.5f : size, s.Bold && fam != o.Serif, s.Italic || italicAll, false);
                float fh = f.GetHeight(g), dy = (lh - fh) / 2;
                Color c = link ? CanvasCard.LinkInk : s.Bold && fam != o.Serif ? CanvasCard.Ink : color;
                foreach (Match m in Regex.Matches(s.Text ?? "", @"\n|[ ]+|[^ \n]+"))
                {
                    string t = m.Value;
                    if (t == "\n") { x = x0; y += lh; lineEmpty = true; continue; }
                    if (t[0] == ' ')
                    {
                        if (lineEmpty && !literal) continue;
                        x += SpaceW(g, f) * t.Length;
                        continue;
                    }
                    float w = g.MeasureString(t, f, PointF.Empty, CanvasCard.Typo).Width;
                    if (x + w > right && !lineEmpty) { x = x0; y += lh; lineEmpty = true; }
                    while (w > right - x0 && t.Length > 1)
                    {
                        // a word longer than the whole line (a long URL or path): split it where it stops fitting
                        int n = t.Length - 1;
                        while (n > 1 && g.MeasureString(t.Substring(0, n), f, PointF.Empty, CanvasCard.Typo).Width > right - x) n--;
                        Word(box, t.Substring(0, n), f, c, x, y + dy, g.MeasureString(t.Substring(0, n), f, PointF.Empty, CanvasCard.Typo).Width, fh, s, link);
                        t = t.Substring(n); x = x0; y += lh;
                        w = g.MeasureString(t, f, PointF.Empty, CanvasCard.Typo).Width;
                    }
                    Word(box, t, f, c, x, y + dy, w, fh, s, link);
                    x += w; lineEmpty = false;
                }
            }
            y += lh;
        }

        // a space's real advance ("x x" minus "xx"): measuring " " alone with trailing spaces on comes out too wide
        readonly Dictionary<Font, float> spaceW = new Dictionary<Font, float>();
        float SpaceW(Graphics g, Font f)
        {
            float w;
            if (!spaceW.TryGetValue(f, out w))
            {
                w = g.MeasureString("x x", f, PointF.Empty, CanvasCard.Typo).Width - g.MeasureString("xx", f, PointF.Empty, CanvasCard.Typo).Width;
                spaceW[f] = w = Math.Max(1, w);
            }
            return w;
        }

        void Word(Box box, string t, Font f, Color c, float x, float y, float w, float h, CanvasSpan s, bool link)
        {
            var r = new RectangleF(x, y, w + 1, h + 1);
            if (s.Code) box.Ops.Add(new Op { Kind = 2, R = new RectangleF(x - Px(3), y, w + Px(6), h), Color = CanvasCard.ChipBg });
            box.Ops.Add(new Op { Kind = 0, R = r, Text = t, Font = f, Color = c });
            if (link) { box.Ops.Add(new Op { Kind = 3, R = new RectangleF(x, y + h - Px(1), w, 0), Color = Color.FromArgb(110, CanvasCard.LinkInk) }); box.Hits.Add(new Hit { R = r, Target = s.Target }); }
        }

        Image ImageFor(string path)
        {
            if (path == null) return null;
            Image img;
            if (images.TryGetValue(path, out img)) return img;
            img = CanvasLinks.LoadImage(path);
            if (img != null) images[path] = img;
            return img;
        }

        // ================================================================== painting
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics; CanvasCard.Prep(g);
            g.TextRenderingHint = TextRenderingHint.AntiAlias;   // same as the layout (see Relayout)
            g.Clear(CanvasCard.Bg);
            float top = scroll - Px(4), bottom = scroll + ViewH + Px(4);
            var st = g.Save();
            g.TranslateTransform(colX, -scroll);
            DrawBox(g, header, top, bottom);
            for (int i = 0; i < boxes.Count; i++)
            {
                var bx = boxes[i];
                if (bx.Top + bx.H < top || bx.Top > bottom) continue;
                if (i == Selected)
                    using (var b = new SolidBrush(Color.FromArgb(o.Editing ? 200 : 90, CanvasCard.Orange)))
                    using (var p = Renderer.RoundRect(-Px(22), bx.Top, Px(3), Math.Max(Px(12), bx.H), Px(1.5f))) g.FillPath(b, p);
                int nc = Doc.Comments.Count(c => c.BlockId == Doc.Blocks[i].Id);
                if (nc > 0)
                {
                    // a small speech bubble with the count in the right margin
                    var r = new RectangleF(colW + Px(14), bx.Top + Px(2), Px(24), Px(18));
                    using (var p = Renderer.RoundRect(r.X, r.Y, r.Width, r.Height, Px(6))) using (var b = new SolidBrush(CanvasCard.ChipBg)) g.FillPath(b, p);
                    var f = o.F(o.Sans, 10.5f, true, false);
                    using (var b = new SolidBrush(CanvasCard.LinkInk)) g.DrawString(nc.ToString(CultureInfo.InvariantCulture), f, b, r.X + Px(8), r.Y + (r.Height - f.GetHeight(g)) / 2, CanvasCard.Typo);
                }
                DrawBox(g, bx, top, bottom);
            }
            for (int i = 0; i < resultRows.Count; i++)
            {
                if (i != hoverRow) continue;
                var rr = resultRows[i].Item1;
                using (var p = Renderer.RoundRect(rr.X, results.Top + rr.Y, rr.Width, rr.Height, Px(10))) using (var b = new SolidBrush(CanvasCard.Hover)) g.FillPath(b, p);
            }
            DrawBox(g, results, top, bottom);
            g.Restore(st);

            var thumb = Thumb();
            if (!thumb.IsEmpty)
                using (var p = Renderer.RoundRect(thumb.X, thumb.Y, thumb.Width, thumb.Height, thumb.Width / 2))
                using (var b = new SolidBrush(Color.FromArgb(dragging ? 150 : 80, 160, 156, 150))) g.FillPath(b, p);
        }

        void DrawBox(Graphics g, Box bx, float top, float bottom)
        {
            foreach (var op in bx.Ops)
            {
                var r = new RectangleF(op.R.X, bx.Top + op.R.Y, op.R.Width, op.R.Height);
                if (r.Bottom < top || r.Top > bottom) continue;
                switch (op.Kind)
                {
                    case 0: using (var b = new SolidBrush(op.Color)) g.DrawString(op.Text, op.Font, b, r, CanvasCard.Typo); break;
                    case 1: using (var b = new SolidBrush(op.Color)) g.DrawString(op.Text, op.Font, b, r, CanvasCard.Wrap); break;
                    case 2: using (var p = Renderer.RoundRect(r.X, r.Y, r.Width, r.Height, Math.Min(Px(8), r.Height / 2))) using (var b = new SolidBrush(op.Color)) g.FillPath(b, p); break;
                    case 3: using (var pen = new Pen(op.Color, Math.Max(1, o.K))) g.DrawLine(pen, r.X, r.Y, r.Right, r.Bottom); break;
                    case 4: g.InterpolationMode = InterpolationMode.HighQualityBicubic; using (var p = Renderer.RoundRect(r.X, r.Y, r.Width, r.Height, Px(8))) { var s = g.Save(); g.SetClip(p, CombineMode.Intersect); g.DrawImage(op.Image, r); g.Restore(s); } break;
                    case 5: using (var b = new SolidBrush(op.Color)) g.FillEllipse(b, r); break;
                    case 6: using (var pen = new Pen(op.Color, Math.Max(1, o.K))) using (var p = Renderer.RoundRect(r.X, r.Y, r.Width, r.Height, Px(6))) g.DrawPath(pen, p); break;
                }
            }
        }

        RectangleF Track { get { return new RectangleF(Width - Px(10), Px(8), Px(5), ViewH - Px(16)); } }

        RectangleF Thumb()
        {
            if (MaxScroll <= 0) return RectangleF.Empty;
            var t = Track;
            float h = Math.Max(Px(36), t.Height * ViewH / (contentH + Px(90)));
            return new RectangleF(t.X, t.Y + (t.Height - h) * scroll / MaxScroll, t.Width, h);
        }

        // ================================================================== scrolling
        public void ScrollTo(float s)
        {
            float v = Math.Max(0, Math.Min(MaxScroll, s));
            if (Math.Abs(v - scroll) < 0.5f) return;
            scroll = v; PlaceEditor(); Invalidate();
            o.Invoke((Action)delegate { foreach (Control c in o.Controls) if (c.GetType().Name == "OutlineBar") c.Invalidate(); });
        }

        public void ScrollToBlock(int i)
        {
            if (i < 0 || i >= boxes.Count) return;
            ScrollTo(boxes[i].Top - Px(48));
            Invalidate();
        }

        /// <summary>The heading whose section is at the top of the view (for the outline).</summary>
        public int CurrentHeading()
        {
            int cur = -1;
            for (int i = 0; i < boxes.Count && i < Doc.Blocks.Count; i++)
            {
                if (Doc.Blocks[i].Kind != CanvasBlockKind.Heading) continue;
                if (boxes[i].Top <= scroll + Px(120) || cur < 0) cur = i;
                if (boxes[i].Top > scroll + Px(120)) break;
            }
            return cur;
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            ScrollTo(scroll - e.Delta / 120f * Px(64));
        }

        // ================================================================== mouse
        int BlockAt(float docY)
        {
            for (int i = 0; i < boxes.Count; i++)
                if (docY >= boxes[i].Top - boxes[i].Gap / 2 && docY < boxes[i].Top + boxes[i].H + (i + 1 < boxes.Count ? boxes[i + 1].Gap / 2 : Px(30))) return i;
            return -1;
        }

        CanvasTarget LinkAt(PointF p)
        {
            foreach (var bx in boxes.Concat(new[] { header }))
                foreach (var h in bx.Hits)
                    if (new RectangleF(h.R.X, bx.Top + h.R.Y, h.R.Width, h.R.Height).Contains(p)) return h.Target;
            return null;
        }

        int ResultAt(PointF p)
        {
            for (int i = 0; i < resultRows.Count; i++)
            {
                var r = resultRows[i].Item1;
                if (new RectangleF(r.X, results.Top + r.Y, r.Width, r.Height).Contains(p) && resultRows[i].Item2 != null) return i;
            }
            return -1;
        }

        PointF DocPoint(Point client) { return new PointF(client.X - colX, client.Y + scroll); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button != MouseButtons.Left) return;
            var thumb = Thumb();
            if (!thumb.IsEmpty && e.X >= Track.X - Px(8))
            {
                if (e.Y >= thumb.Y && e.Y <= thumb.Bottom) { dragging = true; dragFrom = e.Y; dragScroll = scroll; Capture = true; Invalidate(); }
                else ScrollTo(scroll + (e.Y < thumb.Y ? -ViewH : ViewH) * 0.9f);   // click on the track = a page
                return;
            }
            var p = DocPoint(e.Location);
            var link = LinkAt(p);
            if (link != null && (!o.Editing || (ModifierKeys & Keys.Control) != 0)) { CanvasLinks.Open(link); return; }   // editing: Ctrl+click opens
            int rr = ResultAt(p);
            if (rr >= 0) { CanvasLinks.Open(resultRows[rr].Item2); return; }
            if (o.Editing && titleRect.Contains(new PointF(p.X, p.Y - header.Top)) && Doc.FilePath == null) { BeginEdit(-1, -1); return; }
            int i = BlockAt(p.Y);
            if (i < 0)
            {
                // below the last block while editing: a new paragraph to type into (or the empty one that's already there)
                if (o.Editing && boxes.Count > 0 && p.Y > boxes[boxes.Count - 1].Top && p.Y < results.Top)
                {
                    var last = Doc.Blocks[Doc.Blocks.Count - 1];
                    if (!(last.Kind == CanvasBlockKind.Paragraph && (last.Raw ?? "").Length == 0)) { o.Insert(CanvasEdit.NewText(Doc.Blocks, CanvasBlockKind.Paragraph), true); return; }
                    BeginEdit(Doc.Blocks.Count - 1, 0); return;
                }
                if (IsEditing) CommitEdit();
                return;
            }
            Selected = i;
            if (o.Editing) { BeginEdit(i, -1); PlaceCaretAt(e.Location); }
            else Invalidate();
            toolbar.Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragging)
            {
                var t = Track; float room = t.Height - Thumb().Height;
                if (room > 0) ScrollTo(dragScroll + (e.Y - dragFrom) * MaxScroll / room);
                return;
            }
            var p = DocPoint(e.Location);
            var link = LinkAt(p);
            int rr = ResultAt(p);
            if (rr != hoverRow) { hoverRow = rr; Invalidate(); }
            hoverLink = link;
            Cursor = (link != null && (!o.Editing || (ModifierKeys & Keys.Control) != 0)) || rr >= 0 ? Cursors.Hand : o.Editing && BlockAt(p.Y) >= 0 ? Cursors.IBeam : Cursors.Default;
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (dragging) { dragging = false; Capture = false; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); if (hoverRow >= 0) { hoverRow = -1; Invalidate(); } }

        // ================================================================== editing one block in place
        // text blocks edit their inline markdown; code its code; tables, rules and images their markdown source
        string EditText(int i)
        {
            if (i == -1) return Doc.Title ?? "";
            var b = Doc.Blocks[i];
            if (b.IsText || b.Kind == CanvasBlockKind.Code) return b.Raw ?? "";
            return CanvasMarkdown.BlockMarkdown(b) ?? "";
        }

        Font EditFont(int i)
        {
            if (i == -1) return o.F(o.Serif, 36, false, false);
            var b = Doc.Blocks[i];
            if (b.Kind == CanvasBlockKind.Heading) return o.F(o.Serif, FontSize(b), false, false);
            if (b.Kind == CanvasBlockKind.Code || !b.IsText) return o.F(o.Mono, 13.5f, false, false);
            return o.F(o.Sans, 15.5f, false, b.Kind == CanvasBlockKind.Quote);
        }

        float EditX(int i)
        {
            if (i < 0) return 0;
            var b = Doc.Blocks[i];
            if (b.Kind == CanvasBlockKind.Bullet || b.Kind == CanvasBlockKind.Numbered) return Px(26) + b.Level * Px(24);
            if (b.Kind == CanvasBlockKind.Quote) return Px(20);
            if (b.Kind == CanvasBlockKind.Code) return Px(16);
            return 0;
        }

        /// <summary>Opens block i (or -1 = the title) in the editor with the caret at caret (-1 = the end).</summary>
        public void BeginEdit(int i, int caret)
        {
            if (IsEditing) CommitEdit();
            if (i < -1 || i >= Doc.Blocks.Count) return;
            editIndex = i;
            if (i >= 0) Selected = i;
            editor.Font = EditFont(i);
            editor.ForeColor = i >= 0 && Doc.Blocks[i].Kind == CanvasBlockKind.Paragraph || i >= 0 && Doc.Blocks[i].Kind == CanvasBlockKind.Quote ? CanvasCard.Body : CanvasCard.Ink;
            editor.BackColor = i >= 0 && Doc.Blocks[i].Kind == CanvasBlockKind.Code ? CanvasCard.CodeBg : CanvasCard.Bg;
            editor.Text = EditText(i).Replace("\n", "\r\n");
            editor.Width = (int)(colW - EditX(i) - (i >= 0 && Doc.Blocks[i].Kind == CanvasBlockKind.Code ? Px(16) : 0));
            FitEditor(false);
            Relayout();
            editor.Visible = true;
            editor.Focus();
            editor.SelectionStart = caret < 0 ? editor.TextLength : Math.Min(caret, editor.TextLength);
            editor.SelectionLength = 0;
            EnsureCaretVisible();
            toolbar.Invalidate();
        }

        void PlaceCaretAt(Point client)
        {
            if (!editor.Visible) return;
            var pt = editor.PointToClient(PointToScreen(client));
            int ci = editor.GetCharIndexFromPosition(pt);
            if (pt.Y > editor.Height - 4 || ci < 0) ci = editor.TextLength;
            editor.SelectionStart = ci; editor.SelectionLength = 0;
        }

        void FitEditor(bool restack = true)
        {
            string t = editor.Text.Length == 0 ? " " : editor.Text;
            if (t.EndsWith("\n")) t += " ";
            var sz = TextRenderer.MeasureText(t, editor.Font, new Size(Math.Max(10, editor.Width - 4), int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPadding);
            int h = Math.Max(editor.Font.Height + Px(4), sz.Height + Px(6));
            if (editIndex >= 0 && Doc.Blocks[editIndex].Kind == CanvasBlockKind.Code) h += Px(20);
            if (editor.Height != h) editor.Height = h;
            if (!restack) return;
            if (editIndex == -1) header.H = titleRect.Y + h + Px(18);
            else if (editIndex >= 0 && editIndex < boxes.Count) boxes[editIndex].H = h + Px(4);
            Restack();
            PlaceEditor();
            EnsureCaretVisible();
        }

        void PlaceEditor()
        {
            if (editIndex == -2) { editor.Visible = false; return; }
            float x = colX + EditX(editIndex), y;
            if (editIndex == -1) y = header.Top + titleRect.Y;
            else if (editIndex < boxes.Count)
            {
                var b = Doc.Blocks[editIndex];
                y = boxes[editIndex].Top;
                if (b.Kind == CanvasBlockKind.Code) y += Px(10);
                else if (b.IsText) y += Math.Max(0, (editor.Font.Height * (b.Kind == CanvasBlockKind.Heading ? 1.25f : 1.5f) - editor.Font.Height) / 2 - Px(1));
            }
            else return;
            editor.Location = new Point((int)x, (int)(y - scroll));
        }

        void EnsureCaretVisible()
        {
            if (!IsEditing) return;
            var cp = editor.GetPositionFromCharIndex(Math.Max(0, Math.Min(editor.TextLength - 1, editor.SelectionStart)));
            float docY = editor.Top + scroll + cp.Y, lh = editor.Font.Height;
            if (docY + lh > scroll + ViewH - Px(100)) ScrollTo(docY + lh - ViewH + Px(100));
            else if (docY < scroll + Px(20)) ScrollTo(docY - Px(20));
        }

        string EditorValue { get { return editor.Text.Replace("\r\n", "\n"); } }

        /// <summary>Writes the editor's text back into the block (and the doc's markdown), and closes the editor.</summary>
        public void CommitEdit()
        {
            if (editIndex == -2) return;
            int i = editIndex; string text = EditorValue;
            editIndex = -2; editor.Visible = false;
            bool changed = false;
            if (i == -1)
            {
                string t = Regex.Replace(text, @"\s+", " ").Trim();
                if (t.Length > 0 && t != Doc.Title) { Doc.Title = t; o.Text = "Milo · " + t; changed = true; }
            }
            else if (i < Doc.Blocks.Count)
            {
                var b = Doc.Blocks[i];
                if (b.IsText || b.Kind == CanvasBlockKind.Code)
                {
                    if (b.Kind == CanvasBlockKind.Heading) text = Regex.Replace(text, @"\s*\n\s*", " ");
                    if (text != (b.Raw ?? "")) { b.Raw = text; CanvasMarkdown.Refresh(b, Doc.BaseDir); changed = true; }
                }
                else if (text != (CanvasMarkdown.BlockMarkdown(b) ?? ""))
                {
                    int at = CanvasEdit.ReplaceWithMarkdown(Doc.Blocks, Doc.Comments, i, text, Doc.BaseDir);
                    if (Doc.Blocks.Count == 0) Doc.Blocks.Add(CanvasEdit.NewText(Doc.Blocks, CanvasBlockKind.Paragraph));
                    Selected = at >= 0 ? at : Math.Max(0, Math.Min(Doc.Blocks.Count - 1, i - 1));
                    changed = true;
                }
            }
            if (changed) o.Changed(); else Relayout();
            o.Focus();
        }

        public void CancelEdit() { editIndex = -2; editor.Visible = false; Relayout(); }

        // Enter, Backspace at the start, arrows at the edges, Tab, Ctrl+B / Ctrl+I: true = handled here
        bool EditorKey(Keys k)
        {
            if (editIndex == -2) return false;
            Keys key = k & Keys.KeyCode; bool shift = (k & Keys.Shift) != 0, ctrl = (k & Keys.Control) != 0;
            if (editIndex == -1)
            {
                if (key == Keys.Enter || key == Keys.Down) { CommitEdit(); if (Doc.Blocks.Count > 0) BeginEdit(0, 0); return true; }
                return false;
            }
            var b = Doc.Blocks[editIndex];
            bool source = !(b.IsText || b.Kind == CanvasBlockKind.Code);   // a table / rule / image being edited as markdown
            int caret = editor.SelectionStart;
            string text = EditorValue;

            if (ctrl && (key == Keys.B || key == Keys.I) && b.IsText && !b.Literal)
            {
                string mark = key == Keys.B ? "**" : "*";
                int s = editor.SelectionStart, l = editor.SelectionLength;
                editor.SelectedText = mark + editor.SelectedText + mark;
                editor.SelectionStart = s + mark.Length; editor.SelectionLength = l;
                return true;
            }
            if (key == Keys.Enter && !shift)
            {
                if (source || b.Kind == CanvasBlockKind.Code)
                {
                    if (!ctrl) return false;   // a newline inside code / a table; Ctrl+Enter leaves it
                    CommitEdit(); o.Insert(CanvasEdit.NewText(Doc.Blocks, CanvasBlockKind.Paragraph), true);
                    return true;
                }
                int at = editIndex;
                if (text.Length == 0 && (b.Kind == CanvasBlockKind.Bullet || b.Kind == CanvasBlockKind.Numbered))
                {
                    // Enter on an empty list item ends the list
                    CommitEdit(); CanvasEdit.SetKind(Doc.Blocks, at, CanvasBlockKind.Paragraph, 0, Doc.BaseDir); o.Changed(); BeginEdit(at, 0);
                    return true;
                }
                int ci = CaretInValue();
                string before = text.Substring(0, ci), after = text.Substring(ci);
                editor.Text = before.Replace("\n", "\r\n");
                CommitEdit();
                var nb = CanvasEdit.NewText(Doc.Blocks, CanvasEdit.NextKind(b), after, b.Level);
                nb.Literal = b.Literal;
                CanvasMarkdown.Refresh(nb, Doc.BaseDir);
                Selected = CanvasEdit.InsertAfter(Doc.Blocks, at, nb);
                o.Changed();
                BeginEdit(Selected, 0);
                return true;
            }
            if (key == Keys.Back && caret == 0 && editor.SelectionLength == 0 && !source)
            {
                int at = editIndex;
                if (b.Kind == CanvasBlockKind.Bullet || b.Kind == CanvasBlockKind.Numbered || b.Kind == CanvasBlockKind.Quote || b.Kind == CanvasBlockKind.Heading)
                {
                    CommitEdit(); CanvasEdit.SetKind(Doc.Blocks, at, CanvasBlockKind.Paragraph, 0, Doc.BaseDir); o.Changed(); BeginEdit(at, 0);
                    return true;
                }
                if (at == 0) return true;
                var prev = Doc.Blocks[at - 1];
                if (prev.IsText && prev.Literal == b.Literal)
                {
                    int join = (prev.Raw ?? "").Length;
                    editIndex = -2; editor.Visible = false;
                    prev.Raw = (prev.Raw ?? "") + text;
                    CanvasMarkdown.Refresh(prev, Doc.BaseDir);
                    CanvasEdit.Delete(Doc.Blocks, Doc.Comments, at);
                    Selected = at - 1; o.Changed(); BeginEdit(at - 1, join);
                    return true;
                }
                if (text.Length == 0) { editIndex = -2; editor.Visible = false; CanvasEdit.Delete(Doc.Blocks, Doc.Comments, at); Selected = at - 1; o.Changed(); return true; }
                return true;
            }
            if (key == Keys.Up && !shift && editor.GetLineFromCharIndex(caret) == 0 && editIndex > 0) { BeginEdit(editIndex - 1, -1); return true; }
            if (key == Keys.Down && !shift && editor.GetLineFromCharIndex(caret) == editor.GetLineFromCharIndex(editor.TextLength) && editIndex + 1 < Doc.Blocks.Count) { BeginEdit(editIndex + 1, 0); return true; }
            if (key == Keys.Tab && (b.Kind == CanvasBlockKind.Bullet || b.Kind == CanvasBlockKind.Numbered))
            {
                int at = editIndex, keep = caret;
                CommitEdit();
                b.Level = Math.Max(0, Math.Min(3, b.Level + (shift ? -1 : 1)));
                CanvasEdit.Renumber(Doc.Blocks); o.Changed(); BeginEdit(at, keep);
                return true;
            }
            if (key == Keys.Tab) return true;   // never tab out of the document by accident
            return false;
        }

        int CaretInValue()
        {
            // the TextBox counts "\r\n" as two characters; the value has "\n"
            string raw = editor.Text.Substring(0, Math.Min(editor.TextLength, editor.SelectionStart));
            return raw.Replace("\r\n", "\n").Length;
        }

        internal CanvasBlock SelectedBlock { get { return Selected >= 0 && Selected < Doc.Blocks.Count ? Doc.Blocks[Selected] : null; } }

        sealed class EditBox : TextBox
        {
            public Func<Keys, bool> Keys;
            protected override bool ProcessCmdKey(ref Message msg, System.Windows.Forms.Keys keyData)
            {
                if (Keys != null && Keys(keyData)) return true;
                return base.ProcessCmdKey(ref msg, keyData);
            }
        }
    }

    // ====================================================================== the floating toolbar
    internal sealed class FloatBar : Control
    {
        readonly CanvasCard o; readonly DocSurface s;
        readonly List<Tuple<RectangleF, string>> items = new List<Tuple<RectangleF, string>>();
        int hover = -1;
        public FloatBar(CanvasCard owner, DocSurface surface)
        {
            o = owner; s = surface;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
            SetStyle(ControlStyles.Selectable, false);
            BackColor = CanvasCard.Bg;
            Height = o.Px(46);
        }

        // in a .txt doc only "more" makes sense (headings, lists and tables can't be saved into plain text)
        public void Reflow()
        {
            items.Clear();
            float x = o.Px(8), h = Height, bw = o.Px(38);
            Action<string, float> add = delegate (string id, float w) { items.Add(Tuple.Create(new RectangleF(x, o.Px(5), w, h - o.Px(10)), id)); x += w + o.Px(2); };
            if (!o.Doc.Plain)
            {
                add("table", bw);
                add("type", o.Px(128));
                add("bullet", bw); add("numbered", bw);
                add("add", bw);
            }
            add("more", bw);
            Width = (int)(x + o.Px(6));
            using (var p = Renderer.RoundRect(0, 0, Width, Height, Height / 2f)) Region = new Region(p);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics; CanvasCard.Prep(g);
            g.Clear(CanvasCard.PanelBg);
            using (var pen = new Pen(CanvasCard.Line, Math.Max(1, o.K))) using (var p = Renderer.RoundRect(0.5f, 0.5f, Width - 1.5f, Height - 1.5f, Height / 2f - 1)) g.DrawPath(pen, p);
            for (int i = 0; i < items.Count; i++)
            {
                var r = items[i].Item1; string id = items[i].Item2;
                if (i == hover) using (var p = CanvasCard.Pill(r)) using (var b = new SolidBrush(CanvasCard.Hover)) g.FillPath(b, p);
                float cx = r.X + r.Width / 2, cy = r.Y + r.Height / 2, u = o.K;
                using (var pen = new Pen(CanvasCard.Body, Math.Max(1.2f, 1.5f * u)) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                using (var br = new SolidBrush(CanvasCard.Body))
                {
                    switch (id)
                    {
                        case "table":
                            g.DrawRectangle(pen, cx - 8 * u, cy - 6 * u, 16 * u, 12 * u);
                            g.DrawLine(pen, cx - 8 * u, cy - 2 * u, cx + 8 * u, cy - 2 * u); g.DrawLine(pen, cx - 8 * u, cy + 2 * u, cx + 8 * u, cy + 2 * u);
                            g.DrawLine(pen, cx - 2.5f * u, cy - 6 * u, cx - 2.5f * u, cy + 6 * u); g.DrawLine(pen, cx + 2.5f * u, cy - 6 * u, cx + 2.5f * u, cy + 6 * u);
                            break;
                        case "type":
                        {
                            var f = o.F(o.Sans, 13, false, false);
                            string t = CanvasCard.KindLabel(s.SelectedBlock);
                            g.DrawString(t, f, br, new RectangleF(r.X + o.Px(12), cy - f.GetHeight(g) / 2, r.Width - o.Px(30), f.GetHeight(g) + 1), CanvasCard.Typo);
                            float ax = r.Right - o.Px(14);
                            g.DrawLine(pen, ax - 4 * u, cy - 2 * u, ax, cy + 2 * u); g.DrawLine(pen, ax, cy + 2 * u, ax + 4 * u, cy - 2 * u);
                            using (var lp = new Pen(CanvasCard.Line, Math.Max(1, u))) { g.DrawLine(lp, r.X, r.Y + 6 * u, r.X, r.Bottom - 6 * u); g.DrawLine(lp, r.Right, r.Y + 6 * u, r.Right, r.Bottom - 6 * u); }
                            break;
                        }
                        case "bullet":
                            for (int k = -1; k <= 1; k++) { g.FillEllipse(br, cx - 8 * u, cy + k * 5 * u - 1.5f * u, 3 * u, 3 * u); g.DrawLine(pen, cx - 2 * u, cy + k * 5 * u, cx + 8 * u, cy + k * 5 * u); }
                            break;
                        case "numbered":
                        {
                            var f = o.F(o.Sans, 8.5f, true, false);
                            for (int k = -1; k <= 1; k++) { g.DrawString((k + 2).ToString(CultureInfo.InvariantCulture), f, br, cx - 10 * u, cy + k * 5 * u - f.GetHeight(g) / 2, CanvasCard.Typo); g.DrawLine(pen, cx - 2 * u, cy + k * 5 * u, cx + 8 * u, cy + k * 5 * u); }
                            break;
                        }
                        case "add":
                            g.DrawLine(pen, cx - 7 * u, cy, cx + 7 * u, cy); g.DrawLine(pen, cx, cy - 7 * u, cx, cy + 7 * u);
                            break;
                        case "more":
                            for (int k = -1; k <= 1; k++) g.FillEllipse(br, cx + k * 6 * u - 1.8f * u, cy - 1.8f * u, 3.6f * u, 3.6f * u);
                            break;
                    }
                }
            }
        }

        int At(Point p) { return items.FindIndex(t => t.Item1.Contains(p)); }
        protected override void OnMouseMove(MouseEventArgs e) { base.OnMouseMove(e); int h = At(e.Location); if (h != hover) { hover = h; Invalidate(); } Cursor = h >= 0 ? Cursors.Hand : Cursors.Default; }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); if (hover >= 0) { hover = -1; Invalidate(); } }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            int h = At(e.Location);
            if (h < 0) return;
            var r = items[h].Item1; var below = new Point((int)r.X, 0);
            switch (items[h].Item2)
            {
                case "table": o.Insert(CanvasEdit.NewTable(o.Doc.Blocks), false); break;
                case "type": o.TypeMenu(this, Above(r, 6)); break;
                case "bullet": o.ToggleList(false); break;
                case "numbered": o.ToggleList(true); break;
                case "add": o.AddMenu(this, Above(r, 4)); break;
                case "more": o.MoreMenu(this, Above(r, 3)); break;
            }
            Invalidate();
        }

        // menus open upwards (the toolbar sits at the bottom of the window)
        Point Above(RectangleF r, int itemCount) { return new Point((int)r.X, -o.Px(8) - itemCount * o.Px(26) - o.Px(8)); }
    }

    // ====================================================================== Milo in the corner
    internal sealed class FaceBox : Control
    {
        readonly CanvasCard o;
        readonly Timer t = new Timer { Interval = 2200 };
        string faceName = "idle";
        public FaceBox(CanvasCard owner)
        {
            o = owner;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.SupportsTransparentBackColor, true);
            SetStyle(ControlStyles.Selectable, false);
            BackColor = CanvasCard.Bg;
            Size = new Size(o.Px(60), o.Px(60));
            t.Tick += delegate { t.Stop(); faceName = "idle"; Invalidate(); };
        }

        public void Happy() { faceName = "happy"; Invalidate(); t.Stop(); t.Start(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics; CanvasCard.Prep(g);
            g.Clear(CanvasCard.Bg);
            Skin skin = null;
            try { var src = CanvasCard.SkinSource; skin = src != null ? src() : null; } catch { }
            var p = new Pose { Face = faceName, ShadowAlpha = 0, Skin = skin };
            // Milo's design box is about x -10…330, y 20…330 (antenna to feet)
            float sc = Width / 340f;
            var st = g.Save();
            g.ScaleTransform(sc, sc); g.TranslateTransform(10, -20);
            try { Renderer.Draw(g, p); } catch { }
            g.Restore(st);
        }

        protected override void Dispose(bool disposing) { if (disposing) t.Dispose(); base.Dispose(disposing); }
    }
}
