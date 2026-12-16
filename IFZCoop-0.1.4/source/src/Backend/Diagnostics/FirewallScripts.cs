using System;
using System.Text;

namespace IFZCoop.Net
{
    /// <summary>
    /// PowerShell for the firewall features. Policy (0.1.4):
    /// - The mod never deletes, disables or edits rules it didn't create, and never turns security products off.
    /// - ADD creates narrowly scoped inbound ALLOW rules only: this game's .exe AND TCP on the co-op port AND the chosen
    ///   network profiles AND remote addresses in the local subnet (covers LAN, Hamachi 25.0.0.0/8, ZeroTier). A ping
    ///   rule is scoped the same way. All rules are in the group "IFZ Co-op".
    /// - REMOVE deletes only that group, plus the three exact rule names created by 0.1.1–0.1.3.
    /// - INSPECT is read-only and reports anything that could block the game, for an administrator to review.
    /// Passed via -EncodedCommand so paths with spaces, brackets or quotes are safe.
    /// </summary>
    public static class FirewallScripts
    {
        public const string Group = "IFZ Co-op";
        public const string RulePrefix = "IFZ Co-op";
        /// <summary>Exact names created by 0.1.1–0.1.3 (ours, safe to remove).</summary>
        public static readonly string[] LegacyRuleNames = { "IFZ Co-op", "IFZ Co-op ping", "IFZ Co-op game" };

        public static string Encode(string script) => Convert.ToBase64String(Encoding.Unicode.GetBytes(script));

        /// <summary>PowerShell single-quoted literal.</summary>
        public static string Q(string s) => "'" + (s ?? "").Replace("'", "''") + "'";

        public static string Profiles(bool includePublic) => includePublic ? "Domain,Private,Public" : "Domain,Private";

        private static string RemoveOursBlock() =>
$@"  Get-NetFirewallRule -Group {Q(Group)} -ErrorAction SilentlyContinue | Remove-NetFirewallRule
  foreach ($n in @({string.Join(", ", Array.ConvertAll(LegacyRuleNames, Q))})) {{ Get-NetFirewallRule -DisplayName $n -ErrorAction SilentlyContinue | Where-Object {{ -not $_.Group }} | Remove-NetFirewallRule }}";

        /// <summary>Elevated. Writes "ok|created" or "err|message" to <paramref name="resultFile"/>.</summary>
        public static string AddScript(int port, string gameExe, bool includePublic, string remoteAddress, string resultFile) =>
$@"$ErrorActionPreference = 'Stop'
$exe = {Q(gameExe)}
$out = {Q(resultFile)}
try {{
  if (-not $exe -or -not (Test-Path -LiteralPath $exe)) {{ throw 'game .exe not found: ' + $exe }}
{RemoveOursBlock()}
  New-NetFirewallRule -DisplayName {Q($"{RulePrefix} (TCP {port})")} -Group {Q(Group)} -Description 'Created by the IFZ Co-op mod. Remove with REMOVE CO-OP FIREWALL RULES.' -Direction Inbound -Action Allow -Program $exe -Protocol TCP -LocalPort {port} -Profile {Profiles(includePublic)} -RemoteAddress {remoteAddress} | Out-Null
  New-NetFirewallRule -DisplayName {Q($"{RulePrefix} (ping)")} -Group {Q(Group)} -Description 'Created by the IFZ Co-op mod (lets the connection test ping this PC).' -Direction Inbound -Action Allow -Protocol ICMPv4 -IcmpType 8 -Profile {Profiles(includePublic)} -RemoteAddress {remoteAddress} | Out-Null
  Set-Content -LiteralPath $out -Value 'ok|2' -Encoding UTF8
}} catch {{
  Set-Content -LiteralPath $out -Value ('err|' + $_.Exception.Message) -Encoding UTF8
}}
";

        /// <summary>Elevated. Removes only rules created by this mod. Writes "ok|removedCount" or "err|message".</summary>
        public static string RemoveScript(string resultFile) =>
$@"$ErrorActionPreference = 'Stop'
$out = {Q(resultFile)}
try {{
  $before = @(Get-NetFirewallRule -Group {Q(Group)} -ErrorAction SilentlyContinue).Count + @(Get-NetFirewallRule -DisplayName @({string.Join(", ", Array.ConvertAll(LegacyRuleNames, Q))}) -ErrorAction SilentlyContinue | Where-Object {{ -not $_.Group }}).Count
{RemoveOursBlock()}
  Set-Content -LiteralPath $out -Value ('ok|' + $before) -Encoding UTF8
}} catch {{
  Set-Content -LiteralPath $out -Value ('err|' + $_.Exception.Message) -Encoding UTF8
}}
";

        /// <summary>
        /// Read-only, no admin. Output lines:
        ///   PROFILE|name|enabled|defaultInbound|allowInboundRules
        ///   RULE|direction|action|enabled|profiles|displayName|group      (rules attached to the game's .exe)
        ///   OURS|direction|action|enabled|profiles|displayName|localPort|remoteAddress
        ///   AV|name   FW|name   ERR|message
        /// </summary>
        public static string InspectScript(string gameExe) =>
$@"$ErrorActionPreference = 'SilentlyContinue'
$exe = {Q(gameExe)}
Get-NetFirewallProfile | ForEach-Object {{ 'PROFILE|' + $_.Name + '|' + $_.Enabled + '|' + $_.DefaultInboundAction + '|' + $_.AllowInboundRules }}
try {{
  if ($exe) {{
    Get-NetFirewallApplicationFilter | Where-Object {{ $_.Program -eq $exe }} | Get-NetFirewallRule | ForEach-Object {{ 'RULE|' + $_.Direction + '|' + $_.Action + '|' + $_.Enabled + '|' + $_.Profile + '|' + $_.DisplayName + '|' + $_.Group }}
  }}
  Get-NetFirewallRule -Group {Q(Group)} | ForEach-Object {{
    $pf = $_ | Get-NetFirewallPortFilter; $af = $_ | Get-NetFirewallAddressFilter
    'OURS|' + $_.Direction + '|' + $_.Action + '|' + $_.Enabled + '|' + $_.Profile + '|' + $_.DisplayName + '|' + $pf.LocalPort + '|' + ($af.RemoteAddress -join ',')
  }}
}} catch {{ 'ERR|' + $_.Exception.Message }}
Get-CimInstance -Namespace root/SecurityCenter2 -ClassName AntiVirusProduct | ForEach-Object {{ 'AV|' + $_.displayName }}
Get-CimInstance -Namespace root/SecurityCenter2 -ClassName FirewallProduct | ForEach-Object {{ 'FW|' + $_.displayName }}
";

        /// <summary>Read-only, no admin: can a process OUTSIDE the game reach the port on this address?</summary>
        public static string OutsideProbeScript(string address, int port) =>
$@"$ErrorActionPreference = 'SilentlyContinue'
$c = New-Object System.Net.Sockets.TcpClient
try {{
  $t = $c.BeginConnect({Q(address)}, {port}, $null, $null)
  if ($t.AsyncWaitHandle.WaitOne(3000)) {{ try {{ $c.EndConnect($t); 'CONNECTED' }} catch {{ 'FAILED|' + $_.Exception.InnerException.Message }} }} else {{ 'TIMEOUT' }}
}} finally {{ $c.Close() }}
";
    }
}
