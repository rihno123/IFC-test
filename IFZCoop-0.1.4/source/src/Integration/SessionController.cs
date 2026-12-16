using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using IFZCoop.Net;

namespace IFZCoop.Game
{
    /// <summary>Owns the host or client session: start, join, stop, chat, per-frame polling. Main thread only.</summary>
    internal sealed class SessionController : IDisposable
    {
        private readonly CoopConfig _cfg;
        private readonly StatusFeed _feed;
        private readonly string _workDir;
        private readonly string _modVersion;

        public HostSession Host { get; private set; }
        public ClientSession Client { get; private set; }
        public List<string> LocalIps { get; } = LocalIPv4s();

        public bool Hosting => Host != null;
        public bool ClientActive => Client != null && Client.State != ClientState.Closed;
        public bool Joined => Client != null && Client.State == ClientState.Joined;

        /// <summary>Raised after a host starts listening (the save controller shares a save).</summary>
        public event Action<HostSession> HostStarted;
        /// <summary>Raised when a client session is created (the save controller subscribes to SaveReady).</summary>
        public event Action<ClientSession> ClientCreated;

        public SessionController(CoopConfig cfg, StatusFeed feed, string workDir, string modVersion)
        {
            _cfg = cfg; _feed = feed; _workDir = workDir; _modVersion = modVersion;
        }

        public bool StartHosting(string name, string password, int maxPlayers, int port)
        {
            if (Hosting || ClientActive) return false;
            _cfg.PlayerName = name; _cfg.MaxPlayers = maxPlayers; _cfg.Port = port;
            var host = new HostSession(port, name, password, _modVersion, maxPlayers, _workDir);
            host.Notice += s => _feed.Set(s, Tone.Normal, log: false);
            host.ChatReceived += (p, t) => { _feed.Add($"{p.Name}: {t}"); Log.Info($"[chat] {p.Name}: {t}"); };
            host.SaveProgress += (p, sent, total) => _feed.Progress = $"Sending save to {p.Name}: {Pct(sent, total)}";
            host.SaveResult += (p, ok, m) => { _feed.Progress = ""; _feed.Set(ok ? $"{p.Name} received the save." : $"{p.Name} couldn't use the save: {m}", ok ? Tone.Good : Tone.Bad, log: false); };
            try { host.Start(); }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                host.Dispose();
                _feed.Set($"Port {port} is already in use. Is another game, or the old multiplayer mod, hosting on it?", Tone.Bad);
                return false;
            }
            catch (Exception ex)
            {
                host.Dispose();
                _feed.Set("Couldn't start hosting: " + Connection.Describe(ex), Tone.Bad);
                return false;
            }
            Host = host;
            _feed.Set($"Hosting on port {port}. Give your friend your address shown above.", Tone.Good);
            try { HostStarted?.Invoke(host); } catch (Exception ex) { Log.Error("[session] HostStarted handler failed: " + ex); }
            return true;
        }

        public bool Join(string address, int port, string name, string password)
        {
            if (Hosting || ClientActive) return false;
            string addr = (address ?? "").Trim();
            if (addr.Length == 0) { _feed.Set("Enter the host's IP address first.", Tone.Bad); return false; }
            if (LocalIps.Contains(addr))
            {
                _feed.Set($"{addr} is YOUR OWN address. Enter your friend's address; they can see it on their HOST GAME tab.", Tone.Bad);
                return false;
            }
            _cfg.PlayerName = name; _cfg.Port = port; _cfg.LastAddress = addr;
            var c = new ClientSession(addr, port, name, password, _modVersion, _workDir);
            c.Notice += s => _feed.Set(s, Tone.Normal, log: false);
            c.Joined += () => _feed.Set($"Joined {c.HostName}'s game.", Tone.Good, log: false);
            c.ChatReceived += (p, t) => { _feed.Add(p.Id == 0 ? "* " + t : $"{p.Name}: {t}"); Log.Info($"[chat] {(p.Id == 0 ? "(host notice)" : p.Name)}: {t}"); };
            c.SaveProgress += (n, got, total) => _feed.Progress = $"Receiving '{n}': {Pct(got, total)}";
            c.Disconnected += r => { _feed.Progress = ""; _feed.Set(r, c.Failure == ClientFailure.None || c.Failure == ClientFailure.Cancelled ? Tone.Normal : Tone.Bad, log: false); };
            Client = c;
            try { ClientCreated?.Invoke(c); } catch (Exception ex) { Log.Error("[session] ClientCreated handler failed: " + ex); }
            c.Connect();
            return true;
        }

        /// <summary>Stop hosting, leave, or cancel a connection attempt. Safe to call any time.</summary>
        public void Stop()
        {
            if (Host != null) { Host.Dispose(); Host = null; _feed.Set("Stopped hosting."); }
            if (Client != null) { Client.Disconnect(); Client = null; }
            _feed.Progress = "";
        }

        public void SendChat(string text)
        {
            if (Host != null) Host.SendChat(text);
            else if (Joined) Client.SendChat(text);
        }

        public void Update(long nowMs)
        {
            try { Host?.Poll(nowMs); } catch (Exception ex) { Log.Error("[session] host poll failed: " + ex); }
            try { Client?.Poll(); } catch (Exception ex) { Log.Error("[session] client poll failed: " + ex); }
        }

        public string AddressSummary()
        {
            if (LocalIps.Count == 0) return "(couldn't detect)";
            var hamachi = LocalIps.FirstOrDefault(a => a.StartsWith("25."));
            return hamachi != null ? hamachi + "  (Hamachi)" : string.Join(", ", LocalIps);
        }

        public static string Pct(long a, long b) => b <= 0 ? "" : $"{100.0 * a / b:F0}%  ({a / 1048576.0:F1} / {b / 1048576.0:F1} MB)";

        private static List<string> LocalIPv4s()
        {
            try
            {
                return Dns.GetHostAddresses(Dns.GetHostName())
                    .Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a))
                    .Select(a => a.ToString()).Distinct().ToList();
            }
            catch { return new List<string>(); }
        }

        public void Dispose() => Stop();
    }
}
