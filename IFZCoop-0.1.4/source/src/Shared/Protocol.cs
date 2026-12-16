using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace IFZCoop.Net
{
    /// <summary>Wire constants. Bump <see cref="Version"/> whenever any message layout changes.</summary>
    public static class Protocol
    {
        // v2 (mod 0.1.4): Challenge and Hello carry correlation IDs; new reject reasons.
        public const int Version = 2;
        public const int DefaultPort = 27600;
        public const int MaxFrameBytes = 1024 * 1024;          // 1 MB per frame
        public const int SaveChunkBytes = 256 * 1024;          // save transfer chunk size
        public const int MaxNameChars = 24;
        public const int MaxChatChars = 300;
        public const int MaxPlayers = 8;
        public const int HandshakeTimeoutMs = 15000;           // host: Hello must arrive within this
        public const int ClientHandshakeTimeoutMs = 20000;     // client: Welcome must arrive within this after TCP connect
        public const int ReadTimeoutMs = 30000;                // no bytes at all for 30 s => dead
        public const int KeepAliveIdleMs = 3000;               // writer sends a ping after 3 s idle
        public const int ConnectTimeoutMs = 8000;
    }

    public enum MsgType : byte
    {
        Ping = 0,          // keep-alive, handled on the network thread, never surfaces
        Challenge = 1,     // host -> client, first message
        Hello = 2,         // client -> host
        Welcome = 3,       // host -> client
        Reject = 4,        // host -> client, then close
        PlayerList = 5,    // host -> all
        Chat = 6,          // client -> host (text), host -> all (from + text)
        SaveOffer = 7,     // host -> client
        SaveChunk = 8,     // host -> client
        SaveEnd = 9,       // host -> client
        SaveResult = 10,   // client -> host
        Bye = 11,          // either way, then close
    }

    public enum RejectReason : byte
    {
        Unknown = 0,
        ProtocolMismatch = 1,
        ModVersionMismatch = 2,
        WrongPassword = 3,
        Full = 4,
        HandshakeTimeout = 5,
        BadMessage = 6,
        TooManyAttempts = 7,   // too many wrong passwords from this address recently
        Busy = 8,              // too many pending connections / connection rate limit
    }

    /// <summary>Resource limits. Static and settable so tests can tighten them.</summary>
    public static class NetLimits
    {
        public static long MaxOutgoingQueuedBytes = 8L * 1024 * 1024;   // per connection; above this the peer is dropped as too slow
        public static long MaxIncomingPendingBytes = 4L * 1024 * 1024;  // per connection; above this the reader pauses (TCP backpressure)
        public static int MaxPendingHandshakes = 16;                    // host: connections not yet joined
        public static int MaxConnectsPerIpPerWindow = 10;               // host: new TCP connections per remote IP…
        public static int ConnectWindowMs = 10000;                      // …per this window
        public static int MaxAuthFailuresPerIp = 5;                     // host: wrong passwords per IP…
        public static int AuthLockoutMs = 60000;                        // …before a lockout of this long
        public static int CloseFlushTimeoutMs = 3000;                   // CloseAfterFlush hard deadline
        public static double PollBudgetMs = 4.0;                        // main-thread time per Poll() call
    }

    /// <summary>Connection lifecycle stage names, as written to the log ("[stage] &lt;corr&gt; &lt;STAGE&gt; +&lt;ms&gt;ms …").</summary>
    public static class Stages
    {
        public const string ListenerInit = "LISTENER_INIT";
        public const string ListenerReady = "LISTENER_READY";
        public const string ListenerFailed = "LISTENER_FAILED";
        public const string TcpAccepted = "TCP_ACCEPTED";
        public const string TcpRefusedByLimit = "TCP_REFUSED_LIMIT";
        public const string TcpConnecting = "TCP_CONNECTING";
        public const string TcpConnected = "TCP_CONNECTED";
        public const string TcpFailed = "TCP_FAILED";
        public const string ChallengeSent = "CHALLENGE_SENT";
        public const string ChallengeReceived = "CHALLENGE_RECEIVED";
        public const string HelloSent = "HELLO_SENT";
        public const string HelloReceived = "HELLO_RECEIVED";
        public const string AuthOk = "AUTH_OK";
        public const string AuthFailed = "AUTH_FAILED";
        public const string WelcomeSent = "WELCOME_SENT";
        public const string WelcomeReceived = "WELCOME_RECEIVED";
        public const string LobbyJoined = "LOBBY_JOINED";
        public const string RejectSent = "REJECT_SENT";
        public const string RejectReceived = "REJECT_RECEIVED";
        public const string HandshakeTimeout = "HANDSHAKE_TIMEOUT";
        public const string Closed = "CLOSED";
        public const string Cancelled = "CANCELLED";
    }

    public sealed class PlayerInfo
    {
        public int Id;
        public string Name = "";
        public override string ToString() => $"{Name}#{Id}";
    }

    /// <summary>Bounded binary reader: every length is validated before allocation.</summary>
    public sealed class PacketReader
    {
        private readonly byte[] _buf;
        private int _pos;

        public PacketReader(byte[] buf, int start = 0) { _buf = buf; _pos = start; }

        public int Remaining => _buf.Length - _pos;

        private void Need(int n)
        {
            if (n < 0 || n > Remaining) throw new InvalidDataException("message truncated");
        }

        public byte U8() { Need(1); return _buf[_pos++]; }
        public bool Bool() => U8() != 0;
        public int I32() { Need(4); int v = BitConverter.ToInt32(_buf, _pos); _pos += 4; if (!BitConverter.IsLittleEndian) v = Swap(v); return v; }
        public long I64() { long lo = (uint)I32(); long hi = I32(); return (hi << 32) | lo; }

        public byte[] Bytes(int maxLen)
        {
            int n = I32();
            if (n < 0 || n > maxLen) throw new InvalidDataException($"byte field length {n} exceeds {maxLen}");
            Need(n);
            var b = new byte[n];
            Buffer.BlockCopy(_buf, _pos, b, 0, n);
            _pos += n;
            return b;
        }

        public string Str(int maxChars)
        {
            int n = I32();
            int maxBytes = maxChars * 4;
            if (n < 0 || n > maxBytes) throw new InvalidDataException($"string length {n} exceeds {maxBytes} bytes");
            Need(n);
            string s = Encoding.UTF8.GetString(_buf, _pos, n);
            _pos += n;
            if (s.Length > maxChars) throw new InvalidDataException($"string of {s.Length} chars exceeds {maxChars}");
            return s;
        }

        public void End()
        {
            if (Remaining != 0) throw new InvalidDataException($"{Remaining} trailing bytes");
        }

        private static int Swap(int v) => (int)((uint)v >> 24 | ((uint)v >> 8 & 0xFF00) | ((uint)v << 8 & 0xFF0000) | (uint)v << 24);
    }

    public sealed class PacketWriter
    {
        private readonly MemoryStream _ms = new MemoryStream(64);

        public PacketWriter(MsgType type) { _ms.WriteByte((byte)type); }

        public PacketWriter U8(byte v) { _ms.WriteByte(v); return this; }
        public PacketWriter Bool(bool v) => U8(v ? (byte)1 : (byte)0);
        public PacketWriter I32(int v)
        {
            _ms.WriteByte((byte)v); _ms.WriteByte((byte)(v >> 8)); _ms.WriteByte((byte)(v >> 16)); _ms.WriteByte((byte)(v >> 24));
            return this;
        }
        public PacketWriter I64(long v) { I32((int)(v & 0xFFFFFFFF)); return I32((int)(v >> 32)); }
        public PacketWriter Bytes(byte[] b, int offset, int count) { I32(count); _ms.Write(b, offset, count); return this; }
        public PacketWriter Bytes(byte[] b) => Bytes(b, 0, b.Length);
        public PacketWriter Str(string s)
        {
            var b = Encoding.UTF8.GetBytes(s ?? "");
            return Bytes(b);
        }
        public byte[] ToArray() => _ms.ToArray();
    }

    /// <summary>Text clean-up shared by host and client. Removes control characters and the
    /// angle brackets that Unity rich text would interpret, trims, and caps the length.</summary>
    public static class TextRules
    {
        public static string Clean(string s, int maxChars)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(Math.Min(s.Length, maxChars));
            foreach (char c in s)
            {
                if (char.IsControl(c) || c == '<' || c == '>') continue;
                sb.Append(c);
            }
            string r = sb.ToString().Trim();
            if (r.Length > maxChars)
            {
                int len = maxChars;
                if (char.IsHighSurrogate(r[len - 1])) len--;
                r = r.Substring(0, len).TrimEnd();
            }
            return r;
        }
    }

    public static class Hex
    {
        public static string Of(byte[] b)
        {
            var sb = new StringBuilder(b.Length * 2);
            foreach (var x in b) sb.Append(x.ToString("x2"));
            return sb.ToString();
        }

        /// <summary>Constant-time equality, so password proofs can't be guessed byte by byte from timing.</summary>
        public static bool FixedTimeEquals(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }
    }

    /// <summary>Message builders, so every layout lives in one place.</summary>
    public static class Msg
    {
        // Protocol version is always the first field after the type byte, in every version, so a peer
        // can read it before anything else and report a clean mismatch.
        public static byte[] Challenge(byte[] nonce, string hostName, bool needsPassword, string hostCorr) =>
            new PacketWriter(MsgType.Challenge).I32(Protocol.Version).Bytes(nonce).Str(hostName).Bool(needsPassword).Str(hostCorr).ToArray();

        public static byte[] Hello(string modVersion, string name, byte[] proof, string clientCorr) =>
            new PacketWriter(MsgType.Hello).I32(Protocol.Version).Str(modVersion).Str(name).Bytes(proof).Str(clientCorr).ToArray();

        public static byte[] Welcome(int yourId) => new PacketWriter(MsgType.Welcome).I32(yourId).ToArray();

        public static byte[] Reject(RejectReason reason, string text) =>
            new PacketWriter(MsgType.Reject).U8((byte)reason).Str(text).ToArray();

        public static byte[] PlayerList(IList<PlayerInfo> players)
        {
            var w = new PacketWriter(MsgType.PlayerList).I32(players.Count);
            foreach (var p in players) w.I32(p.Id).Str(p.Name);
            return w.ToArray();
        }

        public static byte[] ChatToHost(string text) => new PacketWriter(MsgType.Chat).I32(0).Str("").Str(text).ToArray();
        public static byte[] ChatFromHost(int fromId, string fromName, string text) =>
            new PacketWriter(MsgType.Chat).I32(fromId).Str(fromName).Str(text).ToArray();

        public static byte[] SaveOffer(int transferId, string displayName, long totalBytes, byte[] sha256) =>
            new PacketWriter(MsgType.SaveOffer).I32(transferId).Str(displayName).I64(totalBytes).Bytes(sha256).ToArray();

        public static byte[] SaveChunk(int transferId, long offset, byte[] data, int count) =>
            new PacketWriter(MsgType.SaveChunk).I32(transferId).I64(offset).Bytes(data, 0, count).ToArray();

        public static byte[] SaveEnd(int transferId) => new PacketWriter(MsgType.SaveEnd).I32(transferId).ToArray();

        public static byte[] SaveResult(int transferId, bool ok, string message) =>
            new PacketWriter(MsgType.SaveResult).I32(transferId).Bool(ok).Str(message).ToArray();

        public static byte[] Bye(string reason) => new PacketWriter(MsgType.Bye).Str(reason).ToArray();

        public static readonly byte[] Ping = { (byte)MsgType.Ping };
    }
}
