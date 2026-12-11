// MiloBar.cs — the Ctrl+M bar: one quiet input that grows out of Milo's shadow.
//
// Design notes
//   • morph, don't pop: it starts as the little shadow under Milo and springs out to full width (slight overshoot),
//     like a Dynamic Island; closing runs the same spring backwards, so Esc mid-animation reverses smoothly
//   • one thing on screen: an orange presence dot (Milo's antenna, pulsing 1 Hz), your text, a tiny key hint
//   • Milo's palette from the showcase page: white → warm cream, hairline border, soft layered shadow, orange accent
//   • answers type themselves out below a hairline; the bar grows with a spring and lifts if it runs out of room
// It's a per-pixel-alpha (layered) window like Milo himself, so the text editing is drawn by hand.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Linq;
using System.Windows.Forms;

namespace Milo
{
    public class MiloBar : Form
    {
        // ---- palette (from the showcase page)
        static readonly Color Ink = Color.FromArgb(20, 20, 22), Body = Color.FromArgb(63, 63, 70), Hint = Color.FromArgb(161, 161, 170),
                              Cream = Color.FromArgb(251, 248, 244), Line = Color.FromArgb(231, 227, 221), ChipBg = Color.FromArgb(242, 239, 234),
                              Orange = Color.FromArgb(255, 122, 26);

        public event Action<string> Submitted;
        public event Action Folded;      // fired when the close animation has finished
        public event Action<bool> TalkKey;   // hold Space in an empty bar: true on press, false on release

        // voice: while listening the dot becomes a live mic level; Status replaces the placeholder ("listening…", what was heard)
        public bool Listening;
        public Func<float> Level;
        public string Status;
        bool spaceDown;

        readonly float k;                                       // DPI scale
        readonly int M, W, InputH, MaxReplyH;                   // margin (for the shadow), body width, input row height
        readonly Font fText, fReply, fChip;
        IntPtr memDC, dib, oldBmp; Bitmap canvas; int cw, ch;
        readonly Timer timer = new Timer { Interval = 15 };
        readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
        double t, last;

        // springs: open/close morph, body height, vertical position
        float o, oVel, oT, oK = 190, oC = 17;
        float h, hVel, hT;
        float top, topVel, topT;
        float centerX, workBottom;
        bool closing, closedRaised;

        // text
        string text = "", placeholder;
        int caret; bool allSelected; float scrollX;
        readonly List<string> history; int histIdx = -1;
        // reply
        string reply = ""; float revealed; bool thinking; double thinkSince;

        public float CurrentTop { get { return top; } }
        public float Left0 { get { return centerX - W / 2f; } }
        public float BodyWidth { get { return W; } }
        public bool IsClosing { get { return closing; } }

        public MiloBar(float dpiScale, string placeholderText, List<string> sharedHistory)
        {
            k = dpiScale; placeholder = placeholderText; history = sharedHistory;
            M = Px(30); W = Px(400); InputH = Px(52); MaxReplyH = Px(170);
            fText = PickFont(15.5f * k, FontStyle.Regular, "Segoe UI Variable Text", "Segoe UI");
            fReply = PickFont(14f * k, FontStyle.Regular, "Segoe UI Variable Text", "Segoe UI");
            fChip = PickFont(10.5f * k, FontStyle.Regular, "Cascadia Mono", "Consolas");
            FormBorderStyle = FormBorderStyle.None; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual; Text = "Milo";
            KeyPreview = true;
            cw = W + M * 2; ch = InputH + MaxReplyH + M * 2;
            BuildCanvas();
            timer.Tick += delegate { Frame(); };
            Deactivate += delegate { BeginClose(); };            // click anywhere else → it folds back into Milo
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
            get { var cp = base.CreateParams; cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_TOPMOST; return cp; }
        }

        /// <summary>Tests only: draw into an ordinary bitmap instead of a Win32 layered window.</summary>
        public static bool Headless;

