// DNS Switch service: does the admin-only work (DNS servers, DoH policy, Cloudflare client)
// for the unprivileged tray app, over the named pipe \\.\pipe\DnsSwitch.
// C# 5 / .NET Framework 4.8. Build with tools\build.ps1.
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Net.NetworkInformation;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("DNS Switch service")]
[assembly: System.Reflection.AssemblyDescription("Background service for DNS Switch")]

namespace DnsSwitch
{
    static class Program
    {
        static int Main(string[] args)
        {
            // Run by DnsSwitchSetup.exe during uninstall, with the service stopped.
            if (args.Length > 0 && args[0] == "--cleanup") return new Core().Cleanup();
            if (args.Length > 0 && args[0] == "--console")
            {
                var core = new Core();
                core.Start();
                Console.WriteLine("DNS Switch core running. Press Enter to stop.");
                Console.ReadLine();
                core.Stop();
                return 0;
            }
            ServiceBase.Run(new Svc());
            return 0;
        }
    }

    class Svc : ServiceBase
    {
        Core core;
        public Svc() { ServiceName = "DnsSwitch"; CanStop = true; CanShutdown = true; }
        protected override void OnStart(string[] args) { core = new Core(); core.Start(); }
        protected override void OnStop() { if (core != null) { core.Stop(); core = null; } }
        protected override void OnShutdown() { OnStop(); }
    }

    // One PowerShell runspace, used from one thread at a time.
    class Ps
    {
        Runspace rs;
        readonly object gate = new object();

        public List<string> Run(string script, IDictionary<string, object> args)
        {
            lock (gate)
            {
                if (rs == null)
                {
                    var iss = InitialSessionState.CreateDefault();
                    iss.ExecutionPolicy = Microsoft.PowerShell.ExecutionPolicy.Bypass;
                    rs = RunspaceFactory.CreateRunspace(iss);
                    rs.Open();
                }
                using (var p = PowerShell.Create())
                {
                    p.Runspace = rs;
                    p.AddScript(script);
                    if (args != null) foreach (var kv in args) p.AddParameter(kv.Key, kv.Value);
                    Collection<PSObject> res = p.Invoke();
                    if (p.Streams.Error.Count > 0)
                    {
                        var e = p.Streams.Error[0];
                        throw new Exception(e.Exception != null ? e.Exception.Message : e.ToString());
                    }
                    return res.Where(o => o != null).Select(o => o.ToString()).ToList();
                }
            }
        }
    }

    class Adapter
    {
        public int Index;
        public string Name, Status, Guid;
        public string[] V4;
    }

    partial class Core
    {
        const string PipeName = "DnsSwitch";
        const string RegPath = @"SOFTWARE\DnsSwitch";
        const string PolicyPath = @"SOFTWARE\Policies\Microsoft\Windows NT\DNSClient";
        const string QTemplate = "https://dns.quad9.net/dns-query";
        static readonly string[] Q4 = { "9.9.9.9", "149.112.112.112" };
        static readonly string[] Q6 = { "2620:fe::fe", "2620:fe::9" };
        static readonly Regex PlainRx = new Regex(@"(9\.9\.9\.9|149\.112\.112\.112|2620:fe::fe|2620:fe::9)\.53[: ]", RegexOptions.Compiled);

        readonly string warpCli = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Cloudflare\Cloudflare WARP\warp-cli.exe");
        readonly string dataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DnsSwitch");
        readonly Ps actPs = new Ps();     // used under actionGate
        readonly Ps statPs = new Ps();    // used by status requests
        readonly object actionGate = new object();
        readonly object logGate = new object();
        volatile bool busy;
        volatile string busyText = "";
        volatile string lastMsg = "";
        volatile bool stopping;
        Thread pipeThread;
        Timer reconcileTimer, debounceTimer;
        string warpModeCache = "";
        bool warpLockedCache;
        bool echo;   // also print log lines (cleanup mode, read by the setup program)
        DateTime warpModeAt = DateTime.MinValue;

        public void Start()
        {
            Directory.CreateDirectory(dataDir);
            Log("service start");
            pipeThread = new Thread(PipeLoop);
            pipeThread.IsBackground = true;
            pipeThread.Start();
            NetworkChange.NetworkAddressChanged += OnNetChanged;
            NetworkChange.NetworkAvailabilityChanged += OnNetAvail;
            debounceTimer = new Timer(delegate { Reconcile("network change"); }, null, Timeout.Infinite, Timeout.Infinite);
            reconcileTimer = new Timer(delegate { Reconcile("periodic"); }, null, 10000, 60000);
            StartNetworks();
        }

