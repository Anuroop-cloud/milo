// Packs.cs — skins and skill packs: plain data in local folders, %APPDATA%\Milo\packs\<id>\manifest.json (format: PACKS.md).
//   PackFormat    the limits, Milo's version, the name rules (id slug, semver, safe relative paths), text cleaning
//   PackLoader    one folder → a Pack: strict manifest checks, PNG checks, a hash of everything read; errors collected, never thrown
//   PackTemplate  {date} {time} {day} {name} {args} in a skill reply, {{ and }} for braces; one pass, so typed text is never expanded
//   PackZip       a small zip reader for /packs install x.zip: the whole central directory is checked before a byte is written
//   PackManager   the installed packs, which are enabled, the active skin, /packs and /skin, and running pack commands
//
// Safety: a pack is data. Nothing in it runs: no scripts, no processes, no network, no AI call. A skill command can only reply
// with its template, or run one of a few harmless built-ins (AliasTargets) with fixed args. It can never replace a built-in:
// Commands.Run looks built-ins up first, and a pack that names one is refused when it loads. Packs come in DISABLED, because
// a pack is someone else's folder: /packs list shows what it adds before it does anything. Enabling records a hash of the
// pack's files, so a pack that changes on disk afterwards is off again until you enable it again. Only the Ctrl+M bar's
// CommandContext carries the packs: Terminal Milo (its own command list) and Pocket Milo (runs no commands) never reach one.
// One bad pack is listed with its errors and skipped; it never stops Milo or the other packs. Install is local only:
// a folder or .zip on this PC (no URLs, no network shares), copied or extracted with size, count and path limits.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace Milo
{
    // ====================================================================== the rules
    public static class PackFormat
    {
        public const int Schema = 1;
        public const string MiloVersion = "1.0.0";   // keep in step with AssemblyVersion in Program.cs (manifests' "minMilo")

        // a pack folder
        public const int MaxManifestBytes = 64 * 1024, MaxPacks = 50, MaxErrors = 8;
        // skins: small PNGs only, checked from the header before GDI+ decodes anything (a tiny file can claim a huge image)
        public const int MaxImageBytes = 256 * 1024, MaxImageSide = 256, MaxSkinPixels = 1000000, MaxFramesPerFace = 4, MaxFps = 12;
        // skills
        public const int MaxCommands = 20, MaxTemplateChars = 1000, MaxArgsChars = 300, MaxReplyChars = 2000, MaxAliasArgsChars = 100;
        // install (folder copy or zip): what a pack may bring with it
        public const int MaxZipBytes = 4 << 20, MaxEntries = 64, MaxFileBytes = 1 << 20, MaxTotalBytes = 4 << 20, MaxDepth = 4, MaxPathChars = 120;

        // ASCII only, so look-alike letters can't pose as another pack or command; [0-9] (not \d: that matches any script's digits)
        static readonly Regex IdRx = new Regex(@"^[a-z0-9](?:[a-z0-9-]{0,30}[a-z0-9])?$", RegexOptions.CultureInvariant);
        static readonly Regex CmdRx = new Regex(@"^[a-z][a-z0-9-]{0,23}$", RegexOptions.CultureInvariant);
        static readonly Regex SemverRx = new Regex(@"^(0|[1-9][0-9]{0,5})\.(0|[1-9][0-9]{0,5})\.(0|[1-9][0-9]{0,5})(?:-[0-9A-Za-z.-]{1,20})?(?:\+[0-9A-Za-z.-]{1,20})?$", RegexOptions.CultureInvariant);
        static readonly Regex SegmentRx = new Regex(@"^[A-Za-z0-9_-][A-Za-z0-9_. -]*$", RegexOptions.CultureInvariant);
        static readonly Regex DeviceRx = new Regex(@"^(con|prn|aux|nul|com[0-9]|lpt[0-9]|conin\$|conout\$)(\..*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        static readonly string[] ReservedIds = { "default", "builtin", "built-in", "none", "off" };   // words /skin and /packs use

        public static bool IsId(string s) { return s != null && IdRx.IsMatch(s) && Array.IndexOf(ReservedIds, s) < 0; }
        public static bool IsCommandName(string s) { return s != null && CmdRx.IsMatch(s); }
        public static bool IsSemver(string s) { return s != null && SemverRx.IsMatch(s); }

        /// <summary>Major.minor.patch compared as numbers (pre-release and build tags are ignored). Both must be semver.</summary>
        public static int CompareVersions(string a, string b)
        {
            var x = SemverRx.Match(a ?? ""); var y = SemverRx.Match(b ?? "");
            if (!x.Success || !y.Success) throw new ArgumentException("not a version");
            for (int i = 1; i <= 3; i++)
            {
                int c = int.Parse(x.Groups[i].Value, CultureInfo.InvariantCulture).CompareTo(int.Parse(y.Groups[i].Value, CultureInfo.InvariantCulture));
                if (c != 0) return c;
            }
            return 0;
        }

        /// <summary>
        /// A file name from a zip, a folder or a manifest ("faces/happy.png") → a relative Windows path, or null if it could step
        /// outside the pack or mean something special to Windows: absolute or drive paths, "..", "." , empty segments, ":"
        /// (alternate data streams), device names (CON, NUL, COM1 …), trailing dots or spaces (Windows drops them), anything
        /// but ASCII letters, digits, "_", "-", "." and inner spaces, more than MaxDepth levels or MaxPathChars characters.
        /// Backslashes count as separators too, so "..\evil" is caught the same as "../evil".
        /// </summary>
        public static string SafeRelativePath(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > MaxPathChars) return null;
            string n = name.Replace('\\', '/');
            if (n.StartsWith("/")) return null;
            var segs = n.Split('/');
            if (segs.Length > MaxDepth) return null;
            foreach (var s in segs)
            {
                if (s.Length == 0 || s == "." || s == "..") return null;
                if (!SegmentRx.IsMatch(s) || s.EndsWith(".") || s.EndsWith(" ") || DeviceRx.IsMatch(s.Trim())) return null;
            }
            return string.Join("\\", segs);
        }

        /// <summary>full is strictly inside root (both made absolute first). The last check before any file is written or read.</summary>
        public static bool IsInside(string root, string full)
        {
            try
            {
                string r = Path.GetFullPath(root).TrimEnd('\\') + "\\", f = Path.GetFullPath(full);
                return f.Length > r.Length && f.StartsWith(r, StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        static bool Invisible(char c)
        {
            // control characters, and the bidi/zero-width ones that can make text read differently from what it is
            return char.IsControl(c) || (c >= '\u200B' && c <= '\u200F') || (c >= '\u202A' && c <= '\u202E') || (c >= '\u2066' && c <= '\u2069') || c == '\uFEFF';
        }

        /// <summary>One line of display text: control and bidi characters dropped, runs of whitespace (newlines too) become one space.</summary>
        public static string CleanLine(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(Math.Min(s.Length, max + 1));
            bool space = false;
            foreach (char c in s)
            {
                if (c == '\n' || c == '\r' || c == '\t' || c == ' ') { space = sb.Length > 0; continue; }
                if (Invisible(c)) continue;
                if (space) { sb.Append(' '); space = false; }
                sb.Append(c);
                if (sb.Length >= max) break;
            }
            return sb.ToString();
        }

        /// <summary>Multi-line text (a skill reply): keeps newlines, drops other control and bidi characters, caps the length.</summary>
        public static string CleanText(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(Math.Min(s.Length, max));
            foreach (char c in s.Replace("\r\n", "\n"))
            {
                if (c == '\n') sb.Append('\n');
                else if (c == '\t') sb.Append(' ');
                else if (!Invisible(c)) sb.Append(c);
                if (sb.Length >= max) break;
            }
            return sb.ToString();
        }

        internal static bool IsLink(string path)
        {
            try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; } catch { return true; }
        }
    }

    // ====================================================================== what a pack holds
    public sealed class PackCommand
    {
        public string Name, Help;
        public string Reply;                 // a template (PackTemplate), or null for an alias
        public string Alias, AliasArgs;      // a built-in from PackManager.AliasTargets with fixed args
    }

    /// <summary>A skin, ready to draw: its palette (null = the built-in colors) and face sprites. Owns its bitmaps.</summary>
    public sealed class Skin : IDisposable
    {
        public string Id;
        public Palette Palette;
        public readonly Dictionary<string, Bitmap[]> Faces = new Dictionary<string, Bitmap[]>(StringComparer.Ordinal);
        public float Fps = 4;
        public bool PixelArt;

        public void Dispose()
        {
            foreach (var f in Faces.Values) foreach (var b in f) if (b != null) b.Dispose();
            Faces.Clear();
        }
    }

    public sealed class Pack
    {
        public string Id, Folder, Name = "", Version = "", Kind = "", Author = "", Description = "", MinMilo = PackFormat.MiloVersion, Dir, Hash;
        public readonly List<string> Errors = new List<string>();     // any error = the pack is not used at all
        public readonly List<string> Warnings = new List<string>();   // ignored keys, a command another pack already has, …
        public readonly List<PackCommand> Commands = new List<PackCommand>();
        // skin data as declared (Parse); the images are read by Load
        public readonly Dictionary<string, Color> Colors = new Dictionary<string, Color>(StringComparer.Ordinal);
        public readonly Dictionary<string, string[]> FacePaths = new Dictionary<string, string[]>(StringComparer.Ordinal);
        public int Fps = 4;
        public bool PixelArt;
        public Skin Skin;                    // built by Load for a valid skin pack

        public bool Valid { get { return Errors.Count == 0; } }
        public bool IsSkin { get { return Kind == "skin"; } }
        public bool IsSkill { get { return Kind == "skill"; } }
        internal void Error(string e) { if (Errors.Count < PackFormat.MaxErrors) Errors.Add(e); }
        internal void Warn(string w) { if (Warnings.Count < PackFormat.MaxErrors) Warnings.Add(w); }
        public string Title { get { return (Name.Length > 0 ? Name : Id ?? Folder) + (Version.Length > 0 ? " " + Version : ""); } }
    }

    // ====================================================================== reading one pack
    public static class PackLoader
    {
        /// <summary>
        /// Checks a manifest's text. <paramref name="folder"/> is the folder it sits in (its name must equal the id), or null
        /// when installing (the folder is named after the id afterwards). Unknown keys are ignored; wrong types, missing
        /// required keys and anything out of range are errors. Skin images are only named here; Load reads them.
        /// </summary>
        public static Pack Parse(string json, string folder)
        {
            var p = new Pack { Folder = folder, Id = folder };
            object root;
            try
            {
                if (json == null || json.Length > PackFormat.MaxManifestBytes) { p.Error("manifest.json is bigger than " + PackFormat.MaxManifestBytes / 1024 + " KB"); return p; }
                var js = new JavaScriptSerializer { MaxJsonLength = PackFormat.MaxManifestBytes, RecursionLimit = 8 };
                root = js.DeserializeObject(json);
            }
            catch (Exception ex) { p.Error("manifest.json isn't valid JSON (" + PackFormat.CleanLine(ex.Message, 120) + ")"); return p; }
            var m = root as Dictionary<string, object>;
            if (m == null) { p.Error("manifest.json must be one JSON object { … }"); return p; }

            object schema = Get(m, "schema");
            if (schema == null) p.Error("\"schema\" is missing (use 1)");
            else if (!(schema is int) || (int)schema != PackFormat.Schema) p.Error("\"schema\" must be " + PackFormat.Schema + " (this Milo reads schema 1 only)");

            string id = Str(m, "id", 32, true, p);
            if (id != null)
            {
                if (!PackFormat.IsId(id)) p.Error("\"id\" must be a lowercase slug like my-pack (a-z, 0-9, -; 1-32 characters; not default/none/off)");
                else if (folder != null && !string.Equals(folder, id, StringComparison.Ordinal)) p.Error("the folder is \"" + PackFormat.CleanLine(folder, 40) + "\" but \"id\" is \"" + id + "\": they must match");
                else p.Id = id;
            }
            string name = Str(m, "name", 40, true, p);
            if (name != null) { p.Name = PackFormat.CleanLine(name, 40); if (p.Name.Length == 0) p.Error("\"name\" is empty"); }
            string version = Str(m, "version", 40, true, p);
            if (version != null) { if (PackFormat.IsSemver(version)) p.Version = version; else p.Error("\"version\" must be like 1.0.0"); }
            p.Author = PackFormat.CleanLine(Str(m, "author", 60, false, p), 60);
            p.Description = PackFormat.CleanLine(Str(m, "description", 200, false, p), 200);
            string min = Str(m, "minMilo", 40, false, p);
            if (min != null)
            {
                if (!PackFormat.IsSemver(min)) p.Error("\"minMilo\" must be like 1.0.0");
                else if (PackFormat.CompareVersions(min, PackFormat.MiloVersion) > 0) p.Error("needs Milo " + min + " or newer (this is " + PackFormat.MiloVersion + ")");
                else p.MinMilo = min;
            }
            string kind = Str(m, "kind", 10, true, p);
            if (kind != null)
            {
                if (kind == "skin") { p.Kind = kind; ParseSkin(Get(m, "skin"), p); }
                else if (kind == "skill") { p.Kind = kind; ParseSkill(Get(m, "commands"), p); }
                else p.Error("\"kind\" must be \"skin\" or \"skill\"");
            }
            return p;
        }

        static object Get(Dictionary<string, object> m, string key) { object v; return m.TryGetValue(key, out v) ? v : null; }

        static string Str(Dictionary<string, object> m, string key, int max, bool required, Pack p)
        {
            object v = Get(m, key);
            if (v == null) { if (required) p.Error("\"" + key + "\" is missing"); return null; }
            var s = v as string;
            if (s == null) { p.Error("\"" + key + "\" must be text"); return null; }
            if (s.Length > max) { p.Error("\"" + key + "\" is longer than " + max + " characters"); return null; }
            return s;
        }

        static readonly Regex ColorRx = new Regex("^#[0-9a-fA-F]{6}$", RegexOptions.CultureInvariant);

        static void ParseSkin(object o, Pack p)
        {
            var s = o as Dictionary<string, object>;
            if (s == null) { p.Error("a skin needs a \"skin\": { \"palette\": …, \"faces\": … } object"); return; }
            object pal = Get(s, "palette"), faces = Get(s, "faces"), fps = Get(s, "fps"), pixel = Get(s, "pixelArt");
            if (pal != null)
            {
                var pm = pal as Dictionary<string, object>;
                if (pm == null) p.Error("\"palette\" must be an object of \"key\": \"#rrggbb\"");
                else
                    foreach (var kv in pm)
                    {
                        if (Array.IndexOf(Palette.Keys, kv.Key) < 0) { p.Warn("palette key \"" + PackFormat.CleanLine(kv.Key, 24) + "\" isn't one Milo knows (ignored)"); continue; }
                        var c = kv.Value as string;
                        if (c == null || !ColorRx.IsMatch(c)) { p.Error("palette \"" + kv.Key + "\" must be a color like \"#ff8a1f\""); continue; }
                        int rgb = int.Parse(c.Substring(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                        p.Colors[kv.Key] = Color.FromArgb(255, (rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255);
                    }
            }
            if (faces != null)
            {
                var fm = faces as Dictionary<string, object>;
                if (fm == null) p.Error("\"faces\" must be an object of \"face\": \"file.png\" or [\"frame1.png\", …]");
                else
                    foreach (var kv in fm)
                    {
                        if (Array.IndexOf(Renderer.Faces, kv.Key) < 0) { p.Warn("face \"" + PackFormat.CleanLine(kv.Key, 24) + "\" isn't one Milo draws (ignored)"); continue; }
                        object[] list = kv.Value is string ? new object[] { kv.Value } : kv.Value as object[];
                        if (list == null || list.Length == 0 || list.Length > PackFormat.MaxFramesPerFace)
                        { p.Error("face \"" + kv.Key + "\" must be a file name or a list of 1-" + PackFormat.MaxFramesPerFace + " file names"); continue; }
                        var paths = new string[list.Length];
                        for (int i = 0; i < list.Length; i++)
                        {
                            var f = list[i] as string;
                            string rel = f != null && f.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? PackFormat.SafeRelativePath(f) : null;
                            if (rel == null) { p.Error("face \"" + kv.Key + "\": \"" + PackFormat.CleanLine(f ?? "?", 40) + "\" must be a .png path inside the pack (like faces/happy.png)"); paths = null; break; }
                            paths[i] = rel;
                        }
                        if (paths != null) p.FacePaths[kv.Key] = paths;
                    }
            }
            if (fps != null) { if (fps is int && (int)fps >= 1 && (int)fps <= PackFormat.MaxFps) p.Fps = (int)fps; else p.Error("\"fps\" must be a whole number 1-" + PackFormat.MaxFps); }
            if (pixel != null) { if (pixel is bool) p.PixelArt = (bool)pixel; else p.Error("\"pixelArt\" must be true or false"); }
            if (p.Valid && p.Colors.Count == 0 && p.FacePaths.Count == 0) p.Error("the skin changes nothing: give a \"palette\" color or a \"faces\" sprite");
        }

        static void ParseSkill(object o, Pack p)
        {
            var list = o as object[];
            if (list == null || list.Length == 0) { p.Error("a skill needs \"commands\": [ … ] with at least one command"); return; }
            if (list.Length > PackFormat.MaxCommands) { p.Error("at most " + PackFormat.MaxCommands + " commands per pack"); return; }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < list.Length; i++)
            {
                var c = list[i] as Dictionary<string, object>;
                string where = "command " + (i + 1);
                if (c == null) { p.Error(where + " must be an object"); continue; }
                int before = p.Errors.Count;
                string name = Str(c, "name", 24, true, p);
                if (name != null)
                {
                    if (name.StartsWith("/")) name = name.Substring(1);
                    where = "/" + PackFormat.CleanLine(name, 24);
                    if (!PackFormat.IsCommandName(name)) p.Error(where + ": a name is a-z, 0-9 and -, starting with a letter (1-24)");
                    else if (Milo.Commands.IsBuiltIn(name)) p.Error(where + " is one of Milo's own commands: packs can't replace those");
                    else if (!seen.Add(name)) p.Error(where + " is in this pack twice");
                }
                string help = PackFormat.CleanLine(Str(c, "help", 80, false, p), 80);
                string reply = Str(c, "reply", PackFormat.MaxTemplateChars, false, p), alias = Str(c, "alias", 24, false, p), args = Str(c, "args", PackFormat.MaxAliasArgsChars, false, p);
                if (Get(c, "run") != null || Get(c, "exec") != null || Get(c, "script") != null || Get(c, "url") != null || Get(c, "ask") != null)
                    p.Warn(where + ": packs can't run programs, scripts, web requests or AI prompts (ignored)");
                var cmd = new PackCommand { Name = name, Help = help };
                if (reply != null && alias != null) p.Error(where + ": give \"reply\" or \"alias\", not both");
                else if (reply != null)
                {
                    cmd.Reply = PackFormat.CleanText(reply, PackFormat.MaxTemplateChars);
                    string err = PackTemplate.Check(cmd.Reply);
                    if (err != null) p.Error(where + ": " + err);
                    else if (cmd.Reply.Trim().Length == 0) p.Error(where + ": \"reply\" is empty");
                    if (args != null) p.Warn(where + ": \"args\" is only for an alias (ignored)");
                }
                else if (alias != null)
                {
                    string a = alias.StartsWith("/") ? alias.Substring(1) : alias;
                    if (Array.IndexOf(PackManager.AliasTargets, a) < 0)
                        p.Error(where + ": \"alias\" can only be one of /" + string.Join(", /", PackManager.AliasTargets));
                    cmd.Alias = a;
                    cmd.AliasArgs = PackFormat.CleanLine(args, PackFormat.MaxAliasArgsChars);
                }
                else p.Error(where + ": needs a \"reply\" (text) or an \"alias\" (a built-in command)");
                if (p.Errors.Count == before) p.Commands.Add(cmd);
            }
        }

        /// <summary>
        /// One pack folder → a Pack. Never throws: every problem is an error on the pack. A valid skin has its PNGs checked and
        /// decoded; Hash covers the manifest and every image exactly as read (what you enable is what Milo uses).
        /// </summary>
        public static Pack Load(string dir)
        {
            string folder = Path.GetFileName((dir ?? "").TrimEnd('\\'));
            Pack p = null;
            var hashParts = new List<KeyValuePair<string, byte[]>>();
            try
            {
                if (PackFormat.IsLink(dir)) { p = new Pack { Folder = folder, Id = folder }; p.Error("the folder is a link or junction (packs must be real folders)"); }
                else
                {
                    string mf = Path.Combine(dir, "manifest.json");
                    if (!File.Exists(mf)) { p = new Pack { Folder = folder, Id = folder }; p.Error("no manifest.json"); }
                    else if (PackFormat.IsLink(mf)) { p = new Pack { Folder = folder, Id = folder }; p.Error("manifest.json is a link"); }
                    else
                    {
                        byte[] bytes = ReadCapped(mf, PackFormat.MaxManifestBytes);
                        if (bytes == null) { p = new Pack { Folder = folder, Id = folder }; p.Error("manifest.json is bigger than " + PackFormat.MaxManifestBytes / 1024 + " KB"); }
                        else
                        {
                            string text;
                            try { text = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'); }
                            catch (DecoderFallbackException) { text = null; }
                            if (text == null) { p = new Pack { Folder = folder, Id = folder }; p.Error("manifest.json isn't UTF-8 text"); }
                            else
                            {
                                p = Parse(text, folder);
                                hashParts.Add(new KeyValuePair<string, byte[]>("manifest.json", bytes));
                            }
                        }
                    }
                }
                p.Dir = dir;
                if (p.Valid && p.IsSkin) p.Skin = BuildSkin(p, hashParts);
            }
            catch (Exception ex)
            {
                if (p == null) p = new Pack { Folder = folder, Id = folder, Dir = dir };
                p.Error("couldn't be read (" + PackFormat.CleanLine(ex.Message, 120) + ")");
            }
            if (!p.Valid) { if (p.Skin != null) { p.Skin.Dispose(); p.Skin = null; } p.Commands.Clear(); }
            else p.Hash = HashOf(hashParts);
            return p;
        }

        static Skin BuildSkin(Pack p, List<KeyValuePair<string, byte[]>> hashParts)
        {
            var skin = new Skin { Id = p.Id, Fps = p.Fps, PixelArt = p.PixelArt, Palette = p.Colors.Count > 0 ? Palette.With(p.Colors) : null };
            long pixels = 0;
            var decoded = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);   // a file used by two faces is read once
            try
            {
                foreach (var kv in p.FacePaths.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    var frames = new Bitmap[kv.Value.Length];
                    for (int i = 0; i < frames.Length; i++)
                    {
                        string rel = kv.Value[i];
                        Bitmap bmp;
                        if (!decoded.TryGetValue(rel, out bmp))
                        {
                            string err; byte[] bytes;
                            bmp = ReadPng(p.Dir, rel, out bytes, out err);
                            if (bmp == null) { p.Error("face \"" + kv.Key + "\": " + rel.Replace('\\', '/') + " " + err); return Fail(skin, decoded); }
                            decoded[rel] = bmp;
                            hashParts.Add(new KeyValuePair<string, byte[]>(rel.ToLowerInvariant(), bytes));
                            pixels += (long)bmp.Width * bmp.Height;
                            if (pixels > PackFormat.MaxSkinPixels) { p.Error("the sprites add up to more than " + PackFormat.MaxSkinPixels + " pixels"); return Fail(skin, decoded); }
                        }
                        frames[i] = bmp;
                    }
                    skin.Faces[kv.Key] = frames;
                }
            }
            catch { Fail(skin, decoded); throw; }
            return skin;
        }

        static Skin Fail(Skin s, Dictionary<string, Bitmap> decoded)
        {
            foreach (var b in decoded.Values) b.Dispose();
            s.Faces.Clear();
            return null;
        }

        static readonly byte[] PngSig = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

        /// <summary>
        /// A small PNG inside the pack → a 32-bit bitmap of its own (no file or stream kept open). The signature and the IHDR
        /// size are checked from the raw bytes BEFORE GDI+ decodes anything, then the decoded size must match the header.
        /// </summary>
        public static Bitmap ReadPng(string packDir, string rel, out byte[] bytes, out string err)
        {
            bytes = null; err = null;
            string full = Path.Combine(packDir, rel);
            if (!PackFormat.IsInside(packDir, full)) { err = "is outside the pack"; return null; }
            if (!File.Exists(full)) { err = "is missing"; return null; }
            for (string d = full; PackFormat.IsInside(packDir, d); d = Path.GetDirectoryName(d))
                if (PackFormat.IsLink(d)) { err = "is behind a link or junction"; return null; }
            bytes = ReadCapped(full, PackFormat.MaxImageBytes);
            if (bytes == null) { err = "is bigger than " + PackFormat.MaxImageBytes / 1024 + " KB"; return null; }
            if (bytes.Length < 33) { err = "isn't a PNG"; return null; }
            for (int i = 0; i < 8; i++) if (bytes[i] != PngSig[i]) { err = "isn't a PNG"; return null; }
            if (bytes[12] != 'I' || bytes[13] != 'H' || bytes[14] != 'D' || bytes[15] != 'R') { err = "isn't a PNG"; return null; }
            long w = BigEndian(bytes, 16), h = BigEndian(bytes, 20);
            if (w < 1 || h < 1 || w > PackFormat.MaxImageSide || h > PackFormat.MaxImageSide)
            { err = "is " + w + "×" + h + " (sprites are 1-" + PackFormat.MaxImageSide + " px a side)"; return null; }
            try
            {
                using (var ms = new MemoryStream(bytes, false))
                using (var img = Image.FromStream(ms, false, true))
                {
                    if (!img.RawFormat.Equals(ImageFormat.Png)) { err = "isn't a PNG"; return null; }
                    if (img.Width != w || img.Height != h) { err = "has a size that doesn't match its header"; return null; }
                    var bmp = new Bitmap((int)w, (int)h, PixelFormat.Format32bppPArgb);
                    using (var g = Graphics.FromImage(bmp)) g.DrawImage(img, new Rectangle(0, 0, (int)w, (int)h));
                    return bmp;
                }
            }
            catch (Exception) { err = "couldn't be decoded"; return null; }
        }

        static long BigEndian(byte[] b, int o) { return ((long)b[o] << 24) | ((long)b[o + 1] << 16) | ((long)b[o + 2] << 8) | b[o + 3]; }

        /// <summary>The whole file, or null if it's bigger than max (checked before and after reading: it may change meanwhile).</summary>
        internal static byte[] ReadCapped(string path, int max)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (fs.Length > max) return null;
                var buf = new byte[max + 1];
                int n = 0, r;
                while (n < buf.Length && (r = fs.Read(buf, n, buf.Length - n)) > 0) n += r;
                if (n > max) return null;
                var outb = new byte[n]; Buffer.BlockCopy(buf, 0, outb, 0, n);
                return outb;
            }
        }

        static string HashOf(List<KeyValuePair<string, byte[]>> parts)
        {
            using (var sha = SHA256.Create())
            {
                foreach (var kv in parts.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    var name = Encoding.UTF8.GetBytes(kv.Key + "\0" + kv.Value.Length + "\0");
                    sha.TransformBlock(name, 0, name.Length, null, 0);
                    sha.TransformBlock(kv.Value, 0, kv.Value.Length, null, 0);
                }
                sha.TransformFinalBlock(new byte[0], 0, 0);
                return string.Concat(sha.Hash.Take(8).Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
            }
        }
    }

    // ====================================================================== skill reply templates
    public static class PackTemplate
    {
        public static readonly string[] Placeholders = { "date", "time", "day", "name", "args" };

        /// <summary>null when the template is fine, else what's wrong (an unknown {placeholder}, a lone { or }).</summary>
        public static string Check(string template) { string err; Walk(template, null, out err); return err; }

        /// <summary>
        /// Fills the placeholders in ONE pass: a value is copied in as-is and never scanned again, so {args} typed as
        /// "{name}" stays "{name}". {{ and }} are literal braces. The result is plain text for the bar, capped at MaxReplyChars.
        /// </summary>
        public static string Render(string template, IDictionary<string, string> values)
        {
            string err;
            string r = Walk(template, values, out err);
            return err != null ? "" : r;
        }

        static string Walk(string t, IDictionary<string, string> values, out string err)
        {
            err = null;
            t = t ?? "";
            var sb = new StringBuilder();
            int i = 0;
            while (i < t.Length)
            {
                char c = t[i];
                if (c == '{')
                {
                    if (i + 1 < t.Length && t[i + 1] == '{') { sb.Append('{'); i += 2; continue; }
                    int end = t.IndexOf('}', i + 1);
                    if (end < 0) { err = "a { with no } (write {{ for a brace)"; return null; }
                    string key = t.Substring(i + 1, end - i - 1);
                    if (Array.IndexOf(Placeholders, key) < 0) { err = "{" + PackFormat.CleanLine(key, 20) + "} isn't a placeholder (use {" + string.Join("}, {", Placeholders) + "}; {{ for a brace)"; return null; }
                    string v;
                    if (values != null && values.TryGetValue(key, out v)) sb.Append(v);
                    i = end + 1;
                    continue;
                }
                if (c == '}')
                {
                    if (i + 1 < t.Length && t[i + 1] == '}') { sb.Append('}'); i += 2; continue; }
                    err = "a } with no { (write }} for a brace)"; return null;
                }
                sb.Append(c); i++;
                if (sb.Length > PackFormat.MaxReplyChars) break;
            }
            return sb.Length > PackFormat.MaxReplyChars ? sb.ToString(0, PackFormat.MaxReplyChars) + "…" : sb.ToString();
        }

        /// <summary>The values for a reply: local date/time from the context, your name from settings, what you typed after the command.</summary>
        public static Dictionary<string, string> Values(DateTime nowLocal, string name, string args)
        {
            string n = PackFormat.CleanLine(name, 40);
            return new Dictionary<string, string>(StringComparer.Ordinal)
            {
                { "date", nowLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) },
                { "time", nowLocal.ToString("HH:mm", CultureInfo.InvariantCulture) },
                { "day", nowLocal.ToString("dddd", CultureInfo.InvariantCulture) },
                { "name", n.Length > 0 ? n : "friend" },
                { "args", PackFormat.CleanLine(args, PackFormat.MaxArgsChars) }
            };
        }
    }

    // ====================================================================== zips, read carefully
    public static class PackZip
    {
        sealed class Entry { public string Rel; public int Method, Flags; public uint Crc; public long Comp, Size, Local; }

        /// <summary>
        /// Extracts a pack zip into <paramref name="dest"/> (an empty folder Milo just made). null = done, else why not.
        /// Pass 1 checks the whole central directory before anything is written: at most MaxEntries files, MaxFileBytes each and
        /// MaxTotalBytes in all (as declared), safe names only (PackFormat.SafeRelativePath: no zip-slip), no duplicates (case
        /// ignored, as Windows does), no encryption, no zip64, no symlinks, only stored or deflated data. Pass 2 inflates each file
        /// with a hard cap at its declared size (a zip bomb that lies about its size is stopped there), checks the CRC and
        /// writes with CreateNew under a final "is it inside dest" check. On an error the caller deletes dest.
        /// </summary>
        public static string Extract(string zipPath, string dest)
        {
            byte[] z;
            try
            {
                if (new FileInfo(zipPath).Length > PackFormat.MaxZipBytes) return "the zip is bigger than " + (PackFormat.MaxZipBytes >> 20) + " MB";
                z = PackLoader.ReadCapped(zipPath, PackFormat.MaxZipBytes);
                if (z == null) return "the zip is bigger than " + (PackFormat.MaxZipBytes >> 20) + " MB";
            }
            catch (Exception ex) { return "couldn't read the zip (" + PackFormat.CleanLine(ex.Message, 100) + ")"; }

            // end of central directory: the last 22+ bytes (a comment of up to 64 KB may follow it)
            int eocd = -1;
            for (int i = z.Length - 22; i >= 0 && i >= z.Length - 22 - 65535; i--)
                if (U32(z, i) == 0x06054b50) { eocd = i; break; }
            if (eocd < 0) return "that isn't a zip file";
            int disk = U16(z, eocd + 4), cdDisk = U16(z, eocd + 6), onDisk = U16(z, eocd + 8), total = U16(z, eocd + 10);
            long cdSize = U32(z, eocd + 12), cdOff = U32(z, eocd + 16);
            if (total == 0xFFFF || cdSize == 0xFFFFFFFF || cdOff == 0xFFFFFFFF) return "zip64 files aren't supported";
            if (disk != 0 || cdDisk != 0 || onDisk != total) return "split zips aren't supported";
            if (total > PackFormat.MaxEntries) return "the zip has more than " + PackFormat.MaxEntries + " entries";
            if (cdOff + cdSize > eocd) return "the zip is damaged";

            var entries = new List<Entry>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long sum = 0;
            int pos = (int)cdOff;
            for (int k = 0; k < total; k++)
            {
                if (pos + 46 > eocd || U32(z, pos) != 0x02014b50) return "the zip is damaged";
                int made = U16(z, pos + 4) >> 8, flags = U16(z, pos + 8), method = U16(z, pos + 10);
                uint crc = U32(z, pos + 16); long comp = U32(z, pos + 20), size = U32(z, pos + 24);
                int nl = U16(z, pos + 28), xl = U16(z, pos + 30), cl = U16(z, pos + 32);
                uint ext = U32(z, pos + 38); long local = U32(z, pos + 42);
                if (pos + 46 + nl + xl + cl > eocd) return "the zip is damaged";
                var raw = new char[nl];
                for (int i = 0; i < nl; i++)
                {
                    byte b = z[pos + 46 + i];
                    if (b < 0x20 || b > 0x7E) return "a file name in the zip isn't plain ASCII";
                    raw[i] = (char)b;
                }
                string name = new string(raw);
                pos += 46 + nl + xl + cl;

                if ((flags & 0x41) != 0) return "encrypted zips aren't supported";
                if (comp == 0xFFFFFFFF || size == 0xFFFFFFFF || local == 0xFFFFFFFF) return "zip64 files aren't supported";
                if (made == 3 && ((ext >> 16) & 0xF000) == 0xA000) return "the zip contains a symbolic link (" + PackFormat.CleanLine(name, 40) + ")";
                bool isDir = name.EndsWith("/") || name.EndsWith("\\");
                string rel = PackFormat.SafeRelativePath(isDir ? name.TrimEnd('/', '\\') : name);
                if (rel == null) return "unsafe path in the zip: \"" + PackFormat.CleanLine(name, 60) + "\" (no .., drive letters, absolute paths or odd names)";
                if (isDir) { if (size != 0) return "the zip is damaged"; continue; }
                if (!names.Add(rel)) return "the zip has \"" + PackFormat.CleanLine(name, 60) + "\" twice";
                if (method != 0 && method != 8) return "the zip uses a compression Milo doesn't read (only stored or deflate)";
                if (size > PackFormat.MaxFileBytes) return "\"" + PackFormat.CleanLine(name, 60) + "\" is bigger than " + (PackFormat.MaxFileBytes >> 20) + " MB";
                sum += size;
                if (sum > PackFormat.MaxTotalBytes) return "the zip unpacks to more than " + (PackFormat.MaxTotalBytes >> 20) + " MB";
                if (method == 0 && comp != size) return "the zip is damaged";
                entries.Add(new Entry { Rel = rel, Method = method, Flags = flags, Crc = crc, Comp = comp, Size = size, Local = local });
            }
            if (entries.Count == 0) return "the zip is empty";
            // a folder named like a file elsewhere ("a" and "a/b.png") can't both exist
            foreach (var e in entries)
                for (string d = Path.GetDirectoryName(e.Rel); !string.IsNullOrEmpty(d); d = Path.GetDirectoryName(d))
                    if (names.Contains(d)) return "the zip has \"" + d.Replace('\\', '/') + "\" as both a file and a folder";

            string destFull = Path.GetFullPath(dest);
            foreach (var e in entries)
            {
                if (e.Local + 30 > cdOff || U32(z, (int)e.Local) != 0x04034b50) return "the zip is damaged";
                long data = e.Local + 30 + U16(z, (int)e.Local + 26) + U16(z, (int)e.Local + 28);
                if (data + e.Comp > cdOff) return "the zip is damaged";
                byte[] bytes = new byte[e.Size];
                if (e.Method == 0) Buffer.BlockCopy(z, (int)data, bytes, 0, (int)e.Size);
                else
                {
                    try
                    {
                        using (var ms = new MemoryStream(z, (int)data, (int)e.Comp, false))
                        using (var inf = new DeflateStream(ms, CompressionMode.Decompress))
                        {
                            int n = 0, r;
                            while (n < bytes.Length && (r = inf.Read(bytes, n, bytes.Length - n)) > 0) n += r;
                            if (n != bytes.Length || inf.Read(new byte[1], 0, 1) > 0) return "\"" + e.Rel.Replace('\\', '/') + "\" isn't the size the zip says";
                        }
                    }
                    catch (InvalidDataException) { return "the zip is damaged"; }
                }
                if (Crc32(bytes, 0, bytes.Length) != e.Crc) return "\"" + e.Rel.Replace('\\', '/') + "\" is damaged (CRC)";
                string full = Path.Combine(destFull, e.Rel);
                if (!PackFormat.IsInside(destFull, full)) return "unsafe path in the zip";
                Directory.CreateDirectory(Path.GetDirectoryName(full));
                using (var fs = new FileStream(full, FileMode.CreateNew, FileAccess.Write)) fs.Write(bytes, 0, bytes.Length);
            }
            return null;
        }

        static int U16(byte[] b, int o) { return b[o] | (b[o + 1] << 8); }
        static uint U32(byte[] b, int o) { return (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24)); }

        static uint[] crcTable;
        public static uint Crc32(byte[] b, int off, int len)
        {
            var t = crcTable;
            if (t == null)
            {
                t = new uint[256];
                for (uint n = 0; n < 256; n++) { uint c = n; for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1; t[n] = c; }
                crcTable = t;
            }
            uint crc = 0xFFFFFFFF;
            for (int i = off; i < off + len; i++) crc = t[(crc ^ b[i]) & 0xFF] ^ (crc >> 8);
            return crc ^ 0xFFFFFFFF;
        }
    }

    // ====================================================================== the installed packs
    /// <summary>
    /// The packs in one folder (normally %APPDATA%\Milo\packs), what's enabled (Settings.EnabledPacks as "id@hash") and the active
    /// skin (Settings.Skin). UI-thread only in Milo: the bar's commands and the frame timer both run there, so a reload never
    /// disposes a sprite mid-draw.
    /// </summary>
    public sealed class PackManager
    {
        /// <summary>
        /// The built-ins a skill command may alias: read-only or easy to undo, no AI, nothing deleted, nothing opened to the network.
        /// Not /skin (naming a skin enables it, so a skill pack could switch on a skin you never chose), /packs, /private, /forget,
        /// /memory, /pocket or /recap.
        /// </summary>
        public static readonly string[] AliasTargets = { "resume", "shift", "meeting", "focus", "help" };

        public static string DefaultRoot { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Milo", "packs"); } }

        readonly string root;
        readonly Settings S;
        List<Pack> packs = new List<Pack>();
        readonly Dictionary<string, KeyValuePair<Pack, PackCommand>> commands = new Dictionary<string, KeyValuePair<Pack, PackCommand>>(StringComparer.Ordinal);
        string note = "";

        public PackManager(string root, Settings settings) { this.root = root; S = settings ?? new Settings(); }

        public string Root { get { return root; } }
        public IList<Pack> Packs { get { return packs.AsReadOnly(); } }
        public Skin ActiveSkin { get; private set; }

        public Pack Find(string id) { return packs.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal) || string.Equals(p.Folder, id, StringComparison.Ordinal)); }

        /// <summary>Reads every pack folder again (folders starting with "." are Milo's own scratch space). Never throws.</summary>
        public void Reload()
        {
            var old = packs;
            var fresh = new List<Pack>();
            note = "";
            try
            {
                if (Directory.Exists(root))
                {
                    var dirs = Directory.GetDirectories(root).Where(d => !Path.GetFileName(d).StartsWith(".")).OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToList();
                    if (dirs.Count > PackFormat.MaxPacks) note = "Only the first " + PackFormat.MaxPacks + " pack folders are read (there are " + dirs.Count + ").";
                    foreach (var d in dirs.Take(PackFormat.MaxPacks)) fresh.Add(PackLoader.Load(d));
                }
            }
            catch (Exception ex) { note = "Couldn't list " + root + " (" + PackFormat.CleanLine(ex.Message, 100) + ")."; }
            packs = fresh;
            Rebuild();
            foreach (var p in old) if (p.Skin != null) p.Skin.Dispose();   // after the swap: nothing draws the old ones any more
        }

        string Entry(Pack p) { return p.Id + "@" + p.Hash; }

        /// <summary>Enabled = you enabled exactly this content (same id, same hash). A pack changed on disk since then is off.</summary>
        public bool IsEnabled(Pack p) { return p != null && p.Valid && S.EnabledPacks != null && S.EnabledPacks.Contains(Entry(p)); }

        bool WasEnabled(Pack p) { return p != null && S.EnabledPacks != null && S.EnabledPacks.Any(e => e.StartsWith(p.Id + "@", StringComparison.Ordinal)); }

        /// <summary>The command table and the active skin from the packs and settings. First pack (by id) to claim a name keeps it.</summary>
        void Rebuild()
        {
            commands.Clear();
            foreach (var p in packs) p.Warnings.RemoveAll(w => w.StartsWith("skipped /", StringComparison.Ordinal));
            foreach (var p in packs.Where(x => x.IsSkill && IsEnabled(x)).OrderBy(x => x.Id, StringComparer.Ordinal))
                foreach (var c in p.Commands)
                {
                    KeyValuePair<Pack, PackCommand> had;
                    if (Commands.IsBuiltIn(c.Name)) p.Warn("skipped /" + c.Name + ": Milo has that command");   // belt and braces: Parse refuses these
                    else if (commands.TryGetValue(c.Name, out had)) p.Warn("skipped /" + c.Name + ": pack " + had.Key.Id + " already has it");
                    else commands[c.Name] = new KeyValuePair<Pack, PackCommand>(p, c);
                }
            var sp = string.IsNullOrEmpty(S.Skin) ? null : Find(S.Skin);
            ActiveSkin = sp != null && sp.IsSkin && IsEnabled(sp) ? sp.Skin : null;
        }

        /// <summary>A built-in check that never consults packs is Commands.Run's job; this only answers names packs own.</summary>
        public bool TryRun(string name, string args, CommandContext ctx, out string reply)
        {
            reply = null;
            KeyValuePair<Pack, PackCommand> hit;
            if (string.IsNullOrEmpty(name) || Commands.IsBuiltIn(name) || !commands.TryGetValue(name, out hit)) return false;
            var c = hit.Value;
            if (c.Reply != null)
            {
                var now = ctx != null && ctx.NowLocal != default(DateTime) ? ctx.NowLocal : DateTime.Now;
                reply = PackTemplate.Render(c.Reply, PackTemplate.Values(now, ctx != null && ctx.Settings != null ? ctx.Settings.Name : S.Name, args));
                return true;
            }
            // an alias: a fixed built-in line. Whatever you typed after the pack's command is not passed on (fixed args only).
            reply = Commands.Run("/" + c.Alias + (string.IsNullOrEmpty(c.AliasArgs) ? "" : " " + c.AliasArgs), ctx);
            return true;
        }

        public IEnumerable<string> HelpLines()
        {
            foreach (var kv in commands.OrderBy(k => k.Key, StringComparer.Ordinal))
                yield return "/" + kv.Key + " — " + (kv.Value.Value.Help.Length > 0 ? kv.Value.Value.Help : kv.Value.Value.Reply != null ? "a reply" : "runs /" + kv.Value.Value.Alias) + " (pack " + kv.Value.Key.Id + ")";
        }

        // ------------------------------------------------------------------ /packs
        public const string PacksUsage = "/packs [list] | reload | enable <id> | disable <id> | install <folder or .zip on this PC>";

        public string PacksCommand(string args, Action save)
        {
            string a = (args ?? "").Trim(), verb = a, rest = "";
            int sp = a.IndexOf(' ');
            if (sp > 0) { verb = a.Substring(0, sp); rest = a.Substring(sp + 1).Trim(); }
            verb = verb.ToLowerInvariant();
            switch (verb)
            {
                case "": case "list": return ListText();
                case "reload":
                    Reload();
                    int bad = packs.Count(p => !p.Valid);
                    return "Reloaded " + packs.Count + (packs.Count == 1 ? " pack" : " packs") + (bad > 0 ? " (" + bad + " with problems: /packs list)" : "") + "." + (note.Length > 0 ? " " + note : "");
                case "enable": return Enable(rest, save);
                case "disable": return Disable(rest, save);
                case "install": return Install(rest, save);
                default: return "Try " + PacksUsage;
            }
        }

        string ListText()
        {
            var sb = new StringBuilder();
            if (packs.Count == 0) sb.Append("No packs yet. Put pack folders in ").Append(root).Append(" (or /packs install <folder or .zip>), then /packs reload.");
            else sb.Append("Packs in ").Append(root).Append(':');
            foreach (var p in packs)
            {
                sb.Append('\n').Append(p.Valid ? (IsEnabled(p) ? "● " : "○ ") : "✗ ").Append(p.Id ?? p.Folder);
                if (p.Valid)
                {
                    sb.Append(" — ").Append(p.Title).Append(", ").Append(p.Kind);
                    if (p.Author.Length > 0) sb.Append(" by ").Append(p.Author);
                    sb.Append(IsEnabled(p) ? " (enabled)" : WasEnabled(p) ? " (changed since you enabled it: /packs enable " + p.Id + " again)" : " (disabled)");
                    if (p.IsSkill) sb.Append(": ").Append(string.Join(" ", p.Commands.Select(c => "/" + c.Name).ToArray()));
                    if (p.IsSkin) sb.Append(S.Skin == p.Id && ActiveSkin != null ? ": wearing it" : ": /skin use " + p.Id);
                    if (p.Description.Length > 0) sb.Append("\n   ").Append(p.Description);
                }
                else sb.Append(" — not loaded: ").Append(string.Join("; ", p.Errors.ToArray()));
                foreach (var w in p.Warnings) sb.Append("\n   note: ").Append(w);
            }
            if (note.Length > 0) sb.Append('\n').Append(note);
            if (packs.Count > 0) sb.Append("\nPacks are data only (no programs, no web, no AI) and start disabled: /packs enable <id>.");
            return sb.ToString();
        }

        string Enable(string id, Action save)
        {
            id = id.Trim();
            if (id.Length == 0) return "Enable which pack? /packs enable <id> (see /packs list).";
            var p = Find(id);
            if (p == null) return "No pack \"" + PackFormat.CleanLine(id, 40) + "\". /packs list shows what's installed (/packs reload after adding a folder).";
            if (!p.Valid) return "Can't enable " + p.Id + ": " + string.Join("; ", p.Errors.ToArray());
            if (IsEnabled(p)) return p.Title + " is already enabled.";
            S.EnabledPacks = (S.EnabledPacks ?? new string[0]).Where(e => !e.StartsWith(p.Id + "@", StringComparison.Ordinal)).Concat(new[] { Entry(p) }).ToArray();
            if (save != null) save();
            Rebuild();
            if (p.IsSkin) return "Enabled " + p.Title + ". /skin use " + p.Id + " to wear it.";
            var mine = commands.Where(kv => kv.Value.Key == p).Select(kv => "/" + kv.Key).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            var skipped = p.Warnings.Where(w => w.StartsWith("skipped /", StringComparison.Ordinal)).ToArray();
            return "Enabled " + p.Title + (mine.Length > 0 ? ": " + string.Join(" ", mine) : ": no commands") + "." + (skipped.Length > 0 ? " " + string.Join("; ", skipped) + "." : "");
        }

        string Disable(string id, Action save)
        {
            id = id.Trim();
            if (id.Length == 0) return "Disable which pack? /packs disable <id>.";
            var p = Find(id);
            string key = p != null && p.Id != null ? p.Id : id;
            var before = S.EnabledPacks ?? new string[0];
            S.EnabledPacks = before.Where(e => !e.StartsWith(key + "@", StringComparison.Ordinal)).ToArray();
            bool wasSkin = S.Skin == key;
            if (wasSkin) S.Skin = "";
            bool changed = S.EnabledPacks.Length != before.Length || wasSkin;
            if (changed && save != null) save();
            Rebuild();
            if (!changed) return p == null ? "No pack \"" + PackFormat.CleanLine(id, 40) + "\" is enabled." : (p.Title + " is already disabled.");
            return "Disabled " + (p != null ? p.Title : key) + "." + (wasSkin ? " Milo is back to his own look." : "");
        }

        // ------------------------------------------------------------------ /packs install
        /// <summary>
        /// Copies a pack folder, or extracts a pack .zip, from this PC into packs\&lt;id&gt;\. Local paths only (no URLs, no
        /// \\server shares, no network drives). Staged in packs\.staging-…\ first and checked there; only a pack that loads
        /// cleanly is moved into place. An installed id is never overwritten. The new pack starts disabled.
        /// </summary>
        public string Install(string rawPath, Action save)
        {
            string path = Environment.ExpandEnvironmentVariables((rawPath ?? "").Trim().Trim('"'));
            if (path.Length == 0) return "Install from where? /packs install C:\\path\\to\\pack-folder or C:\\path\\to\\pack.zip";
            if (path.Contains("://") || path.StartsWith(@"\\") || path.StartsWith("//"))
                return "Packs install from this PC only: a folder or .zip path like C:\\Users\\you\\Downloads\\pack.zip (no web addresses or network shares).";
            if (path.Length < 3 || !char.IsLetter(path[0]) || path[1] != ':' || (path[2] != '\\' && path[2] != '/'))
                return "Give the full path, like C:\\Users\\you\\Downloads\\pack.zip.";
            string full;
            try
            {
                full = Path.GetFullPath(path);
                if (new DriveInfo(full.Substring(0, 1)).DriveType == DriveType.Network) return "That's a network drive: copy the pack to this PC first.";
            }
            catch (Exception ex) { return "That path doesn't work (" + PackFormat.CleanLine(ex.Message, 100) + ")."; }
            bool isZip = File.Exists(full), isDir = Directory.Exists(full);
            if (isZip && !full.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return "Give a pack folder or a .zip file.";
            if (!isZip && !isDir) return "Nothing at " + full + ".";
            if (isDir && string.Equals(Path.GetPathRoot(full).TrimEnd('\\'), full.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return "Give the pack's own folder, not a whole drive.";
            if (PackFormat.IsInside(root, full) || string.Equals(full.TrimEnd('\\'), Path.GetFullPath(root).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                return "That's already in Milo's packs folder: /packs reload picks it up.";

            string staging = Path.Combine(root, ".staging-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(staging);
                string err = isZip ? PackZip.Extract(full, staging) : CopyFolder(full, staging);
                if (err != null) return "Not installed: " + err + ".";
                string packRoot = File.Exists(Path.Combine(staging, "manifest.json")) ? staging : null;
                if (packRoot == null)
                {
                    var subs = Directory.GetDirectories(staging);
                    if (subs.Length == 1 && Directory.GetFiles(staging).Length == 0 && File.Exists(Path.Combine(subs[0], "manifest.json"))) packRoot = subs[0];
                }
                if (packRoot == null) return "Not installed: no manifest.json at the top (or in a single folder inside).";
                var bytes = PackLoader.ReadCapped(Path.Combine(packRoot, "manifest.json"), PackFormat.MaxManifestBytes);
                var probe = PackLoader.Parse(bytes == null ? null : Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF'), null);
                if (!probe.Valid || probe.Id == null) return "Not installed: " + string.Join("; ", probe.Errors.ToArray()) + ".";
                string target = Path.Combine(root, probe.Id);
                if (Directory.Exists(target) || File.Exists(target))
                    return "Not installed: " + probe.Id + " is already installed. To replace it, delete " + target + " first, then install again.";
                Directory.Move(packRoot, target);
                var loaded = PackLoader.Load(target);
                if (!loaded.Valid)
                {
                    try { Directory.Delete(target, true); } catch { }   // the folder Milo just made: all or nothing
                    return "Not installed: " + string.Join("; ", loaded.Errors.ToArray()) + ".";
                }
                if (loaded.Skin != null) loaded.Skin.Dispose();
                // a fresh install is never enabled by an old entry for the same id
                S.EnabledPacks = (S.EnabledPacks ?? new string[0]).Where(e => !e.StartsWith(probe.Id + "@", StringComparison.Ordinal)).ToArray();
                if (S.Skin == probe.Id) S.Skin = "";
                if (save != null) save();
                Reload();
                return "Installed " + loaded.Title + " (" + loaded.Kind + ") — disabled for now. /packs list shows what it adds; /packs enable " + loaded.Id + " turns it on.";
            }
            catch (Exception ex) { return "Not installed: " + PackFormat.CleanLine(ex.Message, 120) + "."; }
            finally { try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { } }
        }

        /// <summary>A folder → dest with the zip's limits: safe names, MaxDepth, MaxEntries files, sizes; links or junctions refuse it.</summary>
        static string CopyFolder(string src, string dest)
        {
            string srcFull = Path.GetFullPath(src).TrimEnd('\\');
            if (PackFormat.IsLink(srcFull)) return "the folder is a link or junction";
            int files = 0; long sum = 0;
            var todo = new Stack<string>(); todo.Push(srcFull);
            while (todo.Count > 0)
            {
                string dir = todo.Pop();
                foreach (var entry in Directory.GetFileSystemEntries(dir))
                {
                    string rel = entry.Substring(srcFull.Length + 1);
                    if (PackFormat.IsLink(entry)) return "\"" + PackFormat.CleanLine(rel, 60) + "\" is a link, a junction or an online-only file (OneDrive: make the folder available offline first)";
                    if (PackFormat.SafeRelativePath(rel) == null) return "unsafe or too deep name: \"" + PackFormat.CleanLine(rel, 60) + "\"";
                    string to = Path.Combine(dest, rel);
                    if (!PackFormat.IsInside(dest, to)) return "unsafe name: \"" + PackFormat.CleanLine(rel, 60) + "\"";
                    if (Directory.Exists(entry)) { Directory.CreateDirectory(to); todo.Push(entry); continue; }
                    if (++files > PackFormat.MaxEntries) return "more than " + PackFormat.MaxEntries + " files";
                    var bytes = PackLoader.ReadCapped(entry, PackFormat.MaxFileBytes);
                    if (bytes == null) return "\"" + PackFormat.CleanLine(rel, 60) + "\" is bigger than " + (PackFormat.MaxFileBytes >> 20) + " MB";
                    sum += bytes.Length;
                    if (sum > PackFormat.MaxTotalBytes) return "more than " + (PackFormat.MaxTotalBytes >> 20) + " MB in all";
                    using (var fs = new FileStream(to, FileMode.CreateNew, FileAccess.Write)) fs.Write(bytes, 0, bytes.Length);   // bytes only: no streams, no attributes
                }
            }
            return files == 0 ? "the folder is empty" : null;
        }

        // ------------------------------------------------------------------ /skin
        public const string SkinUsage = "/skin [list] | use <id> | default";

        public string SkinCommand(string args, Action save)
        {
            string a = (args ?? "").Trim(), lower = a.ToLowerInvariant();
            if (lower == "" || lower == "list")
            {
                var skins = packs.Where(p => p.IsSkin || (!p.Valid && p.Kind == "skin")).ToList();
                var sb = new StringBuilder("Skins:");
                sb.Append("\n").Append(ActiveSkin == null ? "● " : "○ ").Append("default — Milo's own look");
                if (!string.IsNullOrEmpty(S.Skin) && ActiveSkin == null) sb.Append(" (").Append(S.Skin).Append(" is picked but can't be used: /packs list)");
                foreach (var p in skins)
                    sb.Append("\n").Append(ActiveSkin != null && p.Skin == ActiveSkin ? "● " : "○ ").Append(p.Id).Append(" — ")
                      .Append(p.Valid ? p.Title + (IsEnabled(p) ? "" : " (disabled)") : "not loaded: " + string.Join("; ", p.Errors.ToArray()));
                if (skins.Count == 0) sb.Append("\nNo skin packs installed (/packs shows how to add one).");
                return sb.ToString();
            }
            if (lower == "default" || lower == "off" || lower == "use default" || lower == "none")
            {
                bool was = !string.IsNullOrEmpty(S.Skin);
                S.Skin = ""; if (was && save != null) save();
                Rebuild();
                return "Milo is wearing his own look.";
            }
            if (lower.StartsWith("use "))
            {
                string id = a.Substring(4).Trim();
                var p = Find(id);
                if (p == null || (p.Valid && !p.IsSkin)) return "No skin \"" + PackFormat.CleanLine(id, 40) + "\". /skin list shows them.";
                if (!p.Valid) return "Can't use " + p.Id + ": " + string.Join("; ", p.Errors.ToArray()) + ". Milo keeps his current look.";
                // naming a skin is the consent for it: enable it (with its hash) if it isn't yet
                if (!IsEnabled(p)) S.EnabledPacks = (S.EnabledPacks ?? new string[0]).Where(e => !e.StartsWith(p.Id + "@", StringComparison.Ordinal)).Concat(new[] { Entry(p) }).ToArray();
                S.Skin = p.Id;
                if (save != null) save();
                Rebuild();
                return "Wearing " + p.Title + ". /skin default goes back.";
            }
            return "Try " + SkinUsage;
        }
    }
}
