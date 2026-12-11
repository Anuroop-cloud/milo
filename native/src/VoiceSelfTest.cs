// VoiceSelfTest.cs — `Milo.exe --voice-test`: checks the whole voice path on this PC without anyone talking.
// Milo says a sentence out loud (cloud voice), records the room with the default mic while it plays, trims silence,
// transcribes what the mic heard, and also tries the free Windows voice. Costs well under a cent; logged to the budget.
using System;
using System.IO;
using System.Text;
using System.Threading;

namespace Milo
{
    static class VoiceSelfTest
    {
        public static void Run()
        {
            var log = new StringBuilder();
            Action<string> say = s => log.AppendLine(DateTime.Now.ToString("HH:mm:ss") + " " + s);
            var st = Settings.Load();
            try
            {
                string key = Brain.KeyFor("openai");
                say("openai key: " + (key != null ? "found" : "MISSING") + " · microphone present: " + Recorder.HasMicrophone);
                double usd; var t0 = DateTime.Now;
                byte[] cloud = null;
                try
                {
                    cloud = new OpenAITts().Speak("Hi, this is Milo testing my voice. Two commits are waiting to be pushed.", key, st.TtsModel, st.TtsVoice, out usd);
                    Usage.RecordAudio(Voices.WavSeconds(cloud), usd);
                    say("openai tts (" + st.TtsModel + "/" + st.TtsVoice + "): " + Voices.WavSeconds(cloud).ToString("0.00") + "s of speech, $" + usd.ToString("0.00000") + ", " + Ms(t0));
                }
                catch (Exception e) { say("openai tts FAILED: " + e.Message); }
                t0 = DateTime.Now;
                byte[] win = new WindowsTts().Speak("And this is my free Windows voice.", null, null, null, out usd);
                say("windows tts: " + Voices.WavSeconds(win).ToString("0.00") + "s of speech, $0, " + Ms(t0));

                byte[] clip = cloud ?? win;
                var rec = new Recorder { MaxSeconds = 20 };
                rec.Start();
                Thread.Sleep(700);
                double secs = Speaker.Play(clip);
                Thread.Sleep((int)(secs * 1000) + 1000);
                byte[] pcm = rec.Stop();
                double kept, raw;
                byte[] trimmed = Voices.TrimSilence(pcm, Recorder.Rate, out kept, out raw);
                say("mic recorded " + raw.ToString("0.00") + "s; after trimming silence: " + (trimmed == null ? "no speech detected (nothing would be sent)" : kept.ToString("0.00") + "s would be sent"));
                File.WriteAllBytes(Path.Combine(Dir, "voice-test-mic.wav"), Voices.Wav(pcm, 0, pcm.Length, Recorder.Rate));
                if (trimmed != null)
                {
                    t0 = DateTime.Now;
                    string text = new OpenAIStt().Transcribe(trimmed, key, st.SttModel, out usd);
                    Usage.RecordAudio(kept, usd);
                    say("transcribed (" + st.SttModel + "): \"" + text + "\" · $" + usd.ToString("0.00000") + ", " + Ms(t0));
                }
                // brain → voice: one real chat call in "spoken" mode, read aloud with whatever voice is available
                try
                {
                    Brain.Provider = Providers.Find(st.BrainProvider); Usage.SetModel(st.BrainModel);
                    t0 = DateTime.Now;
                    string answer = Brain.Ask(st.BrainModel, Brain.SystemPrompt(st.Name), Brain.QuestionPrompt("now: " + DateTime.Now.ToString("ddd d MMM, h:mm tt") + "\nrepos needing attention: milo|main|9+2|0/0|today|in progress", "what should I work on?", true), 110);
                    say("brain (" + st.BrainModel + ", spoken mode): \"" + answer + "\" · " + Ms(t0));
                    byte[] a;
                    try { a = new OpenAITts().Speak(answer, key, st.TtsModel, st.TtsVoice, out usd); Usage.RecordAudio(Voices.WavSeconds(a), usd); }
                    catch { a = new WindowsTts().Speak(answer, null, null, null, out usd); say("(cloud voice unavailable → read with the free Windows voice)"); }
                    Speaker.Play(a); Thread.Sleep((int)(Voices.WavSeconds(a) * 1000) + 300);
                }
                catch (Exception e) { say("brain FAILED: " + e.Message); }
                double k2, r2;
                say("3 s of pure silence → " + (Voices.TrimSilence(new byte[96000], 16000, out k2, out r2) == null ? "not sent ($0)" : "SENT (bug)"));
                Speaker.Play(win); Thread.Sleep((int)(Voices.WavSeconds(win) * 1000) + 300);
                say(Usage.Summary());
            }
            catch (Exception e) { say("FAILED: " + e); }
            try { Directory.CreateDirectory(Dir); File.WriteAllText(Path.Combine(Dir, "voice-test.txt"), log.ToString()); } catch { }
        }

        static string Dir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Milo"); } }
        static string Ms(DateTime t0) { return (DateTime.Now - t0).TotalMilliseconds.ToString("0") + " ms"; }
    }
}
