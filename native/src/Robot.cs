// Robot.cs — the software side of a future desk robot: Milo robot protocol v0 (spec: native\ROBOT-PROTOCOL.md), the pure parts.
// Stage 9 is a handoff: there is no hardware yet and nothing in Milo uses this (no /robot, no serial port, no settings). A firmware
// developer builds the device from ROBOT-PROTOCOL.md; RobotSim.cs is an in-process fake device so the host side is tested today.
// Nothing here touches a serial port, a thread or the real clock: every class takes an IRobotTransport (bytes in/out, never
// blocking) and a Func<long> clock in milliseconds, so the tests drive it with an in-memory pipe and a fake clock.
//
// Layers, bottom up:
//   RobotJson / RobotCodec   one JSON object per line, strict parser (a firmware typo is dropped, not guessed at), compact ASCII
//                            writer that refuses to produce a line over the limit
//   RobotLineFramer          bytes → lines; LF or CRLF; an oversize line is dropped and counted, and we resync at the next LF
//   RobotSession             one connection: hello → hello_ack (version + capabilities), 1 s heartbeats, offline after exactly
//                            3 s without a valid line, commands with ids and ack/nack/timeout, capability gating, sensor intake
// Later (see ROBOT-PROTOCOL.md "Open questions"): a SerialPort transport, port discovery, reconnect, /robot, Pet.cs wiring.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Milo
{
    // ====================================================================== constants of protocol v0 (keep in step with ROBOT-PROTOCOL.md)
    public static class RobotProtocol
    {
        public const int Version = 0;
        public const int Baud = 115200;                 // 8N1, no flow control
        public const int MaxLineBytes = 255;            // a whole line, counting its LF (and a CR before it): fits a 256-byte buffer + NUL
        public const int HeartbeatMs = 1000;            // each side sends hb at least this often once the handshake is done
        public const int OfflineMs = 3000;              // the peer is offline after exactly this long without a valid line
        public const int CommandTimeoutMs = 1000;       // no ack/nack by then = timeout
        public const int HelloRetryMs = 1000;           // hello is repeated (only hello) while waiting for hello_ack
        public const int ConnectTimeoutMs = 3000;       // a port you named: three hellos
        public const int ProbeTimeoutMs = 2000;         // discovery, per port: two hellos (boards that reset on open need ~1-2 s)
        public const int MaxInFlight = 4;               // commands awaiting ack/nack
        public const int StateMinGapMs = 250;           // mood updates: at most 4 a second ...
        public const int StateRefreshMs = 5000;         // ... and the current one again every 5 s
        public const int SeqMod = 65536;                // seq and command ids wrap at 16 bits
        public const int PanMin = -90, PanMax = 90, TiltMin = -45, TiltMax = 45;     // degrees, 0 = straight ahead / level
        public const int BeepMinHz = 200, BeepMaxHz = 4000, BeepMinMs = 10, BeepMaxMs = 300;
        public const int MaxDeviceId = 32, MaxFirmware = 16, MaxCaps = 16;

        public static readonly string[] KnownCaps = { "face", "leds", "servo_pan", "servo_tilt", "buzzer", "touch", "light", "distance", "imu" };
        public static readonly string[] States = { "idle", "thinking", "working", "needs_you", "done", "error", "focus", "happy", "sleep" };
        public static readonly string[] Faces = { "idle", "happy", "love", "wow", "sleepy", "thinking", "working", "focus", "done", "sad", "error" };
        public static readonly string[] LedPatterns = { "off", "solid", "breathe", "blink", "rainbow" };
        public static readonly string[] ImuEvents = { "tap", "shake", "tilt" };

        // nack error codes (strings on the wire: readable in a serial monitor)
        public const string ErrBadMsg = "bad_msg";            // a field is missing or has the wrong type
        public const string ErrUnknownType = "unknown_type";  // a message with an id whose type the device doesn't know
        public const string ErrUnsupported = "unsupported";   // a command for a capability the device didn't advertise
        public const string ErrRange = "range";               // a value outside the allowed range / list
        public const string ErrBusy = "busy";                 // can't do it right now (e.g. still moving); try again later
        public const string ErrInternal = "internal";         // anything else on the device
        public static readonly string[] ErrorCodes = { ErrBadMsg, ErrUnknownType, ErrUnsupported, ErrRange, ErrBusy, ErrInternal };

        static readonly Regex PortRx = new Regex(@"^COM[1-9][0-9]{0,2}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>COM1..COM999 (what /robot connect and the RobotPort setting accept). Normalized to upper case, else null.</summary>
        public static string NormalizePort(string s)
        {
            s = (s ?? "").Trim();
            return PortRx.IsMatch(s) ? s.ToUpperInvariant() : null;
        }

        /// <summary>The capability a host→device command needs; null = not a command.</summary>
        public static string CapFor(string type)
        {
            switch (type)
            {
                case "face": return "face";
                case "leds": return "leds";
                case "pan": return "servo_pan";
                case "tilt": return "servo_tilt";
                case "beep": return "buzzer";
            }
            return null;
        }

        /// <summary>The capability a device→host sensor line belongs to; null = not a sensor line.</summary>
        public static string SensorCap(string type)
        {
            switch (type)
            {
                case "touch": return "touch";
                case "light": return "light";
                case "dist": return "distance";
                case "imu": return "imu";
            }
            return null;
        }

        public static int Clamp(long v, int lo, int hi) { return v < lo ? lo : v > hi ? hi : (int)v; }
    }

    // ====================================================================== one message: "t" (type), "seq", then fields in order
    public sealed class RobotMsg
    {
        public string Type;
        public long Seq = -1;    // -1 = not set (the sender fills it in)
        readonly List<KeyValuePair<string, object>> fields = new List<KeyValuePair<string, object>>();

        public RobotMsg(string type) { Type = type; }

        public RobotMsg Set(string key, object value)
        {
            for (int i = 0; i < fields.Count; i++)
                if (fields[i].Key == key) { fields[i] = new KeyValuePair<string, object>(key, value); return this; }
            fields.Add(new KeyValuePair<string, object>(key, value));
            return this;
        }

        public IList<KeyValuePair<string, object>> Fields { get { return fields; } }
        public bool Has(string key) { return fields.Any(f => f.Key == key); }
        public object Get(string key) { foreach (var f in fields) if (f.Key == key) return f.Value; return null; }
        public string Str(string key) { return Get(key) as string; }

        /// <summary>An integer field (a JSON number with no fraction). False for anything else.</summary>
        public bool Int(string key, out long v)
        {
            var o = Get(key);
            if (o is long) { v = (long)o; return true; }
            if (o is int) { v = (int)o; return true; }
            v = 0; return false;
        }

        public bool? Bool(string key) { var o = Get(key); return o is bool ? (bool?)(bool)o : null; }
        public IList List(string key) { return Get(key) as IList; }
        public long Id { get { long v; return Int("id", out v) ? v : -1; } }
    }

    // ====================================================================== strict JSON for one short line
    public static class RobotJson
    {
        public const int MaxDepth = 3, MaxNodes = 64;

        /// <summary>Parses exactly one JSON value (objects become Dictionary, arrays List, integers long, other numbers double).</summary>
        public static object Parse(string s, out string error)
        {
            var p = new P { S = s ?? "" };
            try
            {
                p.Ws();
                object v = p.Value(0);
                p.Ws();
                if (p.I != p.S.Length) throw new FormatException("junk after the value");
                error = null;
                return v;
            }
            catch (FormatException e) { error = e.Message; return null; }
        }

        sealed class P
        {
            public string S; public int I, Nodes;

            public void Ws() { while (I < S.Length && (S[I] == ' ' || S[I] == '\t')) I++; }
            char Peek() { if (I >= S.Length) throw new FormatException("unexpected end"); return S[I]; }
            void Expect(char c) { if (Peek() != c) throw new FormatException("expected '" + c + "' at " + I); I++; }

            public object Value(int depth)
            {
                if (++Nodes > MaxNodes) throw new FormatException("too many values");
                char c = Peek();
                if (c == '{') return Obj(depth + 1);
                if (c == '[') return Arr(depth + 1);
                if (c == '"') return Str();
                if (c == '-' || (c >= '0' && c <= '9')) return Num();
                if (Word("true")) return true;
                if (Word("false")) return false;
                if (Word("null")) return null;
                throw new FormatException("unexpected '" + c + "' at " + I);
            }

            bool Word(string w)
            {
                if (string.CompareOrdinal(S, I, w, 0, w.Length) != 0) return false;
                I += w.Length; return true;
            }

            Dictionary<string, object> Obj(int depth)
            {
                if (depth > MaxDepth) throw new FormatException("nested too deep");
                var d = new Dictionary<string, object>(StringComparer.Ordinal);
                Expect('{'); Ws();
                if (Peek() == '}') { I++; return d; }
                while (true)
                {
                    Ws();
                    if (Peek() != '"') throw new FormatException("expected a key at " + I);
                    string k = Str();
                    Ws(); Expect(':'); Ws();
                    object v = Value(depth);
                    if (d.ContainsKey(k)) throw new FormatException("duplicate key " + k);
                    d[k] = v;
                    Ws();
                    char c = Peek(); I++;
                    if (c == '}') return d;
                    if (c != ',') throw new FormatException("expected ',' or '}' at " + (I - 1));
                }
            }

            List<object> Arr(int depth)
            {
                if (depth > MaxDepth) throw new FormatException("nested too deep");
                var l = new List<object>();
                Expect('['); Ws();
                if (Peek() == ']') { I++; return l; }
                while (true)
                {
                    Ws(); l.Add(Value(depth)); Ws();
                    char c = Peek(); I++;
                    if (c == ']') return l;
                    if (c != ',') throw new FormatException("expected ',' or ']' at " + (I - 1));
                }
            }

            string Str()
            {
                Expect('"');
                var sb = new StringBuilder();
                while (true)
                {
                    char c = Peek(); I++;
                    if (c == '"') return sb.ToString();
                    if (c < 0x20) throw new FormatException("control character in a string");
                    if (c != '\\') { sb.Append(c); continue; }
                    char e = Peek(); I++;
                    switch (e)
                    {
                        case '"': sb.Append('"'); break;
                        case '\\': sb.Append('\\'); break;
                        case '/': sb.Append('/'); break;
                        case 'b': sb.Append('\b'); break;
                        case 'f': sb.Append('\f'); break;
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u':
                            if (I + 4 > S.Length) throw new FormatException("short \\u escape");
                            int cp;
                            if (!int.TryParse(S.Substring(I, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out cp)) throw new FormatException("bad \\u escape");
                            sb.Append((char)cp); I += 4; break;
                        default: throw new FormatException("bad escape \\" + e);
                    }
                }
            }

            object Num()
            {
                int start = I;
                if (S[I] == '-') I++;
                if (I >= S.Length || !char.IsDigit(S[I])) throw new FormatException("bad number");
                if (S[I] == '0' && I + 1 < S.Length && char.IsDigit(S[I + 1])) throw new FormatException("leading zero");
                while (I < S.Length && S[I] >= '0' && S[I] <= '9') I++;
                bool integral = true;
                if (I < S.Length && S[I] == '.')
                {
                    integral = false; I++;
                    int d0 = I;
                    while (I < S.Length && S[I] >= '0' && S[I] <= '9') I++;
                    if (I == d0) throw new FormatException("bad fraction");
                }
                if (I < S.Length && (S[I] == 'e' || S[I] == 'E'))
                {
                    integral = false; I++;
                    if (I < S.Length && (S[I] == '+' || S[I] == '-')) I++;
                    int d0 = I;
                    while (I < S.Length && S[I] >= '0' && S[I] <= '9') I++;
                    if (I == d0) throw new FormatException("bad exponent");
                }
                string t = S.Substring(start, I - start);
                long l;
                if (integral && long.TryParse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out l)) return l;
                double d;
                if (!double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out d) || double.IsInfinity(d) || double.IsNaN(d)) throw new FormatException("number out of range");
                return d;
            }
        }

        /// <summary>Compact JSON, ASCII only (anything else as \uXXXX), so a line's length in bytes is its length in chars.</summary>
        public static void Write(StringBuilder sb, object v)
        {
            if (v == null) { sb.Append("null"); return; }
            var s = v as string;
            if (s != null) { WriteString(sb, s); return; }
            if (v is bool) { sb.Append((bool)v ? "true" : "false"); return; }
            if (v is int || v is long || v is short || v is byte || v is uint || v is ushort || v is sbyte)
            { sb.Append(Convert.ToInt64(v, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)); return; }
            if (v is double || v is float)
            {
                double d = Convert.ToDouble(v, CultureInfo.InvariantCulture);
                if (double.IsNaN(d) || double.IsInfinity(d)) throw new ArgumentException("not a JSON number");
                sb.Append(d.ToString("R", CultureInfo.InvariantCulture)); return;
            }
            var dict = v as IDictionary<string, object>;
            if (dict != null)
            {
                sb.Append('{'); bool first = true;
                foreach (var kv in dict) { if (!first) sb.Append(','); first = false; WriteString(sb, kv.Key); sb.Append(':'); Write(sb, kv.Value); }
                sb.Append('}'); return;
            }
            var list = v as IEnumerable;
            if (list != null)
            {
                sb.Append('['); bool first = true;
                foreach (var o in list) { if (!first) sb.Append(','); first = false; Write(sb, o); }
                sb.Append(']'); return;
            }
            throw new ArgumentException("can't write a " + v.GetType().Name);
        }

        static void WriteString(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                if (c == '"') sb.Append("\\\"");
                else if (c == '\\') sb.Append("\\\\");
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\r') sb.Append("\\r");
                else if (c == '\t') sb.Append("\\t");
                else if (c < 0x20 || c > 0x7E) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                else sb.Append(c);
            }
            sb.Append('"');
        }
    }

    // ====================================================================== message <-> line
    public static class RobotCodec
    {
        static readonly Regex TypeRx = new Regex("^[a-z][a-z0-9_]{0,15}$", RegexOptions.CultureInvariant);
        static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);

        /// <summary>The line without its LF; null if it would be too long (a sender never emits an oversize line).</summary>
        public static string Encode(RobotMsg m)
        {
            if (m == null || m.Type == null || !TypeRx.IsMatch(m.Type)) return null;
            var sb = new StringBuilder("{\"t\":");
            RobotJson.Write(sb, m.Type);
            if (m.Seq >= 0) sb.Append(",\"seq\":").Append(m.Seq.ToString(CultureInfo.InvariantCulture));
            foreach (var f in m.Fields)
            {
                if (f.Key == "t" || f.Key == "seq") continue;
                sb.Append(',');
                RobotJson.Write(sb, f.Key);
                sb.Append(':');
                RobotJson.Write(sb, f.Value);
            }
            sb.Append('}');
            return sb.Length + 1 <= RobotProtocol.MaxLineBytes ? sb.ToString() : null;   // + 1 for the LF
        }

        /// <summary>The bytes to write, LF included; null if too long.</summary>
        public static byte[] EncodeLine(RobotMsg m)
        {
            string s = Encode(m);
            return s == null ? null : Encoding.ASCII.GetBytes(s + "\n");
        }

        /// <summary>A line's bytes (no CR/LF) → message. Null + error for invalid UTF-8, bad JSON, no "t", or a bad "seq".</summary>
        public static RobotMsg Decode(byte[] line, out string error)
        {
            string s;
            try { s = StrictUtf8.GetString(line); }
            catch (DecoderFallbackException) { error = "not UTF-8"; return null; }
            return Decode(s, out error);
        }

        public static RobotMsg Decode(string line, out string error)
        {
            var o = RobotJson.Parse(line, out error) as Dictionary<string, object>;
            if (o == null) { if (error == null) error = "not a JSON object"; return null; }
            object t;
            if (!o.TryGetValue("t", out t) || !(t is string) || !TypeRx.IsMatch((string)t)) { error = "no valid \"t\""; return null; }
            var m = new RobotMsg((string)t);
            object seq;
            if (o.TryGetValue("seq", out seq))
            {
                if (!(seq is long) || (long)seq < 0 || (long)seq >= RobotProtocol.SeqMod) { error = "bad \"seq\""; return null; }
                m.Seq = (long)seq;
            }
            foreach (var kv in o) if (kv.Key != "t" && kv.Key != "seq") m.Set(kv.Key, kv.Value);
            error = null;
            return m;
        }
    }

    // ====================================================================== bytes -> lines (LF or CRLF), oversize dropped + resync
    public sealed class RobotLineFramer
    {
        readonly byte[] buf = new byte[RobotProtocol.MaxLineBytes - 1];   // everything before the LF
        int len;
        bool overflow;
        public int Oversize;      // lines dropped for being too long

        /// <summary>The complete lines in these bytes (without CR/LF). Blank lines are skipped. Partial lines wait for more bytes.</summary>
        public List<byte[]> Push(byte[] data, int off, int n)
        {
            var lines = new List<byte[]>();
            for (int i = off; i < off + n; i++)
            {
                byte b = data[i];
                if (b == (byte)'\n')
                {
                    if (overflow) { overflow = false; Oversize++; }
                    else
                    {
                        int l = len;
                        if (l > 0 && buf[l - 1] == (byte)'\r') l--;
                        if (l > 0) { var line = new byte[l]; Array.Copy(buf, line, l); lines.Add(line); }
                    }
                    len = 0;
                    continue;
                }
                if (overflow) continue;                           // skipping to the next LF
                if (len == buf.Length) { overflow = true; len = 0; continue; }
                buf[len++] = b;
            }
            return lines;
        }

        public void Reset() { len = 0; overflow = false; }
    }

    // ====================================================================== transports
    /// <summary>A byte pipe to a device. Neither call ever blocks for long; both are used from one thread at a time.</summary>
    public interface IRobotTransport : IDisposable
    {
        string Name { get; }
        /// <summary>Bytes available now: n > 0, 0 = nothing yet, -1 = closed / unplugged.</summary>
        int Read(byte[] buf, int off, int count);
        /// <summary>false = the transport is broken (the session goes offline).</summary>
        bool Write(byte[] data, int off, int count);
    }

    /// <summary>An in-memory stream pair: what one end writes, the other reads. Thread-safe. Used by the tests and the simulator.</summary>
    public static class RobotPipe
    {
        sealed class Shared { public readonly object Gate = new object(); public bool Closed; }

        sealed class End : IRobotTransport
        {
            readonly Shared sh; readonly Queue<byte> inbox = new Queue<byte>();
            public End Peer; public string Name { get; set; }
            public End(Shared s, string name) { sh = s; Name = name; }

            public int Read(byte[] buf, int off, int count)
            {
                lock (sh.Gate)
                {
                    if (inbox.Count == 0) return sh.Closed ? -1 : 0;
                    int n = 0;
                    while (n < count && inbox.Count > 0) buf[off + n++] = inbox.Dequeue();
                    return n;
                }
            }

            public bool Write(byte[] data, int off, int count)
            {
                lock (sh.Gate)
                {
                    if (sh.Closed) return false;
                    for (int i = 0; i < count; i++) Peer.inbox.Enqueue(data[off + i]);
                    return true;
                }
            }

            public void Dispose() { lock (sh.Gate) sh.Closed = true; }
        }

        public static void Create(string nameA, string nameB, out IRobotTransport a, out IRobotTransport b)
        {
            var sh = new Shared();
            var ea = new End(sh, nameA); var eb = new End(sh, nameB);
            ea.Peer = eb; eb.Peer = ea;
            a = ea; b = eb;
        }
    }

    // ====================================================================== what a session knows and produces
    public enum RobotState { Idle, Handshaking, Online, Mismatch, Failed, Offline, Closed }
    public enum RobotOutcome { Pending, Ack, Nack, Timeout, Refused }

    public sealed class RobotDeviceInfo
    {
        public int Version;
        public string DeviceId = "", Firmware = "";
        public string[] Caps = new string[0];
        public int PanMin = RobotProtocol.PanMin, PanMax = RobotProtocol.PanMax, TiltMin = RobotProtocol.TiltMin, TiltMax = RobotProtocol.TiltMax;
        public bool Has(string cap) { return cap != null && Array.IndexOf(Caps, cap) >= 0; }
    }

    /// <summary>A command in flight. Outcome is written by the session's thread and may be read from another one.</summary>
    public sealed class RobotCommand
    {
        public int Id;
        public string Type;
        public long SentAt, DoneAt;
        public string Error;      // the nack's error code, or why it was refused / timed out
        public string Detail;     // the nack's optional "msg"
        volatile RobotOutcome outcome;
        public RobotOutcome Outcome { get { return outcome; } set { outcome = value; } }
        public bool Done { get { return Outcome != RobotOutcome.Pending; } }
        public string Describe()
        {
            switch (Outcome)
            {
                case RobotOutcome.Ack: return "ack (" + (DoneAt - SentAt) + " ms)";
                case RobotOutcome.Nack: return "nack " + Error + (string.IsNullOrEmpty(Detail) ? "" : " (" + Detail + ")");
                case RobotOutcome.Timeout: return "no answer within " + RobotProtocol.CommandTimeoutMs + " ms";
                case RobotOutcome.Refused: return "not sent: " + Error;
            }
            return "waiting";
        }
    }

    public sealed class RobotSensor
    {
        public string Type;       // touch | light | dist | imu
        public bool On;           // touch
        public long Value;        // light: lux, dist: mm
        public int Ax, Ay, Az;    // imu, milli-g
        public string Event;      // imu: tap | shake | tilt (null = a plain sample)
        public long At;
    }

    // ====================================================================== command builders + the one validator both sides use
    public static class RobotCommands
    {
        static readonly Regex RgbRx = new Regex("^[0-9a-f]{6}$", RegexOptions.CultureInvariant);

        public static RobotMsg Face(string expression) { return new RobotMsg("face").Set("e", expression); }
        public static RobotMsg Leds(string rgb, string pattern) { return new RobotMsg("leds").Set("c", (rgb ?? "").TrimStart('#').ToLowerInvariant()).Set("p", pattern); }
        public static RobotMsg Pan(int degrees) { return new RobotMsg("pan").Set("a", RobotProtocol.Clamp(degrees, RobotProtocol.PanMin, RobotProtocol.PanMax)); }
        public static RobotMsg Tilt(int degrees) { return new RobotMsg("tilt").Set("a", RobotProtocol.Clamp(degrees, RobotProtocol.TiltMin, RobotProtocol.TiltMax)); }
        public static RobotMsg Beep(int hz, int ms)
        {
            return new RobotMsg("beep").Set("hz", RobotProtocol.Clamp(hz, RobotProtocol.BeepMinHz, RobotProtocol.BeepMaxHz))
                                       .Set("ms", RobotProtocol.Clamp(ms, RobotProtocol.BeepMinMs, RobotProtocol.BeepMaxMs));
        }

        /// <summary>null = a well-formed command within range for this device; else the nack error code it deserves.</summary>
        public static string Validate(RobotMsg m, RobotDeviceInfo dev)
        {
            long a, b;
            switch (m.Type)
            {
                case "face":
                    if (m.Str("e") == null) return RobotProtocol.ErrBadMsg;
                    return Array.IndexOf(RobotProtocol.Faces, m.Str("e")) >= 0 ? null : RobotProtocol.ErrRange;
                case "leds":
                    if (m.Str("c") == null || m.Str("p") == null) return RobotProtocol.ErrBadMsg;
                    if (!RgbRx.IsMatch(m.Str("c"))) return RobotProtocol.ErrBadMsg;
                    return Array.IndexOf(RobotProtocol.LedPatterns, m.Str("p")) >= 0 ? null : RobotProtocol.ErrRange;
                case "pan":
                    if (!m.Int("a", out a)) return RobotProtocol.ErrBadMsg;
                    return a >= dev.PanMin && a <= dev.PanMax ? null : RobotProtocol.ErrRange;
                case "tilt":
                    if (!m.Int("a", out a)) return RobotProtocol.ErrBadMsg;
                    return a >= dev.TiltMin && a <= dev.TiltMax ? null : RobotProtocol.ErrRange;
                case "beep":
                    if (!m.Int("hz", out a) || !m.Int("ms", out b)) return RobotProtocol.ErrBadMsg;
                    return a >= RobotProtocol.BeepMinHz && a <= RobotProtocol.BeepMaxHz && b >= RobotProtocol.BeepMinMs && b <= RobotProtocol.BeepMaxMs ? null : RobotProtocol.ErrRange;
            }
            return RobotProtocol.ErrUnknownType;
        }

        /// <summary>A sensor line → reading, or null if its fields are wrong (counted as malformed by the receiver).</summary>
        public static RobotSensor ParseSensor(RobotMsg m, long now)
        {
            var s = new RobotSensor { Type = m.Type, At = now };
            long v;
            switch (m.Type)
            {
                case "touch":
                    var on = m.Bool("on");
                    if (on == null) return null;
                    s.On = on.Value; return s;
                case "light":
                    if (!m.Int("lux", out v) || v < 0 || v > 200000) return null;
                    s.Value = v; return s;
                case "dist":
                    if (!m.Int("mm", out v) || v < 0 || v > 10000) return null;
                    s.Value = v; return s;
                case "imu":
                    bool any = false;
                    if (m.Has("ax") || m.Has("ay") || m.Has("az"))
                    {
                        long x, y, z;
                        if (!m.Int("ax", out x) || !m.Int("ay", out y) || !m.Int("az", out z)) return null;
                        if (Math.Abs(x) > 16000 || Math.Abs(y) > 16000 || Math.Abs(z) > 16000) return null;
                        s.Ax = (int)x; s.Ay = (int)y; s.Az = (int)z; any = true;
                    }
                    if (m.Has("ev"))
                    {
                        if (Array.IndexOf(RobotProtocol.ImuEvents, m.Str("ev")) < 0) return null;
                        s.Event = m.Str("ev"); any = true;
                    }
                    return any ? s : null;
            }
            return null;
        }
    }

    // ====================================================================== one connection, host side
    public sealed class RobotSession
    {
        readonly IRobotTransport t;
        readonly Func<long> now;
        readonly int handshakeMs;
        readonly RobotLineFramer framer = new RobotLineFramer();
        readonly byte[] rbuf = new byte[512];
        readonly Dictionary<int, RobotCommand> pending = new Dictionary<int, RobotCommand>();
        readonly Queue<RobotSensor> sensors = new Queue<RobotSensor>();
        int seqOut, nextId = 1;
        long peerSeq = -1, startedAt, lastHelloAt, lastRx, lastHbAt;

        public RobotState State { get; private set; }
        public string Error { get; private set; }            // why it failed / went offline / mismatched
        public RobotDeviceInfo Device { get; private set; }  // after hello_ack (also on a mismatch, for the error message)
        public string HostName = "milo", HostVersion = "1.0.0";
        public Action<string, string> Trace;                  // (">" sent | "<" received, line) for --robot-sim style logs
        // counters (the session's thread writes them; other threads read a copy via RobotSnapshot)
        public int LinesIn, LinesOut, Malformed, Unknown, Lost, Late, Refused, SensorsIn;
        public int Oversize { get { return framer.Oversize; } }
        public string Port { get { return t.Name; } }
        public int InFlight { get { return pending.Count; } }

        public RobotSession(IRobotTransport transport, Func<long> clock, int handshakeTimeoutMs = RobotProtocol.ConnectTimeoutMs)
        {
            if (transport == null) throw new ArgumentNullException("transport");
            t = transport; now = clock; handshakeMs = handshakeTimeoutMs;
            State = RobotState.Idle;
        }

        public bool Online { get { return State == RobotState.Online; } }

        /// <summary>Sends hello. Only hello is ever written until the device has answered hello_ack.</summary>
        public void Start()
        {
            if (State != RobotState.Idle) return;
            State = RobotState.Handshaking;
            startedAt = now();
            SendHello();
        }

        void SendHello()
        {
            lastHelloAt = now();
            Write(new RobotMsg("hello").Set("v", RobotProtocol.Version).Set("host", HostName).Set("hv", HostVersion));
        }

        /// <summary>Reads what arrived, handles it, then the clock: hello retries, handshake timeout, heartbeats, command timeouts, offline.</summary>
        public void Pump()
        {
            if (State != RobotState.Handshaking && State != RobotState.Online) return;
            int budget = 8192;   // per call, so a firehose can't starve the rest of the loop
            while (budget > 0)
            {
                int n;
                try { n = t.Read(rbuf, 0, rbuf.Length); } catch { n = -1; }
                if (n < 0) { GoOffline("the port closed (unplugged?)"); return; }
                if (n == 0) break;
                budget -= n;
                foreach (var line in framer.Push(rbuf, 0, n))
                {
                    Handle(line);
                    if (State != RobotState.Handshaking && State != RobotState.Online) return;
                }
            }
            long ts = now();
            if (State == RobotState.Handshaking)
            {
                if (ts - startedAt >= handshakeMs) { State = RobotState.Failed; Error = "no hello_ack within " + handshakeMs + " ms"; return; }
                if (ts - lastHelloAt >= RobotProtocol.HelloRetryMs) SendHello();
                return;
            }
            if (ts - lastRx >= RobotProtocol.OfflineMs) { GoOffline("no line from the robot for " + RobotProtocol.OfflineMs / 1000 + " s"); return; }
            foreach (var c in pending.Values.Where(c => ts - c.SentAt >= RobotProtocol.CommandTimeoutMs).ToList())
            {
                pending.Remove(c.Id);
                c.DoneAt = ts; c.Error = "timeout"; c.Outcome = RobotOutcome.Timeout;
            }
            if (ts - lastHbAt >= RobotProtocol.HeartbeatMs) { lastHbAt = ts; Write(new RobotMsg("hb")); }
        }

        void Handle(byte[] line)
        {
            string err;
            var m = RobotCodec.Decode(line, out err);
            if (Trace != null) Trace("<", Encoding.UTF8.GetString(line));
            if (m == null) { Malformed++; return; }
            long ts = now();
            if (State == RobotState.Handshaking)
            {
                if (m.Type != "hello_ack") return;   // a device talking before the handshake: not liveness, not an answer
                Device = ParseInfo(m);
                LinesIn++; lastRx = ts; lastHbAt = ts; peerSeq = m.Seq;
                if (!m.Has("v") || Device.Version != RobotProtocol.Version)
                {
                    State = RobotState.Mismatch;
                    Error = m.Has("v") ? "the robot speaks protocol v" + Device.Version + "; this Milo speaks v" + RobotProtocol.Version
                                       : "the robot didn't say which protocol version it speaks (hello_ack without \"v\")";
                    return;
                }
                State = RobotState.Online;
                return;
            }

            LinesIn++; lastRx = ts;
            if (m.Seq >= 0)
            {
                if (peerSeq >= 0)
                {
                    long gap = ((m.Seq - peerSeq - 1) % RobotProtocol.SeqMod + RobotProtocol.SeqMod) % RobotProtocol.SeqMod;
                    if (gap > 0 && gap < 1000) Lost += (int)gap;   // a huge "gap" is a device restart, not loss
                }
                peerSeq = m.Seq;
            }
            switch (m.Type)
            {
                case "hb": case "hello_ack": return;
                case "ack":
                case "nack":
                    RobotCommand c;
                    long id = m.Id;
                    if (id < 0 || id >= RobotProtocol.SeqMod || !pending.TryGetValue((int)id, out c)) { Late++; return; }
                    pending.Remove((int)id);
                    c.DoneAt = ts;
                    if (m.Type == "nack") { c.Error = Clip(m.Str("err"), 24) ?? "nack"; c.Detail = Clip(m.Str("msg"), 80); c.Outcome = RobotOutcome.Nack; }
                    else c.Outcome = RobotOutcome.Ack;
                    return;
            }
            string cap = RobotProtocol.SensorCap(m.Type);
            if (cap == null) { Unknown++; return; }              // a newer device's message: ignored (compatibility rule)
            if (!Device.Has(cap)) { Unknown++; return; }          // only sensors it advertised
            var s = RobotCommands.ParseSensor(m, ts);
            if (s == null) { Malformed++; return; }
            SensorsIn++;
            if (sensors.Count < 64) sensors.Enqueue(s);          // the host drains this every loop; never grows without bound
        }

        static RobotDeviceInfo ParseInfo(RobotMsg m)
        {
            var d = new RobotDeviceInfo();
            long v;
            d.Version = m.Int("v", out v) ? (int)Math.Max(int.MinValue, Math.Min(int.MaxValue, v)) : -1;
            d.DeviceId = Clip(Printable(m.Str("dev")), RobotProtocol.MaxDeviceId) ?? "";
            d.Firmware = Clip(Printable(m.Str("fw")), RobotProtocol.MaxFirmware) ?? "";
            var caps = m.List("caps");
            if (caps != null)
                d.Caps = caps.OfType<string>().Where(c => c.Length > 0 && c.Length <= 16).Distinct().Take(RobotProtocol.MaxCaps).ToArray();
            int lo, hi;
            if (Range(m.List("pan"), RobotProtocol.PanMin, RobotProtocol.PanMax, out lo, out hi)) { d.PanMin = lo; d.PanMax = hi; }
            if (Range(m.List("tilt"), RobotProtocol.TiltMin, RobotProtocol.TiltMax, out lo, out hi)) { d.TiltMin = lo; d.TiltMax = hi; }
            return d;
        }

        /// <summary>[min, max] narrowed to the protocol's range; false if absent or nonsense (then the protocol range applies).</summary>
        static bool Range(IList l, int pmin, int pmax, out int lo, out int hi)
        {
            lo = pmin; hi = pmax;
            if (l == null || l.Count != 2 || !(l[0] is long) || !(l[1] is long)) return false;
            long a = (long)l[0], b = (long)l[1];
            if (a > b) return false;
            lo = RobotProtocol.Clamp(a, pmin, pmax); hi = RobotProtocol.Clamp(b, pmin, pmax);
            return true;
        }

        static string Printable(string s) { return s == null ? null : new string(s.Where(c => c >= 0x20 && c < 0x7F).ToArray()); }
        static string Clip(string s, int n) { return s == null ? null : s.Length > n ? s.Substring(0, n) : s; }

        /// <summary>
        /// A command (RobotCommands.*). Refused without writing anything when offline, when the robot didn't advertise the capability,
        /// when MaxInFlight commands are waiting, or when a value is invalid. Pan/tilt are clamped to the robot's advertised range.
        /// </summary>
        public RobotCommand Send(RobotMsg cmd)
        {
            var c = new RobotCommand { Type = cmd != null ? cmd.Type : "?", SentAt = now() };
            if (cmd == null) return Refuse(c, "nothing to send");
            string cap = RobotProtocol.CapFor(cmd.Type);
            if (cap == null) return Refuse(c, "not a command");
            if (State != RobotState.Online) return Refuse(c, "the robot is offline");
            if (!Device.Has(cap)) return Refuse(c, RobotProtocol.ErrUnsupported + ": the robot didn't advertise " + cap);
            if (pending.Count >= RobotProtocol.MaxInFlight) return Refuse(c, RobotProtocol.ErrBusy + ": " + pending.Count + " commands still waiting");
            long a;
            if (cmd.Type == "pan" && cmd.Int("a", out a)) cmd.Set("a", RobotProtocol.Clamp(a, Device.PanMin, Device.PanMax));
            if (cmd.Type == "tilt" && cmd.Int("a", out a)) cmd.Set("a", RobotProtocol.Clamp(a, Device.TiltMin, Device.TiltMax));
            string bad = RobotCommands.Validate(cmd, Device);
            if (bad != null) return Refuse(c, bad);
            int id = NextId();
            cmd.Set("id", id);
            c.Id = id;
            if (!Write(cmd)) return Refuse(c, State == RobotState.Online ? "the line was too long" : "the port closed");
            pending[id] = c;
            return c;
        }

        RobotCommand Refuse(RobotCommand c, string why) { Refused++; c.Error = why; c.DoneAt = c.SentAt; c.Outcome = RobotOutcome.Refused; return c; }

        int NextId()
        {
            for (int i = 0; i < RobotProtocol.SeqMod; i++)
            {
                int id = nextId;
                nextId = nextId + 1 >= RobotProtocol.SeqMod ? 1 : nextId + 1;   // ids 1..65535; 0 is never used
                if (!pending.ContainsKey(id)) return id;
            }
            return 1;
        }

        /// <summary>Milo's mood (RobotProtocol.States). No id, no ack: the next one or the refresh replaces it. False when not online.</summary>
        public bool SendState(string state)
        {
            if (State != RobotState.Online || Array.IndexOf(RobotProtocol.States, state) < 0) return false;
            return Write(new RobotMsg("state").Set("s", state));
        }

        /// <summary>Sensor readings received since the last call (already checked against the advertised capabilities).</summary>
        public List<RobotSensor> TakeSensors()
        {
            var l = new List<RobotSensor>(sensors);
            sensors.Clear();
            return l;
        }

        bool Write(RobotMsg m)
        {
            m.Seq = seqOut;
            byte[] b = RobotCodec.EncodeLine(m);
            if (b == null) return false;                  // never put an oversize line on the wire (Send counts it as refused)
            bool ok;
            try { ok = t.Write(b, 0, b.Length); } catch { ok = false; }
            if (!ok) { GoOffline("couldn't write to the port"); return false; }
            seqOut = (seqOut + 1) % RobotProtocol.SeqMod;
            LinesOut++;
            if (Trace != null) Trace(">", Encoding.ASCII.GetString(b, 0, b.Length - 1));
            return true;
        }

        void GoOffline(string why)
        {
            if (State == RobotState.Handshaking) { State = RobotState.Failed; Error = why; return; }
            State = RobotState.Offline; Error = why;
            long ts = now();
            foreach (var c in pending.Values) { c.DoneAt = ts; c.Error = "offline"; c.Outcome = RobotOutcome.Timeout; }
            pending.Clear();
        }

        /// <summary>Ends the session and closes the transport. Safe to call twice.</summary>
        public void Close()
        {
            if (State == RobotState.Online || State == RobotState.Handshaking || State == RobotState.Idle) { State = RobotState.Closed; if (Error == null) Error = "closed"; }
            foreach (var c in pending.Values) { c.Error = "closed"; c.Outcome = RobotOutcome.Timeout; }
            pending.Clear();
            try { t.Dispose(); } catch { }
        }
    }

}
