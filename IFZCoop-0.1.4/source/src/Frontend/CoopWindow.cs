using System;
using System.IO;
using System.Linq;
using IFZCoop.Net;
using UnityEngine;

namespace IFZCoop.Game
{
    /// <summary>The F8 window (IMGUI). Drawing only: every action is delegated to a controller.</summary>
    internal sealed class CoopWindow
    {
        private enum Tab { Host, Join }

        private readonly CoopConfig _cfg;
        private readonly StatusFeed _feed;
        private readonly GameLifecycle _game;
        private readonly SessionController _sessions;
        private readonly SaveSyncController _saves;
        private readonly DiagnosticsController _diag;
        private readonly string _version;

        private bool _show, _placed;
        private Rect _win = new Rect(0, 0, 480, 10);
        private Tab _tab;
        private string _name, _address, _portText, _hostPassword = "", _joinPassword = "", _chatInput = "";
        private int _maxPlayers;
        private Vector2 _scroll;
        private int _seenVersion;

        public CoopWindow(CoopConfig cfg, StatusFeed feed, GameLifecycle game, SessionController sessions, SaveSyncController saves, DiagnosticsController diag, string version)
        {
            _cfg = cfg; _feed = feed; _game = game; _sessions = sessions; _saves = saves; _diag = diag; _version = version;
            _name = cfg.PlayerName; _address = cfg.LastAddress; _portText = cfg.Port.ToString(); _maxPlayers = cfg.MaxPlayers;
            _tab = _address.Length > 0 ? Tab.Join : Tab.Host;
        }

        public void OnGUI()
        {
            var key = _cfg.ToggleKey;
            var e = Event.current;
            if (e.type == EventType.KeyDown && e.keyCode == key)
            {
                _show = !_show;
                if (_show && _sessions.Hosting) _saves.RefreshSaves();
                e.Use();
            }
            Ui.Ensure();
            bool active = _sessions.Hosting || _sessions.ClientActive;
            if (!_show)
            {
                if (active || _feed.Progress.Length > 0)
                    GUI.Label(new Rect(10, Screen.height - 26, 760, 22), $"Co-op: {(_feed.Progress.Length > 0 ? _feed.Progress : _feed.Status)}   [{key}]", Ui.StatusNormal);
                return;
            }
            if (!_placed) { _win.x = (Screen.width - _win.width) / 2f; _win.y = Mathf.Max(20, Screen.height * 0.08f); _placed = true; }
            _win.height = 10;
            _win = GUILayout.Window(0x1F2C0, _win, Draw, GUIContent.none, Ui.Window, GUILayout.Width(480));
        }

        private bool TryPort(out int port)
        {
            if (int.TryParse(_portText, out port) && port > 0 && port < 65536) return true;
            _feed.Set("Port must be a number between 1 and 65535.", Tone.Bad, log: false);
            return false;
        }

        private string CleanName()
        {
            _name = TextRules.Clean(_name, Protocol.MaxNameChars);
            if (_name.Length == 0) _name = "Player";
            return _name;
        }

        private void Draw(int id)
        {
            bool hosting = _sessions.Hosting, clientActive = _sessions.ClientActive, joined = _sessions.Joined;

            GUILayout.BeginHorizontal();
            GUILayout.Label($"{_cfg.ToggleKey} TO HIDE", Ui.Small, GUILayout.Width(80));
            GUILayout.Label("CO-OP", Ui.Title);
            GUILayout.Label("v" + _version, Ui.Small, GUILayout.Width(80));
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            if (Ui.Tab("HOST GAME", _tab == Tab.Host, !clientActive)) { _tab = Tab.Host; if (hosting) _saves.RefreshSaves(); }
            if (Ui.Tab("JOIN GAME", _tab == Tab.Join, !hosting)) _tab = Tab.Join;
            GUILayout.EndHorizontal();

            Ui.SectionHeader("Player");
            _name = Ui.TextRow("Your name", _name, Protocol.MaxNameChars, enabled: !hosting && !clientActive);

            if (_tab == Tab.Host) DrawHost(hosting); else DrawJoin(clientActive, joined);
            if (hosting || joined) DrawChat(); else DrawLog();

            GUILayout.Space(6);
            var st = _feed.Progress.Length > 0 ? Ui.StatusNormal : _feed.Tone == Tone.Good ? Ui.StatusGood : _feed.Tone == Tone.Bad ? Ui.StatusBad : Ui.StatusNormal;
            GUILayout.Label(_feed.Progress.Length > 0 ? _feed.Progress : _feed.Status, st);
            GUI.DragWindow(new Rect(0, 0, 10000, 40));
        }

