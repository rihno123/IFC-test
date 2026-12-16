using BepInEx.Configuration;
using IFZCoop.Net;
using UnityEngine;

namespace IFZCoop.Game
{
    /// <summary>All BepInEx config entries (BepInEx/config/ifzcoop.multiplayer.cfg). No passwords are stored.</summary>
    internal sealed class CoopConfig
    {
        private readonly ConfigEntry<string> _name, _lastAddress, _toggleKey;
        private readonly ConfigEntry<int> _port, _maxPlayers;
        private readonly ConfigEntry<bool> _autoLoad, _firewallPublic;

        public CoopConfig(ConfigFile cfg)
        {
            _name = cfg.Bind("General", "PlayerName", System.Environment.UserName ?? "Player", "Name shown to other players.");
            _autoLoad = cfg.Bind("General", "AutoLoadReceivedSave", true, "Load the host's save automatically when it arrives (only on the main menu).");
            _toggleKey = cfg.Bind("General", "ToggleKey", "F8", "Key that opens/closes the co-op window (Unity KeyCode name).");
            _port = cfg.Bind("Network", "Port", Protocol.DefaultPort, "TCP port. Host and joiners must use the same one.");
            _maxPlayers = cfg.Bind("Network", "MaxPlayers", 4, "Maximum players including the host (2-8).");
            _lastAddress = cfg.Bind("Network", "LastAddress", "", "Last address you joined.");
            _firewallPublic = cfg.Bind("Network", "FirewallRuleIncludesPublicNetworks", false, "If true, ADD CO-OP FIREWALL RULE also covers networks Windows classifies as Public. Leave false unless your Hamachi/LAN network is Public.");
        }

        public string PlayerName { get => _name.Value; set => _name.Value = value; }
        public bool AutoLoad => _autoLoad.Value;
        public int Port { get => _port.Value; set => _port.Value = value; }
        public int MaxPlayers { get => Mathf.Clamp(_maxPlayers.Value, 2, Protocol.MaxPlayers); set => _maxPlayers.Value = value; }
        public string LastAddress { get => _lastAddress.Value; set => _lastAddress.Value = value; }
        public bool FirewallIncludesPublic { get => _firewallPublic.Value; set => _firewallPublic.Value = value; }
        public KeyCode ToggleKey => System.Enum.TryParse(_toggleKey.Value, true, out KeyCode k) ? k : KeyCode.F8;
    }
}
