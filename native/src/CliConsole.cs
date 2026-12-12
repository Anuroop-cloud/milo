// CliConsole.cs — the console half of Terminal Milo (Cli.cs): Milo.exe is a windowed (winexe) program, so in --cli / --tui
// mode it borrows the terminal it was started from (AttachConsole), or opens its own (AllocConsole).
//
// Winexe + console caveats, and how they're handled:
//   • cmd and PowerShell don't wait for a windowed program typed at their prompt: the prompt comes back at once and both
//     would read the keyboard. milo.cmd fixes that (a batch file always waits) and sets MILO_CLI_WRAPPER=1. Started
//     directly, --cli output starts on a fresh line, and --tui opens its own console window instead of fighting the shell.
//   • Redirection (`milo shift > out.txt`, `| findstr`, Git Bash's pipes): the std handles were inherited before we attach,
//     so they're read first and kept; output is then UTF-8 text, the live view degrades to plain lines.
//   • Console output goes through WriteConsoleW (UTF-16), so "·", "—" and quotes show right without touching the
//     console's code page (changing it would outlive this process and affect your shell).
//   • In the live view Ctrl+C is read as a key (quit), so the waiting batch file never asks "Terminate batch job?".
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Milo
{
    static class ConsoleNative
    {
        public const int STD_INPUT = -10, STD_OUTPUT = -11, STD_ERROR = -12, ATTACH_PARENT_PROCESS = -1;
        public const int FILE_TYPE_UNKNOWN = 0, FILE_TYPE_DISK = 1, FILE_TYPE_CHAR = 2, FILE_TYPE_PIPE = 3;
        const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000, FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3;

        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool AttachConsole(int pid);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool AllocConsole();
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool FreeConsole();
        [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr GetStdHandle(int which);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool SetStdHandle(int which, IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern int GetFileType(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern bool GetConsoleMode(IntPtr h, out uint mode);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern bool WriteConsoleW(IntPtr h, string text, int chars, out int written, IntPtr reserved);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

        public static bool Valid(IntPtr h) { return h != IntPtr.Zero && h != new IntPtr(-1); }
        public static int TypeOf(IntPtr h) { return Valid(h) ? GetFileType(h) : FILE_TYPE_UNKNOWN; }
        public static bool IsConsole(IntPtr h) { uint m; return Valid(h) && GetConsoleMode(h, out m); }
        public static IntPtr Open(string name) { return CreateFileW(name, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero); }
    }

    /// <summary>Writes straight to the console as UTF-16 (no code page involved).</summary>
    sealed class ConsoleWriter : TextWriter
    {
        readonly IntPtr h;
        public ConsoleWriter(IntPtr handle) { h = handle; }
        public override Encoding Encoding { get { return Encoding.Unicode; } }
        public override void Write(char value) { Write(value.ToString()); }
        public override void Write(char[] buffer, int index, int count) { Write(new string(buffer, index, count)); }
        public override void Write(string value)
        {
            if (string.IsNullOrEmpty(value)) return;
            int done;
            for (int i = 0; i < value.Length; i += 8192)
                ConsoleNative.WriteConsoleW(h, value.Substring(i, Math.Min(8192, value.Length - i)), Math.Min(8192, value.Length - i), out done, IntPtr.Zero);
        }
    }

    /// <summary>Where Terminal Milo reads and writes, decided once at startup.</summary>
    public sealed class ConsoleIo
    {
        public TextWriter Out = TextWriter.Null;
        public TextReader In;                  // null = no input at all
        public bool OutIsConsole, InIsConsole, Attached, Allocated, ViaWrapper;

        public static ConsoleIo Open(bool tui)
        {
            var io = new ConsoleIo { ViaWrapper = Environment.GetEnvironmentVariable("MILO_CLI_WRAPPER") == "1" };
            // 1. what we inherited, BEFORE attaching (a redirect is already in these handles)
            IntPtr out0 = ConsoleNative.GetStdHandle(ConsoleNative.STD_OUTPUT), in0 = ConsoleNative.GetStdHandle(ConsoleNative.STD_INPUT);
            IntPtr err0 = ConsoleNative.GetStdHandle(ConsoleNative.STD_ERROR);
            int tOut = ConsoleNative.TypeOf(out0), tIn = ConsoleNative.TypeOf(in0), tErr = ConsoleNative.TypeOf(err0);
            bool outFile = tOut == ConsoleNative.FILE_TYPE_DISK || tOut == ConsoleNative.FILE_TYPE_PIPE;
            bool inFile = tIn == ConsoleNative.FILE_TYPE_DISK || tIn == ConsoleNative.FILE_TYPE_PIPE;

            // 2. a console: the parent's, else our own when something needs one (output to show, or keys to read)
            io.Attached = ConsoleNative.AttachConsole(ConsoleNative.ATTACH_PARENT_PROCESS);
            if (io.Attached && tui && !io.ViaWrapper && !outFile && !inFile)
            {
                // a shell that didn't wait for us would read the same keys: the live view gets its own window instead
                ConsoleNative.FreeConsole(); io.Attached = false;
            }
            bool needConsole = !outFile || (tui && !inFile);
            if (!io.Attached && needConsole) io.Allocated = ConsoleNative.AllocConsole();
            bool haveConsole = io.Attached || io.Allocated;

            // 3. output: the inherited file/pipe (or NUL, a char device that isn't a console), else the console itself
            bool outChar = tOut == ConsoleNative.FILE_TYPE_CHAR && !ConsoleNative.IsConsole(out0);
            if (outFile || outChar)
            {
                ConsoleNative.SetStdHandle(ConsoleNative.STD_OUTPUT, out0);
                io.Out = new StreamWriter(new FileStream(new SafeFileHandle(out0, false), FileAccess.Write, 4096, false), new UTF8Encoding(false)) { AutoFlush = true };
            }
            else if (haveConsole)
            {
                IntPtr con = ConsoleNative.Open("CONOUT$");
                if (ConsoleNative.Valid(con))
                {
                    ConsoleNative.SetStdHandle(ConsoleNative.STD_OUTPUT, con);
                    bool errFile = tErr == ConsoleNative.FILE_TYPE_DISK || tErr == ConsoleNative.FILE_TYPE_PIPE;
                    if (!errFile) ConsoleNative.SetStdHandle(ConsoleNative.STD_ERROR, con);
                    io.Out = new ConsoleWriter(con);
                    io.OutIsConsole = true;
                }
            }

            // 4. input: the inherited file/pipe, else the console's keyboard
            if (inFile)
            {
                ConsoleNative.SetStdHandle(ConsoleNative.STD_INPUT, in0);
                io.In = new StreamReader(new FileStream(new SafeFileHandle(in0, false), FileAccess.Read, 4096, false), new UTF8Encoding(false), true);
            }
            else if (haveConsole)
            {
                IntPtr cin = ConsoleNative.Open("CONIN$");
                if (ConsoleNative.Valid(cin))
                {
                    ConsoleNative.SetStdHandle(ConsoleNative.STD_INPUT, cin);   // before .NET's Console caches its handles
                    io.In = Console.In;
                    io.InIsConsole = true;
                }
            }
            Console.SetOut(io.Out);
            if (io.Attached && !io.ViaWrapper && io.OutIsConsole && !tui) io.Out.WriteLine();   // the shell's prompt is already on this line
            return io;
        }
    }

    // ====================================================================== entry point (Program.cs)
    public static class CliMain
    {
        public static int Run(CliArgs a)
        {
            ConsoleIo io = null; int code = 0;
            try
            {
                io = ConsoleIo.Open(a.Mode == CliMode.Tui);
                var S = Settings.Load();
                CliLocal.Configure(S);
                using (var local = new CliLocal(Journal.DefaultPath, null))
                {
                    var session = new CliSession(BridgeLink.Default(), local.Context);
                    if (a.Mode == CliMode.Tui) code = Tui.Run(session, io);
                    else
                    {
                        io.Out.WriteLine(session.Run(a.Line));
                        code = CliCommands.IsKnown(a.Line) ? 0 : 2;
                    }
                }
            }
            catch (Exception ex)
            {
                code = 1;
                try { if (io != null) io.Out.WriteLine("Terminal Milo stopped: " + ex.Message); } catch { }
            }
            finally
            {
                try { if (io != null) io.Out.Flush(); } catch { }
                // our own console window would vanish with the answer in it: wait for a key first
                if (io != null && io.Allocated && a.Mode == CliMode.Cli && io.InIsConsole)
                {
                    try { io.Out.Write("\nPress any key to close."); Console.ReadKey(true); } catch { }
                }
            }
            return code;
        }
    }

    // ====================================================================== the live view
    public static class Tui
    {
        public const int RefreshMs = 2000;

        public static int Run(CliSession s, ConsoleIo io)
        {
            if (!io.OutIsConsole || !io.InIsConsole) return RunPlain(s, io.In, io.Out);
            return new TuiScreen(s).Loop();
        }

        public static bool IsQuit(string t)
        {
            string l = (t ?? "").Trim().ToLowerInvariant();
            return l == "q" || l == "quit" || l == "exit" || l == ":q";
        }

        /// <summary>Output or input is redirected: the face and the panel once, then one answer per input line (q or end of input stops).</summary>
        public static int RunPlain(CliSession s, TextReader input, TextWriter output)
        {
            bool live;
            string panel = s.Run("panel", out live);
            foreach (var l in CliFace.Lines(CliFace.MoodFor(panel, live))) output.WriteLine(l.TrimEnd());
            output.WriteLine(panel);
            output.Flush();
            if (input == null) return 0;
            string line;
            while ((line = input.ReadLine()) != null)
            {
                string t = line.Trim();
                if (t.Length == 0) continue;
                if (IsQuit(t)) break;
                output.WriteLine("milo> " + t);
                output.WriteLine(s.Run(t));
                output.Flush();
            }
            return 0;
        }

        /// <summary>Wraps text to lines of at most <paramref name="width"/> characters (at a space when there is one).</summary>
        public static List<string> Wrap(string text, int width)
        {
            var lines = new List<string>();
            width = Math.Max(10, width);
            foreach (var raw in (text ?? "").Replace("\r", "").Split('\n'))
            {
                string l = raw.Replace('\t', ' ');
                while (l.Length > width)
                {
                    int cut = l.LastIndexOf(' ', width);
                    if (cut < width / 3) cut = width;
                    lines.Add(l.Substring(0, cut).TrimEnd());
                    l = "  " + l.Substring(cut).TrimStart();
                }
                lines.Add(l);
            }
            return lines;
        }
    }

    sealed class TuiScreen
    {
        readonly CliSession s;
        readonly object gate = new object();
        string panel = "Looking for Milo…"; bool panelLive; int panelVersion;
        string output = "Type a command (help lists them). PgUp/PgDn scroll this, q quits.";
        int scroll;
        readonly StringBuilder input = new StringBuilder();
        readonly List<string> history = new List<string>();
        int histPos;
        string[] prev; int prevW, prevH;
        volatile bool quit;

        public TuiScreen(CliSession session) { s = session; }

        public int Loop()
        {
            bool oldCtrlC = false;
            try { oldCtrlC = Console.TreatControlCAsInput; Console.TreatControlCAsInput = true; } catch { }
            var refresher = new Thread(Refresh) { IsBackground = true, Name = "milo-tui-refresh" };
            refresher.Start();
            try
            {
                Console.Clear();
                int seen = -1;
                bool dirty = true;
                while (!quit)
                {
                    int v; lock (gate) v = panelVersion;
                    if (v != seen) { seen = v; dirty = true; }
                    if (Console.WindowWidth != prevW || Console.WindowHeight != prevH) { try { Console.Clear(); } catch { } prev = null; dirty = true; }
                    if (dirty) { Render(); dirty = false; }
                    if (!Console.KeyAvailable) { Thread.Sleep(40); continue; }
                    Key(Console.ReadKey(true));
                    dirty = true;
                }
            }
            finally
            {
                quit = true;
                try { Console.TreatControlCAsInput = oldCtrlC; } catch { }
                try { Console.Clear(); } catch { }
                Console.Out.WriteLine("bye · Milo is still in his corner (if he's running).");
            }
            return 0;
        }

        void Key(ConsoleKeyInfo k)
        {
            if (k.Key == ConsoleKey.C && (k.Modifiers & ConsoleModifiers.Control) != 0) { quit = true; return; }
            switch (k.Key)
            {
                case ConsoleKey.Enter:
                    string line = input.ToString().Trim();
                    input.Length = 0;
                    if (line.Length == 0) return;
                    if (Tui.IsQuit(line)) { quit = true; return; }
                    if (history.Count == 0 || history[history.Count - 1] != line) history.Add(line);
                    histPos = history.Count;
                    output = "milo> " + line + "\n…"; scroll = 0; Render();
                    output = "milo> " + line + "\n" + s.Run(line);
                    return;
                case ConsoleKey.Escape: input.Length = 0; return;
                case ConsoleKey.Backspace: if (input.Length > 0) input.Length--; return;
                case ConsoleKey.UpArrow: if (histPos > 0) { histPos--; input.Length = 0; input.Append(history[histPos]); } return;
                case ConsoleKey.DownArrow:
                    if (histPos < history.Count) histPos++;
                    input.Length = 0; if (histPos < history.Count) input.Append(history[histPos]);
                    return;
                case ConsoleKey.PageUp: scroll += 5; return;
                case ConsoleKey.PageDown: scroll = Math.Max(0, scroll - 5); return;
            }
            if (k.KeyChar == 'q' && input.Length == 0) { quit = true; return; }   // q on an empty prompt quits
            if (!char.IsControl(k.KeyChar) && input.Length < 500) input.Append(k.KeyChar);
        }

        void Refresh()
        {
            while (!quit)
            {
                try
                {
                    bool live; string p = s.Run("panel", out live);
                    lock (gate) { panel = p; panelLive = live; panelVersion++; }
                }
                catch { }
                for (int i = 0; i < Tui.RefreshMs / 100 && !quit; i++) Thread.Sleep(100);
            }
        }

        void Render()
        {
            int W, H, top;
            try { W = Math.Max(20, Console.WindowWidth) - 1; H = Math.Max(4, Console.WindowHeight); top = Console.WindowTop; }
            catch { return; }
            string p; bool live;
            lock (gate) { p = panel; live = panelLive; }
            string reason = s.LastReason;

            var rows = new List<string>();
            if (H >= 12)
            {
                var face = CliFace.Lines(CliFace.MoodFor(p, live));
                string[] side =
                {
                    "Milo · terminal",
                    live ? "live from Milo" : (reason ?? "Milo isn't running") + " · from the journal",
                    DateTime.Now.ToString("ddd HH:mm"),
                    "help lists commands · q quits"
                };
                for (int i = 0; i < face.Length; i++) rows.Add(face[i] + side[i]);
                rows.Add(new string('-', W));
            }
            int room = H - rows.Count - 2;                       // a separator and the prompt
            var panelLines = Tui.Wrap(p, W);
            int panelMax = Math.Max(1, Math.Min(panelLines.Count, room / 2));
            for (int i = 0; i < panelMax; i++) rows.Add(panelLines[i]);
            if (panelLines.Count > panelMax) rows[rows.Count - 1] = Fit("  … +" + (panelLines.Count - panelMax + 1) + " more (milo shift)", W);
            rows.Add(new string('-', W));
            var outLines = Tui.Wrap(output, W);
            int outRoom = Math.Max(0, H - 1 - rows.Count);
            int maxScroll = Math.Max(0, outLines.Count - outRoom);
            if (scroll > maxScroll) scroll = maxScroll;
            int first = Math.Max(0, outLines.Count - outRoom - scroll);
            for (int i = 0; i < outRoom; i++) rows.Add(first + i < outLines.Count ? outLines[first + i] : "");
            string prompt = "milo> ", text = input.ToString();
            if (prompt.Length + text.Length > W) text = "…" + text.Substring(text.Length - (W - prompt.Length - 1));
            while (rows.Count > H - 1) rows.RemoveAt(rows.Count - 1);
            rows.Add(prompt + text);

            bool full = prev == null || prev.Length != rows.Count || prevW != W + 1 || prevH != H;
            for (int i = 0; i < rows.Count; i++)
            {
                string r = Fit(rows[i], W);
                if (!full && prev[i] == r) continue;
                try { Console.SetCursorPosition(0, top + i); Console.Out.Write(r); } catch { }
            }
            var next = new string[rows.Count];
            for (int i = 0; i < rows.Count; i++) next[i] = Fit(rows[i], W);
            prev = next; prevW = W + 1; prevH = H;
            try { Console.SetCursorPosition(Math.Min(W, prompt.Length + text.Length), top + rows.Count - 1); } catch { }
        }

        static string Fit(string s, int w)
        {
            s = s ?? "";
            return s.Length > w ? s.Substring(0, w) : s.PadRight(w);
        }
    }
}
