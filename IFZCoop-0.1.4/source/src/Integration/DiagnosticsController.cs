using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using IFZCoop.Net;
using UnityEngine;

namespace IFZCoop.Game
{
    /// <summary>Connection test, copy/open logs, and the mod's own firewall rules (add/remove). Main thread only.</summary>
    internal sealed class DiagnosticsController
    {
        private readonly StatusFeed _feed;
        private readonly SessionController _sessions;
        private readonly CoopConfig _cfg;
        private readonly string _logDir, _workDir;
        private readonly string _modVersion;
        private Task<string> _test;
        private Task<(bool ok, string message)> _firewall;

        public string GameExe { get; }
        public string LastReport { get; private set; }
        public bool Testing => _test != null;
        public bool FirewallBusy => _firewall != null;

        public DiagnosticsController(StatusFeed feed, SessionController sessions, CoopConfig cfg, string logDir, string workDir, string modVersion)
        {
            _feed = feed; _sessions = sessions; _cfg = cfg; _logDir = logDir; _workDir = workDir; _modVersion = modVersion;
            GameExe = FindGameExe();
        }

        public void RunTest(string joinTarget, int port)
        {
            if (_test != null) return;
            bool hosting = _sessions.Hosting;
            string target = hosting ? "" : (joinTarget ?? "");
            _feed.Set(hosting ? "Running connection test for this PC as host (takes up to ~30 s)…" : string.IsNullOrWhiteSpace(target) ? "Running connection test…" : $"Running connection test to {target.Trim()} (takes up to ~20 s)…");
            _test = Diagnostics.RunAsync(hosting, port, target, _modVersion, null, GameExe);
        }

        public void AddFirewallRule(int port)
        {
            if (_firewall != null) return;
            _feed.Set("Waiting for the Windows admin prompt…");
            _firewall = Firewall.AddAsync(port, GameExe, _cfg.FirewallIncludesPublic, _workDir);
        }

        public void RemoveFirewallRules()
        {
            if (_firewall != null) return;
            _feed.Set("Waiting for the Windows admin prompt…");
            _firewall = Firewall.RemoveAsync(_workDir);
        }

        public void Update()
        {
            if (_firewall != null && _firewall.IsCompleted)
            {
                var r = _firewall.IsFaulted ? (false, "Firewall command failed: " + _firewall.Exception?.GetBaseException().Message) : _firewall.Result;
                _firewall = null;
                _feed.Set(r.Item2, r.Item1 ? Tone.Good : Tone.Bad);
            }
            if (_test != null && _test.IsCompleted)
            {
                var t = _test; _test = null;
                LastReport = t.IsFaulted ? "Connection test failed: " + t.Exception?.GetBaseException().Message : t.Result;
                Log.Info("[test]\n" + LastReport);
                try { Directory.CreateDirectory(_logDir); File.WriteAllText(Path.Combine(_logDir, "IFZCoop-connection-test.txt"), LastReport); } catch { }
                foreach (var line in LastReport.Replace("\r", "").Split('\n')) if (line.Trim().Length > 0) _feed.Add(line);
                string verdict = LastReport.Split('\n').SkipWhile(l => !l.Contains("--- VERDICT ---")).Skip(1).FirstOrDefault()?.Trim() ?? "Connection test finished — see the log box.";
                bool good = verdict.StartsWith("SUCCESS") || verdict.StartsWith("READY");
                _feed.Set(verdict, good ? Tone.Good : Tone.Bad, log: false);
            }
        }

        public void CopyReport()
        {
            string text = LastReport ?? string.Join("\n", _feed.Lines);
            try { GUIUtility.systemCopyBuffer = text; _feed.Set("Copied to the clipboard. Paste it to whoever is helping you.", Tone.Good, log: false); }
            catch (Exception ex) { _feed.Set("Couldn't copy: " + ex.Message, Tone.Bad); }
        }

        public void OpenLogFolder()
        {
            try
            {
                Directory.CreateDirectory(_logDir);
                if (Firewall.Supported) Process.Start("explorer.exe", "\"" + _logDir + "\"");
                else Application.OpenURL("file://" + _logDir);
                _feed.Set("Opened " + _logDir + ". Send IFZCoop.log (and IFZCoop-connection-test.txt).", Tone.Good, log: false);
            }
            catch (Exception ex) { _feed.Set("Couldn't open the folder: " + ex.Message + ". It's at " + _logDir, Tone.Bad); }
        }

        private static string FindGameExe()
        {
            try
            {
                string p = Process.GetCurrentProcess().MainModule?.FileName;
                if (!string.IsNullOrEmpty(p) && File.Exists(p)) return p;
            }
            catch { }
            try
            {
                string data = Application.dataPath;
                if (data.EndsWith("_Data")) { string exe = data.Substring(0, data.Length - 5) + ".exe"; if (File.Exists(exe)) return Path.GetFullPath(exe); }
            }
            catch { }
            return null;
        }
    }
}