        private void DrawHost(bool hosting)
        {
            Ui.SectionHeader("Server");
            var host = _sessions.Host;
            if (!hosting)
            {
                _hostPassword = Ui.TextRow("Password", _hostPassword, 64, password: true);
                _maxPlayers = Ui.Stepper("Max players", _maxPlayers, 2, Protocol.MaxPlayers);
                _portText = Ui.TextRow("Port", _portText, 5);
            }
            else
            {
                Ui.InfoRow("Status", $"Hosting on port {host.Port}", Ui.StatusGood);
                Ui.InfoRow("Your address", _sessions.AddressSummary());
                var others = host.Players.Where(p => p.Id != HostSession.HostPlayerId).ToList();
                Ui.InfoRow("Players", $"{others.Count + 1} / {_maxPlayers}");
                foreach (var p in others)
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label("", Ui.Label, GUILayout.Width(150));
                    GUILayout.Label(p.Name, Ui.Value);
                    if (GUILayout.Button("KICK", Ui.Btn, GUILayout.Width(70))) host.Kick(p.Id);
                    GUILayout.EndHorizontal();
                }
            }

            Ui.SectionHeader("World");
            if (_saves.Saves.Count == 0 && !hosting) _saves.RefreshSaves();
            var sel = _saves.Selected;
            int d = Ui.Selector("Shared save", sel == null ? "(no saves found)" : Shorten(sel.Name, 28), _saves.Saves.Count > 1 && (host == null || !host.IsPacking));
            if (d != 0) _saves.Cycle(d);
            if (sel != null) Ui.InfoRow("", "saved " + sel.LastWrite.ToLocalTime().ToString("g"), Ui.Small);
            if (hosting)
            {
                string shared = host.IsPacking ? "preparing…" : (host.SharedSaveName == null ? "(none)" : "ready");
                Ui.InfoRow("Sending to players", shared, host.SharedSaveName != null && !host.IsPacking ? Ui.StatusGood : Ui.Value);
                GUILayout.BeginHorizontal();
                GUILayout.Label("", Ui.Label, GUILayout.Width(150));
                if (GUILayout.Button("RE-SEND AFTER SAVING", Ui.Btn)) _saves.ResendAfterSaving();
                GUILayout.EndHorizontal();
            }

            DrawConnectionHelp(host: true);

            GUILayout.Space(8);
            if (!hosting) { if (Ui.Big("HOST") && TryPort(out int port)) _sessions.StartHosting(CleanName(), _hostPassword, _maxPlayers, port); }
            else if (Ui.Big("STOP HOSTING")) _sessions.Stop();
        }

        private void DrawJoin(bool clientActive, bool joined)
        {
            Ui.SectionHeader("Server");
            var c = _sessions.Client;
            if (!clientActive)
            {
                _address = Ui.TextRow("Host address", _address, 100);
                _portText = Ui.TextRow("Port", _portText, 5);
                _joinPassword = Ui.TextRow("Password", _joinPassword, 64, password: true);
                GUILayout.Label("Use the address shown on your friend's HOST GAME tab, e.g. 25.x.x.x for Hamachi.", Ui.Small);
                if (c != null && c.Failure != ClientFailure.None && c.Failure != ClientFailure.Cancelled)
                    Ui.InfoRow("Last attempt", $"{Describe(c.Failure)} ({c.Corr})", Ui.StatusBad);
            }
            else
            {
                string st = joined ? $"In {c.HostName}'s game" : c.State == ClientState.Connecting ? "Connecting (TCP)…" : "Connected; co-op handshake…";
                Ui.InfoRow("Status", st, joined ? Ui.StatusGood : Ui.Value);
                Ui.InfoRow("Host", c.Target);
                if (joined) Ui.InfoRow("Players", string.Join(", ", c.Players.Select(p => p.Name)));
            }

            DrawConnectionHelp(host: false);

            if (_saves.ReceivedSaveFolder != null)
            {
                Ui.SectionHeader("World");
                Ui.InfoRow("Received save", Shorten(Path.GetFileName(_saves.ReceivedSaveFolder), 34));
            }

            GUILayout.Space(8);
            if (_saves.ReceivedSaveFolder != null && _game.AtMainMenu && Ui.Big("LOAD RECEIVED SAVE")) { if (_saves.LoadReceived()) _show = false; }
            if (!clientActive) { if (Ui.Big("JOIN") && TryPort(out int port)) _sessions.Join(_address, port, CleanName(), _joinPassword); }
            else if (Ui.Big(joined ? "LEAVE" : "CANCEL")) _sessions.Stop();
        }

