// DNS Switch service, part 2: per-network rules, and Wi-Fi sign-in pages (captive portals).
//
// Rules: "on this network, always use Quad9 / Cloudflare / normal DNS", keyed by Wi-Fi name (SSID) or, for
// wired networks, by Windows' network profile name. A rule applies when you connect to that network; your
// own choice (DefaultMode) applies everywhere else.
//
// Sign-in pages: hotel and airport Wi-Fi only lets you online after a sign-in page, and that page can't load
// while DNS goes to Quad9 (encrypted DNS never falls back). When lookups through Quad9 fail, the service asks
// the network's own DNS for Microsoft's connectivity-test page (the same probe Windows uses). A redirect or a
// different page means a sign-in page: the adapter goes back to automatic DNS until the probe passes, then
// Quad9 comes back. If the probe passes through the network's DNS but not through Quad9, the network blocks
// Quad9: nothing is changed, the status says so, and a rule can pick something else for that network.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace DnsSwitch
{
    class NetInfo
    {
        public int Index;
        public bool Wireless;
        public string Guid, Gateway, Key, Name, Adapter;
    }

    partial class Core
    {
        const string RulesPath = RegPath + @"\Rules";
        const string ProbeHost = "www.msftconnecttest.com";
        const string ProbePath = "/connecttest.txt";
        const string ProbeBody = "Microsoft Connect Test";

        string lastNetKey;                     // null until the first check after start
        NetInfo cachedNet;                     // last network seen, for STATUS
        volatile bool portalPaused;
        string portalNetKey = "";
        DateTime portalSince;
        int portalEvents;                      // counts pauses, so the tray app can notify once per pause
        volatile string health = "";           // "", ok, portal, blocked, offline
        DateTime lastHealthCheck = DateTime.MinValue;
        Timer portalTimer;

        void StartNetworks()
        {
            portalTimer = new Timer(delegate { PortalTick(); }, null, Timeout.Infinite, Timeout.Infinite);
        }

        void StopNetworks()
        {
            if (portalTimer != null) portalTimer.Dispose();
        }

        // ---------- which network are we on ----------
        // The connected physical adapter with the lowest interface metric (the one Windows prefers).
        NetInfo CurrentNetwork(Ps ps)
        {
            var lines = ps.Run(
@"$ads = @(Get-NetAdapter -Physical -ErrorAction SilentlyContinue | Where-Object { $_.InterfaceOperationalStatus -eq 1 })
$best = $ads | Sort-Object { $m = (Get-NetIPInterface -InterfaceIndex $_.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue).InterfaceMetric; if ($m -eq $null) { 9999 } else { $m } } | Select-Object -First 1
if ($best) {
  $prof = (Get-NetConnectionProfile -InterfaceIndex $best.ifIndex -ErrorAction SilentlyContinue | Select-Object -First 1).Name
  $gw = (Get-NetRoute -InterfaceIndex $best.ifIndex -DestinationPrefix 0.0.0.0/0 -ErrorAction SilentlyContinue | Sort-Object RouteMetric | Select-Object -First 1).NextHop
  '{0}|{1}|{2}|{3}|{4}|{5}' -f $best.ifIndex, ($best.NdisPhysicalMedium -eq 9), $best.InterfaceGuid, $gw, $prof, $best.Name
}", null);
            if (lines.Count == 0) return null;
            var p = lines[0].Split(new[] { '|' }, 6);
            if (p.Length < 6) return null;
            var n = new NetInfo();
            n.Index = int.Parse(p[0]);
            n.Wireless = p[1] == "True";
            n.Guid = p[2];
            n.Gateway = p[3];
            n.Adapter = p[5];
            string ssid = n.Wireless ? Ssid(n.Adapter) : null;
            if (!string.IsNullOrEmpty(ssid)) { n.Key = "wifi:" + ssid; n.Name = ssid; }
            else { n.Name = string.IsNullOrEmpty(p[4]) ? n.Adapter : p[4]; n.Key = "net:" + n.Name; }
            string test = GetReg("TestNetwork", "");   // developer test hook (admin-only): pretend to be on another Wi-Fi
            if (test != "") { n.Key = "wifi:" + test; n.Name = test; }
            return n;
        }

        // The Wi-Fi name of an adapter, from "netsh wlan show interfaces" (one block per Wi-Fi adapter).
        static string Ssid(string adapter)
        {
            string o = RunExe(Path.Combine(Environment.SystemDirectory, "netsh.exe"), "wlan show interfaces", 10000);
            string first = null;
            foreach (var block in Regex.Split(o, @"\r?\n\s*\r?\n"))
            {
                var m = Regex.Match(block, @"^\s*SSID\s*:\s*(.+?)\s*$", RegexOptions.Multiline);
                if (!m.Success) continue;
                if (first == null) first = m.Groups[1].Value;
                // The adapter's name is one of the values in its block (labels differ by Windows language).
                if (Regex.IsMatch(block, @":\s*" + Regex.Escape(adapter) + @"\s*$", RegexOptions.Multiline)) return m.Groups[1].Value;
            }
            return first;
        }

        // DNS servers the network handed out (DHCP), then the gateway.
        static List<IPAddress> NetworkDns(NetInfo n)
        {
            var list = new List<IPAddress>();
            using (var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\" + n.Guid))
            {
                string v = k == null ? null : k.GetValue("DhcpNameServer") as string;
                foreach (var s in (v ?? "").Split(new[] { ' ', ',', ';', '\0' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    IPAddress ip;
                    if (IPAddress.TryParse(s, out ip) && ip.AddressFamily == AddressFamily.InterNetwork) list.Add(ip);
                }
            }
            IPAddress gw;
            if (IPAddress.TryParse(n.Gateway ?? "", out gw) && !list.Contains(gw)) list.Add(gw);
            return list;
        }

        // ---------- rules ----------
        string GetRule(string key)
        {
            using (var k = Registry.LocalMachine.OpenSubKey(RulesPath)) return k == null ? null : k.GetValue(key) as string;
        }

        void SetRule(string key, string action)
        {
            using (var k = Registry.LocalMachine.CreateSubKey(RulesPath))
            {
                if (action == null) k.DeleteValue(key, false);
                else k.SetValue(key, action);
            }
        }

        List<KeyValuePair<string, string>> AllRules()
        {
            var list = new List<KeyValuePair<string, string>>();
            using (var k = Registry.LocalMachine.OpenSubKey(RulesPath))
                if (k != null)
                    foreach (var name in k.GetValueNames())
                        list.Add(new KeyValuePair<string, string>(name, k.GetValue(name) as string ?? ""));
            return list;
        }

        static string Label(string mode)
        {
            return mode == "quad9" ? "Quad9" : mode == "cloudflare" ? "the Cloudflare client" : "normal DNS";
        }

        static string Display(string key)
        {
            int i = key.IndexOf(':');
            return i >= 0 ? key.Substring(i + 1) : key;
        }

        void ApplyMode(string mode)
        {
            if (mode == "quad9") UseQuad9();
            else if (mode == "cloudflare") UseCloudflare();
            else UseOff();
        }

        string DefaultMode { get { return GetReg("DefaultMode", GetReg("Mode", "off")); } }

        // A choice made in the app: it becomes the default for networks without a rule.
        void ManualSet(string mode)
        {
            SetReg("DefaultMode", mode);
            SetReg("RuleActive", "");
            ClearPortal();
            health = "";
            ApplyMode(mode);
            if (mode == "quad9") debounceTimer.Change(3000, Timeout.Infinite);   // check the network soon
        }

        // RULE <quad9|cloudflare|off|none> for the network we're on now.
        void RuleForCurrent(string action)
        {
            var net = CurrentNetwork(actPs);
            if (net == null) throw new Exception("Not connected to a network");
            cachedNet = net;
            lastNetKey = net.Key;
            if (action == "none")
            {
                SetRule(net.Key, null);
                if (GetReg("RuleActive", "") == net.Key)
                {
                    SetReg("RuleActive", "");
                    if (GetReg("Mode", "off") != DefaultMode) ApplyMode(DefaultMode);
                }
                lastMsg = "No rule for " + net.Name + ": your usual choice applies";
                return;
            }
            SetRule(net.Key, action);
            SetReg("RuleActive", net.Key);
            ClearPortal();
            ApplyMode(action);
            lastMsg = "On " + net.Name + ", always " + Label(action);
            if (action == "quad9") debounceTimer.Change(3000, Timeout.Infinite);
        }

        // UNRULE <escaped key>: forget a rule (from the settings menu, possibly for another network).
        void ForgetRule(string key)
        {
            SetRule(key, null);
            if (GetReg("RuleActive", "") == key)
            {
                SetReg("RuleActive", "");
                if (GetReg("Mode", "off") != DefaultMode) ApplyMode(DefaultMode);
            }
            lastMsg = "Forgot the rule for " + Display(key);
        }

        // Called from Reconcile (under actionGate) when the network differs from the last one seen.
        void OnNetworkChanged(NetInfo net, bool firstCheck)
        {
            ClearPortal();
            health = "";
            lastHealthCheck = DateTime.MinValue;
            Log("network: " + (net == null ? "none" : net.Name + " (" + net.Adapter + ")") + (firstCheck ? " [service start]" : ""));
            if (net == null) return;
            string rule = GetRule(net.Key);
            string active = GetReg("RuleActive", "");
            string target = rule ?? (active != "" ? DefaultMode : null);   // leaving a rule's network: back to the default
            SetReg("RuleActive", rule != null ? net.Key : "");
            if (target == null || target == GetReg("Mode", "off")) return;
            if (target == "cloudflare" && !WarpInstalled) { Log("rule wants the Cloudflare client, which isn't installed"); return; }
            busy = true; busyText = "Applying the rule for " + net.Name;
            try
            {
                ApplyMode(target);
                lastMsg = rule != null ? "On " + net.Name + ": " + Label(target) + " (rule)" : "Back to your usual choice: " + Label(target);
                Log(lastMsg);
            }
            catch (Exception ex) { Log("applying the rule failed: " + ex.Message); lastMsg = "Error: " + ex.Message; }
            finally { busy = false; busyText = ""; }
        }

        // ---------- probes ----------
        // GET http://www.msftconnecttest.com/connecttest.txt. With via == null the name is looked up through
        // Windows (Quad9 when it's on); otherwise the request goes to that address. True = real internet.
        bool Probe(IPAddress via, out int status, out string body)
        {
            status = 0; body = "";
            string test = GetReg("TestProbeUrl", "");   // developer test hook (admin-only registry value)
            if (via == null)
            {
                if (Simulating("dnsfail")) { body = "simulated DNS failure"; return false; }
                if (test == "")
                {
                    var t = Task.Run(() => Dns.GetHostAddresses(ProbeHost));
                    try
                    {
                        if (!t.Wait(6000)) { body = "DNS timed out"; return false; }
                    }
                    catch (AggregateException ex) { body = "DNS failed: " + ex.InnerException.Message; return false; }
                    via = t.Result.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                    if (via == null) { body = "no IPv4 address"; return false; }
                }
            }
            string url = test != "" ? test : "http://" + via + ProbePath;
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Proxy = null;
            req.AllowAutoRedirect = false;
            req.KeepAlive = false;
            req.Timeout = 6000;
            req.ReadWriteTimeout = 6000;
            req.UserAgent = "Microsoft NCSI";
            if (test == "") req.Host = ProbeHost;
            HttpWebResponse resp;
            try { resp = (HttpWebResponse)req.GetResponse(); }
            catch (WebException ex)
            {
                resp = ex.Response as HttpWebResponse;
                if (resp == null) { body = ex.Status.ToString(); return false; }
            }
            using (resp)
            {
                status = (int)resp.StatusCode;
                using (var r = new StreamReader(resp.GetResponseStream()))
                {
                    var b = new char[2048];
                    int n = r.Read(b, 0, b.Length);
                    body = new string(b, 0, Math.Max(n, 0));
                }
            }
            return status == 200 && body.Trim() == ProbeBody;
        }

        // A sign-in page answers the probe with a redirect, "511 Network Authentication Required", or its own page.
        static bool LooksLikePortal(int status, string body)
        {
            if (status >= 300 && status < 400) return true;
            if (status == 511) return true;
            return status == 200 && body.Trim() != ProbeBody;
        }

        // Minimal DNS A-record lookup straight to one server over UDP (bypasses Windows' resolver on purpose:
        // used only to reach the network's own DNS while Quad9 isn't getting through).
        static IPAddress QueryA(IPAddress server, string name, int timeoutMs)
        {
            var q = new List<byte>();
            var rnd = new Random();
            ushort id = (ushort)rnd.Next(1, 65535);
            q.Add((byte)(id >> 8)); q.Add((byte)id);
            q.Add(0x01); q.Add(0x00);             // recursion desired
            q.Add(0); q.Add(1); q.Add(0); q.Add(0); q.Add(0); q.Add(0); q.Add(0); q.Add(0);
            foreach (var label in name.Split('.'))
            {
                var b = Encoding.ASCII.GetBytes(label);
                q.Add((byte)b.Length);
                q.AddRange(b);
            }
            q.Add(0);
            q.Add(0); q.Add(1);                   // type A
            q.Add(0); q.Add(1);                   // class IN
            using (var udp = new UdpClient(AddressFamily.InterNetwork))
            {
                udp.Client.ReceiveTimeout = timeoutMs;
                try
                {
                    udp.Connect(server, 53);
                    udp.Send(q.ToArray(), q.Count);
                    IPEndPoint from = null;
                    byte[] r = udp.Receive(ref from);
                    if (r.Length < 12 || r[0] != (byte)(id >> 8) || r[1] != (byte)id) return null;
                    int answers = (r[6] << 8) | r[7];
                    int pos = 12;
                    pos = SkipName(r, pos) + 4;           // the question
                    for (int i = 0; i < answers && pos + 10 <= r.Length; i++)
                    {
                        pos = SkipName(r, pos);
                        int type = (r[pos] << 8) | r[pos + 1];
                        int len = (r[pos + 8] << 8) | r[pos + 9];
                        pos += 10;
                        if (type == 1 && len == 4 && pos + 4 <= r.Length)
                            return new IPAddress(new[] { r[pos], r[pos + 1], r[pos + 2], r[pos + 3] });
                        pos += len;
                    }
                }
                catch (SocketException) { }
            }
            return null;
        }

        static int SkipName(byte[] r, int pos)
        {
            while (pos < r.Length)
            {
                byte b = r[pos];
                if (b == 0) return pos + 1;
                if ((b & 0xC0) == 0xC0) return pos + 2;   // compression pointer
                pos += b + 1;
            }
            return pos;
        }

        // ---------- health check and the sign-in pause ----------
        // Runs outside actionGate (probes can take seconds); takes the gate only to change settings.
        void CheckNetwork(NetInfo net, bool force)
        {
            if (net == null || portalPaused) return;
            if (GetReg("Mode", "off") != "quad9") { health = ""; return; }
            // Quiet unless something looks wrong: every minute while unhealthy, every 10 minutes when fine.
            double age = (DateTime.UtcNow - lastHealthCheck).TotalMinutes;
            if (!force && ((health == "ok" && age < 10) || age < 1)) return;
            lastHealthCheck = DateTime.UtcNow;

            int st; string body;
            if (Probe(null, out st, out body)) { SetHealth("ok", null); return; }
            Log("probe through Quad9 failed on " + net.Name + ": " + (st > 0 ? "HTTP " + st : body));

            IPAddress addr = null;
            foreach (var dns in NetworkDns(net))
            {
                addr = QueryA(dns, ProbeHost, 2500);
                if (addr != null) { Log("the network's DNS (" + dns + ") answered " + addr); break; }
            }
            if (addr == null && GetReg("TestProbeUrl", "") == "") { SetHealth("offline", null); Log("the network's own DNS didn't answer either"); return; }

            int st2; string body2;
            if (Probe(addr, out st2, out body2))
            {
                SetHealth("blocked", "This network blocks " + (DohActive(actPs) ? "encrypted DNS to Quad9" : "Quad9"));
                Log(lastMsg);
                return;
            }
            if (LooksLikePortal(st2, body2)) { Pause(net, st2); return; }
            SetHealth("offline", null);
            Log("no internet on " + net.Name + " (" + (st2 > 0 ? "HTTP " + st2 : body2) + ")");
        }

        void SetHealth(string h, string msg)
        {
            health = h;
            if (msg != null) lastMsg = msg;
        }

        void Pause(NetInfo net, int status)
        {
            if (!Monitor.TryEnter(actionGate, 5000)) return;   // a switch is in progress; the next check retries
            try
            {
                if (GetReg("Mode", "off") != "quad9") return;
                Log("sign-in page on " + net.Name + " (HTTP " + status + "): automatic DNS until signed in");
                // Back to the network's own DNS. Not RestoreOriginals: a hand-set server from home (say a
                // Pi-hole) wouldn't work here, and the saved originals must stay for when Quad9 is switched off.
                var args = new Dictionary<string, object>();
                args["idx"] = Adapters(actPs).Where(a => a.Status == "Up").Select(a => a.Index).ToArray();
                actPs.Run("param($idx) foreach ($i in $idx) { Set-DnsClientServerAddress -InterfaceIndex $i -ResetServerAddresses }", args);
                FlushCache();
                portalPaused = true;
                portalNetKey = net.Key;
                portalSince = DateTime.UtcNow;
                portalEvents++;
                health = "portal";
                lastMsg = "Sign-in needed on " + net.Name + ": encrypted DNS paused";
                portalTimer.Change(5000, 5000);
            }
            finally { Monitor.Exit(actionGate); }
        }

        void ClearPortal()
        {
            portalPaused = false;
            portalNetKey = "";
            if (portalTimer != null) portalTimer.Change(Timeout.Infinite, Timeout.Infinite);
            if (health == "portal") health = "";
        }

        // Every 5 s while paused (15 s after 5 minutes): once the probe passes, Quad9 comes back.
        void PortalTick()
        {
            if (!portalPaused || stopping) { portalTimer.Change(Timeout.Infinite, Timeout.Infinite); return; }
            try
            {
                if ((DateTime.UtcNow - portalSince).TotalMinutes > 5) portalTimer.Change(15000, 15000);
                int st; string body;
                if (!Probe(null, out st, out body)) return;          // still behind the sign-in page
                if (!Monitor.TryEnter(actionGate, 5000)) return;
                try
                {
                    if (!portalPaused) return;
                    var ads = Adapters(actPs);
                    SaveOriginals(ads);
                    SetQuad9Servers(ads.Select(a => a.Index));
                    FlushCache();
                    ClearPortal();
                    lastHealthCheck = DateTime.MinValue;
                    if (Probe(null, out st, out body)) { health = "ok"; lastMsg = "Signed in: encrypted DNS is back on"; }
                    else { health = "blocked"; lastMsg = "Signed in, but this network blocks " + (DohActive(actPs) ? "encrypted DNS to Quad9" : "Quad9"); }
                    Log(lastMsg);
                }
                finally { Monitor.Exit(actionGate); }
            }
            catch (Exception ex) { Log("sign-in check failed: " + ex.Message); }
        }

        // STATUS lines for networks.
        void AppendNetworkStatus(StringBuilder sb)
        {
            var net = cachedNet;
            sb.Append("network=").Append(net == null ? "" : net.Name).Append('\n');
            sb.Append("networkWireless=").Append(net != null && net.Wireless ? "1" : "0").Append('\n');
            sb.Append("rule=").Append(net == null ? "" : GetRule(net.Key) ?? "").Append('\n');
            sb.Append("health=").Append(health).Append('\n');
            sb.Append("portal=").Append(portalPaused ? "1" : "0").Append('\n');
            sb.Append("portalEvents=").Append(portalEvents).Append('\n');
            sb.Append("rules=").Append(string.Join(";", AllRules().Select(r => Uri.EscapeDataString(r.Key) + "|" + r.Value))).Append('\n');
        }
    }
}
