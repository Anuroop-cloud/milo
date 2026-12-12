// CoworkTests.cs — co-working pets (Cowork.cs): the group and SPAKE2, the packet format and its limits, the LAN peer filter,
// pairing (expiry, single use, wrong codes, attempt and rate limits), status HMAC + replay/reflection rejection, private mode,
// coarseness (nothing but name/mood/focus/pet can be sent), the DPAPI friend file and /forget, /cowork staying in the Ctrl+M bar,
// and an end-to-end run of two in-process Milos over real UDP. Every socket here binds 127.0.0.1 on a free port and every friend
// file is a temp file, so the running Milo's port 4319 and %LOCALAPPDATA%\Milo\cowork-friends.json are never touched.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Milo.Tests
{
    static class CoworkTests
    {
        static readonly long T0 = Journal.ToUnix(new DateTime(2026, 12, 12, 15, 0, 0, DateTimeKind.Utc));
        static readonly IPEndPoint HostEp = new IPEndPoint(IPAddress.Parse("192.168.1.10"), CoworkHost.DefaultPort);
        static readonly IPEndPoint JoinEp = new IPEndPoint(IPAddress.Parse("192.168.1.20"), CoworkHost.DefaultPort);

        static string TempDir() { string d = Path.Combine(Path.GetTempPath(), "milo-cowork-test-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }
        static void Delete(string dir) { try { Directory.Delete(dir, true); } catch { } }

        static List<CoworkOut> Feed(CoworkEngine to, IEnumerable<CoworkOut> outs, IPEndPoint from, char type)
        {
            var back = new List<CoworkOut>();
            foreach (var o in outs) if (o.Data[6] == (byte)type) back.AddRange(to.Handle(o.Data, o.Data.Length, from));
            return back;
        }

        static void Pair(CoworkEngine host, CoworkEngine joiner)
        {
            string err, code = host.NewCode(out err);
            Assert.True(code != null, "a code: " + err);
            var j = joiner.StartJoin(code, out err);
            Assert.True(j != null, "join starts: " + err);
            var hello = host.Handle(j.JoinPacket, j.JoinPacket.Length, JoinEp);
            Assert.Equal(1, hello.Count, "one hello, to the joiner only");
            Assert.True(hello[0].To.Equals(JoinEp), "unicast back to where the join came from");
            var confirms = joiner.Handle(hello[0].Data, hello[0].Data.Length, HostEp);
            Assert.Equal(3, confirms.Count, "three confirm copies");
            foreach (var c in confirms) host.Handle(c.Data, c.Data.Length, JoinEp);
            Assert.True(joiner.EndJoin(j).StartsWith("Paired"), "joiner says paired");
        }

        static CoworkStatus Sam(bool focus = false) { return new CoworkStatus { Name = "Sam", Mood = focus ? CoworkMood.Focus : CoworkMood.Idle, Focus = focus, MinutesLeft = focus ? 12 : 0, PetNearby = true }; }

        static List<CoworkFriend> FriendsOf(CoworkEngine e)
        {
            return (List<CoworkFriend>)typeof(CoworkEngine).GetField("friends", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(e);
        }

        static bool MillerRabin(BigInteger n, int[] bases)
        {
            var d = n - 1; int s = 0;
            while (d.IsEven) { d /= 2; s++; }
            foreach (int a in bases)
            {
                var x = BigInteger.ModPow(a, d, n);
                if (x.IsOne || x == n - 1) continue;
                bool ok = false;
                for (int r = 1; r < s && !ok; r++) { x = BigInteger.ModPow(x, 2, n); ok = x == n - 1; }
                if (!ok) return false;
            }
            return true;
        }

        // ------------------------------------------------------------------ the group and SPAKE2
        [Test]
        static void Crypto_SafePrimeGroup_SubgroupChecks_Spake2AgreesOnlyWithTheSameCode()
        {
            var P = CoworkCrypto.P; var Q = CoworkCrypto.Q;
            Assert.Equal(0xFF, (int)CoworkCrypto.ToBE(P, 256)[0], "2048 bits");
            Assert.True(MillerRabin(P, new[] { 2, 3, 5, 7 }) && MillerRabin(Q, new[] { 2, 3, 5, 7 }), "p and q = (p-1)/2 are prime: RFC 3526 group 14 is typed in right");
            Assert.True(BigInteger.ModPow(CoworkCrypto.G, Q, P).IsOne, "g = 2 is in the order-q subgroup");
            Assert.True(CoworkCrypto.ValidElement(CoworkCrypto.M) && CoworkCrypto.ValidElement(CoworkCrypto.N) && CoworkCrypto.M != CoworkCrypto.N, "M, N in the subgroup, distinct");
            foreach (var bad in new[] { BigInteger.Zero, BigInteger.One, P - 1, P, P + 5, P - 2 })   // p-2 = -2 is a non-residue for p = 7 mod 8
                Assert.False(CoworkCrypto.ValidElement(bad), "not a subgroup element");

            var w = CoworkCrypto.CodeScalar("123456");
            var joiner = new CoworkCrypto.Spake2(false, w); var host = new CoworkCrypto.Spake2(true, w);
            var kj = joiner.Finish(host.Public); var kh = host.Finish(joiner.Public);
            Assert.True(kj != null && kh != null && kj.SequenceEqual(kh), "same code: same K");
            var k1 = CoworkCrypto.Derive("a", "b", "s", joiner.Public, host.Public, kj, w);
            var k2 = CoworkCrypto.Derive("a", "b", "s", joiner.Public, host.Public, kh, w);
            Assert.True(k1.Secret.SequenceEqual(k2.Secret) && k1.Fid == k2.Fid && CoworkCrypto.IsHex(k1.Fid, 16) && k1.Secret.Length == 32, "same keys and friendship id");
            Assert.False(k1.Secret.SequenceEqual(k1.Confirm), "separate keys");

            var other = new CoworkCrypto.Spake2(true, CoworkCrypto.CodeScalar("123457"));
            Assert.False(joiner.Finish(other.Public).SequenceEqual(other.Finish(joiner.Public)), "a different code: a different K");
            var j2 = new CoworkCrypto.Spake2(false, w);
            Assert.False(j2.Finish(joiner.Public) != null && j2.Finish(joiner.Public).SequenceEqual(joiner.Finish(j2.Public) ?? new byte[0]), "two joiners (M twice) don't agree: a reflected share is useless");
            foreach (var bad in new[] { new byte[256], CoworkCrypto.ToBE(BigInteger.One, 256), CoworkCrypto.ToBE(P - 1, 256), CoworkCrypto.ToBE(P - 2, 256), new byte[255], null })
                Assert.True(host.Finish(bad) == null, "an invalid share is refused");
        }

        // ------------------------------------------------------------------ packets
        [Test]
        static void Packet_FiveShapes_Bounded_StrictParsing_FuzzNeverThrows()
        {
            string inst = CoworkCrypto.RandomHex(8), sid = CoworkCrypto.RandomHex(8), conf = CoworkCrypto.RandomHex(32);
            var b = CoworkPacket.Beacon(inst);
            Assert.True(Regex.IsMatch(Encoding.ASCII.GetString(b), "^MILO1 B [0-9a-f]{16}$"), "a beacon is only the version and a random id");
            var pb = CoworkPacket.Parse(b, b.Length);
            Assert.True(pb != null && pb.Type == 'B' && pb.Inst == inst, "beacon parses");

            var x = new CoworkCrypto.Spake2(false, CoworkCrypto.CodeScalar("111111")).Public;
            var j = CoworkPacket.Join(inst, sid, x); var h = CoworkPacket.Hello(inst, sid, x, conf); var c = CoworkPacket.ConfirmPacket(inst, sid, conf);
            var pj = CoworkPacket.Parse(j, j.Length); var ph = CoworkPacket.Parse(h, h.Length); var pc = CoworkPacket.Parse(c, c.Length);
            Assert.True(pj != null && pj.Sid == sid && pj.Element.SequenceEqual(x), "join parses");
            Assert.True(ph != null && ph.Confirm == conf && ph.Element.SequenceEqual(x), "hello parses");
            Assert.True(pc != null && pc.Confirm == conf, "confirm parses");

            byte[] key = new byte[32], nonce = CoworkCrypto.RandomBytes(16);
            string longest = new CoworkStatus { Name = new string('中', 30), Mood = CoworkMood.Working, Focus = true, MinutesLeft = 600, PetNearby = true }.Encode();
            var s = CoworkPacket.Status("0123456789abcdef", T0, nonce, longest, key, key);
            Assert.True(s.Length <= CoworkPacket.MaxBytes && h.Length <= CoworkPacket.MaxBytes, "every packet fits in 1 KB (status " + s.Length + ", hello " + h.Length + ")");
            var ps = CoworkPacket.Parse(s, s.Length);
            Assert.True(ps != null && ps.Ts == T0 && ps.Signed + " " + ps.Mac == Encoding.ASCII.GetString(s), "status parses; the signed part is all but the MAC");

            string S = Encoding.ASCII.GetString(s), B = Encoding.ASCII.GetString(b), C = Encoding.ASCII.GetString(c);
            var bad = new List<string>
            {
                "", "MILO1", "MILO1 B", "MILO2 B " + inst, "milo1 B " + inst, "MILO1 b " + inst, "MILO1 X " + inst, "MILO1 BB " + inst,
                B + " ", " " + B, B.Replace(" ", "  "), B + "\n", B.Replace(" B ", "\tB "),
                "MILO1 B " + inst.Substring(1), "MILO1 B " + inst + "0", B + " extra", C.Replace(" " + conf, ""), C + " " + conf,
                S.Replace(" " + T0 + " ", " 0" + T0 + " "), S.Replace(" " + T0 + " ", " -" + T0 + " "), S.Replace(" " + T0 + " ", " 123456789012 "),
                S.Replace(" " + T0 + " ", " " + T0 + ".0 "),
            };
            if (inst.Any(char.IsLetter)) bad.Add("MILO1 B " + inst.ToUpperInvariant());
            string ct = S.Split(' ')[5];
            bad.Add(S.Replace(ct, ct.Substring(0, ct.Length - 4)));                       // not a whole number of AES blocks
            bad.Add(S.Replace(ct, ct.Substring(0, 2) + "é" + ct.Substring(3)));       // not ASCII
            bad.Add(S.Replace(ct, new string('A', 600)));                                 // too long
            string xs = Encoding.ASCII.GetString(j).Split(' ')[4];
            bad.Add(Encoding.ASCII.GetString(j).Replace(xs, xs.Substring(4)));            // 253 bytes, not 256
            bad.Add(Encoding.ASCII.GetString(j).Replace(xs, xs.Substring(0, 340) + " " + xs.Substring(341)));
            foreach (var t in bad)
            {
                var bytes = Encoding.UTF8.GetBytes(t);
                Assert.True(CoworkPacket.Parse(bytes, bytes.Length) == null, "refused: " + (t.Length > 60 ? t.Substring(0, 60) + "…" : t));
            }
            var big = new byte[CoworkPacket.MaxBytes + 1];
            Encoding.ASCII.GetBytes(B).CopyTo(big, 0);
            for (int i = B.Length; i < big.Length; i++) big[i] = (byte)'a';
            Assert.True(CoworkPacket.Parse(big, big.Length) == null, "over 1 KB: refused");
            Assert.True(CoworkPacket.Parse(b, b.Length + 5) == null && CoworkPacket.Parse(null, 0) == null, "bad lengths");

            var rnd = new Random(7);
            for (int i = 0; i < 3000; i++)
            {
                var f = (i % 2 == 0 ? s : j).ToArray();
                int n = rnd.Next(1, 6);
                for (int k = 0; k < n; k++) f[rnd.Next(f.Length)] = (byte)rnd.Next(256);
                CoworkPacket.Parse(f, rnd.Next(f.Length + 1));   // must not throw
            }
        }

        // ------------------------------------------------------------------ who may talk to us
        [Test]
        static void PeerFilter_PrivateIpv4Only_BroadcastsStayPrivate_OutsidersAreDroppedUnread()
        {
            foreach (var ok in new[] { "192.168.1.5", "10.0.0.7", "172.20.1.1", "169.254.3.4", "127.0.0.1", "::ffff:192.168.1.2" })
                Assert.True(CoworkNet.IsAllowed(new IPEndPoint(IPAddress.Parse(ok), 4319)), "allowed: " + ok);
            foreach (var no in new[] { "8.8.8.8", "100.64.0.1", "172.32.0.1", "255.255.255.255", "0.0.0.0", "fe80::1", "::1", "fd00::1", "2001:db8::1", "::ffff:8.8.8.8" })
                Assert.False(CoworkNet.IsAllowed(new IPEndPoint(IPAddress.Parse(no), 4319)), "refused: " + no);
            Assert.False(CoworkNet.IsAllowed(new IPEndPoint(IPAddress.Parse("192.168.1.5"), 0)) || CoworkNet.IsAllowed(null), "no port / no address");

            Func<string, string, string> bc = delegate (string a, string m) { var r = CoworkNet.Broadcast(IPAddress.Parse(a), IPAddress.Parse(m)); return r == null ? null : r.ToString(); };
            Assert.Equal("192.168.1.255", bc("192.168.1.20", "255.255.255.0"), "/24");
            Assert.Equal("10.255.255.255", bc("10.1.2.3", "255.0.0.0"), "/8");
            Assert.Equal("172.16.15.255", bc("172.16.4.9", "255.255.240.0"), "/20");
            Assert.Equal(null, bc("127.0.0.1", "255.0.0.0"), "never loopback");
            Assert.Equal(null, bc("8.8.8.8", "255.255.255.0"), "never a public network");
            Assert.Equal(null, bc("172.16.5.4", "255.0.0.0"), "a mask wider than the private block would leave it");
            Assert.Equal(null, bc("192.168.1.20", "255.255.255.255"), "/32: nobody to talk to");
            foreach (var t in CoworkNet.BroadcastTargets(4319)) Assert.True(CoworkNet.IsAllowed(t) && t.Port == 4319 && !t.Address.ToString().StartsWith("127."), "a private broadcast: " + t);

            string dir = TempDir();
            try
            {
                var e = new CoworkEngine(Path.Combine(dir, "f.json"), () => T0);
                var beacon = CoworkPacket.Beacon(CoworkCrypto.RandomHex(8));
                e.Handle(beacon, beacon.Length, new IPEndPoint(IPAddress.Parse("8.8.8.8"), 4319));
                Assert.Equal(0, e.NearbyCount, "a beacon from the internet is ignored");
                Assert.Equal(1, e.Dropped, "and counted as dropped");
                e.Handle(beacon, beacon.Length, new IPEndPoint(IPAddress.Parse("192.168.1.9"), 4319));
                Assert.Equal(1, e.NearbyCount, "a beacon from the LAN counts as a Milo nearby");
                var mine = CoworkPacket.Beacon(e.Instance);
                e.Handle(mine, mine.Length, new IPEndPoint(IPAddress.Parse("192.168.1.10"), 4319));
                Assert.Equal(1, e.NearbyCount, "our own beacon coming back isn't another Milo");
                for (int i = 0; i < 100; i++) { var bb = CoworkPacket.Beacon(CoworkCrypto.RandomHex(8)); e.Handle(bb, bb.Length, new IPEndPoint(IPAddress.Parse("192.168.1.9"), 4319)); }
                Assert.Equal(CoworkEngine.MaxNearby, e.NearbyCount, "a beacon flood is capped");
            }
            finally { Delete(dir); }
        }

        // ------------------------------------------------------------------ pairing
        [Test]
        static void Pairing_SameCode_BothSidesBecomeFriends_CodeIsSingleUse()
        {
            string dir = TempDir();
            try
            {
                long now = T0;
                var host = new CoworkEngine(Path.Combine(dir, "h.json"), () => now);
                var joiner = new CoworkEngine(Path.Combine(dir, "j.json"), () => now);
                Pair(host, joiner);
                Assert.Equal(1, host.FriendCount, "host has the friend");
                Assert.Equal(1, joiner.FriendCount, "joiner has the friend");
                Assert.Equal(host.Friends()[0].Fid, joiner.Friends()[0].Fid, "the same friendship id");
                Assert.Equal("host", host.Friends()[0].Role, "roles");
                Assert.Equal("joiner", joiner.Friends()[0].Role, "roles");
                Assert.True(FriendsOf(host)[0].Secret.SequenceEqual(FriendsOf(joiner)[0].Secret), "the same 256-bit secret, never sent");
                Assert.False(host.CodeOpen, "single use: the code is gone");
                Assert.Equal(2, host.TakeEvents().Count + joiner.TakeEvents().Count, "each side gets a 'paired' event");

                var third = new CoworkEngine(Path.Combine(dir, "t.json"), () => now);
                string err; var j3 = third.StartJoin("000000", out err);
                Assert.Equal(0, host.Handle(j3.JoinPacket, j3.JoinPacket.Length, new IPEndPoint(IPAddress.Parse("192.168.1.30"), 4319)).Count, "no code open: no answer");
                Assert.True(third.EndJoin(j3).StartsWith("No Milo answered"), "the joiner says nobody answered");
                Assert.True(joiner.StartJoin("12345", out err) == null && err.Contains("6 digits"), "a malformed code never leaves the PC");
            }
            finally { Delete(dir); }
        }

        [Test]
        static void Pairing_WrongCode_NobodyPairs_FiveTriesBurnTheCode_FiveMinutesExpire()
        {
            string dir = TempDir();
            try
            {
                long now = T0;
                var host = new CoworkEngine(Path.Combine(dir, "h.json"), () => now);
                string err, code = host.NewCode(out err);
                string wrong = code == "999999" ? "000000" : "999999";
                for (int i = 0; i < CoworkEngine.MaxTriesPerCode; i++)
                {
                    var from = new IPEndPoint(IPAddress.Parse("192.168.1." + (40 + i)), 4319);
                    var joiner = new CoworkEngine(Path.Combine(dir, "j" + i + ".json"), () => now);
                    var j = joiner.StartJoin(wrong, out err);
                    var hello = host.Handle(j.JoinPacket, j.JoinPacket.Length, from);
                    Assert.Equal(1, hello.Count, "the host answers (it can't tell the code is wrong: the code never travels)");
                    var back = joiner.Handle(hello[0].Data, hello[0].Data.Length, HostEp);
                    Assert.Equal(0, back.Count, "the joiner sees the host's proof fail and sends nothing");
                    Assert.Equal(1, j.Bad, "one bad reply");
                    Assert.True(joiner.EndJoin(j).Contains("didn't match"), "wrong code reported");
                    Assert.Equal(0, joiner.FriendCount, "no friend on the joiner");
                    var forged = CoworkPacket.ConfirmPacket(joiner.Instance, CoworkPacket.Parse(j.JoinPacket, j.JoinPacket.Length).Sid, CoworkCrypto.RandomHex(32));
                    host.Handle(forged, forged.Length, from);
                    Assert.Equal(0, host.FriendCount, "a guessed confirmation pairs nobody");
                }
                Assert.False(host.CodeOpen, "five tries: the code is burned");
                var late = new CoworkEngine(Path.Combine(dir, "late.json"), () => now);
                var jl = late.StartJoin(code, out err);
                Assert.Equal(0, host.Handle(jl.JoinPacket, jl.JoinPacket.Length, new IPEndPoint(IPAddress.Parse("192.168.1.60"), 4319)).Count, "even the right code: burned");

                string code2 = host.NewCode(out err);
                now = T0 + CoworkEngine.CodeLifetimeSeconds;
                var jx = late.StartJoin(code2, out err);
                Assert.Equal(0, host.Handle(jx.JoinPacket, jx.JoinPacket.Length, new IPEndPoint(IPAddress.Parse("192.168.1.61"), 4319)).Count, "5 minutes later: expired");
                Assert.False(host.CodeOpen, "and gone");
                Assert.Equal(0, host.FriendCount, "nobody paired");
            }
            finally { Delete(dir); }
        }

        [Test]
        static void Pairing_AttemptsRateLimited_PerAddressAndOverall_JoinsLimitedLocally()
        {
            string dir = TempDir();
            try
            {
                long now = T0;
                var host = new CoworkEngine(Path.Combine(dir, "h.json"), () => now);
                var j = new CoworkEngine(Path.Combine(dir, "j.json"), () => now);
                string err;
                // one valid share, re-wrapped with new session ids (the host only counts and answers; it never learns if the code was right)
                var first = j.StartJoin("123456", out err);
                var x = CoworkPacket.Parse(first.JoinPacket, first.JoinPacket.Length).Element;
                Func<string, int> attempt = delegate (string ip)
                {
                    var pk = CoworkPacket.Join(CoworkCrypto.RandomHex(8), CoworkCrypto.RandomHex(8), x);
                    return host.Handle(pk, pk.Length, new IPEndPoint(IPAddress.Parse(ip), 4319)).Count;
                };
                host.NewCode(out err);
                for (int i = 0; i < 5; i++) Assert.Equal(1, attempt("192.168.1.50"), "attempt " + (i + 1) + " from one address");
                host.NewCode(out err);                                                 // a fresh code: tries reset, the rate limit doesn't
                Assert.Equal(0, attempt("192.168.1.50"), "6th from the same address within a minute: ignored");
                Assert.Equal(1, attempt("192.168.1.51"), "another address still gets through");
                for (int i = 0; i < 14; i++) { if (i % 4 == 3) host.NewCode(out err); Assert.Equal(1, attempt("192.168.2." + (i / 4 + 1)), "under the overall limit"); }
                host.NewCode(out err);
                Assert.Equal(0, attempt("192.168.3.1"), "21st attempt in a minute overall: ignored");
                now += CoworkEngine.PairWindowSeconds + 1;
                Assert.Equal(1, attempt("192.168.3.1"), "a minute later: fine again");

                // the same J re-sent (a lost reply) gets the same answer and costs no new try
                host.NewCode(out err);
                var pk2 = CoworkPacket.Join(CoworkCrypto.RandomHex(8), CoworkCrypto.RandomHex(8), x);
                var from = new IPEndPoint(IPAddress.Parse("192.168.4.1"), 4319);
                var a1 = host.Handle(pk2, pk2.Length, from); var a2 = host.Handle(pk2, pk2.Length, from);
                Assert.True(a1.Count == 1 && a2.Count == 1 && a1[0].Data.SequenceEqual(a2[0].Data), "a re-sent join gets the cached hello");
                Assert.Equal(0, host.Handle(pk2, pk2.Length, new IPEndPoint(IPAddress.Parse("192.168.4.2"), 4319)).Count, "the same session from another address: ignored");

                j.EndJoin(first);
                int ok = 0;   // (the first join, a minute ago, has left the window)
                for (int i = 0; i < 6; i++) { var jj = j.StartJoin("123456", out err); if (jj != null) { ok++; j.EndJoin(jj); } }
                Assert.Equal(CoworkEngine.MaxJoinsPerMinute, ok, "/cowork join is limited to 5 a minute on this PC too");
                Assert.True(err.Contains("Too many"), "and says so");
            }
            finally { Delete(dir); }
        }

        // ------------------------------------------------------------------ status: HMAC, replay, reflection, clock, offline
        [Test]
        static void Status_Authenticated_ReplayTamperOldAndReflectedPacketsRejected_OfflineAfter45s()
        {
            string dir = TempDir();
            try
            {
                long hostNow = T0, joinNow = T0;
                var host = new CoworkEngine(Path.Combine(dir, "h.json"), () => hostNow);
                var joiner = new CoworkEngine(Path.Combine(dir, "j.json"), () => joinNow);
                Pair(host, joiner);
                host.TakeEvents(); joiner.TakeEvents();

                var outs = host.Tick(Sam(true));
                Assert.True(outs.Count == 2 && outs.All(o => o.To == null), "a beacon + one status, both broadcast");
                var s = outs.First(o => o.Data[6] == (byte)'S').Data;
                Assert.False(Encoding.ASCII.GetString(s).Contains("Sam"), "the status is encrypted: the name isn't on the wire");
                joiner.Handle(s, s.Length, HostEp);
                var v = joiner.Friends()[0];
                Assert.True(v.Online && v.Name == "Sam" && v.Focus && v.MinutesLeft == 12 && v.PetNearby && v.Mood == CoworkMood.Focus, "accepted: " + v.Describe());
                var ev = joiner.TakeEvents();
                Assert.True(ev.Count == 1 && ev[0].Kind == "focus" && ev[0].Name == "Sam", "Sam started focusing: one event");

                joiner.Handle(s, s.Length, HostEp);
                Assert.Equal(0, joiner.Friends()[0].Rejected, "a duplicate is dropped quietly (it may come via two networks)");
                Assert.Equal(0, joiner.TakeEvents().Count, "and changes nothing");

                var tampered = s.ToArray();
                int ci = Encoding.ASCII.GetString(s).Split(' ').Take(5).Sum(t => t.Length + 1) + 3;
                tampered[ci] = (byte)(tampered[ci] == (byte)'A' ? 'B' : 'A');
                joiner.Handle(tampered, tampered.Length, HostEp);
                Assert.Equal(1, joiner.Friends()[0].Rejected, "a changed ciphertext fails the HMAC");

                hostNow = T0 - CoworkEngine.MaxSkewSeconds - 5;
                var old = host.Tick(Sam()).First(o => o.Data[6] == (byte)'S').Data;
                hostNow = T0 + CoworkEngine.MaxSkewSeconds + 5;
                var future = host.Tick(Sam()).First(o => o.Data[6] == (byte)'S').Data;
                joiner.Handle(old, old.Length, HostEp); joiner.Handle(future, future.Length, HostEp);
                Assert.Equal(3, joiner.Friends()[0].Rejected, "too old and too far ahead: refused");
                Assert.True(joiner.Friends()[0].Focus, "still the accepted status");

                hostNow = T0;
                // reflection: the same secret and role (the host's own file loaded again) can't make the host believe it's the joiner
                var twin = new CoworkEngine(Path.Combine(dir, "h.json"), () => T0);
                var bounced = twin.Tick(Sam()).First(o => o.Data[6] == (byte)'S').Data;
                host.Handle(bounced, bounced.Length, JoinEp);
                Assert.Equal(1, host.Friends()[0].Rejected, "a packet made with the host's own direction key is refused by the host");
                Assert.False(host.Friends()[0].Online, "the host still hasn't heard from the joiner");
                var own = host.Tick(Sam()).First(o => o.Data[6] == (byte)'S').Data;
                host.Handle(own, own.Length, HostEp);
                Assert.Equal(1, host.Friends()[0].Rejected, "our own broadcast coming back is ignored quietly");

                var alien = Encoding.ASCII.GetBytes(Encoding.ASCII.GetString(s).Replace(host.Friends()[0].Fid, "ffffffffffffffff"));
                joiner.Handle(alien, alien.Length, HostEp);
                Assert.Equal(3, joiner.Friends()[0].Rejected, "an unknown friendship id: ignored, not counted");

                joinNow = T0 + CoworkEngine.OnlineSeconds - 1;
                joiner.Handle(s, s.Length, HostEp);   // a replay can't keep a friend "online"
                Assert.True(joiner.Friends()[0].Online, "44 s: still online");
                joinNow = T0 + CoworkEngine.OnlineSeconds + 1;
                Assert.False(joiner.Friends()[0].Online, "46 s after the last real status: offline");
                Assert.Equal("offline", joiner.Friends()[0].Describe(), "described as offline");

                hostNow = joinNow;
                var back = host.Tick(Sam()).First(o => o.Data[6] == (byte)'S').Data;
                joiner.Handle(back, back.Length, HostEp);
                var v2 = joiner.Friends()[0];
                Assert.True(v2.Online && !v2.Focus && v2.Mood == CoworkMood.Idle, "back online, focus over");
            }
            finally { Delete(dir); }
        }

        // ------------------------------------------------------------------ private mode, coarseness
        [Test]
        static void Status_PrivateMode_SendsOnlyPrivate()
        {
            var S = new Settings { Name = "Sam", JournalPrivate = true };
            var st = CoworkStatus.Build(S, new CoworkLocal { Focusing = true, FocusLeftSeconds = 600, PetOut = true }, T0);
            Assert.True(st.Private, "/private: private");
            Assert.Equal("s=private", st.Encode(), "nothing but the word");
            S.JournalPrivateUntilUtc = T0 - 1;
            Assert.False(CoworkStatus.Build(S, new CoworkLocal(), T0).Private, "a timed /private that ended: normal again");

            string dir = TempDir();
            try
            {
                long now = T0;
                var host = new CoworkEngine(Path.Combine(dir, "h.json"), () => now);
                var joiner = new CoworkEngine(Path.Combine(dir, "j.json"), () => now);
                Pair(host, joiner);
                Feed(joiner, host.Tick(Sam(true)), HostEp, 'S');
                joiner.TakeEvents();
                now += 15;
                Feed(joiner, host.Tick(new CoworkStatus { Private = true }), HostEp, 'S');
                var v = joiner.Friends()[0];
                Assert.True(v.Online && v.Private && !v.Focus && !v.PetNearby && v.MinutesLeft == 0, "shown as private only");
                Assert.Equal("private", v.Describe(), "described as private");
                Assert.Equal("Sam", v.Name, "the name they already had stays; nothing new is learned");
                Assert.Equal(0, joiner.TakeEvents().Count, "no focus news from a private friend");
            }
            finally { Delete(dir); }
        }

        [Test]
        static void Status_IsCoarse_NoTitlesAppsOrProjectsCanLeak()
        {
            foreach (var f in typeof(CoworkLocal).GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                Assert.True(f.FieldType == typeof(bool) || f.FieldType == typeof(long), "the status inputs are flags and a number only: " + f.Name);
            var fields = typeof(CoworkStatus).GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).Select(f => f.Name).OrderBy(n => n).ToArray();
            Assert.Equal("Focus,MinutesLeft,Mood,Name,PetNearby,Private", string.Join(",", fields), "the status has exactly these fields");

            var S = new Settings { Name = "Sam‮\r\nSmith\tthe   Great and Powerful Builder" };
            var st = CoworkStatus.Build(S, new CoworkLocal { AgentBusy = true, PetOut = true }, T0);
            Assert.Equal("Sam Smith the Great and", st.Name, "one line, no bidi tricks, at most 24 characters");
            string enc = st.Encode();
            Assert.True(Regex.IsMatch(enc, @"^n=[A-Za-z0-9%._~-]*&s=(idle|working|focus|away)&f=[01]&m=\d{1,3}&p=[01]$"), "only the five fields: " + enc);
            Assert.Equal(CoworkMood.Working, st.Mood, "Claude Code busy = working");
            Assert.Equal(CoworkMood.Away, CoworkStatus.Build(S, new CoworkLocal { Away = true, AgentBusy = true, PetOut = true }, T0).Mood, "asleep / locked = away");
            Assert.False(CoworkStatus.Build(S, new CoworkLocal { Away = true, PetOut = true }, T0).PetNearby, "away: Milo isn't 'nearby' you");
            var fo = CoworkStatus.Build(S, new CoworkLocal { Focusing = true, FocusLeftSeconds = 61 }, T0);
            Assert.True(fo.Mood == CoworkMood.Focus && fo.Focus && fo.MinutesLeft == 2 && !fo.PetNearby, "focus, minutes rounded up");
            Assert.Equal(CoworkStatus.MaxMinutes, CoworkStatus.Build(S, new CoworkLocal { Focusing = true, FocusLeftSeconds = 999999 }, T0).MinutesLeft, "capped");
            Assert.Equal("", CoworkStatus.Build(new Settings { Name = null }, null, T0).Name, "no name: empty");

            var round = CoworkStatus.Decode(enc);
            Assert.True(round != null && round.Name == st.Name && round.Mood == st.Mood && round.PetNearby, "round trip");
            var emoji = CoworkStatus.Decode(new CoworkStatus { Name = "Ana 🚀" }.Encode());
            Assert.Equal("Ana 🚀", emoji.Name, "emoji survive");
            foreach (var bad in new[] { "", "s=private&n=x", "n=a&s=idle&f=0&m=0&p=0&t=Visual%20Studio%20-%20secret.cs", "n=a&s=Visual Studio&f=0&m=0&p=0",
                                        "s=idle&n=a&f=0&m=0&p=0", "n=a&s=idle&f=2&m=0&p=0", "n=a&s=idle&f=0&m=601&p=0", "n=a&s=idle&f=0&m=-1&p=0",
                                        "n=a&s=idle&f=0&m=01&p=0", "n=a&s=idle&f=0&m=0&p=yes", "n=a&s=IDLE&f=0&m=0&p=0", "n=a&s=idle&f=0&m=0", new string('x', 300) })
                Assert.True(CoworkStatus.Decode(bad) == null, "refused: " + bad);
            Assert.Equal("a b", CoworkStatus.Decode("n=a%E2%80%AEb%0A&s=idle&f=0&m=0&p=0").Name, "a received name is cleaned too");
        }

        // ------------------------------------------------------------------ the friend file
        [Test]
        static void Friends_SecretDpapiProtectedOnDisk_ReloadWorks_ForgetRemovesOne_CorruptFileFailsClosed()
        {
            string dir = TempDir();
            try
            {
                long now = T0;
                string hp = Path.Combine(dir, "h.json");
                var host = new CoworkEngine(hp, () => now);
                var a = new CoworkEngine(Path.Combine(dir, "a.json"), () => now);
                var b = new CoworkEngine(Path.Combine(dir, "b.json"), () => now);
                Pair(host, a);
                Pair(host, b);
                Assert.Equal(2, host.FriendCount, "two friends");
                string text = File.ReadAllText(hp);
                foreach (var f in FriendsOf(host))
                {
                    Assert.False(text.Contains(Convert.ToBase64String(f.Secret)) || text.Contains(CoworkCrypto.Hex(f.Secret)), "the secret is never on disk in the clear");
                    Assert.True(text.Contains(f.Fid), "the friendship id is");
                }

                var sa = new CoworkStatus { Name = "Ana" }; var sb = new CoworkStatus { Name = "Bo" };
                Feed(host, a.Tick(sa), JoinEp, 'S');
                Feed(host, b.Tick(sb), new IPEndPoint(IPAddress.Parse("192.168.1.21"), 4319), 'S');
                Assert.Equal("Ana,Bo", string.Join(",", host.Friends().Select(f => f.Name)), "names come from their status");
                now += 61; host.Tick(Sam());   // names are saved at most once a minute
                var again = new CoworkEngine(hp, () => now);
                Assert.Equal("Ana,Bo", string.Join(",", again.Friends().Select(f => f.Name)), "reloaded with names");
                Feed(a, again.Tick(Sam()), HostEp, 'S');
                Assert.True(a.Friends()[0].Online, "the reloaded secret still authenticates");

                Assert.True(again.Forget("nobody").StartsWith("No co-working friend"), "no match");
                Assert.True(again.Forget("ANA").StartsWith("Forgot Ana"), "by name, any case");
                Assert.Equal("Bo", string.Join(",", new CoworkEngine(hp, () => now).Friends().Select(f => f.Name)), "only Ana is gone, on disk too");
                Assert.True(again.Forget("1").StartsWith("Forgot Bo"), "by number");
                Assert.Equal(0, new CoworkEngine(hp, () => now).FriendCount, "none left");

                File.WriteAllText(hp, "{ this is not json");
                Assert.Equal(0, new CoworkEngine(hp, () => now).FriendCount, "corrupt file: no friends");
                File.WriteAllText(hp, "[{\"Fid\":\"0123456789abcdef\",\"Role\":\"host\",\"Name\":\"x\",\"Secret\":\"AAAA\"}]");
                Assert.Equal(0, new CoworkEngine(hp, () => now).FriendCount, "a secret that doesn't unprotect: skipped");
            }
            finally { Delete(dir); }
        }

        // ------------------------------------------------------------------ /cowork
        [Test]
        static void Command_OffByDefault_OnlyInTheCtrlMBar_NotTerminalMilo()
        {
            Assert.False(new Settings().Cowork, "off by default");
            var S = new Settings();
            var ctx = new CommandContext { Settings = S, NowLocal = new DateTime(2026, 12, 12, 15, 0, 0), Save = delegate { } };
            foreach (var c in new[] { "/cowork on", "/cowork pair", "/cowork join 123456", "/cowork forget x", "/cowork" })
                Assert.True(Commands.Run(c, ctx).Contains("only available in the Ctrl+M bar"), "no CoworkHost in the context (Terminal / Pocket Milo): " + c);
            Assert.False(S.Cowork, "nothing was switched on");
            Assert.False(CliCommands.IsKnown("cowork on") || CliCommands.IsKnown("/cowork pair"), "Terminal Milo doesn't know /cowork");
            Assert.True(Commands.HelpText().Contains("/cowork on | off | pair | join <code>"), "listed in /help");

            string dir = TempDir();
            try
            {
                var host = new CoworkHost(S, null, Path.Combine(dir, "f.json"), IPAddress.Loopback, 0, null, () => new IPEndPoint[0], 3600000);
                ctx.Cowork = host;
                Assert.True(Commands.Run("/cowork", ctx).StartsWith("Co-working is off"), "status while off");
                Assert.True(Commands.Run("/cowork pair", ctx).Contains("/cowork on first"), "pair needs it on");
                Assert.True(Commands.Run("/cowork join 123456", ctx).Contains("/cowork on first"), "join needs it on");
                Assert.True(Commands.Run("/cowork friends", ctx).StartsWith("No co-working friends"), "no friends yet");
                Assert.True(Commands.Run("/cowork dance", ctx).StartsWith("Try /cowork"), "usage");
            }
            finally { Delete(dir); }
        }

        // ------------------------------------------------------------------ end to end, real UDP on loopback
        [Test]
        static void EndToEnd_TwoMilosPairAndShareStatus_OverLoopbackUdp()
        {
            string dir = TempDir();
            CoworkHost a = null, b = null;
            try
            {
                var sa = new Settings { Name = "Ana" }; var sb = new Settings { Name = "Bo" };
                var la = new CoworkLocal { PetOut = true };
                var lb = new CoworkLocal { PetOut = true };
                a = new CoworkHost(sa, () => la, Path.Combine(dir, "a.json"), IPAddress.Loopback, 0, null,
                                   () => new[] { new IPEndPoint(IPAddress.Loopback, b.Port) }, 3600000);
                b = new CoworkHost(sb, () => lb, Path.Combine(dir, "b.json"), IPAddress.Loopback, 0, null,
                                   () => new[] { new IPEndPoint(IPAddress.Loopback, a.Port) }, 3600000);
                Assert.True(a.Command("on", null, Journal.NowUnix(), null).StartsWith("Co-working is on"), "A on");
                Assert.True(b.Command("on", null, Journal.NowUnix(), null).StartsWith("Co-working is on"), "B on");
                Assert.True(sa.Cowork && sb.Cowork, "the setting is on");
                Assert.True(a.Port != b.Port && a.Port != CoworkHost.DefaultPort, "test ports, never 4319");

                Assert.True(b.Join("000000", 1000).StartsWith("No Milo answered"), "no code open: nobody answers");

                string pair = a.Command("pair", null, Journal.NowUnix(), null);
                var m = Regex.Match(pair, @"/cowork join (\d{6})");
                Assert.True(m.Success, "a code: " + pair);
                string wrong = m.Groups[1].Value == "111111" ? "222222" : "111111";
                Assert.True(b.Join(wrong, 4000).Contains("didn't match"), "a wrong code over the wire");
                string joined = b.Command("join " + m.Groups[1].Value, null, Journal.NowUnix(), null);
                Assert.True(joined.StartsWith("Paired"), "joined: " + joined);
                Assert.True(Wait(() => a.Engine.FriendCount == 1, 3000), "A got the confirm");
                Assert.Equal(1, b.Engine.FriendCount, "B has A");
                a.Engine.TakeEvents(); b.Engine.TakeEvents();

                la.Focusing = true; la.FocusLeftSeconds = 25 * 60;
                a.SendNow();
                Assert.True(Wait(() => b.Engine.Friends().Any(f => f.Online && f.Name == "Ana" && f.Focus && f.MinutesLeft == 25), 3000), "B sees Ana focusing");
                Assert.True(b.Engine.NearbyCount >= 1, "and A's beacon");
                var ev = b.Engine.TakeEvents();
                Assert.True(ev.Any(e => e.Kind == "focus" && e.Name == "Ana"), "B's Milo may react");
                Assert.True(b.FriendsText().Contains("1. Ana — focusing, 25 min left · Milo out"), "/cowork friends: " + b.FriendsText());

                sb.JournalPrivate = true;
                b.SendNow();
                Assert.True(Wait(() => a.Engine.Friends().Any(f => f.Online && f.Private), 3000), "A sees B as private");
                Assert.True(a.Engine.Friends()[0].Name.StartsWith("friend "), "B never sent a name while private");
                sb.JournalPrivate = false;
                b.SendNow();
                Assert.True(Wait(() => a.Engine.Friends().Any(f => f.Online && !f.Private && f.Name == "Bo"), 3000), "private off: B's name arrives");
                Assert.True(a.Command("status", null, Journal.NowUnix(), null).Contains("1 of 1 friend online"), "status: " + a.Command("status", null, Journal.NowUnix(), null));

                Assert.True(a.Command("off", null, Journal.NowUnix(), null).StartsWith("Co-working is off"), "off");
                Assert.False(sa.Cowork || a.Running, "off and not listening");
                Assert.Equal(1, a.Engine.FriendCount, "friends are kept");
            }
            finally { if (a != null) a.Stop(); if (b != null) b.Stop(); Delete(dir); }
        }

        static bool Wait(Func<bool> cond, int ms)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms) { if (cond()) return true; Thread.Sleep(20); }
            return cond();
        }

        [Test]
        static void PortTaken_IsReported_SettingStaysOff()
        {
            string dir = TempDir();
            var squat = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ExclusiveAddressUse = true };
            try
            {
                squat.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                int port = ((IPEndPoint)squat.LocalEndPoint).Port;
                var S = new Settings();
                var host = new CoworkHost(S, null, Path.Combine(dir, "f.json"), IPAddress.Loopback, port, null, () => new IPEndPoint[0], 3600000);
                string r = host.Command("on", null, T0, null);
                Assert.True(r.StartsWith("Co-working couldn't start") && r.Contains("already used"), "reported: " + r);
                Assert.False(S.Cowork || host.Running, "stays off");
            }
            finally { squat.Close(); Delete(dir); }
        }

        // ------------------------------------------------------------------ the ghosts
        [Test]
        static void Renderer_DrawsFriendGhosts_AnyLookAndName()
        {
            using (var bmp = new Bitmap(180, 120, System.Drawing.Imaging.PixelFormat.Format32bppPArgb))
            using (var g = Graphics.FromImage(bmp))
            {
                var list = new List<Renderer.FriendSprite>
                {
                    new Renderer.FriendSprite { Name = "Ana", Seed = "0123456789abcdef", Look = "focus" },
                    new Renderer.FriendSprite { Name = "A very long friend name 🚀", Seed = "fedcba9876543210", Look = "private" },
                    new Renderer.FriendSprite { Name = "", Seed = null, Look = "working" },
                    new Renderer.FriendSprite { Name = "fourth", Seed = "x", Look = "away" },
                };
                Renderer.DrawFriends(g, list, 50, 100, 1, 3.2f);
                Renderer.DrawFriends(g, list, 2, 30, 2, 0);   // cramped and scaled: still no exception
                Renderer.DrawFriends(g, null, 50, 100, 1, 0);
                bool drew = false;
                for (int x = 0; x < 60 && !drew; x++) for (int y = 0; y < 120 && !drew; y++) drew = bmp.GetPixel(x, y).A > 0;
                Assert.True(drew, "something was drawn left of Milo");
            }
        }
    }
}