        void BuildCanvas()
        {
            if (Headless) { canvas = new Bitmap(cw, ch, PixelFormat.Format32bppPArgb); return; }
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
            if (Headless) { base.OnFormClosed(e); return; } Native.SelectObject(memDC, oldBmp); Native.DeleteObject(dib); Native.DeleteDC(memDC);
            base.OnFormClosed(e);
        }

        // ================================================================== lifecycle
        /// <summary>Grow out of the point under Milo's feet. topY = where the bar's top edge should end up.</summary>
        public void OpenAt(float cx, float topY, float workAreaBottom)
        {
            centerX = cx; workBottom = workAreaBottom;
            top = topT = topY; o = 0; oT = 1; h = Px(10); hT = InputH;
            Show(); Activate(); Focus();
            timer.Start();
        }

        public void BeginClose()
        {
            if (closing) return;
            closing = true; oT = 0; oK = 280; oC = 26;
        }

        public void SetThinking(bool on) { thinking = on; thinkSince = t; if (on) { reply = ""; revealed = 0; } Relayout(); }

        public void ShowReply(string r)
        {
            thinking = false;
            reply = (r ?? "").Trim(); revealed = 0;
            Relayout();
        }

        void Relayout()
        {
            float target = InputH;
            if (thinking) target = InputH;
            else if (reply.Length > 0)
                using (var g = Graphics.FromImage(canvas))
                {
                    var sz = g.MeasureString(reply, fReply, W - Px(44));
                    target = InputH + Px(1) + Math.Min(MaxReplyH, sz.Height + Px(22));
                }
            hT = target;
            // not enough room below? lift the whole thing (Milo, standing on it, rises too)
            float bottom = topT + hT + Px(14);
            if (bottom > workBottom) topT -= bottom - workBottom;
        }

        // ================================================================== keyboard
        protected override bool IsInputKey(Keys keyData) { return true; }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            bool ctrl = (keyData & Keys.Control) != 0;
            Keys key = keyData & Keys.KeyCode;
            if (closing) return true;
            if (key == Keys.Space && !ctrl && text.Length == 0 && TalkKey != null)
            {
                if (!spaceDown) { spaceDown = true; TalkKey(true); }   // key repeat while held is ignored
                return true;
            }
            switch (key)
            {
                case Keys.Escape: BeginClose(); return true;
                case Keys.Enter:
                    if (text.Trim().Length > 0 && !thinking)
                    {
                        string q = text.Trim();
                        history.Remove(q); history.Insert(0, q); if (history.Count > 30) history.RemoveAt(30);
                        histIdx = -1; text = ""; caret = 0; scrollX = 0; allSelected = false;
                        if (Submitted != null) Submitted(q);
                    }
                    return true;
                case Keys.Left: if (allSelected) { allSelected = false; caret = 0; } else caret = Math.Max(0, ctrl ? WordLeft() : caret - 1); return true;
                case Keys.Right: if (allSelected) { allSelected = false; caret = text.Length; } else caret = Math.Min(text.Length, ctrl ? WordRight() : caret + 1); return true;
                case Keys.Home: allSelected = false; caret = 0; return true;
                case Keys.End: allSelected = false; caret = text.Length; return true;
                case Keys.Up:
                    if (history.Count > 0) { histIdx = Math.Min(history.Count - 1, histIdx + 1); text = history[histIdx]; caret = text.Length; allSelected = false; }
                    return true;
                case Keys.Down:
                    if (histIdx > 0) { histIdx--; text = history[histIdx]; } else { histIdx = -1; text = ""; }
                    caret = text.Length; allSelected = false; return true;
                case Keys.Back:
                    if (allSelected) { text = ""; caret = 0; allSelected = false; }
                    else if (caret > 0) { int from = ctrl ? WordLeft() : caret - 1; text = text.Remove(from, caret - from); caret = from; }
                    return true;
                case Keys.Delete:
                    if (allSelected) { text = ""; caret = 0; allSelected = false; }
                    else if (caret < text.Length) text = text.Remove(caret, 1);
                    return true;
            }
            if (ctrl && key == Keys.A) { allSelected = text.Length > 0; return true; }
            if (ctrl && key == Keys.V)
            {
                string clip = "";
                try { clip = Clipboard.GetText(); } catch { }
                clip = clip.Replace("\r", " ").Replace("\n", " ").Replace("\t", " ");
                Insert(clip);
                return true;
            }
            if (ctrl && key == Keys.C && allSelected) { try { Clipboard.SetText(text); } catch { } return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnKeyUp(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Space && spaceDown) { spaceDown = false; if (TalkKey != null) TalkKey(false); e.Handled = true; return; }
            base.OnKeyUp(e);
        }

