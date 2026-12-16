using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;

namespace IFZCoop.Net
{
    /// <summary>Network probes used by the connection trace and the connection test. No game references.</summary>
    public static class NetDiag
    {
        public enum TcpOutcome { Connected, Refused, Timeout, Unreachable, Error }

        public struct TcpResult
        {
            public TcpOutcome Outcome;
            public long Ms;
            public string Detail;
            public override string ToString() => $"{Outcome} after {Ms} ms{(string.IsNullOrEmpty(Detail) ? "" : " (" + Detail + ")")}";
        }

        /// <summary>
        /// Which local address Windows would use to reach <paramref name="target"/>. Uses a UDP "connect",
        /// which only consults the routing table and sends nothing. Null if there's no route at all.
        /// </summary>
        public static IPAddress RouteFrom(IPAddress target, int port)
        {
            try
            {
                using (var s = new Socket(target.AddressFamily, SocketType.Dgram, ProtocolType.Udp))
                {
                    s.Connect(new IPEndPoint(target, port));
                    return (s.LocalEndPoint as IPEndPoint)?.Address;
                }
            }
            catch { return null; }
        }

        public static IPAddress[] Resolve(string host, out string error)
        {
            error = null;
            try
            {
                if (IPAddress.TryParse(host, out var ip)) return new[] { ip };
                var all = Dns.GetHostAddresses(host);
                // IPv4 first: Hamachi/LAN addresses are IPv4 and the host listens on IPv4.
                return all.OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).ToArray();
            }
            catch (Exception ex) { error = ex.Message; return new IPAddress[0]; }
        }

