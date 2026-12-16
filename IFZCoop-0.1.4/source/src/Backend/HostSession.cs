using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace IFZCoop.Net
{
    public struct HostStats
    {
        public int Joined, PendingHandshakes, OpenConnections;
        public long IncomingPendingBytes, OutgoingQueuedBytes;
        public override string ToString() => $"joined={Joined} pending={PendingHandshakes} open={OpenConnections} inPending={IncomingPendingBytes} outQueued={OutgoingQueuedBytes}";
    }

    /// <summary>
    /// The host. Threads:
    /// - accept thread: accepts TCP, applies connection limits, and sends the Challenge immediately, so the start of the
    ///   handshake never waits for the game's main thread;
    /// - per-connection reader/writer threads (<see cref="Connection"/>);
    /// - a worker task that packs the shared save.
    /// Everything that changes session state (verifying Hello, the player list, chat, save transfers) happens in
    /// <see cref="Poll"/> on the caller's (game main) thread, within a time budget.
    /// </summary>
    public sealed class HostSession : IDisposable
    {
        public const int HostPlayerId = 1;
        private const long MaxQueuedBytesPerTransfer = 2 * 1024 * 1024; // pace save chunks well below the drop limit

        private sealed class Peer
        {
            public Connection Conn;
            public bool Joined;
            public byte[] Nonce;
            public long AcceptedAtMs;
            public PlayerInfo Player;
            public Transfer Transfer;
            public string ClientCorr = "";
            public bool PendingCounted = true;
        }

        private sealed class Transfer
        {
            public int Id;
            public FileStream Stream;
            public long Offset;
            public long Total;
            public bool EndSent;
        }

        private sealed class AcceptInfo { public byte[] Nonce; }

        private readonly ConcurrentQueue<NetEvent> _events = new ConcurrentQueue<NetEvent>();
        private readonly List<Peer> _peers = new List<Peer>();
        private readonly int _port;
        private readonly string _password;
        private readonly string _modVersion;
        private readonly int _maxPlayers;
        private readonly string _workDir;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private TcpListener _listener;
        private Thread _acceptThread;
        private volatile bool _stopping;
        private int _pendingHandshakes;                               // touched by accept thread + main thread
        private readonly Dictionary<string, Queue<long>> _connectTimes = new Dictionary<string, Queue<long>>(); // accept thread only
        private readonly Dictionary<string, Queue<long>> _authFailures = new Dictionary<string, Queue<long>>(); // main thread only
        private int _nextPlayerId = HostPlayerId + 1;
        private int _nextTransferId = 1;

        // shared save
        private string _packPath;
        private byte[] _packHash;
        private long _packSize;
        private string _packName;
        private Task<(string path, byte[] hash, long size, string name, string error)> _packing;

        public PlayerInfo Self { get; }
        public int Port => _port;
        public bool HasSharedSave => _packPath != null;
        public string SharedSaveName => _packName;
        public bool IsPacking => _packing != null;
        public bool IsListening { get; private set; }

        public event Action<PlayerInfo, string> ChatReceived;
        public event Action PlayersChanged;
        public event Action<string> Notice;
        public event Action<PlayerInfo, long, long> SaveProgress;
        public event Action<PlayerInfo, bool, string> SaveResult;

        public HostSession(int port, string hostName, string password, string modVersion, int maxPlayers, string workDir)
        {
            _port = port;
            _password = password ?? "";
            _modVersion = modVersion;
            _maxPlayers = Math.Max(2, Math.Min(Protocol.MaxPlayers, maxPlayers));
            _workDir = workDir;
            Self = new PlayerInfo { Id = HostPlayerId, Name = Clean(hostName, "Host") };
        }

        public void Start()
        {
            Log.Stage("HOST", Stages.ListenerInit, 0, $"binding 0.0.0.0:{_port} (all IPv4 adapters), password {(_password.Length > 0 ? "set" : "none")}, max players {_maxPlayers}, mod {_modVersion}, protocol {Protocol.Version}");
            try
            {
                _listener = new TcpListener(IPAddress.Any, _port);
                _listener.Start(NetLimits.MaxPendingHandshakes * 2);
            }
            catch (Exception ex)
            {
                Log.Stage("HOST", Stages.ListenerFailed, _clock.ElapsedMilliseconds, Connection.Describe(ex));
                try { _listener?.Stop(); } catch { }
                throw;
            }
            IsListening = true;
            _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "IFZCoop-accept" };
            _acceptThread.Start();
            Log.Stage("HOST", Stages.ListenerReady, _clock.ElapsedMilliseconds, $"listening on {_listener.LocalEndpoint}");
        }

        public IList<PlayerInfo> Players
        {
            get
            {
                var list = new List<PlayerInfo> { Self };
                list.AddRange(_peers.Where(p => p.Joined).Select(p => p.Player));
                return list;
            }
        }

        public HostStats GetStats()
        {
            var s = new HostStats { PendingHandshakes = Volatile.Read(ref _pendingHandshakes) };
            foreach (var p in _peers)
            {
                if (p.Joined) s.Joined++;
                if (!p.Conn.IsClosed) s.OpenConnections++;
                s.IncomingPendingBytes += p.Conn.PendingInBytes;
                s.OutgoingQueuedBytes += p.Conn.QueuedBytes;
            }
            return s;
        }

        // ------------------------------------------------------------------ accept thread

        private void AcceptLoop()
        {
            while (!_stopping)
            {
                TcpClient tcp;
                try { tcp = _listener.AcceptTcpClient(); }
                catch (Exception ex)
                {
                    if (!_stopping) Log.Error("[host] accept failed, listener stopped: " + Connection.Describe(ex));
                    return;
                }
                if (_stopping) { try { tcp.Close(); } catch { } return; }
                try { OnAccepted(tcp); }
                catch (Exception ex)
                {
                    Log.Warn("[host] dropping incoming connection: " + Connection.Describe(ex));
                    try { tcp.Close(); } catch { }
                }
            }
        }

        private void OnAccepted(TcpClient tcp)
        {
            var conn = new Connection(tcp, _events, "H" + Interlocked.Increment(ref _hostCorrCounter));
            string ip = conn.Remote.Contains(":") ? conn.Remote.Substring(0, conn.Remote.LastIndexOf(':')) : conn.Remote;
            Log.Stage(conn.Corr, Stages.TcpAccepted, 0, $"from {conn.Remote} to {conn.Local}");

            string limit = CheckConnectLimits(ip);
            if (limit != null)
            {
                Log.Stage(conn.Corr, Stages.TcpRefusedByLimit, conn.Age.ElapsedMilliseconds, limit);
                conn.Send(Msg.Reject(RejectReason.Busy, limit));
                conn.Start();
                conn.CloseAfterFlush("refused: " + limit);
                return; // never reaches the main thread; Closed event is ignored (no Peer tag)
            }

            Interlocked.Increment(ref _pendingHandshakes);
            var nonce = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(nonce);
            conn.Sent = OnSent;
            conn.Send(Msg.Challenge(nonce, Self.Name, _password.Length > 0, conn.Corr));
            // Accepted must be queued before Start(), so the main thread sees it before any message.
            _events.Enqueue(new NetEvent { Kind = NetEventKind.Accepted, Conn = conn, Data = new AcceptInfo { Nonce = nonce } });
            conn.Start();
        }

        private static int _hostCorrCounter;

        private string CheckConnectLimits(string ip)
        {
            if (Volatile.Read(ref _pendingHandshakes) >= NetLimits.MaxPendingHandshakes)
                return $"too many connections are still joining ({NetLimits.MaxPendingHandshakes}); try again in a moment";
            long now = _clock.ElapsedMilliseconds;
            if (!_connectTimes.TryGetValue(ip, out var q)) _connectTimes[ip] = q = new Queue<long>();
            while (q.Count > 0 && now - q.Peek() > NetLimits.ConnectWindowMs) q.Dequeue();
            if (q.Count >= NetLimits.MaxConnectsPerIpPerWindow)
                return $"too many connection attempts from {ip}; wait {NetLimits.ConnectWindowMs / 1000} s";
            q.Enqueue(now);
            if (_connectTimes.Count > 1000) _connectTimes.Clear(); // bound memory under a flood of addresses
            return null;
        }

        private void OnSent(Connection c, MsgType type)
        {
            switch (type)
            {
                case MsgType.Challenge: Log.Stage(c.Corr, Stages.ChallengeSent, c.Age.ElapsedMilliseconds, $"to {c.Remote}"); break;
                case MsgType.Welcome: Log.Stage(c.Corr, Stages.WelcomeSent, c.Age.ElapsedMilliseconds); break;
                case MsgType.Reject: Log.Stage(c.Corr, Stages.RejectSent, c.Age.ElapsedMilliseconds); break;
            }
        }

        // ------------------------------------------------------------------ main thread

        /// <summary>Pick the save folder every joining player receives. Packs it on a worker task.</summary>
        public void ShareSave(string saveFolder, string displayName)
        {
            if (_stopping) return;
            if (_packing != null) { Say("Still preparing the previous save — try again in a moment."); return; }
            Directory.CreateDirectory(_workDir);
            string packPath = Path.Combine(_workDir, "host-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".pack");
            Say($"Preparing save '{displayName}'…");
            var task = Task.Run(() =>
            {
                try
                {
                    var hash = SavePack.Pack(saveFolder, packPath, out long size);
                    return (packPath, hash, size, displayName, (string)null);
                }
                catch (Exception ex)
                {
                    TryDelete(packPath);
                    return ((string)null, (byte[])null, 0L, displayName, ex.Message);
                }
            });
            // If the host stops while packing, nobody will collect the result: delete the file when it lands.
            task.ContinueWith(t => { if (_stopping && t.Result.Item1 != null) TryDelete(t.Result.Item1); }, TaskScheduler.Default);
            _packing = task;
        }

        public void SendChat(string text)
        {
            text = TextRules.Clean(text, Protocol.MaxChatChars);
            if (text.Length == 0 || _stopping) return;
            Broadcast(Msg.ChatFromHost(Self.Id, Self.Name, text));
            Raise(() => ChatReceived?.Invoke(Self, text));
        }

        public void Kick(int playerId, string reason = "kicked by host")
        {
            var p = _peers.FirstOrDefault(x => x.Joined && x.Player.Id == playerId);
            if (p == null) return;
            p.Conn.Send(Msg.Bye(reason));
            p.Conn.CloseAfterFlush(reason);
        }

        /// <summary>Process network events. Spends at most ~<see cref="NetLimits.PollBudgetMs"/> per call; the rest waits for the next frame.</summary>
        public void Poll(long nowMs)
        {
            if (_stopping) return;
            var budget = Stopwatch.StartNew();
            CompletePacking();
            while (budget.Elapsed.TotalMilliseconds < NetLimits.PollBudgetMs && _events.TryDequeue(out var ev))
            {
                try { Handle(ev, nowMs); }
                catch (Exception ex) { Log.Error("[host] event handling failed: " + ex); }
                finally { if (ev.Kind == NetEventKind.Message) ev.Conn.MarkConsumed(ev.Payload.Length); }
            }
            foreach (var p in _peers.ToList())
            {
                if (!p.Joined && nowMs - p.AcceptedAtMs > Protocol.HandshakeTimeoutMs)
                    Reject(p, RejectReason.HandshakeTimeout, "no Hello within 15 s");
                else if (p.Joined && p.Transfer != null && budget.Elapsed.TotalMilliseconds < NetLimits.PollBudgetMs * 2)
                    PumpTransfer(p);
            }
        }

        private void CompletePacking()
        {
            if (_packing == null || !_packing.IsCompleted) return;
            var r = _packing.Result;
            _packing = null;
            if (r.error != null) { Say("Couldn't prepare the save: " + r.error); return; }
            string old = _packPath;
            _packPath = r.path; _packHash = r.hash; _packSize = r.size; _packName = r.name;
            Say($"Sharing save '{r.name}' ({r.size / (1024 * 1024.0):F1} MB). Players get it when they join.");
            foreach (var p in _peers.Where(x => x.Joined)) StartTransfer(p);
            if (old != null) TryDelete(old);
        }

        private void Handle(NetEvent ev, long nowMs)
        {
            switch (ev.Kind)
            {
                case NetEventKind.Accepted:
                {
                    var p = new Peer { Conn = ev.Conn, AcceptedAtMs = nowMs, Nonce = ((AcceptInfo)ev.Data).Nonce };
                    ev.Conn.Tag = p;
                    _peers.Add(p);
                    break;
                }
                case NetEventKind.Closed:
                {
                    if (!(ev.Conn.Tag is Peer p)) return;
                    ReleasePending(p);
                    _peers.Remove(p);
                    EndTransfer(p);
                    Log.Stage(p.Conn.Corr, Stages.Closed, p.Conn.Age.ElapsedMilliseconds, $"{p.Conn.Remote}: {ev.Reason}");
                    if (p.Joined)
                    {
                        Say($"{p.Player.Name} left ({ev.Reason}).");
                        BroadcastPlayerList();
                    }
                    break;
                }
                case NetEventKind.Message:
                {
                    if (!(ev.Conn.Tag is Peer p) || ev.Conn.IsClosed) return;
                    try { HandleMessage(p, ev.Payload); }
                    catch (InvalidDataException ex)
                    {
                        Log.Warn($"[host] {p.Conn.Corr} bad message from {ev.Conn.Remote}: {ex.Message}");
                        if (p.Joined) { p.Conn.Send(Msg.Bye("bad message: " + ex.Message)); p.Conn.CloseAfterFlush("bad message"); }
                        else Reject(p, RejectReason.BadMessage, ex.Message);
                    }
                    break;
                }
            }
        }

        private void HandleMessage(Peer p, byte[] payload)
        {
            var type = (MsgType)payload[0];
            var r = new PacketReader(payload, 1);
            if (!p.Joined)
            {
                if (type != MsgType.Hello) throw new InvalidDataException($"expected Hello, got {type}");
                int protocol = r.I32();
                if (protocol != Protocol.Version)
                {
                    Log.Stage(p.Conn.Corr, Stages.HelloReceived, p.Conn.Age.ElapsedMilliseconds, $"protocol {protocol} (host {Protocol.Version})");
                    Reject(p, RejectReason.ProtocolMismatch, $"host uses co-op protocol {Protocol.Version}, you use {protocol}: install the same IFZ Co-op version");
                    return;
                }
                string modVersion = r.Str(32);
                string name = r.Str(Protocol.MaxNameChars * 2);
                byte[] proof = r.Bytes(64);
                p.ClientCorr = TextRules.Clean(r.Str(32), 16);
                r.End();
                string ip = IpOf(p.Conn.Remote);
                Log.Stage(p.Conn.Corr, Stages.HelloReceived, p.Conn.Age.ElapsedMilliseconds, $"client attempt {p.ClientCorr}, mod {modVersion}, name '{TextRules.Clean(name, Protocol.MaxNameChars)}'");

                if (modVersion != _modVersion) { AuthFail(p, RejectReason.ModVersionMismatch, $"host has IFZ Co-op {_modVersion}, you have {modVersion}", false); return; }
                if (IsLockedOut(ip)) { AuthFail(p, RejectReason.TooManyAttempts, $"too many wrong passwords from {ip}; wait {NetLimits.AuthLockoutMs / 1000} s", false); return; }
                if (!Hex.FixedTimeEquals(proof, Auth.Proof(_password, p.Nonce))) { AuthFail(p, RejectReason.WrongPassword, "wrong password", true); return; }
                if (_peers.Count(x => x.Joined) + 1 >= _maxPlayers) { AuthFail(p, RejectReason.Full, $"server is full ({_maxPlayers} players)", false); return; }

                Log.Stage(p.Conn.Corr, Stages.AuthOk, p.Conn.Age.ElapsedMilliseconds);
                p.Joined = true;
                ReleasePending(p);
                p.Player = new PlayerInfo { Id = _nextPlayerId++, Name = Clean(name, "Player") };
                p.Conn.Send(Msg.Welcome(p.Player.Id));
                BroadcastPlayerList();
                Log.Stage(p.Conn.Corr, Stages.LobbyJoined, p.Conn.Age.ElapsedMilliseconds, $"player #{p.Player.Id} '{p.Player.Name}' from {p.Conn.Remote}");
                Say($"{p.Player.Name} joined from {p.Conn.Remote}.");
                if (_packPath != null) StartTransfer(p);
                else p.Conn.Send(Msg.ChatFromHost(0, "", "The host hasn't picked a save to share yet."));
                return;
            }

            switch (type)
            {
                case MsgType.Chat:
                {
                    r.I32(); r.Str(Protocol.MaxNameChars * 2);
                    string text = TextRules.Clean(r.Str(Protocol.MaxChatChars * 2), Protocol.MaxChatChars);
                    r.End();
                    if (text.Length == 0) return;
                    Broadcast(Msg.ChatFromHost(p.Player.Id, p.Player.Name, text));
                    Raise(() => ChatReceived?.Invoke(p.Player, text));
                    break;
                }
                case MsgType.SaveResult:
                {
                    r.I32(); bool ok = r.Bool(); string msg = TextRules.Clean(r.Str(400), 200); r.End();
                    Say(ok ? $"{p.Player.Name} received the save." : $"{p.Player.Name} couldn't use the save: {msg}");
                    Raise(() => SaveResult?.Invoke(p.Player, ok, msg));
                    break;
                }
                case MsgType.Bye:
                    p.Conn.Close("left: " + TextRules.Clean(r.Str(400), 200));
                    break;
                default:
                    throw new InvalidDataException($"unexpected {type} from a client");
            }
        }

        private void AuthFail(Peer p, RejectReason reason, string text, bool countsAsWrongPassword)
        {
            Log.Stage(p.Conn.Corr, Stages.AuthFailed, p.Conn.Age.ElapsedMilliseconds, $"{reason}: {text}");
            if (countsAsWrongPassword) RecordAuthFailure(IpOf(p.Conn.Remote));
            Reject(p, reason, text);
        }

        private bool IsLockedOut(string ip)
        {
            if (!_authFailures.TryGetValue(ip, out var q)) return false;
            long now = _clock.ElapsedMilliseconds;
            while (q.Count > 0 && now - q.Peek() > NetLimits.AuthLockoutMs) q.Dequeue();
            return q.Count >= NetLimits.MaxAuthFailuresPerIp;
        }

        private void RecordAuthFailure(string ip)
        {
            if (!_authFailures.TryGetValue(ip, out var q)) _authFailures[ip] = q = new Queue<long>();
            q.Enqueue(_clock.ElapsedMilliseconds);
            if (_authFailures.Count > 1000) _authFailures.Clear();
        }

        private static string IpOf(string endpoint) => endpoint.Contains(":") ? endpoint.Substring(0, endpoint.LastIndexOf(':')) : endpoint;

        private void ReleasePending(Peer p)
        {
            if (!p.PendingCounted) return;
            p.PendingCounted = false;
            Interlocked.Decrement(ref _pendingHandshakes);
        }

        private void StartTransfer(Peer p)
        {
            EndTransfer(p);
            if (_packPath == null) return;
            try
            {
                var t = new Transfer
                {
                    Id = _nextTransferId++,
                    Stream = new FileStream(_packPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete),
                    Total = _packSize,
                };
                p.Transfer = t;
                p.Conn.Send(Msg.SaveOffer(t.Id, _packName, t.Total, _packHash));
            }
            catch (Exception ex) { Say($"Couldn't start sending the save to {p.Player.Name}: {ex.Message}"); }
        }

        private void PumpTransfer(Peer p)
        {
            var t = p.Transfer;
            var buf = new byte[Protocol.SaveChunkBytes];
            while (t.Offset < t.Total && p.Conn.QueuedBytes < MaxQueuedBytesPerTransfer && !p.Conn.IsClosed)
            {
                int n = t.Stream.Read(buf, 0, (int)Math.Min(buf.Length, t.Total - t.Offset));
                if (n <= 0) { Say($"Save file ended early while sending to {p.Player.Name}."); EndTransfer(p); return; }
                if (!p.Conn.Send(Msg.SaveChunk(t.Id, t.Offset, buf, n))) { EndTransfer(p); return; }
                t.Offset += n;
                Raise(() => SaveProgress?.Invoke(p.Player, t.Offset, t.Total));
            }
            if (t.Offset >= t.Total && !t.EndSent)
            {
                p.Conn.Send(Msg.SaveEnd(t.Id));
                t.EndSent = true;
                EndTransfer(p);
            }
        }

        private static void EndTransfer(Peer p)
        {
            if (p.Transfer == null) return;
            try { p.Transfer.Stream.Dispose(); } catch { }
            p.Transfer = null;
        }

        private void Reject(Peer p, RejectReason reason, string text)
        {
            Log.Info($"[host] {p.Conn.Corr} rejecting {p.Conn.Remote}: {reason} ({text})");
            Say($"Refused a connection from {p.Conn.Remote}: {text}.");
            ReleasePending(p);
            p.Conn.Send(Msg.Reject(reason, text));
            p.Conn.CloseAfterFlush("rejected: " + text);
            _peers.Remove(p);
        }

        private void BroadcastPlayerList()
        {
            Broadcast(Msg.PlayerList(Players));
            Raise(() => PlayersChanged?.Invoke());
        }

        private void Broadcast(byte[] payload)
        {
            foreach (var p in _peers) if (p.Joined) p.Conn.Send(payload);
        }

        private void Say(string s) { Log.Info(s); Raise(() => Notice?.Invoke(s)); }

        private static void Raise(Action a)
        {
            try { a(); } catch (Exception ex) { Log.Error("[host] event subscriber threw: " + ex); }
        }

        private static string Clean(string name, string fallback)
        {
            var n = TextRules.Clean(name, Protocol.MaxNameChars);
            return n.Length == 0 ? fallback : n;
        }

        private static void TryDelete(string path) { try { if (path != null) File.Delete(path); } catch { } }

        /// <summary>
        /// Stop hosting: closes the listener (the accept thread exits), tells players, closes every connection within
        /// <see cref="NetLimits.CloseFlushTimeoutMs"/>, closes connections accepted but not yet seen by Poll, and deletes
        /// the shared pack (now, or when an in-flight packing task finishes).
        /// </summary>
        public void Dispose()
        {
            if (_stopping) return;
            _stopping = true;
            IsListening = false;
            try { _listener?.Stop(); } catch { }
            try { _acceptThread?.Join(2000); } catch { }
            foreach (var p in _peers.ToList())
            {
                EndTransfer(p);
                p.Conn.Send(Msg.Bye("host stopped"));
                p.Conn.CloseAfterFlush("host stopped");
            }
            _peers.Clear();
            while (_events.TryDequeue(out var ev))
                if (ev.Kind == NetEventKind.Accepted) { ev.Conn.Send(Msg.Bye("host stopped")); ev.Conn.CloseAfterFlush("host stopped"); }
            Volatile.Write(ref _pendingHandshakes, 0);
            TryDelete(_packPath);
            _packPath = null;
            Log.Stage("HOST", Stages.Closed, _clock.ElapsedMilliseconds, "host stopped");
        }
    }

    public static class Auth
    {
        /// <summary>
        /// Password proof = HMAC-SHA256(key: UTF-8 password, data: 16-byte host nonce). The password never crosses
        /// the wire, but this is NOT encryption and does not stop offline guessing of weak passwords from a captured
        /// exchange. See docs/SECURITY.md.
        /// </summary>
        public static byte[] Proof(string password, byte[] nonce)
        {
            using (var h = new HMACSHA256(Encoding.UTF8.GetBytes(password ?? "")))
                return h.ComputeHash(nonce);
        }
    }
}
