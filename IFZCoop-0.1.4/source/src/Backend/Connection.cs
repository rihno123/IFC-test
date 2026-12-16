using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Threading;

namespace IFZCoop.Net
{
    public static class Log
    {
        public static Action<string> Info = _ => { };
        public static Action<string> Warn = _ => { };
        public static Action<string> Error = _ => { };

        /// <summary>One lifecycle stage: "[stage] H7 TCP_ACCEPTED +3ms 25.27.156.153:51234 -> 0.0.0.0:27600 …".</summary>
        public static void Stage(string corr, string stage, long elapsedMs, string detail = "")
            => Info($"[stage] {corr} {stage} +{elapsedMs}ms{(string.IsNullOrEmpty(detail) ? "" : " " + detail)}");
    }

    public enum NetEventKind { Message, Closed, Connected, ConnectFailed, Accepted }

    public struct NetEvent
    {
        public NetEventKind Kind;
        public Connection Conn;
        public byte[] Payload;
        public string Reason;
        public object Data;
    }

    /// <summary>
    /// One TCP connection, two background threads:
    /// - reader: turns frames into events. If the owner falls behind (e.g. the game's main thread is busy loading)
    ///   and more than <see cref="NetLimits.MaxIncomingPendingBytes"/> are waiting, it stops reading, so TCP flow
    ///   control slows the sender down instead of memory growing (backpressure).
    /// - writer: drains a bounded send queue and sends a keep-alive ping when idle. A peer that doesn't read lets
    ///   the queue reach <see cref="NetLimits.MaxOutgoingQueuedBytes"/>, at which point it is dropped as too slow.
    /// Keep-alives never touch the game's main thread, so a frozen game isn't timed out by its peer.
    /// Frame = [int32 little-endian payload length][payload]; payload[0] = MsgType.
    /// </summary>
    public sealed class Connection
    {
        private static int _nextId;
        private static int _liveThreads;
        private static int _openSockets;

        /// <summary>Background threads owned by all connections (for leak tests).</summary>
        public static int LiveThreads => Volatile.Read(ref _liveThreads);
        /// <summary>Sockets not yet closed (for leak tests).</summary>
        public static int OpenSockets => Volatile.Read(ref _openSockets);

        public readonly int Id = Interlocked.Increment(ref _nextId);
        public readonly string Corr;          // correlation id used in every log line for this connection
        public readonly string Remote;
        public readonly string Local;
        public readonly Stopwatch Age = Stopwatch.StartNew();

        private readonly TcpClient _tcp;
        private readonly NetworkStream _stream;
        private readonly ConcurrentQueue<NetEvent> _events;
        private readonly BlockingCollection<byte[]> _sendQ = new BlockingCollection<byte[]>(new ConcurrentQueue<byte[]>());
        private long _queuedOut;
        private long _pendingIn;
        private int _closed;
        private int _started;
        private string _closeAfterFlushReason;
        private Timer _hardClose;
        private bool _backpressureLogged;

        public object Tag; // owner's per-connection state (main thread only)

        /// <summary>Called on the writer thread after a non-ping frame has been written (used for stage logging).</summary>
        public Action<Connection, MsgType> Sent;

        public bool IsClosed => Volatile.Read(ref _closed) != 0;
        public long QueuedBytes => Interlocked.Read(ref _queuedOut);
        public long PendingInBytes => Interlocked.Read(ref _pendingIn);
        public string CloseReason { get; private set; }

        public Connection(TcpClient tcp, ConcurrentQueue<NetEvent> events, string corr)
        {
            _tcp = tcp;
            _events = events;
            Interlocked.Increment(ref _openSockets);
            try
            {
                _tcp.NoDelay = true;
                _stream = tcp.GetStream();
                _stream.ReadTimeout = Protocol.ReadTimeoutMs;
                _stream.WriteTimeout = Protocol.ReadTimeoutMs;
            }
            catch
            {
                Interlocked.Decrement(ref _openSockets);
                try { tcp.Close(); } catch { }
                throw;
            }
            Corr = corr ?? ("X" + Id);
            try { Remote = tcp.Client.RemoteEndPoint?.ToString() ?? "?"; } catch { Remote = "?"; }
            try { Local = tcp.Client.LocalEndPoint?.ToString() ?? "?"; } catch { Local = "?"; }
        }

        public void Start()
        {
            if (Interlocked.Exchange(ref _started, 1) != 0) return;
            if (IsClosed) return;
            Interlocked.Add(ref _liveThreads, 2);
            new Thread(ReadLoop) { IsBackground = true, Name = "IFZCoop-read-" + Corr }.Start();
            new Thread(WriteLoop) { IsBackground = true, Name = "IFZCoop-write-" + Corr }.Start();
        }

        /// <summary>Queue a message. Never blocks. False if closed/closing or the peer is too slow (it is then dropped).</summary>
        public bool Send(byte[] payload)
        {
            if (IsClosed || _sendQ.IsAddingCompleted) return false;
            if (payload.Length == 0 || payload.Length > Protocol.MaxFrameBytes)
                throw new ArgumentException($"payload size {payload.Length} out of range");
            long after = Interlocked.Add(ref _queuedOut, payload.Length);
            if (after > NetLimits.MaxOutgoingQueuedBytes)
            {
                Interlocked.Add(ref _queuedOut, -payload.Length);
                Close($"peer too slow: {after / 1048576.0:F1} MB waiting to be sent");
                return false;
            }
            try { _sendQ.Add(payload); return true; }
            catch (InvalidOperationException) { Interlocked.Add(ref _queuedOut, -payload.Length); return false; }
        }

