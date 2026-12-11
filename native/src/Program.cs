// Program.cs — Milo.exe entry point.
using System;
using System.IO;
using System.Threading;
using System.Windows.Forms;

[assembly: System.Reflection.AssemblyTitle("Milo")]
[assembly: System.Reflection.AssemblyProduct("Milo desktop pet")]
[assembly: System.Reflection.AssemblyVersion("1.0.0.0")]

namespace Milo
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            Native.MakeDpiAware();   // before any window exists, so positions are real pixels on every monitor

            // Milo.exe --connect-claude / --disconnect-claude: edit Claude Code's hooks and exit (scripts can't click menus)
            var argv = Environment.GetCommandLineArgs();
            bool connect = Array.IndexOf(argv, "--connect-claude") >= 0, disconnect = Array.IndexOf(argv, "--disconnect-claude") >= 0;
            if (connect || disconnect)
            {
                var settings = Settings.Load();
                string msg = ClaudeSetup.SetConnected(connect, null, settings);   // remember the choice for startup auto-reconnect
                settings.Save();
                try
                {
                    string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Milo");
                    Directory.CreateDirectory(dir);
                    File.WriteAllText(Path.Combine(dir, "last-command.txt"), msg);
                }
                catch { }
                return;
            }

            // Milo.exe --voice-test: speaker → mic → transcription round trip, results in %APPDATA%\Milo\voice-test.txt
            if (Array.IndexOf(argv, "--voice-test") >= 0) { VoiceSelfTest.Run(); return; }

            bool first;
            using (var mutex = new Mutex(true, @"Local\Milo.DesktopPet", out first))
            using (var poke = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Milo.DesktopPet.SayHi"))
            {
                if (!first) { poke.Set(); return; }   // already running: just make that Milo say hi

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.ThreadException += delegate (object s, ThreadExceptionEventArgs e) { Log(e.Exception); };
                AppDomain.CurrentDomain.UnhandledException += delegate (object s, UnhandledExceptionEventArgs e) { Log(e.ExceptionObject as Exception); };

                var bridge = new Bridge();
                bridge.Start();
                var pet = new PetForm(Settings.Load(), bridge);

                var waiter = new Thread(delegate ()
                {
                    while (true) { poke.WaitOne(); pet.SayHiFromOutside(); }
                }) { IsBackground = true };
                waiter.Start();

                Application.Run(pet);
                bridge.Stop();
                GC.KeepAlive(mutex);
            }
        }

        static void Log(Exception e)
        {
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Milo");
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "error.log"), DateTime.Now.ToString("s") + " " + e + Environment.NewLine);
            }
            catch { }
        }
    }
}
