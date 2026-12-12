// Renderer.cs — draws Milo with GDI+. Pure drawing: no windows, no timers, so it can be tested on its own.
// Geometry is in "design units" (the original 320×340 canvas):
//   body: superellipse |x/a|^n + |y/b|^n = 1, n = 3.2, 2a = 220, 2b = 184   visor: pill, rx 39   side bolts: r 13
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;

namespace Milo
{
    /// <summary>Everything the renderer needs for one frame. Physics/behaviour code fills this in.</summary>
    public class Pose
    {
        public float X, Y, Rot, Sx = 1, Sy = 1, Pitch, Blink = 1, Glow = 0.5f, LookX, LookY, Time, Lift, HatY, HatRot;
        public float ShadowAlpha = 1;
        public string Face = "idle", Outfit = "none";
        public bool Sleeping, ThinkingDots;
        public Skin Skin;   // a skin pack (Packs.cs): its colors and face sprites; null = the built-in look
    }

    /// <summary>
    /// The colors a skin pack may change (PACKS.md lists the keys). Default holds the built-in values exactly; With() derives the
    /// in-between shades from the few a pack gives, so a pack names 1-8 colors and never the whole gradient.
    /// Face accents (red error cross, green tick, pink hearts, gold stars) stay: they mean something.
    /// </summary>
    public sealed class Palette
    {
        public static readonly string[] Keys = { "body", "bodyShade", "visor", "visorDark", "eyes", "antenna", "stem", "bolts" };
        public Color BodyEdge, BodyMid, BodyLight, BodyHighlight, VisorTop, VisorMid, VisorBottom, Eyes,
                     Glow, BulbDark, BulbMid, BulbLight, Stem, BoltLight, BoltDark;

        static Color H(int rgb) { return Color.FromArgb(255, (rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255); }

        internal static readonly Palette Default = new Palette
        {
            BodyEdge = H(0xd4d4d8), BodyMid = H(0xe4e4e7), BodyLight = H(0xf6f6f7), BodyHighlight = Color.White,
            VisorTop = H(0x2a2b31), VisorMid = H(0x121216), VisorBottom = H(0x050506), Eyes = H(0xeaf6ff),
            Glow = H(0xff7a1a), BulbDark = H(0xd4520a), BulbMid = H(0xff7a1a), BulbLight = H(0xffb27a), Stem = H(0xc4c4ca),
            BoltLight = H(0xf4f4f5), BoltDark = H(0xb8b8be)
        };

        public static Color Mix(Color a, Color b, float t)
        {
            t = Math.Max(0, Math.Min(1, t));
            return Color.FromArgb(255, (int)Math.Round(a.R + (b.R - a.R) * t), (int)Math.Round(a.G + (b.G - a.G) * t), (int)Math.Round(a.B + (b.B - a.B) * t));
        }

        /// <summary>The built-in palette with these keys (from Keys; others are ignored) replaced, and the shades between derived.</summary>
        public static Palette With(IDictionary<string, Color> o)
        {
            var d = Default;
            var p = (Palette)d.MemberwiseClone();
            if (o == null) return p;
            Color body, shade, visor, dark, c;
            bool hasBody = o.TryGetValue("body", out body), hasShade = o.TryGetValue("bodyShade", out shade);
            if (hasBody || hasShade)
            {
                if (!hasBody) body = d.BodyLight;
                if (!hasShade) shade = Mix(body, Color.Black, 0.14f);
                p.BodyLight = body; p.BodyEdge = shade; p.BodyMid = Mix(shade, body, 0.4f); p.BodyHighlight = Mix(body, Color.White, 0.6f);
            }
            bool hasVisor = o.TryGetValue("visor", out visor), hasDark = o.TryGetValue("visorDark", out dark);
            if (hasVisor || hasDark)
            {
                if (!hasVisor) visor = d.VisorTop;
                if (!hasDark) dark = Mix(visor, Color.Black, 0.85f);
                p.VisorTop = visor; p.VisorBottom = dark; p.VisorMid = Mix(visor, dark, 0.45f);
            }
            if (o.TryGetValue("eyes", out c)) p.Eyes = c;
            if (o.TryGetValue("antenna", out c)) { p.Glow = c; p.BulbMid = c; p.BulbDark = Mix(c, Color.Black, 0.2f); p.BulbLight = Mix(c, Color.White, 0.5f); }
            if (o.TryGetValue("stem", out c)) p.Stem = c;
            if (o.TryGetValue("bolts", out c)) { p.BoltLight = c; p.BoltDark = Mix(c, Color.Black, 0.25f); }
            return p;
        }
    }

