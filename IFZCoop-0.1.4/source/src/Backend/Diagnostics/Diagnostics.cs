using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace IFZCoop.Net
{
    /// <summary>
    /// RUN CONNECTION TEST. Read-only: it changes nothing on the PC. Windows-only checks use built-in tools that need no
    /// admin rights. The report never contains passwords. Runs on a worker task; never throws.
    /// </summary>
    public static class Diagnostics
    {
        public static bool IsWindows => Environment.OSVersion.Platform == PlatformID.Win32NT;

        /// <summary>Process names (lower-case, no .exe) of software that commonly filters network traffic.</summary>
        public static readonly Dictionary<string, string> KnownFilterTools = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["nlsvc"] = "NetLimiter", ["nlclientapp"] = "NetLimiter", ["glasswire"] = "GlassWire", ["glasssvc"] = "GlassWire",
            ["simplewall"] = "simplewall", ["tinywall"] = "TinyWall", ["wfc"] = "Windows Firewall Control", ["wfcs"] = "Windows Firewall Control",
            ["portmaster-core"] = "Portmaster", ["portmaster"] = "Portmaster", ["adguard"] = "AdGuard", ["adguardsvc"] = "AdGuard",
            ["killernetworkservice"] = "Killer network software", ["knaservice"] = "Killer network software",
            ["nordvpn"] = "NordVPN", ["nordvpn-service"] = "NordVPN", ["protonvpn"] = "Proton VPN", ["protonvpnservice"] = "Proton VPN",
            ["expressvpn"] = "ExpressVPN", ["expressvpnservice"] = "ExpressVPN", ["cmdagent"] = "Comodo", ["cis"] = "Comodo",
            ["vsmon"] = "ZoneAlarm", ["zatray"] = "ZoneAlarm", ["peerblock"] = "PeerBlock",
            ["ekrn"] = "ESET", ["avp"] = "Kaspersky", ["avastsvc"] = "Avast", ["afwserv"] = "Avast/AVG firewall", ["avgsvc"] = "AVG",
            ["bdagent"] = "Bitdefender", ["vsserv"] = "Bitdefender", ["nortonsecurity"] = "Norton", ["mfefire"] = "McAfee firewall",
        };

        public sealed class HostFacts
        {
            public bool Windows;
            public bool Listening;                          // in-game probe to 127.0.0.1 got a Challenge
            public List<(string ip, bool hamachi, bool inGameOk, string outside)> Own = new List<(string, bool, bool, string)>();
            public bool? OurRuleExists;
            public List<string> BlockRules = new List<string>();           // enabled inbound BLOCK rules on the game exe
            public List<string> BlockAllProfiles = new List<string>();     // profiles with AllowInboundRules = False
            public List<string> ThirdPartySecurity = new List<string>();
            public List<string> FilterTools = new List<string>();
            public bool HamachiUp;
            public int Port;
        }

        public static Task<string> RunAsync(bool hosting, int port, string target, string modVersion, string unused = null, string gameExe = null)
        {
            return Task.Run(() =>
            {
                var sb = new StringBuilder();
                try { Run(sb, hosting, port, (target ?? "").Trim(), modVersion, gameExe); }
                catch (Exception ex) { sb.AppendLine("Connection test crashed: " + ex); }
                return sb.ToString();
            });
        }

        private static void Run(StringBuilder o, bool hosting, int port, string target, string modVersion, string gameExe)
        {
            o.AppendLine($"=== IFZ Co-op connection test — {DateTime.Now:yyyy-MM-dd HH:mm:ss} (read-only, changes nothing) ===");
            o.AppendLine($"Mod {modVersion}, protocol {Protocol.Version}, port {port}, role: {(hosting ? "HOST (hosting now)" : string.IsNullOrEmpty(target) ? "not hosting, no address entered" : "JOINING " + target)}");
            o.AppendLine($"OS: {Environment.OSVersion}");
            var facts = new HostFacts { Windows = IsWindows, Port = port };

            // ---- adapters
            o.AppendLine();
            o.AppendLine("--- Network adapters on this PC ---");
            var myIps = new List<IPAddress>();
            bool hamachiSeen = false;
            try
            {
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    var v4 = ni.GetIPProperties().UnicastAddresses.Select(u => u.Address).Where(a => a.AddressFamily == AddressFamily.InterNetwork).ToList();
                    bool isHamachi = ni.Description.IndexOf("Hamachi", StringComparison.OrdinalIgnoreCase) >= 0 || ni.Name.IndexOf("Hamachi", StringComparison.OrdinalIgnoreCase) >= 0 || v4.Any(NetDiag.IsHamachi);
                    if (ni.OperationalStatus != OperationalStatus.Up && !isHamachi) continue;
                    if (isHamachi) { hamachiSeen = true; if (ni.OperationalStatus == OperationalStatus.Up) facts.HamachiUp = true; }
                    if (ni.OperationalStatus == OperationalStatus.Up) myIps.AddRange(v4);
                    o.AppendLine($"  {(isHamachi ? "[HAMACHI] " : "")}{ni.Name} — {ni.Description} — {ni.OperationalStatus} — {(v4.Count == 0 ? "no IPv4" : string.Join(", ", v4))}");
                }
            }
            catch (Exception ex) { o.AppendLine("  couldn't list adapters: " + ex.Message); }
            if (!hamachiSeen) o.AppendLine("  (no Hamachi adapter found on this PC)");
            else if (!facts.HamachiUp) o.AppendLine("  WARNING: the Hamachi adapter exists but is NOT up — turn Hamachi on.");
            myIps = myIps.Distinct().ToList();

            // ---- Windows facts (read-only)
            if (IsWindows) CollectWindowsFacts(o, facts, gameExe);
            CollectFilterTools(o, facts);

            if (hosting) { HostSection(o, facts, myIps, port); return; }

            if (string.IsNullOrEmpty(target))
            {
                o.AppendLine(); o.AppendLine("--- VERDICT ---");
                o.AppendLine("  Enter the host's address on the JOIN GAME tab (or start hosting) and run the test again.");
                return;
            }
            JoinSection(o, myIps, target, port);
        }

        private static void CollectWindowsFacts(StringBuilder o, HostFacts facts, string gameExe)
        {
            o.AppendLine();
            o.AppendLine("--- Windows network categories ---");
            var prof = RunTool("powershell.exe", "-NoProfile -NonInteractive -Command \"Get-NetConnectionProfile | ForEach-Object { $_.InterfaceAlias + ' : ' + $_.NetworkCategory }\"", 15000);
            o.AppendLine(Indent(prof.output.Length > 0 ? prof.output : "(no output, exit " + prof.exit + ")"));

            o.AppendLine();
            o.AppendLine("--- Windows Firewall (read-only) ---");
            o.AppendLine("  game exe: " + (gameExe ?? "(unknown)"));
            var r = RunTool("powershell.exe", "-NoProfile -NonInteractive -EncodedCommand " + FirewallScripts.Encode(FirewallScripts.InspectScript(gameExe)), 90000);
            bool anyOurs = false;
            foreach (var line in r.output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
            {
                var f = line.Split('|');
                switch (f[0])
                {
                    case "PROFILE" when f.Length >= 5:
                        bool blockAll = f[4].Equals("False", StringComparison.OrdinalIgnoreCase);
                        if (blockAll && f[2].Equals("True", StringComparison.OrdinalIgnoreCase)) facts.BlockAllProfiles.Add(f[1]);
                        o.AppendLine($"  profile {f[1]}: firewall {(f[2] == "True" ? "ON" : "OFF")}, default inbound {f[3]}, allow-rules honoured: {f[4]}{(blockAll ? "  <<< 'Block all incoming connections' is ON: every allow rule is ignored on this profile" : "")}");
                        break;
                    case "RULE" when f.Length >= 7:
                        bool isBlock = f[2].Equals("Block", StringComparison.OrdinalIgnoreCase) && f[3].Equals("True", StringComparison.OrdinalIgnoreCase) && f[1].Equals("Inbound", StringComparison.OrdinalIgnoreCase);
                        if (isBlock) facts.BlockRules.Add($"'{f[5]}' (profiles {f[4]})");
                        o.AppendLine($"  {(isBlock ? "BLOCK >>> " : "")}rule on game exe: {f[1]} {f[2]}, enabled {f[3]}, profiles {f[4]}, '{f[5]}'{(f[6].Length > 0 ? " [group " + f[6] + "]" : "")}");
                        break;
                    case "OURS" when f.Length >= 8:
                        anyOurs = true;
                        o.AppendLine($"  co-op rule: '{f[5]}' {f[1]} {f[2]}, enabled {f[3]}, profiles {f[4]}, port {f[6]}, remote {f[7]}");
                        break;
                    case "AV" when f.Length >= 2:
                    case "FW" when f.Length >= 2:
                        o.AppendLine($"  {(f[0] == "AV" ? "antivirus" : "firewall product")}: {f[1]}");
                        if (f[1].IndexOf("Defender", StringComparison.OrdinalIgnoreCase) < 0) facts.ThirdPartySecurity.Add(f[1].Trim());
                        break;
                    case "ERR":
                        o.AppendLine("  (couldn't read some firewall data: " + string.Join("|", f.Skip(1)) + ")");
                        break;
                }
            }
            if (r.exit == -1 && r.output.StartsWith("(")) o.AppendLine("  " + r.output);
            facts.OurRuleExists = anyOurs;
            if (!anyOurs) o.AppendLine("  no co-op rule from IFZ Co-op 0.1.4 yet (host: ADD CO-OP FIREWALL RULE)");
            facts.ThirdPartySecurity = facts.ThirdPartySecurity.Distinct().ToList();
        }

        private static void CollectFilterTools(StringBuilder o, HostFacts facts)
        {
            try
            {
                foreach (var p in Process.GetProcesses())
                {
                    string n; try { n = p.ProcessName; } catch { continue; } finally { p.Dispose(); }
                    if (KnownFilterTools.TryGetValue(n, out var label)) facts.FilterTools.Add(label);
                }
            }
            catch { }
            facts.FilterTools = facts.FilterTools.Distinct().ToList();
            o.AppendLine();
            o.AppendLine("--- Running software that often filters network traffic ---");
            o.AppendLine(facts.FilterTools.Count == 0 ? "  none of the known ones (NetLimiter, GlassWire, simplewall, TinyWall, Windows Firewall Control, Portmaster, AdGuard, VPN kill switches, third-party antivirus firewalls…)" : "  " + string.Join(", ", facts.FilterTools));
        }

        private static void HostSection(StringBuilder o, HostFacts facts, List<IPAddress> myIps, int port)
        {
            o.AppendLine();
            o.AppendLine("--- Does this PC's co-op host answer? (inside the game, then from a separate process) ---");
            var lo = NetDiag.ProbeCoop(IPAddress.Loopback, port, 3000, 5000);
            facts.Listening = lo.ChallengeReceived;
            o.AppendLine($"  127.0.0.1:{port} in game → {lo}");
            foreach (var ip in myIps)
            {
                var p = NetDiag.ProbeCoop(ip, port, 3000, 5000);
                string outside = IsWindows ? RunTool("powershell.exe", "-NoProfile -NonInteractive -EncodedCommand " + FirewallScripts.Encode(FirewallScripts.OutsideProbeScript(ip.ToString(), port)), 15000).output.Trim() : "n/a";
                facts.Own.Add((ip.ToString(), NetDiag.IsHamachi(ip), p.Tcp.Outcome == NetDiag.TcpOutcome.Connected, outside));
                o.AppendLine($"  {ip}:{port}{(NetDiag.IsHamachi(ip) ? " (Hamachi)" : "")} in game → {p}");
                if (IsWindows) o.AppendLine($"  {ip}:{port}{(NetDiag.IsHamachi(ip) ? " (Hamachi)" : "")} from outside the game (PowerShell) → {outside}");
            }
            o.AppendLine();
            o.AppendLine("--- VERDICT ---");
            foreach (var line in HostVerdict(facts)) o.AppendLine("  " + line);
        }

        /// <summary>Host verdict: main finding first, then other findings. Doesn't assume Windows Firewall is the cause.</summary>
        public static List<string> HostVerdict(HostFacts f)
        {
            var lines = new List<string>();
            var failed = f.Own.Where(x => !x.inGameOk).ToList();
            if (!f.Listening)
                lines.Add($"NOT HOSTING: nothing answers as a co-op host on port {f.Port}. Press HOST, or check another program isn't using the port.");
            else if (failed.Count > 0)
            {
                string addrs = string.Join(", ", failed.Select(x => x.ip + (x.hamachi ? " (Hamachi)" : "")));
                bool outsideOk = failed.Any(x => x.outside.StartsWith("CONNECTED"));
                bool outsideFail = failed.Any(x => x.outside.StartsWith("TIMEOUT") || x.outside.StartsWith("FAILED"));
                string tools = f.FilterTools.Concat(f.ThirdPartySecurity).Distinct().ToList() is var t && t.Count > 0 ? $" Running/installed now: {string.Join(", ", t)}." : " None of the known filtering programs was detected; check the system tray and installed programs.";
                if (outsideOk)
                    lines.Add($"BLOCKED FOR THE GAME ONLY: other programs can reach port {f.Port} on {addrs}, but the game's own connections can't. Something filters traffic per application, e.g. a third-party firewall, network-filtering or VPN software.{tools}");
                else if (outsideFail)
                    lines.Add($"BLOCKED FOR ALL PROGRAMS: connections from this PC to its own address(es) {addrs} on port {f.Port} are dropped, even from outside the game. Windows Firewall normally doesn't filter a PC's connections to itself, so this usually points to network-filtering software or a driver (VPN, network optimiser, third-party firewall).{tools}");
                else
                    lines.Add($"BLOCKED: the game answers on 127.0.0.1 but not on {addrs}. Something on this PC filters these connections.{tools}");
            }
            else
                lines.Add($"READY: the co-op host answers on every address of this PC (127.0.0.1 and {string.Join(", ", f.Own.Select(x => x.ip))}). Note: this self-test can't prove that OTHER PCs get through; Windows Firewall applies to them, not to this self-test.");

            if (f.BlockAllProfiles.Count > 0)
                lines.Add($"FINDING: 'Block all incoming connections, including those in the list of allowed apps' is ON for: {string.Join(", ", f.BlockAllProfiles)}. Every allow rule is ignored there. An administrator can turn it off in Windows Security > Firewall & network protection > (network) > Incoming connections.");
            if (f.BlockRules.Count > 0)
                lines.Add($"FINDING: Windows Firewall has enabled inbound BLOCK rule(s) for this game: {string.Join("; ", f.BlockRules)}. Block rules win over allow rules. The mod does not delete them; an administrator can review them in Windows Defender Firewall > Advanced settings > Inbound Rules.");
            if (f.Windows && f.OurRuleExists == false && f.Listening)
                lines.Add("FINDING: no IFZ Co-op firewall rule. Other PCs may be blocked by Windows Firewall even though this self-test passes. Press ADD CO-OP FIREWALL RULE.");
            if (!f.HamachiUp && !f.Own.Any(x => x.hamachi))
                lines.Add("NOTE: Hamachi isn't up on this PC. Give your friend a LAN address, or turn Hamachi on.");
            if (lines.Count == 1 && lines[0].StartsWith("READY"))
                lines.Add($"Give your friend {string.Join(" or ", f.Own.Where(x => x.hamachi).Select(x => x.ip).DefaultIfEmpty(string.Join(", ", f.Own.Select(x => x.ip))))}, port {f.Port}. If they still can't connect, ask them to run the test with your address.");
            return lines;
        }

        private static void JoinSection(StringBuilder o, List<IPAddress> myIps, string target, int port)
        {
            o.AppendLine();
            o.AppendLine($"--- Reaching {target} ---");
            var addrs = NetDiag.Resolve(target, out string resolveErr);
            if (addrs.Length == 0)
            {
                o.AppendLine("  couldn't resolve the address: " + resolveErr);
                o.AppendLine(); o.AppendLine("--- VERDICT ---"); o.AppendLine("  The address is not valid. Copy it exactly from the host's window (e.g. 25.x.x.x).");
                return;
            }
            var addr = addrs[0];
            bool self = myIps.Any(a => a.Equals(addr)) || IPAddress.IsLoopback(addr);
            var from = NetDiag.RouteFrom(addr, port);
            o.AppendLine($"  address: {addr}{(NetDiag.IsHamachi(addr) ? " (Hamachi)" : "")}{(self ? "  <-- THIS IS YOUR OWN PC" : "")}");
            o.AppendLine($"  Windows would send from: {(from?.ToString() ?? "NO ROUTE")}{(NetDiag.IsHamachi(from) ? " (Hamachi)" : "")}");

            bool? pingOk = null;
            if (IsWindows)
            {
                var ping = RunTool("ping", $"-n 3 -w 1500 {addr}", 15000);
                pingOk = ping.output.IndexOf("TTL=", StringComparison.OrdinalIgnoreCase) >= 0;
                o.AppendLine("  ping (the host may block ping even when co-op works):");
                o.AppendLine(Indent(string.Join("\n", ping.output.Split('\n').Where(l => l.Trim().Length > 0).Take(8))));
            }
            else
            {
                try { using (var p = new Ping()) { var r = p.Send(addr, 1500); pingOk = r.Status == IPStatus.Success; o.AppendLine($"  ping: {r.Status} {r.RoundtripTime} ms"); } }
                catch (Exception ex) { o.AppendLine("  ping: not available (" + ex.GetBaseException().Message + ")"); }
            }

            var probe = NetDiag.ProbeCoop(addr, port, Protocol.ConnectTimeoutMs, 5000);
            o.AppendLine($"  co-op port {port}: {probe}");
            o.AppendLine();
            o.AppendLine("--- VERDICT ---");
            o.AppendLine("  " + NetDiag.Verdict(self, addr, from, pingOk, probe, port));
        }

        private static string Indent(string s) => string.Join("\n", (s ?? "").Replace("\r", "").Split('\n').Where(l => l.Trim().Length > 0).Select(l => "    " + l.TrimEnd()));

        /// <summary>Run a built-in tool and capture its output (no window, no admin).</summary>
        private static (int exit, string output) RunTool(string file, string args, int timeoutMs)
        {
            try
            {
                var psi = new ProcessStartInfo(file, args) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
                using (var p = Process.Start(psi))
                {
                    var outTask = p.StandardOutput.ReadToEndAsync();
                    var errTask = p.StandardError.ReadToEndAsync();
                    if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } return (-1, "(timed out)"); }
                    string all = outTask.Result + (errTask.Result.Trim().Length > 0 ? "\n" + errTask.Result : "");
                    return (p.ExitCode, all.Replace("\r", "").Trim());
                }
            }
            catch (Exception ex) { return (-1, $"(couldn't run {file}: {ex.Message})"); }
        }
    }
}
