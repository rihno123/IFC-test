using System;
using System.Diagnostics;
using System.IO;
using BepInEx;
using IFZCoop.Net;

namespace IFZCoop.Game
{
    /// <summary>BepInEx entry point: wires logging, config and the controllers, then forwards Unity callbacks.</summary>
    [BepInPlugin(Guid, "IFZ Co-op", Version)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string Guid = "ifzcoop.multiplayer";
        public const string Version = "0.1.4";

        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private CoopConfig _cfg;
        private StatusFeed _feed;
        private GameLifecycle _game;
        private SessionController _sessions;
        private SaveSyncController _saves;
        private DiagnosticsController _diag;
        private CoopWindow _window;
        private string _workDir;

        private void Awake()
        {
            string logDir = Path.Combine(Paths.BepInExRootPath, "IFZCoop");
            FileLog.Open(Path.Combine(logDir, "IFZCoop.log"));
            Log.Info = s => { Logger.LogInfo(s); FileLog.Write("INFO ", s); };
            Log.Warn = s => { Logger.LogWarning(s); FileLog.Write("WARN ", s); };
            Log.Error = s => { Logger.LogError(s); FileLog.Write("ERROR", s); };

            _workDir = Path.Combine(logDir, "temp");
            CleanWorkDir(_workDir);

            _cfg = new CoopConfig(Config);
            _feed = new StatusFeed();
            _game = new GameLifecycle();
            _sessions = new SessionController(_cfg, _feed, _workDir, Version);
            _saves = new SaveSyncController(_sessions, _feed, _cfg, _game);
            _diag = new DiagnosticsController(_feed, _sessions, _cfg, logDir, _workDir, Version);
            _window = new CoopWindow(_cfg, _feed, _game, _sessions, _saves, _diag, Version);

            Log.Info($"IFZ Co-op {Version} (protocol {Protocol.Version}) loaded. Press {_cfg.ToggleKey} for the co-op window. " +
                     $"Local IPv4: {string.Join(", ", _sessions.LocalIps)}. Log: {FileLog.Path}. Game exe: {_diag.GameExe ?? "(unknown)"}");
        }

        private void Update()
        {
            try
            {
                _game.Update();
                _sessions.Update(_clock.ElapsedMilliseconds);
                _saves.Update();
                _diag.Update();
            }
            catch (Exception ex) { Log.Error("[plugin] update failed: " + ex); }
        }

        private void OnGUI() => _window?.OnGUI();

        private void OnDestroy() { _sessions?.Dispose(); FileLog.Close(); }
        private void OnApplicationQuit() { _sessions?.Dispose(); FileLog.Close(); }

        /// <summary>Removes leftover transfer files from a previous session (crash, kill).</summary>
        private static void CleanWorkDir(string dir)
        {
            try
            {
                if (!Directory.Exists(dir)) return;
                foreach (var f in Directory.GetFiles(dir, "*.pack")) { try { File.Delete(f); } catch { } }
                foreach (var f in Directory.GetFiles(dir, "firewall-result.txt")) { try { File.Delete(f); } catch { } }
            }
            catch { }
        }
    }
}