        protected override void OnKeyPress(KeyPressEventArgs e)
        {
            if (closing || e.KeyChar < 32 || e.KeyChar == 127) return;
            Insert(e.KeyChar.ToString());
            e.Handled = true;
        }

        void Insert(string s)
        {
            if (string.IsNullOrEmpty(s)) return;
            if (allSelected) { text = ""; caret = 0; allSelected = false; }
            if (text.Length + s.Length > 400) s = s.Substring(0, Math.Max(0, 400 - text.Length));
            text = text.Insert(caret, s); caret += s.Length; histIdx = -1;
        }

        int WordLeft() { int i = caret; while (i > 0 && text[i - 1] == ' ') i--; while (i > 0 && text[i - 1] != ' ') i--; return i; }
        int WordRight() { int i = caret; while (i < text.Length && text[i] == ' ') i++; while (i < text.Length && text[i] != ' ') i++; return i; }

        // ================================================================== animation + drawing
        void Frame()
        {
            t = clock.Elapsed.TotalSeconds; float dt = (float)Math.Min(0.05, t - last); last = t;
            int n = Math.Max(1, (int)Math.Ceiling(dt * 240)); float sdt = dt / n;
            for (int i = 0; i < n; i++)
            {
                oVel += (-oK * (o - oT) - oC * oVel) * sdt; o += oVel * sdt;
                hVel += (-260 * (h - hT) - 30 * hVel) * sdt; h += hVel * sdt;
                topVel += (-220 * (top - topT) - 30 * topVel) * sdt; top += topVel * sdt;
            }
            if (reply.Length > 0 && revealed < reply.Length) revealed = Math.Min(reply.Length, revealed + dt * 75);   // typewriter
            if (closing && o < 0.03f)
            {
                timer.Stop(); Hide();
                if (!closedRaised) { closedRaised = true; if (Folded != null) Folded(); }
                BeginInvoke((Action)Close);
                return;
            }
            Render();
        }

        /// <summary>Tests only: render one frame of a given state and return the pixels.</summary>
        public Bitmap TestFrame(float open, string typed, bool think, string replyText, float reveal, double time)
        {
            o = open; text = typed; caret = typed.Length; thinking = think; reply = replyText ?? ""; revealed = reveal; t = time; workBottom = 99999;
            Relayout(); h = hT; Render(); return canvas;
        }

        static float Clamp01(float v) { return v < 0 ? 0 : v > 1 ? 1 : v; }

