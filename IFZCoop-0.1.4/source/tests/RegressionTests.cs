using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using IFZCoop.Net;

/// <summary>
/// v0.1.4 regression tests. All run on this machine over real loopback TCP (127.0.0.1). They do NOT prove that two
/// real PCs can connect over Hamachi/LAN — see docs/TESTING.md.
/// </summary>
static partial class T
{
    // ---------------------------------------------------------------- raw-socket helpers

    static byte[] ReadFrame(Stream s)
    {
        var h = new byte[4]; ReadAll(s, h);
        int len = BitConverter.ToInt32(h, 0);
        var p = new byte[len]; ReadAll(s, p);
        return p;
    }
    static void ReadAll(Stream s, byte[] b) { int got = 0; while (got < b.Length) { int n = s.Read(b, got, b.Length - got); if (n <= 0) throw new EndOfStreamException(); got += n; } }
    static void WriteFrame(Stream s, byte[] payload) { s.Write(BitConverter.GetBytes(payload.Length)); s.Write(payload); s.Flush(); }

    /// <summary>A hand-made client that completes the handshake and then does whatever the test wants.</summary>
    static (TcpClient tcp, NetworkStream s) RawJoin(HostSession h, int port, string name = "Raw", string password = "")
    {
        var tcp = new TcpClient("127.0.0.1", port); var s = tcp.GetStream(); s.ReadTimeout = 5000;
        byte[] ch = ReadFrame(s);
        var r = new PacketReader(ch, 1); r.I32(); byte[] nonce = r.Bytes(64);
        WriteFrame(s, Msg.Hello(Ver, name, Auth.Proof(password, nonce), "RAW"));
        Pump(() => h.Players.Any(p => p.Name == name), 3000, h);
        return (tcp, s);
    }