        private static string Describe(ClientFailure f)
        {
            switch (f)
            {
                case ClientFailure.Network: return "network: no TCP connection";
                case ClientFailure.TransportClosed: return "TCP connected, then closed";
                case ClientFailure.HandshakeTimeout: return "TCP OK, handshake timed out";
                case ClientFailure.ProtocolMismatch: return "different mod version";
                case ClientFailure.Rejected: return "refused by host";
                case ClientFailure.BadData: return "bad data from host";
                case ClientFailure.Disconnected: return "disconnected";
                default: return f.ToString();
            }
        }

        private void DrawConnectionHelp(bool host)
        {
            Ui.SectionHeader("Connection help");
            Ui.InfoRow("Your address", _sessions.AddressSummary());
            if (host && Firewall.Supported)
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label("Windows Firewall", Ui.Label, GUILayout.Width(150));
                bool old = GUI.enabled; GUI.enabled = old && !_diag.FirewallBusy;
                if (GUILayout.Button(_diag.FirewallBusy ? "WAITING FOR WINDOWS…" : "ADD CO-OP FIREWALL RULE", Ui.Btn) && TryPort(out int port)) _diag.AddFirewallRule(port);
                if (GUILayout.Button("REMOVE", Ui.Btn, GUILayout.Width(90))) _diag.RemoveFirewallRules();
                GUI.enabled = old;
                GUILayout.EndHorizontal();
                GUILayout.BeginHorizontal();
                GUILayout.Label("", Ui.Label, GUILayout.Width(150));
                bool pub = GUILayout.Toggle(_cfg.FirewallIncludesPublic, " also Public networks", Ui.Small);
                if (pub != _cfg.FirewallIncludesPublic) _cfg.FirewallIncludesPublic = pub;
                GUILayout.EndHorizontal();
                GUILayout.Label("Adds one rule: this game, TCP port, local subnet/Hamachi only. It never removes or changes other rules. REMOVE deletes only IFZ Co-op rules.", Ui.Small);
            }
            GUILayout.BeginHorizontal();
            bool o2 = GUI.enabled; GUI.enabled = o2 && !_diag.Testing;
            if (GUILayout.Button(_diag.Testing ? "TESTING…" : "RUN CONNECTION TEST", Ui.Btn) && TryPort(out int p2)) _diag.RunTest(_tab == Tab.Join ? _address : "", p2);
            GUI.enabled = o2;
            if (GUILayout.Button("COPY RESULT", Ui.Btn, GUILayout.Width(110))) _diag.CopyReport();
            if (GUILayout.Button("OPEN LOG FOLDER", Ui.Btn, GUILayout.Width(140))) _diag.OpenLogFolder();
            GUILayout.EndHorizontal();
            if (!host) GUILayout.Label("Can't connect? Enter the host's address, press RUN CONNECTION TEST, then COPY RESULT and send it.", Ui.Small);
        }

        private void DrawLog()
        {
            Ui.SectionHeader("Log");
            ScrollToEnd();
            _scroll = GUILayout.BeginScrollView(_scroll, Ui.Box, GUILayout.Height(170));
            foreach (var line in _feed.Lines.Skip(Math.Max(0, _feed.Lines.Count - 80))) GUILayout.Label(line, Ui.ChatLine);
            GUILayout.EndScrollView();
        }

        private void DrawChat()
        {
            Ui.SectionHeader("Chat");
            ScrollToEnd();
            _scroll = GUILayout.BeginScrollView(_scroll, Ui.Box, GUILayout.Height(140));
            foreach (var line in _feed.Lines.Skip(Math.Max(0, _feed.Lines.Count - 120))) GUILayout.Label(line, Ui.ChatLine);
            GUILayout.EndScrollView();
            GUILayout.BeginHorizontal();
            bool enter = Event.current.type == EventType.KeyDown && (Event.current.keyCode == KeyCode.Return || Event.current.keyCode == KeyCode.KeypadEnter)
                         && GUI.GetNameOfFocusedControl() == "coopChat";
            GUI.SetNextControlName("coopChat");
            _chatInput = GUILayout.TextField(_chatInput, Protocol.MaxChatChars, Ui.TextField);
            if (GUILayout.Button("SEND", Ui.Btn, GUILayout.Width(80), GUILayout.Height(24)) || enter)
            {
                _sessions.SendChat(_chatInput); _chatInput = "";
                if (enter) Event.current.Use();
            }
            GUILayout.EndHorizontal();
        }

        private void ScrollToEnd()
        {
            if (_seenVersion != _feed.Version) { _seenVersion = _feed.Version; _scroll.y = float.MaxValue; }
        }

        private static string Shorten(string s, int max) => string.IsNullOrEmpty(s) || s.Length <= max ? s : s.Substring(0, max - 1) + "…";
    }
}
