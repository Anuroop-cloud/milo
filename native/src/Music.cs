// Music.cs — lets Milo hear that music is playing.
//   • loudness: Windows Core Audio's peak meter on the default speakers (the same meter as the volume mixer's bars)
//   • what's playing: Spotify's window title is "Artist - Song" while playing and just "Spotify…" when paused
// Nothing here records or sends audio; Milo only reads a single number (0..1) a few dozen times per second.
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Milo
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    class MMDeviceEnumeratorComObject { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);   // unused; keeps the vtable order
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate([MarshalAs(UnmanagedType.LPStruct)] Guid iid, int clsCtx, IntPtr activationParams,
                                   [MarshalAs(UnmanagedType.IUnknown)] out object iface);
    }

    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioMeterInformation
    {
        [PreserveSig] int GetPeakValue(out float peak);
    }

    public class MusicSense
    {
        IAudioMeterInformation meter;
        double reinitAt;

        /// <summary>Current output peak 0..1 (0 if no device). Re-attaches every 10 s so plugging in headphones just works.</summary>
        public float Peak(double now)
        {
            try
            {
                if (meter == null || now >= reinitAt)
                {
                    reinitAt = now + 10;
                    if (meter != null) { Marshal.ReleaseComObject(meter); meter = null; }
                    var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
                    IMMDevice dev;
                    if (en.GetDefaultAudioEndpoint(0 /* eRender */, 1 /* eMultimedia */, out dev) != 0 || dev == null) return 0;
                    object o;
                    if (dev.Activate(typeof(IAudioMeterInformation).GUID, 23 /* CLSCTX_ALL */, IntPtr.Zero, out o) != 0) return 0;
                    meter = (IAudioMeterInformation)o;
                    Marshal.ReleaseComObject(dev); Marshal.ReleaseComObject(en);
                }
                float p;
                return meter.GetPeakValue(out p) == 0 ? p : 0;
            }
            catch { meter = null; reinitAt = now + 10; return 0; }
        }

        /// <summary>"Artist - Song" if Spotify is playing, else null.</summary>
        public static string NowPlaying()
        {
            Process[] ps;
            try { ps = Process.GetProcessesByName("Spotify"); } catch { return null; }
            string playing = null;
            foreach (var p in ps)
            {
                try
                {
                    string t = p.MainWindowTitle;
                    if (!string.IsNullOrEmpty(t) && t.Contains(" - ") && !t.StartsWith("Spotify")) playing = t;
                }
                catch { }
                finally { p.Dispose(); }
            }
            return playing;
        }
    }
}
