// Voice.cs — push-to-talk speech-to-text and spoken replies, behind swappable providers (like Providers.cs does for chat).
//
// Cost design (audio is billed by the second, so every second we DON'T send is money saved):
//   • Nothing listens until you hold the key. No wake word, no always-on mic, no streaming: one short clip per question.
//   • The clip is trimmed locally (silence at both ends removed by a free energy check) before upload; a clip with
//     no speech in it is never sent at all. Max 30 s per clip.
//   • 16 kHz mono 16-bit: the smallest format the models accept without losing accuracy, so uploads stay tiny.
//   • Only the transcript text goes to the brain, exactly like a typed question. Audio never enters the chat context.
//   • Milo only speaks when you spoke to him (voice in → voice out). Typed questions get typed answers.
//   • Spoken answers are asked to be shorter (fewer output tokens AND fewer seconds of speech to pay for).
//   • Spoken phrases are cached on disk, so a repeated phrase costs nothing the second time.
//   • Every audio call is metered in dollars and counts against the same daily budget as chat. Over budget, or if the
//     cloud voice fails, Milo falls back to the free built-in Windows voice instead of going quiet.
//
// To add a vendor (e.g. ElevenLabs): implement ISpeechToText or ITextToSpeech and register it in Voices.
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace Milo
{
    public interface ISpeechToText
    {
        string Id { get; }
        string DisplayName { get; }
        /// <summary>wav = 16 kHz mono 16-bit WAV. Returns the transcript; usd = what this call cost.</summary>
        string Transcribe(byte[] wav, string key, string model, out double usd);
    }

    public interface ITextToSpeech
    {
        string Id { get; }
        bool NeedsKey { get; }
        /// <summary>Returns a complete WAV file; usd = what this call cost (0 for local voices).</summary>
        byte[] Speak(string text, string key, string model, string voice, out double usd);
    }

    public static class Voices
    {
        public static readonly ISpeechToText[] Stt = { new OpenAIStt() };
        public static readonly ITextToSpeech[] Tts = { new OpenAITts(), new WindowsTts() };

        public static ISpeechToText FindStt(string id) { foreach (var p in Stt) if (string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) return p; return Stt[0]; }
        public static ITextToSpeech FindTts(string id) { foreach (var p in Tts) if (string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) return p; return Tts[0]; }

        // ------------------------------------------------------------------ WAV helpers
        public static byte[] Wav(byte[] pcm, int offset, int count, int rate)
        {
            var ms = new MemoryStream(44 + count);
            var w = new BinaryWriter(ms);
            w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + count); w.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
            w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
            w.Write(Encoding.ASCII.GetBytes("data")); w.Write(count); w.Write(pcm, offset, count);
            return ms.ToArray();
        }

        /// <summary>Seconds of audio in a PCM WAV (reads the header; falls back to 16 kHz mono 16-bit).</summary>
        public static double WavSeconds(byte[] wav)
        {
            try
            {
                int byteRate = BitConverter.ToInt32(wav, 28);
                for (int i = 12; i + 8 <= wav.Length;)
                {
                    string id = Encoding.ASCII.GetString(wav, i, 4); int len = BitConverter.ToInt32(wav, i + 4);
                    if (id == "data") return Math.Min(len, wav.Length - i - 8) / (double)byteRate;
                    i += 8 + len;
                }
            }
            catch { }
            return Math.Max(0, wav.Length - 44) / 32000.0;
        }

        /// <summary>
        /// Trims silence off both ends with a free local energy check (20 ms frames, threshold relative to the clip's own
        /// noise floor, 200 ms padding). Returns null when the clip has less than ~250 ms of speech: nothing is sent.
        /// </summary>
        public static byte[] TrimSilence(byte[] pcm, int rate, out double keptSeconds, out double rawSeconds)
        {
            int frame = rate / 50 * 2;                      // 20 ms of 16-bit samples, in bytes
            int n = pcm.Length / frame;
            rawSeconds = pcm.Length / 2.0 / rate; keptSeconds = 0;
            if (n < 10) return null;
            var rms = new double[n];
            for (int f = 0; f < n; f++)
            {
                double sum = 0;
                for (int i = f * frame; i < (f + 1) * frame; i += 2) { double s = BitConverter.ToInt16(pcm, i); sum += s * s; }
                rms[f] = Math.Sqrt(sum / (frame / 2));
            }
            var sorted = (double[])rms.Clone(); Array.Sort(sorted);
            double floor = sorted[n / 10];
            double thr = Math.Max(floor * 3.0, 350);        // ~ -40 dBFS minimum, so a silent room never counts as speech
            int first = -1, last = -1, voiced = 0;
            for (int f = 0; f < n; f++) if (rms[f] > thr) { if (first < 0) first = f; last = f; voiced++; }
            if (voiced < 12) return null;                   // < ~250 ms of speech: a click or a breath, not a question
            first = Math.Max(0, first - 10); last = Math.Min(n - 1, last + 10);
            int off = first * frame, len = (last - first + 1) * frame;
            keptSeconds = len / 2.0 / rate;
            return Wav(pcm, off, len, rate);
        }

        // ------------------------------------------------------------------ spoken-phrase cache
        static string CacheDir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Milo", "voice-cache"); } }

        static string CacheKey(string provider, string model, string voice, string text)
        {
            using (var sha = SHA1.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(provider + "|" + model + "|" + voice + "|" + text))).Replace("-", "").ToLowerInvariant();
        }

        public static byte[] CacheGet(string provider, string model, string voice, string text)
        {
            try { string p = Path.Combine(CacheDir, CacheKey(provider, model, voice, text) + ".wav"); if (File.Exists(p)) { File.SetLastAccessTimeUtc(p, DateTime.UtcNow); return File.ReadAllBytes(p); } }
            catch { }
            return null;
        }

        public static void CachePut(string provider, string model, string voice, string text, byte[] wav)
        {
            try
            {
                Directory.CreateDirectory(CacheDir);
                File.WriteAllBytes(Path.Combine(CacheDir, CacheKey(provider, model, voice, text) + ".wav"), wav);
                var files = new DirectoryInfo(CacheDir).GetFiles("*.wav");
                if (files.Length > 60)
                {
                    Array.Sort(files, (a, b) => a.LastAccessTimeUtc.CompareTo(b.LastAccessTimeUtc));
                    for (int i = 0; i < files.Length - 60; i++) try { files[i].Delete(); } catch { }
                }
            }
            catch { }
        }

        // ------------------------------------------------------------------ prices (dollars, for the daily budget)
        //   developers.openai.com/api/docs/pricing, Dec 2026:
        //   gpt-4o-mini-transcribe $1.25 in / $5.00 out per 1M tokens (≈ $0.003/min) · gpt-transcribe $0.0045/min · whisper-1 $0.006/min
        //   gpt-4o-mini-tts $0.60 per 1M text-in tokens + $12 per 1M audio-out tokens (≈ $0.015/min of speech, OpenAI's estimate)
        public static double SttDollars(string model, Dictionary<string, object> usage, double seconds)
        {
            if (usage != null && "tokens".Equals(Providers.Get(usage, "type")))
            {
                double tin = Convert.ToDouble(Providers.Get(usage, "input_tokens") ?? 0), tout = Convert.ToDouble(Providers.Get(usage, "output_tokens") ?? 0);
                if (model.StartsWith("gpt-4o-mini-transcribe")) return tin * 1.25 / 1e6 + tout * 5.0 / 1e6;
                if (model.StartsWith("gpt-4o-transcribe")) return tin * 2.50 / 1e6 + tout * 10.0 / 1e6;
            }
            if (usage != null && "duration".Equals(Providers.Get(usage, "type"))) seconds = Convert.ToDouble(Providers.Get(usage, "seconds") ?? seconds);
            double perMin = model == "gpt-transcribe" ? 0.0045 : model.StartsWith("gpt-4o-mini") ? 0.003 : 0.006;
            return seconds / 60.0 * perMin;
        }
    }

    // ====================================================================== OpenAI speech-to-text
    public class OpenAIStt : ISpeechToText
    {
        public string Id { get { return "openai"; } }
        public string DisplayName { get { return "OpenAI"; } }

        public string Transcribe(byte[] wav, string key, string model, out double usd)
        {
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
            string boundary = "milo" + Guid.NewGuid().ToString("N");
            var body = new MemoryStream();
            Action<string> put = s => { var b = Encoding.UTF8.GetBytes(s); body.Write(b, 0, b.Length); };
            put("--" + boundary + "\r\nContent-Disposition: form-data; name=\"model\"\r\n\r\n" + model + "\r\n");
            put("--" + boundary + "\r\nContent-Disposition: form-data; name=\"response_format\"\r\n\r\njson\r\n");
            put("--" + boundary + "\r\nContent-Disposition: form-data; name=\"file\"; filename=\"q.wav\"\r\nContent-Type: audio/wav\r\n\r\n");
            body.Write(wav, 0, wav.Length);
            put("\r\n--" + boundary + "--\r\n");
            byte[] payload = body.ToArray();

            var req = (HttpWebRequest)WebRequest.Create("https://api.openai.com/v1/audio/transcriptions");
            req.Method = "POST"; req.ContentType = "multipart/form-data; boundary=" + boundary;
            req.Headers["Authorization"] = "Bearer " + key;
            req.Timeout = 30000; req.ReadWriteTimeout = 30000; req.ContentLength = payload.Length;
            using (var s = req.GetRequestStream()) s.Write(payload, 0, payload.Length);
            var d = Http.ReadJson(req, "OpenAI");
            usd = Voices.SttDollars(model, Providers.Get(d, "usage") as Dictionary<string, object>, Voices.WavSeconds(wav));
            return ((Providers.Get(d, "text") as string) ?? "").Trim();
        }
    }

    // ====================================================================== OpenAI text-to-speech
    // Note: OpenAI shuts /v1/audio/speech models (gpt-4o-mini-tts, tts-1) down on 2027-01-06 and points to the Realtime API.
    // When that happens this provider starts failing and Milo falls back to WindowsTts automatically.
    public class OpenAITts : ITextToSpeech
    {
        public string Id { get { return "openai"; } }
        public bool NeedsKey { get { return true; } }

        public byte[] Speak(string text, string key, string model, string voice, out double usd)
        {
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;
            var json = new JavaScriptSerializer();
            // pcm = raw 24 kHz 16-bit mono: we wrap the header ourselves, so we know the exact length we're billed for.
            byte[] payload = Encoding.UTF8.GetBytes(json.Serialize(new Dictionary<string, object>
            { { "model", model }, { "voice", voice }, { "input", text }, { "response_format", "pcm" } }));
            var req = (HttpWebRequest)WebRequest.Create("https://api.openai.com/v1/audio/speech");
            req.Method = "POST"; req.ContentType = "application/json";
            req.Headers["Authorization"] = "Bearer " + key;
            req.Timeout = 30000; req.ReadWriteTimeout = 30000; req.ContentLength = payload.Length;
            using (var s = req.GetRequestStream()) s.Write(payload, 0, payload.Length);
            byte[] pcm = Http.ReadBytes(req, "OpenAI");
            double secs = pcm.Length / 48000.0;
            usd = (text.Length / 4.0) * 0.60 / 1e6 + secs / 60.0 * 0.015;
            return Voices.Wav(pcm, 0, pcm.Length - pcm.Length % 2, 24000);
        }
    }

    // ====================================================================== Windows built-in voice (free, offline)
    public class WindowsTts : ITextToSpeech
    {
        public string Id { get { return "windows"; } }
        public bool NeedsKey { get { return false; } }

        public byte[] Speak(string text, string key, string model, string voice, out double usd)
        {
            usd = 0;
            byte[] result = null; Exception err = null;
            var th = new Thread(delegate ()          // SAPI is happiest on its own thread
            {
                try
                {
                    using (var synth = new System.Speech.Synthesis.SpeechSynthesizer())
                    using (var ms = new MemoryStream())
                    {
                        try { synth.SelectVoiceByHints(System.Speech.Synthesis.VoiceGender.Neutral); } catch { }
                        synth.Rate = 1;
                        synth.SetOutputToWaveStream(ms);
                        synth.Speak(text);
                        synth.SetOutputToNull();
                        result = ms.ToArray();
                    }
                }
                catch (Exception e) { err = e; }
            }) { IsBackground = true };
            th.Start(); th.Join(30000);
            if (result == null) throw new InvalidOperationException("Windows voice failed: " + (err != null ? err.Message : "timeout"));
            return result;
        }
    }

    // ====================================================================== tiny HTTP helpers shared by the voice providers
    static class Http
    {
        public static Dictionary<string, object> ReadJson(HttpWebRequest req, string who)
        {
            string text = Encoding.UTF8.GetString(ReadBytes(req, who));
            try { return new JavaScriptSerializer().DeserializeObject(text) as Dictionary<string, object>; } catch { return null; }
        }

        public static byte[] ReadBytes(HttpWebRequest req, string who)
        {
            try
            {
                using (var res = (HttpWebResponse)req.GetResponse())
                using (var ms = new MemoryStream()) { res.GetResponseStream().CopyTo(ms); return ms.ToArray(); }
            }
            catch (WebException e)
            {
                var res = e.Response as HttpWebResponse;
                if (res == null) throw new InvalidOperationException("Couldn't reach " + who + " (" + e.Status + "). Am I offline?");
                string err;
                using (var rd = new StreamReader(res.GetResponseStream(), Encoding.UTF8)) err = rd.ReadToEnd();
                throw new InvalidOperationException(Brain.Explain((int)res.StatusCode, err));
            }
        }
    }

    // ====================================================================== microphone (winmm waveIn, 16 kHz mono 16-bit)
    /// <summary>
    /// Records only between Start() and Stop(). Nothing is kept or sent unless Stop() returns it.
    /// Level (0..1) is a live loudness value for the UI.
    /// </summary>
    public sealed class Recorder
    {
        public const int Rate = 16000;
        const int BufBytes = Rate * 2 / 10;            // 100 ms per buffer
        const int NBufs = 4;

        [StructLayout(LayoutKind.Sequential)]
        struct WAVEFORMATEX { public ushort wFormatTag, nChannels; public uint nSamplesPerSec, nAvgBytesPerSec; public ushort nBlockAlign, wBitsPerSample, cbSize; }
        [StructLayout(LayoutKind.Sequential)]
        struct WAVEHDR { public IntPtr lpData; public uint dwBufferLength, dwBytesRecorded; public IntPtr dwUser; public uint dwFlags, dwLoops; public IntPtr lpNext, reserved; }

        [DllImport("winmm.dll")] static extern int waveInOpen(out IntPtr h, uint dev, ref WAVEFORMATEX fmt, IntPtr cb, IntPtr inst, uint flags);
        [DllImport("winmm.dll")] static extern int waveInPrepareHeader(IntPtr h, IntPtr hdr, uint size);
        [DllImport("winmm.dll")] static extern int waveInUnprepareHeader(IntPtr h, IntPtr hdr, uint size);
        [DllImport("winmm.dll")] static extern int waveInAddBuffer(IntPtr h, IntPtr hdr, uint size);
        [DllImport("winmm.dll")] static extern int waveInStart(IntPtr h);
        [DllImport("winmm.dll")] static extern int waveInReset(IntPtr h);
        [DllImport("winmm.dll")] static extern int waveInClose(IntPtr h);
        [DllImport("winmm.dll")] static extern uint waveInGetNumDevs();

        public static bool HasMicrophone { get { try { return waveInGetNumDevs() > 0; } catch { return false; } } }

        public volatile float Level;
        public double MaxSeconds = 30;
        public event Action HitLimit;

        IntPtr h; IntPtr[] hdrs, datas; Thread pump; volatile bool running;
        readonly MemoryStream pcm = new MemoryStream();
        static readonly uint HdrSize = (uint)Marshal.SizeOf(typeof(WAVEHDR));

        public bool IsRecording { get { return running; } }

        public void Start()
        {
            if (running) return;
            var fmt = new WAVEFORMATEX { wFormatTag = 1, nChannels = 1, nSamplesPerSec = Rate, nAvgBytesPerSec = Rate * 2, nBlockAlign = 2, wBitsPerSample = 16 };
            int r = waveInOpen(out h, 0xFFFFFFFF /* WAVE_MAPPER = default mic */, ref fmt, IntPtr.Zero, IntPtr.Zero, 0);
            if (r != 0) throw new InvalidOperationException(r == 2 || r == 6 ? "I can't find a microphone." : "The microphone is busy or blocked (Windows Settings → Privacy → Microphone → let desktop apps use it). Code " + r + ".");
            pcm.SetLength(0);
            hdrs = new IntPtr[NBufs]; datas = new IntPtr[NBufs];
            for (int i = 0; i < NBufs; i++)
            {
                datas[i] = Marshal.AllocHGlobal(BufBytes);
                hdrs[i] = Marshal.AllocHGlobal((int)HdrSize);
                Marshal.StructureToPtr(new WAVEHDR { lpData = datas[i], dwBufferLength = BufBytes }, hdrs[i], false);
                waveInPrepareHeader(h, hdrs[i], HdrSize);
                waveInAddBuffer(h, hdrs[i], HdrSize);
            }
            running = true;
            waveInStart(h);
            pump = new Thread(Pump) { IsBackground = true, Name = "milo-mic" };
            pump.Start();
        }

        void Pump()
        {
            var buf = new byte[BufBytes];
            while (running)
            {
                Thread.Sleep(20);
                Drain(buf, true);
                if (pcm.Length >= MaxSeconds * Rate * 2) { var a = HitLimit; if (a != null) a(); return; }
            }
        }

        void Drain(byte[] buf, bool requeue)
        {
            lock (pcm)
                for (int i = 0; i < NBufs; i++)
                {
                    var hd = (WAVEHDR)Marshal.PtrToStructure(hdrs[i], typeof(WAVEHDR));
                    if ((hd.dwFlags & 1) == 0 /* WHDR_DONE */ || hd.dwBytesRecorded == 0) continue;
                    int n = (int)hd.dwBytesRecorded;
                    Marshal.Copy(datas[i], buf, 0, n);
                    pcm.Write(buf, 0, n);
                    double sum = 0; for (int j = 0; j + 1 < n; j += 2) { double s = BitConverter.ToInt16(buf, j); sum += s * s; }
                    Level = (float)Math.Min(1, Math.Sqrt(sum / Math.Max(1, n / 2)) / 6000.0);
                    hd.dwFlags &= ~1u; hd.dwBytesRecorded = 0;
                    Marshal.StructureToPtr(hd, hdrs[i], false);
                    if (requeue) waveInAddBuffer(h, hdrs[i], HdrSize);
                }
        }

        /// <summary>Stops the mic and returns the raw 16 kHz PCM captured (possibly empty). The mic is fully released.</summary>
        public byte[] Stop()
        {
            if (h == IntPtr.Zero) return new byte[0];
            running = false;
            if (pump != null && pump.ManagedThreadId != Thread.CurrentThread.ManagedThreadId) pump.Join(500);
            waveInReset(h);                              // returns the partly filled buffer as done
            Drain(new byte[BufBytes], false);
            for (int i = 0; i < NBufs; i++) { waveInUnprepareHeader(h, hdrs[i], HdrSize); Marshal.FreeHGlobal(hdrs[i]); Marshal.FreeHGlobal(datas[i]); }
            waveInClose(h); h = IntPtr.Zero; Level = 0;
            lock (pcm) return pcm.ToArray();
        }
    }

    // ====================================================================== speaker
    public static class Speaker
    {
        static System.Media.SoundPlayer player;
        static readonly object L = new object();

        /// <summary>Plays a WAV without blocking; returns its length in seconds. A new clip (or Stop) cuts the old one off.</summary>
        public static double Play(byte[] wav)
        {
            lock (L)
            {
                Stop();
                player = new System.Media.SoundPlayer(new MemoryStream(wav));
                player.Play();
                return Voices.WavSeconds(wav);
            }
        }

        public static void Stop() { lock (L) { if (player != null) { try { player.Stop(); } catch { } player.Dispose(); player = null; } } }
    }
}
