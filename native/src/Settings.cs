// Settings.cs — %APPDATA%\Milo\settings.json. On first run, defaults come from defaults.json next to Milo.exe (if present).
using System;
using System.IO;
using System.Linq;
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
        // Work journal (see Journal.cs). Stays on this PC: %LOCALAPPDATA%\Milo\journal.db.
        public bool Journal { get; set; }               // master switch for recording
        public string[] JournalExclude { get; set; }    // case-insensitive substrings of process name OR window title: matching windows leave no row
        public int JournalRetentionDays { get; set; }   // older rows are deleted (startup + daily)
        public bool SendWindowTitles { get; set; }      // false = raw window titles never leave the PC (Journal.ForAI strips them)
        public bool JournalPrivate { get; set; }        // /private: nothing is recorded
        public long JournalPrivateUntilUtc { get; set; } // unix seconds; 0 = until you say /private off (survives a restart)
        public string LastMorningCardDate { get; set; }  // "yyyy-MM-dd" (local) of the last "Where was I?" morning card (Resume.cs)
        // /focus (Focus.cs). Distractions are checked live on this PC only; titles are never stored or sent for this.
        public string[] FocusDistractions { get; set; }      // process names (no .exe), case-insensitive exact match
        public string[] FocusDistractionTitles { get; set; } // case-insensitive substrings of the foreground window title
        public long FocusMinutesTotal { get; set; }          // all-time focused minutes = the growth meter (kept here so the 30-day purge never shrinks it)
        // /recap (Recap.cs): one small brain call per recap, with hard token caps.
        public int RecapInputTokenBudget { get; set; }       // cap on the whole prompt (system + facts), estimated as ceil(chars / 3.5) + framing
        public int RecapOutputTokens { get; set; }           // max_completion_tokens for the recap reply
        // Meeting sidekick (Meeting.cs): local .ics files only, no calendar account.
        public string[] CalendarIcsPaths { get; set; }       // files, folders or wildcards; null/empty = %USERPROFILE%\calendar*.ics + %APPDATA%\Milo\calendar\
        public bool MeetingBriefs { get; set; }              // the automatic brief before each meeting (/meeting works either way)
        public int MeetingLeadMinutes { get; set; }          // how long before the start the brief appears
        // Long-term memory (Memory.cs / MemoryLink.cs). Off unless you opt in: older settings.json files have no such key.
        public bool MemoryFromJournal { get; set; }          // once a day (/recap or /memory digest) a counted digest of today's journal goes to mem0
        public string MemoryDigestDate { get; set; }         // "yyyy-MM-dd" (local) of the last digest sent: at most one per day
        // Pocket Milo (Pocket.cs): a read-only page for phones on the home network. Off unless you say /pocket on (older files have no key).
        public bool Pocket { get; set; }
        public int PocketPort { get; set; }                  // its own port, never the bridge's 4317
        // Co-working pets (Cowork.cs): paired Milos on the home network see a coarse status. Off unless you say /cowork on (older files have no key).
        public bool Cowork { get; set; }
        // Skins and skill packs (Packs.cs): folders in %APPDATA%\Milo\packs. Packs start disabled; older files have no keys.
        public string Skin { get; set; }                     // the skin pack Milo wears; "" = his own look
        public string[] EnabledPacks { get; set; }           // "id@hash": enabled for exactly that content (a changed pack is off again)
        // TtsModel / TtsVoice were removed with OpenAI TTS; old settings.json files that still have them load fine
        // (JavaScriptSerializer skips keys with no matching property) and they disappear on the next Save().

        public Settings()
        {
            Hotkey = "Ctrl+M"; MusicVibes = true; BrainProvider = Providers.DefaultId; BrainModel = Providers.Find(Providers.DefaultId).DefaultModel; DailyTokenBudget = 200000;
            DailyDollarBudget = 0.05; Voice = true; SttProvider = "openai"; SttModel = "gpt-4o-mini-transcribe"; TtsProvider = "windows";
            AutoConnectClaude = true;   // older settings.json files have no such key, so they keep this default
            Journal = true; JournalRetentionDays = 30; SendWindowTitles = false;
            JournalExclude = (string[])JournalSampler.DefaultExclude.Clone();
            FocusDistractions = (string[])FocusNudger.DefaultApps.Clone();
            FocusDistractionTitles = (string[])FocusNudger.DefaultTitles.Clone();
            RecapInputTokenBudget = 400; RecapOutputTokens = 120;
            MeetingBriefs = true; MeetingLeadMinutes = 2;   // older settings.json files have no such keys, so they keep these
            Pocket = false; PocketPort = PocketHost.DefaultPort;
            Cowork = false;
            Skin = ""; EnabledPacks = new string[0];
            ProjectRoots = new[] { Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) };
            Name = ""; Outfit = "none"; Size = "small"; TerminalSpot = "corner"; SleepAfterMinutes = 4;
            TerminalProcesses = new[] { "WindowsTerminal", "OpenConsole", "conhost", "cmd", "powershell", "pwsh", "wezterm-gui",
                                        "alacritty", "mintty", "Tabby", "Hyper", "Warp", "kitty", "ConEmu64", "ConEmu", "Fluent Terminal" };
            TerminalClasses = new[] { "CASCADIA_HOSTING_WINDOW_CLASS", "ConsoleWindowClass", "mintty", "VirtualConsoleClass", "PseudoConsoleWindow" };
        }

        static readonly System.Text.RegularExpressions.Regex EnabledRx = new System.Text.RegularExpressions.Regex("^[a-z0-9-]{1,32}@[0-9a-f]{16}$");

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
            // a missing list gets the defaults; an explicit [] is the user's choice
            if (s.JournalExclude == null) s.JournalExclude = d.JournalExclude;
            if (s.JournalRetentionDays < 1) s.JournalRetentionDays = d.JournalRetentionDays;
            if (s.JournalRetentionDays > 3650) s.JournalRetentionDays = 3650;
            if (s.JournalPrivateUntilUtc < 0) s.JournalPrivateUntilUtc = 0;
            if (s.FocusDistractions == null) s.FocusDistractions = d.FocusDistractions;
            if (s.FocusDistractionTitles == null) s.FocusDistractionTitles = d.FocusDistractionTitles;
            if (s.FocusMinutesTotal < 0) s.FocusMinutesTotal = 0;
            if (s.RecapInputTokenBudget <= 0) s.RecapInputTokenBudget = d.RecapInputTokenBudget;
            s.RecapInputTokenBudget = Math.Max(RecapCompactor.MinInputBudget, Math.Min(4000, s.RecapInputTokenBudget));
            if (s.RecapOutputTokens <= 0) s.RecapOutputTokens = d.RecapOutputTokens;
            s.RecapOutputTokens = Math.Max(40, Math.Min(1000, s.RecapOutputTokens));
            s.MeetingLeadMinutes = Math.Max(0, Math.Min(60, s.MeetingLeadMinutes));
            if (s.PocketPort < 1024 || s.PocketPort > 65535 || s.PocketPort == Bridge.Port) s.PocketPort = d.PocketPort;
            if (!PackFormat.IsId(s.Skin)) s.Skin = "";
            s.EnabledPacks = (s.EnabledPacks ?? new string[0]).Where(e => e != null && EnabledRx.IsMatch(e)).Distinct().Take(PackFormat.MaxPacks).ToArray();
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

        /// <summary>/private is on at this moment (a timed one ends by itself; an untimed one lasts until /private off, across restarts).</summary>
        public bool IsPrivateAt(long nowUtc) { return JournalPrivate && (JournalPrivateUntilUtc == 0 || nowUtc < JournalPrivateUntilUtc); }

        /// <summary>Nothing may be recorded: the journal is switched off or private.</summary>
        public bool JournalPausedAt(long nowUtc) { return !Journal || IsPrivateAt(nowUtc); }

        /// <summary>Body width in pixels at 100% scaling.</summary>
        public float BodyPx { get { return Size == "large" ? 100 : Size == "medium" ? 76 : 58; } }
    }
}
