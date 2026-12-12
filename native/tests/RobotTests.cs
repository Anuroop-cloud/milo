// RobotTests.cs — robot protocol v0 (Robot.cs) against the in-process fake device (RobotSim.cs): codec and line limits, framer
// resync, handshake ok / version mismatch, capability gating, command ack/nack/timeout, and the offline timeout at exactly 3 s.
// Everything runs over an in-memory RobotPipe with a fake clock: no serial port, thread or real time is involved.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Milo.Tests
{
    static class RobotTests
    {
        sealed class Clock { public long Now; public long Get() { return Now; } }

        static RobotSession Connect(RobotSimOptions o, out RobotSim sim, out Clock clock)
        {
            IRobotTransport host, dev;
            RobotPipe.Create("host", "dev", out host, out dev);
            var c = new Clock();
            sim = new RobotSim(dev, c.Get, o);
            var s = new RobotSession(host, c.Get);
            s.Start();
            Run(c, s, sim, 50);
            clock = c;
            return s;
        }

        /// <summary>Advances the fake clock in 10 ms steps, ticking the device and the host session each step.</summary>
        static void Run(Clock c, RobotSession s, RobotSim sim, int ms)
        {
            for (int i = 0; i < ms; i += 10) { c.Now += 10; if (sim != null) sim.Tick(); s.Pump(); }
        }

        [Test]
        static void Codec_RoundTripsAndRefusesOversize()
        {
            var m = new RobotMsg("leds").Set("c", "20c0ff").Set("p", "solid").Set("id", 7);
            m.Seq = 3;
            string line = RobotCodec.Encode(m);
            Assert.Equal("{\"t\":\"leds\",\"seq\":3,\"c\":\"20c0ff\",\"p\":\"solid\",\"id\":7}", line, "compact, t and seq first");
            string err;
            var back = RobotCodec.Decode(line, out err);
            Assert.True(back != null && back.Type == "leds" && back.Seq == 3 && back.Id == 7 && back.Str("p") == "solid", "round trip: " + err);
            Assert.Equal("{\"t\":\"face\",\"e\":\"caf\\u00e9\"}", RobotCodec.Encode(new RobotMsg("face").Set("e", "café")), "non-ASCII is escaped");

            // the limit is 255 bytes counting the LF: 254 bytes of JSON is fine, 255 is never emitted
            int overhead = RobotCodec.Encode(new RobotMsg("x").Set("s", "")).Length;
            Assert.Equal(255, RobotCodec.EncodeLine(new RobotMsg("x").Set("s", new string('a', 254 - overhead))).Length, "254 + LF fits");
            Assert.True(RobotCodec.EncodeLine(new RobotMsg("x").Set("s", new string('a', 255 - overhead))) == null, "one byte more is refused");

            foreach (var bad in new[] { "[1]", "{\"seq\":1}", "{\"t\":\"hb\",\"seq\":-1}", "{\"t\":\"hb\",\"seq\":65536}", "{\"t\":\"hb\",\"t\":\"hb\"}",
                                        "{\"t\":\"hb\"} x", "{t:\"hb\"}", "{\"t\":\"hb\",\"a\":01}", "{\"t\":\"HB\"}", "{\"t\":\"hb\",\"a\":[[[[1]]]]}", "{\"t\":\"hb\"" })
                Assert.True(RobotCodec.Decode(bad, out err) == null, "rejected: " + bad);
            Assert.True(RobotCodec.Decode(new byte[] { (byte)'{', 0xFF, (byte)'}' }, out err) == null, "invalid UTF-8 rejected");
        }

        [Test]
        static void Framer_SplitsCrlfAndResyncsAfterOversize()
        {
            var f = new RobotLineFramer();
            var a = Encoding.ASCII.GetBytes("{\"t\":\"hb\"}\r\n{\"t\":");
            var lines = f.Push(a, 0, a.Length);
            Assert.Equal(1, lines.Count, "one complete line, the rest waits");
            Assert.Equal("{\"t\":\"hb\"}", Encoding.ASCII.GetString(lines[0]), "CR stripped");
            var b = Encoding.ASCII.GetBytes("\"ack\"}\n\n" + new string('x', 300) + "\n" + new string('y', 254) + "\n{\"t\":\"hb\"}\n");
            lines = f.Push(b, 0, b.Length);
            Assert.Equal(3, lines.Count, "split line joined, blank skipped, 300-byte line dropped, 254-byte line kept, next line fine");
            Assert.Equal("{\"t\":\"ack\"}", Encoding.ASCII.GetString(lines[0]), "joined across chunks");
            Assert.Equal(254, lines[1].Length, "254 bytes + LF is the maximum");
            Assert.Equal(1, f.Oversize, "the oversize line is counted");
        }

        [Test]
        static void Handshake_OkThenHeartbeatsAndGarbageIsCounted()
        {
            RobotSim sim; Clock c;
            var s = Connect(new RobotSimOptions { Caps = new[] { "face", "touch" }, GarbageEveryMs = 400 }, out sim, out c);
            Assert.Equal(RobotState.Online, s.State, "online: " + s.Error);
            Assert.True(sim.HostOnline, "the device sees the host");
            Assert.Equal("milo-sim-0001", s.Device.DeviceId, "device id");
            Assert.True(s.Device.Has("face") && !s.Device.Has("leds"), "capabilities from hello_ack");
            Run(c, s, sim, 5000);
            Assert.Equal(RobotState.Online, s.State, "heartbeats keep both sides online through the garbage");
            Assert.True(s.Malformed + s.Oversize >= 8, "garbage lines dropped and counted: " + s.Malformed + "/" + s.Oversize);
            Assert.True(s.SendState("thinking"), "mood sent");
            Run(c, s, sim, 20);
            Assert.Equal("thinking", sim.HostState, "the device got the mood");
            sim.Touch(true);
            Run(c, s, sim, 20);
            var t = s.TakeSensors();
            Assert.True(t.Count == 1 && t[0].Type == "touch" && t[0].On, "touch event arrives");
        }

        [Test]
        static void Handshake_VersionMismatchIsAClearErrorState()
        {
            RobotSim sim; Clock c;
            var s = Connect(new RobotSimOptions { Version = 1 }, out sim, out c);
            Assert.Equal(RobotState.Mismatch, s.State, "mismatch state");
            Assert.True(s.Error.Contains("v1") && s.Error.Contains("v0"), "says both versions: " + s.Error);
            int sent = s.LinesOut;
            Run(c, s, sim, 3000);
            Assert.Equal(sent, s.LinesOut, "nothing more is sent after a mismatch");
            Assert.True(s.Send(RobotCommands.Face("happy")).Outcome == RobotOutcome.Refused, "no commands either");
        }

        [Test]
        static void Handshake_NoAnswerSendsOnlyHelloThenFails()
        {
            RobotSim sim; Clock c;
            var s = Connect(new RobotSimOptions { Silent = true }, out sim, out c);
            Run(c, s, sim, RobotProtocol.ConnectTimeoutMs);
            Assert.Equal(RobotState.Failed, s.State, "no hello_ack = failed");
            Assert.Equal(3, sim.Hellos, "a hello per second for 3 s");
            Assert.Equal(3, s.LinesOut, "and nothing else");
        }

        [Test]
        static void Commands_GatedAckedNackedAndTimedOut()
        {
            RobotSim sim; Clock c;
            var s = Connect(new RobotSimOptions { Caps = new[] { "face", "servo_pan" }, PanMin = -30, PanMax = 30 }, out sim, out c);
            int before = s.LinesOut;
            var gated = s.Send(RobotCommands.Leds("ff0000", "solid"));
            Assert.True(gated.Outcome == RobotOutcome.Refused && gated.Error.StartsWith("unsupported"), "leds not advertised: refused");
            Assert.Equal(before, s.LinesOut, "and nothing was written");

            var face = s.Send(RobotCommands.Face("happy"));
            var pan = s.Send(RobotCommands.Pan(80));
            Assert.True(face.Id != pan.Id && face.Id > 0, "unique ids");
            Run(c, s, sim, 30);
            Assert.Equal(RobotOutcome.Ack, face.Outcome, "face acked");
            Assert.Equal(RobotOutcome.Ack, pan.Outcome, "pan acked");
            Assert.Equal(30, sim.Pan, "pan clamped to the device's advertised range");

            var raw = s.Send(new RobotMsg("face").Set("e", "grumpy"));
            Assert.True(raw.Outcome == RobotOutcome.Refused && raw.Error == RobotProtocol.ErrRange, "invalid values never leave the host");

            sim.O.NackWith = RobotProtocol.ErrBusy;
            var nack = s.Send(RobotCommands.Face("idle"));
            Run(c, s, sim, 30);
            Assert.True(nack.Outcome == RobotOutcome.Nack && nack.Error == RobotProtocol.ErrBusy, "nack carries the error code");

            sim.O.NackWith = null; sim.O.IgnoreCommands = true;
            var lost = s.Send(RobotCommands.Face("wow"));
            Run(c, s, sim, RobotProtocol.CommandTimeoutMs - 20);
            Assert.Equal(RobotOutcome.Pending, lost.Outcome, "still waiting just before the timeout");
            Run(c, s, sim, 30);
            Assert.Equal(RobotOutcome.Timeout, lost.Outcome, "timed out after 1 s");
            Assert.Equal(RobotState.Online, s.State, "a lost command doesn't end the session");
        }

        [Test]
        static void Offline_AfterExactlyThreeSecondsWithoutAValidLine()
        {
            IRobotTransport host, dev;
            RobotPipe.Create("host", "dev", out host, out dev);
            var c = new Clock();
            var s = new RobotSession(host, c.Get);
            s.Start();
            var ack = RobotCodec.EncodeLine(new RobotMsg("hello_ack") { Seq = 0 }.Set("v", 0).Set("dev", "d").Set("fw", "1").Set("caps", new string[0]));
            dev.Write(ack, 0, ack.Length);
            s.Pump();
            Assert.Equal(RobotState.Online, s.State, "online at t=0");
            // garbage keeps arriving but isn't a valid line, so it doesn't count as liveness
            var junk = Encoding.ASCII.GetBytes("not json\n");
            for (c.Now = 100; c.Now <= 2999; c.Now += 100) { dev.Write(junk, 0, junk.Length); s.Pump(); }
            c.Now = 2999; s.Pump();
            Assert.Equal(RobotState.Online, s.State, "still online at 2999 ms");
            c.Now = 3000; s.Pump();
            Assert.Equal(RobotState.Offline, s.State, "offline at exactly 3000 ms");
            Assert.True(s.Malformed >= 29, "the junk was counted");

            // the host heartbeated every second meanwhile
            var buf = new byte[4096]; int n = dev.Read(buf, 0, buf.Length);
            int hbs = Encoding.ASCII.GetString(buf, 0, Math.Max(0, n)).Split('\n').Count(l => l.Contains("\"t\":\"hb\""));
            Assert.Equal(2, hbs, "hb at 1 s and 2 s");
        }
    }
}
