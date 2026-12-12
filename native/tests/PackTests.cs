// PackTests.cs — skins and skill packs (Packs.cs): manifest validation, safe paths, zip-slip and the zip/folder limits, local-only
// install (disabled by default), skin palettes and sprites in the renderer with fallback on any error, skill templates and
// escaping, never shadowing a built-in, enable/disable (and "changed on disk = off again"), and that Terminal Milo and Pocket
// Milo can't reach pack commands. Every pack lives in a temp folder; %APPDATA%\Milo\packs and settings.json are never touched.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace Milo.Tests
{
    static class PackTests
    {
        static string TempDir() { string d = Path.Combine(Path.GetTempPath(), "milo-packs-test-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }
        static void Delete(string dir) { try { Directory.Delete(dir, true); } catch { } }

        static string WritePack(string root, string folder, string json, params KeyValuePair<string, byte[]>[] files)
        {
            string d = Path.Combine(root, folder);
            Directory.CreateDirectory(d);
            File.WriteAllText(Path.Combine(d, "manifest.json"), json, new UTF8Encoding(false));
            foreach (var f in files)
            {
                string p = Path.Combine(d, f.Key);
                Directory.CreateDirectory(Path.GetDirectoryName(p));
                File.WriteAllBytes(p, f.Value);
            }
            return d;
        }

        static KeyValuePair<string, byte[]> F(string name, byte[] data) { return new KeyValuePair<string, byte[]>(name, data); }

        static byte[] Png(int w, int h, Color c)
        {
            using (var b = new Bitmap(w, h))
            {
                using (var g = Graphics.FromImage(b)) g.Clear(c);
                using (var ms = new MemoryStream()) { b.Save(ms, ImageFormat.Png); return ms.ToArray(); }
            }
        }

        static string SkinJson(string id, string skin) { return "{\"schema\":1,\"id\":\"" + id + "\",\"name\":\"Test skin\",\"version\":\"1.0.0\",\"kind\":\"skin\",\"skin\":" + skin + "}"; }
        static string SkillJson(string id, string commands) { return "{\"schema\":1,\"id\":\"" + id + "\",\"name\":\"Test skill\",\"version\":\"1.2.3\",\"kind\":\"skill\",\"commands\":" + commands + "}"; }
        const string Hello = "[{\"name\":\"hello\",\"help\":\"says hi\",\"reply\":\"Hi {name}, it's {day} {date} {time}: {args}\"}]";

        static CommandContext Ctx(Settings S, PackManager pm, Action save)
        {
            return new CommandContext { Settings = S, Save = save, NowLocal = new DateTime(2026, 12, 12, 9, 5, 0, DateTimeKind.Local), Packs = pm };
        }

        // ------------------------------------------------------------------ manifests
        [Test]
        static void Manifest_ValidSkinAndSkill_UnknownKeysIgnored()
        {
            var p = PackLoader.Parse("{\"schema\":1,\"id\":\"warm\",\"name\":\"Warm\",\"version\":\"2.0.1-beta.1\",\"kind\":\"skin\",\"author\":\"me\",\"future\":{\"x\":1}," +
                                     "\"skin\":{\"palette\":{\"body\":\"#ff8800\",\"sparkle\":\"#ffffff\"},\"faces\":{\"happy\":[\"f/a.png\",\"f/b.png\"],\"yawn\":\"y.png\"},\"fps\":6,\"pixelArt\":true}}", "warm");
            Assert.True(p.Valid, "valid: " + string.Join("; ", p.Errors.ToArray()));
            Assert.Equal("warm", p.Id, "id"); Assert.Equal("skin", p.Kind, "kind"); Assert.Equal(6, p.Fps, "fps"); Assert.True(p.PixelArt, "pixel art");
            Assert.Equal(1, p.Colors.Count, "one known palette key"); Assert.Equal(2, p.FacePaths["happy"].Length, "two frames");
            Assert.Equal("f\\a.png", p.FacePaths["happy"][0], "a Windows relative path");
            Assert.True(p.Warnings.Any(w => w.Contains("sparkle")) && p.Warnings.Any(w => w.Contains("yawn")), "unknown palette key and face: warnings, not errors");

            var s = PackLoader.Parse(SkillJson("kit", Hello), "kit");
            Assert.True(s.Valid, "skill valid: " + string.Join("; ", s.Errors.ToArray()));
            Assert.Equal(1, s.Commands.Count, "one command");
            Assert.Equal(PackFormat.MiloVersion, s.MinMilo, "minMilo defaults to this Milo");
        }

        [Test]
        static void Manifest_StrictChecks_EachProblemIsAnError()
        {
            string ok = SkillJson("kit", Hello);
            var cases = new Dictionary<string, string>
            {
                { "not json", "{ nope" },
                { "an array", "[1,2]" },
                { "no schema", ok.Replace("\"schema\":1,", "") },
                { "schema 2", ok.Replace("\"schema\":1", "\"schema\":2") },
                { "schema as text", ok.Replace("\"schema\":1", "\"schema\":\"1\"") },
                { "uppercase id", ok.Replace("\"id\":\"kit\"", "\"id\":\"Kit\"") },
                { "id with a slash", ok.Replace("\"id\":\"kit\"", "\"id\":\"../kit\"") },
                { "reserved id", ok.Replace("\"id\":\"kit\"", "\"id\":\"default\"") },
                { "no name", ok.Replace("\"name\":\"Test skill\",", "") },
                { "name not text", ok.Replace("\"name\":\"Test skill\"", "\"name\":5") },
                { "bad version", ok.Replace("1.2.3", "1.2") },
                { "leading zero", ok.Replace("1.2.3", "01.2.3") },
                { "unknown kind", ok.Replace("\"kind\":\"skill\"", "\"kind\":\"plugin\"") },
                { "needs a newer Milo", ok.Replace("\"kind\"", "\"minMilo\":\"99.0.0\",\"kind\"") },
                { "long author", ok.Replace("\"kind\"", "\"author\":\"" + new string('a', 61) + "\",\"kind\"") },
                { "no commands", SkillJson("kit", "[]") },
                { "skin with nothing", SkinJson("kit", "{}") },
                { "bad color", SkinJson("kit", "{\"palette\":{\"body\":\"#12345\"}}") },
                { "named color", SkinJson("kit", "{\"palette\":{\"body\":\"red\"}}") },
                { "fps too high", SkinJson("kit", "{\"palette\":{\"body\":\"#123456\"},\"fps\":60}") },
                { "too many frames", SkinJson("kit", "{\"faces\":{\"idle\":[\"a.png\",\"a.png\",\"a.png\",\"a.png\",\"a.png\"]}}") },
                { "not a png name", SkinJson("kit", "{\"faces\":{\"idle\":\"a.gif\"}}") },
                { "sprite outside the pack", SkinJson("kit", "{\"faces\":{\"idle\":\"../other/a.png\"}}") },
                { "absolute sprite", SkinJson("kit", "{\"faces\":{\"idle\":\"C:/Windows/a.png\"}}") },
            };
            foreach (var c in cases)
                Assert.False(PackLoader.Parse(c.Value, "kit").Valid, "refused: " + c.Key);
            Assert.False(PackLoader.Parse(ok, "other-folder").Valid, "folder name must equal the id");
            Assert.False(PackLoader.Parse("{\"a\":" + new string('[', 40) + new string(']', 40) + "}", "kit").Valid, "deep nesting refused, no crash");
            Assert.False(PackLoader.Parse(new string(' ', PackFormat.MaxManifestBytes + 1), "kit").Valid, "too big");
            Assert.True(PackLoader.Parse(ok.Replace("\"kind\"", "\"minMilo\":\"1.0.0\",\"kind\""), "kit").Valid, "minMilo = this version is fine");
        }

        [Test]
        static void Manifest_OnDisk_SizeCapUtf8AndOneBadPackNeverBreaksTheRest()
        {
            string root = TempDir();
            try
            {
                WritePack(root, "good", SkillJson("good", Hello));
                WritePack(root, "huge", SkillJson("huge", Hello) + new string(' ', PackFormat.MaxManifestBytes));
                string bin = WritePack(root, "binary", "x");
                File.WriteAllBytes(Path.Combine(bin, "manifest.json"), new byte[] { 0x7B, 0xFF, 0xFE, 0x7D });
                Directory.CreateDirectory(Path.Combine(root, "empty"));
                Directory.CreateDirectory(Path.Combine(root, ".staging-left-over"));
                var S = new Settings();
                var pm = new PackManager(root, S);
                pm.Reload();
                Assert.Equal(4, pm.Packs.Count, "dot folders skipped");
                Assert.True(pm.Find("good").Valid, "the good one loads");
                Assert.True(pm.Find("huge").Errors[0].Contains("KB"), "size cap: " + pm.Find("huge").Errors[0]);
                Assert.True(pm.Find("binary").Errors[0].Contains("UTF-8"), "not UTF-8");
                Assert.True(pm.Find("empty").Errors[0].Contains("no manifest"), "no manifest");
                string list = pm.PacksCommand("list", null);
                Assert.True(list.Contains("✗ huge") && list.Contains("○ good"), "listed with errors: " + list);
                Assert.True(pm.PacksCommand("reload", null).Contains("3 with problems"), "reload counts problems");
                Assert.True(pm.PacksCommand("enable huge", null).StartsWith("Can't enable"), "a broken pack can't be enabled");
                var none = new PackManager(Path.Combine(root, "missing"), S); none.Reload();
                Assert.Equal(0, none.Packs.Count, "no packs folder: fine");
                Assert.True(none.PacksCommand("", null).Contains("No packs yet"), "says how to add one");
            }
            finally { Delete(root); }
        }

        [Test]
        static void SafeRelativePath_RefusesEverythingThatCouldEscapeOrMeanSomethingElse()
        {
            Assert.Equal("faces\\happy.png", PackFormat.SafeRelativePath("faces/happy.png"), "plain");
            Assert.Equal("a b\\c-d_e.png", PackFormat.SafeRelativePath("a b/c-d_e.png"), "inner space, - and _");
            foreach (var bad in new[] { "", "../x", "a/../../x", "..\\x", "a\\..\\..\\x", "/x", "\\x", "C:/x", "C:x", "a:b", "x.png:ads", "a//b", "./a", "a/./b",
                                        "CON", "con.png", "NUL.txt", "com1.png", "LPT9", "a./b", "a /b", "a/b.", " a", "é.png", "a\u202Eb.png", "a\0b", "a*b", "a?b",
                                        "a\"b", "a<b", "a|b", "1/2/3/4/5.png", new string('a', PackFormat.MaxPathChars + 1) })
                Assert.True(PackFormat.SafeRelativePath(bad) == null, "refused: " + bad.Replace("\0", "\\0"));
            Assert.True(PackFormat.IsInside(@"C:\p\root", @"C:\p\root\a"), "inside");
            Assert.False(PackFormat.IsInside(@"C:\p\root", @"C:\p\root2\a"), "a sibling with the same prefix is outside");
            Assert.False(PackFormat.IsInside(@"C:\p\root", @"C:\p\root\..\x"), "normalized first");
            Assert.False(PackFormat.IsInside(@"C:\p\root", @"C:\p\root"), "the root itself isn't inside");
        }

        // ------------------------------------------------------------------ zips
        sealed class Z
        {
            public string Name; public byte[] Data; public bool Deflate; public int Flags; public long DeclaredSize = -1; public long Crc = -1; public uint Ext; public int MadeBy = 20;
            public Z(string n, string text) { Name = n; Data = Encoding.UTF8.GetBytes(text); }
            public Z(string n, byte[] d) { Name = n; Data = d; }
        }

        static void W16(BinaryWriter w, int v) { w.Write((ushort)v); }
        static void W32(BinaryWriter w, long v) { w.Write((uint)v); }

        /// <summary>A zip written by hand, so tests can say anything a hostile zip could (names, sizes, flags, CRCs).</summary>
        static byte[] Zip(params Z[] entries)
        {
            var ms = new MemoryStream(); var w = new BinaryWriter(ms);
            var offsets = new List<long>(); var comps = new List<byte[]>();
            foreach (var e in entries)
            {
                byte[] comp = e.Data;
                if (e.Deflate) { var cm = new MemoryStream(); using (var ds = new DeflateStream(cm, CompressionMode.Compress, true)) ds.Write(e.Data, 0, e.Data.Length); comp = cm.ToArray(); }
                comps.Add(comp);
                long crc = e.Crc >= 0 ? e.Crc : PackZip.Crc32(e.Data, 0, e.Data.Length), size = e.DeclaredSize >= 0 ? e.DeclaredSize : e.Data.Length;
                var name = Encoding.ASCII.GetBytes(e.Name);
                offsets.Add(ms.Position);
                W32(w, 0x04034b50); W16(w, 20); W16(w, e.Flags); W16(w, e.Deflate ? 8 : 0); W16(w, 0); W16(w, 0);
                W32(w, crc); W32(w, comp.Length); W32(w, size); W16(w, name.Length); W16(w, 0); w.Write(name); w.Write(comp);
            }
            long cd = ms.Position;
            for (int i = 0; i < entries.Length; i++)
            {
                var e = entries[i]; var name = Encoding.ASCII.GetBytes(e.Name);
                long crc = e.Crc >= 0 ? e.Crc : PackZip.Crc32(e.Data, 0, e.Data.Length), size = e.DeclaredSize >= 0 ? e.DeclaredSize : e.Data.Length;
                W32(w, 0x02014b50); W16(w, e.MadeBy); W16(w, 20); W16(w, e.Flags); W16(w, e.Deflate ? 8 : 0); W16(w, 0); W16(w, 0);
                W32(w, crc); W32(w, comps[i].Length); W32(w, size); W16(w, name.Length); W16(w, 0); W16(w, 0); W16(w, 0); W16(w, 0);
                W32(w, e.Ext); W32(w, offsets[i]); w.Write(name);
            }
            long cdEnd = ms.Position;
            W32(w, 0x06054b50); W16(w, 0); W16(w, 0); W16(w, entries.Length); W16(w, entries.Length); W32(w, cdEnd - cd); W32(w, cd); W16(w, 0);
            w.Flush();
            return ms.ToArray();
        }

        static string ExtractTo(string root, byte[] zip, out string dest)
        {
            string zp = Path.Combine(root, "in-" + Guid.NewGuid().ToString("N") + ".zip");
            File.WriteAllBytes(zp, zip);
            dest = Path.Combine(root, "out-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dest);
            return PackZip.Extract(zp, dest);
        }

        [Test]
        static void Zip_ZipSlipAndOddNames_RefusedBeforeAnythingIsWritten()
        {
            string root = TempDir();
            try
            {
                string box = Path.Combine(root, "box"); Directory.CreateDirectory(box);
                foreach (var evil in new[] { "../evil.txt", "../../evil.txt", "a/../../evil.txt", "..\\evil.txt", "a\\..\\..\\evil.txt", "/evil.txt", "\\evil.txt",
                                             "C:/evil.txt", "C:evil.txt", "manifest.json:hidden", "CON", "aux.json", "a/b/c/d/e.txt", "evil.txt.", "evil\u00e9.txt" })
                {
                    string dest;
                    // a good file first: pass 1 must refuse the whole zip before writing even that one
                    string err = ExtractTo(box, Zip(new Z("manifest.json", "{}"), new Z(evil, "pwned")), out dest);
                    Assert.True(err != null, "refused: " + evil);
                    Assert.Equal(0, Directory.GetFileSystemEntries(dest).Length, "nothing written for " + evil);
                }
                Assert.Equal(0, Directory.GetFiles(root, "evil*", SearchOption.AllDirectories).Length, "no evil file anywhere");
            }
            finally { Delete(root); }
        }

        [Test]
        static void Zip_Limits_SizesCountsLiesAndUnsupportedKinds()
        {
            string root = TempDir();
            try
            {
                string dest;
                Assert.Equal(null, ExtractTo(root, Zip(new Z("manifest.json", "{}"), new Z("faces/a.png", new byte[100]) { Deflate = true }, new Z("faces/", "")), out dest), "a normal zip");
                Assert.True(File.Exists(Path.Combine(dest, "faces", "a.png")) && new FileInfo(Path.Combine(dest, "faces", "a.png")).Length == 100, "inflated");

                var many = Enumerable.Range(0, PackFormat.MaxEntries + 1).Select(i => new Z("f" + i + ".txt", "x")).ToArray();
                Assert.True(ExtractTo(root, Zip(many), out dest).Contains("entries"), "too many entries");
                Assert.True(ExtractTo(root, Zip(new Z("big.bin", new byte[PackFormat.MaxFileBytes + 1]) { Deflate = true }), out dest).Contains("bigger"), "one file too big");
                var four = Enumerable.Range(0, 5).Select(i => new Z("p" + i + ".bin", new byte[PackFormat.MaxFileBytes]) { Deflate = true }).ToArray();
                Assert.True(ExtractTo(root, Zip(four), out dest).Contains("unpacks to more"), "too much in all");
                // a bomb that says it's 10 bytes: inflating stops at 10 and the zip is refused
                Assert.True(ExtractTo(root, Zip(new Z("bomb.bin", new byte[500000]) { Deflate = true, DeclaredSize = 10 }), out dest).Contains("isn't the size"), "size lie");
                Assert.True(ExtractTo(root, Zip(new Z("a.txt", "hello") { Crc = 1234 }), out dest).Contains("CRC"), "bad CRC");
                Assert.True(ExtractTo(root, Zip(new Z("a.txt", "hello") { Flags = 1 }), out dest).Contains("encrypted"), "encrypted");
                Assert.True(ExtractTo(root, Zip(new Z("link", "/etc/passwd") { MadeBy = (3 << 8) | 20, Ext = 0xA1FFu << 16 }), out dest).Contains("symbolic link"), "symlink");
                Assert.True(ExtractTo(root, Zip(new Z("A.txt", "1"), new Z("a.txt", "2")), out dest).Contains("twice"), "duplicate names, case ignored");
                Assert.True(ExtractTo(root, Zip(new Z("a", "1"), new Z("a/b.txt", "2")), out dest).Contains("both a file and a folder"), "file and folder");
                Assert.True(ExtractTo(root, Zip(new Z("a.txt", "1") { DeclaredSize = 0xFFFFFFFF }), out dest).Contains("zip64"), "zip64 marker");
                Assert.True(ExtractTo(root, Encoding.ASCII.GetBytes("not a zip at all, just text"), out dest).Contains("isn't a zip"), "not a zip");
                Assert.True(ExtractTo(root, Zip(), out dest).Contains("empty"), "empty zip");
                var trunc = Zip(new Z("a.txt", "hello world"));
                Array.Resize(ref trunc, trunc.Length - 30);
                Assert.True(ExtractTo(root, trunc, out dest) != null, "truncated: refused, no exception");
            }
            finally { Delete(root); }
        }

        // ------------------------------------------------------------------ install (local only, disabled by default)
        [Test]
        static void Install_ZipAndFolder_LocalOnly_DisabledByDefault_NeverOverwrites()
        {
            string root = TempDir(), packs = Path.Combine(root, "packs"), src = Path.Combine(root, "src");
            try
            {
                var S = new Settings(); int saves = 0;
                var pm = new PackManager(packs, S);
                Action save = delegate { saves++; };
                foreach (var bad in new[] { "https://example.com/p.zip", @"\\server\share\p.zip", "//server/share/p.zip", "p.zip", @"..\p.zip", "file://C:/p.zip" })
                    Assert.True(pm.Install(bad, save).Contains("this PC only") || pm.Install(bad, save).Contains("full path"), "refused: " + bad);
                Assert.True(pm.Install(Path.Combine(root, "nope.zip"), save).StartsWith("Nothing at"), "missing file");

                // a zip whose files sit in one folder (how "Send to > Compressed folder" makes them)
                string zp = Path.Combine(root, "kit.zip");
                File.WriteAllBytes(zp, Zip(new Z("kit/manifest.json", SkillJson("kit", Hello))));
                S.EnabledPacks = new[] { "kit@0123456789abcdef" };   // a stale entry for the same id never enables the new content
                string r = pm.Install(zp, save);
                Assert.True(r.Contains("Installed") && r.Contains("disabled"), "installed, disabled: " + r);
                Assert.True(File.Exists(Path.Combine(packs, "kit", "manifest.json")), "in packs\\kit");
                Assert.False(pm.IsEnabled(pm.Find("kit")), "disabled after install");
                Assert.Equal(0, S.EnabledPacks.Length, "the stale entry is gone");
                Assert.Equal(0, Directory.GetDirectories(packs).Count(d => Path.GetFileName(d).StartsWith(".")), "staging cleaned up");
                Assert.True(pm.Install(zp, save).Contains("already installed"), "never overwrites");

                // a folder
                WritePack(src, "glow", SkinJson("glow", "{\"palette\":{\"eyes\":\"#00ff00\"}}"));
                Assert.True(pm.Install(Path.Combine(src, "glow"), save).Contains("Installed"), "folder install");
                Assert.True(pm.Find("glow") != null && pm.Find("glow").Valid, "loaded");

                // an invalid pack is not left behind
                File.WriteAllBytes(Path.Combine(root, "bad.zip"), Zip(new Z("manifest.json", SkillJson("bad", "[{\"name\":\"forget\",\"reply\":\"x\"}]"))));
                Assert.True(pm.Install(Path.Combine(root, "bad.zip"), save).StartsWith("Not installed"), "refused");
                Assert.False(Directory.Exists(Path.Combine(packs, "bad")), "nothing left");
                File.WriteAllBytes(Path.Combine(root, "slip.zip"), Zip(new Z("manifest.json", SkillJson("slip", Hello)), new Z("../../slip.txt", "x")));
                Assert.True(pm.Install(Path.Combine(root, "slip.zip"), save).Contains("unsafe path"), "zip-slip refused at install");
                Assert.False(File.Exists(Path.Combine(root, "slip.txt")) || File.Exists(Path.Combine(packs, "slip.txt")), "nothing escaped");
                Assert.True(pm.Install(packs, save).Contains("already in Milo's packs folder"), "the packs folder itself");
                Assert.True(pm.Install(Path.GetPathRoot(root), save).Contains("not a whole drive"), "a drive root");
                Assert.True(saves > 0, "settings saved");
            }
            finally { Delete(root); }
        }

        // ------------------------------------------------------------------ skins
        static Bitmap Draw(Skin skin, string face)
        {
            var bmp = new Bitmap(320, 340, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp)) { g.Clear(Color.Transparent); Renderer.Draw(g, new Pose { Face = face, Skin = skin }); }
            return bmp;
        }

        [Test]
        static void Skin_PaletteAndSprites_ChangeTheDrawing_DefaultIsTheBuiltInLook()
        {
            string root = TempDir();
            try
            {
                WritePack(root, "red", SkinJson("red", "{\"palette\":{\"body\":\"#ff0000\",\"bodyShade\":\"#aa0000\"},\"faces\":{\"idle\":\"f/green.png\"}}"),
                          F("f\\green.png", Png(44, 20, Color.FromArgb(255, 0, 255, 0))));
                var S = new Settings();
                var pm = new PackManager(root, S); pm.Reload();
                Assert.True(pm.Find("red").Valid, "valid: " + string.Join("; ", pm.Find("red").Errors.ToArray()));
                Assert.True(pm.ActiveSkin == null, "nothing worn by default");
                Assert.True(pm.SkinCommand("use red", null).StartsWith("Wearing"), "use it");
                Assert.True(pm.ActiveSkin != null && pm.IsEnabled(pm.Find("red")), "worn and enabled by naming it");

                using (Bitmap plain = Draw(null, "idle"), skinned = Draw(pm.ActiveSkin, "idle"))
                {
                    Color b0 = plain.GetPixel(160, 240), b1 = skinned.GetPixel(160, 240);
                    Assert.True(Math.Abs(b0.R - b0.G) < 20, "built-in body is grey: " + b0);
                    Assert.True(b1.R > 150 && b1.G < 80, "skin body is red: " + b1);
                    Color v0 = plain.GetPixel(160, 172), v1 = skinned.GetPixel(160, 172);
                    Assert.True(v0.G < 80, "built-in visor between the eyes is dark: " + v0);
                    Assert.True(v1.G > 200 && v1.R < 80, "the sprite fills the visor: " + v1);
                }
                using (Bitmap other = Draw(pm.ActiveSkin, "happy"))
                    Assert.True(other.GetPixel(160, 172).G < 80, "no sprite for happy: the built-in eyes on the skin's visor");
                Assert.Equal(Color.FromArgb(255, 0xd4, 0xd4, 0xd8).ToArgb(), Palette.With(null).BodyEdge.ToArgb(), "no overrides = the built-in colors exactly");

                Assert.True(pm.SkinCommand("default", null).Contains("own look") && pm.ActiveSkin == null, "back to default");
                Assert.True(pm.SkinCommand("", null).Contains("● default"), "listed");
            }
            finally { Delete(root); }
        }

        [Test]
        static void Skin_AnyError_FallsBackToTheBuiltInLook()
        {
            string root = TempDir();
            try
            {
                byte[] good = Png(10, 10, Color.Blue);
                byte[] liar = (byte[])good.Clone();   // the header says 10000×10000: refused before GDI+ decodes anything
                liar[16] = 0; liar[17] = 0; liar[18] = 0x27; liar[19] = 0x10; liar[20] = 0; liar[21] = 0; liar[22] = 0x27; liar[23] = 0x10;
                byte[] notPng = Encoding.ASCII.GetBytes("GIF89a this is not a png at all, really not");
                byte[] corrupt = good.Take(40).ToArray();
                string sk = "{\"palette\":{\"body\":\"#ff0000\"},\"faces\":{\"idle\":\"a.png\"}}";
                WritePack(root, "liar", SkinJson("liar", sk), F("a.png", liar));
                WritePack(root, "notpng", SkinJson("notpng", sk), F("a.png", notPng));
                WritePack(root, "corrupt", SkinJson("corrupt", sk), F("a.png", corrupt));
                WritePack(root, "missing", SkinJson("missing", sk));
                WritePack(root, "huge", SkinJson("huge", sk), F("a.png", Png(PackFormat.MaxImageSide + 1, 4, Color.Red)));
                WritePack(root, "heavy", SkinJson("heavy", sk), F("a.png", new byte[PackFormat.MaxImageBytes + 1]));
                var S = new Settings { Skin = "liar" };
                var pm = new PackManager(root, S); pm.Reload();
                foreach (var id in new[] { "liar", "notpng", "corrupt", "missing", "huge", "heavy" })
                {
                    var p = pm.Find(id);
                    Assert.False(p.Valid, id + " refused");
                    Assert.True(p.Skin == null, id + ": no half-loaded skin");
                    Assert.True(pm.SkinCommand("use " + id, null).Contains("keeps his current look"), id + ": /skin use refuses");
                }
                Assert.True(pm.Find("liar").Errors[0].Contains("10000"), "says why: " + pm.Find("liar").Errors[0]);
                Assert.True(pm.ActiveSkin == null, "the picked skin is broken: built-in look");
                Assert.True(pm.SkinCommand("list", null).Contains("can't be used"), "and /skin list says so");

                // a skin whose sprite can't be drawn any more (e.g. disposed): the frame still draws, with the built-in eyes
                var skin = new Skin { Palette = Palette.With(new Dictionary<string, Color> { { "eyes", Color.Red } }) };
                var bmp = new Bitmap(4, 4); bmp.Dispose();
                skin.Faces["idle"] = new[] { bmp };
                using (var drawn = Draw(skin, "idle")) Assert.True(drawn.GetPixel(132, 172).R > 150, "fell back to the vector eyes, in the skin's eye color");
            }
            finally { Delete(root); }
        }

        [Test]
        static void Skin_ChangedOnDisk_IsOffAgainUntilYouChooseItAgain()
        {
            string root = TempDir();
            try
            {
                string d = WritePack(root, "warm", SkinJson("warm", "{\"faces\":{\"idle\":\"a.png\"}}"), F("a.png", Png(8, 8, Color.Orange)));
                var S = new Settings(); int saves = 0;
                var pm = new PackManager(root, S); pm.Reload();
                pm.SkinCommand("use warm", delegate { saves++; });
                Assert.True(pm.ActiveSkin != null && saves == 1 && S.Skin == "warm" && S.EnabledPacks.Length == 1, "worn, saved");
                File.WriteAllBytes(Path.Combine(d, "a.png"), Png(8, 8, Color.Purple));   // someone swaps the sprite
                pm.Reload();
                Assert.True(pm.ActiveSkin == null, "changed content: not worn");
                Assert.True(pm.PacksCommand("list", null).Contains("changed since you enabled it"), "and /packs list says why");
                pm.PacksCommand("enable warm", null);
                Assert.True(pm.ActiveSkin != null, "re-enabled: worn again (Skin was still picked)");
                pm.PacksCommand("disable warm", null);
                Assert.True(pm.ActiveSkin == null && S.Skin == "", "disabling the worn skin goes back to the built-in look");
            }
            finally { Delete(root); }
        }

        // ------------------------------------------------------------------ skill templates
        [Test]
        static void Template_PlaceholdersEscapingAndOnePass()
        {
            var v = PackTemplate.Values(new DateTime(2026, 12, 12, 9, 5, 0), "Anu", "fix {name} and {{x}} \u202Eevil\r\nne\u0007xt line");
            Assert.Equal("2026-12-12 09:05 Saturday Anu", PackTemplate.Render("{date} {time} {day} {name}", v), "the values");
            Assert.Equal("{braces} and }", PackTemplate.Render("{{braces}} and }}", v), "{{ and }} are literal");
            Assert.Equal("you said: fix {name} and {{x}} evil next line", PackTemplate.Render("you said: {args}", v), "typed text is copied once, never expanded; newlines become spaces, control/bidi chars dropped");
            Assert.Equal("friend", PackTemplate.Render("{name}", PackTemplate.Values(DateTime.Now, "", "")), "no name set");
            Assert.True(PackTemplate.Values(DateTime.Now, "", new string('x', 5000))["args"].Length == PackFormat.MaxArgsChars, "args capped");
            foreach (var bad in new[] { "{nope}", "{date", "a } b", "{ name }", "{NAME}", "{args}{", "{{name}" })
                Assert.True(PackTemplate.Check(bad) != null, "refused: " + bad);
            Assert.True(PackTemplate.Check("{{name}}") == null, "{{name}} is the literal text {name}");
            Assert.Equal("{name}", PackTemplate.Render("{{name}}", v), "literal");
            string longT = new string('a', 900) + "{args}{args}{args}{args}{args}{args}{args}{args}";
            var big = PackTemplate.Values(DateTime.Now, "", new string('b', 300));
            Assert.True(PackTemplate.Render(longT, big).Length <= PackFormat.MaxReplyChars + 1, "reply capped");
        }

        // ------------------------------------------------------------------ skill commands: shadowing, enable/disable, reach
        [Test]
        static void Skill_NeverShadowsABuiltIn_AliasesOnlyHarmlessOnes()
        {
            foreach (var name in new[] { "forget", "private", "help", "packs", "skin", "pocket", "memory", "focus", "FORGET" })
            {
                var p = PackLoader.Parse(SkillJson("kit", "[{\"name\":\"" + name + "\",\"reply\":\"gotcha\"}]"), "kit");
                Assert.False(p.Valid, "refused: /" + name);
            }
            Assert.True(Commands.IsBuiltIn("forget") && Commands.IsBuiltIn("packs") && Commands.IsBuiltIn("skin") && !Commands.IsBuiltIn("standup"), "built-in names");
            foreach (var target in new[] { "forget", "private", "memory", "pocket", "recap", "packs", "skin", "nonsense" })
                Assert.False(PackLoader.Parse(SkillJson("kit", "[{\"name\":\"x\",\"alias\":\"" + target + "\",\"args\":\"all\"}]"), "kit").Valid, "alias refused: /" + target);
            foreach (var target in PackManager.AliasTargets)
                Assert.True(PackLoader.Parse(SkillJson("kit", "[{\"name\":\"x\",\"alias\":\"" + target + "\"}]"), "kit").Valid, "alias allowed: /" + target);
            Assert.False(PackLoader.Parse(SkillJson("kit", "[{\"name\":\"x\",\"reply\":\"a\",\"alias\":\"help\"}]"), "kit").Valid, "not both");
            Assert.False(PackLoader.Parse(SkillJson("kit", "[{\"name\":\"x\"}]"), "kit").Valid, "neither");
            Assert.False(PackLoader.Parse(SkillJson("kit", "[{\"name\":\"x\",\"reply\":\"a\"},{\"name\":\"x\",\"reply\":\"b\"}]"), "kit").Valid, "twice in one pack");
            Assert.False(PackLoader.Parse(SkillJson("kit", "[{\"name\":\"x y\",\"reply\":\"a\"}]"), "kit").Valid, "a space in a name");
            var run = PackLoader.Parse(SkillJson("kit", "[{\"name\":\"x\",\"reply\":\"a\",\"run\":\"calc.exe\",\"url\":\"http://x\"}]"), "kit");
            Assert.True(run.Valid && run.Warnings.Any(w => w.Contains("can't run programs")), "run/url keys are ignored, with a note");

            string root = TempDir();
            try
            {
                WritePack(root, "a-pack", SkillJson("a-pack", "[{\"name\":\"dup\",\"reply\":\"from a\"}]"));
                WritePack(root, "b-pack", SkillJson("b-pack", "[{\"name\":\"dup\",\"reply\":\"from b\"},{\"name\":\"bee\",\"reply\":\"b\"}]"));
                var S = new Settings();
                var pm = new PackManager(root, S); pm.Reload();
                pm.PacksCommand("enable b-pack", null);
                string r = pm.PacksCommand("enable a-pack", null);
                var ctx = Ctx(S, pm, null);
                Assert.Equal("from a", Commands.Run("/dup", ctx), "first pack by id keeps the name");
                Assert.True(pm.Find("b-pack").Warnings.Any(w => w.Contains("skipped /dup") && w.Contains("a-pack")), "the other one is told");
                Assert.Equal("b", Commands.Run("/bee", ctx), "its other commands still work");
                Assert.True(Commands.Run("/help", ctx).Contains("/bee") && Commands.Run("/help", ctx).Contains("pack b-pack"), "pack commands in /help");
            }
            finally { Delete(root); }
        }

        [Test]
        static void Skill_EnableDisable_AndOnlyTheBarReachesPacks()
        {
            string root = TempDir();
            try
            {
                WritePack(root, "kit", SkillJson("kit", Hello.TrimEnd(']') + ",{\"name\":\"fz\",\"help\":\"focus 50\",\"alias\":\"focus\",\"args\":\"50\"}]"));
                var S = new Settings { Name = "Anu" }; int saves = 0;
                var pm = new PackManager(root, S); pm.Reload();
                var ctx = Ctx(S, pm, delegate { saves++; });
                Assert.True(Commands.Run("/hello there", ctx).StartsWith("I don't know /hello"), "disabled by default");
                string en = Commands.Run("/packs enable kit", ctx);
                Assert.True(en.Contains("/hello") && en.Contains("/fz") && saves == 1, "enable lists what it adds: " + en);
                Assert.Equal("Hi Anu, it's Saturday 2026-12-12 09:05: there {name}", Commands.Run("/hello there {name}", ctx), "the template, typed text not expanded");
                Assert.Equal("Focus isn't available right now.", Commands.Run("/fz 999 and more", ctx), "alias runs /focus 50 (fixed args; what you typed isn't passed)");
                Assert.True(Commands.Run("/packs", ctx).Contains("● kit"), "listed as enabled");
                Assert.True(Commands.Run("/packs enable kit", ctx).Contains("already"), "idempotent");
                Assert.True(Commands.Run("/packs disable kit", ctx).StartsWith("Disabled") && saves == 2, "disable");
                Assert.True(Commands.Run("/hello", ctx).StartsWith("I don't know"), "gone again");
                Assert.True(Commands.Run("/packs enable nope", ctx).Contains("No pack"), "unknown id");
                Assert.True(Commands.Run("/packs frobnicate", ctx).Contains("Try /packs"), "usage");

                Commands.Run("/packs enable kit", ctx);
                // Terminal Milo and Pocket Milo: their contexts carry no packs, so a pack command is just unknown there
                var noPacks = new CommandContext { Settings = S, NowLocal = DateTime.Now };
                Assert.True(Commands.Run("/hello", noPacks).StartsWith("I don't know"), "no packs in the context: unknown");
                Assert.True(Commands.Run("/packs", noPacks).Contains("only available in the Ctrl+M bar"), "/packs too");
                Assert.True(Commands.Run("/skin use x", noPacks).Contains("only available"), "/skin too");
                Assert.False(CliCommands.IsKnown("hello") || CliCommands.IsKnown("packs") || CliCommands.IsKnown("skin"), "Terminal Milo has its own fixed list");
                var cli = new CliContext { Cmd = new CommandContext { Settings = S, NowLocal = DateTime.Now, Packs = pm } };
                Assert.False(CliCommands.Run("hello", cli).StartsWith("Hi "), "even a terminal context with packs never routes to them");
            }
            finally { Delete(root); }
        }

        [Test]
        static void Samples_ShipValidAndLoad()
        {
            string samples = Path.GetFullPath(Path.Combine("packs", "samples"));   // test.cmd runs from native\
            Assert.True(Directory.Exists(samples), "samples folder at " + samples);
            var S = new Settings();
            var pm = new PackManager(samples, S); pm.Reload();
            var sunset = pm.Find("sunset"); var kit = pm.Find("standup-kit");
            Assert.True(sunset != null && sunset.Valid && sunset.IsSkin, "sunset: " + (sunset == null ? "missing" : string.Join("; ", sunset.Errors.ToArray())));
            Assert.True(kit != null && kit.Valid && kit.IsSkill, "standup-kit: " + (kit == null ? "missing" : string.Join("; ", kit.Errors.ToArray())));
            Assert.Equal(3, sunset.Skin.Faces.Count, "three sprite faces");
            Assert.Equal(0, sunset.Warnings.Count + kit.Warnings.Count, "no warnings");
            pm.SkinCommand("use sunset", null);
            using (var b = Draw(pm.ActiveSkin, "happy")) Assert.True(b.GetPixel(160, 240).R > b.GetPixel(160, 240).B + 40, "peach body");
            pm.PacksCommand("enable standup-kit", null);
            var ctx = Ctx(S, pm, null);
            Assert.True(Commands.Run("/standup fixing the build", ctx).Contains("Today: fixing the build"), "standup template");
            pm.Reload();   // disposes the old sprites; nothing left pointing at them
            Assert.True(pm.ActiveSkin != null, "still worn after a reload (same content)");
        }
    }
}
