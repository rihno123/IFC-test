using System; using System.Collections.Generic; using System.Diagnostics; using System.IO; using System.Linq; using System.Net; using System.Net.Sockets; using System.Text; using System.Threading;
using IFZCoop.Net;

static partial class T
{
    static int pass, fail;
    static readonly Stopwatch Clock = Stopwatch.StartNew();
    static string Tmp => Path.Combine(Path.GetTempPath(), "ifzcoop-tests");
    const string Ver = "0.1.0";

    static void Check(string name, bool ok, string detail = "") { if (ok) pass++; else fail++; Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {name}{(!string.IsNullOrEmpty(detail) ? "  — " + detail : "")}"); }
    static void Run(string name, Action a) { Console.WriteLine("[" + name + "]"); try { a(); } catch (Exception ex) { fail++; Console.WriteLine("  FAIL  threw " + ex); } }

    static int FreePort() { var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); int p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p; }

    static HostSession NewHost(out int port, string password = "", int max = 4)
    {
        port = FreePort();
        var h = new HostSession(port, "HostGuy", password, Ver, max, Path.Combine(Tmp, "host-" + Guid.NewGuid().ToString("N")));
        h.Start();
        return h;
    }
    static ClientSession NewClient(int port, string name = "Friend", string password = "", string ver = Ver, string host = "127.0.0.1")
    {
        var c = new ClientSession(host, port, name, password, ver, Path.Combine(Tmp, "dl-" + Guid.NewGuid().ToString("N")));
        c.Connect();
        return c;
    }
    static bool Pump(Func<bool> until, int timeoutMs, HostSession h, params ClientSession[] cs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            h?.Poll(Clock.ElapsedMilliseconds);
            foreach (var c in cs) c.Poll();
            if (until()) return true;
            Thread.Sleep(5);
        }
        return until();
    }

    static string MakeSave(string name, int bigBytes)
    {
        string dir = Path.Combine(Tmp, "saves-src", name);
        Directory.CreateDirectory(Path.Combine(dir, "MapData", "Terrain"));
        var rng = new Random(name.GetHashCode());
        void W(string rel, int n) { var b = new byte[n]; rng.NextBytes(b); File.WriteAllBytes(Path.Combine(dir, rel), b); }
        W("CompressedData.zip", bigBytes); W("info.json", 900); W("screenshotMiniature.jpg", 40000);
        W(Path.Combine("MapData", "Terrain", "tile_0_0.bin"), 300000); W(Path.Combine("MapData", "roads.dat"), 0);
        return dir;
    }
    static bool SameTree(string a, string b)
    {
        var fa = Directory.GetFiles(a, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(a, f)).OrderBy(x => x).ToList();
        var fb = Directory.GetFiles(b, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(b, f)).OrderBy(x => x).ToList();
        return fa.SequenceEqual(fb) && fa.All(r => File.ReadAllBytes(Path.Combine(a, r)).SequenceEqual(File.ReadAllBytes(Path.Combine(b, r))));
    }

    static int Main()
    {
        Log.Error = s => Console.WriteLine("    [error] " + s.Split('\n')[0]);
        if (Directory.Exists(Tmp)) Directory.Delete(Tmp, true);

        Run("1 join without password, both see the player list", () =>
        {
            var h = NewHost(out int port); var c = NewClient(port);
            bool ok = Pump(() => c.State == ClientState.Joined && c.Players.Count == 2, 5000, h, c);
            Check("client joined", ok, c.CloseReason);
            Check("host lists 2 players", h.Players.Count == 2 && h.Players[1].Name == "Friend");
            Check("client got an id > 1", c.LocalId > 1);
            c.Disconnect(); bool gone = Pump(() => h.Players.Count == 1, 3000, h, c);
            Check("host sees the player leave", gone);
            h.Dispose();
        });

        Run("2 password", () =>
        {
            var h = NewHost(out int port, "hunter2");
            var bad = NewClient(port, password: "wrong");
            Pump(() => bad.State == ClientState.Closed, 5000, h, bad);
            Check("wrong password refused", bad.Rejected == RejectReason.WrongPassword, bad.CloseReason);
            var none = NewClient(port);
            Pump(() => none.State == ClientState.Closed, 5000, h, none);
            Check("missing password refused", none.Rejected == RejectReason.WrongPassword, none.CloseReason);
            var good = NewClient(port, password: "hunter2");
            Check("right password joins", Pump(() => good.State == ClientState.Joined, 5000, h, good), good.CloseReason);
            h.Dispose();
        });

        Run("3 version mismatch and full server", () =>
        {
            var h = NewHost(out int port, max: 2);
            var old = NewClient(port, ver: "0.0.9");
            Pump(() => old.State == ClientState.Closed, 5000, h, old);
            Check("different mod version refused with a clear reason", old.Rejected == RejectReason.ModVersionMismatch && old.CloseReason.Contains("0.1.0"), old.CloseReason);
            var a = NewClient(port, "A"); Pump(() => a.State == ClientState.Joined, 5000, h, a);
            var b = NewClient(port, "B"); Pump(() => b.State == ClientState.Closed, 5000, h, a, b);
            Check("2-player server refuses a 3rd", b.Rejected == RejectReason.Full, b.CloseReason);
            Check("first player unaffected", a.State == ClientState.Joined);
            h.Dispose();
        });

        Run("4 chat both ways, rich text stripped", () =>
        {
            var h = NewHost(out int port); var c = NewClient(port, "<b>Bob</b>");
            Pump(() => c.State == ClientState.Joined, 5000, h, c);
            var hostGot = new List<string>(); var clientGot = new List<string>();
            h.ChatReceived += (p, t) => hostGot.Add(p.Name + ": " + t);
            c.ChatReceived += (p, t) => clientGot.Add(p.Name + ": " + t);
            c.SendChat("hello <size=99>host</size>"); h.SendChat("hi friend");
            Pump(() => hostGot.Count >= 2 && clientGot.Count >= 2, 3000, h, c);
            Check("host got client's message", hostGot.Contains("bBob/b: hello size=99host/size"), string.Join(" | ", hostGot));
            Check("client got both messages", clientGot.Contains("HostGuy: hi friend") && clientGot.Any(x => x.StartsWith("bBob/b:")), string.Join(" | ", clientGot));
            h.Dispose();
        });

        Run("5 save transfer: shared before join, byte-identical after unpack", () =>
        {
            string src = MakeSave("Warsaw-1", 5_000_000);
            var h = NewHost(out int port);
            h.ShareSave(src, "Warsaw");
            Pump(() => h.HasSharedSave, 10000, h);
            var c = NewClient(port);
            string pack = null; int tid = 0; bool hostHeard = false;
            c.SaveReady += (id, name, path) => { pack = path; tid = id; };
            h.SaveResult += (p, ok, m) => hostHeard = ok;
            bool got = Pump(() => pack != null, 20000, h, c);
            Check("save received + SHA-256 verified", got, c.CloseReason);
            string dest = Path.Combine(Tmp, "saves-dst", "Coop_Warsaw");
            int n = SavePack.Unpack(pack, dest);
            Check("unpacked 5 files identical to the host's", n == 5 && SameTree(src, dest), $"files={n}");
            c.ReportSaveResult(tid, true, "ok");
            Check("host is told it arrived", Pump(() => hostHeard, 3000, h, c));
            h.Dispose();
        });

        Run("6 save shared AFTER join, and re-shared mid-transfer", () =>
        {
            string s1 = MakeSave("Paris-1", 40_000_000), s2 = MakeSave("Paris-2", 3_000_000);
            var h = NewHost(out int port); var c = NewClient(port);
            Pump(() => c.State == ClientState.Joined, 5000, h, c);
            var ready = new List<string>(); long seen = 0;
            c.SaveReady += (id, name, path) => ready.Add(path);
            c.SaveProgress += (n, got, tot) => seen = got;
            h.ShareSave(s1, "Paris old");
            Pump(() => seen > 2_000_000, 20000, h, c);                 // part-way through the big one…
            h.ShareSave(s2, "Paris new");                               // …host saves again and re-shares
            Pump(() => ready.Count > 0, 30000, h, c);
            Pump(() => false, 500, h, c);
            Check("exactly one save delivered", ready.Count == 1, $"count={ready.Count}");
            string dest = Path.Combine(Tmp, "saves-dst", "Coop_Paris");
            if (ready.Count > 0) SavePack.Unpack(ready[0], dest);
            Check("it's the NEW save", ready.Count > 0 && SameTree(s2, dest));
            h.Dispose();
        });

        Run("7 malicious pack paths are refused and nothing escapes", () =>
        {
            foreach (var evil in new[] { "../escape.txt", "a/../../escape.txt", "C:/x.txt", "/abs.txt", "ok/CON.txt", "a\\b.txt" })
            {
                string pack = Path.Combine(Tmp, "evil.pack");
                using (var fs = File.Create(pack)) { var bw = new BinaryWriter(fs); bw.Write(Encoding.ASCII.GetBytes("IFZCPK1\0")); bw.Write(1); var pb = Encoding.UTF8.GetBytes(evil); bw.Write(pb.Length); bw.Write(pb); bw.Write(4L); bw.Write(new byte[4]); }
                string dest = Path.Combine(Tmp, "evil-dst", "Save");
                bool threw = false; try { SavePack.Unpack(pack, dest); } catch (InvalidDataException) { threw = true; }
                Check($"'{evil}' refused", threw && !Directory.Exists(dest) && !File.Exists(Path.Combine(Tmp, "evil-dst", "escape.txt")) && !File.Exists(Path.Combine(Tmp, "escape.txt")));
            }
        });

        Run("8 connect failures are fast and explained", () =>
        {
            int closed = FreePort();
            var sw = Stopwatch.StartNew(); var c = NewClient(closed);
            Pump(() => c.State == ClientState.Closed, 10000, null, c);
            Check("closed port: refused quickly with a hint", sw.ElapsedMilliseconds < 3000 && c.CloseReason.Contains("refused"), $"{sw.ElapsedMilliseconds} ms: {c.CloseReason}");
            sw.Restart(); var t = NewClient(closed, host: "192.0.2.1");   // TEST-NET, never answers
            bool done = Pump(() => t.State == ClientState.Closed, 12000, null, t);
            Check("silent address: gives up within ~8 s", done && sw.ElapsedMilliseconds < 10000, $"{sw.ElapsedMilliseconds} ms: {t.CloseReason}");
        });

        Run("9 garbage and slow clients don't hurt the host", () =>
        {
            var h = NewHost(out int port); var c = NewClient(port);
            Pump(() => c.State == ClientState.Joined, 5000, h, c);
            using (var raw = new TcpClient("127.0.0.1", port)) { var s = raw.GetStream(); s.Write(new byte[] { 0xFF, 0xFF, 0xFF, 0x7F, 1, 2, 3 }); Pump(() => false, 500, h, c); }
            using (var raw2 = new TcpClient("127.0.0.1", port)) { var s = raw2.GetStream(); var bad = new PacketWriter(MsgType.Hello).I32(1).Str("x").ToArray(); s.Write(BitConverter.GetBytes(bad.Length)); s.Write(bad); Pump(() => false, 500, h, c); }
            var silent = new TcpClient("127.0.0.1", port);   // never says hello
            var c2 = NewClient(port, "Second");
            Check("real players still join", Pump(() => c2.State == ClientState.Joined, 5000, h, c, c2));
            Check("first player still connected", c.State == ClientState.Joined);
            Check("host shows 3 players (garbage/silent not counted)", h.Players.Count == 3, string.Join(",", h.Players));
            silent.Close(); h.Dispose();
        });

        Run("10 a frozen game isn't kicked; host stop is reported", () =>
        {
            var h = NewHost(out int port); var c = NewClient(port);
            Pump(() => c.State == ClientState.Joined, 5000, h, c);
            Thread.Sleep(6000);                      // neither side polls for 6 s (like a long load)
            Pump(() => false, 300, h, c);
            Check("still connected after a 6 s freeze", c.State == ClientState.Joined && h.Players.Count == 2);
            string why = null; c.Disconnected += r => why = r;
            h.Dispose();
            Pump(() => why != null, 3000, null, c);
            Check("client told the host stopped", why != null && why.Contains("host stopped"), why);
        });

        Run("11 verdicts name the right cause (and don't assume a firewall)", () =>
        {
            var hamT = IPAddress.Parse("25.1.2.3"); var hamMe = IPAddress.Parse("25.9.9.9"); var lan = IPAddress.Parse("192.168.1.5");
            NetDiag.CoopProbe P(NetDiag.TcpOutcome o, bool challenge = false, int proto = Protocol.Version) =>
                new NetDiag.CoopProbe { Tcp = new NetDiag.TcpResult { Outcome = o }, ChallengeReceived = challenge, Protocol = proto, HostName = "H", Detail = "no co-op Challenge within 5 s" };
            Check("own address", NetDiag.Verdict(true, hamT, hamMe, null, P(NetDiag.TcpOutcome.Timeout), 27600).Contains("YOUR OWN PC"));
            Check("no route", NetDiag.Verdict(false, hamT, null, null, P(NetDiag.TcpOutcome.Timeout), 27600).Contains("no network route"));
            Check("Hamachi target routed via LAN", NetDiag.Verdict(false, hamT, lan, null, P(NetDiag.TcpOutcome.Timeout), 27600).Contains("not through Hamachi"));
            Check("refused -> host not hosting", NetDiag.Verdict(false, hamT, hamMe, true, P(NetDiag.TcpOutcome.Refused), 27600).Contains("nothing is listening"));
            string pingTimeout = NetDiag.Verdict(false, hamT, hamMe, true, P(NetDiag.TcpOutcome.Timeout), 27600);
            Check("ping ok + timeout lists causes, not just firewall", pingTimeout.Contains("isn't hosting right now") && pingTimeout.Contains("network-filtering"), pingTimeout);
            string silent = NetDiag.Verdict(false, hamT, hamMe, false, P(NetDiag.TcpOutcome.Timeout), 27600);
            Check("no ping + timeout gives an ordered checklist", silent.StartsWith("No reply at all") && silent.Contains("(1)") && silent.Contains("(3)"), silent);
            Check("TCP ok + Challenge -> SUCCESS", NetDiag.Verdict(false, hamT, hamMe, true, P(NetDiag.TcpOutcome.Connected, true), 27600).StartsWith("SUCCESS"));
            string app = NetDiag.Verdict(false, hamT, hamMe, true, P(NetDiag.TcpOutcome.Connected, false), 27600);
            Check("TCP ok, no Challenge -> application problem, explicitly not firewall", app.StartsWith("NETWORK OK, APPLICATION PROBLEM") && app.Contains("not a firewall problem"), app);
            Check("TCP ok, other protocol -> version mismatch", NetDiag.Verdict(false, hamT, hamMe, true, P(NetDiag.TcpOutcome.Connected, true, 1), 27600).Contains("VERSION MISMATCH"));
        });

        Run("12 connection test: host role and joiner role", () =>
        {
            var h = NewHost(out int port);
            string hostReport = Diagnostics.RunAsync(true, port, "", Ver, "IFZ Co-op").Result;
            Check("host report: co-op host answers on 127.0.0.1 (TCP + Challenge)", hostReport.Contains($"127.0.0.1:{port} in game → TCP connected") && hostReport.Contains("co-op server answered"), hostReport.Split('\n').FirstOrDefault(l => l.Contains("127.0.0.1")));
            Check("host report has a verdict", hostReport.Contains("--- VERDICT ---"));
            string joinOk = Diagnostics.RunAsync(false, port, "127.0.0.1", Ver, "IFZ Co-op").Result;
            Check("joiner pointing at own PC is told so", joinOk.Contains("YOUR OWN PC"));
            h.Dispose();
            string bad = Diagnostics.RunAsync(false, port, "not-a-real-host.invalid", Ver, "IFZ Co-op").Result;
            Check("bad address explained", bad.Contains("not valid"), bad.Split('\n').LastOrDefault(l => l.Trim().Length > 0));
            Console.WriteLine("    --- sample host report ---");
            foreach (var l in hostReport.Split('\n').Take(14)) Console.WriteLine("    | " + l);
        });

        Run("13 connect trace and log file", () =>
        {
            var lines = new List<string>();
            var oldInfo = Log.Info; var oldWarn = Log.Warn;
            string logPath = Path.Combine(Tmp, "logs", "IFZCoop.log");
            FileLog.Open(logPath);
            Log.Info = x => { lines.Add(x); FileLog.Write("INFO ", x); }; Log.Warn = x => { lines.Add(x); FileLog.Write("WARN ", x); };
            int closed = FreePort();
            var c = NewClient(closed);
            Pump(() => c.State == ClientState.Closed, 5000, null, c);
            Log.Info = oldInfo; Log.Warn = oldWarn; FileLog.Close();
            Check("trace shows target, route and the exact socket error", lines.Any(l => l.Contains("[connect]") && l.Contains("target 127.0.0.1")) && lines.Any(l => l.Contains("TCP_CONNECTING") && l.Contains("from local 127.0.0.1")) && lines.Any(l => l.Contains("TCP_FAILED") && l.Contains("ConnectionRefused")), string.Join(" | ", lines.Where(l => l.Contains("[stage]") || l.Contains("[connect]"))));
            var text = File.ReadAllText(logPath);
            Check("log file has timestamped lines", System.Text.RegularExpressions.Regex.IsMatch(text, @"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3} \[INFO \] \[stage\] J\d+ TCP_FAILED \+\d+ms", System.Text.RegularExpressions.RegexOptions.Multiline));
            FileLog.Open(logPath); FileLog.Close();
            Check("previous session kept as .prev.log", File.Exists(Path.Combine(Tmp, "logs", "IFZCoop.prev.log")));
        });

        Run("14 host verdicts, including the case from your friend's 0.1.3 log", () =>
        {
            Diagnostics.HostFacts F(params (string ip, bool ham, bool ok, string outside)[] own) { var f = new Diagnostics.HostFacts { Windows = true, Listening = true, OurRuleExists = true, HamachiUp = true, Port = 27600 }; f.Own.AddRange(own); return f; }
            var friend = Diagnostics.HostVerdict(F(("25.28.3.150", true, false, "TIMEOUT"), ("192.168.1.211", false, false, "TIMEOUT")));
            Check("own addresses dropped for every program -> BLOCKED FOR ALL PROGRAMS (not 'looks ready', not 'it's Windows Firewall')", friend[0].StartsWith("BLOCKED FOR ALL PROGRAMS") && friend[0].Contains("normally doesn't filter"), friend[0]);
            var gameOnly = Diagnostics.HostVerdict(F(("25.28.3.150", true, false, "CONNECTED")));
            Check("other programs get in, game doesn't -> BLOCKED FOR THE GAME ONLY", gameOnly[0].StartsWith("BLOCKED FOR THE GAME ONLY"), gameOnly[0]);
            var withTool = F(("25.28.3.150", true, false, "TIMEOUT")); withTool.FilterTools.Add("NetLimiter");
            Check("names detected filtering software", Diagnostics.HostVerdict(withTool)[0].Contains("NetLimiter"));
            var blockRule = F(("25.28.3.150", true, true, "CONNECTED")); blockRule.BlockRules.Add("'infection free zone' (profiles Public)");
            var br = string.Join(" ", Diagnostics.HostVerdict(blockRule));
            Check("block rule reported for an administrator, and the mod says it won't delete it", br.Contains("BLOCK rule") && br.Contains("does not delete"), br);
            var blockAll = F(("25.28.3.150", true, true, "CONNECTED")); blockAll.BlockAllProfiles.Add("Public");
            Check("'block all incoming connections' detected", string.Join(" ", Diagnostics.HostVerdict(blockAll)).Contains("Block all incoming connections"));
            var notListening = F(); notListening.Listening = false;
            Check("not hosting wins", Diagnostics.HostVerdict(notListening)[0].StartsWith("NOT HOSTING"));
            var noRule = F(("25.28.3.150", true, true, "CONNECTED")); noRule.OurRuleExists = false;
            var nr = Diagnostics.HostVerdict(noRule);
            Check("self-test passing doesn't claim others can connect; missing rule flagged", nr[0].StartsWith("READY") && nr[0].Contains("can't prove") && nr.Any(l => l.Contains("ADD CO-OP FIREWALL RULE")), string.Join(" | ", nr));
        });

        Run("15 firewall scripts: narrow, reversible, never touch other rules", () =>
        {
            string exe = @"E:\Downloads (E)\it's a game\Infection Free Zone.exe";
            string add = FirewallScripts.AddScript(27600, exe, false, "LocalSubnet", @"C:\tmp\r.txt");
            Check("exe path quoted for PowerShell (apostrophe doubled)", add.Contains("$exe = 'E:\\Downloads (E)\\it''s a game\\Infection Free Zone.exe'"));
            Check("rule is scoped: program + TCP port + Domain,Private + LocalSubnet + our group",
                add.Contains("-Program $exe") && add.Contains("-Protocol TCP -LocalPort 27600") && add.Contains("-Profile Domain,Private ") && add.Contains("-RemoteAddress LocalSubnet") && add.Contains("-Group 'IFZ Co-op'"));
            Check("Public only when asked", FirewallScripts.AddScript(27600, exe, true, "LocalSubnet", "r").Contains("-Profile Domain,Private,Public "));
            Check("no BLOCK rule deletion anywhere", !add.Contains("'Block'") && !FirewallScripts.RemoveScript("r").Contains("'Block'"));
            var removes = System.Text.RegularExpressions.Regex.Matches(add + FirewallScripts.RemoveScript("r"), @"[^\n]*Remove-NetFirewallRule[^\n]*").Select(m => m.Value).ToList();
            Check("every removal targets only our group or our legacy names (without a group)", removes.All(l => l.Contains("-Group 'IFZ Co-op'") || (l.Contains("-DisplayName $n") && l.Contains("-not $_.Group"))), string.Join(" | ", removes));
            string inspect = FirewallScripts.InspectScript(exe) + FirewallScripts.OutsideProbeScript("1.2.3.4", 27600);
            Check("inspection and outside probe are read-only", !inspect.Contains("Remove-") && !inspect.Contains("New-NetFirewallRule") && !inspect.Contains("Set-"));
            Check("EncodedCommand round-trips exactly", System.Text.Encoding.Unicode.GetString(Convert.FromBase64String(FirewallScripts.Encode(add))) == add);
        });

        RunRegressionTests();

        Console.WriteLine($"\n{pass} passed, {fail} failed");
        return fail == 0 ? 0 : 1;
    }
}
