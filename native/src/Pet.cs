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
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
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
        readonly System.Windows.Forms.Timer frameTimer = new System.Windows.Forms.Timer();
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

        // ---- work radar (background thread → UI via BeginInvoke)
        volatile List<RepoInfo> repos = new List<RepoInfo>();
        DateTime radarAtUtc = DateTime.MinValue;
        string radarNote = "looking for your projects…";
        readonly AutoResetEvent radarNow = new AutoResetEvent(false);
        IntPtr lastForeground;
        readonly Dictionary<string, double> repoBubbleAt = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        static readonly string[] Editors = { "code", "cursor", "windsurf", "antigravity", "antigravity ide", "devenv", "idea64", "pycharm64",
                                             "webstorm64", "rider64", "clion64", "sublime_text", "notepad++", "zed", "windowsterminal" };

        // ---- brain + bar
        MiloBar bar;
        readonly List<string> barHistory = new List<string>();
        float barAnchorX;
        readonly List<string> sessionNotes = new List<string>();   // what you typed in this bar session (for batched learning)
        bool hotkeyOk;

        // ---- voice (push-to-talk; see Voice.cs for the cost design)
        Recorder rec;
        readonly System.Windows.Forms.Timer holdTimer = new System.Windows.Forms.Timer { Interval = 30 };
        uint hotkeyVk; double hotkeyPressedAt; bool talkingByHotkey;

        // ---- music
        readonly MusicSense music = new MusicSense();
        bool vibing; string song; double musicCheckAt, lastHeardMusic = -99, lastBeatT;
        float peakAvg, sway = 5;

        // ---- tray + menu
        NotifyIcon tray;
        ContextMenuStrip menu;

        // ---- local work journal (JournalService.cs); created in OnShown, before the radar thread starts
        volatile JournalService journal;

        // ---- "Where was I?" (Resume.cs / ResumeCard.cs): a card when you come back after 10+ minutes, a morning card once a day
        AwayTracker away;
        ResumeCard resumeCard;
        bool idleSeen, sessionLocked;
        volatile bool morningAfterRadar;   // the startup morning card waits for the radar's first scan (or 30 s)

        // ---- /focus (Focus.cs): looks at the foreground window every few seconds while a session runs (UI thread, no I/O but a tiny insert at the end)
        FocusController focus;
        double nextFocusLook;
        volatile bool recapRunning;

        // ---- agent shift (Shift.cs / Codex.cs): hook events feed the tracker on the UI thread; Codex files are scanned every 30 s
        readonly ShiftTracker shift = new ShiftTracker();
        readonly CodexScanner codex = new CodexScanner(CodexScanner.DefaultRoot);
        System.Threading.Timer shiftTimer;
        int shiftScanning;

        // ---- meeting sidekick (Meeting.cs): local .ics files, checked every 30 s on a pool thread; a brief card before each meeting
        MeetingWatcher meetings;
        System.Threading.Timer meetingTimer;
        int meetingScanning;
        volatile bool meetingSummarizing;

        // ---- long-term memory in the other features (MemoryLink.cs): local search only on the cards; journal digest is opt-in
        readonly MemoryRecall recall = new MemoryRecall(Memory.Store);
        readonly DigestNotes digestNotes = new DigestNotes();   // today's "remember ..." notes, in memory only

        // ---- search (Search.cs): search.db, built lazily from the first /search; synced + embedded once a minute on a pool thread
        SearchService search;

        // ---- Pocket Milo (Pocket.cs): a read-only page for a phone on the home network, its own port; off unless /pocket on
        PocketHost pocket;

        // ---- co-working pets (Cowork.cs): paired Milos on the home network as little ghosts beside him; off unless /cowork on
        CoworkHost cowork;
        List<Renderer.FriendSprite> friendSprites = new List<Renderer.FriendSprite>();
        double nextCoworkPoll;

        // ---- skins and skill packs (Packs.cs): read once at startup (small, capped), again on /packs reload; UI thread only
        PackManager packs;

        public PetForm(Settings settings, Bridge b)
        {
            S = settings; bridge = b;
            bridge.SessionsJson = delegate { return ShiftView.Build(shift.Snapshot(), null, Journal.NowUnix()).ToJson(); };
            bridge.CliHandler = CliRun;   // Terminal Milo (Cli.cs): POST /cli with the per-launch token
            Brain.Provider = Providers.Find(S.BrainProvider);   // Settings.Fix guarantees a known provider
            Usage.SetModel(S.BrainModel);
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Text = "Milo";
            Location = new Point(-32000, -32000);
            nextIdle = 20; nextBlink = 1.5;
            focus = new FocusController(S, delegate { var j = journal; var r = j != null ? j.Recorder : null; return r != null ? r.Journal : null; }, S.Save, JournalService.Log);
            meetings = new MeetingWatcher(new CalendarSource(S.CalendarIcsPaths), Journal.NowUnix);
            pocket = new PocketHost(S, PocketInputsNow);
            if (S.Pocket)
            {
                // you turned it on earlier (/pocket on): listen again; paired phones stay paired (only hashes on disk)
                string err = pocket.Start();
                if (err != null) JournalService.Log("pocket: " + err);
            }

            cowork = new CoworkHost(S, CoworkLocalNow);
            if (S.Cowork)
            {
                // you turned it on earlier (/cowork on): listen again; friends stay paired (secrets DPAPI-protected on disk)
                string err = cowork.Start();
                if (err != null) JournalService.Log("cowork: " + err);
            }

            packs = new PackManager(PackManager.DefaultRoot, S);
            packs.Reload();   // never throws: a bad pack is listed in /packs with its errors and skipped

            // the canvas (Canvas.cs): any feature calls Canvas.Show(doc) from any thread; it opens here, on the UI thread
            CanvasCard.SkinSource = delegate { return packs != null ? packs.ActiveSkin : null; };
            Canvas.Presenter = delegate (CanvasDoc d)
            {
                if (!IsHandleCreated || IsDisposed) return;
                try { BeginInvoke((Action)delegate { OpenCanvas(d); }); } catch (InvalidOperationException) { }
            };

            search = new SearchService(SearchIndex.DefaultPath, S,
                delegate { var j = journal; var r = j != null ? j.Recorder : null; return r != null ? r.Journal : null; },
                new OllamaEmbedder(), recall, new NoWebSearch());
            search.Start();   // does nothing until search.db exists (the first /search creates it)
            Canvas.FileTouched = delegate (CanvasDoc d)
            {
                // a file you opened with /canvas file or saved: its path + text, off the UI thread (skipped while /private is on)
                string p = d.FilePath, text = d.Markdown; long now = Journal.NowUnix(); var sv = search;
                ThreadPool.QueueUserWorkItem(delegate { try { if (sv != null) sv.IndexFile(p, text, now); } catch (Exception ex) { JournalService.Log("search: " + ex.Message); } });
            };

            var home = HomeAnchor();
            winX.Snap(home.X); winY.Snap(home.Y); targetX = home.X; targetY = home.Y;
            dpi = Native.DpiScaleAt((int)home.X, (int)home.Y);
            BuildCanvas();
            BuildMenu();

            frameTimer.Interval = 15;
            frameTimer.Tick += delegate { Frame(); };
            holdTimer.Tick += delegate { HoldTick(); };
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
            if (m.Msg == Native.WM_HOTKEY && m.WParam.ToInt32() == 1) { OnHotkey(); return; }
            base.WndProc(ref m);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            RegisterHotkey();
        }

        void RegisterHotkey()
        {
            Native.UnregisterHotKey(Handle, 1);
            uint mods, vk;
            hotkeyOk = Native.ParseHotkey(S.Hotkey, out mods, out vk) && Native.RegisterHotKey(Handle, 1, mods, vk);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            frameTimer.Start();
            journal = new JournalService(S, delegate { return repos.Select(r => r.Folder).ToList(); });
            journal.Start();
            StartAwayTracking(!S.FirstRunDone);
            shiftTimer = new System.Threading.Timer(delegate { ShiftScan(); }, null, 5000, 30000);
            meetingTimer = new System.Threading.Timer(delegate { MeetingScan(); }, null, 12000, 30000);
            new Thread(RadarLoop) { IsBackground = true, Name = "milo-radar", Priority = ThreadPriority.BelowNormal }.Start();
            Usage.DailyBudget = S.DailyTokenBudget; Usage.DailyDollarBudget = S.DailyDollarBudget;
            Memory.Start(S.BrainModel);
            if (!hotkeyOk && tray != null)
                tray.ShowBalloonTip(6000, "Milo", S.Hotkey + " is already taken by another app. Change \"Hotkey\" in %APPDATA%\\Milo\\settings.json.", ToolTipIcon.None);
            if (ClaudeSetup.ShouldRepair(S)) new Thread(RepairClaudeHooks) { IsBackground = true, Name = "milo-hooks" }.Start();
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

        // Something (e.g. the Claude desktop app) can strip Milo's hooks from ~/.claude/settings.json; put back whatever is missing.
        void RepairClaudeHooks()
        {
            try
            {
                var added = ClaudeSetup.Repair(null);
                if (added.Count == 0) return;
                Log("claude hooks: reconnected (" + string.Join(", ", added.ToArray()) + ")");
                BeginInvoke((Action)delegate
                {
                    if (tray != null) tray.ShowBalloonTip(6000, "Milo", "Reconnected Claude Code \u2014 Milo's hooks were missing", ToolTipIcon.None);
                });
            }
            catch (Exception ex) { Log("claude hooks: repair failed: " + ex.Message); }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            SystemEvents.PowerModeChanged -= OnPower;
            Native.UnregisterHotKey(Handle, 1);
            Memory.Stop();
            bridge.SessionsJson = null;
            bridge.CliHandler = null;
            if (pocket != null) pocket.Stop();
            if (cowork != null) cowork.Stop();
            Canvas.Presenter = null;
            Canvas.FileTouched = null;
            if (search != null) search.Dispose();
            if (shiftTimer != null) shiftTimer.Dispose();
            if (meetingTimer != null) meetingTimer.Dispose();
            try { if (focus != null) focus.Shutdown(Journal.NowUnix()); } catch { }   // keep the minutes of a session cut short by quitting
            if (journal != null) journal.Stop();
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
            if (fg != lastForeground) { lastForeground = fg; OnAppFocused(fg); }
            Mode next;
            if (S.TerminalSpot != "off" && !Native.IsIconic(fg) && Native.IsWindowVisible(fg) && !Native.IsCloaked(fg) && IsTerminal(fg))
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
            var j = journal;
            if (j != null)
            {
                // the journal records nothing while the PC is locked (or switched to another user)
                if (e.Reason == SessionSwitchReason.SessionLock) j.OnSessionSwitch(true, true);
                else if (e.Reason == SessionSwitchReason.SessionUnlock) j.OnSessionSwitch(false, true);
                else if (e.Reason == SessionSwitchReason.ConsoleDisconnect || e.Reason == SessionSwitchReason.RemoteDisconnect) j.OnSessionSwitch(true, false);
                else if (e.Reason == SessionSwitchReason.SessionLogon) j.OnSessionSwitch(false, false);
            }
            long nowU = Journal.NowUnix(); DateTime nowL = DateTime.Now;
            if (e.Reason == SessionSwitchReason.SessionLock || e.Reason == SessionSwitchReason.ConsoleDisconnect || e.Reason == SessionSwitchReason.RemoteDisconnect)
                BeginInvoke((Action)delegate { sessionLocked = true; AwayEvent("lock", nowU, nowL); });
            if (e.Reason == SessionSwitchReason.SessionUnlock)
                BeginInvoke((Action)delegate { QuickGreet(GreetingText()); sessionLocked = false; AwayEvent("unlock", nowU, nowL); });
        }
        void OnPower(object sender, PowerModeChangedEventArgs e)
        {
            long nowU = Journal.NowUnix(); DateTime nowL = DateTime.Now;
            if (e.Mode == PowerModes.Suspend) BeginInvoke((Action)delegate { AwayEvent("lock", nowU, nowL); });   // asleep = away
            if (e.Mode == PowerModes.Resume)
                BeginInvoke((Action)delegate
                {
                    At(1.5, delegate { QuickGreet(GreetingText()); });
                    // woke without a lock screen: you're back now (with a lock screen, SessionUnlock says so instead)
                    At(3, delegate { if (!sessionLocked) AwayEvent("unlock", Journal.NowUnix(), DateTime.Now); });
                });
        }

        // ================================================================== "Where was I?"
        void StartAwayTracking(bool firstRun)
        {
            away = new AwayTracker(S.LastMorningCardDate);
            if (away.Startup(DateTime.Now) != ResumeTrigger.Morning) return;
            S.LastMorningCardDate = away.LastMorningDate; S.Save();
            if (firstRun) return;                                       // the day Milo is installed there's nothing to look back on
            morningAfterRadar = true;
            var fallback = new System.Windows.Forms.Timer { Interval = 30000 };
            fallback.Tick += delegate { fallback.Stop(); fallback.Dispose(); StartupMorningCard(); };
            fallback.Start();
        }

        void StartupMorningCard()
        {
            if (!morningAfterRadar) return;
            morningAfterRadar = false;
            ShowResume(ResumeKind.Morning, 0, null, true);
        }

        /// <summary>lock / unlock / idle_start / idle_end → maybe a card (after the hello hop).</summary>
        void AwayEvent(string kind, long tsUtc, DateTime local)
        {
            if (away == null) return;
            var trig = away.Feed(kind, tsUtc, local);
            if (trig == ResumeTrigger.None) return;
            if (trig == ResumeTrigger.Morning) { S.LastMorningCardDate = away.LastMorningDate; S.Save(); }
            long secs = away.LastAwaySeconds;
            var kindOf = trig == ResumeTrigger.Morning ? ResumeKind.Morning : ResumeKind.Normal;
            At(1.4, delegate { ShowResume(kindOf, secs, null, true); });
        }

        // same idle definition as the journal (2 minutes without input, back-dated to the last input), but read live, so it
        // also works while /private is on or the journal is switched off — nothing is recorded here
        void TrackIdle(double idle)
        {
            if (away == null) return;
            if (!idleSeen && idle >= JournalSampler.IdleThresholdSeconds)
            {
                idleSeen = true;
                AwayEvent("idle_start", Journal.NowUnix() - (long)idle, DateTime.Now.AddSeconds(-idle));
            }
            else if (idleSeen && idle < 2)
            {
                idleSeen = false;
                AwayEvent("idle_end", Journal.NowUnix() - (long)idle, DateTime.Now);
            }
        }

        /// <summary>Builds the card off the UI thread (journal reads only, no AI), then shows it; replyTo also gets the plain text.</summary>
        void ShowResume(ResumeKind kind, long awaySecs, MiloBar replyTo, bool automatic)
        {
            var j = journal; var rec = j != null ? j.Recorder : null; var list = repos; bool on = S.Journal;
            long now = Journal.NowUnix();
            ThreadPool.QueueUserWorkItem(delegate
            {
                var sw = Stopwatch.StartNew();
                ResumeModel m;
                try { m = ResumeBuilder.FromJournal(rec != null ? rec.Journal : null, list, now, kind, awaySecs, on, TimeZoneInfo.Local); }
                catch (Exception ex)
                {
                    JournalService.Log("resume: " + ex.GetType().Name + ": " + ex.Message);
                    m = ResumeBuilder.FromJournal(null, list, now, kind, awaySecs, on, TimeZoneInfo.Local);
                    m.Message = "I couldn't read the journal just now, so I only know about your repos.";
                }
                m.BuildMs = sw.ElapsedMilliseconds;
                JournalService.Log("resume: " + kind + " card built in " + m.BuildMs + " ms (" + m.Last.Count + " things, " + m.Repos.Count + " repos, " + m.Agents.Count + " agents)");
                try
                {
                    BeginInvoke((Action)delegate
                    {
                        if (replyTo != null && !replyTo.IsDisposed) replyTo.ShowReply(m.ToText());
                        if (automatic && mode == Mode.Hidden) return;   // a fullscreen app is in front: don't pop up over it
                        OpenResumeCard(m);
                    });
                }
                catch (InvalidOperationException) { /* closing */ }
            });
        }

        void OpenResumeCard(ResumeModel m) { OpenCard(new ResumeCard(m, dpi)); }

        /// <summary>One card at a time ("Where was I?" or the agent shift panel), above Milo's head.</summary>
        void OpenCard(ResumeCard card)
        {
            if (resumeCard != null && !resumeCard.IsDisposed) { try { resumeCard.Close(); } catch { } }
            var wa = Screen.FromPoint(new Point((int)winX.V, (int)winY.V)).WorkingArea;
            resumeCard = card;
            resumeCard.ShowNear(winX.V, winY.V - 240 * s, winY.V + 16 * dpi, wa);
            sleeping = false; Nod(1);
        }
        CanvasCard canvasCard;

        /// <summary>One canvas window at a time. The same doc already open stays as it is; another one replaces it
        /// (the old doc keeps its edits in memory, and a file doc with unsaved changes asks first).</summary>
        void OpenCanvas(CanvasDoc doc)
        {
            if (canvasCard != null && !canvasCard.IsDisposed)
            {
                if (canvasCard.Doc == doc) { canvasCard.Show(); return; }
                canvasCard.Close();
                if (!canvasCard.IsDisposed) return;   // you chose Cancel on "save changes?"
            }
            var wa = Screen.FromPoint(new Point((int)winX.V, (int)winY.V)).WorkingArea;
            canvasCard = new CanvasCard(doc, Native.DpiScaleAt(wa.X + wa.Width / 2, wa.Y + wa.Height / 2), S.Name);
            canvasCard.ShowOn(wa);
            Nod(1);
        }

        public void SayHiFromOutside() { if (IsHandleCreated) BeginInvoke((Action)delegate { QuickGreet(GreetingText()); }); }

        // ================================================================== /focus and /recap
        static readonly int selfPid = Process.GetCurrentProcess().Id;

        /// <summary>One look at the foreground window for /focus. The app and title are only compared here, never stored.</summary>
        void FocusLook(double idle)
        {
            string app = null, title = null;
            try
            {
                if (!sessionLocked && idle < JournalSampler.IdleThresholdSeconds)
                {
                    IntPtr h = Native.GetForegroundWindow();
                    if (h != IntPtr.Zero && Native.PidOf(h) != (uint)selfPid) { app = Native.ProcessNameOf(h); title = Native.TitleOf(h); }
                }
            }
            catch { }
            var r = focus.Tick(Journal.NowUnix(), app, title, sessionLocked ? Math.Max(idle, FocusSession.IdleThresholdSeconds) : idle);   // locked = away
            if (r.Event == FocusEvent.Nudge)
            {
                // gentle: a small bubble and a nod, no sound, no hopping
                Nod(1); Say(r.Message, 4, Renderer.BubbleStyle.Normal, false);
            }
            else if (r.Event == FocusEvent.Completed)
            {
                sleeping = false; Hop(50, 0.14f); Temp("starstruck", 1.6);
                Say("focus done!", 3, Renderer.BubbleStyle.Normal, false);
                if (BarOpen) bar.ShowReply(r.Message);
                else if (tray != null) tray.ShowBalloonTip(6000, "Milo", r.Message, ToolTipIcon.None);
            }
        }

        /// <summary>/recap: reads today's journal and asks the brain (one call, ≤ 4.5 s) off the UI thread; replies in the bar.</summary>
        void ShowRecap(MiloBar replyTo)
        {
            if (recapRunning)
            {
                // the bar is set to "thinking" after this returns, so reply on the next message-loop turn
                BeginInvoke((Action)delegate { if (replyTo != null && !replyTo.IsDisposed) replyTo.ShowReply("Still writing the last recap…"); });
                return;
            }
            recapRunning = true;
            var j = journal; var rec = j != null ? j.Recorder : null; var list = repos;
            long now = Journal.NowUnix();
            string model = S.BrainModel;
            int inBudget = S.RecapInputTokenBudget, outTokens = S.RecapOutputTokens;
            ThreadPool.QueueUserWorkItem(delegate
            {
                string text;
                try
                {
                    var sw = Stopwatch.StartNew();
                    RecapData d;
                    try { d = RecapCompactor.Gather(rec != null ? rec.Journal : null, list, S, now, TimeZoneInfo.Local); }
                    catch (Exception ex) { JournalService.Log("recap: journal read failed: " + ex.GetType().Name); d = RecapCompactor.Gather(null, list, S, now, TimeZoneInfo.Local); }
                    RecapAi ai = null;
                    if (Brain.HasKey && !Usage.OverBudget)
                        ai = delegate (string sys, string user, int max, int timeout, out long tin, out long tout) { return Brain.Ask(model, sys, user, max, timeout, out tin, out tout); };
                    int timeoutMs = Math.Max(500, RecapService.TimeoutMs - (int)sw.ElapsedMilliseconds);
                    text = RecapService.Run(d, inBudget, outTokens, ai, JournalService.Log, timeoutMs).Text;
                }
                catch (Exception ex) { JournalService.Log("recap: " + ex.GetType().Name); text = "I couldn't put the recap together just now."; }
                finally { recapRunning = false; }
                try
                {
                    BeginInvoke((Action)delegate
                    {
                        Temp("happy", 1.2);
                        if (replyTo != null && !replyTo.IsDisposed) replyTo.ShowReply(text);
                        else if (tray != null) tray.ShowBalloonTip(8000, "Milo · today", text.Length > 250 ? text.Substring(0, 249) + "…" : text, ToolTipIcon.None);
                    });
                }
                catch (InvalidOperationException) { /* closing */ return; }
                if (S.MemoryFromJournal) DigestToMemory(rec, now);   // opt-in, once a day: you asked for the recap, so this may cost one small call
            });
        }

        /// <summary>The journal → memory digest (MemoryDistiller). Pool thread only. Logs the outcome as a fixed word and a count.</summary>
        void DigestToMemory(JournalRecorder rec, long now)
        {
            DigestResult r;
            try { r = MemoryDistiller.Run(Memory.Store, S, rec != null ? rec.Journal : null, digestNotes, now, TimeZoneInfo.Local, Usage.OverBudget, S.Save); }
            catch (Exception ex) { JournalService.Log("memory digest: " + ex.GetType().Name); return; }
            JournalService.Log("memory digest: " + r.Reason + " added=" + r.Added);
            if (!r.Sent) return;
            try { BeginInvoke((Action)delegate { Say(r.Added > 0 ? "noted for later" : "day noted", 2.5, Renderer.BubbleStyle.Normal, false); }); }
            catch (InvalidOperationException) { /* closing */ }
        }

        /// <summary>A command's slow part (memory HTTP) on a pool thread; the reply goes to the bar (or a tray balloon) when it's done.</summary>
        void RunLater(Func<string> work, MiloBar replyTo)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                string text;
                try { text = work() ?? ""; }
                catch (Exception ex) { text = "That didn't work: " + ex.Message; }
                try
                {
                    BeginInvoke((Action)delegate
                    {
                        if (replyTo != null && !replyTo.IsDisposed) replyTo.ShowReply(text);
                        else if (tray != null) tray.ShowBalloonTip(6000, "Milo", text.Length > 250 ? text.Substring(0, 249) + "…" : text, ToolTipIcon.None);
                    });
                }
                catch (InvalidOperationException) { /* closing */ }
            });
        }

        // ================================================================== agent shift
        /// <summary>start / approval / finish → the journal (kind "shift"). Any thread.</summary>
        void RecordShift(List<ShiftChange> changes)
        {
            var j = journal;
            if (j == null || changes == null) return;
            foreach (var c in changes) j.OnShift(c.ToJournal());
        }

        /// <summary>Every 30 s on a pool thread: Codex rollout files (read-only, cached) + expiring stale sessions. No network.</summary>
        void ShiftScan()
        {
            if (Interlocked.Exchange(ref shiftScanning, 1) == 1) return;
            try
            {
                long now = Journal.NowUnix();
                if (Directory.Exists(CodexScanner.DefaultRoot))
                    RecordShift(shift.UpdateCodex(codex.Scan(now, CodexScanner.ProcessRunning()), now));
                RecordShift(shift.Expire(now));
            }
            catch (Exception ex) { JournalService.Log("shift: " + ex.GetType().Name + ": " + ex.Message); }
            finally { Interlocked.Exchange(ref shiftScanning, 0); }
        }

        /// <summary>/shift: builds the panel off the UI thread (journal read only, no AI), shows the card, replies in the bar.</summary>
        void ShowShift(MiloBar replyTo)
        {
            var j = journal; var rec = j != null ? j.Recorder : null; bool on = S.Journal;
            var sessions = shift.Snapshot();
            long now = Journal.NowUnix();
            ThreadPool.QueueUserWorkItem(delegate
            {
                ShiftModel m;
                try { m = ShiftView.FromJournal(rec != null ? rec.Journal : null, on, sessions, now); }
                catch (Exception ex) { JournalService.Log("shift: journal read failed: " + ex.GetType().Name); m = ShiftView.Build(sessions, null, now); }
                try { ShiftView.AttachMemories(m, recall); } catch (Exception ex) { JournalService.Log("shift: memory: " + ex.GetType().Name); }
                try
                {
                    BeginInvoke((Action)delegate
                    {
                        if (replyTo != null && !replyTo.IsDisposed) replyTo.ShowReply(m.ToText());
                        OpenCard(new ResumeCard(m.Title, m.Message, m.ToRows(), dpi, "Milo · agent shift"));
                    });
                }
                catch (InvalidOperationException) { /* closing */ }
            });
        }

        // ================================================================== meeting sidekick
        /// <summary>
        /// Every 30 s on a pool thread: is a meeting about to start? Reads the .ics files only when they changed (no network).
        /// The brief is built here (journal reads only) and shown on the UI thread unless a fullscreen app is in front, the PC
        /// is locked or you're away; then it's tried again on the next tick, until 5 min after the start. Each meeting fires once.
        /// </summary>
        void MeetingScan()
        {
            if (!S.MeetingBriefs || meetings == null) return;
            if (Interlocked.Exchange(ref meetingScanning, 1) == 1) return;
            try
            {
                var due = meetings.Due(S.MeetingLeadMinutes);
                if (due.Count == 0) return;
                var o = due[0];
                var m = BuildMeeting(o);
                BeginInvoke((Action)delegate
                {
                    if (mode == Mode.Hidden || sessionLocked || Native.IdleSeconds() >= JournalSampler.IdleThresholdSeconds) return;   // not now: next tick
                    if (meetings.Fired(o.Key)) return;
                    meetings.MarkFired(o);
                    var j = journal;
                    if (j != null)
                    {
                        string t = o.Title.Length > 80 ? o.Title.Substring(0, 79) + "…" : o.Title;
                        j.OnMeeting(new JournalEvent("meeting", Journal.NowUnix(), m.Related.Count > 0 ? m.Related[0].Name : null, t));
                    }
                    JournalService.Log("meeting: brief shown (" + m.Related.Count + " related, " + m.Open.Count + " open)");
                    OpenMeetingCard(m);
                    Say("meeting " + MeetingBrief.Relative(o.StartUtc, Journal.NowUnix(), TimeZoneInfo.Local).ToLowerInvariant(), 4, Renderer.BubbleStyle.Normal, false);
                });
            }
            catch (InvalidOperationException) { /* closing */ }
            catch (Exception ex) { JournalService.Log("meeting: " + ex.GetType().Name + ": " + ex.Message); }
            finally { Interlocked.Exchange(ref meetingScanning, 0); }
        }

        /// <summary>The brief for one meeting (a pool thread: journal reads + one local memory search, no AI).</summary>
        MeetingModel BuildMeeting(MeetingOccurrence o)
        {
            var j = journal; var rec = j != null ? j.Recorder : null;
            long now = Journal.NowUnix();
            MeetingModel m;
            try { m = MeetingBrief.FromJournal(o, rec != null ? rec.Journal : null, S.Journal, repos, shift.Snapshot(), now, TimeZoneInfo.Local, S.Name); }
            catch (Exception ex)
            {
                JournalService.Log("meeting: journal read failed: " + ex.GetType().Name);
                m = MeetingBrief.Build(o, null, null, repos, shift.Snapshot(), now, TimeZoneInfo.Local, S.Name);
            }
            try { MeetingBrief.AttachMemories(m, recall, S.Name); } catch (Exception ex) { JournalService.Log("meeting: memory: " + ex.GetType().Name); }
            return m;
        }

        /// <summary>/meeting: the next meeting's brief now (a preview: it isn't marked as fired and nothing is recorded).</summary>
        void ShowMeeting(MiloBar replyTo)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                string text; MeetingModel m = null;
                try
                {
                    var next = meetings.Next();
                    if (next == null) text = MeetingBrief.NoMeetingText(meetings.Source);
                    else { m = BuildMeeting(next); text = m.ToText(); }
                }
                catch (Exception ex) { JournalService.Log("meeting: " + ex.GetType().Name + ": " + ex.Message); text = "I couldn't read your calendar just now."; }
                try
                {
                    BeginInvoke((Action)delegate
                    {
                        if (replyTo != null && !replyTo.IsDisposed) replyTo.ShowReply(text);
                        else if (m == null && tray != null) tray.ShowBalloonTip(6000, "Milo", text, ToolTipIcon.None);
                        if (m != null) OpenMeetingCard(m);
                    });
                }
                catch (InvalidOperationException) { /* closing */ }
            });
        }

        void OpenMeetingCard(MeetingModel m)
        {
            // "Summarize" is offered only with a key and budget left; it's the brief's only AI path, and only on a click
            Action summarize = m.Summary == null && Brain.HasKey && !Usage.OverBudget ? (Action)delegate { SummarizeMeeting(m); } : null;
            OpenCard(new ResumeCard(m.Title, m.Message, m.ToRows(summarize), dpi, "Milo · meeting"));
        }

        /// <summary>One brain call (≤ 80 output tokens, counted in Usage like any other), then the card again with the summary.</summary>
        void SummarizeMeeting(MeetingModel m)
        {
            if (meetingSummarizing) return;
            meetingSummarizing = true;
            string model = S.BrainModel, facts = m.AiFacts();
            Say("thinking…", 2, Renderer.BubbleStyle.Normal, false);
            ThreadPool.QueueUserWorkItem(delegate
            {
                string summary = null, error = null;
                try
                {
                    long tin, tout;
                    summary = Brain.Ask(model, MeetingModel.AiSystem, facts, MeetingModel.AiMaxTokens, 8000, out tin, out tout).Trim();
                    JournalService.Log("meeting: summary tokens in=" + tin + " out=" + tout);
                }
                catch (Exception ex) { error = ex.Message; }
                finally { meetingSummarizing = false; }
                try
                {
                    BeginInvoke((Action)delegate
                    {
                        if (summary != null && summary.Length > 0) { m.Summary = summary; OpenMeetingCard(m); }
                        else if (tray != null) tray.ShowBalloonTip(6000, "Milo", "Couldn't summarize: " + (error ?? "empty reply"), ToolTipIcon.None);
                    });
                }
                catch (InvalidOperationException) { /* closing */ }
            });
        }

        // ================================================================== Claude Code
        void OnClaude(ClaudeEvent e)
        {
            var j = journal; if (j != null) j.OnClaude(e);   // one row per state change per session (deduped in the journal)
            RecordShift(shift.Feed(e, Journal.NowUnix()));    // the agent shift panel (start / approval / finish → journal)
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
            if (focus != null && focus.Active) return "focus";                  // /focus: heads down, working beside you
            if (vibing) return ((int)(t / 4)) % 3 == 2 ? "focus" : "happy";   // eyes closed, enjoying it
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
            TrackIdle(idle);
            bool claudeBusy = claudeState == "thinking" || claudeState == "working" || attentionPending;
            Music();
            if (!sleeping && !claudeBusy && !vibing && idle > S.SleepAfterMinutes * 60) GoToSleep();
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
            if (focus != null && focus.Active && t >= nextFocusLook) { nextFocusLook = t + 5; FocusLook(idle); }
            bool calm = claudeBusy || sleeping || dragging || air || vibing || mode == Mode.Hidden || t < danceUntil || spinT0 >= 0 || (focus != null && focus.Active);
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
            if (t >= nextCoworkPoll) { nextCoworkPoll = t + 1; PollCowork(); }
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
                else if (danceUntil == 0) rot.T = vibing && mode == Mode.Desktop ? sway : 0;

                // the window glides; far moves are slow and bouncy, small ones (terminal being dragged) are tight
                if (!dragging)
                {
                    if (bar != null && !bar.IsDisposed && !bar.IsClosing) { winX.T = barAnchorX; winY.T = bar.CurrentTop + 1 * dpi; }   // standing on the bar
                    else { winX.T = targetX; winY.T = targetY; }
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
            p.Face = CurrentFace(); p.Outfit = vibing ? "headphones" : S.Outfit; p.Sleeping = sleeping;
            p.ThinkingDots = claudeState == "thinking" && !sleeping;
            p.Skin = packs != null ? packs.ActiveSkin : null;   // null = his own look; a sprite that fails to draw falls back by itself
            p.ShadowAlpha = BarOpen ? 0 : mode == Mode.Terminal ? 0.5f : 1;   // the bar has its own shadow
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
                if (friendSprites.Count > 0)   // behind him, left of his left bolt
                    Renderer.DrawFriends(g, friendSprites, offXpx + (Renderer.CX - Renderer.A - 17 - LX0) * s, FootPxY, dpi, (float)t);   // they stay put when he hops
                g.ResetTransform();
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
            tray.MouseDoubleClick += delegate { OnHotkey(); };
        }

        void RefreshMenu()
        {
            menu.Items.Clear();
            bool connected = ClaudeSetup.IsConnected(null);
            var status = menu.Items.Add(connected ? (bridge.HeardFromClaude ? "Claude Code: live ●" : "Claude Code: connected (waiting)") : "Claude Code: not connected");
            status.Enabled = false;
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Talk to Milo   " + (hotkeyOk ? S.Hotkey : ""), null, delegate { OnHotkey(); });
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

            // skins (Packs.cs): Milo's own look plus every skin pack that loaded; picking one is the same as /skin use <id>
            var skinMenu = new ToolStripMenuItem("Skin");
            var own = new ToolStripMenuItem("Milo's own look") { Checked = packs.ActiveSkin == null };
            own.Click += delegate { packs.SkinCommand("default", S.Save); Hop(30, 0.1f); };
            skinMenu.DropDownItems.Add(own);
            foreach (var sp in packs.Packs.Where(x => x.Valid && x.IsSkin))
            {
                string id = sp.Id;
                var it = new ToolStripMenuItem(sp.Title) { Checked = packs.ActiveSkin != null && packs.ActiveSkin == sp.Skin };
                it.Click += delegate { packs.SkinCommand("use " + id, S.Save); Hop(30, 0.1f); };
                skinMenu.DropDownItems.Add(it);
            }
            menu.Items.Add(skinMenu);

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
            menu.Items.Add(Brain.Provider.DisplayName + (Brain.HasKey ? " API key ✓" : " API key…"), null, delegate { AskKey(); });
            var memItem = menu.Items.Add("Memory: " + (Memory.Ready ? Memory.Count + " things remembered" : Memory.Status));
            memItem.Enabled = false;
            var useItem = menu.Items.Add(Usage.Summary() + (Usage.OverBudget ? " · budget reached" : ""));
            useItem.Enabled = false;
            var vo = new ToolStripMenuItem("Voice (hold " + S.Hotkey + ", or Space in the bar)") { Checked = S.Voice };
            vo.Click += delegate { S.Voice = !S.Voice; S.Save(); };
            menu.Items.Add(vo);
            var mvoice = new ToolStripMenuItem("Milo's voice");
            foreach (var o in new[] { new[] { "windows", "Windows (free, offline)" }, new[] { "off", "Silent (text only)" } })
            {
                string v = o[0];
                var it = new ToolStripMenuItem(o[1]) { Checked = S.TtsProvider == v };
                it.Click += delegate { S.TtsProvider = v; S.Save(); };
                mvoice.DropDownItems.Add(it);
            }
            menu.Items.Add(mvoice);
            var mv = new ToolStripMenuItem("Music vibes") { Checked = S.MusicVibes };
            mv.Click += delegate { S.MusicVibes = !S.MusicVibes; S.Save(); };
            menu.Items.Add(mv);
            menu.Items.Add("Rescan my projects", null, delegate { radarNow.Set(); Say("scanning…", 2, Renderer.BubbleStyle.Normal, false); });
            var jm = new ToolStripMenuItem("Journal");
            bool priv = S.IsPrivateAt(Journal.NowUnix());
            var pv = new ToolStripMenuItem("Private (journal paused)") { Checked = priv, Enabled = S.Journal };
            pv.Click += delegate { tray.ShowBalloonTip(4000, "Milo", Commands.Run(S.IsPrivateAt(Journal.NowUnix()) ? "/private off" : "/private", CommandCtx()), ToolTipIcon.None); };
            jm.DropDownItems.Add(pv);
            jm.DropDownItems.Add("Open journal folder", null, delegate
            {
                try { Directory.CreateDirectory(Journal.DefaultFolder); Process.Start("explorer.exe", "\"" + Journal.DefaultFolder + "\""); } catch { }
            });
            menu.Items.Add(jm);
            var fm = new ToolStripMenuItem("Focus");
            long fnow = Journal.NowUnix();
            bool focusing = focus.Active;
            long left = focus.RemainingSeconds(fnow);
            fm.DropDownItems.Add(focusing ? "Stop focus (" + Math.Max(1, (left + 59) / 60) + " min left)" : "Focus for 25 min", null, delegate
            {
                string reply = Commands.Run(focus.Active ? "/focus stop" : "/focus", CommandCtx());
                Say(focus.Active ? "let's focus" : "nice work", 2.5, Renderer.BubbleStyle.Normal, false);
                tray.ShowBalloonTip(5000, "Milo", reply, ToolTipIcon.None);
            });
            var grow = new ToolStripMenuItem("Growth: " + FocusGrowth.Meter(S.FocusMinutesTotal)) { Enabled = false };
            fm.DropDownItems.Add(grow);
            menu.Items.Add(fm);
            menu.Items.Add("Today's recap", null, delegate { ShowRecap(null); });
            int approvals = shift.ApprovalCount, running = shift.RunningCount;
            menu.Items.Add("Agent shift" + (approvals > 0 ? " (" + approvals + " need" + (approvals == 1 ? "s" : "") + " approval)" : running > 0 ? " (" + running + " running)" : ""),
                           null, delegate { ShowShift(null); });
            menu.Items.Add("Next meeting", null, delegate { ShowMeeting(null); });
            menu.Items.Add(new ToolStripSeparator());

            var cc = new ToolStripMenuItem("Connect Claude Code") { Checked = connected };
            cc.Click += delegate
            {
                string msg = ClaudeSetup.SetConnected(!connected, null, S);   // disconnect also stops the startup auto-reconnect
                S.Save();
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

        // ================================================================== Ctrl+M → "hi Anuroop!" + the bar grows out of Milo's shadow
        bool BarOpen { get { return bar != null && !bar.IsDisposed && !bar.IsClosing; } }

        void OnHotkey()
        {
            if (rec != null) return;                                    // already listening
            if (BarOpen) { bar.BeginClose(); return; }
            if (bar != null && !bar.IsDisposed) return;                 // still folding away
            if (S.Voice) { uint mods; Native.ParseHotkey(S.Hotkey, out mods, out hotkeyVk); hotkeyPressedAt = t; holdTimer.Start(); }
            sleeping = false; bubble = null;
            Hop(55, 0.14f); Temp("happy", 1.6);
            Say(GreetingText(), 2.4, Renderer.BubbleStyle.Normal, false);
            At(0.34, OpenBar);                                          // he says hi first, then the bar appears under him
        }

        void OpenBar()
        {
            var wa = Screen.FromPoint(new Point((int)winX.V, (int)winY.V)).WorkingArea;
            bar = new MiloBar(dpi, Brain.HasKey ? "talk to milo…" : "add an " + Brain.Provider.DisplayName + " key to chat · right-click me", barHistory);
            float half = bar.BodyWidth / 2f, edge = 14 * dpi;
            float cx = Math.Max(wa.Left + half + edge, Math.Min(wa.Right - half - edge, winX.V));
            float top = winY.V + 2 * dpi;                                // where his shadow is
            float need = 52 * dpi + 18 * dpi;
            if (top + need > wa.Bottom) top = wa.Bottom - need;
            barAnchorX = Math.Max(cx - half + 70 * s, Math.Min(cx + half - 70 * s, winX.V));   // stay over the bar
            sessionNotes.Clear();
            bar.Submitted += delegate (string q) { bar.Status = null; AskMilo(q, false); };
            if (S.Voice) { bar.TalkKey += delegate (bool down) { if (down) StartTalk(false); else EndTalk(); }; bar.Level = delegate { var r = rec; return r != null ? r.Level : 0f; }; }
            bar.Folded += delegate { if (rec != null) { try { rec.Stop(); } catch { } rec = null; tempFace = null; } LearnFromSession(); Hop(25, 0.12f); };
            string shiftNote = shift.AttentionNote();             // "milo (Claude Code) needs your approval · /shift"
            if (shiftNote != null && bar.Status == null) bar.Status = shiftNote;
            bar.OpenAt(cx, top, wa.Bottom);
        }

        // Learning is batched: one extraction per bar session, only YOUR messages, and only if one looks like it states
        // something durable (a plan, deadline, project, preference). Questions like "what's on hold?" never cost a memory call.
        static readonly Regex FirstPerson = new Regex(@"\b(i|i'm|im|i've|i'll|my|we|we're|our|me)\b", RegexOptions.IgnoreCase);
        static readonly Regex DurableHint = new Regex(@"\b(project|deadline|due|exam|test|demo|submit|submission|interview|meeting|presentation|plan|planning|goal|working on|building|prefer|always|never|tomorrow|tonight|next (week|month)|(mon|tues|wednes|thurs|fri|satur|sun)day|jan|feb|mar|apr|may|jun|jul|aug|sep|sept|oct|nov|dec|\d{1,2}(st|nd|rd|th))\b", RegexOptions.IgnoreCase);
        public static bool WorthLearning(string msg) { return msg.Length >= 12 && FirstPerson.IsMatch(msg) && DurableHint.IsMatch(msg); }

        void LearnFromSession()
        {
            var notes = sessionNotes.Where(WorthLearning).Take(6).Select(n => n.Length > 500 ? n.Substring(0, 500) : n).ToList();
            sessionNotes.Clear();
            if (notes.Count == 0 || !Memory.Ready || Usage.OverBudget) return;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { Memory.Add(notes.Select(n => new KeyValuePair<string, string>("user", n)).ToList(), "chat", true); } catch { }
            });
        }

        // Hold Ctrl+M (instead of tapping it): the bar opens and Milo listens until you let go.
        void HoldTick()
        {
            bool down = (Native.GetAsyncKeyState((int)hotkeyVk) & 0x8000) != 0;
            if (talkingByHotkey) { if (!down) { holdTimer.Stop(); talkingByHotkey = false; EndTalk(); } return; }
            if (!down) { holdTimer.Stop(); return; }                    // a tap: just the bar, typed chat
            if (t - hotkeyPressedAt > 0.42 && BarOpen) { talkingByHotkey = true; StartTalk(true); if (rec == null) { holdTimer.Stop(); talkingByHotkey = false; } }
        }

        void StartTalk(bool byHotkey)
        {
            var c = bar; if (c == null || c.IsDisposed || rec != null) return;
            Speaker.Stop();                                             // talking over Milo cuts him off
            if (Brain.KeyFor("openai") == null) { c.Status = "voice needs an OpenAI key · right-click me"; return; }
            if (Usage.OverBudget) { c.Status = "today's budget is used up (" + Usage.Summary() + ")"; return; }
            var r = new Recorder { MaxSeconds = 30 };
            r.HitLimit += delegate { BeginInvoke((Action)EndTalk); };
            try { r.Start(); }
            catch (Exception ex) { c.Status = ex.Message; return; }
            rec = r;
            c.Listening = true; c.Status = byHotkey ? "listening… let go to send" : "listening… release space to send";
            Temp("wow", 30);
        }

        void EndTalk()
        {
            var r = rec; if (r == null) return;
            rec = null;
            byte[] pcm; try { pcm = r.Stop(); } catch { pcm = new byte[0]; }
            tempFace = null;
            var c = bar; if (c == null || c.IsDisposed) return;         // bar closed mid-sentence: the audio is simply dropped
            c.Listening = false; c.Status = "…"; c.SetThinking(true);
            string model = S.SttModel; var stt = Voices.FindStt(S.SttProvider);
            ThreadPool.QueueUserWorkItem(delegate
            {
                string heard = null, err = null;
                try
                {
                    double kept, raw;
                    byte[] wav = Voices.TrimSilence(pcm, Recorder.Rate, out kept, out raw);
                    if (wav == null) err = "I didn't hear anything. Hold space (or " + S.Hotkey + ") while you talk.";   // nothing sent, $0
                    else
                    {
                        double usd;
                        heard = stt.Transcribe(wav, Brain.KeyFor("openai"), model, out usd);
                        Usage.RecordAudio(kept, usd);
                        Log("stt " + model + " raw=" + raw.ToString("0.0") + "s sent=" + kept.ToString("0.0") + "s $" + usd.ToString("0.00000"));
                        if (heard.Length == 0) err = "I couldn't make that out. Try again?";
                    }
                }
                catch (Exception ex) { err = ex.Message; }
                BeginInvoke((Action)delegate
                {
                    if (c.IsDisposed) return;
                    if (err != null) { c.Status = null; c.ShowReply(err); return; }
                    c.Status = "\u201C" + heard + "\u201D";
                    AskMilo(heard, true);
                });
            });
        }

        /// <summary>Reads a reply aloud with the free, offline Windows voice (no API call, nothing billed).</summary>
        void SpeakReply(string text)
        {
            if (S.TtsProvider == "off" || string.IsNullOrEmpty(text)) return;
            if (text.Length > 400) text = text.Substring(0, 400);       // keeps a long reply from talking forever
            string prov = S.TtsProvider;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    var tts = Voices.FindTts(prov);
                    byte[] wav = Voices.CacheGet(tts.Id, null, null, text);
                    if (wav == null)
                    {
                        double usd;
                        wav = tts.Speak(text, null, null, null, out usd);
                        Voices.CachePut(tts.Id, null, null, text, wav);
                    }
                    double secs = Speaker.Play(wav);
                    BeginInvoke((Action)delegate { Temp("happy", secs); });
                }
                catch (Exception ex) { Log("speak failed: " + ex.Message); }
            });
        }

        static void Log(string line)
        {
            try { File.AppendAllText(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Milo", "voice.log"), DateTime.Now.ToString("s") + " " + line + Environment.NewLine); }
            catch { }
        }

        CommandContext CommandCtx()
        {
            var j = journal;
            var b = bar;
            return new CommandContext
            {
                Settings = S, Recorder = j != null ? j.Recorder : null, Save = S.Save, NowLocal = DateTime.Now, Repos = repos,
                ResumeAsync = delegate { ShowResume(ResumeKind.Normal, 0, b, false); },
                Focus = focus,
                RecapAsync = delegate { ShowRecap(b); },
                Shift = shift,
                ShiftAsync = delegate { ShowShift(b); },
                Meetings = meetings,
                MeetingAsync = delegate { ShowMeeting(b); },
                MemoryStore = Memory.Store,
                Notes = digestNotes,
                OverBudget = delegate { return Usage.OverBudget; },
                Background = delegate (Func<string> work) { RunLater(work, b); },
                Pocket = pocket,
                Cowork = cowork,   // only here: Terminal Milo (CliRun) and Pocket Milo never get /cowork
                Packs = packs,  // only here: Terminal Milo (CliRun) and Pocket Milo never get pack commands
                ShowCanvas = delegate (CanvasDoc d) { Canvas.Show(d); },   // same: the canvas is never reachable from the terminal or the LAN
                Search = search
            };
        }

        void AskMilo(string question, bool spoken)
        {
            var c = bar; if (c == null || c.IsDisposed) return;
            if (Commands.IsCommand(question))
            {
                // "/private", "/forget 2h", …: handled on this PC, never sent to the brain or to memory
                string r = Commands.Run(question, CommandCtx());
                if (r == null) c.SetThinking(true);            // e.g. /resume: the reply arrives when the card is built
                else c.ShowReply(r);
                Temp("happy", 0.8);
                return;
            }
            c.SetThinking(true);
            Temp("thinking", 30);
            string q = question.Trim(), lower = q.ToLowerInvariant();
            sessionNotes.Add(q);
            string model = S.BrainModel, name = S.Name;
            Action<string> reply = delegate (string text)
            {
                BeginInvoke((Action)delegate { tempFace = null; Temp("happy", 1.2); Hop(30, 0.1f); if (!c.IsDisposed) c.ShowReply(text); if (spoken) SpeakReply(text); });
            };
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    bool remember = lower.StartsWith("remember") || lower.StartsWith("note that") || lower.StartsWith("don't forget") || lower.StartsWith("dont forget");
                    bool forget = lower.StartsWith("forget ");
                    bool recall = lower.Contains("what do you remember") || lower.Contains("what do you know about me");
                    if ((remember || forget || recall) && !Memory.Ready) { reply("My memory isn't on yet (" + Memory.Status + "). /memory shows how to set it up."); return; }
                    if (remember)
                    {
                        // you already said exactly what to keep: store it as-is (local embedding only, 0 LLM tokens)
                        string fact = Regex.Replace(q, @"^(please\s+)?(remember( that)?|note that|don'?t forget( that)?)[\s,:]*", "", RegexOptions.IgnoreCase).Trim();
                        if (fact.Length > 0) fact = char.ToUpper(fact[0]) + fact.Substring(1);
                        var added = fact.Length < 3 ? new List<string>() : Memory.Add(new[] { new KeyValuePair<string, string>("user", fact) }, "told", false);
                        long nowNote = Journal.NowUnix();
                        if (added.Count > 0 && !S.IsPrivateAt(nowNote)) digestNotes.Add(nowNote, fact);   // for the opt-in journal digest
                        if (added.Count > 0 && search != null) search.AddNote(nowNote, fact);              // for /search (skips /private itself)
                        reply(added.Count > 0 ? "Got it. I'll remember: " + string.Join("; ", added) : "Hmm, I didn't find anything there worth keeping. (I never store passwords or keys.)");
                        return;
                    }
                    if (forget)
                    {
                        // only the one memory that contains those words, or a close match by meaning; never just "the nearest one"
                        reply(MemoryCommands.ForgetText(Memory.Store, q.Substring(7)));
                        return;
                    }
                    if (recall)
                    {
                        var all = Memory.All();
                        reply(all.Count == 0 ? "Nothing yet. Tell me \"remember that …\" and I will."
                              : "I remember " + all.Count + " things, like: " + string.Join("; ", all.Take(6).Select(m => m.Text)) + (all.Count > 6 ? "…" : ""));
                        return;
                    }
                    reply(AnswerQuestion(q, model, name, spoken));
                }
                catch (Exception ex) { reply(ex.Message); }
            });
        }

        /// <summary>One question to the brain with the live facts and the relevant memories. A pool thread (it waits for the UI thread).</summary>
        string AnswerQuestion(string q, string model, string name, bool spoken)
        {
            var mems = Memory.Search(q, 4).Where(m => m.Score >= 0.3).ToList();     // only memories that are actually relevant
            return Brain.Ask(model, Brain.SystemPrompt(name), Brain.QuestionPrompt(FactsTextFromBg(mems), q, spoken), spoken ? 110 : 180);
        }

        // ================================================================== Pocket Milo (Pocket.cs)
        /// <summary>
        /// What the phone page reads, on a Pocket thread for each request. Only thread-safe things: the journal (it locks), the
        /// shift tracker's copy, the radar's list and the focus controller; Milo's mood is read from plain fields (a stale value is fine).
        /// </summary>
        PocketInputs PocketInputsNow()
        {
            var j = journal; var r = j != null ? j.Recorder : null;
            long now = Journal.NowUnix();
            var f = focus;
            bool focusing = f != null && f.Active;
            var cur = focusing ? f.Current : null;
            return new PocketInputs
            {
                Journal = r != null ? r.Journal : null, Settings = S, Sessions = shift.Snapshot(), Repos = repos,
                Status = new PocketStatus
                {
                    Mood = PocketPage.Mood(claudeState, sleeping, focusing), Focusing = focusing,
                    FocusLeftSeconds = focusing ? f.RemainingSeconds(now) : 0, FocusPlannedMin = cur != null ? cur.PlannedMin : 0
                }
            };
        }

        // ================================================================== co-working pets (Cowork.cs)
        /// <summary>
        /// The only things a friend's Milo learns, on the cowork timer thread every 15 s: booleans and a number, read from plain fields
        /// (a stale value is fine). Never a window title, app, project, journal row or agent session.
        /// </summary>
        CoworkLocal CoworkLocalNow()
        {
            var f = focus;
            bool focusing = f != null && f.Active;
            return new CoworkLocal
            {
                Focusing = focusing, FocusLeftSeconds = focusing ? f.RemainingSeconds(Journal.NowUnix()) : 0,
                Away = sleeping || sessionLocked, AgentBusy = claudeState == "thinking" || claudeState == "working",
                PetOut = mode != Mode.Hidden
            };
        }

        /// <summary>Once a second on the UI thread: which friends to draw, and a subtle reaction to news (no sound).</summary>
        void PollCowork()
        {
            if (cowork == null || !cowork.Running) { if (friendSprites.Count > 0) friendSprites = new List<Renderer.FriendSprite>(); return; }
            friendSprites = cowork.Engine.Friends().Where(v => v.Online).Take(3).Select(v => new Renderer.FriendSprite
            {
                Name = v.Name, Seed = v.Fid,
                Look = v.Private ? "private" : v.Mood == CoworkMood.Focus ? "focus" : v.Mood == CoworkMood.Away ? "away" : v.Mood == CoworkMood.Working ? "working" : "idle"
            }).ToList();
            foreach (var e in cowork.Engine.TakeEvents())
            {
                if (sleeping || mode == Mode.Hidden) continue;
                if (e.Kind == "paired") { Temp("happy", 1.5); Hop(40, 0.12f); Say("new co-working friend!", 3, Renderer.BubbleStyle.Normal, false); }
                else if (e.Kind == "focus" && bubble == null && !(focus != null && focus.Active)) { Nod(1); Say(e.Name + " is focusing", 2.5, Renderer.BubbleStyle.Normal, false); }
            }
        }

        // ================================================================== Terminal Milo (Cli.cs)
        /// <summary>
        /// POST /cli from `milo ...` in a terminal, on a bridge thread. The same Commands.cs handlers as the bar, with a console
        /// context: no cards pop up, replies come back as text. Reads are thread-safe (journal, shift tracker, calendar, memory);
        /// focus start/stop hop to the UI thread like the tray menu's Focus item. Settings are never changed from here.
        /// </summary>
        string CliRun(string line)
        {
            try
            {
                var j = journal;
                string model = S.BrainModel, name = S.Name;
                var cmd = new CommandContext
                {
                    Settings = S, Recorder = j != null ? j.Recorder : null, Save = null, NowLocal = DateTime.Now, Repos = repos,
                    Focus = focus, Shift = shift, Meetings = meetings, MemoryStore = Memory.Store, Recall = recall, Notes = digestNotes,
                    Search = search,   // queries only: the terminal refuses /search clear and reindex (Cli.cs)
                    OverBudget = delegate { return Usage.OverBudget; },
                    RecapAi = CliLocal.RecapBrain(model)    // the same one call as the bar's /recap (null = rule-based)
                };
                var c = new CliContext
                {
                    Cmd = cmd, Live = true,
                    Ask = delegate (string q)
                    {
                        try { return AnswerQuestion(q, model, name, false); }
                        catch (Exception ex) { return ex.Message; }
                    },
                    OnUi = delegate (Func<string> work)
                    {
                        string r = null;
                        Invoke((Action)delegate
                        {
                            bool was = focus.Active;
                            r = work();
                            if (focus.Active != was) Say(focus.Active ? "let's focus" : "nice work", 2.5, Renderer.BubbleStyle.Normal, false);
                        });
                        return r;
                    }
                };
                return CliCommands.Run(line, c);
            }
            catch (InvalidOperationException) { return "Milo is closing."; }   // incl. ObjectDisposedException (the window is gone)
        }

        /// <summary>
        /// Exactly what the brain is allowed to see: metadata only, never file contents. Terse lines instead of JSON:
        /// the same facts for roughly half the tokens, and only repos that need attention (clean ones are just a count).
        /// </summary>
        string FactsText(List<MemoryHit> memories)
        {
            var list = repos;
            var sb = new StringBuilder();
            sb.Append("now: ").Append(DateTime.Now.ToString("ddd d MMM, h:mm tt")).Append('\n');
            sb.Append("claude code: ").Append(ClaudeSetup.IsConnected(null) ? claudeState : "not connected").Append('\n');
            int approvals = shift.ApprovalCount;                 // a count only: no prompts, no file names
            if (approvals > 0) sb.Append("agent sessions waiting for approval: ").Append(approvals).Append('\n');
            var notable = list.Where(r => r.Notable).OrderByDescending(r => r.Ahead > 0).ThenByDescending(r => r.DaysIdle).Take(8).ToList();
            if (notable.Count > 0)
            {
                sb.Append("repos needing attention (name|branch|changed+new files|unpushed/behind|last touched|status):\n");
                foreach (var r in notable)
                    sb.Append(r.Name).Append('|').Append(r.Branch ?? "?").Append('|').Append(r.Changed).Append('+').Append(r.Untracked).Append('|')
                      .Append(r.Ahead).Append('/').Append(r.Behind).Append('|').Append(RepoInfo.Ago(r.LastTouchedUtc)).Append('|')
                      .Append(r.Unpushed ? "unpushed" : r.OnHold ? "on hold" : r.InProgress ? "in progress" : "behind").Append('\n');
            }
            sb.Append("clean repos: ").Append(list.Count(r => r.Error == null && !r.Notable && !r.Leftovers))
              .Append(", dormant (3+ months, leftovers): ").Append(list.Count(r => r.Leftovers)).Append('\n');
            if (memories != null && memories.Count > 0)
                sb.Append("remembered: ").Append(string.Join("; ", memories.Select(m => m.Text.Length > 160 ? m.Text.Substring(0, 160) : m.Text))).Append('\n');
            sb.Append("not connected yet: GitHub, email, calendar");
            return sb.ToString();
        }

        // memory search runs on the caller's background thread; the snapshot itself is taken on the UI thread
        string WithMemories(string facts, string query)
        {
            var mems = Memory.Search(query, 3).Where(m => m.Score >= 0.3).ToList();
            if (mems.Count == 0) return facts;
            return facts.Replace("\nnot connected yet:", "\nremembered: " + string.Join("; ", mems.Select(m => m.Text)) + "\nnot connected yet:");
        }
        string FactsTextFromBg(List<MemoryHit> mems)
        {
            string f = null;
            Invoke((Action)delegate { f = FactsText(mems); });
            return f;
        }

        void AskKey()
        {
            using (var d = new KeyDialog(Brain.HasKey, Brain.Provider))
            {
                if (d.ShowDialog() != DialogResult.OK) return;
                if (d.Remove) { Brain.ClearKey(); Say("key removed", 2, Renderer.BubbleStyle.Normal, false); return; }
                if (string.IsNullOrEmpty(d.Key)) return;
                try { Brain.SaveKey(d.Key); } catch (Exception ex) { tray.ShowBalloonTip(5000, "Milo", "Couldn't save the key: " + ex.Message, ToolTipIcon.None); return; }
            }
            Temp("thinking", 30);
            string model = S.BrainModel, name = S.Name;
            ThreadPool.QueueUserWorkItem(delegate     // one tiny test call so you know it works
            {
                string text; bool ok = true;
                try { text = Brain.Ask(model, Brain.SystemPrompt(name), "Say hello in at most 6 words.", 30); }
                catch (Exception ex) { text = ex.Message; ok = false; }
                BeginInvoke((Action)delegate
                {
                    tempFace = null;
                    if (ok) { Temp("starstruck", 1.6); Hop(50, 0.14f); Say(text.Length > 40 ? text.Substring(0, 40) : text, 3.5, Renderer.BubbleStyle.Normal, false); Memory.Stop(); Memory.Start(model); }
                    else { Temp("sad", 2); tray.ShowBalloonTip(8000, "Milo", text, ToolTipIcon.None); }
                });
            });
        }

        // ================================================================== work radar loop (background thread)
        void RadarLoop()
        {
            string git = Radar.FindGit();
            if (git == null) { radarNote = "Git isn't installed, so I can't watch your repos"; return; }
            List<string> paths = null; DateTime discoveredAt = DateTime.MinValue;
            while (true)
            {
                try
                {
                    if (paths == null || (DateTime.UtcNow - discoveredAt).TotalHours > 6)
                    {
                        paths = Radar.Discover(S.ProjectRoots, 4, 15000); discoveredAt = DateTime.UtcNow;
                        radarNote = paths.Count == 0 ? "no git repos found under " + string.Join(", ", S.ProjectRoots) : "found " + paths.Count + " repos";
                    }
                    var result = Radar.InspectAll(git, paths);
                    repos = result; radarAtUtc = DateTime.UtcNow;
                    if (morningAfterRadar) { try { BeginInvoke((Action)StartupMorningCard); } catch (InvalidOperationException) { } }
                    var j = journal; if (j != null) j.OnRepos(result);   // commits / branch switches since the last poll
                }
                catch (Exception ex) { radarNote = "radar error: " + ex.Message; }
                radarNow.WaitOne(TimeSpan.FromMinutes(10));
            }
        }

        // opening an editor on a repo → Milo tells you where you left it (once per repo per 45 min)
        void OnAppFocused(IntPtr h)
        {
            if (sleeping || attentionPending || donePending) return;
            string proc = Native.ProcessNameOf(h).ToLowerInvariant();
            if (Array.IndexOf(Editors, proc) < 0) return;
            string title = Native.TitleOf(h);
            var parts = title.Split(new[] { " - ", " — ", " – ", " | ", "\\", "/", " ● " }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim().TrimStart('●', '•', ' ')).ToList();
            foreach (var r in repos)
            {
                if (!parts.Any(x => string.Equals(x, r.Folder, StringComparison.OrdinalIgnoreCase))) continue;
                double last;
                if (repoBubbleAt.TryGetValue(r.Name, out last) && t - last < 45 * 60) return;
                repoBubbleAt[r.Name] = t;
                if (r.Notable) { Say(r.Name + ": " + r.Summary(), 5, Renderer.BubbleStyle.Normal, false); Nod(1); }
                return;
            }
        }

        // ================================================================== music: headphones on, bob to the beat
        void Music()
        {
            if (!S.MusicVibes) { vibing = false; return; }
            if (t >= musicCheckAt)
            {
                musicCheckAt = t + 1;
                string now = MusicSense.NowPlaying();
                if (now != null && now != song && !sleeping) { song = now; if (vibing) Say("♪ " + Short(now), 3, Renderer.BubbleStyle.Normal, false); }
                if (now != null) lastHeardMusic = t;
            }
            float peak = music.Peak(t);
            peakAvg += (peak - peakAvg) * 0.08f;
            bool playing = t - lastHeardMusic < 3 && peakAvg > 0.01f;
            if (playing && !vibing && !sleeping)
            {
                vibing = true; hatY.V = -26;
                if (song != null) Say("♪ " + Short(song), 3, Renderer.BubbleStyle.Normal, false);
            }
            else if (!playing && vibing && t - lastHeardMusic > 4) { vibing = false; hatY.V = -20; }
            if (vibing && peak > peakAvg * 1.35f && peak > 0.06f && t - lastBeatT > 0.28)
            {
                lastBeatT = t;
                sy.V = 0.95f; sx.V = 1.03f;           // bob
                sway = -sway;                          // and lean the other way
            }
        }
        static string Short(string s) { return s.Length > 34 ? s.Substring(0, 33) + "…" : s; }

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
