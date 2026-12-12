// Cowork.cs — co-working pets: other Milos on the same home network show up as small ghost friends next to Milo.
// OFF by default: /cowork on (Ctrl+M bar only; Terminal Milo and Pocket Milo never get it).
//
// The wire (UDP, IPv4, port 4319 = CoworkHost.DefaultPort; the bridge is TCP 4317 and Pocket Milo TCP 4318). Every packet is
// printable ASCII, at most 1024 bytes, "MILO1 <type> <fields...>" with single spaces; anything else is dropped unread.
//   B  beacon        MILO1 B <instance>                                  every 15 s; a random id made at each start, nothing else
//   J  join          MILO1 J <instance> <session> <X>                    /cowork join <code>: broadcast, SPAKE2 share
//   H  hello         MILO1 H <instance> <session> <Y> <hostConfirm>      the PC showing the code answers, to that address only
//   C  confirm       MILO1 C <instance> <session> <joinerConfirm>        the joiner proves it had the code too
//   S  status        MILO1 S <friendship> <unix ts> <nonce> <ciphertext> <hmac>   every 15 s per friend
// Who is listened to: only private / link-local IPv4 peers (PocketNet.IsAllowed; 127/8 too, so two Milos on one PC work).
// Beacons and status go to the directed broadcast address of each private IPv4 network this PC is on, never to the internet.
//
// Pairing: /cowork pair shows a 6-digit code (single use, 5 minutes, at most 5 join attempts, attempts rate-limited per address
// and overall). The code is never sent. Both sides run SPAKE2 (RFC 9382's construction) in the 2048-bit RFC 3526 group with the
// code as the password, so someone on the Wi-Fi who records the exchange learns nothing they can test codes against offline, and
// an active attacker gets one guess per attempt (5 per code, 1 in a million each). The result is a 256-bit per-friendship secret,
// stored DPAPI-protected in %LOCALAPPDATA%\Milo\cowork-friends.json; /cowork forget removes it.
// Status: AES-256-CBC (random IV = the nonce) then HMAC-SHA256 over "MILO1 S fid ts nonce ciphertext" (encrypt-then-MAC), with
// separate keys per direction (a packet bounced back to its sender doesn't verify). Timestamps more than 2 minutes off are
// refused and every accepted nonce is remembered until its timestamp is too old to pass, so a recorded packet can't be replayed.
// What a friend learns: your Settings Name, idle / working / focus / away, focus on + minutes left, and whether Milo is out on
// your screen. Never window titles, apps, projects, journal content or agent sessions (CoworkStatus has no field for them).
// While /private is on, the status says only "private". Windows Firewall may ask once: allow private networks only.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace Milo
{
    // ====================================================================== who may talk to us, where our packets go
    public static class CoworkNet
    {
        /// <summary>An IPv4 (or IPv4-mapped) private / link-local / loopback peer with a real port. Everything else is ignored.</summary>
        public static bool IsAllowed(IPEndPoint ep)
        {
            if (ep == null || ep.Port <= 0) return false;
            var a = ep.Address;
            if (a == null) return false;
            if (a.AddressFamily == AddressFamily.InterNetworkV6 && a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
            return a.AddressFamily == AddressFamily.InterNetwork && PocketNet.IsAllowed(a);
        }

        /// <summary>The directed broadcast address (e.g. 192.168.1.255) of each private IPv4 network of an adapter that is up.</summary>
        public static List<IPEndPoint> BroadcastTargets(int port)
        {
            var list = new List<IPEndPoint>();
            try
            {
                foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback || nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                    foreach (var u in nic.GetIPProperties().UnicastAddresses)
                    {
                        var bc = Broadcast(u.Address, SafeMask(u));
                        if (bc == null) continue;
                        var ep = new IPEndPoint(bc, port);
                        if (!list.Contains(ep) && list.Count < 8) list.Add(ep);
                    }
                }
            }
            catch { /* no adapters to list: nothing is sent */ }
            return list;
        }

        static IPAddress SafeMask(UnicastIPAddressInformation u) { try { return u.IPv4Mask; } catch { return null; } }

        /// <summary>address | ~mask, only for a private (not loopback) IPv4 address whose broadcast is still private. Else null.</summary>
        public static IPAddress Broadcast(IPAddress addr, IPAddress mask)
        {
            if (addr == null || mask == null || addr.AddressFamily != AddressFamily.InterNetwork || mask.AddressFamily != AddressFamily.InterNetwork) return null;
            var a = addr.GetAddressBytes(); var m = mask.GetAddressBytes();
            if (a[0] == 127 || !PocketNet.IsAllowed(addr)) return null;
            if (m.All(x => x == 255) || m.All(x => x == 0)) return null;   // a /32 has no neighbours; a /0 would be everyone
            var b = new byte[4];
            for (int i = 0; i < 4; i++) b[i] = (byte)(a[i] | ~m[i]);
            var bc = new IPAddress(b);
            return PocketNet.IsAllowed(bc) ? bc : null;
        }
    }

    // ====================================================================== crypto (SPAKE2 for pairing, AES + HMAC for status)
    public static class CoworkCrypto
    {
        // RFC 3526 group 14: a 2048-bit safe prime p = 2q + 1; g = 2 generates the subgroup of prime order q (tests check all three).
        const string PrimeHex =
            "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA63B139B22514A08798E3404DD" +
            "EF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7ED" +
            "EE386BFB5A899FA5AE9F24117C4B1FE649286651ECE45B3DC2007CB8A163BF0598DA48361C55D39A69163FA8FD24CF5F" +
            "83655D23DCA3AD961C62F356208552BB9ED529077096966D670C354E4ABC9804F1746C08CA18217C32905E462E36CE3B" +
            "E39E772C180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF6955817183995497CEA956AE515D2261898FA0510" +
            "15728E5A8AACAA68FFFFFFFFFFFFFFFF";
        public const int ElementBytes = 256;
        public static readonly BigInteger P = FromBE(FromHexAny(PrimeHex));
        public static readonly BigInteger Q = (P - 1) / 2;
        public static readonly BigInteger G = 2;
        // M and N: hashed into the subgroup (square of a hash), so nobody knows their discrete logs. SPAKE2 needs exactly that.
        public static readonly BigInteger M = HashToGroup("milo-cowork/spake2/M/v1");
        public static readonly BigInteger N = HashToGroup("milo-cowork/spake2/N/v1");
        static readonly BigInteger MInv = BigInteger.ModPow(M, P - 2, P), NInv = BigInteger.ModPow(N, P - 2, P);   // so mask^-w is a short exponent

        // ---- numbers <-> bytes (big-endian, unsigned)
        public static BigInteger FromBE(byte[] be)
        {
            var le = new byte[be.Length + 1];   // + a zero byte: always positive
            for (int i = 0; i < be.Length; i++) le[i] = be[be.Length - 1 - i];
            return new BigInteger(le);
        }

        public static byte[] ToBE(BigInteger v, int len)
        {
            if (v.Sign < 0) throw new ArgumentException("negative");
            var le = v.ToByteArray();
            int n = le.Length;
            while (n > 0 && le[n - 1] == 0) n--;
            if (n > len) throw new ArgumentException("too large");
            var be = new byte[len];
            for (int i = 0; i < n; i++) be[len - 1 - i] = le[i];
            return be;
        }

        static BigInteger HashToGroup(string label)
        {
            var wide = new byte[288];   // 2304 bits: reduced mod a 2048-bit p, the bias is < 2^-256
            using (var sha = SHA256.Create())
                for (int i = 0; i < 9; i++)
                {
                    var h = sha.ComputeHash(Encoding.ASCII.GetBytes(label + "/" + i));
                    Buffer.BlockCopy(h, 0, wide, i * 32, 32);
                }
            var e = BigInteger.ModPow(BigInteger.Remainder(FromBE(wide), P), 2, P);
            if (e <= 1) throw new InvalidOperationException("hash to group");
            return e;
        }

        /// <summary>1 &lt; e &lt; p-1 and e is in the order-q subgroup (no small-subgroup tricks).</summary>
        public static bool ValidElement(BigInteger e) { return e > 1 && e < P - 1 && BigInteger.ModPow(e, Q, P).IsOne; }

        public static byte[] RandomBytes(int n)
        {
            var b = new byte[n];
            using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(b);
            return b;
        }

        public static string RandomHex(int bytes) { return Hex(RandomBytes(bytes)); }

        static BigInteger RandomScalar() { return BigInteger.Remainder(FromBE(RandomBytes(ElementBytes + 32)), Q - 1) + 1; }   // in [1, q-1]

        /// <summary>The password scalar w for a 6-digit code (SHA-256, so w &lt; 2^256 &lt; q).</summary>
        public static BigInteger CodeScalar(string code)
        {
            using (var sha = SHA256.Create()) return FromBE(sha.ComputeHash(Encoding.ASCII.GetBytes("milo-cowork/spake2/w/v1|" + code)));
        }

        /// <summary>One side of SPAKE2. Joiner: X = g^x · M^w. Host: Y = g^y · N^w. K = (peer / mask^w)^secret.</summary>
        public sealed class Spake2
        {
            readonly bool host; readonly BigInteger w, secret;
            public readonly byte[] Public;

            public Spake2(bool host, BigInteger w)
            {
                this.host = host; this.w = BigInteger.Remainder(w, Q); secret = RandomScalar();
                var mine = BigInteger.ModPow(G, secret, P) * BigInteger.ModPow(host ? N : M, this.w, P) % P;
                Public = ToBE(mine, ElementBytes);
            }

            /// <summary>The shared element K (256 bytes), or null if the peer's share isn't a valid group element.</summary>
            public byte[] Finish(byte[] peer)
            {
                if (peer == null || peer.Length != ElementBytes) return null;
                var e = FromBE(peer);
                if (!ValidElement(e)) return null;
                var unmask = BigInteger.ModPow(host ? MInv : NInv, w, P);   // mask^-w
                var k = BigInteger.ModPow(e * unmask % P, secret, P);
                if (k <= 1) return null;
                return ToBE(k, ElementBytes);
            }
        }

        public sealed class PairKeys { public byte[] Secret, Confirm; public string Fid; }

        /// <summary>Everything both sides saw, length-prefixed, hashed; the friendship secret, confirmation key and id come from it.</summary>
        public static PairKeys Derive(string hostInst, string joinerInst, string sid, byte[] x, byte[] y, byte[] k, BigInteger w)
        {
            byte[] tt;
            using (var ms = new MemoryStream())
            {
                foreach (var part in new[] { Encoding.ASCII.GetBytes("milo-cowork/pair/v1"), Encoding.ASCII.GetBytes(hostInst), Encoding.ASCII.GetBytes(joinerInst),
                                             Encoding.ASCII.GetBytes(sid), x, y, k, ToBE(BigInteger.Remainder(w, Q), 32) })
                {
                    var len = BitConverter.GetBytes(part.Length);
                    if (BitConverter.IsLittleEndian) Array.Reverse(len);
                    ms.Write(len, 0, 4); ms.Write(part, 0, part.Length);
                }
                using (var sha = SHA256.Create()) tt = sha.ComputeHash(ms.ToArray());
            }
            return new PairKeys { Secret = Hmac(tt, "secret"), Confirm = Hmac(tt, "confirm"), Fid = Hex(Hmac(tt, "fid")).Substring(0, 16) };
        }

        public static byte[] Hmac(byte[] key, byte[] data) { using (var h = new HMACSHA256(key)) return h.ComputeHash(data); }
        public static byte[] Hmac(byte[] key, string label) { return Hmac(key, Encoding.ASCII.GetBytes(label)); }

        public static string Confirmation(byte[] confirmKey, string role) { return Hex(Hmac(confirmKey, "milo-cowork/confirm/" + role)); }
        public static byte[] MacKey(byte[] secret, string role) { return Hmac(secret, "milo-cowork/status/mac/" + role); }
        public static byte[] EncKey(byte[] secret, string role) { return Hmac(secret, "milo-cowork/status/enc/" + role); }

        public static byte[] Encrypt(byte[] key, byte[] iv, byte[] plain)
        {
            using (var aes = new AesCryptoServiceProvider { Key = key, IV = iv, Mode = CipherMode.CBC, Padding = PaddingMode.PKCS7 })
            using (var enc = aes.CreateEncryptor())
                return enc.TransformFinalBlock(plain, 0, plain.Length);
        }

        /// <summary>null if it doesn't decrypt (only ever called after the HMAC checked out).</summary>
        public static byte[] Decrypt(byte[] key, byte[] iv, byte[] cipher)
        {
            try
            {
                using (var aes = new AesCryptoServiceProvider { Key = key, IV = iv, Mode = CipherMode.CBC, Padding = PaddingMode.PKCS7 })
                using (var dec = aes.CreateDecryptor())
                    return dec.TransformFinalBlock(cipher, 0, cipher.Length);
            }
            catch (CryptographicException) { return null; }
        }

        public static string Hex(byte[] b) { return BitConverter.ToString(b).Replace("-", "").ToLowerInvariant(); }

        static byte[] FromHexAny(string h)
        {
            var b = new byte[h.Length / 2];
            for (int i = 0; i < b.Length; i++) b[i] = byte.Parse(h.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return b;
        }

        /// <summary>Lowercase hex of exactly len characters → bytes; anything else → null.</summary>
        public static byte[] FromHex(string h, int len)
        {
            if (!IsHex(h, len)) return null;
            return FromHexAny(h);
        }

        public static bool IsHex(string s, int len)
        {
            if (s == null || s.Length != len) return false;
            foreach (char c in s) if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            return true;
        }

        /// <summary>Canonical padded base64 of at most maxChars characters → bytes; anything else (whitespace, odd padding) → null.</summary>
        public static byte[] FromBase64Strict(string s, int maxChars)
        {
            if (string.IsNullOrEmpty(s) || s.Length > maxChars || s.Length % 4 != 0) return null;
            foreach (char c in s)
                if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '+' || c == '/' || c == '=')) return null;
            byte[] b;
            try { b = Convert.FromBase64String(s); } catch (FormatException) { return null; }
            return Convert.ToBase64String(b) == s ? b : null;   // one spelling per value
        }
    }

    // ====================================================================== packets (strict, bounded)
    public sealed class CoworkPacket
    {
        public const int MaxBytes = 1024;
        public const string Magic = "MILO1";
        public const int MaxCipherBytes = 256;     // the status plaintext is at most ~250 bytes
        public const long MaxTimestamp = 99999999999L;
        static readonly int ElementB64 = (CoworkCrypto.ElementBytes + 2) / 3 * 4;

        public char Type;
        public string Inst, Sid, Fid, Nonce, Mac, Confirm, Signed;
        public long Ts;
        public byte[] Element, Cipher;

        /// <summary>The packet, or null for anything that isn't exactly one of the five shapes.</summary>
        public static CoworkPacket Parse(byte[] data, int length)
        {
            if (data == null || length < 9 || length > MaxBytes || length > data.Length) return null;
            for (int i = 0; i < length; i++) if (data[i] < 0x20 || data[i] > 0x7E) return null;   // printable ASCII, no newlines
            string s = Encoding.ASCII.GetString(data, 0, length);
            var t = s.Split(' ');
            foreach (var tok in t) if (tok.Length == 0) return null;                               // single spaces, no edges
            if (t.Length < 3 || t[0] != Magic || t[1].Length != 1) return null;
            var p = new CoworkPacket { Type = t[1][0] };
            switch (p.Type)
            {
                case 'B':
                    if (t.Length != 3 || !CoworkCrypto.IsHex(t[2], 16)) return null;
                    p.Inst = t[2];
                    return p;
                case 'J':
                case 'H':
                    if (t.Length != (p.Type == 'J' ? 5 : 6) || !CoworkCrypto.IsHex(t[2], 16) || !CoworkCrypto.IsHex(t[3], 16)) return null;
                    p.Inst = t[2]; p.Sid = t[3];
                    p.Element = CoworkCrypto.FromBase64Strict(t[4], ElementB64);
                    if (p.Element == null || p.Element.Length != CoworkCrypto.ElementBytes) return null;
                    if (p.Type == 'H') { if (!CoworkCrypto.IsHex(t[5], 64)) return null; p.Confirm = t[5]; }
                    return p;
                case 'C':
                    if (t.Length != 5 || !CoworkCrypto.IsHex(t[2], 16) || !CoworkCrypto.IsHex(t[3], 16) || !CoworkCrypto.IsHex(t[4], 64)) return null;
                    p.Inst = t[2]; p.Sid = t[3]; p.Confirm = t[4];
                    return p;
                case 'S':
                    if (t.Length != 7 || !CoworkCrypto.IsHex(t[2], 16) || !CoworkCrypto.IsHex(t[4], 32) || !CoworkCrypto.IsHex(t[6], 64)) return null;
                    if (!ParseTs(t[3], out p.Ts)) return null;
                    p.Fid = t[2]; p.Nonce = t[4]; p.Mac = t[6];
                    p.Cipher = CoworkCrypto.FromBase64Strict(t[5], (MaxCipherBytes + 2) / 3 * 4);
                    if (p.Cipher == null || p.Cipher.Length < 16 || p.Cipher.Length > MaxCipherBytes || p.Cipher.Length % 16 != 0) return null;
                    p.Signed = s.Substring(0, s.Length - 65);   // everything before " <mac>"
                    return p;
            }
            return null;
        }

        static bool ParseTs(string v, out long ts)
        {
            ts = 0;
            if (v.Length == 0 || v.Length > 11 || (v.Length > 1 && v[0] == '0')) return false;
            foreach (char c in v) if (c < '0' || c > '9') return false;
            ts = long.Parse(v, CultureInfo.InvariantCulture);
            return ts <= MaxTimestamp;
        }

        static byte[] A(string s) { return Encoding.ASCII.GetBytes(s); }
        public static byte[] Beacon(string inst) { return A(Magic + " B " + inst); }
        public static byte[] Join(string inst, string sid, byte[] x) { return A(Magic + " J " + inst + " " + sid + " " + Convert.ToBase64String(x)); }
        public static byte[] Hello(string inst, string sid, byte[] y, string confirm) { return A(Magic + " H " + inst + " " + sid + " " + Convert.ToBase64String(y) + " " + confirm); }
        public static byte[] ConfirmPacket(string inst, string sid, string confirm) { return A(Magic + " C " + inst + " " + sid + " " + confirm); }

        /// <summary>An encrypted, authenticated status packet for one friendship (sender's direction keys).</summary>
        public static byte[] Status(string fid, long ts, byte[] nonce, string plain, byte[] encKey, byte[] macKey)
        {
            var ct = CoworkCrypto.Encrypt(encKey, nonce, Encoding.UTF8.GetBytes(plain));
            string signed = Magic + " S " + fid + " " + ts.ToString(CultureInfo.InvariantCulture) + " " + CoworkCrypto.Hex(nonce) + " " + Convert.ToBase64String(ct);
            return A(signed + " " + CoworkCrypto.Hex(CoworkCrypto.Hmac(macKey, A(signed))));
        }
    }

    // ====================================================================== what a friend may learn (coarse, by construction)
    public enum CoworkMood { Idle, Working, Focus, Away }

    /// <summary>The only inputs the status is built from: booleans and a number. No strings from the PC can get in.</summary>
    public sealed class CoworkLocal
    {
        public bool Focusing;           // a /focus session is running
        public long FocusLeftSeconds;
        public bool Away;               // Milo is asleep (you're idle) or the session is locked
        public bool AgentBusy;          // Claude Code is thinking / working
        public bool PetOut;             // Milo is on screen (not hidden for a fullscreen app)
    }

    public sealed class CoworkStatus
    {
        public const int MaxName = 24, MaxMinutes = 600;
        public bool Private;
        public string Name = "";
        public CoworkMood Mood;
        public bool Focus;
        public int MinutesLeft;
        public bool PetNearby;

        public static readonly string[] MoodWords = { "idle", "working", "focus", "away" };

        public static CoworkStatus Build(Settings s, CoworkLocal l, long nowUtc)
        {
            s = s ?? new Settings(); l = l ?? new CoworkLocal();
            if (s.IsPrivateAt(nowUtc)) return new CoworkStatus { Private = true };
            var st = new CoworkStatus { Name = CleanName(s.Name) };
            st.Mood = l.Focusing ? CoworkMood.Focus : l.Away ? CoworkMood.Away : l.AgentBusy ? CoworkMood.Working : CoworkMood.Idle;
            st.Focus = l.Focusing;
            st.MinutesLeft = l.Focusing ? (int)Math.Max(0, Math.Min(MaxMinutes, (l.FocusLeftSeconds + 59) / 60)) : 0;
            st.PetNearby = l.PetOut && !l.Away;
            return st;
        }

        /// <summary>"n=Sam&amp;s=focus&amp;f=1&amp;m=12&amp;p=1", or just "s=private".</summary>
        public string Encode()
        {
            if (Private) return "s=private";
            return "n=" + Uri.EscapeDataString(CleanName(Name)) + "&s=" + MoodWords[(int)Mood] + "&f=" + (Focus ? 1 : 0) +
                   "&m=" + Math.Max(0, Math.Min(MaxMinutes, MinutesLeft)).ToString(CultureInfo.InvariantCulture) + "&p=" + (PetNearby ? 1 : 0);
        }

        /// <summary>Exactly the five fields in order (or "s=private"); anything else → null.</summary>
        public static CoworkStatus Decode(string s)
        {
            if (s == null || s.Length > CoworkPacket.MaxCipherBytes) return null;
            if (s == "s=private") return new CoworkStatus { Private = true };
            var parts = s.Split('&');
            if (parts.Length != 5) return null;
            string[] keys = { "n=", "s=", "f=", "m=", "p=" };
            for (int i = 0; i < 5; i++) if (!parts[i].StartsWith(keys[i], StringComparison.Ordinal)) return null;
            string n = parts[0].Substring(2), mood = parts[1].Substring(2), f = parts[2].Substring(2), m = parts[3].Substring(2), p = parts[4].Substring(2);
            int mi = Array.IndexOf(MoodWords, mood);
            if (mi < 0 || (f != "0" && f != "1") || (p != "0" && p != "1")) return null;
            if (m.Length == 0 || m.Length > 3 || (m.Length > 1 && m[0] == '0') || m.Any(c => c < '0' || c > '9')) return null;
            int mins = int.Parse(m, CultureInfo.InvariantCulture);
            if (mins > MaxMinutes) return null;
            string name;
            try { name = Uri.UnescapeDataString(n); } catch { return null; }
            return new CoworkStatus { Name = CleanName(name), Mood = (CoworkMood)mi, Focus = f == "1", MinutesLeft = mins, PetNearby = p == "1" };
        }

        /// <summary>One line of plain text, at most 24 characters: no control, format (bidi), separator or lone surrogate chars.</summary>
        public static string CleanName(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(Math.Min(s.Length, 64));
            for (int i = 0; i < s.Length && sb.Length < 128; i++)
            {
                char c = s[i];
                if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) { sb.Append(c).Append(s[i + 1]); i++; continue; }
                if (char.IsSurrogate(c)) { sb.Append(' '); continue; }
                var cat = char.GetUnicodeCategory(c);
                if (cat == UnicodeCategory.Control || cat == UnicodeCategory.Format || cat == UnicodeCategory.LineSeparator ||
                    cat == UnicodeCategory.ParagraphSeparator || cat == UnicodeCategory.PrivateUse || cat == UnicodeCategory.OtherNotAssigned) { sb.Append(' '); continue; }
                sb.Append(char.IsWhiteSpace(c) ? ' ' : c);
            }
            string r = Regex.Replace(sb.ToString(), " {2,}", " ").Trim();
            if (r.Length > MaxName) r = r.Substring(0, char.IsHighSurrogate(r[MaxName - 1]) ? MaxName - 1 : MaxName).TrimEnd();
            return r;
        }

        public string Describe()
        {
            if (Private) return "private";
            string m = Mood == CoworkMood.Focus ? "focusing" : Mood == CoworkMood.Working ? "working" : Mood == CoworkMood.Away ? "away" : "idle";
            if (Focus) m += MinutesLeft > 0 ? ", " + MinutesLeft + " min left" : "";
            if (Focus && Mood != CoworkMood.Focus) m += " (focus on)";
            return m + (PetNearby ? " · Milo out" : "");
        }
    }

    // ====================================================================== friends (stored DPAPI-protected)
    public sealed class CoworkFriend
    {
        public string Fid, Role, Name;   // Role: "host" (this PC showed the code) or "joiner"
        public long PairedUtc;
        internal byte[] Secret, MyMac, MyEnc, PeerMac, PeerEnc;
        // in memory only: never written to disk (no history of when a friend was around)
        internal CoworkStatus Last;
        internal long LastSeenUtc, LastTs;
        internal int Rejected;
        internal readonly Dictionary<string, long> Nonces = new Dictionary<string, long>(StringComparer.Ordinal);

        internal void DeriveKeys()
        {
            string peer = Role == "host" ? "joiner" : "host";
            MyMac = CoworkCrypto.MacKey(Secret, Role); MyEnc = CoworkCrypto.EncKey(Secret, Role);
            PeerMac = CoworkCrypto.MacKey(Secret, peer); PeerEnc = CoworkCrypto.EncKey(Secret, peer);
        }
    }

    public sealed class CoworkFriendRecord   // the JSON shape on disk
    {
        public string Fid { get; set; }
        public string Role { get; set; }
        public string Name { get; set; }
        public long PairedUtc { get; set; }
        public string Secret { get; set; }   // base64 of DPAPI(CurrentUser) over the 32-byte secret
    }

    public static class CoworkStore
    {
        public const int MaxFriends = 16;
        static readonly byte[] Entropy = Encoding.ASCII.GetBytes("milo-cowork/friend-secret/v1");
        public static string DefaultPath { get { return Path.Combine(Journal.DefaultFolder, "cowork-friends.json"); } }

        /// <summary>Every well-formed friend whose secret this Windows user can unprotect; a corrupt file means no friends (fails closed).</summary>
        public static List<CoworkFriend> Load(string path)
        {
            var list = new List<CoworkFriend>();
            try
            {
                if (path == null || !File.Exists(path) || new FileInfo(path).Length > 64 * 1024) return list;
                var recs = new JavaScriptSerializer().Deserialize<List<CoworkFriendRecord>>(File.ReadAllText(path, Encoding.UTF8));
                foreach (var r in recs ?? new List<CoworkFriendRecord>())
                {
                    if (r == null || !CoworkCrypto.IsHex(r.Fid, 16) || (r.Role != "host" && r.Role != "joiner") || list.Any(x => x.Fid == r.Fid)) continue;
                    byte[] secret;
                    try { secret = ProtectedData.Unprotect(Convert.FromBase64String(r.Secret ?? ""), Entropy, DataProtectionScope.CurrentUser); }
                    catch { continue; }
                    if (secret == null || secret.Length != 32) continue;
                    var f = new CoworkFriend { Fid = r.Fid, Role = r.Role, Name = CoworkStatus.CleanName(r.Name), PairedUtc = r.PairedUtc, Secret = secret };
                    f.DeriveKeys();
                    list.Add(f);
                    if (list.Count >= MaxFriends) break;
                }
            }
            catch { list.Clear(); }
            return list;
        }

        public static void Save(string path, IEnumerable<CoworkFriend> friends)
        {
            if (path == null) return;
            try
            {
                var recs = friends.Select(f => new CoworkFriendRecord
                {
                    Fid = f.Fid, Role = f.Role, Name = f.Name ?? "", PairedUtc = f.PairedUtc,
                    Secret = Convert.ToBase64String(ProtectedData.Protect(f.Secret, Entropy, DataProtectionScope.CurrentUser))
                }).ToList();
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, new JavaScriptSerializer().Serialize(recs), new UTF8Encoding(false));
                if (!File.Exists(path)) { File.Move(tmp, path); return; }
                try { File.Replace(tmp, path, null); }
                catch (IOException) { File.Copy(tmp, path, true); File.Delete(tmp); }
            }
            catch { /* the friendship still works until Milo restarts */ }
        }
    }

    // ====================================================================== small sliding-window limiter (callers lock)
    public sealed class CoworkLimiter
    {
        readonly long window; readonly int perKey, overallMax, maxKeys;
        readonly Dictionary<string, List<long>> byKey = new Dictionary<string, List<long>>(StringComparer.Ordinal);
        readonly List<long> overall = new List<long>();

        public CoworkLimiter(long windowSeconds, int perKey, int overallMax, int maxKeys = 256)
        { window = windowSeconds; this.perKey = perKey; this.overallMax = overallMax; this.maxKeys = maxKeys; }

        public bool Allow(string key, long nowUtc)
        {
            long cut = nowUtc - window;
            overall.RemoveAll(t => t <= cut);
            foreach (var k in byKey.Keys.ToList()) { var l = byKey[k]; l.RemoveAll(t => t <= cut); if (l.Count == 0) byKey.Remove(k); }
            List<long> mine;
            byKey.TryGetValue(key ?? "?", out mine);
            if (overall.Count >= overallMax || (mine != null && mine.Count >= perKey)) return false;
            if (mine == null) { if (byKey.Count >= maxKeys) return false; mine = new List<long>(); byKey[key ?? "?"] = mine; }
            mine.Add(nowUtc); overall.Add(nowUtc);
            return true;
        }
    }

    // ====================================================================== the protocol (no sockets: tests drive it directly)
    public sealed class CoworkOut
    {
        public byte[] Data;
        public IPEndPoint To;   // null = every broadcast target
        public CoworkOut(byte[] d, IPEndPoint to) { Data = d; To = to; }
    }

    public sealed class CoworkEvent { public string Kind, Name; }   // "paired" | "focus"

    public sealed class CoworkFriendView
    {
        public string Fid, Name, Role;
        public bool Online, EverSeen, Private, Focus, PetNearby;
        public CoworkMood Mood;
        public int MinutesLeft, Rejected;
        public string Describe()
        {
            if (!Online) return EverSeen ? "offline" : "not seen yet";
            return new CoworkStatus { Private = Private, Mood = Mood, Focus = Focus, MinutesLeft = MinutesLeft, PetNearby = PetNearby }.Describe();
        }
    }

    public sealed class CoworkJoin
    {
        internal string Sid;
        internal CoworkCrypto.Spake2 Spake;
        internal BigInteger W;
        internal long StartedUtc;
        internal volatile int BadReplies;
        internal bool Done, Ok, Full;
        public byte[] JoinPacket;
        public readonly ManualResetEvent Finished = new ManualResetEvent(false);
        public int Bad { get { return BadReplies; } }
    }

    public sealed class CoworkEngine
    {
        public const long CodeLifetimeSeconds = 300, PairWindowSeconds = 60, SessionSeconds = 30, JoinSeconds = 30;
        public const int MaxTriesPerCode = 5, MaxAttemptsPerAddress = 5, MaxAttemptsOverall = 20, MaxJoinsPerMinute = 5, MaxBadReplies = 5;
        public const long MaxSkewSeconds = 120, OnlineSeconds = 45, NearbySeconds = 45;
        public const int MaxNonces = 64, MaxNearby = 32, MaxEvents = 16;

        sealed class HostSession { public string Sid, JoinerInst; public IPAddress From; public byte[] X, Hello; public CoworkCrypto.PairKeys Keys; public long StartedUtc; }

        readonly object gate = new object();
        readonly string path;
        readonly Func<long> clock;
        readonly Func<IPEndPoint, bool> allow;
        public readonly string Instance = CoworkCrypto.RandomHex(8);
        readonly List<CoworkFriend> friends;
        readonly Dictionary<string, long> nearby = new Dictionary<string, long>(StringComparer.Ordinal);
        readonly Dictionary<string, long> sent = new Dictionary<string, long>(StringComparer.Ordinal);   // our own nonces (broadcasts loop back)
        readonly List<CoworkEvent> events = new List<CoworkEvent>();
        readonly CoworkLimiter pairLimiter = new CoworkLimiter(PairWindowSeconds, MaxAttemptsPerAddress, MaxAttemptsOverall);
        readonly CoworkLimiter joinLimiter = new CoworkLimiter(60, MaxJoinsPerMinute, MaxJoinsPerMinute);
        readonly Dictionary<string, HostSession> sessions = new Dictionary<string, HostSession>(StringComparer.Ordinal);
        string code; long codeExpires; int tries;
        CoworkJoin join;
        bool nameDirty; long lastNameSave;
        public int Dropped;   // packets from outside the LAN or malformed (for tests and /cowork status)

        public CoworkEngine(string friendsPath, Func<long> clock = null, Func<IPEndPoint, bool> allow = null)
        {
            path = friendsPath; this.clock = clock ?? new Func<long>(Journal.NowUnix); this.allow = allow ?? new Func<IPEndPoint, bool>(CoworkNet.IsAllowed);
            friends = CoworkStore.Load(path);
        }

        public long Now { get { return clock(); } }

        // ------------------------------------------------------------------ pairing: the side that shows the code
        /// <summary>A fresh 6-digit code (any older one stops working), or null with the reason.</summary>
        public string NewCode(out string error)
        {
            lock (gate)
            {
                error = null;
                if (friends.Count >= CoworkStore.MaxFriends) { error = "You already have " + CoworkStore.MaxFriends + " co-working friends. /cowork forget <name> makes room."; return null; }
                code = PocketPairing.RandomDigits(6); codeExpires = clock() + CodeLifetimeSeconds; tries = 0; sessions.Clear();
                return code;
            }
        }

        public void CancelCode() { lock (gate) { code = null; tries = 0; sessions.Clear(); } }

        /// <summary>A code is waiting and may still be tried.</summary>
        public bool CodeOpen { get { lock (gate) return code != null && clock() < codeExpires && tries < MaxTriesPerCode; } }

        // ------------------------------------------------------------------ pairing: the side that types the code
        /// <summary>Starts a join (the caller broadcasts JoinPacket and waits on Finished), or null with the reason.</summary>
        public CoworkJoin StartJoin(string code6, out string error)
        {
            error = null;
            string c = PocketPairing.Normalize(code6);
            if (c == null) { error = "The code is 6 digits, e.g. /cowork join 123456."; return null; }
            lock (gate)
            {
                long now = clock();
                if (friends.Count >= CoworkStore.MaxFriends) { error = "You already have " + CoworkStore.MaxFriends + " co-working friends. /cowork forget <name> makes room."; return null; }
                if (join != null && !join.Done && now - join.StartedUtc < JoinSeconds) { error = "Already joining. Wait a few seconds."; return null; }
                if (!joinLimiter.Allow("self", now)) { error = "Too many tries. Wait a minute, then try again."; return null; }
                var w = CoworkCrypto.CodeScalar(c);
                var j = new CoworkJoin { Sid = CoworkCrypto.RandomHex(8), W = w, Spake = new CoworkCrypto.Spake2(false, w), StartedUtc = now };
                j.JoinPacket = CoworkPacket.Join(Instance, j.Sid, j.Spake.Public);
                join = j;
                return j;
            }
        }

        /// <summary>Ends a join and says how it went.</summary>
        public string EndJoin(CoworkJoin j)
        {
            lock (gate)
            {
                j.Done = true;
                if (join == j) join = null;
                if (j.Ok) return "Paired! You have a new co-working friend; their name shows up within about 15 seconds (/cowork friends).";
                if (j.Full) return "You already have " + CoworkStore.MaxFriends + " co-working friends. /cowork forget <name> makes room.";
                if (j.BadReplies > 0) return "That code didn't match. Check the code on your friend's PC (or ask for a new one with /cowork pair) and try again.";
                return "No Milo answered. On your friend's PC: /cowork on, then /cowork pair, on the same network. " +
                       "If Windows Firewall asked about Milo there, it must be allowed on private networks.";
            }
        }

        // ------------------------------------------------------------------ incoming packets
        /// <summary>One datagram. Returns what to send back (sent by the caller after the lock is released). Never throws on bad input.</summary>
        public List<CoworkOut> Handle(byte[] data, int length, IPEndPoint from)
        {
            var outs = new List<CoworkOut>();
            if (!allow(from)) { Interlocked.Increment(ref Dropped); return outs; }   // outside the home network: not even parsed
            var p = CoworkPacket.Parse(data, length);
            if (p == null) { Interlocked.Increment(ref Dropped); return outs; }
            lock (gate)
            {
                long now = clock();
                switch (p.Type)
                {
                    case 'B': OnBeacon(p, now); break;
                    case 'J': OnJoin(p, from, now, outs); break;
                    case 'H': OnHello(p, from, now, outs); break;
                    case 'C': OnConfirm(p, from, now); break;
                    case 'S': OnStatus(p, now); break;
                }
            }
            return outs;
        }

        void OnBeacon(CoworkPacket p, long now)
        {
            if (p.Inst == Instance) return;
            PruneNearby(now);
            if (!nearby.ContainsKey(p.Inst) && nearby.Count >= MaxNearby) return;
            nearby[p.Inst] = now;
        }

        void PruneNearby(long now) { foreach (var k in nearby.Where(kv => now - kv.Value > NearbySeconds).Select(kv => kv.Key).ToList()) nearby.Remove(k); }

        void OnJoin(CoworkPacket p, IPEndPoint from, long now, List<CoworkOut> outs)
        {
            if (p.Inst == Instance || code == null) return;
            if (now >= codeExpires) { code = null; sessions.Clear(); return; }
            HostSession hs;
            if (sessions.TryGetValue(p.Sid, out hs))
            {
                // the joiner re-sent its J (a lost reply): the same answer again, no new attempt counted
                if (hs.JoinerInst == p.Inst && hs.From.Equals(from.Address) && hs.X.SequenceEqual(p.Element)) outs.Add(new CoworkOut(hs.Hello, from));
                return;
            }
            if (tries >= MaxTriesPerCode) return;                               // burned: /cowork pair for a new code
            if (!pairLimiter.Allow(from.Address.ToString(), now)) return;
            tries++;
            var w = CoworkCrypto.CodeScalar(code);
            var sp = new CoworkCrypto.Spake2(true, w);
            var k = sp.Finish(p.Element);
            if (k == null) return;                                              // not a group element: counted, ignored
            var keys = CoworkCrypto.Derive(Instance, p.Inst, p.Sid, p.Element, sp.Public, k, w);
            var hello = CoworkPacket.Hello(Instance, p.Sid, sp.Public, CoworkCrypto.Confirmation(keys.Confirm, "host"));
            sessions[p.Sid] = new HostSession { Sid = p.Sid, JoinerInst = p.Inst, From = from.Address, X = p.Element, Hello = hello, Keys = keys, StartedUtc = now };
            outs.Add(new CoworkOut(hello, from));
        }

        void OnConfirm(CoworkPacket p, IPEndPoint from, long now)
        {
            HostSession hs;
            if (!sessions.TryGetValue(p.Sid, out hs)) return;
            if (hs.JoinerInst != p.Inst || !hs.From.Equals(from.Address) || now - hs.StartedUtc > SessionSeconds) return;
            if (!Bridge.SameSecret(CoworkCrypto.Confirmation(hs.Keys.Confirm, "joiner"), p.Confirm)) { sessions.Remove(p.Sid); return; }   // a wrong code
            if (friends.Count >= CoworkStore.MaxFriends) return;
            AddFriend(hs.Keys, "host", now);
            code = null; tries = 0; sessions.Clear();                           // single use
        }

        void OnHello(CoworkPacket p, IPEndPoint from, long now, List<CoworkOut> outs)
        {
            var j = join;
            if (j == null || j.Done || p.Sid != j.Sid || p.Inst == Instance || now - j.StartedUtc > JoinSeconds || j.BadReplies >= MaxBadReplies) return;
            var k = j.Spake.Finish(p.Element);
            var keys = k != null ? CoworkCrypto.Derive(p.Inst, Instance, j.Sid, j.Spake.Public, p.Element, k, j.W) : null;
            if (keys == null || !Bridge.SameSecret(CoworkCrypto.Confirmation(keys.Confirm, "host"), p.Confirm)) { j.BadReplies++; return; }
            if (friends.Count >= CoworkStore.MaxFriends) { j.Full = true; j.Done = true; j.Finished.Set(); return; }
            AddFriend(keys, "joiner", now);
            var c = CoworkPacket.ConfirmPacket(Instance, j.Sid, CoworkCrypto.Confirmation(keys.Confirm, "joiner"));
            for (int i = 0; i < 3; i++) outs.Add(new CoworkOut(c, from));       // UDP: three copies; the host takes the first
            j.Ok = true; j.Done = true; j.Finished.Set();
        }

        void AddFriend(CoworkCrypto.PairKeys keys, string role, long now)
        {
            friends.RemoveAll(f => f.Fid == keys.Fid);
            var nf = new CoworkFriend { Fid = keys.Fid, Role = role, Name = "", PairedUtc = now, Secret = keys.Secret };
            nf.DeriveKeys();
            friends.Add(nf);
            CoworkStore.Save(path, friends);
            AddEvent("paired", "");
        }

        void AddEvent(string kind, string name) { if (events.Count < MaxEvents) events.Add(new CoworkEvent { Kind = kind, Name = name }); }

        void OnStatus(CoworkPacket p, long now)
        {
            var f = friends.FirstOrDefault(x => x.Fid == p.Fid);
            if (f == null || sent.ContainsKey(p.Nonce)) return;                 // not a friend of ours / our own broadcast coming back
            if (Math.Abs(p.Ts - now) > MaxSkewSeconds) { f.Rejected++; return; }   // too old (or a clock that's far off)
            var mac = CoworkCrypto.Hex(CoworkCrypto.Hmac(f.PeerMac, Encoding.ASCII.GetBytes(p.Signed)));
            if (!Bridge.SameSecret(mac, p.Mac)) { f.Rejected++; return; }
            foreach (var k in f.Nonces.Where(kv => kv.Value < now - MaxSkewSeconds).Select(kv => kv.Key).ToList()) f.Nonces.Remove(k);
            if (f.Nonces.ContainsKey(p.Nonce)) return;                          // a replay (or the same packet via a second network)
            if (f.Nonces.Count >= MaxNonces) { f.Rejected++; return; }          // fails closed rather than forgetting a nonce early
            var plain = CoworkCrypto.Decrypt(f.PeerEnc, CoworkCrypto.FromHex(p.Nonce, 32), p.Cipher);
            CoworkStatus st = null;
            if (plain != null) { try { st = CoworkStatus.Decode(new UTF8Encoding(false, true).GetString(plain)); } catch (ArgumentException) { st = null; } }
            if (st == null) { f.Rejected++; return; }
            f.Nonces[p.Nonce] = p.Ts;

            bool wasFocusing = Online(f, now) && f.Last != null && !f.Last.Private && f.Last.Focus;
            f.LastSeenUtc = now;
            if (p.Ts < f.LastTs) return;                                        // an older packet that arrived late: seen, not shown
            f.LastTs = p.Ts; f.Last = st;
            if (!st.Private && st.Name.Length > 0 && st.Name != f.Name) { f.Name = st.Name; nameDirty = true; }
            if (nameDirty && now - lastNameSave >= 60) SaveNames(now);
            if (!st.Private && st.Focus && !wasFocusing) AddEvent("focus", Display(f));
        }

        void SaveNames(long now) { nameDirty = false; lastNameSave = now; CoworkStore.Save(path, friends); }

        static bool Online(CoworkFriend f, long now) { return f.LastSeenUtc > 0 && now - f.LastSeenUtc <= OnlineSeconds; }

        static string Display(CoworkFriend f) { return string.IsNullOrEmpty(f.Name) ? "friend " + f.Fid.Substring(0, 4) : f.Name; }

        // ------------------------------------------------------------------ outgoing, every ~15 s
        /// <summary>Our beacon and one status per friend (to every broadcast target).</summary>
        public List<CoworkOut> Tick(CoworkStatus mine)
        {
            var outs = new List<CoworkOut>();
            lock (gate)
            {
                long now = clock();
                PruneNearby(now);
                foreach (var k in sent.Where(kv => now - kv.Value > 2 * MaxSkewSeconds).Select(kv => kv.Key).ToList()) sent.Remove(k);
                if (nameDirty && now - lastNameSave >= 60) SaveNames(now);
                outs.Add(new CoworkOut(CoworkPacket.Beacon(Instance), null));
                string plain = (mine ?? new CoworkStatus { Private = true }).Encode();
                foreach (var f in friends)
                {
                    var nonce = CoworkCrypto.RandomBytes(16);
                    if (sent.Count < 1024) sent[CoworkCrypto.Hex(nonce)] = now;
                    outs.Add(new CoworkOut(CoworkPacket.Status(f.Fid, now, nonce, plain, f.MyEnc, f.MyMac), null));
                }
            }
            return outs;
        }

        // ------------------------------------------------------------------ what the UI and /cowork read
        public List<CoworkFriendView> Friends()
        {
            lock (gate)
            {
                long now = clock();
                return friends.Select(f =>
                {
                    bool on = Online(f, now);
                    var st = f.Last;
                    var v = new CoworkFriendView { Fid = f.Fid, Name = Display(f), Role = f.Role, Online = on, EverSeen = f.LastSeenUtc > 0, Rejected = f.Rejected };
                    if (on && st != null)
                    {
                        v.Private = st.Private; v.Mood = st.Mood; v.Focus = st.Focus; v.PetNearby = st.PetNearby;
                        v.MinutesLeft = st.Focus ? (int)Math.Max(0, st.MinutesLeft - Math.Max(0, now - f.LastTs) / 60) : 0;
                    }
                    return v;
                }).ToList();
            }
        }

        public List<CoworkEvent> TakeEvents() { lock (gate) { var l = events.ToList(); events.Clear(); return l; } }

        public int NearbyCount { get { lock (gate) { PruneNearby(clock()); return nearby.Count; } } }

        public long CodeExpiresUtc { get { lock (gate) return code != null ? codeExpires : 0; } }

        /// <summary>/cowork forget: a number from /cowork friends, a name (exact, any case) or the start of a friendship id.</summary>
        public string Forget(string which)
        {
            string w = (which ?? "").Trim();
            if (w.Length == 0) return "Which one? /cowork friends lists them; then /cowork forget <name or number>.";
            lock (gate)
            {
                CoworkFriend hit = null;
                int n;
                if (int.TryParse(w, NumberStyles.None, CultureInfo.InvariantCulture, out n) && n >= 1 && n <= friends.Count) hit = friends[n - 1];
                else
                {
                    var byName = friends.Where(f => string.Equals(Display(f), w, StringComparison.OrdinalIgnoreCase)).ToList();
                    if (byName.Count > 1) return "More than one friend is called " + w + ". Use the number from /cowork friends.";
                    if (byName.Count == 1) hit = byName[0];
                    else if (w.Length >= 4 && w.Length <= 16)
                    {
                        var byId = friends.Where(f => f.Fid.StartsWith(w.ToLowerInvariant(), StringComparison.Ordinal)).ToList();
                        if (byId.Count == 1) hit = byId[0];
                    }
                }
                if (hit == null) return "No co-working friend matches \"" + CoworkStatus.CleanName(w) + "\". /cowork friends lists them.";
                friends.Remove(hit);
                CoworkStore.Save(path, friends);
                return "Forgot " + Display(hit) + ". Their Milo can't see your status any more (on their PC, /cowork forget removes you too).";
            }
        }

        public int FriendCount { get { lock (gate) return friends.Count; } }
    }

    // ====================================================================== the socket, the 15 s timer, /cowork
    public sealed class CoworkHost
    {
        public const int DefaultPort = 4319;
        public const int IntervalMs = 15000;
        public const int MaxPacketsPerSecond = 64;
        const int SIO_UDP_CONNRESET = -1744830452;

        readonly object gate = new object(), sendGate = new object();
        readonly Settings S;
        readonly Func<CoworkLocal> local;
        readonly IPAddress bind;
        readonly int port, interval;
        readonly Func<long> clock;
        readonly Func<IEnumerable<IPEndPoint>> targets;
        public readonly CoworkEngine Engine;
        Socket sock;
        System.Threading.Timer timer;
        volatile bool running;
        string lastError;
        long rateSecond; int rateCount;

        /// <summary>bind = null: every IPv4 interface on DefaultPort (the real thing). Tests bind loopback on port 0 with their own targets.</summary>
        public CoworkHost(Settings settings, Func<CoworkLocal> local, string friendsPath = null, IPAddress bind = null, int port = DefaultPort,
                          Func<long> clock = null, Func<IEnumerable<IPEndPoint>> targets = null, int intervalMs = IntervalMs, Func<IPEndPoint, bool> allow = null)
        {
            S = settings ?? new Settings(); this.local = local; this.bind = bind; this.port = port; interval = intervalMs;
            this.clock = clock ?? new Func<long>(Journal.NowUnix);
            this.targets = targets ?? new Func<IEnumerable<IPEndPoint>>(delegate { return CoworkNet.BroadcastTargets(this.port); });
            Engine = new CoworkEngine(friendsPath ?? CoworkStore.DefaultPath, this.clock, allow);
        }

        public bool Running { get { return running; } }
        public int Port { get { var s = sock; try { return s != null ? ((IPEndPoint)s.LocalEndPoint).Port : port; } catch { return port; } } }

        /// <summary>Binds now (a taken port is reported right away) and starts the receive thread and the timer. null = fine.</summary>
        public string Start()
        {
            lock (gate)
            {
                if (running) return null;
                Socket s = null;
                try
                {
                    s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    s.ExclusiveAddressUse = true;          // no other program can bind this port more specifically and listen in
                    s.EnableBroadcast = true;
                    try { s.IOControl(SIO_UDP_CONNRESET, new byte[4], null); } catch { }   // an ICMP "port unreachable" must not break Receive
                    s.Bind(new IPEndPoint(bind ?? IPAddress.Any, port));
                }
                catch (SocketException e)
                {
                    try { if (s != null) s.Close(); } catch { }
                    lastError = e.SocketErrorCode == SocketError.AddressAlreadyInUse ? "UDP port " + port + " is already used by another program (or another Milo)"
                              : e.SocketErrorCode == SocketError.AccessDenied ? "Windows won't let Milo use UDP port " + port
                              : "couldn't listen on UDP port " + port + " (" + e.SocketErrorCode + ")";
                    return lastError;
                }
                sock = s; running = true; lastError = null;
                new Thread(delegate () { Receive(s); }) { IsBackground = true, Name = "milo-cowork" }.Start();
                timer = new System.Threading.Timer(delegate { SendNow(); }, null, Math.Min(1000, interval), interval);
                return null;
            }
        }

        public void Stop()
        {
            lock (gate)
            {
                running = false;
                if (timer != null) { timer.Dispose(); timer = null; }
                try { if (sock != null) sock.Close(); } catch { }
                sock = null;
                Engine.CancelCode();
            }
        }

        /// <summary>The beacon and our status to every friend, now (the timer calls this every 15 s).</summary>
        public void SendNow()
        {
            if (!running) return;
            CoworkLocal l = null;
            try { l = local != null ? local() : null; } catch { l = null; }
            CoworkStatus mine;
            try { mine = CoworkStatus.Build(S, l, clock()); } catch { mine = new CoworkStatus { Private = true }; }
            try { Send(Engine.Tick(mine)); } catch { /* never take Milo down */ }
        }

        void Receive(Socket s)
        {
            var buf = new byte[CoworkPacket.MaxBytes + 1];   // a datagram that fills it is too big
            while (running)
            {
                EndPoint ep = new IPEndPoint(IPAddress.Any, 0);
                int n;
                try { n = s.ReceiveFrom(buf, ref ep); }
                catch (SocketException) { if (!running) return; continue; }  // incl. MessageSize (> 1025 bytes: dropped by Windows)
                catch (ObjectDisposedException) { return; }
                if (n > CoworkPacket.MaxBytes || !Budget()) continue;
                try { Send(Engine.Handle(buf, n, ep as IPEndPoint)); } catch { /* a bad packet must never take Milo down */ }
            }
        }

        bool Budget()
        {
            long sec = Environment.TickCount / 1000;
            if (sec != rateSecond) { rateSecond = sec; rateCount = 0; }
            return ++rateCount <= MaxPacketsPerSecond;
        }

        void Send(List<CoworkOut> outs)
        {
            if (outs == null || outs.Count == 0) return;
            var s = sock;
            if (s == null) return;
            List<IPEndPoint> all = null;
            lock (sendGate)
                foreach (var o in outs)
                {
                    if (o.Data == null || o.Data.Length > CoworkPacket.MaxBytes) continue;
                    if (o.To != null) { SendOne(s, o.Data, o.To); continue; }
                    if (all == null) { try { all = targets().Where(t => t != null).Take(8).ToList(); } catch { all = new List<IPEndPoint>(); } }
                    foreach (var t in all) SendOne(s, o.Data, t);
                }
        }

        static void SendOne(Socket s, byte[] d, IPEndPoint to)
        {
            if (!CoworkNet.IsAllowed(to)) return;   // never anything outside the home network (private broadcasts like 192.168.1.255 pass)
            try { s.SendTo(d, to); } catch (SocketException) { } catch (ObjectDisposedException) { }
        }

        /// <summary>/cowork join: broadcasts the join (again at 1.5 s and 3 s), waits up to timeoutMs for a host that knew the code.</summary>
        public string Join(string code6, int timeoutMs = 8000)
        {
            if (!running) return "Co-working is off. /cowork on first (on both PCs), then /cowork join <code>.";
            string err;
            var j = Engine.StartJoin(code6, out err);
            if (j == null) return err;
            Send(new List<CoworkOut> { new CoworkOut(j.JoinPacket, null) });
            var sw = Stopwatch.StartNew();
            long badAt = -1; int sentCount = 1;
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (j.Finished.WaitOne(150)) break;
                if (j.Bad > 0) { if (badAt < 0) badAt = sw.ElapsedMilliseconds; else if (sw.ElapsedMilliseconds - badAt > 1500) break; }   // a wrong code: a moment for another answer
                if (sentCount < 3 && sw.ElapsedMilliseconds > sentCount * 1500) { Send(new List<CoworkOut> { new CoworkOut(j.JoinPacket, null) }); sentCount++; }
            }
            return Engine.EndJoin(j);
        }

        public string Command(string args, Action save, long nowUtc, Action<Func<string>> background)
        {
            string a = (args ?? "").Trim();
            int sp = 0;
            while (sp < a.Length && !char.IsWhiteSpace(a[sp])) sp++;
            string verb = a.Substring(0, sp).ToLowerInvariant(), rest = a.Substring(sp).Trim();
            if (verb.Length == 0 || verb == "status") return Status(nowUtc);
            if (verb == "on" || verb == "start")
            {
                if (running) return "Co-working is already on. " + Status(nowUtc);
                string err = Start();
                if (err != null) { S.Cowork = false; if (save != null) save(); return "Co-working couldn't start: " + err + "."; }
                S.Cowork = true; if (save != null) save();
                SendNow();
                return "Co-working is on (UDP port " + Port + ", home network only, no internet). Paired friends see only your name, idle/working/focus/away, " +
                       "focus minutes left and whether Milo is out; /private shows them \"private\". /cowork pair shows a code for a friend's Milo. " +
                       "If Windows Firewall asks, allow Milo on private networks only.";
            }
            if (verb == "off" || verb == "stop")
            {
                bool was = running;
                Stop();
                S.Cowork = false; if (save != null) save();
                return (was ? "Co-working is off." : "Co-working was already off.") + " Friends are kept (/cowork forget <name> removes one).";
            }
            if (verb == "pair")
            {
                if (!running) return "Co-working is off. /cowork on first (on both PCs), then /cowork pair.";
                string err, c = Engine.NewCode(out err);
                if (c == null) return err;
                return "Pairing code: " + c.Substring(0, 3) + " " + c.Substring(3) + " (works once, for " + CoworkEngine.CodeLifetimeSeconds / 60 +
                       " min). On your friend's PC (same network, /cowork on), type /cowork join " + c + " in Milo's Ctrl+M bar.";
            }
            if (verb == "join")
            {
                if (!running) return "Co-working is off. /cowork on first (on both PCs), then /cowork join <code>.";
                if (PocketPairing.Normalize(rest) == null) return "The code is 6 digits, e.g. /cowork join 123456.";
                if (background == null) return Join(rest);
                background(delegate { return Join(rest); });
                return null;   // the reply comes when the other Milo answered (or didn't, within 8 s)
            }
            if (verb == "friends" || verb == "list") return FriendsText();
            if (verb == "forget" || verb == "remove") return Engine.Forget(rest);
            return "Try /cowork on, /cowork pair, /cowork join <code>, /cowork friends, /cowork forget <name>, /cowork status or /cowork off.";
        }

        public string FriendsText()
        {
            var l = Engine.Friends();
            if (l.Count == 0) return "No co-working friends yet. /cowork pair on one PC, /cowork join <code> on the other.";
            var sb = new StringBuilder("Co-working friends (" + l.Count + "):");
            for (int i = 0; i < l.Count; i++) sb.Append('\n').Append(i + 1).Append(". ").Append(l[i].Name).Append(" — ").Append(l[i].Describe());
            if (!running) sb.Append("\n(Co-working is off, so nobody shows as online. /cowork on.)");
            return sb.ToString();
        }

        string Status(long nowUtc)
        {
            int total = Engine.FriendCount;
            if (!running)
                return "Co-working is off" + (lastError != null ? " (" + lastError + ")" : "") + ". /cowork on lets paired Milos on your home network see your coarse status " +
                       "(name, idle/working/focus/away, focus minutes left) as little ghost friends." + (total > 0 ? " " + total + " friend" + (total == 1 ? "" : "s") + " kept." : "");
            var l = Engine.Friends();
            int online = l.Count(f => f.Online), rejected = l.Sum(f => f.Rejected), nearby = Engine.NearbyCount;
            var sb = new StringBuilder("Co-working is on (UDP port " + Port + "). ");
            sb.Append(total == 0 ? "No friends yet (/cowork pair)." : online + " of " + total + " friend" + (total == 1 ? "" : "s") + " online (/cowork friends).");
            if (nearby > 0) sb.Append(" ").Append(nearby).Append(nearby == 1 ? " Milo" : " Milos").Append(" on this network right now.");
            if (Engine.CodeOpen) sb.Append(" A pairing code is waiting (").Append(Math.Max(1, (Engine.CodeExpiresUtc - nowUtc + 59) / 60)).Append(" min left).");
            if (S.IsPrivateAt(nowUtc)) sb.Append(" /private is on: friends see only \"private\".");
            if (rejected > 0) sb.Append(" ").Append(rejected).Append(" status message").Append(rejected == 1 ? " was" : "s were").Append(" refused (if a friend shows offline, check both PCs' clocks).");
            return sb.ToString();
        }
    }
}