        void Render()
        {
            float p = Math.Max(0, o);
            float bw = Px(64) + (W - Px(64)) * p;                    // starts as Milo's shadow, overshoots a touch, settles
            float bh = Px(10) + (h - Px(10)) * Clamp01(p);
            float bx = (cw - bw) / 2f, by = M;
            float radius = Math.Min(bh / 2f, reply.Length > 0 || thinking ? Px(22) : bh / 2f);
            float contentA = Clamp01((p - 0.55f) / 0.4f);

            using (var g = Graphics.FromImage(canvas))
            {
                g.Clear(Color.Transparent);
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                // soft, layered shadow (ambient + key light)
                for (int i = 6; i >= 1; i--)
                {
                    float grow = i * Px(2.2f);
                    using (var path = Renderer.RoundRect(bx - grow, by - grow + Px(6), bw + grow * 2, bh + grow * 2, radius + grow))
                    using (var b = new SolidBrush(Color.FromArgb((int)(7 * p), 0, 0, 0))) g.FillPath(b, path);
                }
                using (var path = Renderer.RoundRect(bx, by + Px(1.5f), bw, bh, radius))
                using (var b = new SolidBrush(Color.FromArgb((int)(18 * p), 0, 0, 0))) g.FillPath(b, path);

                // body: white → warm cream, hairline border, inner top highlight
                using (var path = Renderer.RoundRect(bx, by, bw, bh, radius))
                {
                    using (var lg = new LinearGradientBrush(new PointF(0, by), new PointF(0, by + bh + 1), Color.White, Cream)) g.FillPath(lg, path);
                    using (var pen = new Pen(Line, Math.Max(1, k))) g.DrawPath(pen, path);
                }
                if (contentA <= 0) { Present(p); return; }

                var clip = g.Clip;
                using (var path = Renderer.RoundRect(bx, by, bw, bh, radius)) g.SetClip(path);
                int ca = (int)(255 * contentA);
                float midY = by + InputH / 2f;

                // presence: Milo's antenna light (1 Hz pulse) — or three thinking dots
                float dotX = bx + Px(22);
                if (Listening)
                {
                    float lv = Level != null ? Level() : 0;
                    float hr = Px(6) + Px(9) * Math.Min(1, lv * 1.8f);
                    using (var b = new SolidBrush(Color.FromArgb((int)(ca * 0.25), Orange))) g.FillEllipse(b, dotX - hr, midY - hr, hr * 2, hr * 2);
                    using (var b = new SolidBrush(Color.FromArgb(ca, 230, 60, 50))) g.FillEllipse(b, dotX - Px(4.5f), midY - Px(4.5f), Px(9), Px(9));
                }
                else if (thinking)
                {
                    for (int i = 0; i < 3; i++)
                    {
                        double ph = Math.Max(0, Math.Sin((t - thinkSince) * 6 - i * 0.7));
                        using (var b = new SolidBrush(Color.FromArgb((int)(ca * (0.3 + 0.7 * ph)), Orange)))
                            g.FillEllipse(b, dotX - Px(6) + i * Px(7), midY - Px(2.5f) - (float)ph * Px(2.5f), Px(5), Px(5));
                    }
                }
                else
                {
                    float pulse = (float)(0.5 + 0.5 * Math.Sin(2 * Math.PI * t));
                    float hr = Px(6) + Px(4) * pulse;
                    using (var b = new SolidBrush(Color.FromArgb((int)(ca * (0.12 + 0.18 * pulse)), Orange))) g.FillEllipse(b, dotX - hr, midY - hr, hr * 2, hr * 2);
                    using (var b = new SolidBrush(Color.FromArgb(ca, Orange))) g.FillEllipse(b, dotX - Px(4), midY - Px(4), Px(8), Px(8));
                    using (var b = new SolidBrush(Color.FromArgb((int)(ca * 0.7), 255, 255, 255))) g.FillEllipse(b, dotX - Px(2.2f), midY - Px(2.6f), Px(2.4f), Px(2.4f));
                }

                // key hint chip on the right
                string chip = Listening ? "release" : text.Length > 0 ? "enter" : TalkKey != null ? "hold space" : "esc";
                var chipSz = g.MeasureString(chip, fChip, PointF.Empty, StringFormat.GenericTypographic);
                float chipW = chipSz.Width + Px(12), chipH = Px(20), chipX = bx + bw - Px(16) - chipW;
                using (var path = Renderer.RoundRect(chipX, midY - chipH / 2, chipW, chipH, Px(6)))
                using (var b = new SolidBrush(Color.FromArgb(ca, ChipBg))) g.FillPath(b, path);
                using (var b = new SolidBrush(Color.FromArgb((int)(ca * 0.85), 138, 138, 146)))
                    g.DrawString(chip, fChip, b, chipX + Px(6), midY - chipSz.Height / 2 - Px(0.5f), StringFormat.GenericTypographic);

                // the text you're typing (scrolls to keep the caret visible)
                float tx = bx + Px(42), tw = chipX - Px(12) - tx;
                var fmt = new StringFormat(StringFormat.GenericTypographic) { FormatFlags = StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap };
                float textH = fText.GetHeight(g);
                float caretPx = text.Length == 0 ? 0 : g.MeasureString(text.Substring(0, caret), fText, PointF.Empty, fmt).Width;
                if (caretPx - scrollX > tw - Px(4)) scrollX = caretPx - tw + Px(4);
                if (caretPx - scrollX < 0) scrollX = caretPx;
                var textClip = g.Clip;
                g.SetClip(new RectangleF(tx - Px(2), by, tw + Px(4), InputH), CombineMode.Intersect);
                if (text.Length == 0)
                    using (var b = new SolidBrush(Color.FromArgb(ca, Hint)))
                        g.DrawString(Status ?? (thinking ? "milo is thinking…" : placeholder), fText, b, tx + Px(5), midY - textH / 2, fmt);   // a step right of the caret
                else
                {
                    if (allSelected)
                    {
                        float full = g.MeasureString(text, fText, PointF.Empty, fmt).Width;
                        using (var b = new SolidBrush(Color.FromArgb((int)(ca * 0.25), Orange))) g.FillRectangle(b, tx - scrollX, midY - textH / 2, full, textH);
                    }
                    using (var b = new SolidBrush(Color.FromArgb(ca, Ink))) g.DrawString(text, fText, b, tx - scrollX, midY - textH / 2, fmt);
                }
                // caret: soft fade blink, Milo-orange
                if (!closing && (ContainsFocus || Headless))
                {
                    float blink = (float)(0.55 + 0.45 * Math.Cos(t * Math.PI * 2 / 1.1));
                    using (var b = new SolidBrush(Color.FromArgb((int)(ca * blink), Orange)))
                        g.FillRectangle(b, tx + caretPx - scrollX, midY - Px(10), Math.Max(1.5f, Px(1.8f)), Px(20));
                }
                g.Clip = textClip;

                // reply area: hairline, then Milo's answer typing itself out
                if (reply.Length > 0 && bh > InputH + Px(4))
                {
                    using (var pen = new Pen(Color.FromArgb(ca, 238, 234, 228), Math.Max(1, k))) g.DrawLine(pen, bx + Px(18), by + InputH, bx + bw - Px(18), by + InputH);
                    string shown = reply.Substring(0, (int)Math.Min(reply.Length, revealed));
                    var r = new RectangleF(bx + Px(22), by + InputH + Px(11), bw - Px(44), bh - InputH - Px(16));
                    using (var b = new SolidBrush(Color.FromArgb(ca, Body))) g.DrawString(shown, fReply, b, r, new StringFormat { Trimming = StringTrimming.EllipsisWord });
                }
                g.Clip = clip;
            }
            Present(p);
        }

        void Present(float p)
        {
            if (Headless) return;
            var dst = new Native.POINT((int)Math.Round(centerX - cw / 2f), (int)Math.Round(top - M));
            var size = new Native.SIZE(cw, ch); var src = new Native.POINT(0, 0);
            var blend = new Native.BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = (byte)(255 * Clamp01(p * 1.6f)), AlphaFormat = 1 };
            Native.UpdateLayeredWindow(Handle, IntPtr.Zero, ref dst, ref size, memDC, ref src, 0, ref blend, 2);
        }
    }
}
