// Settings.cs — %APPDATA%\Milo\settings.json. On first run, defaults come from defaults.json next to Milo.exe (if present).
using System;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace Milo
{
    public class Settings
    {
        public string Name { get; set; }
        public string Outfit { get; set; }
        public string Size { get; set; }            // small | medium | large
        public string TerminalSpot { get; set; }    // corner | top | off
        public int SleepAfterMinutes { get; set; }
        public bool HasHome { get; set; }
        public int HomeX { get; set; }              // desktop home = where his feet stand, in screen pixels
        public int HomeY { get; set; }
        public bool FirstRunDone { get; set; }
        public string[] TerminalProcesses { get; set; }
        public string[] TerminalClasses { get; set; }
        public string Hotkey { get; set; }              // e.g. "Ctrl+M", "Ctrl+Alt+M", "Win+Shift+M"
        public string[] ProjectRoots { get; set; }      // where the work radar looks for git repos (default: your user folder)
        public bool MusicVibes { get; set; }
        public string BrainProvider { get; set; }       // "openai" | "claude" (see Providers.cs)
        public string BrainModel { get; set; }
        public long DailyTokenBudget { get; set; }      // hard cap on LLM tokens per day (in + out)
        public double DailyDollarBudget { get; set; }   // hard cap on total spend per day, chat + voice (USD)
        public bool Voice { get; set; }                 // hold the hotkey (or Space in an empty bar) to talk
        public string SttProvider { get; set; }         // "openai" (see Voice.cs)
        public string SttModel { get; set; }            // gpt-4o-mini-transcribe (cheapest) | gpt-transcribe | whisper-1
        public string TtsProvider { get; set; }         // "windows" (free, offline) | "off"
        public bool AutoConnectClaude { get; set; }     // on startup, put back Milo's Claude Code hooks if they went missing
        // TtsModel / TtsVoice were removed with OpenAI TTS; old settings.json files that still have them load fine
        // (JavaScriptSerializer skips keys with no matching property) and they disappear on the next Save().

        public Settings()
        {
            Hotkey = "Ctrl+M"; MusicVibes = true; BrainProvider = Providers.DefaultId; BrainModel = Providers.Find(Providers.DefaultId).DefaultModel; DailyTokenBudget = 200000;
            DailyDollarBudget = 0.05; Voice = true; SttProvider = "openai"; SttModel = "gpt-4o-mini-transcribe"; TtsProvider = "windows";
            AutoConnectClaude = true;   // older settings.json files have no such key, so they keep this default
            ProjectRoots = new[] { Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) };
            Name = ""; Outfit = "none"; Size = "small"; TerminalSpot = "corner"; SleepAfterMinutes = 4;
            TerminalProcesses = new[] { "WindowsTerminal", "OpenConsole", "conhost", "cmd", "powershell", "pwsh", "wezterm-gui",
                                        "alacritty", "mintty", "Tabby", "Hyper", "Warp", "kitty", "ConEmu64", "ConEmu", "Fluent Terminal" };
            TerminalClasses = new[] { "CASCADIA_HOSTING_WINDOW_CLASS", "ConsoleWindowClass", "mintty", "VirtualConsoleClass", "PseudoConsoleWindow" };
        }

        static string Dir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Milo"); } }
        static string FilePath { get { return Path.Combine(Dir, "settings.json"); } }

        public static Settings Load()
        {
            foreach (var p in new[] { FilePath, Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "defaults.json") })
            {
                try { if (File.Exists(p)) return Fix(new JavaScriptSerializer().Deserialize<Settings>(File.ReadAllText(p, Encoding.UTF8))); }
                catch { /* corrupt file: fall through to defaults */ }
            }
            return new Settings();
        }

        static Settings Fix(Settings s)
        {
            var d = new Settings();
            if (s == null) return d;
            if (s.Name == null) s.Name = "";
            if (Array.IndexOf(Renderer.Outfits, s.Outfit) < 0) s.Outfit = "none";
            if (s.Size != "small" && s.Size != "medium" && s.Size != "large") s.Size = d.Size;
            if (s.TerminalSpot != "corner" && s.TerminalSpot != "top" && s.TerminalSpot != "off") s.TerminalSpot = d.TerminalSpot;
            if (s.SleepAfterMinutes < 1) s.SleepAfterMinutes = d.SleepAfterMinutes;
            if (s.TerminalProcesses == null || s.TerminalProcesses.Length == 0) s.TerminalProcesses = d.TerminalProcesses;
            if (s.TerminalClasses == null || s.TerminalClasses.Length == 0) s.TerminalClasses = d.TerminalClasses;
            if (string.IsNullOrEmpty(s.Hotkey)) s.Hotkey = d.Hotkey;
            if (s.ProjectRoots == null || s.ProjectRoots.Length == 0) s.ProjectRoots = d.ProjectRoots;
            // An older settings.json has no BrainProvider (so it gets the default) but still says BrainModel "claude-…":
            // never send one vendor's model name to the other vendor's API.
            var provider = Providers.Find(s.BrainProvider);
            if (provider == null) { s.BrainProvider = d.BrainProvider; provider = Providers.Find(d.BrainProvider); }
            if (string.IsNullOrEmpty(s.BrainModel) || !provider.OwnsModel(s.BrainModel)) s.BrainModel = provider.DefaultModel;
            if (s.DailyTokenBudget <= 0) s.DailyTokenBudget = d.DailyTokenBudget;
            if (s.DailyDollarBudget <= 0) s.DailyDollarBudget = d.DailyDollarBudget;
            if (string.IsNullOrEmpty(s.SttProvider)) { s.SttProvider = d.SttProvider; s.Voice = true; }   // older settings.json: voice on by default
            if (string.IsNullOrEmpty(s.SttModel)) s.SttModel = d.SttModel;
            // "openai" (retired 2027-01-06) or anything unknown becomes the Windows voice; "off" stays off.
            if (s.TtsProvider != "windows" && s.TtsProvider != "off") s.TtsProvider = d.TtsProvider;
            return s;
        }

        public void Save()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                File.WriteAllText(FilePath, ClaudeSetup.Json(new JavaScriptSerializer().DeserializeObject(new JavaScriptSerializer().Serialize(this)), 0), new UTF8Encoding(false));
            }
            catch { /* settings are a convenience; never crash over them */ }
        }

        /// <summary>Body width in pixels at 100% scaling.</summary>
        public float BodyPx { get { return Size == "large" ? 100 : Size == "medium" ? 76 : 58; } }
    }
}
