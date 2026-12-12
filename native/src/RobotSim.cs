// RobotSim.cs — a fake Milo robot: the DEVICE side of robot protocol v0 (ROBOT-PROTOCOL.md), so everything can be built and tested
// without hardware. It runs in-process over any IRobotTransport: a RobotPipe in the tests (later, possibly one end of a com0com
// virtual COM pair, once a serial transport exists).
//
// It behaves like well-written firmware should: silent until a hello, hello_ack with its version and capabilities, heartbeats every
// second while the host is online, the host offline after 3 s of silence (then quiet until the next hello), ack/nack for every
// command with an id, nack unsupported for capabilities it didn't advertise, range checks shared with the host (RobotCommands.Validate).
// Knobs (RobotSimOptions) make it misbehave on purpose: capabilities, latency, dropped lines, garbage lines, silence, ignoring
// commands, nacking everything, and speaking another protocol version.
// Single-threaded: call Tick() from one thread (the tests call it from their fake-clock loop).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Milo
{
    public sealed class RobotSimOptions
    {
        public string[] Caps = (string[])RobotProtocol.KnownCaps.Clone();
        public int Version = RobotProtocol.Version;  // != 0: the host must show a version mismatch
        public string DeviceId = "milo-sim-0001", Firmware = "sim-0.1";
        public int PanMin = RobotProtocol.PanMin, PanMax = RobotProtocol.PanMax, TiltMin = RobotProtocol.TiltMin, TiltMax = RobotProtocol.TiltMax;
        public int LatencyMs;                // every outgoing line is delivered this much later
        public int DropEvery;                // drop every Nth outgoing line (never hello_ack); 0 = off
        public double DropRate;              // drop outgoing lines at random with this probability (never hello_ack)
        public int GarbageEveryMs;           // while the host is online, a garbage line this often; 0 = off
        public bool Silent;                  // sends nothing at all (still reads)
        public long SilentAfterMs = -1;      // goes silent this long after the handshake; -1 = never
        public bool IgnoreCommands;          // never answers commands (the host must time them out)
        public string NackWith;              // nacks every valid command with this error code (e.g. "busy")
        public int Seed = 1;
    }

    public sealed class RobotSim
    {
        readonly IRobotTransport t;
        readonly Func<long> now;
        public readonly RobotSimOptions O;
        readonly Random rng;
        readonly RobotLineFramer framer = new RobotLineFramer();
        readonly byte[] rbuf = new byte[512];
        readonly List<KeyValuePair<long, byte[]>> outbox = new List<KeyValuePair<long, byte[]>>();
        readonly RobotDeviceInfo info;
        int seq, outCount, garbageKind;
        long lastRx, lastHb, lastGarbage, sessionAt = -1;

        // what a real robot would be showing (tests and the --robot-sim console read these)
        public bool HostOnline;
        public string HostState = "";
        public string Face = "idle", LedColor = "000000", LedPattern = "off";
        public int Pan, Tilt, Beeps;
        public int Hellos, Commands, Malformed, Dropped, Garbage, LinesOut;
        public int Oversize { get { return framer.Oversize; } }
        public bool Silent;
        public Action<string> Log;
        public bool Closed;

        public RobotSim(IRobotTransport transport, Func<long> clock, RobotSimOptions options = null)
        {
            t = transport; now = clock; O = options ?? new RobotSimOptions();
            rng = new Random(O.Seed);
            Silent = O.Silent;
            info = new RobotDeviceInfo { Version = O.Version, Caps = O.Caps ?? new string[0], DeviceId = O.DeviceId, Firmware = O.Firmware,
                                         PanMin = O.PanMin, PanMax = O.PanMax, TiltMin = O.TiltMin, TiltMax = O.TiltMax };
        }

        public bool Has(string cap) { return info.Has(cap); }

        /// <summary>Reads the host's lines, answers them, heartbeats, notices a silent host, and delivers lines whose latency has passed.</summary>
        public void Tick()
        {
            if (Closed) return;
            long ts = now();
            while (true)
            {
                int n;
                try { n = t.Read(rbuf, 0, rbuf.Length); } catch { n = -1; }
                if (n < 0) { Closed = true; return; }
                if (n == 0) break;
                foreach (var line in framer.Push(rbuf, 0, n)) Handle(line, ts);
            }
            if (HostOnline && ts - lastRx >= RobotProtocol.OfflineMs) { HostOnline = false; HostState = "offline"; Say("host offline (3 s without a line); waiting for hello"); }
            if (HostOnline && O.SilentAfterMs >= 0 && sessionAt >= 0 && ts - sessionAt >= O.SilentAfterMs && !Silent) { Silent = true; Say("going silent (knob)"); }
            if (HostOnline && ts - lastHb >= RobotProtocol.HeartbeatMs) { lastHb = ts; Emit(new RobotMsg("hb"), ts); }
            if (HostOnline && O.GarbageEveryMs > 0 && ts - lastGarbage >= O.GarbageEveryMs) { lastGarbage = ts; EmitGarbage(ts); }
            Flush(ts);
        }

        void Handle(byte[] line, long ts)
        {
            string err;
            var m = RobotCodec.Decode(line, out err);
            if (m == null) { Malformed++; return; }
            lastRx = ts;
            if (m.Type == "hello")
            {
                Hellos++;
                long v;
                bool same = m.Int("v", out v) && v == RobotProtocol.Version && O.Version == RobotProtocol.Version;
                seq = 0;   // a new session restarts seq
                var ack = new RobotMsg("hello_ack").Set("v", O.Version).Set("dev", O.DeviceId).Set("fw", O.Firmware).Set("caps", info.Caps);
                if (info.Has("servo_pan")) ack.Set("pan", new[] { O.PanMin, O.PanMax });
                if (info.Has("servo_tilt")) ack.Set("tilt", new[] { O.TiltMin, O.TiltMax });
                Emit(ack, ts);
                bool was = HostOnline;
                HostOnline = same;
                if (same) { lastHb = ts; lastGarbage = ts; if (!was) sessionAt = ts; Say("hello from " + (m.Str("host") ?? "?") + " " + (m.Str("hv") ?? "")); }
                else Say("hello for protocol v" + (m.Has("v") ? v.ToString(CultureInfo.InvariantCulture) : "?") + "; this device speaks v" + O.Version);
                return;
            }
            if (!HostOnline) return;   // nothing but hello opens a session
            if (m.Type == "hb") return;
            if (m.Type == "state")
            {
                string s = m.Str("s");
                if (s != null && Array.IndexOf(RobotProtocol.States, s) >= 0 && s != HostState) { HostState = s; Say("mood: " + s); }
                return;
            }
            long id = m.Id;
            string cap = RobotProtocol.CapFor(m.Type);
            if (cap == null) { if (id >= 0) Reply(id, RobotProtocol.ErrUnknownType, "no such message: " + m.Type, ts); return; }   // unknown without id: ignored
            if (id < 0) return;          // a command without an id can't be answered
            Commands++;
            if (O.IgnoreCommands) return;
            if (!info.Has(cap)) { Reply(id, RobotProtocol.ErrUnsupported, "no " + cap, ts); return; }
            if (O.NackWith != null) { Reply(id, O.NackWith, null, ts); return; }
            string bad = RobotCommands.Validate(m, info);
            if (bad != null) { Reply(id, bad, null, ts); return; }
            long a, b;
            switch (m.Type)
            {
                case "face": Face = m.Str("e"); Say("face " + Face); break;
                case "leds": LedColor = m.Str("c"); LedPattern = m.Str("p"); Say("leds #" + LedColor + " " + LedPattern); break;
                case "pan": m.Int("a", out a); Pan = (int)a; Say("pan " + Pan + "°"); break;
                case "tilt": m.Int("a", out a); Tilt = (int)a; Say("tilt " + Tilt + "°"); break;
                case "beep": m.Int("hz", out a); m.Int("ms", out b); Beeps++; Say("beep " + a + " Hz, " + b + " ms"); break;
            }
            Reply(id, null, null, ts);
        }

        void Reply(long id, string err, string msg, long ts)
        {
            var r = new RobotMsg(err == null ? "ack" : "nack").Set("id", id);
            if (err != null) r.Set("err", err);
            if (msg != null) r.Set("msg", msg);
            Emit(r, ts);
        }

        // ---------------------------------------------------------------- sensors (only when the host is online and the cap is advertised)
        public bool Touch(bool on) { return Sensor("touch", new RobotMsg("touch").Set("on", on)); }
        public bool Light(int lux) { return Sensor("light", new RobotMsg("light").Set("lux", lux)); }
        public bool Distance(int mm) { return Sensor("distance", new RobotMsg("dist").Set("mm", mm)); }
        public bool Imu(int ax, int ay, int az, string ev = null)
        {
            var m = new RobotMsg("imu").Set("ax", ax).Set("ay", ay).Set("az", az);
            if (ev != null) m.Set("ev", ev);
            return Sensor("imu", m);
        }

        bool Sensor(string cap, RobotMsg m)
        {
            if (!HostOnline || !info.Has(cap)) return false;
            Emit(m, now());
            return true;
        }

        /// <summary>Any message, as-is (tests: lines a buggy firmware would send, e.g. a sensor it never advertised).</summary>
        public void SendRaw(RobotMsg m) { Emit(m, now()); }

        void Emit(RobotMsg m, long ts)
        {
            m.Seq = seq;
            seq = (seq + 1) % RobotProtocol.SeqMod;     // a dropped line still uses its seq: that's how the host can count losses
            byte[] b = RobotCodec.EncodeLine(m);
            if (b == null) return;
            if (m.Type != "hello_ack")
            {
                outCount++;
                if ((O.DropEvery > 0 && outCount % O.DropEvery == 0) || (O.DropRate > 0 && rng.NextDouble() < O.DropRate)) { Dropped++; return; }
            }
            Queue(b, ts);
        }

        void EmitGarbage(long ts)
        {
            byte[] b;
            switch (garbageKind++ % 4)
            {
                case 0: b = Encoding.ASCII.GetBytes("garbage, not json\n"); break;
                case 1: b = Encoding.ASCII.GetBytes(new string('x', 300) + "\n"); break;
                case 2: b = Encoding.ASCII.GetBytes("{\"t\":\r\n"); break;
                default: b = new byte[] { 0xFF, 0xFE, 0x00, (byte)'\n' }; break;
            }
            Garbage++;
            Queue(b, ts);
        }

        void Queue(byte[] b, long ts)
        {
            if (Silent) return;
            outbox.Add(new KeyValuePair<long, byte[]>(ts + O.LatencyMs, b));
            Flush(ts);
        }

        void Flush(long ts)
        {
            while (outbox.Count > 0 && outbox[0].Key <= ts)
            {
                var b = outbox[0].Value;
                outbox.RemoveAt(0);
                bool ok;
                try { ok = t.Write(b, 0, b.Length); } catch { ok = false; }
                if (!ok) { Closed = true; outbox.Clear(); return; }
                LinesOut++;
            }
        }

        void Say(string s) { if (Log != null) Log(s); }
    }
}
