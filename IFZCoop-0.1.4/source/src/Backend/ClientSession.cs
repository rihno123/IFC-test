using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace IFZCoop.Net
{
    public enum ClientState { Connecting, Handshaking, Joined, Closed }

    /// <summary>Why a client session ended — separates network problems from application-level ones.</summary>
    public enum ClientFailure
    {
        None,
        Cancelled,          // the player pressed Cancel/Leave
        Network,            // no TCP connection at all (timeout, refused, unreachable, bad address)
        TransportClosed,    // TCP connected, then the connection closed before the handshake finished
        HandshakeTimeout,   // TCP connected, but the co-op handshake didn't finish in time
        ProtocolMismatch,   // a different IFZ Co-op version
        Rejected,           // the host refused (password, full, version, rate limit…)
        BadData,            // the host sent something this version doesn't understand
        Disconnected,       // was joined, then the connection ended
    }

    /// <summary>
    /// A joining player. TCP connect runs on a worker thread (cancellable) so the game never freezes. Every lifecycle
    /// stage is logged with this attempt's correlation id ("J&lt;n&gt;"), elapsed time and endpoints. Call <see cref="Poll"/>
    /// every frame; events fire on that thread.
    /// </summary>
    public sealed class ClientSession : IDisposable
    {
        private static int _attemptCounter;

        private readonly ConcurrentQueue<NetEvent> _events = new ConcurrentQueue<NetEvent>();
        private readonly string _host;
        private readonly int _port;
        private readonly string _name;
        private readonly string _password;
        private readonly string _modVersion;
        private readonly string _downloadDir;
        private readonly Stopwatch _clock = new Stopwatch();
        private Connection _conn;
        private volatile bool _cancelled;
        private TcpClient _connecting;           // worker's in-flight socket, closed by Disconnect() to abort
        private readonly object _connectGate = new object();
        private long _tcpConnectedAtMs = -1;
        private string _lastStage = "";

        // incoming save
        private int _rxId;
        private string _rxName;
        private long _rxTotal;
        private long _rxGot;
        private byte[] _rxHash;
        private string _rxPath;
        private FileStream _rxStream;

        public readonly string Corr = "J" + Interlocked.Increment(ref _attemptCounter);
        public ClientState State { get; private set; } = ClientState.Connecting;
        public ClientFailure Failure { get; private set; } = ClientFailure.None;
        public int LocalId { get; private set; }
        public string HostName { get; private set; } = "";
        public string HostCorr { get; private set; } = "";
        public string CloseReason { get; private set; } = "";
        public RejectReason? Rejected { get; private set; }
        public bool InLobby { get; private set; }
        public List<PlayerInfo> Players { get; } = new List<PlayerInfo>();
        public string Target => $"{_host}:{_port}";
        public string LastStage => _lastStage;
        /// <summary>How long to wait for Welcome after TCP connected. Settable for tests.</summary>
        public int HandshakeTimeoutMs { get; set; } = Protocol.ClientHandshakeTimeoutMs;

        public event Action<string> Notice;
        public event Action Joined;
        public event Action<string> Disconnected;
        public event Action PlayersChanged;
        public event Action<PlayerInfo, string> ChatReceived;
        public event Action<string, long, long> SaveProgress;
        public event Action<int, string, string> SaveReady;

        public ClientSession(string host, int port, string name, string password, string modVersion, string downloadDir)
        {
            _host = (host ?? "").Trim();
            _port = port;
            _name = name;
            _password = password ?? "";
            _modVersion = modVersion;
            _downloadDir = downloadDir;
        }

        private void Stage(string stage, string detail = "")
        {
            _lastStage = stage;
            Log.Stage(Corr, stage, _clock.ElapsedMilliseconds, detail);
        }

        public void Connect()
        {
            _clock.Restart();
            Say($"Connecting to {Target}…");
            Log.Info($"[connect] {Corr} target {Target}, name '{_name}', password {(_password.Length > 0 ? "set" : "none")}, mod {_modVersion}, protocol {Protocol.Version}");
            new Thread(ConnectWorker) { IsBackground = true, Name = "IFZCoop-connect-" + Corr }.Start();
        }

        // ------------------------------------------------------------------ worker thread

        private void ConnectWorker()
        {
            try
            {
                IPAddress[] addrs = NetDiag.Resolve(_host, out string resolveError);
                if (addrs.Length == 0)
                {
                    Stage(Stages.TcpFailed, $"couldn't resolve '{_host}': {resolveError}");
                    _events.Enqueue(new NetEvent { Kind = NetEventKind.ConnectFailed, Reason = "unknown address '" + _host + "'" });
                    return;
                }
                Exception last = null;
                var deadline = DateTime.UtcNow.AddMilliseconds(Protocol.ConnectTimeoutMs);
                foreach (var addr in addrs)
                {
                    if (_cancelled) return;
                    int left = (int)(deadline - DateTime.UtcNow).TotalMilliseconds;
                    if (left <= 0) break;
                    var from = NetDiag.RouteFrom(addr, _port);
                    Stage(Stages.TcpConnecting, $"to {addr}:{_port} from local {(from?.ToString() ?? "NONE (no route)")}{(NetDiag.IsHamachi(from) ? " (Hamachi)" : "")}, timeout {left} ms");
                    if (NetDiag.IsHamachi(addr) && from != null && !NetDiag.IsHamachi(from))
                        Log.Warn($"[connect] {Corr} {addr} is a Hamachi address but Windows routes it via {from}, not via Hamachi");
                    var tcp = new TcpClient(addr.AddressFamily);
                    lock (_connectGate) { if (_cancelled) { tcp.Close(); return; } _connecting = tcp; }
                    long t0 = _clock.ElapsedMilliseconds;
                    try
                    {
                        var ar = tcp.BeginConnect(addr, _port, null, null);
                        if (!ar.AsyncWaitHandle.WaitOne(left))
                        {
                            tcp.Close();
                            if (_cancelled) return;
                            last = new TimeoutException("no answer within 8 s");
                            Stage(Stages.TcpFailed, $"{addr}:{_port}: NO REPLY after {_clock.ElapsedMilliseconds - t0} ms (SYN unanswered: packets dropped on the way or at the host, or the host is offline)");
                            continue;
                        }
                        tcp.EndConnect(ar);
                        lock (_connectGate) { _connecting = null; if (_cancelled) { tcp.Close(); return; } }
                        var conn = new Connection(tcp, _events, Corr);
                        Stage(Stages.TcpConnected, $"{conn.Local} -> {conn.Remote} in {_clock.ElapsedMilliseconds - t0} ms");
                        _events.Enqueue(new NetEvent { Kind = NetEventKind.Connected, Conn = conn });
                        return;
                    }
                    catch (Exception ex)
                    {
                        last = ex; try { tcp.Close(); } catch { }
                        if (_cancelled) return;
                        Stage(Stages.TcpFailed, $"{addr}:{_port} after {_clock.ElapsedMilliseconds - t0} ms: {Connection.Describe(ex)}");
                    }
                    finally { lock (_connectGate) { if (_connecting == tcp) _connecting = null; } }
                }
                if (!_cancelled) _events.Enqueue(new NetEvent { Kind = NetEventKind.ConnectFailed, Reason = Describe(last) });
            }
            catch (Exception ex)
            {
                Log.Error($"[connect] {Corr} unexpected error: " + ex);
                if (!_cancelled) _events.Enqueue(new NetEvent { Kind = NetEventKind.ConnectFailed, Reason = Describe(ex) });
            }
        }

        private static string Describe(Exception ex)
        {
            if (ex is SocketException se)
            {
                switch (se.SocketErrorCode)
                {
                    case SocketError.ConnectionRefused: return "the host's PC answered but refused the connection: nothing is listening on that port (is the host actually hosting, on the same port?)";
                    case SocketError.HostUnreachable:
                    case SocketError.NetworkUnreachable: return "the host's address can't be reached from this PC (check the IP and that Hamachi is online on both PCs)";
                    case SocketError.HostNotFound: return "unknown address";
                }
                return $"{se.SocketErrorCode} ({se.ErrorCode})";
            }
            if (ex is TimeoutException)
                return "no answer within 8 s. The connection never reached the host's game. Possible causes: the host isn't hosting or the address is wrong; the host is offline in Hamachi; or something on the host's PC drops incoming traffic (firewall rules or network-filtering software). Ask the host to press RUN CONNECTION TEST";
            return ex?.Message ?? "unknown error";
        }

        // ------------------------------------------------------------------ main thread

        public void SendChat(string text)
        {
            text = TextRules.Clean(text, Protocol.MaxChatChars);
            if (text.Length == 0 || State != ClientState.Joined) return;
            _conn.Send(Msg.ChatToHost(text));
        }

        public void ReportSaveResult(int transferId, bool ok, string message)
        {
            if (State == ClientState.Joined) _conn.Send(Msg.SaveResult(transferId, ok, TextRules.Clean(message, 200)));
        }

        public void Poll()
        {
            var budget = Stopwatch.StartNew();
            while (budget.Elapsed.TotalMilliseconds < NetLimits.PollBudgetMs && _events.TryDequeue(out var ev))
            {
                try { Handle(ev); }
                catch (Exception ex) { Log.Error($"[client] {Corr} event handling failed: " + ex); }
                finally { if (ev.Kind == NetEventKind.Message) ev.Conn.MarkConsumed(ev.Payload.Length); }
            }
            if (State == ClientState.Handshaking && _tcpConnectedAtMs >= 0 && _clock.ElapsedMilliseconds - _tcpConnectedAtMs > HandshakeTimeoutMs)
            {
                Stage(Stages.HandshakeTimeout, $"last stage {_lastStage}");
                _conn?.Close("handshake timeout");
                Finish(ClientFailure.HandshakeTimeout,
                    $"Connected to {Target} (TCP works), but the co-op handshake didn't finish within {HandshakeTimeoutMs / 1000} s (last step: {_lastStage}). " +
                    "The network is fine; the host's game didn't answer in time: it may be frozen or loading, or a different program is using that port.");
            }
        }

        private void Handle(NetEvent ev)
        {
            switch (ev.Kind)
            {
                case NetEventKind.Connected:
                    if (State == ClientState.Closed) { ev.Conn.Close("cancelled"); return; }
                    _conn = ev.Conn;
                    _conn.Sent = (c, t) => { if (t == MsgType.Hello) Stage(Stages.HelloSent); };
                    _tcpConnectedAtMs = _clock.ElapsedMilliseconds;
                    _conn.Start();
                    State = ClientState.Handshaking;
                    Say("Connected, checking version and password…");
                    break;
                case NetEventKind.ConnectFailed:
                    Finish(ClientFailure.Network, "Couldn't connect: " + ev.Reason);
                    break;
                case NetEventKind.Closed:
                    if (ev.Conn != _conn) return;
                    Stage(Stages.Closed, ev.Reason);
                    if (State == ClientState.Closed) return;
                    if (State == ClientState.Joined) Finish(ClientFailure.Disconnected, "Disconnected: " + ev.Reason);
                    else Finish(ClientFailure.TransportClosed, $"Connected to {Target}, but the connection closed during the co-op handshake (last step: {_lastStage}): {ev.Reason}");
                    break;
                case NetEventKind.Message:
                    if (ev.Conn != _conn || State == ClientState.Closed) return;
                    try { HandleMessage(ev.Payload); }
                    catch (InvalidDataException ex)
                    {
                        Log.Warn($"[client] {Corr} bad message from host: {ex.Message}");
                        _conn.Send(Msg.Bye("bad message"));
                        _conn.CloseAfterFlush("bad message");
                        Finish(ClientFailure.BadData, "Disconnected: the host sent data this version doesn't understand (" + ex.Message + ")");
                    }
                    break;
            }
        }

        private void HandleMessage(byte[] payload)
        {
            var type = (MsgType)payload[0];
            var r = new PacketReader(payload, 1);
            switch (type)
            {
                case MsgType.Challenge:
                {
                    int protocol = r.I32();
                    if (protocol != Protocol.Version)
                    {
                        Stage(Stages.ChallengeReceived, $"protocol {protocol} (ours {Protocol.Version})");
                        _conn.Close("protocol mismatch");
                        Finish(ClientFailure.ProtocolMismatch, $"The host runs a different IFZ Co-op version (protocol {protocol}, yours {Protocol.Version}). Install the same version.");
                        return;
                    }
                    byte[] nonce = r.Bytes(64);
                    HostName = TextRules.Clean(r.Str(Protocol.MaxNameChars * 2), Protocol.MaxNameChars);
                    bool needsPassword = r.Bool();
                    HostCorr = TextRules.Clean(r.Str(32), 16);
                    r.End();
                    Stage(Stages.ChallengeReceived, $"host '{HostName}' (host log id {HostCorr}), password required: {needsPassword}");
                    if (needsPassword && _password.Length == 0) Say("The host requires a password.");
                    _conn.Send(Msg.Hello(_modVersion, _name, Auth.Proof(_password, nonce), Corr));
                    break;
                }
                case MsgType.Welcome:
                    LocalId = r.I32(); r.End();
                    Stage(Stages.WelcomeReceived, $"player id {LocalId}");
                    State = ClientState.Joined;
                    Say($"Joined {HostName}'s game.");
                    Raise(() => Joined?.Invoke());
                    break;
                case MsgType.Reject:
                {
                    var reason = (RejectReason)r.U8();
                    string text = TextRules.Clean(r.Str(400), 200);
                    Rejected = reason;
                    Stage(Stages.RejectReceived, $"{reason}: {text}");
                    _conn.Close("rejected");
                    Finish(ClientFailure.Rejected, "The host refused the connection: " + text);
                    break;
                }
                case MsgType.PlayerList:
                {
                    int n = r.I32();
                    if (n < 0 || n > Protocol.MaxPlayers) throw new InvalidDataException("bad player count");
                    var list = new List<PlayerInfo>();
                    for (int i = 0; i < n; i++) list.Add(new PlayerInfo { Id = r.I32(), Name = TextRules.Clean(r.Str(Protocol.MaxNameChars * 2), Protocol.MaxNameChars) });
                    r.End();
                    Players.Clear(); Players.AddRange(list);
                    if (!InLobby && State == ClientState.Joined && list.Any(p => p.Id == LocalId))
                    {
                        InLobby = true;
                        Stage(Stages.LobbyJoined, $"{list.Count} player(s): {string.Join(", ", list.Select(p => p.ToString()))}");
                    }
                    Raise(() => PlayersChanged?.Invoke());
                    break;
                }
                case MsgType.Chat:
                {
                    var from = new PlayerInfo { Id = r.I32(), Name = TextRules.Clean(r.Str(Protocol.MaxNameChars * 2), Protocol.MaxNameChars) };
                    string text = TextRules.Clean(r.Str(Protocol.MaxChatChars * 2), Protocol.MaxChatChars);
                    r.End();
                    Raise(() => ChatReceived?.Invoke(from, text));
                    break;
                }
                case MsgType.SaveOffer:
                {
                    int id = r.I32();
                    string name = TextRules.Clean(r.Str(200), 80);
                    long total = r.I64();
                    byte[] hash = r.Bytes(32);
                    r.End();
                    if (total <= 0 || total > SavePack.MaxTotalBytes || hash.Length != 32) throw new InvalidDataException("bad save offer");
                    AbortDownload();
                    Directory.CreateDirectory(_downloadDir);
                    _rxId = id; _rxName = name.Length == 0 ? "shared save" : name; _rxTotal = total; _rxGot = 0; _rxHash = hash;
                    _rxPath = Path.Combine(_downloadDir, $"incoming-{Corr}-{id}-{Guid.NewGuid().ToString("N").Substring(0, 6)}.pack");
                    _rxStream = new FileStream(_rxPath, FileMode.Create, FileAccess.Write, FileShare.None);
                    Say($"Receiving save '{_rxName}' ({total / (1024 * 1024.0):F1} MB)…");
                    break;
                }
                case MsgType.SaveChunk:
                {
                    int id = r.I32();
                    long offset = r.I64();
                    byte[] data = r.Bytes(Protocol.SaveChunkBytes);
                    r.End();
                    if (_rxStream == null || id != _rxId) return;
                    if (offset != _rxGot || _rxGot + data.Length > _rxTotal) throw new InvalidDataException("save data out of order");
                    try { _rxStream.Write(data, 0, data.Length); }
                    catch (IOException ex) { FailDownload("couldn't write the save to disk: " + ex.Message); return; }
                    _rxGot += data.Length;
                    Raise(() => SaveProgress?.Invoke(_rxName, _rxGot, _rxTotal));
                    break;
                }
                case MsgType.SaveEnd:
                {
                    int id = r.I32(); r.End();
                    if (_rxStream == null || id != _rxId) return;
                    _rxStream.Dispose(); _rxStream = null;
                    if (_rxGot != _rxTotal) { FailDownload($"save incomplete ({_rxGot} of {_rxTotal} bytes)"); return; }
                    var got = SavePack.HashFile(_rxPath);
                    if (!Hex.FixedTimeEquals(got, _rxHash)) { FailDownload("save failed its integrity check (SHA-256 mismatch)"); return; }
                    Say($"Save '{_rxName}' received and verified.");
                    string path = _rxPath, name = _rxName; int tid = _rxId;
                    _rxPath = null;
                    Raise(() => SaveReady?.Invoke(tid, name, path));
                    break;
                }
                case MsgType.Bye:
                {
                    string why = TextRules.Clean(r.Str(400), 200);
                    _conn.Close("host said: " + why);
                    Finish(State == ClientState.Joined ? ClientFailure.Disconnected : ClientFailure.Rejected, "Disconnected: " + why);
                    break;
                }
                default:
                    throw new InvalidDataException($"unexpected {type} from the host");
            }
        }

        private void FailDownload(string why)
        {
            int id = _rxId;
            AbortDownload();
            Say("Save download failed: " + why);
            ReportSaveResult(id, false, why);
        }

        private void AbortDownload()
        {
            try { _rxStream?.Dispose(); } catch { }
            _rxStream = null;
            if (_rxPath != null) { try { File.Delete(_rxPath); } catch { } _rxPath = null; }
        }

        private void Finish(ClientFailure failure, string reason)
        {
            if (State == ClientState.Closed) return;
            State = ClientState.Closed;
            Failure = failure;
            CloseReason = reason;
            AbortDownload();
            Log.Info($"[client] {Corr} ended: {failure} after {_clock.ElapsedMilliseconds} ms — {reason}");
            Say(reason);
            Raise(() => Disconnected?.Invoke(reason));
        }

        /// <summary>Leave, or cancel a connection attempt in progress (aborts the in-flight TCP connect too).</summary>
        public void Disconnect()
        {
            if (State == ClientState.Closed) return;
            _cancelled = true;
            lock (_connectGate) { try { _connecting?.Close(); } catch { } _connecting = null; }
            if (State == ClientState.Connecting) Stage(Stages.Cancelled, "connect attempt cancelled");
            if (_conn != null) { _conn.Send(Msg.Bye("left")); _conn.CloseAfterFlush("left"); }
            Finish(State == ClientState.Joined ? ClientFailure.None : ClientFailure.Cancelled, State == ClientState.Joined ? "You left the game." : "Connection attempt cancelled.");
        }

        private void Say(string s) { Log.Info(s); Raise(() => Notice?.Invoke(s)); }

        private static void Raise(Action a)
        {
            try { a(); } catch (Exception ex) { Log.Error("[client] event subscriber threw: " + ex); }
        }

        public void Dispose() => Disconnect();
    }
}