    public static class Renderer
    {
        public const float CX = 160, CY = 175, A = 110, B = 92, N = 3.2f, FOOT = CY + B;
        const float EYE_L = 132, EYE_R = 188, EYE_Y = 172;
        const float VISOR_X = 72, VISOR_Y = 133, VISOR_W = 176, VISOR_H = 78;   // where a skin's face sprite is fitted

        public static readonly string[] Faces = { "idle", "happy", "love", "wow", "sleepy", "thinking", "error", "dizzy",
                                                   "angry", "wink", "starstruck", "working", "done", "sad", "meh", "focus" };
        public static readonly string[] Outfits = { "none", "party", "gradcap", "headphones", "crown", "beanie", "chef" };

        static GraphicsPath bodyPath, visorPath;

        static Renderer()
        {
            bodyPath = Superellipse(CX, CY, A, B, N, 160);
            visorPath = RoundRect(VISOR_X, VISOR_Y, VISOR_W, VISOR_H, 39);
        }

        // ------------------------------------------------------------------ geometry helpers
        public static GraphicsPath Superellipse(float cx, float cy, float a, float b, float n, int steps)
        {
            var pts = new PointF[steps];
            float e = 2f / n;
            for (int i = 0; i < steps; i++)
            {
                double t = i * Math.PI * 2 / steps, c = Math.Cos(t), s = Math.Sin(t);
                pts[i] = new PointF((float)(cx + a * Math.Sign(c) * Math.Pow(Math.Abs(c), e)),
                                    (float)(cy + b * Math.Sign(s) * Math.Pow(Math.Abs(s), e)));
            }
            var p = new GraphicsPath();
            p.AddPolygon(pts);
            return p;
        }