        /// <summary>One TCP connection attempt with a hard timeout. Closes the socket afterwards.</summary>
        public static TcpResult ProbeTcp(IPAddress addr, int port, int timeoutMs)
        {
            var sw = Stopwatch.StartNew();
            var tcp = new TcpClient(addr.AddressFamily);
            try
            {
                var ar = tcp.BeginConnect(addr, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs))
                    return new TcpResult { Outcome = TcpOutcome.Timeout, Ms = sw.ElapsedMilliseconds, Detail = "no reply at all — packets are being dropped" };
                tcp.EndConnect(ar);
                return new TcpResult { Outcome = TcpOutcome.Connected, Ms = sw.ElapsedMilliseconds };
            }
            catch (SocketException se)
            {
                var o = se.SocketErrorCode == SocketError.ConnectionRefused ? TcpOutcome.Refused
                      : se.SocketErrorCode == SocketError.TimedOut ? TcpOutcome.Timeout
                      : (se.SocketErrorCode == SocketError.HostUnreachable || se.SocketErrorCode == SocketError.NetworkUnreachable) ? TcpOutcome.Unreachable
                      : TcpOutcome.Error;
                return new TcpResult { Outcome = o, Ms = sw.ElapsedMilliseconds, Detail = $"{se.SocketErrorCode}, code {se.ErrorCode}" };
            }
            catch (Exception ex)
            {
                return new TcpResult { Outcome = TcpOutcome.Error, Ms = sw.ElapsedMilliseconds, Detail = ex.GetType().Name + ": " + ex.Message };
            }
            finally { try { tcp.Close(); } catch { } }
        }

        public struct CoopProbe
        {
            public TcpResult Tcp;
            public bool ChallengeReceived;
            public int Protocol;
            public string HostName;
            public long ChallengeMs;
            public string Detail;
            public override string ToString()
            {
                if (Tcp.Outcome != TcpOutcome.Connected) return "TCP " + Tcp;
                if (ChallengeReceived) return $"TCP connected in {Tcp.Ms} ms, co-op server answered in {ChallengeMs} ms (host '{HostName}', protocol {Protocol})";
                return $"TCP connected in {Tcp.Ms} ms, but NO co-op answer: {Detail}";
            }
        }

        /// <summary>
        /// Connect, then wait for the host's Challenge frame. Separates "the network works" (TCP) from "the co-op host
        /// answers" (application). Sends nothing, so the host just logs a connection that closed before joining.
        /// </summary>
        public static CoopProbe ProbeCoop(IPAddress addr, int port, int connectTimeoutMs, int challengeTimeoutMs)
        {
            var result = new CoopProbe();
            var sw = Stopwatch.StartNew();
            var tcp = new TcpClient(addr.AddressFamily);
            try
            {
                var ar = tcp.BeginConnect(addr, port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(connectTimeoutMs))
                {
                    result.Tcp = new TcpResult { Outcome = TcpOutcome.Timeout, Ms = sw.ElapsedMilliseconds, Detail = "no reply at all — packets are being dropped somewhere" };
                    return result;
                }
                tcp.EndConnect(ar);
                result.Tcp = new TcpResult { Outcome = TcpOutcome.Connected, Ms = sw.ElapsedMilliseconds };
                var stream = tcp.GetStream();
                stream.ReadTimeout = challengeTimeoutMs;
                long t0 = sw.ElapsedMilliseconds;
                var header = new byte[4];
                if (!ReadExactly(stream, header, 4)) { result.Detail = "the other side closed the connection without a word (another program on this port, or the host refused us)"; return result; }
                int len = header[0] | header[1] << 8 | header[2] << 16 | header[3] << 24;
                if (len <= 0 || len > 4096) { result.Detail = $"got data that isn't IFZ Co-op (frame length {len}) — another program uses this port"; return result; }
                var payload = new byte[len];
                if (!ReadExactly(stream, payload, len)) { result.Detail = "connection closed mid-message"; return result; }
                if (payload[0] == (byte)MsgType.Reject)
                {
                    var rr = new PacketReader(payload, 1); var reason = (RejectReason)rr.U8(); string text = rr.Str(400);
                    result.Detail = $"the host refused straight away: {reason} ({text})"; return result;
                }
                if (payload[0] != (byte)MsgType.Challenge) { result.Detail = $"unexpected first message type {payload[0]} — not an IFZ Co-op host?"; return result; }
                var r = new PacketReader(payload, 1);
                result.Protocol = r.I32();
                result.ChallengeReceived = true;
                result.ChallengeMs = sw.ElapsedMilliseconds - t0;
                try { r.Bytes(64); result.HostName = TextRules.Clean(r.Str(48), 24); } catch { result.HostName = "?"; }
                return result;
            }
            catch (SocketException se) when (result.Tcp.Outcome != TcpOutcome.Connected)
            {
                var o = se.SocketErrorCode == SocketError.ConnectionRefused ? TcpOutcome.Refused
                      : se.SocketErrorCode == SocketError.TimedOut ? TcpOutcome.Timeout
                      : (se.SocketErrorCode == SocketError.HostUnreachable || se.SocketErrorCode == SocketError.NetworkUnreachable) ? TcpOutcome.Unreachable
                      : TcpOutcome.Error;
                result.Tcp = new TcpResult { Outcome = o, Ms = sw.ElapsedMilliseconds, Detail = $"{se.SocketErrorCode}, code {se.ErrorCode}" };
                return result;
            }
            catch (Exception ex)
            {
                if (result.Tcp.Outcome == TcpOutcome.Connected)
                {
                    bool timeout = ex is IOException io && io.InnerException is SocketException s2 && s2.SocketErrorCode == SocketError.TimedOut;
                    result.Detail = timeout ? $"connected, but no co-op Challenge within {challengeTimeoutMs / 1000} s (host's game frozen or loading, or another program on this port)" : Connection.Describe(ex);
                }
                else result.Tcp = new TcpResult { Outcome = TcpOutcome.Error, Ms = sw.ElapsedMilliseconds, Detail = Connection.Describe(ex) };
                return result;
            }
            finally { try { tcp.Close(); } catch { } }
        }

        private static bool ReadExactly(Stream s, byte[] buf, int count)
        {
            int got = 0;
            while (got < count) { int n = s.Read(buf, got, count - got); if (n <= 0) return false; got += n; }
            return true;
        }

        public static bool IsHamachi(IPAddress a) => a != null && a.AddressFamily == AddressFamily.InterNetwork && a.GetAddressBytes()[0] == 25;

        /// <summary>Plain-language verdict for a joiner's test. Doesn't assume every timeout is a firewall.</summary>
        public static string Verdict(bool targetIsSelf, IPAddress target, IPAddress routeFrom, bool? pingOk, CoopProbe probe, int port)
        {
            var tcp = probe.Tcp;
            if (targetIsSelf)
                return "That address is YOUR OWN PC. Enter your friend's address (shown on their HOST GAME tab).";
            if (routeFrom == null)
                return "Your PC has no network route to that address. If it's a Hamachi address (25.x.x.x), Hamachi isn't connected on your PC.";
            if (IsHamachi(target) && !IsHamachi(routeFrom))
                return $"Your PC would send traffic for {target} through {routeFrom}, not through Hamachi. Restart Hamachi and check its adapter is enabled in Windows network settings.";
            switch (tcp.Outcome)
            {
                case TcpOutcome.Connected:
                    if (probe.ChallengeReceived && probe.Protocol != Protocol.Version)
                        return $"NETWORK OK, VERSION MISMATCH: the host runs co-op protocol {probe.Protocol}, you run {Protocol.Version}. Install the same IFZ Co-op version on both PCs.";
                    if (probe.ChallengeReceived)
                        return $"SUCCESS: the network works and the co-op host '{probe.HostName}' answered. If joining still fails, it's an application-level problem: send both IFZCoop.log files.";
                    return $"NETWORK OK, APPLICATION PROBLEM: TCP reached port {port}, but {probe.Detail}. This is not a firewall problem.";
                case TcpOutcome.Refused:
                    return $"The host's PC answered, but nothing is listening on port {port}. The host must press HOST in the co-op window first, and both must use the same port.";
                case TcpOutcome.Unreachable:
                    return "Windows reports the address as unreachable. Check Hamachi is online on BOTH PCs (green dot) and you're in the same Hamachi network.";
                case TcpOutcome.Timeout:
                    if (pingOk == true)
                        return $"The host's PC answers ping, but port {port} gets no reply. Either the host isn't hosting right now, or something on the host's PC drops connections to that port (Windows Firewall rules or network-filtering software). Ask the host to run the connection test on their PC.";
                    return "No reply at all (no ping, no port). Check in this order: (1) the host is hosting right now and the address is theirs; (2) the host shows online/green in Hamachi on your PC; (3) something on the host's PC drops incoming traffic (firewall rules or network-filtering software). The host's own connection test checks (3).";
                default:
                    return "Unexpected network error: " + tcp.Detail;
            }
        }
    }
}
