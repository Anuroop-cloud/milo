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

        public Settings()
        {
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
