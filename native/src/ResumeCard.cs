// ResumeCard.cs — the "Where was I?" card: a small per-pixel-alpha window above Milo, in the bar's palette (white →
// warm cream, hairline border, soft layered shadow, orange accent). It never takes focus (WS_EX_NOACTIVATE +
// ShowWithoutActivation + MA_NOACTIVATE), so whatever you were typing into keeps the keyboard. Because it has no focus,
// Esc and click-away are noticed by polling GetAsyncKeyState (the key/click still goes to the app you pressed it in).
// It closes by itself after ~25 s. Rows with a folder are clickable: VS Code ("code" on PATH) if found, else Explorer.
// The same card shows the agent shift panel (/shift, Shift.cs) and the meeting brief (Meeting.cs): any title + message + CardRows.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace Milo
{
    /// <summary>One row of the card: a section heading (Section set) or an item with up to two lines under it.</summary>
    public sealed class CardRow
    {
        public string Section;              // non-null = a section heading row
        public string Main, Sub, Sub2, Right, Path;
        public bool Dot;                    // orange "needs you" dot
        public Action Click;                // clicking runs this instead of opening Path (e.g. a meeting link, "Summarize")
        public RectangleF Box;
        public bool Clickable { get { return Section == null && (Path != null || Click != null); } }
    }

    public class ResumeCard : Form
    {
        static readonly Color Ink = Color.FromArgb(20, 20, 22), Body = Color.FromArgb(63, 63, 70), Hint = Color.FromArgb(161, 161, 170),
                              Cream = Color.FromArgb(251, 248, 244), Line = Color.FromArgb(231, 227, 221), ChipBg = Color.FromArgb(242, 239, 234),
                              Orange = Color.FromArgb(255, 122, 26), HoverBg = Color.FromArgb(246, 241, 234);

        public const double LifetimeSeconds = 25;

        readonly string title, message;
        readonly float k;
        readonly int M, W;
        readonly Font fTitle, fMain, fSub, fChip;
        readonly List<CardRow> rows = new List<CardRow>();
        IntPtr memDC, dib, oldBmp; Bitmap canvas; int cw, ch, bodyH;
        readonly Timer timer = new Timer { Interval = 15 };
        readonly Stopwatch clock = Stopwatch.StartNew();
        float a, aT = 1, rise;                  // fade + small rise on open
        int hover = -1, posX, posY;
        bool closing, mouseWasDown, escWasDown;

        public event Action Dismissed;

        public ResumeCard(ResumeModel m, float dpiScale) : this(m.Title, m.Message, RowsOf(m), dpiScale, "Milo · where was I?") { }

        public ResumeCard(string cardTitle, string cardMessage, IEnumerable<CardRow> cardRows, float dpiScale, string windowText = "Milo")
        {
            title = cardTitle ?? ""; message = cardMessage; k = dpiScale;
            if (cardRows != null) rows.AddRange(cardRows.Where(r => r != null));
            M = Px(24); W = Px(340);
            fTitle = PickFont(14.5f * k, FontStyle.Bold, "Segoe UI Variable Text", "Segoe UI");
            fMain = PickFont(13f * k, FontStyle.Regular, "Segoe UI Variable Text", "Segoe UI");
            fSub = PickFont(11.5f * k, FontStyle.Regular, "Segoe UI Variable Text", "Segoe UI");
            fChip = PickFont(10f * k, FontStyle.Regular, "Cascadia Mono", "Consolas");
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual; Text = windowText;
            Layout0();
            BuildCanvas();
            timer.Tick += delegate { Frame(); };
        }

        int Px(float v) { return (int)Math.Round(v * k); }

        static Font PickFont(float px, FontStyle style, params string[] names)
        {
            foreach (var n in names)
                if (FontFamily.Families.Any(f => string.Equals(f.Name, n, StringComparison.OrdinalIgnoreCase))) return new Font(n, px, style, GraphicsUnit.Pixel);
            return new Font(FontFamily.GenericSansSerif, px, style, GraphicsUnit.Pixel);
        }

        protected override CreateParams CreateParams
        {
            get { var cp = base.CreateParams; cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST | Native.WS_EX_NOACTIVATE; return cp; }
        }
        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_MOUSEACTIVATE) { m.Result = (IntPtr)Native.MA_NOACTIVATE; return; }   // clicking a row never steals focus
            base.WndProc(ref m);
        }

        // ================================================================== content
        static List<CardRow> RowsOf(ResumeModel m)
        {
            var rows = new List<CardRow>();
            if (m.Last.Count > 0)
            {
                rows.Add(new CardRow { Section = m.LastHeading });
                foreach (var i in m.Last)
                    rows.Add(new CardRow { Main = i.Label, Sub = i.Hint, Right = ResumeBuilder.Duration(i.Seconds), Path = i.Path });
            }
            if (m.Agents.Count > 0)
            {
                rows.Add(new CardRow { Section = "Waiting on you" });
                foreach (var g in m.Agents)
                    rows.Add(new CardRow { Main = g.Project ?? "Claude Code", Sub = ResumeBuilder.AgentState(g.State), Right = ResumeBuilder.Ago(g.TsUtc, m.NowUtc), Path = g.Path, Dot = g.State == "attention" });
            }
            if (m.Repos.Count > 0)
            {
                rows.Add(new CardRow { Section = m.Kind == ResumeKind.Morning ? "Open loops" : "Uncommitted / unpushed" });
                foreach (var r in m.Repos)
                    rows.Add(new CardRow { Main = r.Name, Sub = r.Detail, Path = r.Path });
            }
            return rows;
        }

        float TitleH { get { return Px(46); } }
        float SectionH { get { return Px(24); } }
        float RowH { get { return Px(42); } }

        void Layout0()
        {
            float y = TitleH;
            if (message != null)
            {
                using (var bmp = new Bitmap(1, 1)) using (var g = Graphics.FromImage(bmp))
                    y += g.MeasureString(message, fSub, W - Px(36)).Height + Px(8);
            }
            foreach (var r in rows)
            {
                float h = r.Section != null ? SectionH : r.Sub2 != null ? RowH + Px(16) : RowH;
                r.Box = new RectangleF(M + Px(8), M + y, W - Px(16), h);   // canvas (= window client) coordinates
                y += h;
            }
            bodyH = (int)Math.Ceiling(y + Px(10));
            cw = W + M * 2; ch = bodyH + M * 2;
        }

        void BuildCanvas()
        {
            IntPtr screen = Native.GetDC(IntPtr.Zero);
            memDC = Native.CreateCompatibleDC(screen);
            Native.ReleaseDC(IntPtr.Zero, screen);
            var bi = new Native.BITMAPINFOHEADER { biSize = 40, biWidth = cw, biHeight = -ch, biPlanes = 1, biBitCount = 32 };
            IntPtr bits;
            dib = Native.CreateDIBSection(memDC, ref bi, 0, out bits, IntPtr.Zero, 0);
            oldBmp = Native.SelectObject(memDC, dib);
            canvas = new Bitmap(cw, ch, cw * 4, PixelFormat.Format32bppPArgb, bits);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            timer.Stop();
            canvas.Dispose();
            Native.SelectObject(memDC, oldBmp); Native.DeleteObject(dib); Native.DeleteDC(memDC);
            base.OnFormClosed(e);
        }

        // ================================================================== lifecycle
        /// <summary>Show above the point (cx, aboveY) — Milo's head — or below belowY if there's no room; clamped to the work area.</summary>
        public void ShowNear(float cx, float aboveY, float belowY, Rectangle work)
        {
            float x = cx - cw / 2f, y = aboveY - ch + M - Px(4);
            if (y + M < work.Top) y = belowY - M + Px(8);
            x = Math.Max(work.Left - M + Px(8), Math.Min(work.Right - cw + M - Px(8), x));
            y = Math.Max(work.Top - M + Px(8), Math.Min(work.Bottom - ch + M - Px(8), y));
            posX = (int)Math.Round(x); posY = (int)Math.Round(y);
            Location = new Point(posX, posY);   // UpdateLayeredWindow sizes the window to the whole canvas (shadow included)
            Size = new Size(cw, ch);
            rise = Px(8);
            mouseWasDown = Pressed(Native_VK_LBUTTON) || Pressed(Native_VK_RBUTTON);   // a click already in progress isn't a click-away
            escWasDown = Pressed(Native_VK_ESCAPE);
            Show();
            Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            timer.Start();
        }

        public void Dismiss()
        {
            if (closing) return;
            closing = true; aT = 0;
        }

        const int Native_VK_LBUTTON = 0x01, Native_VK_RBUTTON = 0x02, Native_VK_ESCAPE = 0x1B;
        static bool Pressed(int vk) { return (Native.GetAsyncKeyState(vk) & 0x8000) != 0; }

        void Frame()
        {
            double t = clock.Elapsed.TotalSeconds;
            a += (aT - a) * 0.22f;
            rise += (0 - rise) * 0.2f;
            if (closing && a < 0.03f)
            {
                timer.Stop(); Hide();
                var d = Dismissed; Dismissed = null; if (d != null) d();
                BeginInvoke((Action)Close);
                return;
            }
            if (!closing)
            {
                if (t > LifetimeSeconds) Dismiss();
                bool esc = Pressed(Native_VK_ESCAPE);
                if (esc && !escWasDown && t > 0.3) Dismiss();
                escWasDown = esc;
                bool down = Pressed(Native_VK_LBUTTON) || Pressed(Native_VK_RBUTTON);
                if (down && !mouseWasDown && t > 0.4 && !BodyOnScreen.Contains(Cursor.Position)) Dismiss();   // click anywhere else
                mouseWasDown = down;
                int h = HitRow(PointToClient(Cursor.Position));
                if (h != hover) { hover = h; Cursor = hover >= 0 ? Cursors.Hand : Cursors.Default; }
            }
            Render();
            if (!closing && Math.Abs(a - aT) < 0.01f && Math.Abs(rise) < 0.3f) timer.Interval = 50; else timer.Interval = 15;
        }

        Rectangle BodyOnScreen { get { return new Rectangle(posX + M, posY + M, W, bodyH); } }

        int HitRow(Point client)
        {
            if (client.X < M || client.Y < M || client.X > M + W || client.Y > M + bodyH) return -1;
            for (int i = 0; i < rows.Count; i++)
                if (rows[i].Clickable && rows[i].Box.Contains(client)) return i;
            return -1;
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (closing || e.Button != MouseButtons.Left) return;
            int i = HitRow(e.Location);
            if (i < 0) return;
            var click = rows[i].Click;
            if (click != null) { try { click(); } catch { } }
            else OpenFolder(rows[i].Path);
            Dismiss();
        }

        // ================================================================== drawing
        void Render()
        {
            float p = Math.Max(0, Math.Min(1, a));
            float bx = M, by = M + rise, bw = W, bh = bodyH, radius = Px(18);
            using (var g = Graphics.FromImage(canvas))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                for (int i = 6; i >= 1; i--)
                {
                    float grow = i * Px(2.2f);
                    using (var path = Renderer.RoundRect(bx - grow, by - grow + Px(6), bw + grow * 2, bh + grow * 2, radius + grow))
                    using (var b = new SolidBrush(Color.FromArgb(7, 0, 0, 0))) g.FillPath(b, path);
                }
                using (var path = Renderer.RoundRect(bx, by + Px(1.5f), bw, bh, radius))
                using (var b = new SolidBrush(Color.FromArgb(18, 0, 0, 0))) g.FillPath(b, path);
                using (var path = Renderer.RoundRect(bx, by, bw, bh, radius))
                {
                    using (var lg = new LinearGradientBrush(new PointF(0, by), new PointF(0, by + bh + 1), Color.White, Cream)) g.FillPath(lg, path);
                    using (var pen = new Pen(Line, Math.Max(1, k))) g.DrawPath(pen, path);
                }

                var nowrap = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.EllipsisCharacter };

                // title row: Milo's antenna dot, the title, an "esc" chip
                float midY = by + TitleH / 2f;
                float dotX = bx + Px(20);
                using (var b = new SolidBrush(Color.FromArgb(40, Orange))) g.FillEllipse(b, dotX - Px(7), midY - Px(7), Px(14), Px(14));
                using (var b = new SolidBrush(Orange)) g.FillEllipse(b, dotX - Px(4), midY - Px(4), Px(8), Px(8));
                const string chip = "esc";
                var chipSz = g.MeasureString(chip, fChip, PointF.Empty, StringFormat.GenericTypographic);
                float chipW = chipSz.Width + Px(12), chipH = Px(18), chipX = bx + bw - Px(14) - chipW;
                using (var path = Renderer.RoundRect(chipX, midY - chipH / 2, chipW, chipH, Px(6)))
                using (var b = new SolidBrush(ChipBg)) g.FillPath(b, path);
                using (var b = new SolidBrush(Color.FromArgb(217, 138, 138, 146)))
                    g.DrawString(chip, fChip, b, chipX + Px(6), midY - chipSz.Height / 2 - Px(0.5f), StringFormat.GenericTypographic);
                float titleH = fTitle.GetHeight(g);
                using (var b = new SolidBrush(Ink))
                    g.DrawString(title, fTitle, b, new RectangleF(bx + Px(36), midY - titleH / 2, chipX - Px(8) - (bx + Px(36)), titleH + Px(2)), nowrap);
                using (var pen = new Pen(Color.FromArgb(238, 234, 228), Math.Max(1, k))) g.DrawLine(pen, bx + Px(16), by + TitleH, bx + bw - Px(16), by + TitleH);

                if (message != null)
                    using (var b = new SolidBrush(Body))
                        g.DrawString(message, fSub, b, new RectangleF(bx + Px(18), by + TitleH + Px(6), bw - Px(36), bh), StringFormat.GenericTypographic);

                for (int i = 0; i < rows.Count; i++)
                {
                    var r = rows[i];
                    var box = new RectangleF(r.Box.X, r.Box.Y + rise, r.Box.Width, r.Box.Height);
                    if (r.Section != null)
                    {
                        using (var b = new SolidBrush(Hint))
                            g.DrawString(r.Section.ToUpperInvariant(), fChip, b, box.X + Px(10), box.Bottom - Px(16), StringFormat.GenericTypographic);
                        continue;
                    }
                    if (i == hover)
                        using (var path = Renderer.RoundRect(box.X, box.Y + Px(2), box.Width, box.Height - Px(4), Px(10)))
                        using (var b = new SolidBrush(HoverBg)) g.FillPath(b, path);
                    float tx = box.X + Px(10);
                    if (r.Dot)
                    {
                        using (var b = new SolidBrush(Orange)) g.FillEllipse(b, tx, box.Y + Px(11), Px(7), Px(7));
                        tx += Px(12);
                    }
                    float rightW = 0;
                    if (r.Right != null)
                    {
                        var rs = g.MeasureString(r.Right, fSub, PointF.Empty, StringFormat.GenericTypographic);
                        rightW = rs.Width + Px(8);
                        using (var b = new SolidBrush(Hint)) g.DrawString(r.Right, fSub, b, box.Right - Px(10) - rs.Width, box.Y + Px(7), StringFormat.GenericTypographic);
                    }
                    if (r.Clickable)
                    {
                        // a tiny "open" arrow on the right of clickable rows, stronger on hover
                        using (var pen = new Pen(Color.FromArgb(i == hover ? 255 : 90, Orange), Math.Max(1.2f, Px(1.4f))))
                        {
                            float ax = box.Right - Px(14), ay = box.Y + box.Height - Px(14);
                            g.DrawLine(pen, ax - Px(4), ay - Px(3), ax, ay); g.DrawLine(pen, ax - Px(4), ay + Px(3), ax, ay);
                        }
                    }
                    float mainW = box.Right - Px(10) - rightW - tx;
                    using (var b = new SolidBrush(Ink))
                        g.DrawString(r.Main ?? "", fMain, b, new RectangleF(tx, box.Y + Px(5), Math.Max(10, mainW), fMain.GetHeight(g) + Px(2)), nowrap);
                    if (r.Sub != null)
                        using (var b = new SolidBrush(Body))
                            g.DrawString(r.Sub, fSub, b, new RectangleF(tx, box.Y + Px(23), Math.Max(10, box.Right - Px(24) - tx), fSub.GetHeight(g) + Px(2)), nowrap);
                    if (r.Sub2 != null)
                        using (var b = new SolidBrush(Hint))
                            g.DrawString(r.Sub2, fSub, b, new RectangleF(tx, box.Y + Px(39), Math.Max(10, box.Right - Px(24) - tx), fSub.GetHeight(g) + Px(2)), nowrap);
                }
            }
            Present(p);
        }

        void Present(float p)
        {
            var dst = new Native.POINT(posX, posY);
            var size = new Native.SIZE(cw, ch); var src = new Native.POINT(0, 0);
            var blend = new Native.BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = (byte)(255 * p), AlphaFormat = 1 };
            Native.UpdateLayeredWindow(Handle, IntPtr.Zero, ref dst, ref size, memDC, ref src, 0, ref blend, 2);
        }

        // ================================================================== opening a folder
        /// <summary>VS Code if "code" is on PATH, otherwise Explorer. Folders that no longer exist are ignored.</summary>
        public static void OpenFolder(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    if (!Directory.Exists(path)) return;
                    string full = Path.GetFullPath(path);
                    string code = FindOnPath("code.cmd") ?? FindOnPath("code.exe");
                    if (code != null)
                    {
                        // ...\Microsoft VS Code\bin\code.cmd → ...\Microsoft VS Code\Code.exe (no console window, no batch-file quoting)
                        string exe = code.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ? Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(code)) ?? "", "Code.exe") : code;
                        if (File.Exists(exe)) { Process.Start(new ProcessStartInfo(exe, Quote(full)) { UseShellExecute = false }); return; }
                        Process.Start(new ProcessStartInfo(code, Quote(full)) { UseShellExecute = false, CreateNoWindow = true });
                        return;
                    }
                    Process.Start(new ProcessStartInfo("explorer.exe", Quote(full)) { UseShellExecute = true });
                }
                catch { }
            });
        }

        /// <summary>Opens an http(s) link (a meeting's join link) in the default browser. Anything else is ignored.</summary>
        public static void OpenLink(string url)
        {
            Uri u;
            if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out u) || (u.Scheme != Uri.UriSchemeHttps && u.Scheme != Uri.UriSchemeHttp)) return;
            System.Threading.ThreadPool.QueueUserWorkItem(delegate
            {
                try { Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); } catch { }
            });
        }

        static string Quote(string p) { return "\"" + (p.EndsWith("\\") ? p + "." : p) + "\""; }   // a trailing \ would escape the quote

        public static string FindOnPath(string file)
        {
            string path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in path.Split(';'))
            {
                try
                {
                    string d = dir.Trim().Trim('"');
                    if (d.Length == 0) continue;
                    string f = Path.Combine(Environment.ExpandEnvironmentVariables(d), file);
                    if (File.Exists(f)) return f;
                }
                catch { }
            }
            return null;
        }
    }
}
