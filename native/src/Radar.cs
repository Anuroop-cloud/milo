// Radar.cs — Milo's work radar: finds your git repos and asks git (read-only) what state each one is in.
// "On hold" = uncommitted work nobody has touched for 2+ days. "Unpushed" = commits that only exist on this PC.
//
// Safety rules for running git on folders Milo didn't create:
//   • GIT_OPTIONAL_LOCKS=0      → status never takes index.lock, so Milo can't collide with your own git commands
//   • -c core.fsmonitor=false   → a cloned repo's config can't make git run a program when Milo looks at it
//   • no shell, hard timeout, and repos that OneDrive has offloaded to the cloud are skipped (no surprise downloads)
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace Milo
{
    public class RepoInfo
    {
        public string Name, Folder, Path, Branch, Error;   // Name = display name (made unique); Folder = the folder's own name
        public int Changed, Untracked, Ahead, Behind, Stashes;
        public bool HasUpstream;
        public DateTime LastCommitUtc, LastTouchedUtc;
        public readonly List<string> ChangedPaths = new List<string>();

        public int Dirty { get { return Changed + Untracked; } }
        public double DaysIdle { get { return (DateTime.UtcNow - LastTouchedUtc).TotalDays; } }
        // Untouched for 90+ days = dormant: it's history, not "work on hold". Dormant repos are only counted, never listed or sent
        // to the brain, which keeps the card readable and the prompt small.
        public const double DormantDays = 90;
        public bool Dormant { get { return DaysIdle >= DormantDays; } }
        public bool OnHold { get { return Error == null && Dirty > 0 && DaysIdle >= 2 && !Dormant; } }
        public bool InProgress { get { return Error == null && Dirty > 0 && DaysIdle < 2; } }
        public bool Unpushed { get { return Error == null && Ahead > 0 && !Dormant; } }
        public bool Notable { get { return Error == null && !Dormant && (Dirty > 0 || Ahead > 0 || Behind > 0); } }
        public bool Leftovers { get { return Error == null && Dormant && (Dirty > 0 || Ahead > 0); } }

        public static string Ago(DateTime utc)
        {
            if (utc == DateTime.MinValue) return "never";
            var d = DateTime.UtcNow - utc;
            if (d.TotalMinutes < 2) return "just now";
            if (d.TotalMinutes < 60) return (int)d.TotalMinutes + " min ago";
            if (d.TotalHours < 24) return (int)d.TotalHours + "h ago";
            if (d.TotalDays < 2) return "yesterday";
            if (d.TotalDays < 60) return (int)d.TotalDays + " days ago";
            return (int)(d.TotalDays / 30) + " months ago";
        }

        /// <summary>One short human line, e.g. "5 changes · untouched 3 days".</summary>
        public string Summary()
        {
            var parts = new List<string>();
            if (Changed > 0) parts.Add(Changed + (Changed == 1 ? " change" : " changes"));
            if (Untracked > 0) parts.Add(Untracked + " new " + (Untracked == 1 ? "file" : "files"));
            if (Ahead > 0) parts.Add(Ahead + " unpushed");
            if (Behind > 0) parts.Add(Behind + " behind");
            if (parts.Count == 0) parts.Add("clean");
            parts.Add("touched " + Ago(LastTouchedUtc));
            return string.Join(" · ", parts);
        }
    }

    public static class Radar
    {
        static readonly HashSet<string> SkipDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "AppData", "node_modules", "anaconda3", "miniconda3", "venv", "env", "site-packages", "__pycache__", "Library",
            "$Recycle.Bin", "Program Files", "Program Files (x86)", "Windows", "build", "dist", "target", "bin", "obj",
            "packages", "vendor", "Saved Games", "Searches", "Contacts", "Favorites", "Links", "Music", "Videos", "Pictures"
        };

        // ------------------------------------------------------------------ finding repos
        /// <summary>Walks the roots (breadth-first, depth-limited) and returns folders that contain a .git entry.</summary>
        public static List<string> Discover(IEnumerable<string> roots, int maxDepth, int budgetMs)
        {
            var found = new List<string>();
            var sw = Stopwatch.StartNew();
            var queue = new Queue<KeyValuePair<string, int>>();
            foreach (var r in roots) if (Directory.Exists(r)) queue.Enqueue(new KeyValuePair<string, int>(r, 0));
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            while (queue.Count > 0 && sw.ElapsedMilliseconds < budgetMs)
            {
                var item = queue.Dequeue();
                string dir = item.Key;
                if (!seen.Add(dir)) continue;
                if (Directory.Exists(System.IO.Path.Combine(dir, ".git")) || File.Exists(System.IO.Path.Combine(dir, ".git")))
                {
                    found.Add(dir);
                    continue;                                   // don't look for repos inside repos
                }
                if (item.Value >= maxDepth) continue;
                string[] subs;
                try { subs = Directory.GetDirectories(dir); } catch { continue; }
                foreach (var s in subs)
                {
                    string name = System.IO.Path.GetFileName(s);
                    if (name.StartsWith(".") || SkipDirs.Contains(name)) continue;
                    FileAttributes a;
                    try { a = File.GetAttributes(s); } catch { continue; }
                    // junctions/symlinks (e.g. "My Documents") would loop; hidden/system folders aren't projects
                    if ((a & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                    queue.Enqueue(new KeyValuePair<string, int>(s, item.Value + 1));
                }
            }
            found.Sort(StringComparer.OrdinalIgnoreCase);
            return found;
        }

        // ------------------------------------------------------------------ asking git
        public static string FindGit()
        {
            var path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var d in path.Split(System.IO.Path.PathSeparator))
            {
                try
                {
                    foreach (var exe in new[] { "git.exe", "git" })
                    {
                        string p = System.IO.Path.Combine(d.Trim('"'), exe);
                        if (File.Exists(p)) return p;
                    }
                }
                catch { }
            }
            foreach (var p in new[] { @"C:\Program Files\Git\cmd\git.exe", @"C:\Program Files (x86)\Git\cmd\git.exe" })
                if (File.Exists(p)) return p;
            return null;
        }

        static bool IsCloudOnly(string file)
        {
            try
            {
                var a = (int)File.GetAttributes(file);
                const int OFFLINE = 0x1000, RECALL_ON_OPEN = 0x40000, RECALL_ON_DATA_ACCESS = 0x400000;
                return (a & (OFFLINE | RECALL_ON_OPEN | RECALL_ON_DATA_ACCESS)) != 0;
            }
            catch { return false; }
        }

        public static string RunGit(string git, string repo, string args, int timeoutMs)
        {
            var psi = new ProcessStartInfo(git, "-C \"" + repo + "\" -c core.fsmonitor=false -c core.untrackedCache=false " + args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            psi.EnvironmentVariables["GIT_OPTIONAL_LOCKS"] = "0";
            psi.EnvironmentVariables["GIT_TERMINAL_PROMPT"] = "0";
            psi.EnvironmentVariables["LC_ALL"] = "C";
            using (var p = Process.Start(psi))
            {
                var outTask = p.StandardOutput.ReadToEndAsync();
                p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } throw new TimeoutException("git timed out"); }
                outTask.Wait(1000);
                if (p.ExitCode != 0) throw new InvalidOperationException("git exited " + p.ExitCode);
                return outTask.Result;
            }
        }

        public static RepoInfo Inspect(string git, string repo)
        {
            string folder = System.IO.Path.GetFileName(repo.TrimEnd('\\', '/'));
            var r = new RepoInfo { Name = folder, Folder = folder, Path = repo };
            try
            {
                string gitDir = System.IO.Path.Combine(repo, ".git");
                string index = System.IO.Path.Combine(gitDir, "index");
                if (IsCloudOnly(index) || IsCloudOnly(System.IO.Path.Combine(gitDir, "HEAD"))) { r.Error = "offloaded to OneDrive"; return r; }

                ParseStatus(RunGit(git, repo, "status --porcelain=v2 --branch --untracked-files=normal", 8000), r);

                try
                {
                    var ct = RunGit(git, repo, "log -1 --format=%ct", 5000).Trim();
                    long secs;
                    if (long.TryParse(ct, out secs)) r.LastCommitUtc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(secs);
                }
                catch { /* no commits yet */ }
                try { r.Stashes = RunGit(git, repo, "stash list", 5000).Split('\n').Count(l => l.Trim().Length > 0); } catch { }

                r.LastTouchedUtc = r.LastCommitUtc;
                foreach (var f in r.ChangedPaths.Take(80))
                {
                    try
                    {
                        string full = System.IO.Path.Combine(repo, f.TrimEnd('/').Replace('/', System.IO.Path.DirectorySeparatorChar));
                        DateTime m = File.Exists(full) ? File.GetLastWriteTimeUtc(full)
                                   : Directory.Exists(full) ? Directory.GetLastWriteTimeUtc(full) : DateTime.MinValue;   // untracked folders ("dir/")
                        if (m > r.LastTouchedUtc) r.LastTouchedUtc = m;
                    }
                    catch { }
                }
            }
            catch (Exception e) { r.Error = e.Message; }
            return r;
        }

        /// <summary>Parses `git status --porcelain=v2 --branch` (format documented in git-status(1)).</summary>
        public static void ParseStatus(string text, RepoInfo r)
        {
            r.ChangedPaths.Clear();
            foreach (var raw in text.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (line.StartsWith("# branch.head ")) r.Branch = line.Substring(14);
                else if (line.StartsWith("# branch.upstream ")) r.HasUpstream = true;
                else if (line.StartsWith("# branch.ab "))
                {
                    var ab = line.Substring(12).Split(' ');
                    int a, b;
                    if (ab.Length == 2 && int.TryParse(ab[0].TrimStart('+'), out a) && int.TryParse(ab[1].TrimStart('-'), out b)) { r.Ahead = a; r.Behind = b; }
                }
                else if (line.StartsWith("1 ")) { r.Changed++; r.ChangedPaths.Add(Field(line, 8)); }
                else if (line.StartsWith("2 ")) { r.Changed++; r.ChangedPaths.Add(Field(line, 9).Split('\t')[0]); }
                else if (line.StartsWith("u ")) { r.Changed++; r.ChangedPaths.Add(Field(line, 10)); }
                else if (line.StartsWith("? ")) { r.Untracked++; r.ChangedPaths.Add(line.Substring(2)); }
            }
        }

        // the path is everything after the n-th space (paths may themselves contain spaces)
        static string Field(string line, int n)
        {
            int idx = -1;
            for (int i = 0; i < n; i++) { idx = line.IndexOf(' ', idx + 1); if (idx < 0) return ""; }
            return line.Substring(idx + 1);
        }

        /// <summary>Inspects repos in parallel (a few at a time so the laptop doesn't notice).</summary>
        public static List<RepoInfo> InspectAll(string git, IList<string> repos)
        {
            var results = new RepoInfo[repos.Count];
            int next = -1;
            var threads = new List<Thread>();
            for (int w = 0; w < Math.Min(4, repos.Count); w++)
            {
                var th = new Thread(delegate ()
                {
                    int i;
                    while ((i = Interlocked.Increment(ref next)) < repos.Count) results[i] = Inspect(git, repos[i]);
                }) { IsBackground = true, Priority = ThreadPriority.BelowNormal };
                th.Start(); threads.Add(th);
            }
            foreach (var th in threads) th.Join();
            var list = results.Where(x => x != null).ToList();
            // two repos with the same folder name (a copy in OneDrive, a clone in Projects…): show where each one lives
            foreach (var g in list.GroupBy(x => x.Folder, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
                foreach (var x in g)
                    x.Name = x.Folder + " (" + System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(x.Path.TrimEnd('\\', '/'))) + ")";
            return list;
        }
    }

}
