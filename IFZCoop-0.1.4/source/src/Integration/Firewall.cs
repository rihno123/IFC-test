using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using IFZCoop.Net;

namespace IFZCoop.Game
{
    /// <summary>
    /// Runs the firewall scripts (see <see cref="FirewallScripts"/>) through the normal Windows admin prompt.
    /// ADD creates the mod's own narrowly scoped allow rules; REMOVE deletes only the mod's own rules.
    /// Nothing else on the PC is changed, and nothing happens unless the user approves the prompt.
    /// </summary>
    internal static class Firewall
    {
        public static bool Supported => Environment.OSVersion.Platform == PlatformID.Win32NT;

        public static Task<(bool ok, string message)> AddAsync(int port, string gameExe, bool includePublic, string workDir)
        {
            if (string.IsNullOrEmpty(gameExe))
                return Task.FromResult((false, "Couldn't find the game's .exe, so no program-scoped rule can be made. See docs/KNOWN_ISSUES.md for the manual rule."));
            string scope = "LocalSubnet";
            return RunElevated(workDir, file => FirewallScripts.AddScript(port, gameExe, includePublic, scope, file), r =>
                $"Firewall rule added: this game may accept TCP {port} (and ping) from your local subnet / Hamachi / ZeroTier, on {FirewallScripts.Profiles(includePublic)} networks. Remove it any time with REMOVE CO-OP FIREWALL RULES.");
        }

        public static Task<(bool ok, string message)> RemoveAsync(string workDir)
        {
            return RunElevated(workDir, FirewallScripts.RemoveScript, r =>
                r == "0" ? "There were no IFZ Co-op firewall rules to remove." : $"Removed {r} IFZ Co-op firewall rule(s). Nothing else was changed.");
        }

        private static Task<(bool ok, string message)> RunElevated(string workDir, Func<string, string> script, Func<string, string> onOk)
        {
            return Task.Run(() =>
            {
                if (!Supported) return (false, "This only works on Windows.");
                string resultFile = Path.Combine(workDir, "firewall-result.txt");
                try
                {
                    Directory.CreateDirectory(workDir);
                    if (File.Exists(resultFile)) File.Delete(resultFile);
                    var psi = new ProcessStartInfo("powershell.exe",
                        "-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -EncodedCommand " + FirewallScripts.Encode(script(resultFile)))
                    {
                        UseShellExecute = true,
                        Verb = "runas",
                        WindowStyle = ProcessWindowStyle.Hidden,
                    };
                    using (var p = Process.Start(psi))
                    {
                        if (p == null) return (false, "Windows didn't start the firewall command.");
                        if (!p.WaitForExit(90000)) return (false, "The firewall command didn't finish within 90 s.");
                    }
                    if (!File.Exists(resultFile)) return (false, "The firewall command ran but reported nothing.");
                    string r = File.ReadAllText(resultFile).Trim().TrimStart('﻿');
                    Log.Info("[firewall] result: " + r);
                    var f = r.Split(new[] { '|' }, 2);
                    return f[0] == "ok" ? (true, onOk(f.Length > 1 ? f[1] : "")) : (false, "The firewall command failed: " + (f.Length > 1 ? f[1] : r));
                }
                catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
                {
                    return (false, "Cancelled at the Windows admin prompt; nothing was changed.");
                }
                catch (Exception ex)
                {
                    Log.Error("[firewall] failed: " + ex);
                    return (false, "Couldn't run the firewall command: " + ex.Message);
                }
                finally { try { File.Delete(resultFile); } catch { } }
            });
        }
    }
}
