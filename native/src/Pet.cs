// Pet.cs — the living part: a borderless, per-pixel-transparent, always-on-top window that never steals focus.
//
// Where he lives
//   • a terminal is focused  → he glides into that window's bottom-right corner and follows it (clicks pass through him;
//                              he fades when your mouse comes near so he never hides text)
//   • anything else focused  → he goes home to his desktop corner (there you can click, drag and right-click him)
//   • a fullscreen app       → he hides
// What keeps him alive
//   blinking, breathing, a glowing antenna, eyes that follow your mouse, little idle habits, sleeping when you're away,
//   waking up to greet you, and reacting to Claude Code (thinking / working / done / needs you).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Milo
{
    class Spring
    {
        public float V, T, Vel, K, C;
        public Spring(float v, float k, float c) { V = T = v; K = k; C = c; }
        public void Step(float dt) { Vel += (-K * (V - T) - C * Vel) * dt; V += Vel * dt; }
        public void Snap(float v) { V = T = v; Vel = 0; }
    }

    public class PetForm : Form
    {
        enum Mode { Desktop, Terminal, Hidden }

        readonly Settings S;
        readonly Bridge bridge;
        readonly Random rng = new Random();
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly Timer frameTimer = new Timer();
        double t, lastFrame, lastTrack, lastTopmost;

        // ---- canvas (design units → pixels). The window shows the design box x∈[-20,340], y∈[-110,340].
        const float LX0 = -20, LY0 = -110, LW = 360, LH = 450, FOOT_X = 160, FOOT_Y = 267;
        IntPtr memDC, dib, oldBmp;
        Bitmap canvas;
        int cw, ch;
        float s, dpi = 1, offXpx;

        // ---- body physics (design units), same springs as the web version
        readonly Spring x = new Spring(0, 160, 14), rot = new Spring(0, 200, 16), sx = new Spring(1, 320, 9), sy = new Spring(1, 320, 9);
        readonly Spring pitch = new Spring(0, 420, 22), hatY = new Spring(0, 260, 10), hatRot = new Spring(0, 140, 9);
        readonly Spring lookX = new Spring(0, 90, 15), lookY = new Spring(0, 90, 15), lean = new Spring(0, 120, 18);
        float y, vy, hopSquash = 0.14f; bool air;
        const float GRAVITY = 2600;
        double spinT0 = -1, spinDur = 0.9, danceT0, danceUntil, shakeUntil; int lastBeat = -1;

        // ---- where the window is (screen pixels; the anchor is the point under his feet)
        readonly Spring winX = new Spring(0, 600, 49), winY = new Spring(0, 600, 49);
        float targetX, targetY, alpha, alphaTarget = 1;
        Mode mode = Mode.Desktop;
        bool clickThrough;
        IntPtr currentTerminal;
        double terminalFocusSince = -1;
        readonly Dictionary<IntPtr, bool> terminalCache = new Dictionary<IntPtr, bool>();
        readonly uint myPid = (uint)Process.GetCurrentProcess().Id;

        // ---- mind
        string claudeState = "idle"; double claudeSince;
        bool sleeping; double sleptAt;
        string tempFace; double tempFaceUntil;
        string bubble; double bubbleUntil; Renderer.BubbleStyle bubbleStyle; bool bubbleSticky;
        bool attentionPending, donePending; double nextNag;
        double nextBlink, blinkT0 = -9, nextIdle;
        double lookOverrideUntil; float lookOX;
        readonly List<KeyValuePair<double, Action>> timers = new List<KeyValuePair<double, Action>>();
        bool hovered;

        // ---- mouse
        bool pressed, dragging; Point pressAt; float grabDX, grabDY, lastCursorX, dragVel;

        // ---- tray + menu
        NotifyIcon tray;
        ContextMenuStrip menu;

        public PetForm(Settings settings, Bridge b)
        {
            S = settings; bridge = b;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Text = "Milo";
            Location = new Point(-32000, -32000);
            nextIdle = 20; nextBlink = 1.5;

            var home = HomeAnchor();
            winX.Snap(home.X); winY.Snap(home.Y); targetX = home.X; targetY = home.Y;
            dpi = Native.DpiScaleAt((int)home.X, (int)home.Y);
            BuildCanvas();
            BuildMenu();

            frameTimer.Interval = 15;
            frameTimer.Tick += delegate { Frame(); };
            SystemEvents.SessionSwitch += OnSessionSwitch;
            SystemEvents.PowerModeChanged += OnPower;
        }

        // ================================================================== window plumbing
        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOPMOST;
                return cp;
            }
        }
        protected override bool ShowWithoutActivation { get { return true; } }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == Native.WM_MOUSEACTIVATE) { m.Result = (IntPtr)Native.MA_NOACTIVATE; return; }   // clicking Milo never steals focus
            base.WndProc(ref m);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            frameTimer.Start();
            Startup.Repoint();   // if Milo moved (reinstalled elsewhere), keep "Start with Windows" pointing at this copy
            if (!S.FirstRunDone)
            {
                S.FirstRunDone = true; S.Save();
                if (!Startup.IsEnabled()) Startup.Set(true);   // a pet that's "always alive" starts with Windows; untick in the menu
                Greet(string.IsNullOrEmpty(S.Name) ? "hi! I'm Milo" : "hi " + S.Name + "! I'm Milo");
                tray.ShowBalloonTip(6000, "Milo lives here now", "Right-click me (or this tray icon) for outfits, size, and to connect Claude Code.", ToolTipIcon.None);
            }
            else Greet(GreetingText());
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            SystemEvents.PowerModeChanged -= OnPower;
            frameTimer.Stop();
            tray.Visible = false; tray.Dispose();
            FreeCanvas();
            base.OnFormClosed(e);
        }

        void BuildCanvas()
        {
            FreeCanvas();
            s = S.BodyPx * dpi / 220f;
            cw = Math.Max((int)Math.Ceiling(LW * s), (int)Math.Ceiling(180 * dpi));
            ch = (int)Math.Ceiling(LH * s);
            offXpx = (cw - LW * s) / 2;
            IntPtr screen = Native.GetDC(IntPtr.Zero);
            memDC = Native.CreateCompatibleDC(screen);
            Native.ReleaseDC(IntPtr.Zero, screen);
            var bi = new Native.BITMAPINFOHEADER { biSize = 40, biWidth = cw, biHeight = -ch, biPlanes = 1, biBitCount = 32 };
            IntPtr bits;
            dib = Native.CreateDIBSection(memDC, ref bi, 0, out bits, IntPtr.Zero, 0);
            oldBmp = Native.SelectObject(memDC, dib);
            // GDI+ draws straight into the DIB's memory; premultiplied BGRA is exactly what UpdateLayeredWindow wants
            canvas = new Bitmap(cw, ch, cw * 4, PixelFormat.Format32bppPArgb, bits);
        }

        void FreeCanvas()
        {
            if (canvas != null) { canvas.Dispose(); canvas = null; }
            if (memDC != IntPtr.Zero) { Native.SelectObject(memDC, oldBmp); Native.DeleteObject(dib); Native.DeleteDC(memDC); memDC = IntPtr.Zero; }
        }

        float FootPxX { get { return offXpx + (FOOT_X - LX0) * s; } }
        float FootPxY { get { return (FOOT_Y - LY0) * s; } }

        void SetClickThrough(bool on)
        {
            if (on == clickThrough || !IsHandleCreated) return;
            clickThrough = on;
            int ex = Native.GetWindowLong(Handle, Native.GWL_EXSTYLE);
            Native.SetWindowLong(Handle, Native.GWL_EXSTYLE, on ? ex | Native.WS_EX_TRANSPARENT : ex & ~Native.WS_EX_TRANSPARENT);
        }

        // ================================================================== where should he be?
        PointF HomeAnchor()
        {
            if (S.HasHome)
            {
                var mi = Native.MonitorAt(S.HomeX, S.HomeY);
                if (S.HomeX > mi.rcWork.Left && S.HomeX < mi.rcWork.Right && S.HomeY > mi.rcWork.Top && S.HomeY <= mi.rcWork.Bottom) return new PointF(S.HomeX, S.HomeY);
            }
            var wa = Screen.PrimaryScreen.WorkingArea;
            float d = Native.DpiScaleAt(wa.Right - 10, wa.Bottom - 10), sc = S.BodyPx * d / 220f;
            return new PointF(wa.Right - 22 * d - 127 * sc, wa.Bottom - 6 * d - 59 * sc);
        }

        bool IsTerminal(IntPtr h)
        {
            bool r;
            if (terminalCache.TryGetValue(h, out r)) return r;
            r = Array.IndexOf(S.TerminalClasses, Native.ClassOf(h)) >= 0;
            if (!r)
            {
                string pn = Native.ProcessNameOf(h);
                foreach (var p in S.TerminalProcesses) if (string.Equals(p, pn, StringComparison.OrdinalIgnoreCase)) { r = true; break; }
            }
            if (terminalCache.Count > 200) terminalCache.Clear();
            terminalCache[h] = r;
            return r;
        }

        static bool IsShell(string cls) { return cls == "Progman" || cls == "WorkerW" || cls == "Shell_TrayWnd" || cls == "Shell_SecondaryTrayWnd"; }

        void Track()
        {
            IntPtr fg = Native.GetForegroundWindow();
            if (fg == IntPtr.Zero || fg == Handle || Native.PidOf(fg) == myPid) return;   // our own menu etc.
            string cls = Native.ClassOf(fg);
            Mode next;
            if (S.TerminalSpot != "off" && !Native.IsIconic(fg) && IsTerminal(fg))
            {
                next = Mode.Terminal;
                var r = Native.FrameOf(fg);
                dpi = UpdateDpi((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2);
                float half = 127 * s;
                if (S.TerminalSpot == "top" && r.Top - (FOOT_Y + 30) * s > Native.MonitorAt(r.Left, r.Top).rcMonitor.Top)
                { targetX = r.Right - 150 * dpi - half; targetY = r.Top + 1; }          // standing on the window's top edge
                else
                { targetX = r.Right - 22 * dpi - half; targetY = r.Bottom - 4 * dpi - 59 * s; }   // inside the bottom-right corner, clear of the scrollbar
                if (fg != currentTerminal) { currentTerminal = fg; terminalFocusSince = t; }
                if (terminalFocusSince < 0) terminalFocusSince = t;
            }
            else
            {
                terminalFocusSince = -1; currentTerminal = IntPtr.Zero;
                if (!IsShell(cls) && IsFullscreen(fg)) next = Mode.Hidden;
                else
                {
                    next = Mode.Desktop;
                    var h = HomeAnchor(); targetX = h.X; targetY = h.Y;
                    dpi = UpdateDpi((int)h.X, (int)h.Y);
                }
            }
            if (next != mode)
            {
                float dist = (float)Math.Sqrt((targetX - winX.V) * (targetX - winX.V) + (targetY - winY.V) * (targetY - winY.V));
                if (mode == Mode.Hidden) { winX.Snap(targetX); winY.Snap(targetY); }          // reappear in place, no flying in
                else if (next != Mode.Hidden && dist > 250 * dpi && !sleeping) { Hop(40, 0.12f); Temp("happy", 1.2); }
                mode = next;
            }
            SetClickThrough(mode != Mode.Desktop);
        }

        float UpdateDpi(int px, int py)
        {
            float d = Native.DpiScaleAt(px, py);
            if (Math.Abs(d - dpi) > 0.01f) { dpi = d; BuildCanvas(); }
            return dpi;
        }

        static bool IsFullscreen(IntPtr h)
        {
            if (!Native.IsWindowVisible(h)) return false;
            Native.RECT r; Native.GetWindowRect(h, out r);
            var mi = Native.MonitorAt((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2);
            return r.Left <= mi.rcMonitor.Left && r.Top <= mi.rcMonitor.Top && r.Right >= mi.rcMonitor.Right && r.Bottom >= mi.rcMonitor.Bottom;
        }

        // ================================================================== moves
        void Hop(float height, float squash)
        {
            if (air) return;
            hopSquash = squash;
            sx.T = 1 + squash; sy.T = 1 - squash;                            // anticipation
            At(0.11, delegate
            {
                vy = -(float)Math.Sqrt(2 * GRAVITY * height); air = true;     // v0 = √(2gh) reaches exactly `height`
                sx.T = 1 - squash * 0.35f; sy.T = 1 + squash * 0.45f;
                At(0.14, delegate { sx.T = 1; sy.T = 1; });
            });
        }
        void Squish() { sx.T = 1.18f; sy.T = 0.84f; At(0.26, delegate { sx.T = 1; sy.T = 1; }); }
        void Nod(int times) { for (int i = 0; i < times; i++) { double o = i * 0.38; At(o, delegate { pitch.T = 10; }); At(o + 0.19, delegate { pitch.T = 0; }); } }
        void Spin() { spinT0 = t; Temp("wow", 1); }
        void Dance() { danceT0 = t; danceUntil = t + 2.6; lastBeat = -1; Temp("happy", 2.8); }
        void Shake() { shakeUntil = t + 0.45; }
        void Temp(string face, double secs) { tempFace = face; tempFaceUntil = t + secs; }
        void Say(string text, double secs, Renderer.BubbleStyle style, bool sticky)
        { bubble = text; bubbleUntil = t + secs; bubbleStyle = style; bubbleSticky = sticky; }
        void At(double delay, Action a) { timers.Add(new KeyValuePair<double, Action>(t + delay, a)); }

        string GreetingText() { return string.IsNullOrEmpty(S.Name) ? "hi!" : "hi " + S.Name + "!"; }

        /// <summary>Asleep → eyes pop open → hop + "hi!". Each step is its own timer, so nothing cancels the rest.</summary>
        void Greet(string text)
        {
            sleeping = true; sleptAt = t;
            At(1.2, delegate { sleeping = false; Temp("wow", 0.6); });
            At(1.75, delegate { Hop(70, 0.14f); Temp("happy", 1.3); Say(text, 2.8, Renderer.BubbleStyle.Normal, false); });
        }
        void QuickGreet(string text) { sleeping = false; Temp("wow", 0.45); At(0.45, delegate { Hop(60, 0.14f); Temp("happy", 1.2); Say(text, 2.6, Renderer.BubbleStyle.Normal, false); }); }

        void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
        {
            if (e.Reason == SessionSwitchReason.SessionUnlock) BeginInvoke((Action)delegate { QuickGreet(GreetingText()); });
        }
        void OnPower(object sender, PowerModeChangedEventArgs e)
        {
            if (e.Mode == PowerModes.Resume) BeginInvoke((Action)delegate { At(1.5, delegate { QuickGreet(GreetingText()); }); });
        }
        public void SayHiFromOutside() { if (IsHandleCreated) BeginInvoke((Action)delegate { QuickGreet(GreetingText()); }); }

        // ================================================================== Claude Code
        void OnClaude(ClaudeEvent e)
        {
            if (sleeping && e.State != "sleep") sleeping = false;   // Claude activity wakes him quietly
            claudeState = e.State; claudeSince = t;
            switch (e.State)
            {
                case "thinking":
                case "working":
                    attentionPending = false; donePending = false;
                    if (bubbleSticky) bubble = null;
                    break;
                case "error":
                    Shake(); Say(e.Label, 2.5, Renderer.BubbleStyle.Normal, false); break;
                case "done":
                    attentionPending = false;
                    Hop(60, 0.14f);
                    bool looking = mode == Mode.Terminal;
                    donePending = !looking;
                    Say("   done", looking ? 2.5 : 1e9, Renderer.BubbleStyle.Done, !looking);   // waits for you if you weren't looking
                    break;
                case "attention":
                    attentionPending = true; nextNag = t + 3;
                    Nod(2); Say("!", 1e9, Renderer.BubbleStyle.Attention, true);
                    break;
                case "sleep":
                    GoToSleep(); break;
            }
        }

        void GoToSleep() { if (!sleeping) { sleeping = true; sleptAt = t; bubble = null; } }

        string CurrentFace()
        {
            if (sleeping) return "sleepy";
            if (dragging) return "wow";
            if (tempFace != null && t < tempFaceUntil) return tempFace;
            double since = t - claudeSince;
            switch (claudeState)
            {
                case "thinking": return "thinking";
                case "working": return "working";
                case "attention": return "wow";
                case "error": if (since < 3) return "error"; break;
                case "done": if (since < 2.6) return "done"; break;
            }
            if (hovered && mode == Mode.Desktop) return "happy";
            return "idle";
        }

        static bool Blinks(string f) { return f == "idle" || f == "thinking" || f == "wow" || f == "love" || f == "sad"; }

        // ================================================================== the frame loop
        void Frame()
        {
            t = clock.Elapsed.TotalSeconds;
            float dt = (float)Math.Min(0.25, t - lastFrame); lastFrame = t;

            ClaudeEvent ev;
            while (bridge.Events.TryDequeue(out ev)) OnClaude(ev);

            if (t - lastTrack > 0.1) { lastTrack = t; Track(); }
            if (t - lastTopmost > 2) { lastTopmost = t; Native.SetWindowPos(Handle, Native.HWND_TOPMOST, 0, 0, 0, 0, Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE); }

            Mind();
            Physics(dt);

            alphaTarget = mode == Mode.Hidden ? 0 : (mode == Mode.Terminal && hovered) ? 0.2f : 1;
            alpha += (alphaTarget - alpha) * Math.Min(1, dt * 10);
            if (alpha < 0.01f && alphaTarget == 0) { frameTimer.Interval = 100; Present(0); return; }
            frameTimer.Interval = sleeping && !air ? 50 : 15;
            Render();
        }

        void Mind()
        {
            // timers (copy: a timer may add timers)
            if (timers.Count > 0)
            {
                var due = timers.FindAll(delegate (KeyValuePair<double, Action> k) { return k.Key <= t; });
                if (due.Count > 0) { timers.RemoveAll(delegate (KeyValuePair<double, Action> k) { return k.Key <= t; }); foreach (var d in due) d.Value(); }
            }

            // where is the mouse relative to him?
            Point c = Cursor.Position;
            float headX = winX.V, headY = winY.V - 120 * s;
            hovered = !dragging && c.X > winX.V - 130 * s && c.X < winX.V + 130 * s && c.Y > winY.V - 250 * s && c.Y < winY.V + 15 * s;
            if (t < lookOverrideUntil) { lookX.T = lookOX; lookY.T = 0; }
            else
            {
                float dx = (c.X - headX) / (300 * dpi), dy = (c.Y - headY) / (300 * dpi);
                lookX.T = Math.Max(-1, Math.Min(1, dx)) * 6; lookY.T = Math.Max(-1, Math.Min(1, dy)) * 4;
            }
            if (sleeping) { lookX.T = 0; lookY.T = 0; }

            // sleep when you're away, wake up when you're back
            double idle = Native.IdleSeconds();
            bool claudeBusy = claudeState == "thinking" || claudeState == "working" || attentionPending;
            if (!sleeping && !claudeBusy && idle > S.SleepAfterMinutes * 60) GoToSleep();
            else if (sleeping && idle < 1 && t - sleptAt > 3 && timers.Count == 0)
            {
                bool longNap = t - sleptAt > 60;
                sleeping = false; Temp("wow", 0.5);
                At(0.5, delegate { Hop(50, 0.14f); if (longNap) Say("welcome back!", 2.5, Renderer.BubbleStyle.Normal, false); });
            }

            // nagging (gently) when Claude needs you; stop once you've looked at the terminal for a moment
            bool lookingAtTerminal = mode == Mode.Terminal && terminalFocusSince >= 0 && t - terminalFocusSince > 1.5;
            if (attentionPending)
            {
                if (lookingAtTerminal && t - claudeSince > 1.5) { attentionPending = false; bubble = null; claudeState = "idle"; }
                else if (t > nextNag) { nextNag = t + 3; Hop(28, 0.12f); }
            }
            if (donePending && lookingAtTerminal) { donePending = false; bubble = null; }

            // a state that never ended (Claude Code closed mid-turn) shouldn't stick forever
            if ((claudeState == "thinking" || claudeState == "working") && t - claudeSince > 600) claudeState = "idle";

            // blinking: irregular, sometimes double
            if (!sleeping && t >= nextBlink)
            {
                blinkT0 = t;
                nextBlink = t + (rng.NextDouble() < 0.15 ? 0.3 : 1.8 + rng.NextDouble() * 2.6);
            }

            // idle habits: only when nothing else is going on; calmer in a terminal (you're working)
            bool calm = claudeBusy || sleeping || dragging || air || mode == Mode.Hidden || t < danceUntil || spinT0 >= 0;
            if (t >= nextIdle)
            {
                nextIdle = t + 14 + rng.NextDouble() * 30;
                if (!calm)
                {
                    double r = rng.NextDouble();
                    bool desk = mode == Mode.Desktop;
                    if (r < 0.30) { lookOX = rng.Next(2) == 0 ? -6 : 6; lookOverrideUntil = t + 0.9; At(0.9, delegate { lookOX = -lookOX; lookOverrideUntil = t + 0.8; }); }
                    else if (r < 0.48) Hop(desk ? 40 : 22, 0.12f);
                    else if (r < 0.62) Squish();
                    else if (r < 0.72) Nod(1);
                    else if (r < 0.82) Temp("happy", 1.6);
                    else if (r < 0.90) { Temp("sleepy", 1.4); sy.T = 1.06f; sx.T = 0.96f; At(0.7, delegate { sy.T = 1; sx.T = 1; }); }   // yawn
                    else if (desk && r < 0.95) Spin();
                    else if (desk) Dance();
                }
            }
            if (bubble != null && !bubbleSticky && t > bubbleUntil) bubble = null;
        }

        void Physics(float dt)
        {
            int n = Math.Max(1, (int)Math.Ceiling(dt * 240)); float h = dt / n;
            for (int k = 0; k < n; k++)
            {
                if (air)
                {
                    vy += GRAVITY * h; y += vy * h;
                    if (vy > 0 && y >= 0)                                    // landing → squash on every landing
                    {
                        y = 0; vy = 0; air = false;
                        sx.V = 1 + hopSquash; sy.V = 1 - hopSquash; sx.T = 1; sy.T = 1;
                        hatY.Vel += 260;
                    }
                }
                if (t < danceUntil)
                {
                    double p = t - danceT0, env = Math.Min(1, Math.Min(p / 0.25, (danceUntil - t) / 0.3));
                    x.T = (float)(30 * Math.Sin(2 * Math.PI * p) * env); rot.T = (float)(12 * Math.Sin(2 * Math.PI * p) * env);
                    int beat = (int)(p / 0.5);
                    if (beat != lastBeat) { lastBeat = beat; sy.V = 0.93f; sx.V = 1.05f; }
                }
                else if (danceUntil > 0) { x.T = 0; rot.T = 0; danceUntil = 0; }
                if (t < shakeUntil) x.T = (float)Math.Sin(t * 60) * 7; else if (shakeUntil > 0) { x.T = 0; shakeUntil = 0; }
                if (dragging) rot.T = Math.Max(-22, Math.Min(22, -dragVel * 0.02f / dpi));
                else if (t >= danceUntil && rot.T != 0 && danceUntil == 0) rot.T = 0;

                // the window glides; far moves are slow and bouncy, small ones (terminal being dragged) are tight
                if (!dragging)
                {
                    winX.T = targetX; winY.T = targetY;
                    float dist = Math.Abs(winX.T - winX.V) + Math.Abs(winY.T - winY.V);
                    float kk = dist > 80 * dpi ? 45 : 600, cc = dist > 80 * dpi ? 11.5f : 49;
                    winX.K = winY.K = kk; winX.C = winY.C = cc;
                    winX.Step(h); winY.Step(h);
                }
                lean.T = Math.Max(-16, Math.Min(16, winX.Vel * 0.012f / dpi));   // leans into the direction he's travelling
                hatRot.T = -rot.Vel * 0.02f;
                x.Step(h); rot.Step(h); sx.Step(h); sy.Step(h); pitch.Step(h); hatY.Step(h); hatRot.Step(h);
                lookX.Step(h); lookY.Step(h); lean.Step(h);
            }
        }

        void Render()
        {
            var p = new Pose();
            p.Time = (float)t;
            p.X = x.V; p.Y = y; p.Rot = rot.V + lean.V; p.Pitch = pitch.V; p.HatY = hatY.V; p.HatRot = hatRot.V;
            p.LookX = lookX.V; p.LookY = lookY.V; p.Lift = Math.Min(1, -y / 120f);
            p.Face = CurrentFace(); p.Outfit = S.Outfit; p.Sleeping = sleeping;
            p.ThinkingDots = claudeState == "thinking" && !sleeping;
            p.ShadowAlpha = mode == Mode.Terminal ? 0.5f : 1;
            if (spinT0 >= 0)
            {
                double q = Math.Min(1, (t - spinT0) / spinDur);
                double e = q < 0.5 ? 4 * q * q * q : 1 - Math.Pow(-2 * q + 2, 3) / 2;
                p.Rot += (float)(360 * e);
                if (q >= 1) spinT0 = -1;
            }
            float br = (float)((sleeping ? 0.03 : 0.012) * Math.Sin(2 * Math.PI * 0.5 * t));   // breathe(scale .03, rate .5)
            p.Sx = sx.V * (1 - br * 0.4f); p.Sy = sy.V * (1 + br);
            double bp = (t - blinkT0) / 0.18;                                               // blink: 0.18 s
            p.Blink = (!sleeping && Blinks(p.Face) && bp >= 0 && bp <= 1) ? (float)(1 - 0.9 * Math.Sin(Math.PI * bp)) : 1;
            p.Glow = (float)(0.5 + 0.5 * Math.Sin(2 * Math.PI * (p.Face == "working" ? 2 : 1) * t));   // antenna pulse 1 Hz

            using (var g = Graphics.FromImage(canvas))
            {
                g.Clear(Color.Transparent);
                g.TranslateTransform(offXpx, 0); g.ScaleTransform(s, s); g.TranslateTransform(-LX0, -LY0);
                Renderer.Draw(g, p);
                if (bubble != null)
                {
                    var tail = new PointF(offXpx + (214 + x.V - LX0) * s, (64 + y - LY0) * s);
                    Renderer.DrawBubble(g, bubble, tail, dpi, bubbleStyle, cw);
                }
            }
            Present((byte)Math.Max(0, Math.Min(255, alpha * 255)));
        }

        void Present(byte a)
        {
            var dst = new Native.POINT((int)Math.Round(winX.V - FootPxX), (int)Math.Round(winY.V - FootPxY));
            var size = new Native.SIZE(cw, ch); var src = new Native.POINT(0, 0);
            var blend = new Native.BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = a, AlphaFormat = 1 };
            Native.UpdateLayeredWindow(Handle, IntPtr.Zero, ref dst, ref size, memDC, ref src, 0, ref blend, 2 /* ULW_ALPHA */);
        }

        // ================================================================== mouse (desktop mode only; in terminals clicks pass through)
        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                pressed = true; pressAt = Cursor.Position;
                grabDX = pressAt.X - winX.V; grabDY = pressAt.Y - winY.V; lastCursorX = pressAt.X;
                Capture = true;
            }
            else if (e.Button == MouseButtons.Right) menu.Show(Cursor.Position);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (!pressed) return;
            Point c = Cursor.Position;
            if (!dragging && Math.Abs(c.X - pressAt.X) + Math.Abs(c.Y - pressAt.Y) > 5) { dragging = true; sleeping = false; bubble = null; }
            if (dragging)
            {
                dragVel = dragVel * 0.6f + (c.X - lastCursorX) * 60 * 0.4f; lastCursorX = c.X;
                winX.Snap(c.X - grabDX); winY.Snap(c.Y - grabDY);
                targetX = winX.V; targetY = winY.V;
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || !pressed) return;
            pressed = false; Capture = false;
            if (dragging)
            {
                dragging = false; dragVel = 0; rot.T = 0;
                sx.V = 1.14f; sy.V = 0.86f;                                   // plop
                if (mode == Mode.Desktop) { S.HasHome = true; S.HomeX = (int)winX.V; S.HomeY = (int)winY.V; S.Save(); }
                return;
            }
            if (sleeping) { sleeping = false; QuickGreet("five more minutes…"); return; }
            double r = rng.NextDouble();
            if (r < 0.4) Hop(60, 0.14f);
            else if (r < 0.65) Squish();
            else if (r < 0.8) Spin();
            else { Temp("love", 1.4); Hop(40, 0.12f); }
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e) { if (e.Button == MouseButtons.Left) Dance(); }

        // ================================================================== menu (right-click Milo or the tray icon)
        void BuildMenu()
        {
            menu = new ContextMenuStrip { ShowImageMargin = false };
            menu.Opening += delegate { RefreshMenu(); };
            tray = new NotifyIcon { Text = "Milo", ContextMenuStrip = menu, Visible = true };
            try { tray.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { tray.Icon = SystemIcons.Application; }
            tray.MouseDoubleClick += delegate { QuickGreet(GreetingText()); };
        }

        void RefreshMenu()
        {
            menu.Items.Clear();
            bool connected = ClaudeSetup.IsConnected(null);
            var status = menu.Items.Add(connected ? (bridge.HeardFromClaude ? "Claude Code: live ●" : "Claude Code: connected (waiting)") : "Claude Code: not connected");
            status.Enabled = false;
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Say hi", null, delegate { QuickGreet(GreetingText()); });
            menu.Items.Add("Dance", null, delegate { Dance(); });
            menu.Items.Add(new ToolStripSeparator());

            var outfit = new ToolStripMenuItem("Outfit");
            string[] names = { "No hat", "Party hat", "Grad cap", "Headphones", "Crown", "Beanie", "Chef hat" };
            for (int i = 0; i < Renderer.Outfits.Length; i++)
            {
                string o = Renderer.Outfits[i];
                var it = new ToolStripMenuItem(names[i]) { Checked = S.Outfit == o };
                it.Click += delegate { S.Outfit = o; S.Save(); hatY.V = -26; Hop(30, 0.1f); };
                outfit.DropDownItems.Add(it);
            }
            menu.Items.Add(outfit);

            var size = new ToolStripMenuItem("Size");
            foreach (var sz in new[] { "small", "medium", "large" })
            {
                string v = sz;
                var it = new ToolStripMenuItem(char.ToUpper(v[0]) + v.Substring(1)) { Checked = S.Size == v };
                it.Click += delegate { S.Size = v; S.Save(); BuildCanvas(); };
                size.DropDownItems.Add(it);
            }
            menu.Items.Add(size);

            var spot = new ToolStripMenuItem("In terminals");
            string[][] spots = { new[] { "corner", "Sit in the corner" }, new[] { "top", "Stand on the top edge" }, new[] { "off", "Stay on the desktop" } };
            foreach (var sp in spots)
            {
                string v = sp[0];
                var it = new ToolStripMenuItem(sp[1]) { Checked = S.TerminalSpot == v };
                it.Click += delegate { S.TerminalSpot = v; S.Save(); };
                spot.DropDownItems.Add(it);
            }
            menu.Items.Add(spot);
            menu.Items.Add("Back to the corner", null, delegate { S.HasHome = false; S.Save(); });
            menu.Items.Add("Your name…", null, delegate { AskName(); });
            menu.Items.Add(new ToolStripSeparator());

            var cc = new ToolStripMenuItem("Connect Claude Code") { Checked = connected };
            cc.Click += delegate
            {
                string msg = ClaudeSetup.Apply(!connected, null);
                tray.ShowBalloonTip(5000, "Milo", msg, ToolTipIcon.None);
                if (!connected && msg.StartsWith("Connected")) { Temp("starstruck", 1.6); Hop(50, 0.14f); }
            };
            menu.Items.Add(cc);
            var st = new ToolStripMenuItem("Start with Windows") { Checked = Startup.IsEnabled() };
            st.Click += delegate { Startup.Set(!Startup.IsEnabled()); };
            menu.Items.Add(st);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Quit Milo", null, delegate { Close(); });
        }

        void AskName()
        {
            using (var f = new Form { Text = "Milo", FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false, StartPosition = FormStartPosition.CenterScreen, TopMost = true, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(12) })
            {
                var panel = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true };
                var box = new TextBox { Text = S.Name, Width = 220 };
                var ok = new Button { Text = "OK", DialogResult = DialogResult.OK };
                panel.Controls.Add(new Label { Text = "What should Milo call you?", AutoSize = true });
                panel.Controls.Add(box); panel.Controls.Add(ok);
                f.Controls.Add(panel); f.AcceptButton = ok;
                if (f.ShowDialog() == DialogResult.OK)
                {
                    S.Name = box.Text.Trim(); if (S.Name.Length > 24) S.Name = S.Name.Substring(0, 24);
                    S.Save(); QuickGreet(GreetingText());
                }
            }
        }
    }

    /// <summary>Start with Windows = a value under HKCU\...\Run (no admin needed).</summary>
    static class Startup
    {
        const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
        static string Cmd { get { return "\"" + Application.ExecutablePath + "\""; } }
        public static bool IsEnabled()
        {
            try { using (var k = Registry.CurrentUser.OpenSubKey(Key)) return k != null && Cmd.Equals(k.GetValue("Milo") as string, StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }
        /// <summary>If a "Milo" startup entry exists but points at another copy of Milo.exe, point it at this one.</summary>
        public static void Repoint()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(Key, true))
                {
                    var v = k == null ? null : k.GetValue("Milo") as string;
                    if (v != null && !Cmd.Equals(v, StringComparison.OrdinalIgnoreCase)) k.SetValue("Milo", Cmd);
                }
            }
            catch { }
        }
        public static void Set(bool on)
        {
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(Key))
                {
                    if (on) k.SetValue("Milo", Cmd); else if (k.GetValue("Milo") != null) k.DeleteValue("Milo");
                }
            }
            catch { }
        }
    }
}
