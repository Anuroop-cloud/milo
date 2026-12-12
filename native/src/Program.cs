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
        static int Main()
        {
            var argv = Environment.GetCommandLineArgs();

            // Milo.exe --cli <command> / --tui: Terminal Milo (Cli.cs, milo.cmd). Checked first: it borrows the terminal, reads the
            // journal and settings (or asks the running Milo over the bridge), and never starts a pet, tray, bridge or memory
            // service, nor touches the single-instance mutex below.
            var cli = CliArgs.Parse(argv, 1);
            if (cli.Mode != CliMode.None) return CliMain.Run(cli);

            Native.MakeDpiAware();   // before any window exists, so positions are real pixels on every monitor

            // Milo.exe --connect-claude / --disconnect-claude: edit Claude Code's hooks and exit (scripts can't click menus)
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
                return 0;
            }

            // Milo.exe --voice-test: speaker → mic → transcription round trip, results in %APPDATA%\Milo\voice-test.txt
            if (Array.IndexOf(argv, "--voice-test") >= 0) { VoiceSelfTest.Run(); return 0; }

            bool first;
            using (var mutex = new Mutex(true, @"Local\Milo.DesktopPet", out first))
            using (var poke = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Milo.DesktopPet.SayHi"))
            {
                if (!first) { poke.Set(); return 0; }   // already running: just make that Milo say hi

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
            return 0;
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