        public void Stop()
        {
            stopping = true;
            NetworkChange.NetworkAddressChanged -= OnNetChanged;
            NetworkChange.NetworkAvailabilityChanged -= OnNetAvail;
            if (reconcileTimer != null) reconcileTimer.Dispose();
            if (debounceTimer != null) debounceTimer.Dispose();
            try { using (var c = new NamedPipeClientStream(".", PipeName)) c.Connect(500); } catch { }
            StopNetworks();
            Log("service stop");
        }

        void OnNetChanged(object s, EventArgs e) { debounceTimer.Change(4000, Timeout.Infinite); }
        void OnNetAvail(object s, NetworkAvailabilityEventArgs e) { debounceTimer.Change(4000, Timeout.Infinite); }

        // ---------- settings ----------
        string GetReg(string name, string def)
        {
            using (var k = Registry.LocalMachine.OpenSubKey(RegPath))
            {
                if (k == null) return def;
                object v = k.GetValue(name);
                return v == null ? def : v.ToString();
            }
        }

        void SetReg(string name, string val)
        {
            using (var k = Registry.LocalMachine.CreateSubKey(RegPath)) k.SetValue(name, val);
        }

        // ---------- logging ----------
        void Log(string m)
        {
            if (echo) Console.WriteLine(m);
            try
            {
                lock (logGate)
                {
                    string f = Path.Combine(dataDir, "service.log");
                    if (File.Exists(f) && new FileInfo(f).Length > 1000000)
                    {
                        File.Copy(f, f + ".old", true);
                        File.Delete(f);
                    }
                    File.AppendAllText(f, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + m + Environment.NewLine);
                }
            }
            catch { }
        }