    static bool SocketClosedByPeer(NetworkStream s, int timeoutMs)
    {
        var sw = Stopwatch.StartNew(); var buf = new byte[65536];
        s.ReadTimeout = 200;
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            try { if (s.Read(buf, 0, buf.Length) <= 0) return true; }
            catch (IOException ex) when (ex.InnerException is SocketException se && se.SocketErrorCode == SocketError.TimedOut) { }
            catch { return true; }
        }
        return false;
    }

    static bool WaitFor(Func<bool> cond, int ms) { var sw = Stopwatch.StartNew(); while (sw.ElapsedMilliseconds < ms) { if (cond()) return true; Thread.Sleep(20); } return cond(); }

    /// <summary>Wait until no connection threads/sockets from earlier tests remain.</summary>
    static (int threads, int sockets) Settle()
    {
        WaitFor(() => Connection.LiveThreads == 0 && Connection.OpenSockets == 0, 10000);
        return (Connection.LiveThreads, Connection.OpenSockets);
    }

    static void WithLimits(Action body, Action set)
    {
        var saved = (NetLimits.MaxOutgoingQueuedBytes, NetLimits.MaxIncomingPendingBytes, NetLimits.MaxPendingHandshakes, NetLimits.MaxConnectsPerIpPerWindow, NetLimits.MaxAuthFailuresPerIp);
        try { set(); body(); }
        finally { (NetLimits.MaxOutgoingQueuedBytes, NetLimits.MaxIncomingPendingBytes, NetLimits.MaxPendingHandshakes, NetLimits.MaxConnectsPerIpPerWindow, NetLimits.MaxAuthFailuresPerIp) = saved; }
    }

    static void RunRegressionTests()
    {
        Console.WriteLine("\n===== v0.1.4 regression tests (local loopback TCP only) =====");

        Run("R1 delayed application-level handshake: host main thread stalls, client still progresses", () =>
        {
            var h = NewHost(out int port);
            var c = NewClient(port);
            var sw = Stopwatch.StartNew();
            // Host does NOT Poll for 5 s (as if the game were loading). Only the client pumps.
            Pump(() => false, 5000, null, c);
            Check("Challenge arrived without the host's main thread (sent by the accept thread)", c.LastStage == Stages.HelloSent || c.LastStage == Stages.ChallengeReceived, "last stage " + c.LastStage);
            Check("client still waiting, not failed", c.State == ClientState.Handshaking, c.State.ToString());
            bool joined = Pump(() => c.State == ClientState.Joined && c.InLobby, 5000, h, c);
            Check("join completes once the host resumes", joined, c.CloseReason);
            h.Dispose();
        });

        Run("R2 TCP connects but the application handshake fails — reported as such", () =>
        {
            // a) silent server
            var silent = new TcpListener(IPAddress.Loopback, 0); silent.Start(); int sp = ((IPEndPoint)silent.LocalEndpoint).Port;
            var held = new List<TcpClient>();
            var acceptT = new Thread(() => { try { while (true) held.Add(silent.AcceptTcpClient()); } catch { } }) { IsBackground = true }; acceptT.Start();
            var c = NewClient(sp); c.HandshakeTimeoutMs = 1500;
            Pump(() => c.State == ClientState.Closed, 6000, null, c);
            Check("silent server -> HandshakeTimeout, message says TCP works", c.Failure == ClientFailure.HandshakeTimeout && c.CloseReason.Contains("TCP works"), $"{c.Failure}: {c.CloseReason}");
            var probe = NetDiag.ProbeCoop(IPAddress.Loopback, sp, 2000, 1000);
            Check("connection test: TCP connected but no co-op answer", probe.Tcp.Outcome == NetDiag.TcpOutcome.Connected && !probe.ChallengeReceived, probe.ToString());
            silent.Stop(); foreach (var t in held) t.Close();

            // b) server that accepts and closes immediately
            var closer = new TcpListener(IPAddress.Loopback, 0); closer.Start(); int cp = ((IPEndPoint)closer.LocalEndpoint).Port;
            new Thread(() => { try { while (true) closer.AcceptTcpClient().Close(); } catch { } }) { IsBackground = true }.Start();
            var c2 = NewClient(cp);
            Pump(() => c2.State == ClientState.Closed, 5000, null, c2);
            Check("closed right after accept -> TransportClosed", c2.Failure == ClientFailure.TransportClosed, $"{c2.Failure}: {c2.CloseReason}");
            closer.Stop();

            // c) server speaking an older protocol, d) server sending junk
            foreach (var (label, frame, expect) in new[] {
                ("old protocol Challenge", new PacketWriter(MsgType.Challenge).I32(1).Bytes(new byte[16]).Str("Old").Bool(false).ToArray(), ClientFailure.ProtocolMismatch),
                ("unknown message type", new byte[] { 200, 1, 2, 3 }, ClientFailure.BadData) })
            {
                var srv = new TcpListener(IPAddress.Loopback, 0); srv.Start(); int pp = ((IPEndPoint)srv.LocalEndpoint).Port;
                new Thread(() => { try { var t = srv.AcceptTcpClient(); WriteFrame(t.GetStream(), frame); Thread.Sleep(3000); t.Close(); } catch { } }) { IsBackground = true }.Start();
                var c3 = NewClient(pp);
                Pump(() => c3.State == ClientState.Closed, 5000, null, c3);
                Check($"{label} -> {expect}", c3.Failure == expect, $"{c3.Failure}: {c3.CloseReason}");
                srv.Stop();
            }
        });

        Run("R3 cancelled connection attempts leave nothing behind", () =>
        {
            var baseline = Settle();
            var silent = new TcpListener(IPAddress.Loopback, 0); silent.Start(); int sp = ((IPEndPoint)silent.LocalEndpoint).Port;
            TcpClient serverSide = null;
            new Thread(() => { try { serverSide = silent.AcceptTcpClient(); } catch { } }) { IsBackground = true }.Start();
            var c = NewClient(sp);
            Pump(() => c.State == ClientState.Handshaking, 3000, null, c);
            c.Disconnect();
            Check("cancel during handshake -> Cancelled", c.Failure == ClientFailure.Cancelled && c.State == ClientState.Closed, c.Failure.ToString());
            WaitFor(() => serverSide != null, 2000);
            Check("the server sees the socket closed", serverSide != null && SocketClosedByPeer(serverSide.GetStream(), 4000));
            silent.Stop(); serverSide?.Close();

            var h = NewHost(out int port);
            for (int i = 0; i < 20; i++) { var q = NewClient(port, "Q" + i); if (i % 2 == 0) q.Disconnect(); else { Pump(() => false, 15, h, q); q.Disconnect(); } Pump(() => false, 10, h, q); }
            Pump(() => false, 500, h);
            Check("20 rapid connect/cancel cycles: nobody stays joined", h.Players.Count == 1, string.Join(",", h.Players));
            h.Dispose();
            bool clean = WaitFor(() => Connection.LiveThreads <= baseline.threads && Connection.OpenSockets <= baseline.sockets, 8000);
            Check("threads and sockets back to baseline", clean, $"threads {Connection.LiveThreads} (baseline {baseline.threads}), sockets {Connection.OpenSockets} (baseline {baseline.sockets})");
        });

        Run("R4 host shutdown while connections are being accepted", () =>
        {
            var baseline = Settle();
            var h = NewHost(out int port);
            var raws = new System.Collections.Concurrent.ConcurrentBag<TcpClient>();
            var threads = Enumerable.Range(0, 30).Select(i => new Thread(() => { try { raws.Add(new TcpClient("127.0.0.1", port)); } catch { } })).ToList();
            threads.ForEach(t => t.Start());
            Thread.Sleep(5);
            Exception err = null;
            try { h.Poll(Clock.ElapsedMilliseconds); h.Dispose(); } catch (Exception ex) { err = ex; }
            threads.ForEach(t => t.Join(3000));
            Check("Dispose during accepts doesn't throw", err == null, err?.Message);
            int closed = raws.Count(r => { try { return SocketClosedByPeer(r.GetStream(), 4000); } catch { return true; } });
            Check("every accepted socket is closed by the host", closed == raws.Count, $"{closed}/{raws.Count}");
            foreach (var r in raws) r.Close();
            var again = new TcpListener(IPAddress.Any, port);
            bool rebind = false; try { again.Start(); rebind = true; } catch { } finally { again.Stop(); }
            Check("the port can be hosted on again", rebind);
            Check("threads and sockets back to baseline", WaitFor(() => Connection.LiveThreads <= baseline.threads && Connection.OpenSockets <= baseline.sockets, 8000), $"threads {Connection.LiveThreads}, sockets {Connection.OpenSockets}");
        });

        Run("R5 host shutdown while the save is still being packed", () =>
        {
            string src = MakeSave("Big-pack", 80_000_000);
            string work = Path.Combine(Tmp, "work-r5");
            int port = FreePort();
            var h = new HostSession(port, "H", "", Ver, 4, work); h.Start();
            h.ShareSave(src, "big");
            Check("packing started", h.IsPacking);
            h.Dispose();
            bool clean = WaitFor(() => !Directory.Exists(work) || Directory.GetFiles(work, "*.pack").Length == 0, 30000);
            Check("no orphaned .pack file once packing finishes", clean, Directory.Exists(work) ? string.Join(",", Directory.GetFiles(work)) : "");
        });

        Run("R6 repeated host and join cycles on the same port", () =>
        {
            var baseline = Settle();
            int port = FreePort(); int ok = 0;
            for (int i = 0; i < 15; i++)
            {
                var h = new HostSession(port, "H", "pw", Ver, 4, Path.Combine(Tmp, "work-r6")); h.Start();
                var c = NewClient(port, "C" + i, "pw");
                string got = null; c.ChatReceived += (p, t) => { if (t == "ping" + i) got = t; };
                if (Pump(() => c.InLobby, 5000, h, c)) { h.SendChat("ping" + i); if (Pump(() => got != null, 3000, h, c)) ok++; }
                c.Disconnect(); Pump(() => h.Players.Count == 1, 2000, h, c);
                h.Dispose();
            }
            Check("15/15 cycles: host, join, chat, leave, stop", ok == 15, $"{ok}/15");
            Check("no leaked threads or sockets", WaitFor(() => Connection.LiveThreads <= baseline.threads && Connection.OpenSockets <= baseline.sockets, 8000), $"threads {Connection.LiveThreads}, sockets {Connection.OpenSockets}");
        });

        Run("R7 slow client: bounded memory, others unaffected, dropped if it never reads", () =>
        {
            WithLimits(() =>
            {
                string src = MakeSave("Slow-save", 40_000_000);
                var h = NewHost(out int port);
                h.ShareSave(src, "big"); Pump(() => h.HasSharedSave, 20000, h);
                var (slowTcp, slowS) = RawJoin(h, port, "Slow");
                slowTcp.ReceiveBufferSize = 8192;
                Pump(() => false, 2000, h);
                long queued = h.GetStats().OutgoingQueuedBytes;
                Check("save transfer to a non-reading client stays paced (≤ ~2.3 MB queued)", queued <= 2_400_000, $"{queued} bytes");
                var fast = NewClient(port, "Fast");
                string got = null; fast.ChatReceived += (p, t) => { if (t == "still here?") got = t; };
                Pump(() => fast.InLobby, 5000, h, fast);
                h.SendChat("still here?");
                Check("another player joins and chats normally meanwhile", Pump(() => got != null, 5000, h, fast));
                for (int i = 0; i < 20000 && h.Players.Any(p => p.Name == "Slow"); i++) { h.SendChat(new string('x', 280)); if (i % 500 == 0) Pump(() => false, 5, h, fast); }
                bool dropped = Pump(() => !h.Players.Any(p => p.Name == "Slow"), 5000, h, fast);
                Check("non-reading client dropped once its send queue hits the limit", dropped, string.Join(",", h.Players));
                Check("fast client still connected", fast.State == ClientState.Joined);
                slowTcp.Close(); h.Dispose();
            }, () => { NetLimits.MaxOutgoingQueuedBytes = 3 * 1024 * 1024; });
        });

        Run("R8 backpressure: a flooding client can't grow the host's memory while its main thread stalls", () =>
        {
            WithLimits(() =>
            {
                var h = NewHost(out int port);
                int chats = 0; h.ChatReceived += (p, t) => chats++;
                var (tcp, s) = RawJoin(h, port, "Flood");
                var chat = Msg.ChatToHost(new string('y', 280));
                long sent = 0; bool stop = false;
                var writer = new Thread(() => { try { s.WriteTimeout = 2000; while (!stop) { WriteFrame(s, chat); sent++; } } catch { } }) { IsBackground = true };
                writer.Start();
                Thread.Sleep(2500);                          // host main thread does NOT poll
                long pending = h.GetStats().IncomingPendingBytes;
                Check("received-but-unprocessed data stays bounded (≤ 256 KB + 1 frame)", pending <= 256 * 1024 + 4096, $"{pending} bytes pending, {sent} messages written by the client");
                stop = true;
                Pump(() => h.GetStats().IncomingPendingBytes == 0, 10000, h);
                Check("backlog drains once the host polls again", h.GetStats().IncomingPendingBytes == 0 && chats > 0, $"chats processed {chats}");
                tcp.Close(); h.Dispose();
            }, () => { NetLimits.MaxIncomingPendingBytes = 256 * 1024; });
        });

        Run("R9 excessive pending connections and connection floods", () =>
        {
            WithLimits(() =>
            {
                var h = NewHost(out int port);
                var silent = Enumerable.Range(0, 12).Select(_ => new TcpClient("127.0.0.1", port)).ToList();
                Pump(() => false, 500, h);
                Check("pending handshakes capped at 6", h.GetStats().PendingHandshakes <= 6, h.GetStats().ToString());
                int busy = 0;
                foreach (var t in silent)
                {
                    try { var s = t.GetStream(); s.ReadTimeout = 1000; var f = ReadFrame(s); if (f[0] == (byte)MsgType.Reject && f[1] == (byte)RejectReason.Busy) busy++; } catch { }
                }
                Check("the extra connections are refused with a clear 'Busy' reason", busy >= 6, $"{busy} refused");
                silent.ForEach(t => t.Close());
                Pump(() => h.GetStats().PendingHandshakes == 0, 3000, h);
                var c = NewClient(port, "Legit");
                Check("a real player joins once the flood is gone", Pump(() => c.InLobby, 5000, h, c), c.CloseReason);
                h.Dispose();
            }, () => { NetLimits.MaxPendingHandshakes = 6; NetLimits.MaxConnectsPerIpPerWindow = 1000; });

            WithLimits(() =>
            {
                var h = NewHost(out int port);
                var socks = Enumerable.Range(0, 8).Select(_ => new TcpClient("127.0.0.1", port)).ToList();
                int limited = 0;
                foreach (var t in socks) { try { var s = t.GetStream(); s.ReadTimeout = 1000; var f = ReadFrame(s); if (f[0] == (byte)MsgType.Reject) limited++; } catch { } }
                Check("per-address rate limit: 8 rapid connections with a limit of 5 -> 3 refused", limited == 3, $"{limited} refused");
                socks.ForEach(t => t.Close()); h.Dispose();
            }, () => { NetLimits.MaxConnectsPerIpPerWindow = 5; });
        });

        Run("R10 malformed messages are contained", () =>
        {
            var h = NewHost(out int port);
            var good = NewClient(port, "Good"); Pump(() => good.InLobby, 5000, h, good);
            var cases = new (string label, Action<NetworkStream> send, bool joinFirst)[]
            {
                ("zero-length frame", s => s.Write(new byte[4]), false),
                ("frame bigger than 1 MB", s => s.Write(BitConverter.GetBytes(Protocol.MaxFrameBytes + 1)), false),
                ("Chat before Hello", s => WriteFrame(s, Msg.ChatToHost("hi")), false),
                ("truncated Hello", s => WriteFrame(s, new PacketWriter(MsgType.Hello).I32(Protocol.Version).ToArray()), false),
                ("Hello claiming a 1 GB name", s => WriteFrame(s, new PacketWriter(MsgType.Hello).I32(Protocol.Version).Str(Ver).I32(1 << 30).ToArray()), false),
                ("unknown type after joining", s => WriteFrame(s, new byte[] { 222, 1 }), true),
                ("truncated SaveResult after joining", s => WriteFrame(s, new byte[] { (byte)MsgType.SaveResult, 1 }), true),
            };
            foreach (var (label, send, joinFirst) in cases)
            {
                TcpClient tcp; NetworkStream s;
                if (joinFirst) (tcp, s) = RawJoin(h, port, "Bad" + label.Length);
                else { tcp = new TcpClient("127.0.0.1", port); s = tcp.GetStream(); s.ReadTimeout = 3000; ReadFrame(s); }
                send(s);
                bool closed = false;
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 3000 && !closed) { h.Poll(Clock.ElapsedMilliseconds); closed = SocketClosedByPeer(s, 100); }
                Check($"{label}: that connection is closed", closed);
                tcp.Close();
            }
            Pump(() => false, 300, h, good);
            string echo = null; good.ChatReceived += (p, t) => { if (t == "after the junk") echo = t; };
            good.SendChat("after the junk");
            Check("the host and the good player keep working", Pump(() => echo != null, 3000, h, good) && h.Players.Count == 2, string.Join(",", h.Players));
            h.Dispose();
        });

        Run("R11 connection cleanup: threads, sockets and partial downloads", () =>
        {
            var baseline = Settle();
            string src = MakeSave("Cleanup-save", 30_000_000);
            var h = NewHost(out int port);
            h.ShareSave(src, "s"); Pump(() => h.HasSharedSave, 20000, h);
            string dl = Path.Combine(Tmp, "dl-cleanup");
            var cs = Enumerable.Range(0, 3).Select(i => { var c = new ClientSession("127.0.0.1", port, "P" + i, "", Ver, dl); c.Connect(); return c; }).ToList();
            long seen = 0; cs[0].SaveProgress += (n, g, t) => seen = g;
            Pump(() => cs.All(c => c.InLobby) && seen > 1_000_000, 10000, h, cs.ToArray());
            Check("3 players joined, a download is in progress", cs.All(c => c.InLobby) && seen > 0, $"seen {seen}");
            cs.ForEach(c => c.Disconnect());
            Pump(() => h.Players.Count == 1, 3000, h);
            Check("host sees all 3 leave", h.Players.Count == 1);
            Check("partial downloads deleted", !Directory.Exists(dl) || Directory.GetFiles(dl, "*.pack").Length == 0, Directory.Exists(dl) ? string.Join(",", Directory.GetFiles(dl)) : "");
            h.Dispose();
            Check("threads and sockets back to baseline", WaitFor(() => Connection.LiveThreads <= baseline.threads && Connection.OpenSockets <= baseline.sockets, 8000), $"threads {Connection.LiveThreads} (baseline {baseline.threads}), sockets {Connection.OpenSockets} (baseline {baseline.sockets})");
        });

        Run("R12 wrong-password lockout per address", () =>
        {
            WithLimits(() =>
            {
                var h = NewHost(out int port, "secret");
                for (int i = 0; i < 3; i++) { var b = NewClient(port, "B" + i, "wrong"); Pump(() => b.State == ClientState.Closed, 3000, h, b); }
                var right = NewClient(port, "Right", "secret");
                Pump(() => right.State != ClientState.Handshaking && right.State != ClientState.Connecting, 3000, h, right);
                Check("after 3 wrong passwords even the right one is refused for a while", right.Rejected == RejectReason.TooManyAttempts, $"{right.State} {right.Rejected} {right.CloseReason}");
                h.Dispose();
            }, () => { NetLimits.MaxAuthFailuresPerIp = 3; });
        });
    }
}
