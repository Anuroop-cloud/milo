// JournalService.cs — the live glue around Journal.cs: a 15 s background timer reads the foreground window, and one
// writer thread applies every change (samples, lock/unlock, Claude Code, git) in order. Nothing here runs on the UI
// thread, and nothing here can crash Milo: every failure is written to %LOCALAPPDATA%\Milo\journal.log (error text
// only, never window titles) and the journal simply stops recording.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace Milo
{
    public sealed class JournalService
    {
        readonly Settings S;
        readonly Func<IList<string>> projectFolders;
        readonly BlockingCollection<Action> work = new BlockingCollection<Action>(2000);
        readonly int selfPid = Process.GetCurrentProcess().Id;
        Thread worker;
        Timer sampleTimer, purgeTimer;
        Journal journal;
        volatile JournalRecorder recorder;
        volatile bool locked, stopping;
        public volatile string Status = "starting";

        public JournalService(Settings settings, Func<IList<string>> knownProjectFolders)
        {
            S = settings; projectFolders = knownProjectFolders;
        }

        /// <summary>Null until the database is open (or forever, if it couldn't be opened or the journal is off and has no file).</summary>
        public JournalRecorder Recorder { get { return recorder; } }

        public void Start()
        {
            worker = new Thread(Work) { IsBackground = true, Name = "milo-journal", Priority = ThreadPriority.BelowNormal };
            worker.Start();
            Post(Open);
        }

        public void Stop()
        {
            stopping = true;
            try { if (sampleTimer != null) sampleTimer.Dispose(); } catch { }
            try { if (purgeTimer != null) purgeTimer.Dispose(); } catch { }
            try { work.CompleteAdding(); } catch { }
            try { if (worker != null) worker.Join(2000); } catch { }
            try { if (journal != null) journal.Dispose(); } catch { }
        }

        void Open()
        {
            if (!S.Journal && !File.Exists(Journal.DefaultPath)) { Status = "off"; return; }   // switched off: don't even create the file
            journal = new Journal(Journal.DefaultPath);
            recorder = new JournalRecorder(journal, S.JournalExclude, now => S.JournalPausedAt(now));
            Purge();
            purgeTimer = new Timer(delegate { Post(Purge); }, null, TimeSpan.FromHours(24), TimeSpan.FromHours(24));
            if (S.Journal) sampleTimer = new Timer(OnSampleTimer, null, JournalSampler.IntervalSeconds * 1000, Timeout.Infinite);
            Status = S.Journal ? "recording" : "off";
        }

        void Purge()
        {
            var r = recorder; if (r == null) return;
            int n = r.Purge(S.JournalRetentionDays, Journal.NowUnix());
            if (n > 0) Log("retention: removed " + n + " rows older than " + S.JournalRetentionDays + " days");
        }

        // ------------------------------------------------------------------ sampling (timer thread → writer thread)
        void OnSampleTimer(object state)
        {
            try
            {
                var s = Capture();
                Post(delegate { var r = recorder; if (r != null) r.Tick(s); });
            }
            catch (Exception ex) { Log("sample: " + ex.GetType().Name + ": " + ex.Message); }
            finally
            {
                // one-shot re-arm: a slow sample can never overlap the next one
                if (!stopping) { try { sampleTimer.Change(JournalSampler.IntervalSeconds * 1000, Timeout.Infinite); } catch (ObjectDisposedException) { } }
            }
        }

        JournalSample Capture()
        {
            long now = Journal.NowUnix();
            var s = new JournalSample { NowUtc = now, Locked = locked, Private = S.JournalPausedAt(now), IdleSeconds = Native.IdleSeconds() };
            // locked, private or idle: the window isn't even looked at
            if (s.Locked || s.Private || s.IdleSeconds >= JournalSampler.IdleThresholdSeconds) return s;
            IntPtr h = Native.GetForegroundWindow();
            if (h == IntPtr.Zero) return s;
            uint pid = Native.PidOf(h);
            if (pid == (uint)selfPid) { s.Self = true; return s; }   // Milo's own windows (checked before reading any title)
            s.App = AppName(h, pid);
            s.Title = Native.TitleOf(h);
            IList<string> folders = null;
            try { folders = projectFolders != null ? projectFolders() : null; } catch { }
            s.Project = JournalSampler.ProjectFromTitle(s.Title, folders);
            return s;
        }

        static string AppName(IntPtr h, uint pid)
        {
            try { string n = Native.ProcessNameOf(h); if (!string.IsNullOrEmpty(n)) return n; } catch { }
            try { using (var p = Process.GetProcessById((int)pid)) return p.ProcessName; } catch { return ""; }
        }

        // ------------------------------------------------------------------ events from the rest of Milo (any thread)
        public void OnSessionSwitch(bool nowLocked, bool recordEvent)
        {
            locked = nowLocked;
            if (!recordEvent) return;
            long now = Journal.NowUnix();
            Post(delegate { var r = recorder; if (r != null) r.Event(new JournalEvent(nowLocked ? "lock" : "unlock", now, null, null)); });
        }

        public void OnClaude(ClaudeEvent e)
        {
            if (e == null || !S.Journal) return;
            long now = Journal.NowUnix();
            string state = e.State, project = e.Project, session = e.Session;
            Post(delegate { var r = recorder; if (r != null) r.Claude(state, project, session, now); });
        }

        /// <summary>Agent shift transitions (Shift.cs): kind "shift", detail "claude start" / "codex approval" / ...; dropped while paused.</summary>
        public void OnShift(JournalEvent e)
        {
            if (e == null || !S.Journal) return;
            Post(delegate { var r = recorder; if (r != null) r.Event(e); });
        }

        /// <summary>A meeting brief was shown (Meeting.cs): kind "meeting", detail = the title (cut); dropped while paused.</summary>
        public void OnMeeting(JournalEvent e)
        {
            if (e == null || !S.Journal) return;
            Post(delegate { var r = recorder; if (r != null) r.Event(e); });
        }

        public void OnRepos(List<RepoInfo> repos)
        {
            if (repos == null) return;
            long now = Journal.NowUnix();
            Post(delegate { var r = recorder; if (r != null) r.Repos(repos, now); });
        }

        // ------------------------------------------------------------------ the writer thread
        void Post(Action a)
        {
            try { if (!work.IsAddingCompleted) work.TryAdd(a); } catch (InvalidOperationException) { /* stopping */ }
        }

        void Work()
        {
            try
            {
                foreach (var a in work.GetConsumingEnumerable())
                {
                    try { a(); }
                    catch (Exception ex) { Status = "error"; Log(ex.GetType().Name + ": " + ex.Message); }
                }
            }
            catch (Exception ex) { Log("writer stopped: " + ex.Message); }
        }

        internal static void Log(string line)
        {
            try
            {
                string dir = Journal.DefaultFolder, path = Path.Combine(dir, "journal.log");
                Directory.CreateDirectory(dir);
                if (File.Exists(path) && new FileInfo(path).Length > 256 * 1024) File.Delete(path);
                File.AppendAllText(path, DateTime.Now.ToString("s") + " " + line + Environment.NewLine);
            }
            catch { }
        }
    }
}