        // ---------- processes ----------
        static string RunExe(string exe, string args, int timeoutMs)
        {
            var psi = new ProcessStartInfo(exe, args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            using (var p = Process.Start(psi))
            {
                var o = p.StandardOutput.ReadToEndAsync();
                var e = p.StandardError.ReadToEndAsync();
                if (!p.WaitForExit(timeoutMs))
                {
                    try { p.Kill(); } catch { }
                    return "timeout";
                }
                return o.Result + e.Result;
            }
        }

        // ---------- Cloudflare One client ----------
        bool WarpInstalled { get { return File.Exists(warpCli); } }

        // Reads the client's JSON output (-j); falls back to its English text output for older clients.
        string WarpStatus(out string network)
        {
            network = "";
            if (!WarpInstalled) return "missing";
            string o = RunExe(warpCli, "--accept-tos -j status", 10000);
            var m = Regex.Match(o, "\"status\"\\s*:\\s*\"(\\w+)\"");
            if (m.Success)
            {
                var r = Regex.Match(o, "\"reason\"\\s*:\\s*\"(\\w+)\"");
                if (r.Success) network = Regex.Replace(r.Groups[1].Value, "^Network", "").ToLowerInvariant();
                return m.Groups[1].Value;
            }
            o = RunExe(warpCli, "--accept-tos status", 10000);
            var n = Regex.Match(o, @"Network:\s*([^\r\n]+)");
            if (n.Success) network = n.Groups[1].Value.Trim();
            m = Regex.Match(o, @"Status update:\s*(\w+)");
            return m.Success ? m.Groups[1].Value : "unknown";
        }

        string WarpStatus() { string n; return WarpStatus(out n); }

        // Operation mode (dot, doh, warp, ...) and whether an organisation has locked the on/off switch.
        string WarpMode(out bool locked)
        {
            locked = false;
            if (!WarpInstalled) return "";
            if ((DateTime.UtcNow - warpModeAt).TotalSeconds >= 30)
            {
                string o = RunExe(warpCli, "--accept-tos -j settings", 10000);
                var m = Regex.Match(o, "\"operation_mode\"\\s*:\\s*\"([^\"]+)\"");
                if (m.Success)
                {
                    warpModeCache = m.Groups[1].Value;
                    warpLockedCache = Regex.IsMatch(o, "\"switch_locked\"\\s*:\\s*true");
                }
                else
                {
                    o = RunExe(warpCli, "--accept-tos settings", 10000);
                    m = Regex.Match(o, @"Mode:\s*([^\r\n]+)");
                    warpModeCache = m.Success ? m.Groups[1].Value.Trim() : "";
                    warpLockedCache = Regex.IsMatch(o, @"Switch Locked:\s*true", RegexOptions.IgnoreCase);
                }
                warpModeAt = DateTime.UtcNow;
            }
            locked = warpLockedCache || Simulating("warplocked");
            return warpModeCache;
        }

        bool WarpLocked() { bool l; WarpMode(out l); return l; }

        // ---------- platform support ----------
        // Test switches (admin-only): HKLM\SOFTWARE\DnsSwitch "Simulate" = comma list of nodoh, nopktmon, warplocked.
        bool Simulating(string what)
        {
            return ("," + GetReg("Simulate", "").Replace(" ", "") + ",").IndexOf("," + what + ",", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        bool? dohSupported;
        // Windows 11 (build 22000+) has DNS over HTTPS and the DnsClient DoH cmdlets; Windows 10 doesn't.
        bool DohSupported
        {
            get
            {
                if (Simulating("nodoh")) return false;
                if (dohSupported == null)
                {
                    int build = 0;
                    using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                        if (k != null) int.TryParse(k.GetValue("CurrentBuildNumber") as string, out build);
                    bool cmdlets = false;
                    try { cmdlets = statPs.Run("[bool](Get-Command Set-DnsClientDohServerAddress -ErrorAction SilentlyContinue)", null).FirstOrDefault() == "True"; }
                    catch { }
                    dohSupported = build >= 22000 && cmdlets;
                    Log("Windows build " + build + ", DNS over HTTPS supported: " + dohSupported);
                }
                return dohSupported.Value;
            }
        }

        string PktmonPath
        {
            get
            {
                string p = Path.Combine(Environment.SystemDirectory, "pktmon.exe");
                return File.Exists(p) && !Simulating("nopktmon") ? p : null;
            }
        }

        bool WaitWarp(string want, int ms)
        {
            var until = DateTime.UtcNow.AddMilliseconds(ms);
            while (DateTime.UtcNow < until)
            {
                if (WarpStatus() == want) return true;
                Thread.Sleep(500);
            }
            return WarpStatus() == want;
        }

        void WarpDisconnect()
        {
            string ws = WarpStatus();
            if (ws == "missing" || ws == "Disconnected") return;
            if (WarpLocked())
                throw new Exception("The Cloudflare One client is managed by your organisation and can't be switched off here");
            Log("Cloudflare client: disconnect (was " + ws + ")");
            RunExe(warpCli, "--accept-tos disconnect", 15000);
            if (!WaitWarp("Disconnected", 10000)) Log("Cloudflare client did not report Disconnected");
            Thread.Sleep(800); // let it restore the adapter DNS before we touch it
        }

        // ---------- Windows DNS ----------
        List<Adapter> Adapters(Ps ps)
        {
            var lines = ps.Run(
@"foreach ($a in @(Get-NetAdapter -Physical -ErrorAction SilentlyContinue)) {
  $v4 = @((Get-DnsClientServerAddress -InterfaceIndex $a.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue).ServerAddresses) -join ','
  $st = if ($a.InterfaceOperationalStatus -eq 1) { 'Up' } else { 'Down' }   # numeric: same on every Windows language
  '{0}|{1}|{2}|{3}|{4}' -f $a.ifIndex, $st, $v4, $a.InterfaceGuid, $a.Name
}", null);
            var list = new List<Adapter>();
            foreach (var l in lines)
            {
                var p = l.Split(new[] { '|' }, 5);
                if (p.Length < 5) continue;
                var a = new Adapter();
                a.Index = int.Parse(p[0]);
                a.Status = p[1];
                a.V4 = p[2].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                a.Guid = p[3];
                a.Name = p[4];
                list.Add(a);
            }
            return list;
        }

        // ---------- the user's own DNS settings ----------
        // Before the app first changes an adapter, its hand-set DNS servers (or "automatic") are saved under
        // HKLM\SOFTWARE\DnsSwitch\Original\{adapter guid}; Off, Cloudflare and uninstall put them back.
        const string SavedPath = RegPath + @"\Original";

        // Hand-set DNS servers of an adapter, straight from the TCP/IP settings (empty = automatic).
        static string[] StaticServers(string guid, bool v6)
        {
            string key = (v6 ? @"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters\Interfaces\"
                             : @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\") + guid;
            using (var k = Registry.LocalMachine.OpenSubKey(key))
            {
                // Windows pads this value with NUL characters, so split on those too.
                string v = k == null ? null : k.GetValue("NameServer") as string;
                return (v ?? "").Split(new[] { ',', ' ', ';', '\0', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            }
        }

        // Addresses this app or the Cloudflare client put there: never the user's own setting.
        static bool IsOurs(string[] servers)
        {
            return servers.Length > 0 && servers.All(s =>
                Q4.Contains(s) || Q6.Any(q => string.Equals(q, s, StringComparison.OrdinalIgnoreCase)) ||
                s.StartsWith("127.0.2.") || s.StartsWith("fd01:db8:1111:", StringComparison.OrdinalIgnoreCase));
        }

        void SaveOriginals(IEnumerable<Adapter> ads)
        {
            using (var root = Registry.LocalMachine.CreateSubKey(SavedPath))
            {
                var have = new HashSet<string>(root.GetSubKeyNames(), StringComparer.OrdinalIgnoreCase);
                foreach (var a in ads)
                {
                    if (have.Contains(a.Guid)) continue;   // keep the first, real original
                    string[] v4 = StaticServers(a.Guid, false), v6 = StaticServers(a.Guid, true);
                    if (IsOurs(v4)) v4 = new string[0];
                    if (IsOurs(v6)) v6 = new string[0];
                    using (var k = root.CreateSubKey(a.Guid))
                    {
                        k.SetValue("Name", a.Name);
                        k.SetValue("V4", string.Join(",", v4));
                        k.SetValue("V6", string.Join(",", v6));
                    }
                    Log("saved original DNS of " + a.Name + ": IPv4 " + Describe(v4) + ", IPv6 " + Describe(v6));
                }
            }
        }

        static string Describe(string[] s) { return s.Length == 0 ? "automatic" : string.Join(",", s); }

        // Puts back the saved settings of the given adapters (all present ones when null). Adapters with no
        // saved entry are only touched if they still carry our addresses; then they go back to automatic.
        void RestoreOriginals(IEnumerable<Adapter> only)
        {
            var ads = only ?? Adapters(actPs);
            using (var root = Registry.LocalMachine.CreateSubKey(SavedPath))
            {
                foreach (var a in ads)
                {
                    string[] v4 = null, v6 = null;
                    using (var k = root.OpenSubKey(a.Guid))
                    {
                        if (k != null)
                        {
                            v4 = ((k.GetValue("V4") as string) ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                            v6 = ((k.GetValue("V6") as string) ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);
                        }
                    }
                    if (v4 == null)
                    {
                        if (!IsOurs(StaticServers(a.Guid, false)) && !IsOurs(StaticServers(a.Guid, true))) continue;
                        v4 = new string[0]; v6 = new string[0];
                    }
                    var args = new Dictionary<string, object>();
                    args["i"] = a.Index;
                    args["servers"] = v4.Concat(v6).ToArray();
                    actPs.Run(
@"param($i, $servers)
Set-DnsClientServerAddress -InterfaceIndex $i -ResetServerAddresses
if ($servers.Count) { Set-DnsClientServerAddress -InterfaceIndex $i -ServerAddresses $servers }", args);
                    root.DeleteSubKeyTree(a.Guid, false);
                    Log("restored DNS of " + a.Name + ": IPv4 " + Describe(v4) + ", IPv6 " + Describe(v6));
                }
            }
        }

        bool HasSaved(Adapter a)
        {
            using (var k = Registry.LocalMachine.OpenSubKey(SavedPath + "\\" + a.Guid)) return k != null;
        }

        static bool IsQuad9(string[] v4) { return v4.Length > 0 && v4.SequenceEqual(Q4); }

        void SetQuad9Servers(IEnumerable<int> idx)
        {
            var a = new Dictionary<string, object>();
            a["idx"] = idx.ToArray();
            a["servers"] = Q4.Concat(Q6).ToArray();
            actPs.Run(@"param($idx, $servers) foreach ($i in $idx) { Set-DnsClientServerAddress -InterfaceIndex $i -ServerAddresses $servers }", a);
        }

        void FlushCache() { actPs.Run("Clear-DnsClientCache", null); }

        // Encrypted DNS = DoH policy "allow" + auto-upgrade with no plain fallback on Quad9's addresses.
        // (Verified with a packet capture: 0 port-53 packets with it on. The per-adapter "DohInterfaceSettings"
        // registry route still let plain DNS through on Windows 11 26H2, so it is not used.)
        void ApplyDoh(bool on)
        {
            using (var k = Registry.LocalMachine.CreateSubKey(PolicyPath))
            {
                if (on) k.SetValue("DoHPolicy", 2, RegistryValueKind.DWord);
                else
                {
                    object v = k.GetValue("DoHPolicy");
                    if (v is int && (int)v == 2) k.DeleteValue("DoHPolicy", false);
                }
            }
            var a = new Dictionary<string, object>();
            a["ips"] = Q4.Concat(Q6).ToArray();
            a["tpl"] = QTemplate;
            a["on"] = on;
            actPs.Run(
@"param($ips, $tpl, $on)
foreach ($ip in $ips) {
  if (Get-DnsClientDohServerAddress -ServerAddress $ip -ErrorAction SilentlyContinue) {
    Set-DnsClientDohServerAddress -ServerAddress $ip -DohTemplate $tpl -AutoUpgrade $on -AllowFallbackToUdp $false | Out-Null
  } else {
    Add-DnsClientDohServerAddress -ServerAddress $ip -DohTemplate $tpl -AutoUpgrade $on -AllowFallbackToUdp $false | Out-Null
  }
}", a);
        }

        bool DohActive(Ps ps)
        {
            using (var k = Registry.LocalMachine.OpenSubKey(PolicyPath))
            {
                object v = k == null ? null : k.GetValue("DoHPolicy");
                if (!(v is int) || (int)v < 2) return false;
            }
            var r = ps.Run("@(Get-DnsClientDohServerAddress -ServerAddress 9.9.9.9 -ErrorAction SilentlyContinue).AutoUpgrade -join ''", null);
            return r.Count > 0 && r[0] == "True";
        }

        // ---------- actions ----------
        string DoAction(string what, string text, Action work)
        {
            if (!Monitor.TryEnter(actionGate, 1000)) return "ok=0\nmsg=Busy: " + busyText;
            try
            {
                busy = true; busyText = text;
                Log(what);
                work();
                Log(what + ": " + lastMsg);
                return "ok=1\nmsg=" + lastMsg;
            }
            catch (Exception ex)
            {
                lastMsg = "Error: " + ex.Message.Replace("\r", " ").Replace("\n", " ");
                Log(what + " failed: " + ex);
                return "ok=0\nmsg=" + lastMsg;
            }
            finally
            {
                busy = false; busyText = "";
                Monitor.Exit(actionGate);
            }
        }

        void UseQuad9()
        {
            SetReg("Mode", "quad9");
            SetReg("Provider", "quad9");
            WarpDisconnect();
            if (DohSupported) ApplyDoh(GetReg("Doh", "0") == "1");
            var ads = Adapters(actPs);
            SaveOriginals(ads);
            SetQuad9Servers(ads.Select(x => x.Index));
            FlushCache();
            lastMsg = "Switched to Quad9";
        }

        void UseCloudflare()
        {
            if (!WarpInstalled) throw new Exception("The Cloudflare One client is not installed");
            SetReg("Mode", "cloudflare");
            SetReg("Provider", "cloudflare");
            if (WarpStatus() != "Connected") RestoreOriginals(null);   // so the client puts the user's own DNS back when it disconnects
            FlushCache();
            RunExe(warpCli, "--accept-tos connect", 15000);
            if (WaitWarp("Connected", 25000)) lastMsg = "Switched to the Cloudflare One client";
            else lastMsg = "The Cloudflare client has not connected yet (" + WarpStatus() + ")";
        }

        void UseOff()
        {
            SetReg("Mode", "off");
            WarpDisconnect();
            RestoreOriginals(null);
            FlushCache();
            lastMsg = "Back to your normal DNS settings";
        }

        // Last step of uninstalling: put back any adapter the service didn't (e.g. it wasn't running) and
        // remove the encrypted-DNS settings. Leaves adapters alone while the Cloudflare client holds them.
        public int Cleanup()
        {
            try
            {
                Directory.CreateDirectory(dataDir);
                echo = true;
                Log("uninstall cleanup");
                string ws = WarpStatus();
                if (ws == "Connected" || ws == "Connecting")
                    Console.WriteLine("The Cloudflare One client is connected; it puts the DNS settings back itself.");
                else
                    RestoreOriginals(null);
                if (DohSupported) ApplyDoh(false);
                FlushCache();
                Console.WriteLine("Removed the encrypted-DNS settings and checked every adapter's DNS.");
                return 0;
            }
            catch (Exception ex)
            {
                Log("cleanup failed: " + ex);
                Console.WriteLine("Cleanup failed: " + ex.Message);
                return 1;
            }
        }

        // For uninstall: put every adapter back the way it was. If the Cloudflare client is connected it holds
        // the adapters' DNS, so step it aside while restoring and reconnect it afterwards.
        void RestoreAll()
        {
            SetReg("Mode", "off");
            ClearPortal();
            bool warpWasOn = WarpStatus() == "Connected";
            if (warpWasOn && WarpLocked())
            {
                // An organisation-managed client keeps the adapters; it restores their DNS itself when it disconnects.
                lastMsg = "The Cloudflare One client is managed by your organisation; left as it is";
                return;
            }
            if (warpWasOn) WarpDisconnect();
            RestoreOriginals(null);
            FlushCache();
            if (warpWasOn) { RunExe(warpCli, "--accept-tos connect", 15000); WaitWarp("Connected", 25000); }
            lastMsg = "Restored your normal DNS settings";
        }

        void SetDoh(bool on)
        {
            if (on && !DohSupported) throw new Exception("Encrypted DNS needs Windows 11");
            SetReg("Doh", on ? "1" : "0");
            if (!DohSupported) { lastMsg = "Encrypted DNS off"; return; }
            ApplyDoh(on);
            FlushCache();
            lastMsg = on ? "Encrypted DNS on for Quad9" : "Encrypted DNS off for Quad9";
        }

        void Reconcile(string why)
        {
            if (stopping) return;
            NetInfo net = null;
            bool force = why == "check";
            // Timers skip a turn when busy; a requested check (NETCHECK) waits for its turn instead.
            if (!Monitor.TryEnter(actionGate, force ? 30000 : 0)) return;
            try
            {
                net = CurrentNetwork(actPs);
                cachedNet = net;
                string key = net == null ? "" : net.Key;
                if (key != lastNetKey)
                {
                    bool first = lastNetKey == null;
                    lastNetKey = key;
                    OnNetworkChanged(net, first);   // applies a rule for this network, if there is one
                    force = true;
                }
                KeepAdaptersInLine(why);
            }
            catch (Exception ex) { Log("reconcile failed: " + ex.Message); }
            finally { Monitor.Exit(actionGate); }

            // Probes can take seconds, so they run without holding the lock.
            try { CheckNetwork(net, force); }
            catch (Exception ex) { Log("network check failed: " + ex.Message); }
        }

        void KeepAdaptersInLine(string why)
        {
            string ws = WarpStatus();
            if (ws == "Connected" || ws == "Connecting") return;   // the Cloudflare client is in charge
            if (portalPaused) return;                              // automatic DNS until the sign-in page is done
            var ads = Adapters(actPs);
            if (GetReg("Mode", "off") != "quad9")
            {
                // An adapter we changed earlier came back (e.g. a USB adapter plugged in while off): put it back.
                var stale = ads.Where(HasSaved).ToList();
                if (stale.Count == 0) return;
                Log("reconcile (" + why + "): restoring " + string.Join(", ", stale.Select(a => a.Name)));
                RestoreOriginals(stale);
                FlushCache();
                return;
            }
            var need = ads.Where(a => !IsQuad9(a.V4)).ToList();
            if (need.Count == 0) return;
            Log("reconcile (" + why + "): Quad9 on " + string.Join(", ", need.Select(a => a.Name + " [" + string.Join(",", a.V4) + "]")));
            SaveOriginals(need);
            SetQuad9Servers(need.Select(a => a.Index));
            FlushCache();
        }

        // ---------- status / verify ----------
        string Status()
        {
            var sb = new StringBuilder();
            string net;
            string ws = WarpStatus(out net);
            List<Adapter> ads = Adapters(statPs);
            var up = ads.Where(a => a.Status == "Up").ToList();
            string eff;
            if (ws == "Connected") eff = "cloudflare";
            else if (up.Count == 0) eff = "offline";
            else if (up.All(a => IsQuad9(a.V4))) eff = "quad9";
            else if (up.Any(a => a.V4.Contains("127.0.2.2"))) eff = "switching";
            else eff = "router";
            sb.Append("ok=1\n");
            sb.Append("mode=").Append(GetReg("Mode", "off")).Append('\n');
            sb.Append("provider=").Append(GetReg("Provider", "quad9")).Append('\n');
            sb.Append("doh=").Append(GetReg("Doh", "0")).Append('\n');
            sb.Append("dohSupported=").Append(DohSupported ? "1" : "0").Append('\n');
            sb.Append("dohActive=").Append(DohSupported && DohActive(statPs) ? "1" : "0").Append('\n');
            sb.Append("effective=").Append(eff).Append('\n');
            sb.Append("warp=").Append(ws).Append('\n');
            sb.Append("warpNet=").Append(net).Append('\n');
            bool locked;
            sb.Append("warpMode=").Append(WarpMode(out locked)).Append('\n');
            sb.Append("warpLocked=").Append(locked ? "1" : "0").Append('\n');
            sb.Append("busy=").Append(busy ? "1" : "0").Append('\n');
            sb.Append("busyText=").Append(busyText).Append('\n');
            sb.Append("msg=").Append(lastMsg).Append('\n');
            sb.Append("adapters=").Append(string.Join(";", ads.Select(a => a.Name + "|" + a.Status + "|" + string.Join(", ", a.V4)))).Append('\n');
            if (cachedNet == null) cachedNet = CurrentNetwork(statPs);
            AppendNetworkStatus(sb);
            return sb.ToString();
        }

        // Watches the wire for a few seconds: any port-53 packet to Quad9 means plain DNS.
        string Verify()
        {
            if (!Monitor.TryEnter(actionGate, 1000)) return "ok=0\nmsg=Busy: " + busyText;
            try
            {
                busy = true; busyText = "Checking";
                if (WarpStatus() == "Connected") return "ok=1\nverdict=cloudflare";
                string pk = PktmonPath;
                if (pk == null) return "ok=1\nverdict=unavailable";
                string etl = Path.Combine(dataDir, "verify.etl"), txt = Path.Combine(dataDir, "verify.txt");
                TryDelete(etl); TryDelete(txt);
                RunExe(pk, "filter remove", 10000);
                int n = 0;
                foreach (var ip in Q4.Concat(Q6)) RunExe(pk, "filter add DnsSwitch" + (++n) + " -i " + ip + " -p 53", 10000);
                string q9 = "";
                RunExe(pk, "start --capture --comp nics --file-name \"" + etl + "\"", 15000);
                try
                {
                    Thread.Sleep(700);
                    var r = actPs.Run(
@"Clear-DnsClientCache
1..4 | ForEach-Object { Resolve-DnsName ('dnsswitch-' + (Get-Random) + '.example.org') -DnsOnly -QuickTimeout -ErrorAction SilentlyContinue | Out-Null }
@(Resolve-DnsName on.quad9.net -Type TXT -DnsOnly -ErrorAction SilentlyContinue | Where-Object { $_.Strings } | ForEach-Object { $_.Strings }) -join ''", null);
                    q9 = string.Join("", r);
                    Thread.Sleep(1500);
                }
                finally
                {
                    RunExe(pk, "stop", 20000);
                    RunExe(pk, "filter remove", 10000);
                }
                RunExe(pk, "etl2txt \"" + etl + "\" -o \"" + txt + "\"", 30000);
                int plain = File.Exists(txt) ? File.ReadLines(txt).Count(l => PlainRx.IsMatch(l)) : -1;
                TryDelete(etl); TryDelete(txt);
                bool onQuad9 = q9.Contains("yes");
                string verdict = !onQuad9 ? "not-quad9" : plain == 0 ? "encrypted" : plain > 0 ? "plain" : "unknown";
                Log("verify: quad9=" + q9 + " plainPackets=" + plain + " -> " + verdict);
                return "ok=1\nverdict=" + verdict + "\nplain=" + plain + "\nquad9=" + q9;
            }
            catch (Exception ex)
            {
                Log("verify failed: " + ex);
                return "ok=0\nmsg=Check failed: " + ex.Message;
            }
            finally
            {
                busy = false; busyText = "";
                Monitor.Exit(actionGate);
            }
        }

        static void TryDelete(string f) { try { if (File.Exists(f)) File.Delete(f); } catch { } }

        // ---------- pipe ----------
        void PipeLoop()
        {
            while (!stopping)
            {
                NamedPipeServerStream server = null;
                try
                {
                    var sec = new PipeSecurity();
                    sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
                    sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
                    sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
                    sec.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
                    server = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 16, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, sec);
                    server.WaitForConnection();
                    if (stopping) { server.Dispose(); break; }
                    var conn = server;
                    server = null;
                    ThreadPool.QueueUserWorkItem(delegate { Handle(conn); });
                }
                catch (Exception ex)
                {
                    Log("pipe error: " + ex.Message);
                    if (server != null) server.Dispose();
                    Thread.Sleep(1000);
                }
            }
        }

        void Handle(NamedPipeServerStream s)
        {
            try
            {
                var writer = new StreamWriter(s, new UTF8Encoding(false));
                string line = ReadCommand(s, 10000);
                if (line == null) return;   // client connected but sent nothing: drop it so it can't hold a pipe instance
                string resp;
                try { resp = Dispatch(line); }
                catch (Exception ex) { resp = "ok=0\nmsg=Error: " + ex.Message.Replace("\n", " "); }
                writer.Write(resp);
                writer.Flush();
                // No WaitForPipeDrain: a client that never reads would block this thread forever.
                // The reply (well under the 4 KB buffer) stays readable after we close our end.
            }
            catch { }
            finally { s.Dispose(); }
        }

        // One command line, at most 512 bytes, within timeoutMs; null on timeout.
        static string ReadCommand(Stream s, int timeoutMs)
        {
            var buf = new byte[512];
            int n = 0;
            var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (n < buf.Length)
            {
                int left = (int)(until - DateTime.UtcNow).TotalMilliseconds;
                if (left <= 0) return null;
                var t = s.ReadAsync(buf, n, buf.Length - n);
                if (!t.Wait(left)) return null;
                if (t.Result == 0) break;
                int start = n;
                n += t.Result;
                int nl = Array.IndexOf(buf, (byte)'\n', start, n - start);
                if (nl >= 0) return Encoding.UTF8.GetString(buf, 0, nl).Trim();
            }
            return n < buf.Length && n > 0 ? Encoding.UTF8.GetString(buf, 0, n).Trim() : null;   // too long or empty: drop
        }

        string Dispatch(string line)
        {
            var p = line.Split(' ');
            string cmd = p[0].ToUpperInvariant();
            string arg = p.Length > 1 ? p[1].ToLowerInvariant() : "";
            switch (cmd)
            {
                case "STATUS": return Status();
                case "VERIFY": return Verify();
                case "SET":
                    if (arg == "quad9") return DoAction("set quad9", "Switching to Quad9", delegate { ManualSet("quad9"); });
                    if (arg == "cloudflare") return DoAction("set cloudflare", "Connecting the Cloudflare client", delegate { ManualSet("cloudflare"); });
                    if (arg == "off") return DoAction("set off", "Turning off", delegate { ManualSet("off"); });
                    break;
                case "RULE":
                    if (arg == "quad9" || arg == "cloudflare" || arg == "off" || arg == "none")
                        return DoAction("rule " + arg, "Saving the rule for this network", delegate { RuleForCurrent(arg); });
                    break;
                case "UNRULE":
                    {
                        string key = Uri.UnescapeDataString(line.Length > 7 ? line.Substring(7).Trim() : "");
                        if (key.StartsWith("wifi:") || key.StartsWith("net:"))
                            return DoAction("unrule", "Forgetting the rule", delegate { ForgetRule(key); });
                        break;
                    }
                case "NETCHECK":
                    Reconcile("check");
                    return "ok=1\nhealth=" + health + "\nportal=" + (portalPaused ? "1" : "0") + "\nmsg=" + lastMsg;
                case "DOH":
                    if (arg == "1" || arg == "0") return DoAction("doh " + arg, "Updating encryption", delegate { SetDoh(arg == "1"); });
                    break;
                case "RESTORE":
                    return DoAction("restore", "Restoring your DNS settings", RestoreAll);
                case "PROVIDER":
                    if (arg == "quad9" || arg == "cloudflare") { SetReg("Provider", arg); return "ok=1"; }
                    break;
            }
            return "ok=0\nmsg=Unknown command";
        }
    }
}