        /// <summary>The owner has processed a received message of this size (releases backpressure).</summary>
        public void MarkConsumed(int bytes) => Interlocked.Add(ref _pendingIn, -bytes);

        /// <summary>Send whatever is queued (a Reject, a Bye), then close; closes hard after <see cref="NetLimits.CloseFlushTimeoutMs"/>.</summary>
        public void CloseAfterFlush(string reason)
        {
            if (IsClosed) return;
            _closeAfterFlushReason = reason;
            try { _sendQ.CompleteAdding(); } catch (ObjectDisposedException) { }
            if (Volatile.Read(ref _started) == 0) { Close(reason); return; }
            _hardClose = new Timer(_ => Close(reason + " (flush timed out)"), null, NetLimits.CloseFlushTimeoutMs, Timeout.Infinite);
        }

        public void Close(string reason)
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            CloseReason = reason;
            try { _sendQ.CompleteAdding(); } catch (ObjectDisposedException) { }
            try { _hardClose?.Dispose(); } catch { }
            try { _stream?.Dispose(); } catch { }
            try { _tcp.Close(); } catch { }
            Interlocked.Decrement(ref _openSockets);
            _events.Enqueue(new NetEvent { Kind = NetEventKind.Closed, Conn = this, Reason = reason });
        }

        private void ReadLoop()
        {
            var header = new byte[4];
            try
            {
                while (!IsClosed)
                {
                    // Backpressure: don't read more while the owner has a large unprocessed backlog.
                    while (!IsClosed && Interlocked.Read(ref _pendingIn) > NetLimits.MaxIncomingPendingBytes)
                    {
                        if (!_backpressureLogged) { _backpressureLogged = true; Log.Warn($"[net] {Corr} receive backlog over {NetLimits.MaxIncomingPendingBytes / 1048576} MB — pausing reads (backpressure)"); }
                        Thread.Sleep(5);
                    }
                    if (IsClosed) return;
                    if (!ReadExactly(header, 4)) { Close("connection closed by the other side"); return; }
                    int len = header[0] | header[1] << 8 | header[2] << 16 | header[3] << 24;
                    if (len <= 0 || len > Protocol.MaxFrameBytes) { Close($"invalid frame length {len}"); return; }
                    var payload = new byte[len];
                    if (!ReadExactly(payload, len)) { Close("connection closed mid-message"); return; }
                    if (payload[0] == (byte)MsgType.Ping) continue;
                    Interlocked.Add(ref _pendingIn, len);
                    _events.Enqueue(new NetEvent { Kind = NetEventKind.Message, Conn = this, Payload = payload });
                }
            }
            catch (IOException ex) when (ex.InnerException is SocketException se && se.SocketErrorCode == SocketError.TimedOut)
            {
                Close("timed out (no data for 30 s)");
            }
            catch (Exception ex)
            {
                if (!IsClosed) Close("receive failed: " + Describe(ex));
            }
            finally { Interlocked.Decrement(ref _liveThreads); }
        }

        private bool ReadExactly(byte[] buf, int count)
        {
            int got = 0;
            while (got < count)
            {
                int n = _stream.Read(buf, got, count - got);
                if (n <= 0) return false;
                got += n;
            }
            return true;
        }

        private void WriteLoop()
        {
            var header = new byte[4];
            try
            {
                while (!IsClosed)
                {
                    if (_sendQ.TryTake(out var payload, Protocol.KeepAliveIdleMs))
                    {
                        WriteFrame(header, payload);
                        Interlocked.Add(ref _queuedOut, -payload.Length);
                        var type = (MsgType)payload[0];
                        if (Sent != null) { try { Sent(this, type); } catch { } }
                    }
                    else if (_sendQ.IsCompleted)
                    {
                        try { _stream.Flush(); } catch { }
                        Close(_closeAfterFlushReason ?? "closed");
                        return;
                    }
                    else
                    {
                        WriteFrame(header, Msg.Ping);
                    }
                }
            }
            catch (Exception ex)
            {
                if (!IsClosed) Close("send failed: " + Describe(ex));
            }
            finally { Interlocked.Decrement(ref _liveThreads); }
        }

        private void WriteFrame(byte[] header, byte[] payload)
        {
            int len = payload.Length;
            header[0] = (byte)len; header[1] = (byte)(len >> 8); header[2] = (byte)(len >> 16); header[3] = (byte)(len >> 24);
            _stream.Write(header, 0, 4);
            _stream.Write(payload, 0, len);
        }

        /// <summary>"ConnectionReset (10054): An existing connection was forcibly closed…"</summary>
        public static string Describe(Exception ex)
        {
            var se = ex as SocketException ?? ex?.InnerException as SocketException;
            if (se != null) return $"{se.SocketErrorCode} ({se.ErrorCode}): {se.Message}";
            return ex == null ? "unknown error" : ex.GetType().Name + ": " + ex.Message;
        }
    }
}