        public static GraphicsPath RoundRect(float x, float y, float w, float h, float r)
        {
            var p = new GraphicsPath();
            float d = Math.Min(r * 2, Math.Min(w, h));
            p.AddArc(x, y, d, d, 180, 90);
            p.AddArc(x + w - d, y, d, d, 270, 90);
            p.AddArc(x + w - d, y + h - d, d, d, 0, 90);
            p.AddArc(x, y + h - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        static GraphicsPath Line(float x0, float y0, float x1, float y1)
        {
            var p = new GraphicsPath(); p.AddLine(x0, y0, x1, y1); return p;
        }

        // quadratic Bézier (SVG "Q") as a cubic
        static GraphicsPath Quad(float x0, float y0, float qx, float qy, float x1, float y1)
        {
            var p = new GraphicsPath();
            p.AddBezier(x0, y0, x0 + 2f / 3 * (qx - x0), y0 + 2f / 3 * (qy - y0),
                        x1 + 2f / 3 * (qx - x1), y1 + 2f / 3 * (qy - y1), x1, y1);
            return p;
        }

        static GraphicsPath Circle(float cx, float cy, float r)
        {
            var p = new GraphicsPath(); p.AddEllipse(cx - r, cy - r, r * 2, r * 2); return p;
        }

        static Color Hex(int rgb, int alpha = 255) { return Color.FromArgb(alpha, (rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255); }

        // ------------------------------------------------------------------ faces: "each mood is just a new pair of eye shapes"
        class Prim
        {
            public GraphicsPath Path; public float Width; public Color Col; public bool Glow = true;
            public Prim(GraphicsPath p, float w, Color c) { Path = p; Width = w; Col = c; }
        }

        static void Pill(List<Prim> L, float c, float y0, float h, Color EYE) { L.Add(new Prim(Line(c, y0 + 9, c, y0 + h - 9), 18, EYE)); }
        static void ArcUp(List<Prim> L, float c, float w, Color EYE) { L.Add(new Prim(Quad(c - 12, 179, c, 157, c + 12, 179), w, EYE)); }
        static void ArcDown(List<Prim> L, float c, float w, Color EYE) { L.Add(new Prim(Quad(c - 12, 170, c, 182, c + 12, 170), w, EYE)); }

        static GraphicsPath Heart(float c)
        {
            var p = new GraphicsPath();
            p.AddBezier(0, 9, -14, 0, -12, -11, -5.5f, -11);
            p.AddBezier(-5.5f, -11, -2.5f, -11, -0.8f, -9, 0, -7);
            p.AddBezier(0, -7, 0.8f, -9, 2.5f, -11, 5.5f, -11);
            p.AddBezier(5.5f, -11, 12, -11, 14, 0, 0, 9);
            p.CloseFigure();
            var m = new Matrix(); m.Translate(c, EYE_Y); m.Scale(1.05f, 1.05f); p.Transform(m);
            return p;
        }

        static GraphicsPath Star(float c)
        {
            var pts = new PointF[10];
            for (int i = 0; i < 10; i++)
            {
                double r = i % 2 == 1 ? 5.2 : 12.5, t = -Math.PI / 2 + i * Math.PI / 5;
                pts[i] = new PointF((float)(c + r * Math.Cos(t)), (float)(EYE_Y + r * Math.Sin(t)));
            }
            var p = new GraphicsPath(); p.AddPolygon(pts); return p;
        }

        static GraphicsPath Spiral(float c)
        {
            var pts = new PointF[61];
            for (int i = 0; i <= 60; i++) { double t = i * 0.3, r = 1 + t * 1.05; pts[i] = new PointF((float)(c + r * Math.Cos(t)), (float)(EYE_Y + r * Math.Sin(t))); }
            var p = new GraphicsPath(); p.AddLines(pts); return p;
        }

        static List<Prim> BuildFace(string f, float t, Color EYE)
        {
            var L = new List<Prim>();
            Color red = Hex(0xff5a4f), green = Hex(0x3ddc84), pink = Hex(0xff5c8a), gold = Hex(0xffc531);
            foreach (float c in new[] { EYE_L, EYE_R })
            {
                bool left = c == EYE_L;
                switch (f)
                {
                    case "happy": ArcUp(L, c, 6, EYE); break;
                    case "love": L.Add(new Prim(Heart(c), 0, pink)); break;
                    case "wow": L.Add(new Prim(Circle(c, EYE_Y, 9.5f), 5, EYE)); break;
                    case "sleepy": ArcDown(L, c, 4.5f, EYE); break;
                    case "thinking": Pill(L, c + 3, 150, 30, EYE); break;
                    case "error":
                        L.Add(new Prim(Line(c - 8, EYE_Y - 8, c + 8, EYE_Y + 8), 5, red));
                        L.Add(new Prim(Line(c + 8, EYE_Y - 8, c - 8, EYE_Y + 8), 5, red)); break;
                    case "dizzy": L.Add(new Prim(Spiral(c), 2.6f, EYE)); break;
                    case "angry":
                        var ap = new GraphicsPath();
                        ap.AddPolygon(new[] { new PointF(c - 10, left ? 158 : 166), new PointF(c + 10, left ? 166 : 158), new PointF(c + 10, 188), new PointF(c - 10, 188) });
                        L.Add(new Prim(ap, 0, EYE)); L.Add(new Prim((GraphicsPath)ap.Clone(), 3, EYE)); break;
                    case "wink": if (left) ArcUp(L, c, 6, EYE); else Pill(L, c, 155, 34, EYE); break;
                    case "starstruck": L.Add(new Prim(Star(c), 0, gold)); break;
                    case "done":
                        var ck = new GraphicsPath(); ck.AddLines(new[] { new PointF(c - 9, EYE_Y), new PointF(c - 3, EYE_Y + 7), new PointF(c + 10, EYE_Y - 7) });
                        L.Add(new Prim(ck, 5, green)); break;
                    case "sad":
                        Pill(L, c, 160, 26, EYE);
                        var tear = new GraphicsPath(); tear.AddBezier(c + 6, 188, c + 9, 193, c + 9, 196, c + 6, 196); tear.AddBezier(c + 6, 196, c + 3, 196, c + 3, 193, c + 6, 188);
                        L.Add(new Prim(tear, 0, Hex(0x8cc8ff))); break;
                    case "meh":
                        var mp = Prim0(RoundRect(c - 11, EYE_Y - 2, 22, 4, 2), Color.FromArgb(41, EYE)); L.Add(mp); break;
                    case "focus": L.Add(new Prim(Line(c - 7.5f, EYE_Y, c + 7.5f, EYE_Y), 7, EYE)); break;
                    case "working": break;
                    default: Pill(L, c, 155, 34, EYE); break;   // idle
                }
            }
            if (f == "working")
                for (int i = 0; i < 3; i++)
                {
                    float bounce = (float)Math.Max(0, Math.Sin(t * 7 - i * 0.9)) * 6;
                    L.Add(new Prim(Circle(140 + i * 20, EYE_Y - bounce, 5.5f), 0, EYE));
                }
            return L;
        }
        static Prim Prim0(GraphicsPath p, Color c) { var x = new Prim(p, 0, c); x.Glow = false; return x; }

        static void DrawPrims(Graphics g, List<Prim> prims)
        {
            // glow pass first (soft halo), then the crisp shapes on top
            foreach (var pr in prims)
            {
                if (!pr.Glow) continue;
                float w = pr.Width > 0 ? pr.Width : 0;
                using (var p1 = new Pen(Color.FromArgb(28, pr.Col), w + 9) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                using (var p2 = new Pen(Color.FromArgb(55, pr.Col), w + 4.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                { g.DrawPath(p1, pr.Path); g.DrawPath(p2, pr.Path); }
            }
            foreach (var pr in prims)
            {
                if (pr.Width > 0)
                    using (var pen = new Pen(pr.Col, pr.Width) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                        g.DrawPath(pen, pr.Path);
                else using (var br = new SolidBrush(pr.Col)) g.FillPath(br, pr.Path);
            }
            foreach (var pr in prims) pr.Path.Dispose();
        }

        /// <summary>
        /// A skin's sprite for this face, fitted into the visor (it still blinks and looks around: the transforms are already set).
        /// False = no sprite for this face or it failed to draw: the caller draws the built-in eyes instead, so a broken skin
        /// can never leave Milo faceless or take the frame down.
        /// </summary>
        static bool DrawSprite(Graphics g, Pose p)
        {
            Bitmap[] frames;
            if (p.Skin == null || p.Skin.Faces == null || !p.Skin.Faces.TryGetValue(p.Face ?? "", out frames) || frames == null || frames.Length == 0) return false;
            var im = g.InterpolationMode; var po = g.PixelOffsetMode;
            try
            {
                long i = (long)Math.Floor(Math.Abs(p.Time) * Math.Max(1, p.Skin.Fps));
                var bmp = frames[(int)(i % frames.Length)];
                float k = Math.Min(VISOR_W / bmp.Width, VISOR_H / bmp.Height), w = bmp.Width * k, h = bmp.Height * k;
                g.InterpolationMode = p.Skin.PixelArt ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = p.Skin.PixelArt ? PixelOffsetMode.Half : PixelOffsetMode.HighQuality;
                g.DrawImage(bmp, new RectangleF(VISOR_X + (VISOR_W - w) / 2, VISOR_Y + (VISOR_H - h) / 2, w, h));
                return true;
            }
            catch { return false; }   // e.g. a bitmap disposed by /packs reload mid-frame
            finally { g.InterpolationMode = im; g.PixelOffsetMode = po; }
        }

        // ------------------------------------------------------------------ outfits: "every hat is a few lines of vector code"
        public static bool HidesAntenna(string outfit) { return outfit != "none" && outfit != "headphones"; }

        static void DrawOutfit(Graphics g, string o)
        {
            switch (o)
            {
                case "party":
                    using (var cone = new GraphicsPath())
                    {
                        cone.AddLine(124, 96, 166, 14); cone.AddLine(166, 14, 198, 96);
                        cone.AddBezier(198, 96, 198 - 2f / 3 * 37, 96 + 2f / 3 * 8, 124 + 2f / 3 * 37, 96 + 2f / 3 * 8, 124, 96);
                        cone.CloseFigure();
                        using (var b = new SolidBrush(Hex(0xff8a1f))) g.FillPath(b, cone);
                        var saved = g.Clip; g.SetClip(cone, CombineMode.Intersect);
                        using (var b = new SolidBrush(Hex(0x4b6bfb)))
                        {
                            g.FillPolygon(b, new[] { new PointF(100, 46), new PointF(230, 34), new PointF(230, 48), new PointF(100, 60) });
                            g.FillPolygon(b, new[] { new PointF(100, 76), new PointF(230, 64), new PointF(230, 80), new PointF(100, 92) });
                        }
                        g.Clip = saved;
                    }
                    using (var b = new SolidBrush(Hex(0xffc531))) g.FillEllipse(b, 157, 5, 18, 18);
                    break;
                case "gradcap":
                    using (var cap = new GraphicsPath())
                    {
                        cap.AddLine(120, 70, 200, 70); cap.AddLine(200, 70, 198, 94);
                        cap.AddBezier(198, 94, 172, 98, 148, 98, 122, 94); cap.CloseFigure();
                        using (var b = new SolidBrush(Hex(0x17171a))) g.FillPath(b, cap);
                    }
                    using (var b = new SolidBrush(Hex(0x232327))) g.FillPolygon(b, new[] { new PointF(74, 62), new PointF(160, 44), new PointF(246, 62), new PointF(160, 76) });
                    using (var pen = new Pen(Hex(0xff8a1f), 3) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                        g.DrawLines(pen, new[] { new PointF(160, 58), new PointF(214, 62), new PointF(214, 84) });
                    using (var b = new SolidBrush(Hex(0xff8a1f))) { g.FillEllipse(b, 156, 54, 8, 8); using (var r = RoundRect(209, 80, 10, 16, 3)) g.FillPath(b, r); }
                    break;
                case "headphones":
                    using (var band = new GraphicsPath())
                    {
                        band.AddBezier(56, 186, 50, 84, 106, 56, 160, 56); band.AddBezier(160, 56, 214, 56, 270, 84, 264, 186);
                        using (var pen = new Pen(Hex(0x17171a), 10) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawPath(pen, band);
                    }
                    using (var dark = new SolidBrush(Hex(0x17171a))) using (var or = new SolidBrush(Hex(0xff8a1f)))
                    {
                        using (var r = RoundRect(40, 156, 28, 62, 10)) g.FillPath(dark, r);
                        using (var r = RoundRect(48, 166, 7, 42, 3.5f)) g.FillPath(or, r);
                        using (var r = RoundRect(252, 156, 28, 62, 10)) g.FillPath(dark, r);
                        using (var r = RoundRect(265, 166, 7, 42, 3.5f)) g.FillPath(or, r);
                    }
                    break;
                case "crown":
                    var crown = new[] { new PointF(118, 96), new PointF(114, 50), new PointF(138, 72), new PointF(160, 42), new PointF(182, 72), new PointF(206, 50), new PointF(202, 96) };
                    using (var b = new SolidBrush(Hex(0xffc531))) g.FillPolygon(b, crown);
                    using (var pen = new Pen(Hex(0xe8a412), 3.5f) { LineJoin = LineJoin.Round }) g.DrawPolygon(pen, crown);
                    using (var b = new SolidBrush(Hex(0xff5c8a))) g.FillEllipse(b, 154, 74, 12, 12);
                    using (var b = new SolidBrush(Hex(0x4b6bfb))) { g.FillEllipse(b, 132, 80, 8, 8); g.FillEllipse(b, 180, 80, 8, 8); }
                    break;
                case "beanie":
                    using (var b = new SolidBrush(Color.White)) g.FillEllipse(b, 143, 27, 34, 34);
                    using (var pen = new Pen(Hex(0xe4e4e7), 2)) g.DrawEllipse(pen, 143, 27, 34, 34);
                    using (var dome = new GraphicsPath())
                    {
                        dome.AddBezier(68, 112, 68, 52, 252, 52, 252, 112); dome.CloseFigure();
                        using (var b = new SolidBrush(Hex(0x2f5bf0))) g.FillPath(b, dome);
                    }
                    using (var pen = new Pen(Hex(0x6f8dff), 3) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    {
                        g.DrawLine(pen, 100, 104, 100, 76); g.DrawLine(pen, 130, 104, 130, 64); g.DrawLine(pen, 160, 104, 160, 60);
                        g.DrawLine(pen, 190, 104, 190, 64); g.DrawLine(pen, 220, 104, 220, 76);
                    }
                    using (var r = RoundRect(56, 100, 208, 26, 13)) using (var b = new SolidBrush(Hex(0x3e68f5))) g.FillPath(b, r);
                    break;
                case "chef":
                    using (var w = new SolidBrush(Color.White)) using (var pen = new Pen(Hex(0xd6d6da), 2.5f))
                    {
                        foreach (var c in new[] { new[] { 118f, 62, 26 }, new[] { 202f, 62, 26 }, new[] { 160f, 44, 34 } })
                        { g.FillEllipse(w, c[0] - c[2], c[1] - c[2], c[2] * 2, c[2] * 2); g.DrawEllipse(pen, c[0] - c[2], c[1] - c[2], c[2] * 2, c[2] * 2); }
                        g.FillRectangle(w, 106, 62, 108, 40);
                        g.DrawLine(pen, 106, 66, 106, 102); g.DrawLine(pen, 214, 66, 214, 102);
                        using (var r = RoundRect(98, 84, 124, 26, 5)) { g.FillPath(w, r); g.DrawPath(pen, r); }
                    }
                    break;
            }
        }

        // ------------------------------------------------------------------ the whole mascot
        /// <summary>Draws Milo. The caller sets g's transform so design units map to pixels.</summary>
        public static void Draw(Graphics g, Pose p)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.CompositingQuality = CompositingQuality.HighQuality;
            var pal = p.Skin != null && p.Skin.Palette != null ? p.Skin.Palette : Palette.Default;
            var baseState = g.Save();

            // ground shadow: shrinks and fades as he rises
            float rx = 86 * (1 - p.Lift * 0.45f), ry = 10;
            int sa = (int)(255 * 0.22f * (1 - p.Lift * 0.6f) * p.ShadowAlpha);
            if (sa > 0)   // soft edge from stacked ellipses (portable; gradient brushes vary between GDI+ builds)
                for (int k = 6; k >= 1; k--)
                {
                    float f = k / 6f;
                    using (var b = new SolidBrush(Color.FromArgb(Math.Max(1, sa / 6), 24, 24, 27)))
                        g.FillEllipse(b, 160 + p.X - rx * f, 316 - ry * f, rx * 2 * f, ry * 2 * f);
                }

            // rig: translate → rotate about the body centre → squash/stretch about the feet
            g.TranslateTransform(p.X, p.Y);
            g.TranslateTransform(CX, CY); g.RotateTransform(p.Rot); g.TranslateTransform(-CX, -CY);
            g.TranslateTransform(CX, FOOT); g.ScaleTransform(p.Sx, p.Sy); g.TranslateTransform(-CX, -FOOT);

            // antenna (hidden under most hats)
            if (!HidesAntenna(p.Outfit))
            {
                var st = g.Save();
                g.TranslateTransform(160, 86); g.RotateTransform(-p.Pitch * 0.8f + p.HatRot * 2); g.TranslateTransform(-160, -86);
                using (var pen = new Pen(pal.Stem, 4.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawLine(pen, 160, 86, 163, 44);
                float hr = 12 + 6 * p.Glow; int ha = (int)(255 * (0.2f + 0.4f * p.Glow) * (p.Sleeping ? 0.35f : 1));
                using (var hp = Circle(163, 38, hr))
                using (var hb = new PathGradientBrush(hp) { CenterColor = Color.FromArgb(ha, pal.Glow), SurroundColors = new[] { Color.FromArgb(0, pal.Glow) } })
                    g.FillPath(hb, hp);
                using (var bp = Circle(163, 38, 9.5f))
                using (var bb = new PathGradientBrush(bp) { CenterPoint = new PointF(159, 34), CenterColor = pal.BulbLight, SurroundColors = new[] { pal.BulbDark } })
                {
                    var blend = new ColorBlend(3);
                    blend.Colors = new[] { pal.BulbDark, pal.BulbMid, pal.BulbLight };
                    blend.Positions = new[] { 0f, 0.55f, 1f };
                    bb.InterpolationColors = blend;
                    g.FillPath(bb, bp);
                }
                using (var sb = new SolidBrush(Color.FromArgb(180, 255, 255, 255))) g.FillEllipse(sb, 157.4f, 32.4f, 5.2f, 5.2f);
                g.Restore(st);
            }

            // side bolts, behind the body
            foreach (float bx in new[] { CX - A - 4, CX + A + 4 })
            {
                using (var bp = Circle(bx, CY + 6, 13))
                using (var bb = new PathGradientBrush(bp) { CenterPoint = new PointF(bx - 3, CY + 1), CenterColor = pal.BoltLight, SurroundColors = new[] { pal.BoltDark } })
                    g.FillPath(bb, bp);
                using (var d = new SolidBrush(Color.FromArgb(140, 161, 161, 170))) g.FillEllipse(d, bx + (bx < CX ? -2 : 2) - 4.5f, CY + 1.5f, 9, 9);
            }

            // body: soft drop shadow, then the lit shell
            var dropState = g.Save();
            g.TranslateTransform(0, 6);
            using (var ds = new SolidBrush(Color.FromArgb(22, 0, 0, 0))) g.FillPath(ds, bodyPath);
            g.Restore(dropState);
            using (var bb = new PathGradientBrush(bodyPath) { CenterPoint = new PointF(CX - 0.2f * A, CY - 0.45f * B) })
            {
                var blend = new ColorBlend(4);
                blend.Colors = new[] { pal.BodyEdge, pal.BodyMid, pal.BodyLight, pal.BodyHighlight };
                blend.Positions = new[] { 0f, 0.15f, 0.45f, 1f };
                bb.InterpolationColors = blend;
                g.FillPath(bb, bodyPath);
            }
            using (var rim = new Pen(Color.FromArgb(200, 255, 255, 255), 2)) g.DrawPath(rim, bodyPath);

            // visor + face (the visor slides down a little when he nods)
            var vs = g.Save();
            g.TranslateTransform(0, p.Pitch * 0.9f);
            using (var vb = new LinearGradientBrush(new PointF(0, VISOR_Y), new PointF(0, VISOR_Y + VISOR_H), pal.VisorTop, pal.VisorBottom))
            {
                var blend = new ColorBlend(3);
                blend.Colors = new[] { pal.VisorTop, pal.VisorMid, pal.VisorBottom };
                blend.Positions = new[] { 0f, 0.35f, 1f };
                vb.InterpolationColors = blend;
                g.FillPath(vb, visorPath);
            }
            using (var hl = RoundRect(96, 140, 96, 7, 3.5f)) using (var hb = new SolidBrush(Color.FromArgb(33, 255, 255, 255))) g.FillPath(hb, hl);
            var clip = g.Clip; g.SetClip(visorPath, CombineMode.Intersect);
            g.TranslateTransform(p.LookX, p.LookY);
            g.TranslateTransform(0, EYE_Y); g.ScaleTransform(1, Math.Max(0.08f, p.Blink)); g.TranslateTransform(0, -EYE_Y);
            if (!DrawSprite(g, p)) DrawPrims(g, BuildFace(p.Face, p.Time, pal.Eyes));
            g.Clip = clip;
            g.Restore(vs);

            // outfit, with a little lag/bounce of its own
            if (p.Outfit != "none")
            {
                var os = g.Save();
                g.TranslateTransform(0, p.HatY + p.Pitch * 0.3f);
                g.TranslateTransform(CX, 96); g.RotateTransform(p.HatRot); g.TranslateTransform(-CX, -96);
                DrawOutfit(g, p.Outfit);
                g.Restore(os);
            }
            g.Restore(baseState);

            // effects that don't spin with the body
            if (p.ThinkingDots)
                for (int i = 0; i < 3; i++)
                {
                    int a = (int)(255 * (0.25 + 0.75 * Math.Max(0, Math.Sin(p.Time * 5 - i * 0.8))));
                    using (var b = new SolidBrush(Color.FromArgb(a, 24, 24, 27))) g.FillEllipse(b, 254 + i * 11 + p.X, 52 + p.Y * 0.6f, 8, 8);
                }
            if (p.Sleeping)
            {
                g.TextRenderingHint = TextRenderingHint.AntiAlias;
                for (int i = 0; i < 3; i++)
                {
                    float ph = (float)((p.Time / 3 + i / 3.0) % 1.0);
                    int a = (int)(255 * (ph < 0.15 ? ph / 0.15 : 1 - (ph - 0.15) / 0.85));
                    float size = (i % 2 == 1 ? 22 : 15) * (0.8f + ph * 0.5f);
                    using (var f = new Font(FontFamily.GenericSansSerif, size, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var b = new SolidBrush(Color.FromArgb(Math.Max(0, Math.Min(255, a)), 91, 124, 250)))
                        g.DrawString(i % 2 == 1 ? "Z" : "z", f, b, 232 + ph * 18 + (float)Math.Sin(ph * 6) * 5, 70 - ph * 64);
                }
            }
        }

        // ------------------------------------------------------------------ co-working friends (Cowork.cs): little ghosts beside him
        /// <summary>One online friend to draw. Look: idle | working | focus | away | private.</summary>
        public sealed class FriendSprite { public string Name, Seed, Look; }

        static readonly int[] FriendTints = { 0x6aa8ff, 0x5fd39a, 0xb58cff, 0x4fc9d6, 0xff8fb8, 0xffc85a };

        /// <summary>
        /// Up to 3 small translucent ghost Milos stacked left of him (in pixels, like the bubble), each with its name. Drawn before
        /// Milo so he stays on top. rightPx = where his body starts, footPx = his feet, px = DPI scale.
        /// </summary>
        public static void DrawFriends(Graphics g, IList<FriendSprite> friends, float rightPx, float footPx, float px, float time)
        {
            if (friends == null || friends.Count == 0) return;
            g.ResetTransform();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            float w = 20 * px, h = 17 * px, slot = 31 * px;
            using (var font = new Font("Segoe UI", 8 * px, FontStyle.Bold, GraphicsUnit.Pixel))
                for (int i = 0; i < Math.Min(3, friends.Count); i++)
                {
                    var f = friends[i];
                    bool priv = f.Look == "private", away = f.Look == "away", focus = f.Look == "focus";
                    int seed = 0; foreach (char c in f.Seed ?? "") seed = seed * 31 + c;
                    Color tint = priv ? Hex(0x9a9aa2) : Hex(FriendTints[(seed & 0x7fffffff) % FriendTints.Length]);
                    int bodyA = away || priv ? 70 : 115;
                    float cx = Math.Max(w / 2 + 3 * px, rightPx - w / 2 - 5 * px);
                    float bob = (float)Math.Sin(time * 1.6 + i * 1.3) * 1.2f * px;   // ghosts float a little
                    float bottom = footPx - 11 * px - i * slot, top = bottom - h + bob;

                    // antenna (glows orange while they focus), body, visor
                    using (var pen = new Pen(Color.FromArgb(bodyA + 40, tint), 1.2f * px)) g.DrawLine(pen, cx, top, cx + 0.5f * px, top - 4 * px);
                    using (var b = new SolidBrush(focus ? Color.FromArgb(220, 255, 122, 26) : Color.FromArgb(bodyA + 40, tint)))
                        g.FillEllipse(b, cx + 0.5f * px - 1.8f * px, top - 4 * px - 1.8f * px, 3.6f * px, 3.6f * px);
                    using (var body = RoundRect(cx - w / 2, top, w, h, h * 0.45f))
                    {
                        using (var b = new SolidBrush(Color.FromArgb(bodyA, tint))) g.FillPath(b, body);
                        using (var rim = new Pen(Color.FromArgb(away || priv ? 90 : 150, 255, 255, 255), 1f * px)) g.DrawPath(rim, body);
                    }
                    float vx = cx - w * 0.36f, vy = top + h * 0.27f, vw = w * 0.72f, vh = h * 0.44f;
                    using (var visor = RoundRect(vx, vy, vw, vh, vh / 2))
                    using (var b = new SolidBrush(Color.FromArgb(away || priv ? 110 : 170, 18, 18, 22))) g.FillPath(b, visor);

                    // eyes: dots (idle), blinking dots (working), closed lines (focus, away), dashes (private)
                    float ey = vy + vh / 2, ex = vw * 0.22f;
                    using (var eb = new SolidBrush(Color.FromArgb(away || priv ? 130 : 230, 234, 246, 255)))
                    using (var ep = new Pen(eb.Color, 1.2f * px) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                        foreach (float side in new[] { -1f, 1f })
                        {
                            float x0 = cx + side * ex;
                            if (focus || away || priv) g.DrawLine(ep, x0 - 1.6f * px, ey, x0 + 1.6f * px, ey);
                            else if (f.Look == "working" && ((int)(time * 3 + i)) % 4 == 0) g.DrawLine(ep, x0 - 1.2f * px, ey, x0 + 1.2f * px, ey);
                            else g.FillEllipse(eb, x0 - 1.4f * px, ey - 1.6f * px, 2.8f * px, 3.2f * px);
                        }

                    // the name, in a small dark pill under the ghost
                    string label = f.Name ?? "";
                    if (label.Length > 9) label = label.Substring(0, char.IsHighSurrogate(label[7]) ? 7 : 8) + "…";
                    if (label.Length == 0) continue;
                    var sz = g.MeasureString(label, font);
                    float lw = (float)Math.Ceiling(sz.Width + 6 * px), lh = (float)Math.Ceiling(sz.Height + 1 * px);
                    float lx = Math.Max(1, cx - lw / 2), ly = bottom + 1.5f * px;
                    using (var pill = RoundRect(lx, ly, lw, lh, lh / 2))
                    using (var b = new SolidBrush(Color.FromArgb(away || priv ? 120 : 175, 18, 18, 20))) g.FillPath(b, pill);
                    using (var tb = new SolidBrush(Color.FromArgb(away || priv ? 170 : 235, 255, 255, 255))) g.DrawString(label, font, tb, lx + 3 * px, ly + (lh - sz.Height) / 2);
                }
        }

        // ------------------------------------------------------------------ speech bubble (drawn in pixels so text stays crisp)
        public enum BubbleStyle { Normal, Attention, Done }

        public static void DrawBubble(Graphics g, string text, PointF tail, float px, BubbleStyle style, float canvasW)
        {
            if (string.IsNullOrEmpty(text)) return;
            g.ResetTransform();
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;   // grayscale AA: ClearType smears on transparent windows
            using (var font = new Font("Segoe UI", 11 * px, FontStyle.Bold, GraphicsUnit.Pixel))
            {
                var sz = g.MeasureString(text, font);
                float h = (float)Math.Ceiling(sz.Height + 6 * px), w = (float)Math.Ceiling(sz.Width + 14 * px);
                float x = Math.Max(1, Math.Min(canvasW - w - 1, tail.X - w * 0.25f)), y = Math.Max(1, tail.Y - h - 7 * px);
                Color bg = style == BubbleStyle.Attention ? Hex(0xffc531) : Hex(0x121214, 240);
                Color fg = style == BubbleStyle.Attention ? Hex(0x121214) : Color.White;
                using (var b = new SolidBrush(bg))
                {
                    using (var r = RoundRect(x, y, w, h, h / 2)) g.FillPath(b, r);
                    g.FillPolygon(b, new[] { new PointF(tail.X - 4 * px, y + h - 1), new PointF(tail.X + 5 * px, y + h - 1), new PointF(tail.X - 6 * px, y + h + 7 * px) });
                }
                float tx = x + 7 * px;
                if (style == BubbleStyle.Done)
                {
                    using (var dot = new SolidBrush(Hex(0x3ddc84))) g.FillEllipse(dot, x + 8 * px, y + h / 2 - 3.5f * px, 7 * px, 7 * px);
                    tx += 0; // the leading spaces in the text leave room for the dot
                }
                using (var fb = new SolidBrush(fg)) g.DrawString(text, font, fb, tx, y + (h - sz.Height) / 2);
            }
        }
    }
}
