// DNS Switch: tray app + popup. Talks to the DnsSwitch service over \\.\pipe\DnsSwitch.
// C# 5 / .NET Framework 4.8 WinForms. Build with tools\build.ps1.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("DNS Switch")]
[assembly: System.Reflection.AssemblyDescription("Switch Windows DNS between Quad9 and the Cloudflare One client")]

namespace DnsSwitch
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            if (args.Length >= 2 && args[0] == "--make-icon") { IconArt.WriteIco(args[1]); return; }
            // Developer options: --make-icon <file.ico>; --shot <folder> [scale] renders the panel in sample states to PNGs.
            if (args.Length >= 2 && args[0] == "--shot") { Shots.Run(args[1], args.Length >= 3 ? float.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture) : 0f); return; }
            bool created;
            using (var mutex = new Mutex(true, @"Local\DnsSwitchUI", out created))
            {
                var showEvt = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\DnsSwitchUI.Show");
                if (!created) { Native.AllowSetForegroundWindow(-1); showEvt.Set(); return; }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new TrayApp(showEvt, !args.Contains("--tray")));
                GC.KeepAlive(mutex);
            }
        }
    }

    // ---------------------------------------------------------------- native helpers
    static class Native
    {
        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
        [StructLayout(LayoutKind.Sequential)]
        public struct APPBARDATA { public int cbSize; public IntPtr hWnd; public uint uCallbackMessage; public uint uEdge; public RECT rc; public IntPtr lParam; }

        [DllImport("user32.dll")] public static extern bool AllowSetForegroundWindow(int pid);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, IntPtr pid);
        [DllImport("kernel32.dll")] public static extern uint GetCurrentThreadId();
        [DllImport("user32.dll")] public static extern bool AttachThreadInput(uint a, uint b, bool attach);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] public static extern IntPtr MonitorFromPoint(POINT pt, uint flags);
        [DllImport("shcore.dll")] public static extern int GetDpiForMonitor(IntPtr mon, int type, out uint dx, out uint dy);
        [DllImport("shell32.dll")] public static extern IntPtr SHAppBarMessage(uint msg, ref APPBARDATA d);

        // Scale factor (1.0 = 96 DPI) of the monitor under a screen point.
        public static float ScaleAt(Point p)
        {
            try
            {
                var pt = new POINT(); pt.X = p.X; pt.Y = p.Y;
                uint dx, dy;
                if (GetDpiForMonitor(MonitorFromPoint(pt, 2), 0, out dx, out dy) == 0 && dx > 0) return dx / 96f;
            }
            catch { }
            return 1f;
        }

        // Taskbar edge (0 left, 1 top, 2 right, 3 bottom) and thickness in pixels, also when it auto-hides.
        public static int TaskbarEdge(out Rectangle rect)
        {
            var d = new APPBARDATA();
            d.cbSize = Marshal.SizeOf(typeof(APPBARDATA));
            rect = Rectangle.Empty;
            if (SHAppBarMessage(5 /* ABM_GETTASKBARPOS */, ref d) == IntPtr.Zero) return 3;
            rect = Rectangle.FromLTRB(d.rc.L, d.rc.T, d.rc.R, d.rc.B);
            return (int)d.uEdge;
        }

        [DllImport("user32.dll")] static extern IntPtr LoadCursor(IntPtr inst, IntPtr id);

        // A cursor from the user's current Windows pointer scheme (WinForms' Cursors.Hand is its own built-in hand).
        public static Cursor SystemCursor(int id, Cursor fallback)
        {
            IntPtr h = LoadCursor(IntPtr.Zero, (IntPtr)id);
            return h == IntPtr.Zero ? fallback : new Cursor(h);
        }

        [DllImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")] public static extern uint WindowPid(IntPtr h, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder s, int n);

        public delegate IntPtr HookProc(int code, IntPtr w, IntPtr l);
        [DllImport("user32.dll", SetLastError = true)] public static extern IntPtr SetWindowsHookEx(int id, HookProc fn, IntPtr mod, uint thread);
        [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr h, int code, IntPtr w, IntPtr l);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandle(string name);
        [StructLayout(LayoutKind.Sequential)] public struct MSLLHOOKSTRUCT { public POINT pt; public uint mouseData, flags, time; public IntPtr extra; }

        public delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);
        [DllImport("user32.dll")] public static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEventProc fn, uint pid, uint tid, uint flags);
        [DllImport("user32.dll")] public static extern bool UnhookWinEvent(IntPtr h);

        public static void ScaleMenu(ToolStripDropDown m, float scale)
        {
            m.Font = new Font("Segoe UI", 12f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
        }
    }

    // ---------------------------------------------------------------- service client
    static class SvcClient
    {
        public static Dictionary<string, string> Call(string cmd)
        {
            var d = new Dictionary<string, string>();
            try
            {
                using (var p = new NamedPipeClientStream(".", "DnsSwitch", PipeDirection.InOut))
                {
                    p.Connect(2500);
                    var w = new StreamWriter(p, new UTF8Encoding(false));
                    w.Write(cmd + "\n");
                    w.Flush();
                    string all = new StreamReader(p, Encoding.UTF8).ReadToEnd();
                    foreach (var raw in all.Split('\n'))
                    {
                        string line = raw.TrimEnd('\r');
                        int i = line.IndexOf('=');
                        if (i > 0) d[line.Substring(0, i)] = line.Substring(i + 1);
                    }
                }
            }
            catch (Exception ex) { d["svcError"] = ex.Message; }
            return d;
        }
    }

    class State
    {
        public bool ServiceOk;
        public string Mode = "off", Provider = "quad9", Effective = "", Warp = "", WarpNet = "", WarpMode = "";
        public bool Doh, DohActive, Busy, DohSupported = true, WarpLocked;
        public string BusyText = "", Msg = "";
        public List<string[]> Adapters = new List<string[]>();
        // networks: the one we're on, its rule (quad9/cloudflare/off or ""), health (ok/portal/blocked/offline)
        public string NetName = "", Rule = "", Health = "";
        public bool Portal;
        public int PortalEvents;
        public List<KeyValuePair<string, string>> Rules = new List<KeyValuePair<string, string>>();   // key -> action

        public static State From(Dictionary<string, string> d)
        {
            var s = new State();
            string v;
            s.ServiceOk = d.ContainsKey("ok") && !d.ContainsKey("svcError");
            if (!s.ServiceOk) return s;
            if (d.TryGetValue("mode", out v)) s.Mode = v;
            if (d.TryGetValue("provider", out v)) s.Provider = v;
            if (d.TryGetValue("effective", out v)) s.Effective = v;
            if (d.TryGetValue("warp", out v)) s.Warp = v;
            if (d.TryGetValue("warpNet", out v)) s.WarpNet = v;
            if (d.TryGetValue("warpMode", out v)) s.WarpMode = v;
            if (d.TryGetValue("busyText", out v)) s.BusyText = v;
            if (d.TryGetValue("msg", out v)) s.Msg = v;
            s.Doh = d.TryGetValue("doh", out v) && v == "1";
            s.DohActive = d.TryGetValue("dohActive", out v) && v == "1";
            s.DohSupported = !d.TryGetValue("dohSupported", out v) || v != "0";
            s.WarpLocked = d.TryGetValue("warpLocked", out v) && v == "1";
            s.Busy = d.TryGetValue("busy", out v) && v == "1";
            if (d.TryGetValue("adapters", out v))
                foreach (var a in v.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                    s.Adapters.Add(a.Split('|'));
            if (d.TryGetValue("network", out v)) s.NetName = v;
            if (d.TryGetValue("rule", out v)) s.Rule = v;
            if (d.TryGetValue("health", out v)) s.Health = v;
            s.Portal = d.TryGetValue("portal", out v) && v == "1";
            if (d.TryGetValue("portalEvents", out v)) int.TryParse(v, out s.PortalEvents);
            if (d.TryGetValue("rules", out v))
                foreach (var r in v.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var kv = r.Split('|');
                    if (kv.Length == 2) s.Rules.Add(new KeyValuePair<string, string>(Uri.UnescapeDataString(kv[0]), kv[1]));
                }
            return s;
        }

        // While a Wi-Fi sign-in page has Quad9 paused, the app still counts as on (Quad9 comes back by itself).
        public bool On { get { return Effective == "quad9" || Effective == "cloudflare" || Portal; } }
        // An organisation-managed Cloudflare client that is connected can't be switched off from here.
        public bool LockedOn { get { return Effective == "cloudflare" && WarpLocked; } }
        public string Shown { get { return Portal ? "quad9" : On ? Effective : Provider; } }
        public bool Encrypted { get { return Effective == "cloudflare" || (Effective == "quad9" && DohActive && Health != "blocked"); } }

        public static string ModeLabel(string mode)
        {
            return mode == "quad9" ? "Quad9" : mode == "cloudflare" ? "Cloudflare" : mode == "off" ? "Normal DNS" : "";
        }

        public string WarpModeText
        {
            get
            {
                string m = (WarpMode ?? "").ToLowerInvariant();
                if (m == "dot") return "DNS over TLS";
                if (m == "doh") return "DNS over HTTPS";
                if (m.StartsWith("warp") && m.Contains("doh")) return "WARP + DNS over HTTPS";
                if (m.StartsWith("tunnel")) return "WARP tunnel";
                if (m.Contains("overtls")) return "DNS over TLS";
                if (m.Contains("overhttps") && m.Contains("warp")) return "WARP + DNS over HTTPS";
                if (m.Contains("overhttps")) return "DNS over HTTPS";
                if (m.Contains("proxy")) return "local proxy";
                if (m.Contains("warp")) return "WARP tunnel";
                return "encrypted";
            }
        }

        public string Headline
        {
            get
            {
                if (!ServiceOk) return "Service not running";
                if (Portal) return "Sign-in needed";
                if (Effective == "offline") return "No network";
                if (Effective == "quad9" && Health == "blocked") return "Quad9 blocked here";
                return On ? "Connected" : "Disconnected";
            }
        }

        public string Subline
        {
            get
            {
                if (!ServiceOk) return "The DNS Switch service isn't answering";
                if (Portal) return "Encrypted DNS paused for this Wi-Fi's sign-in page";
                if (Effective == "quad9" && Health == "blocked") return "This network blocks it · set a rule below";
                switch (Effective)
                {
                    case "quad9": return DohActive ? "Quad9 · encrypted (DNS over HTTPS)" : DohSupported ? "Quad9 · not encrypted" : "Quad9 · encryption needs Windows 11";
                    case "cloudflare": return "Cloudflare One client · " + (WarpLocked ? "managed by your org" : WarpModeText);
                    case "switching": return "Cloudflare client is switching…";
                    case "offline": return "Waiting for Wi-Fi or Ethernet";
                    default: return "Using your normal DNS settings";
                }
            }
        }

        public string Servers
        {
            get
            {
                if (Effective == "cloudflare") return "Cloudflare (via client)";
                var up = Adapters.Where(a => a.Length >= 3 && a[1] == "Up").ToList();
                if (up.Count == 0) return "—";
                return up[0][2].Length > 0 ? up[0][2] : "automatic";
            }
        }

        // Network row: the Wi-Fi name (or wired network name), plus its rule if it has one.
        public string Network
        {
            get
            {
                if (NetName == "") return "Not connected";
                return Rule == "" ? NetName + "  ›" : NetName + " · " + ModeLabel(Rule) + "  ›";
            }
        }
    }

    // ---------------------------------------------------------------- theme
    class Theme
    {
        public Color Bg, Card, CardLine, Text, Sub, Track, Knob, Seg, SegSel, Border, Good, Warn, Bad;
        public bool Dark;

        public static bool SystemDark()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    object v = k == null ? null : k.GetValue("AppsUseLightTheme");
                    return v is int && (int)v == 0;
                }
            }
            catch { return false; }
        }

        public static Theme Get(bool dark)
        {
            var t = new Theme();
            t.Dark = dark;
            t.Good = Color.FromArgb(0x1F, 0xB0, 0x6A);
            t.Warn = Color.FromArgb(0xE8, 0x9B, 0x22);
            t.Bad = Color.FromArgb(0xE0, 0x4F, 0x4F);
            if (dark)
            {
                t.Bg = Color.FromArgb(0x1B, 0x1E, 0x24);
                t.Card = Color.FromArgb(0x25, 0x29, 0x31);
                t.CardLine = Color.FromArgb(0x31, 0x36, 0x40);
                t.Text = Color.FromArgb(0xF2, 0xF4, 0xF7);
                t.Sub = Color.FromArgb(0x9A, 0xA3, 0xB2);
                t.Track = Color.FromArgb(0x3A, 0x40, 0x4C);
                t.Knob = Color.White;
                t.Seg = Color.FromArgb(0x25, 0x29, 0x31);
                t.SegSel = Color.FromArgb(0x38, 0x3E, 0x4A);
                t.Border = Color.FromArgb(0x3A, 0x40, 0x4C);
            }
            else
            {
                t.Bg = Color.FromArgb(0xF5, 0xF6, 0xF8);
                t.Card = Color.White;
                t.CardLine = Color.FromArgb(0xE7, 0xE9, 0xEE);
                t.Text = Color.FromArgb(0x1A, 0x1E, 0x26);
                t.Sub = Color.FromArgb(0x5E, 0x67, 0x75);
                t.Track = Color.FromArgb(0xC8, 0xCD, 0xD5);
                t.Knob = Color.White;
                t.Seg = Color.FromArgb(0xE8, 0xEA, 0xEF);
                t.SegSel = Color.White;
                t.Border = Color.FromArgb(0xD5, 0xD9, 0xE0);
            }
            return t;
        }
    }

    class MenuColors : ProfessionalColorTable
    {
        readonly Theme t;
        public MenuColors(Theme t) { this.t = t; UseSystemColors = false; }
        public override Color ToolStripDropDownBackground { get { return t.Card; } }
        public override Color ImageMarginGradientBegin { get { return t.Card; } }
        public override Color ImageMarginGradientMiddle { get { return t.Card; } }
        public override Color ImageMarginGradientEnd { get { return t.Card; } }
        public override Color MenuBorder { get { return t.Border; } }
        public override Color MenuItemBorder { get { return t.SegSel; } }
        public override Color MenuItemSelected { get { return t.SegSel; } }
        public override Color MenuItemSelectedGradientBegin { get { return t.SegSel; } }
        public override Color MenuItemSelectedGradientEnd { get { return t.SegSel; } }
        public override Color SeparatorDark { get { return t.CardLine; } }
        public override Color SeparatorLight { get { return t.CardLine; } }
        public override Color CheckBackground { get { return t.SegSel; } }
        public override Color CheckSelectedBackground { get { return t.SegSel; } }
        public override Color CheckPressedBackground { get { return t.SegSel; } }
    }

    class MenuRenderer : ToolStripProfessionalRenderer
    {
        readonly Theme t;
        public MenuRenderer(Theme t) : base(new MenuColors(t)) { this.t = t; RoundedEdges = false; }
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? t.Text : t.Sub;
            base.OnRenderItemText(e);
        }
        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = e.ImageRectangle;
            using (var b = new SolidBrush(t.Good))
                g.FillEllipse(b, r.X + r.Width / 2f - 4, r.Y + r.Height / 2f - 4, 8, 8);
        }
    }

    // ---------------------------------------------------------------- icons
    static class IconArt
    {
        public static GraphicsPath Shield(float x, float y, float s)
        {
            Func<float, float, PointF> P = (u, v) => new PointF(x + u * s, y + v * s);
            var p = new GraphicsPath();
            p.AddBezier(P(0.5f, 0.04f), P(0.62f, 0.12f), P(0.76f, 0.15f), P(0.91f, 0.16f));
            p.AddLine(P(0.91f, 0.16f), P(0.91f, 0.47f));
            p.AddBezier(P(0.91f, 0.47f), P(0.91f, 0.73f), P(0.73f, 0.88f), P(0.5f, 0.97f));
            p.AddBezier(P(0.5f, 0.97f), P(0.27f, 0.88f), P(0.09f, 0.73f), P(0.09f, 0.47f));
            p.AddLine(P(0.09f, 0.47f), P(0.09f, 0.16f));
            p.AddBezier(P(0.09f, 0.16f), P(0.24f, 0.15f), P(0.38f, 0.12f), P(0.5f, 0.04f));
            p.CloseFigure();
            return p;
        }

        public static Bitmap Render(int size, Color c1, Color c2, bool on)
        {
            var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);
                using (var path = Shield(0, 0, size))
                using (var br = new LinearGradientBrush(new RectangleF(0, 0, size, size), c1, c2, 90f))
                    g.FillPath(br, path);
                float pw = size * 0.56f, ph = Math.Max(size * 0.27f, 5f);
                float px = (size - pw) / 2f, py = size * 0.47f - ph / 2f;
                using (var pill = Round(px, py, pw, ph, ph / 2f))
                using (var wb = new SolidBrush(Color.White))
                    g.FillPath(wb, pill);
                float pad = Math.Max(size * 0.045f, 1f);
                float kd = ph - pad * 2;
                float kx = on ? px + pw - pad - kd : px + pad;
                using (var kb = new SolidBrush(on ? c2 : Color.FromArgb(150, c2)))
                    g.FillEllipse(kb, kx, py + pad, kd, kd);
            }
            return bmp;
        }

        public static GraphicsPath Round(float x, float y, float w, float h, float r)
        {
            var p = new GraphicsPath();
            float d = Math.Min(r * 2, Math.Min(w, h));
            p.AddArc(x, y, d, d, 180, 90);
            p.AddArc(x + w - d, y, d, d, 270, 90);
            p.AddArc(x + w - d, y + h - d, d, d, 0, 90);
            p.AddArc(x, y + h - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static readonly Color AppTop = Color.FromArgb(0x34, 0xD3, 0x8A), AppBottom = Color.FromArgb(0x0F, 0x8A, 0x63);

        public static void WriteIco(string path)
        {
            int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 256 };
            var pngs = new List<byte[]>();
            foreach (int s in sizes)
                using (var b = Render(s, AppTop, AppBottom, true))
                using (var ms = new MemoryStream()) { b.Save(ms, ImageFormat.Png); pngs.Add(ms.ToArray()); }
            using (var f = new BinaryWriter(File.Create(path)))
            {
                f.Write((short)0); f.Write((short)1); f.Write((short)sizes.Length);
                int offset = 6 + 16 * sizes.Length;
                for (int i = 0; i < sizes.Length; i++)
                {
                    f.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                    f.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
                    f.Write((byte)0); f.Write((byte)0);
                    f.Write((short)1); f.Write((short)32);
                    f.Write(pngs[i].Length); f.Write(offset);
                    offset += pngs[i].Length;
                }
                foreach (var p in pngs) f.Write(p);
            }
        }

        [DllImport("user32.dll")] static extern bool DestroyIcon(IntPtr h);

        public static Icon TrayIcon(int size, Color c1, Color c2, bool on, ref IntPtr handle)
        {
            using (var b = Render(size, c1, c2, on))
            {
                IntPtr h = b.GetHicon();
                if (handle != IntPtr.Zero) DestroyIcon(handle);
                handle = h;
                return Icon.FromHandle(h);
            }
        }
    }

    // ---------------------------------------------------------------- tray app
    // What the popup needs from its owner: the tray app, or a stand-in for off-screen previews.
    interface IPopupHost
    {
        State S { get; }
        bool GetStartup();
        void SetStartup(bool on);
        void SetPollFast(bool fast);
        void Refresh();
        void Do(string cmd, string busyText);
        void Verify();
        void ExitApp();
        Rectangle TrayIconRect();
    }

    class TrayApp : ApplicationContext, IPopupHost
    {
        readonly NotifyIcon ni = new NotifyIcon();
        readonly Popup popup;

        [StructLayout(LayoutKind.Sequential)] struct NOTIFYICONIDENTIFIER { public int cbSize; public IntPtr hWnd; public uint uID; public Guid guidItem; }
        [DllImport("shell32.dll")] static extern int Shell_NotifyIconGetRect(ref NOTIFYICONIDENTIFIER id, out Native.RECT r);

        // Where our tray icon is on screen right now (empty if it's in the hidden-icons flyout and that's closed).
        public Rectangle TrayIconRect()
        {
            try
            {
                var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
                var win = typeof(NotifyIcon).GetField("window", flags).GetValue(ni) as NativeWindow;
                var nid = new NOTIFYICONIDENTIFIER();
                nid.cbSize = Marshal.SizeOf(typeof(NOTIFYICONIDENTIFIER));
                nid.hWnd = win.Handle;
                nid.uID = (uint)(int)typeof(NotifyIcon).GetField("id", flags).GetValue(ni);
                Native.RECT r;
                if (Shell_NotifyIconGetRect(ref nid, out r) == 0) return Rectangle.FromLTRB(r.L, r.T, r.R, r.B);
            }
            catch { }
            return Rectangle.Empty;
        }
        readonly System.Windows.Forms.Timer poll = new System.Windows.Forms.Timer();
        readonly ContextMenuStrip menu = new ContextMenuStrip();
        ToolStripMenuItem miHeader, miQuad9, miCf, miOff, miDoh, miStartup;
        IntPtr iconHandle = IntPtr.Zero;
        string iconKey = "";
        bool refreshing;
        State state = new State();
        public State S { get { return state; } private set { state = value; } }

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunName = "DNS Switch";
        const string PrefsKey = @"Software\DNS Switch";

        public TrayApp(EventWaitHandle showEvt, bool showNow)
        {
            popup = new Popup(this);
            popup.CreateControl();
            var h = popup.Handle; // force handle for BeginInvoke

            StartupDefault();
            BuildMenu();
            ni.ContextMenuStrip = menu;
            ni.Text = "DNS Switch";
            UpdateIcon();
            ni.Visible = true;
            ni.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) popup.TogglePopup(); };
            ni.BalloonTipClicked += (s, e) =>
            {
                if (balloonOpensPortal) { try { Process.Start("http://www.msftconnecttest.com/redirect"); } catch { } }
                else popup.ShowPopup();
            };
            Popup.DebugLog("started; tray icon at " + TrayIconRect());

            var t = new Thread(() =>
            {
                while (true)
                {
                    showEvt.WaitOne();
                    try { popup.BeginInvoke((Action)(() => popup.ShowPopup())); } catch { return; }
                }
            });
            t.IsBackground = true;
            t.Start();

            poll.Tick += (s, e) => Refresh();
            poll.Interval = 10000;
            poll.Start();
            Refresh();
            if (showNow) popup.ShowPopup();
        }

        void BuildMenu()
        {
            var th = Theme.Get(Theme.SystemDark());
            menu.Renderer = new MenuRenderer(th);
            menu.BackColor = th.Card;
            miHeader = new ToolStripMenuItem("DNS Switch") { Enabled = false };
            miQuad9 = new ToolStripMenuItem("Quad9", null, (s, e) => Do("SET quad9", "Switching to Quad9"));
            miCf = new ToolStripMenuItem("Cloudflare One client", null, (s, e) => Do("SET cloudflare", "Connecting the Cloudflare client"));
            miOff = new ToolStripMenuItem("Off (your normal DNS)", null, (s, e) => Do("SET off", "Turning off"));
            miDoh = new ToolStripMenuItem("Encrypted DNS for Quad9", null, (s, e) => Do("DOH " + (S.Doh ? "0" : "1"), "Updating encryption"));
            miStartup = new ToolStripMenuItem("Start with Windows", null, (s, e) => { SetStartup(!GetStartup()); });
            menu.Items.AddRange(new ToolStripItem[] {
                miHeader, new ToolStripSeparator(), miQuad9, miCf, miOff, new ToolStripSeparator(), miDoh,
                new ToolStripSeparator(), miStartup,
                new ToolStripMenuItem("Open", null, (s, e) => popup.ShowPopup()),
                new ToolStripMenuItem("Exit", null, (s, e) => ExitApp()) });
            menu.Opening += (s, e) => { SyncMenu(); };
        }

        void SyncMenu()
        {
            var th = Theme.Get(Theme.SystemDark());
            menu.Renderer = new MenuRenderer(th);
            menu.BackColor = th.Card;
            Native.ScaleMenu(menu, Native.ScaleAt(Cursor.Position));
            miHeader.Text = S.Headline + " — " + S.Subline;
            miQuad9.Checked = S.Effective == "quad9" || S.Portal;
            miCf.Checked = S.Effective == "cloudflare";
            miOff.Checked = S.ServiceOk && !S.On;
            miCf.Enabled = S.Warp != "missing";
            miDoh.Checked = S.Doh && S.DohSupported;
            miDoh.Text = S.DohSupported ? "Encrypted DNS for Quad9" : "Encrypted DNS (needs Windows 11)";
            miCf.Text = S.WarpLocked ? "Cloudflare One client (managed)" : "Cloudflare One client";
            miStartup.Checked = GetStartup();
            foreach (ToolStripItem i in new ToolStripItem[] { miQuad9, miCf, miOff, miDoh })
                i.Enabled = S.ServiceOk && !S.Busy
                    && (i != miCf || S.Warp != "missing")
                    && (i != miDoh || S.DohSupported)
                    && ((i != miQuad9 && i != miOff) || !S.LockedOn);
        }

        public bool GetStartup()
        {
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue(RunName) != null;
        }

        public void SetStartup(bool on)
        {
            using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue(RunName, "\"" + Application.ExecutablePath + "\" --tray");
                else k.DeleteValue(RunName, false);
            }
            using (var p = Registry.CurrentUser.CreateSubKey(PrefsKey)) p.SetValue("StartupSet", 1);
        }

        // Start with Windows is on by default: the first run turns it on and remembers that, so turning it
        // off later sticks. When it's on, the entry is rewritten each run so it always points at this exe.
        void StartupDefault()
        {
            try
            {
                bool set;
                using (var p = Registry.CurrentUser.OpenSubKey(PrefsKey)) set = p != null && p.GetValue("StartupSet") != null;
                if (!set || GetStartup()) SetStartup(true);
            }
            catch { }
        }

        public void SetPollFast(bool fast) { poll.Interval = fast ? 2500 : 10000; }

        bool balloonOpensPortal;

        // Tray notifications for things that happen on their own: a Wi-Fi sign-in page, coming back from one,
        // and a network that blocks Quad9.
        void Notify(State prev, State now)
        {
            if (!prev.ServiceOk || !now.ServiceOk) return;   // first status after starting, or service gone
            string net = now.NetName == "" ? "this Wi-Fi" : now.NetName;
            if (now.Portal && now.PortalEvents > prev.PortalEvents)
            {
                balloonOpensPortal = true;
                ni.ShowBalloonTip(10000, "Sign-in needed on " + net,
                    "DNS Switch paused encrypted DNS so the sign-in page can load. Click here to open it.", ToolTipIcon.Info);
            }
            else if (prev.Portal && !now.Portal && now.Effective == "quad9")
            {
                balloonOpensPortal = false;
                ni.ShowBalloonTip(6000, now.Health == "blocked" ? "Signed in, but Quad9 is blocked" : "Signed in",
                    now.Health == "blocked" ? "This network blocks Quad9. Click to choose what to use here."
                                            : "Encrypted DNS is back on.", ToolTipIcon.Info);
            }
            else if (now.Health == "blocked" && prev.Health != "blocked" && now.Effective == "quad9")
            {
                balloonOpensPortal = false;
                ni.ShowBalloonTip(8000, "Quad9 is blocked on " + net,
                    "Lookups through Quad9 aren't getting through here. Click to choose what to use on this network.", ToolTipIcon.Warning);
            }
        }

        public async void Refresh()
        {
            if (refreshing) return;
            refreshing = true;
            try
            {
                var d = await Task.Run(() => SvcClient.Call("STATUS"));
                var prev = S;
                S = State.From(d);
                Notify(prev, S);
                UpdateIcon();
                popup.OnState();
            }
            finally { refreshing = false; }
        }

        public async void Do(string cmd, string busyText)
        {
            popup.LocalBusy = busyText;
            popup.Note = "";
            popup.Invalidate();
            UpdateIcon();
            var d = await Task.Run(() => SvcClient.Call(cmd));
            popup.LocalBusy = null;
            popup.busyEndedAt = DateTime.Now;
            string msg;
            if (d.ContainsKey("svcError")) popup.Note = "Can't reach the DNS Switch service";
            else if (d.TryGetValue("msg", out msg)) popup.Note = msg;
            popup.NoteIsError = d.ContainsKey("svcError") || !(d.ContainsKey("ok") && d["ok"] == "1") || popup.Note.StartsWith("Error");
            popup.VerifyResult = null;
            Refresh();
        }

        public async void Verify()
        {
            popup.VerifyResult = "Checking…";
            popup.VerifyColor = 0;
            popup.Invalidate();
            var d = await Task.Run(() => SvcClient.Call("VERIFY"));
            string v, plain;
            d.TryGetValue("verdict", out v);
            d.TryGetValue("plain", out plain);
            switch (v)
            {
                case "encrypted": popup.VerifyResult = "Encrypted ✓  (0 plain DNS packets)"; popup.VerifyColor = 1; break;
                case "plain": popup.VerifyResult = "Not encrypted (" + plain + " plain packets)"; popup.VerifyColor = 2; break;
                case "not-quad9": popup.VerifyResult = "Lookups are not reaching Quad9"; popup.VerifyColor = 2; break;
                case "unavailable": popup.VerifyResult = "Check needs pktmon (Windows 10 2004+)"; popup.VerifyColor = 0; break;
                case "cloudflare": popup.VerifyResult = "Cloudflare client · network " + (S.WarpNet.Length > 0 ? S.WarpNet : "ok"); popup.VerifyColor = 1; break;
                default:
                    string m; d.TryGetValue("msg", out m);
                    popup.VerifyResult = m ?? "Check failed"; popup.VerifyColor = 2; break;
            }
            popup.Invalidate();
        }

        void UpdateIcon()
        {
            bool busy = popup.LocalBusy != null || S.Busy;
            string key = S.ServiceOk + "|" + S.Effective + "|" + S.Encrypted + "|" + busy + "|" + S.Subline;
            if (key == iconKey) return;
            iconKey = key;
            Color c1, c2;
            if (!S.ServiceOk) { c1 = Color.FromArgb(0xF2, 0x6B, 0x6B); c2 = Color.FromArgb(0xC0, 0x39, 0x2B); }
            else if (S.On && S.Encrypted) { c1 = IconArt.AppTop; c2 = IconArt.AppBottom; }
            else if (S.On) { c1 = Color.FromArgb(0xF7, 0xC3, 0x4E); c2 = Color.FromArgb(0xD9, 0x86, 0x14); }
            else { c1 = Color.FromArgb(0xA4, 0xAB, 0xB6); c2 = Color.FromArgb(0x6B, 0x72, 0x80); }
            int size = SystemInformation.SmallIconSize.Width;
            ni.Icon = IconArt.TrayIcon(size, c1, c2, S.On, ref iconHandle);
            string tip = busy ? "DNS Switch — working…" : "DNS Switch — " + S.Headline + "\n" + S.Subline;
            ni.Text = tip.Length > 63 ? tip.Substring(0, 63) : tip;
        }

        public void ExitApp()
        {
            ni.Visible = false;
            ni.Dispose();
            Application.Exit();
        }
    }

    // ---------------------------------------------------------------- popup window
    class Popup : Form
    {
        const int W = 340, H = 484;
        readonly IPopupHost app;
        Theme th = Theme.Get(Theme.SystemDark());
        float scale = 1f;
        float knob;            // 0 = off, 1 = on (animated)
        float spin;
        readonly System.Windows.Forms.Timer anim = new System.Windows.Forms.Timer();
        DateTime hiddenAt = DateTime.MinValue;
        bool menuOpen;
        string hover = "";
        public string LocalBusy;
        public DateTime busyEndedAt = DateTime.MinValue;

        static uint explorerPid;
        static bool IsExplorer(uint pid)
        {
            if (pid == explorerPid) return true;
            try
            {
                using (var p = Process.GetProcessById((int)pid))
                    if (string.Equals(p.ProcessName, "explorer", StringComparison.OrdinalIgnoreCase)) { explorerPid = pid; return true; }
            }
            catch { }
            return false;
        }
        public string Note = "";
        public bool NoteIsError;
        public string VerifyResult;
        public int VerifyColor;
        readonly ContextMenuStrip gearMenu = new ContextMenuStrip();
        readonly ContextMenuStrip netMenu = new ContextMenuStrip();   // rule for the current network
        readonly List<ToolStripDropDown> menus = new List<ToolStripDropDown>();   // every menu of ours, submenus included
        static readonly RectangleF RNet = new RectangleF(20, 382, 300, 38);
        string fontName = "Segoe UI", iconFont = "Segoe MDL2 Assets";

        // logical hit rectangles
        static readonly RectangleF RGear = new RectangleF(256, 12, 32, 32);
        static readonly RectangleF RClose = new RectangleF(292, 12, 32, 32);

        // While open: any click outside (or another window coming to the front) closes the popup,
        // whether or not Windows ever gave the popup focus.
        IntPtr mouseHook = IntPtr.Zero, fgHook = IntPtr.Zero;
        Native.HookProc mouseProc;
        Native.WinEventProc fgProc;
        DateTime shownAt = DateTime.MinValue;
        static readonly uint MyPid = (uint)Process.GetCurrentProcess().Id;
        static readonly RectangleF RToggle = new RectangleF(104, 62, 132, 72);
        static readonly RectangleF RSegL = new RectangleF(20, 230, 150, 40);
        static readonly RectangleF RSegR = new RectangleF(170, 230, 150, 40);
        static readonly RectangleF RCard = new RectangleF(20, 288, 300, 168);
        static readonly RectangleF RDoh = new RectangleF(20, 288, 300, 56);
        static readonly RectangleF RVerify = new RectangleF(20, 420, 300, 36);

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int val, int size);

        public Popup(IPopupHost app)
        {
            this.app = app;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            Text = "DNS Switch";
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            using (var g = CreateGraphics()) scale = g.DpiX / 96f;
            ClientSize = new Size((int)(W * scale), (int)(H * scale));
            var fams = new InstalledFontCollection().Families.Select(f => f.Name).ToList();
            if (fams.Contains("Segoe UI Variable Text")) fontName = "Segoe UI Variable Text";
            if (fams.Contains("Segoe Fluent Icons")) iconFont = "Segoe Fluent Icons";
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            anim.Interval = 15;
            anim.Tick += (s, e) => Animate();

            var miAbout = new ToolStripMenuItem("DNS Switch " + Application.ProductVersion) { Enabled = false };
            var miStartup = new ToolStripMenuItem("Start with Windows", null, (s, e) => app.SetStartup(!app.GetStartup()));
            var miCloudflare = new ToolStripMenuItem("Open Cloudflare One client", null, (s, e) => OpenCloudflare());
            var miDebug = new ToolStripMenuItem("Record panel events (debug log)", null, (s, e) => SetDebug(!Debug));
            var miDiag = new ToolStripMenuItem("Diagnostics");
            miDiag.DropDownItems.Add(new ToolStripMenuItem("Open service log", null, (s, e) => OpenFile(ServiceLog)));
            miDiag.DropDownItems.Add(new ToolStripMenuItem("Open panel log", null, (s, e) => OpenFile(Path.Combine(UiDir, "ui-debug.log"))));
            miDiag.DropDownItems.Add(miDebug);
            var miRules = new ToolStripMenuItem("Network rules");
            miRules.DropDownItems.Add("(none)");   // filled in when the menu opens
            gearMenu.Items.AddRange(new ToolStripItem[] {
                miAbout, new ToolStripSeparator(), miStartup, miRules,
                new ToolStripMenuItem("Windows network settings", null, (s, e) => Process.Start("ms-settings:network")),
                miCloudflare, miDiag, new ToolStripSeparator(),
                new ToolStripMenuItem("Exit DNS Switch", null, (s, e) => { Hide(); app.ExitApp(); }) });
            menus.AddRange(new ToolStripDropDown[] { gearMenu, miDiag.DropDown, miRules.DropDown, netMenu });
            netMenu.Closed += (s, e) => { menuOpen = false; if (Visible) Activate(); };
            gearMenu.Opening += (s, e) =>
            {
                miRules.DropDownItems.Clear();
                if (app.S.Rules.Count == 0)
                    miRules.DropDownItems.Add(new ToolStripMenuItem("No rules yet: click Network in the panel") { Enabled = false });
                else
                {
                    miRules.DropDownItems.Add(new ToolStripMenuItem("Click a rule to forget it") { Enabled = false });
                    foreach (var r in app.S.Rules.OrderBy(x => x.Key))
                    {
                        string key = r.Key;
                        string name = key.Substring(key.IndexOf(':') + 1);
                        miRules.DropDownItems.Add(new ToolStripMenuItem(name + ":  " + State.ModeLabel(r.Value), null,
                            (o, a) => app.Do("UNRULE " + Uri.EscapeDataString(key), "Forgetting the rule for " + name)));
                    }
                }
                foreach (ToolStripDropDown m in new ToolStripDropDown[] { gearMenu, miDiag.DropDown, miRules.DropDown })
                {
                    m.Renderer = new MenuRenderer(th);
                    Native.ScaleMenu(m, scale);
                    m.BackColor = th.Card;
                }
                miStartup.Checked = app.GetStartup();
                miCloudflare.Enabled = app.S.Warp != "missing";
                miDebug.Checked = Debug;
            };
            gearMenu.Closed += (s, e) => { DebugLog("gear menu closed: " + e.CloseReason); menuOpen = false; if (Visible) Activate(); };
        }

        protected override CreateParams CreateParams
        {
            get
            {
                var cp = base.CreateParams;
                cp.ClassStyle |= 0x20000;      // CS_DROPSHADOW
                cp.ExStyle |= 0x80;            // WS_EX_TOOLWINDOW (no Alt+Tab)
                return cp;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            int round = 2;
            try { DwmSetWindowAttribute(Handle, 33, ref round, 4); } catch { }
        }

        void OpenCloudflare()
        {
            string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Cloudflare\Cloudflare WARP\Cloudflare WARP.exe");
            try { if (File.Exists(exe)) Process.Start(exe); } catch { }
        }

        public void TogglePopup()
        {
            DebugLog("tray icon clicked; visible=" + Visible + ", hidden " + (int)(DateTime.Now - hiddenAt).TotalMilliseconds + " ms ago");
            if (Visible) { HidePopup("tray click"); return; }
            if ((DateTime.Now - hiddenAt).TotalMilliseconds < 600) return;   // fallback: the press just closed it (icon in the flyout)
            ShowPopup();
        }

        // Debug log of why the panel opens and closes: Settings > Diagnostics > Record panel events, or create
        // %LOCALAPPDATA%\DNS Switch\ui-debug.flag. Written to ui-debug.log in the same folder.
        static readonly string UiDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DNS Switch");
        static readonly string ServiceLog = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"DnsSwitch\service.log");
        static bool Debug = File.Exists(Path.Combine(UiDir, "ui-debug.flag"));

        static void SetDebug(bool on)
        {
            try
            {
                Directory.CreateDirectory(UiDir);
                string flag = Path.Combine(UiDir, "ui-debug.flag");
                if (on) File.WriteAllText(flag, "");
                else if (File.Exists(flag)) File.Delete(flag);
                Debug = on;
                if (on) DebugLog("debug log on, DNS Switch " + Application.ProductVersion);
            }
            catch { }
        }

        static void OpenFile(string path)
        {
            try
            {
                if (File.Exists(path)) Process.Start(path);
                else if (Directory.Exists(Path.GetDirectoryName(path))) Process.Start(Path.GetDirectoryName(path));
            }
            catch { }
        }

        public static void DebugLog(string m)
        {
            if (!Debug) return;
            try { File.AppendAllText(Path.Combine(UiDir, "ui-debug.log"), DateTime.Now.ToString("HH:mm:ss.fff") + "  " + m + Environment.NewLine); } catch { }
        }

        public void HidePopup(string why)
        {
            if (!Visible) return;
            DebugLog("hide: " + why + (menuOpen ? " (menu open)" : ""));
            if (gearMenu.Visible) gearMenu.Close();
            if (netMenu.Visible) netMenu.Close();
            Hide();
            hiddenAt = DateTime.Now;
        }

        void StartWatching()
        {
            shownAt = DateTime.Now;
            if (mouseHook == IntPtr.Zero)
            {
                mouseProc = MouseHook;
                mouseHook = Native.SetWindowsHookEx(14 /* WH_MOUSE_LL */, mouseProc, Native.GetModuleHandle(null), 0);
            }
            if (fgHook == IntPtr.Zero)
            {
                fgProc = ForegroundChanged;
                fgHook = Native.SetWinEventHook(3, 3 /* EVENT_SYSTEM_FOREGROUND */, IntPtr.Zero, fgProc, 0, 0, 0 /* OUTOFCONTEXT */);
            }
        }

        void StopWatching()
        {
            if (mouseHook != IntPtr.Zero) { Native.UnhookWindowsHookEx(mouseHook); mouseHook = IntPtr.Zero; }
            if (fgHook != IntPtr.Zero) { Native.UnhookWinEvent(fgHook); fgHook = IntPtr.Zero; }
        }

        IntPtr MouseHook(int code, IntPtr w, IntPtr l)
        {
            if (code >= 0)
            {
                int m = (int)w;
                if (m == 0x201 || m == 0x204 || m == 0x207 || m == 0x20B)   // left / right / middle / x button down
                {
                    var info = (Native.MSLLHOOKSTRUCT)Marshal.PtrToStructure(l, typeof(Native.MSLLHOOKSTRUCT));
                    var pt = new Point(info.pt.X, info.pt.Y);
                    bool inside = Bounds.Contains(pt) || menus.Any(mn => mn.Visible && mn.Bounds.Contains(pt));
                    if (!inside)
                    {
                        // A press on our own tray icon: leave it to the icon's click, which toggles the popup closed.
                        bool onIcon = m == 0x201 && app.TrayIconRect().Contains(pt);
                        DebugLog("press at " + pt.X + "," + pt.Y + (onIcon ? " on tray icon" : " outside"));
                        if (!onIcon) BeginInvoke((Action)(() => HidePopup("click outside at " + pt.X + "," + pt.Y)));
                    }
                }
            }
            return Native.CallNextHookEx(mouseHook, code, w, l);
        }

        void ForegroundChanged(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
        {
            if (hwnd == IntPtr.Zero || (DateTime.Now - shownAt).TotalMilliseconds < 500) return;
            uint pid;
            Native.WindowPid(hwnd, out pid);
            if (pid == MyPid) return;
            var cls = new StringBuilder(64);
            Native.GetClassName(hwnd, cls, cls.Capacity);
            string c = cls.ToString();
            // Switching DNS (the Cloudflare client connecting/disconnecting) makes the shell shuffle focus around.
            if (LocalBusy != null || (DateTime.Now - busyEndedAt).TotalMilliseconds < 1500)
            {
                DebugLog("foreground -> " + c + " (ignored: switching)");
                return;
            }
            // Explorer's own shell windows (taskbar, screen-edge window of the auto-hide taskbar, hidden-icons flyout,
            // desktop) take focus on their own; real clicks on them are caught by the mouse hook. File Explorer
            // windows (CabinetWClass) still close the popup.
            if (c != "CabinetWClass" && IsExplorer(pid))
            {
                DebugLog("foreground -> explorer " + c + " (ignored)");
                return;
            }
            HidePopup(c + " " +"foreground -> pid " + pid + " hwnd " + hwnd);
        }

        public void ShowPopup()
        {
            th = Theme.Get(Theme.SystemDark());
            int border = th.Border.ToArgb() & 0xFFFFFF;
            int bgr = ((border & 0xFF) << 16) | (border & 0xFF00) | ((border >> 16) & 0xFF);
            try { DwmSetWindowAttribute(Handle, 34, ref bgr, 4); } catch { }
            var cur = Cursor.Position;
            scale = Native.ScaleAt(cur);
            target = Place(Screen.FromPoint(cur));
            Native.SetWindowPos(Handle, (IntPtr)(-1), target.X, target.Y, target.Width, target.Height, 0x10 /* NOACTIVATE */);
            knob = app.S.On ? 1 : 0;
            Show();
            Native.SetWindowPos(Handle, (IntPtr)(-1), target.X, target.Y, target.Width, target.Height, 0);
            ForceForeground();
            DebugLog("show: foreground=" + (Native.GetForegroundWindow() == Handle));
            Invalidate();
            app.SetPollFast(true);
            app.Refresh();
        }

        Rectangle target = Rectangle.Empty;

        // Bottom-right (or next to the taskbar's edge) of the screen, clear of the taskbar even when it auto-hides.
        Rectangle Place(Screen scr)
        {
            int w = (int)Math.Round(W * scale), h = (int)Math.Round(H * scale), m = (int)Math.Round(12 * scale);
            Rectangle b = scr.Bounds, area = scr.WorkingArea;
            int edge = 3;
            if (area != b)
            {
                if (area.Left > b.Left) edge = 0; else if (area.Top > b.Top) edge = 1; else if (area.Right < b.Right) edge = 2;
            }
            else
            {
                Rectangle tb;
                edge = Native.TaskbarEdge(out tb);
                int thick = (int)Math.Round(48 * scale);
                if (scr.Primary && !tb.IsEmpty) thick = Math.Max(thick, edge == 0 || edge == 2 ? tb.Width : tb.Height);
                switch (edge)
                {
                    case 0: area = Rectangle.FromLTRB(b.Left + thick, b.Top, b.Right, b.Bottom); break;
                    case 1: area = Rectangle.FromLTRB(b.Left, b.Top + thick, b.Right, b.Bottom); break;
                    case 2: area = Rectangle.FromLTRB(b.Left, b.Top, b.Right - thick, b.Bottom); break;
                    default: area = Rectangle.FromLTRB(b.Left, b.Top, b.Right, b.Bottom - thick); break;
                }
            }
            int x = edge == 0 ? area.Left + m : area.Right - w - m;
            int y = edge == 1 ? area.Top + m : area.Bottom - h - m;
            return new Rectangle(x, y, w, h);
        }

        // Windows only lets the foreground app hand over focus; borrow its input queue for the call.
        void ForceForeground()
        {
            IntPtr fg = Native.GetForegroundWindow();
            if (fg == Handle) return;
            uint fgThread = fg == IntPtr.Zero ? 0 : Native.GetWindowThreadProcessId(fg, IntPtr.Zero);
            uint me = Native.GetCurrentThreadId();
            bool attached = fgThread != 0 && fgThread != me && Native.AttachThreadInput(me, fgThread, true);
            Native.SetForegroundWindow(Handle);
            Activate();
            if (attached) Native.AttachThreadInput(me, fgThread, false);
        }

        protected override void WndProc(ref Message msg)
        {
            base.WndProc(ref msg);
            if (msg.Msg == 0x02E0) // WM_DPICHANGED: keep our own size/position at the new scale
            {
                scale = ((int)msg.WParam & 0xFFFF) / 96f;
                if (Visible)
                {
                    target = Place(Screen.FromHandle(Handle));
                    Native.SetWindowPos(Handle, (IntPtr)(-1), target.X, target.Y, target.Width, target.Height, 0x10);
                }
                Invalidate();
            }
        }


        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            if (Visible) StartWatching();
            else { StopWatching(); app.SetPollFast(false); }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.Escape) { HidePopup("esc"); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        public void OnState()
        {
            if (!anim.Enabled) anim.Start();
            Invalidate();
        }

        bool Busy { get { return LocalBusy != null || app.S.Busy; } }

        void Animate()
        {
            float target = app.S.On ? 1f : 0f;
            if (LocalBusy != null) target = 0.5f;
            knob += (target - knob) * 0.22f;
            if (Math.Abs(target - knob) < 0.005f) knob = target;
            spin = (spin + 9f) % 360f;
            if (knob == target && !Busy) anim.Stop();
            if (Visible) Invalidate();
        }

        // ------------------------------------------------ input
        PointF Logical(Point p) { return new PointF(p.X / scale, p.Y / scale); }

        string HitTest(PointF p)
        {
            var s = app.S;
            if (RClose.Contains(p)) return "close";
            if (RGear.Contains(p)) return "gear";
            if (!s.ServiceOk) return "";
            if (RToggle.Contains(p) && !s.LockedOn) return "toggle";
            if (RSegL.Contains(p) && !s.LockedOn) return "quad9";
            if (RSegR.Contains(p) && s.Warp != "missing") return "cloudflare";
            if (RDoh.Contains(p) && s.Shown == "quad9" && s.DohSupported) return "doh";
            if (RVerify.Contains(p) && s.On) return "verify";
            if (RNet.Contains(p) && s.NetName != "") return "network";
            return "";
        }

        // "On <network>, always use: ..." for the network we're on now.
        void ShowNetMenu()
        {
            var s = app.S;
            netMenu.Items.Clear();
            netMenu.Items.Add(new ToolStripMenuItem("On " + s.NetName + ", always use:") { Enabled = false });
            netMenu.Items.Add(new ToolStripSeparator());
            AddRuleItem("Quad9", "quad9", s);
            if (s.Warp != "missing") AddRuleItem("The Cloudflare One client", "cloudflare", s);
            AddRuleItem("Normal DNS (DNS Switch off)", "off", s);
            netMenu.Items.Add(new ToolStripSeparator());
            AddRuleItem("No rule: my usual choice", "none", s);
            netMenu.Renderer = new MenuRenderer(th);
            Native.ScaleMenu(netMenu, scale);
            netMenu.BackColor = th.Card;
            menuOpen = true;
            netMenu.Show(this, new Point((int)(RNet.Right * scale), (int)(RNet.Bottom * scale)), ToolStripDropDownDirection.BelowLeft);
        }

        void AddRuleItem(string text, string action, State s)
        {
            string net = s.NetName;
            var mi = new ToolStripMenuItem(text, null, (o, e) => app.Do("RULE " + action, "Saving the rule for " + net));
            mi.Checked = action == "none" ? s.Rule == "" : s.Rule == action;
            netMenu.Items.Add(mi);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            string h = HitTest(Logical(e.Location));
            if (h != hover)
            {
                Cursor = h.Length > 0 ? Native.SystemCursor(32649 /* IDC_HAND */, Cursors.Hand) : Cursors.Default;
                hover = h;
                Invalidate();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hover != "") { hover = ""; Cursor = Cursors.Default; Invalidate(); }
        }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            base.OnMouseClick(e);
            if (e.Button != MouseButtons.Left) return;
            string h = HitTest(Logical(e.Location));
            var s = app.S;
            if (h == "close") { HidePopup("x button"); return; }
            if (h == "gear")
            {
                menuOpen = true;
                DebugLog("gear menu open");
                gearMenu.Show(this, new Point((int)(RGear.Right * scale), (int)(RGear.Bottom * scale)), ToolStripDropDownDirection.BelowLeft);
                return;
            }
            if (Busy) return;
            switch (h)
            {
                case "toggle":
                    if (s.On) app.Do("SET off", "Turning off");
                    else app.Do("SET " + s.Provider, s.Provider == "quad9" ? "Switching to Quad9" : "Connecting the Cloudflare client");
                    anim.Start();
                    break;
                case "quad9":
                case "cloudflare":
                    if (s.On && s.Effective != h) { app.Do("SET " + h, h == "quad9" ? "Switching to Quad9" : "Connecting the Cloudflare client"); anim.Start(); }
                    else if (!s.On && s.Provider != h) { s.Provider = h; Invalidate(); Task.Run(() => SvcClient.Call("PROVIDER " + h)); }
                    break;
                case "doh":
                    app.Do("DOH " + (s.Doh ? "0" : "1"), "Updating encryption");
                    break;
                case "verify":
                    app.Verify();
                    break;
                case "network":
                    ShowNetMenu();
                    break;
            }
        }

        // ------------------------------------------------ painting
        Font F(float px, FontStyle st) { return new Font(fontName, px, st, GraphicsUnit.Pixel); }

        void Txt(Graphics g, string s, Font f, Color c, RectangleF r, StringAlignment h, StringAlignment v)
        {
            using (var b = new SolidBrush(c))
            using (var sf = new StringFormat())
            {
                sf.Alignment = h; sf.LineAlignment = v; sf.Trimming = StringTrimming.EllipsisCharacter; sf.FormatFlags = StringFormatFlags.NoWrap;
                g.DrawString(s, f, b, r, sf);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(th.Bg);
            g.ScaleTransform(scale, scale);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            var s = app.S;
            bool busy = Busy;
            Color accent = !s.ServiceOk ? th.Bad : (s.On && !s.Encrypted ? th.Warn : th.Good);

            // header
            using (var bmp = IconArt.Render((int)Math.Round(22 * scale), IconArt.AppTop, IconArt.AppBottom, true))
            {
                var st = g.Save();
                g.ResetTransform();
                g.DrawImage(bmp, 20 * scale, 17 * scale);
                g.Restore(st);
            }
            using (var f = F(15, FontStyle.Bold)) Txt(g, "DNS Switch", f, th.Text, new RectangleF(48, 14, 200, 28), StringAlignment.Near, StringAlignment.Center);
            if (hover == "gear") using (var b = new SolidBrush(th.SegSel)) g.FillEllipse(b, RGear);
            using (var f = new Font(iconFont, 15, FontStyle.Regular, GraphicsUnit.Pixel)) Txt(g, "\uE713", f, th.Sub, RGear, StringAlignment.Center, StringAlignment.Center);
            bool xHover = hover == "close";
            if (xHover) using (var b = new SolidBrush(Color.FromArgb(0xC4, 0x2B, 0x1C))) g.FillEllipse(b, RClose);
            using (var f = new Font(iconFont, 12, FontStyle.Regular, GraphicsUnit.Pixel)) Txt(g, "\uE711", f, xHover ? Color.White : th.Sub, RClose, StringAlignment.Center, StringAlignment.Center);

            // big toggle
            bool tHover = hover == "toggle";
            Color track = Blend(th.Track, accent, knob);
            if (tHover) track = Blend(track, th.Dark ? Color.White : Color.Black, 0.07f);
            using (var p = IconArt.Round(RToggle.X, RToggle.Y, RToggle.Width, RToggle.Height, RToggle.Height / 2))
            using (var b = new SolidBrush(track)) g.FillPath(b, p);
            float kd = RToggle.Height - 12;
            float kx = RToggle.X + 6 + (RToggle.Width - 12 - kd) * knob, ky = RToggle.Y + 6;
            using (var sh = new SolidBrush(Color.FromArgb(40, 0, 0, 0))) g.FillEllipse(sh, kx, ky + 2, kd, kd);
            using (var b = new SolidBrush(th.Knob)) g.FillEllipse(b, kx, ky, kd, kd);
            if (busy)
                using (var pen = new Pen(accent, 4f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                    g.DrawArc(pen, kx + 14, ky + 14, kd - 28, kd - 28, spin, 260);

            // headline + subline
            string head = busy ? "Working…" : s.Headline;
            string sub = busy ? (LocalBusy ?? s.BusyText) : s.Subline;
            using (var f = F(24, FontStyle.Bold)) Txt(g, head, f, th.Text, new RectangleF(10, 146, 320, 36), StringAlignment.Center, StringAlignment.Center);
            using (var f = F(13, FontStyle.Regular)) Txt(g, sub, f, th.Sub, new RectangleF(10, 184, 320, 22), StringAlignment.Center, StringAlignment.Center);

            // provider segments
            using (var p = IconArt.Round(20, 230, 300, 40, 10))
            using (var b = new SolidBrush(th.Seg)) g.FillPath(b, p);
            DrawSeg(g, RSegL, "Quad9", s.Shown == "quad9", hover == "quad9", !s.LockedOn, accent);
            string cfLabel = s.Warp == "missing" ? "Cloudflare (not installed)" : "Cloudflare";
            DrawSeg(g, RSegR, cfLabel, s.Shown == "cloudflare", hover == "cloudflare", s.Warp != "missing", accent);

            // details card
            using (var p = IconArt.Round(RCard.X, RCard.Y, RCard.Width, RCard.Height, 12))
            {
                using (var b = new SolidBrush(th.Card)) g.FillPath(b, p);
                using (var pen = new Pen(th.CardLine)) g.DrawPath(pen, p);
            }
            using (var fT = F(14, FontStyle.Regular))
            using (var fS = F(12, FontStyle.Regular))
            {
                // encrypted row
                if (hover == "doh") using (var p = IconArt.Round(RDoh.X + 1, RDoh.Y + 1, RDoh.Width - 2, RDoh.Height - 1, 11)) using (var b = new SolidBrush(th.SegSel)) g.FillPath(b, p);
                bool cf = s.Shown == "cloudflare";
                bool unsupported = !cf && !s.DohSupported;   // Windows 10: no DNS over HTTPS
                Txt(g, "Encrypted DNS", fT, unsupported ? th.Sub : th.Text, new RectangleF(36, 296, 200, 22), StringAlignment.Near, StringAlignment.Center);
                string dohSub = cf ? s.WarpModeText
                              : unsupported ? "Needs Windows 11"
                              : (s.Doh ? "DNS over HTTPS to dns.quad9.net" : "Off · lookups sent in plain text");
                Txt(g, dohSub, fS, th.Sub, new RectangleF(36, 317, 220, 20), StringAlignment.Near, StringAlignment.Center);
                bool dohOn = cf || (s.Doh && !unsupported);
                var sw = new RectangleF(262, 304, 44, 24);
                Color swColor = unsupported ? Color.FromArgb(90, th.Track) : dohOn ? (cf ? Color.FromArgb(120, th.Good) : th.Good) : th.Track;
                using (var p = IconArt.Round(sw.X, sw.Y, sw.Width, sw.Height, 12))
                using (var b = new SolidBrush(swColor)) g.FillPath(b, p);
                using (var b = new SolidBrush(unsupported ? Color.FromArgb(140, th.Knob) : th.Knob)) g.FillEllipse(b, dohOn ? sw.Right - 21 : sw.X + 3, sw.Y + 3, 18, 18);

                Line(g, 344);
                Row(g, 344, "DNS servers", s.Servers, th.Sub, fT, fS);
                Line(g, 382);
                if (hover == "network") using (var p = IconArt.Round(RNet.X + 1, RNet.Y, RNet.Width - 2, RNet.Height - 1, 11)) using (var b = new SolidBrush(th.SegSel)) g.FillPath(b, p);
                Row(g, 382, "Network", s.Network, s.Rule != "" ? accent : th.Sub, fT, fS);
                Line(g, 420);
                if (hover == "verify") using (var p = IconArt.Round(RVerify.X + 1, RVerify.Y, RVerify.Width - 2, RVerify.Height - 1, 11)) using (var b = new SolidBrush(th.SegSel)) g.FillPath(b, p);
                string vr = VerifyResult ?? (s.On ? "Run check  ›" : "—");
                Color vc = VerifyResult == null ? (s.On ? accent : th.Sub) : VerifyColor == 1 ? th.Good : VerifyColor == 2 ? th.Warn : th.Sub;
                Row(g, 420, "Check", vr, vc, fT, fS);
            }

            // footer message
            if (!string.IsNullOrEmpty(Note) || !s.ServiceOk)
                using (var f = F(12, FontStyle.Regular))
                    Txt(g, s.ServiceOk ? Note : "Reinstall DNS Switch to bring its service back", f, NoteIsError || !s.ServiceOk ? th.Bad : th.Sub,
                        new RectangleF(20, 460, 300, 20), StringAlignment.Center, StringAlignment.Center);
        }

        void DrawSeg(Graphics g, RectangleF r, string label, bool selected, bool hov, bool enabled, Color accent)
        {
            var inner = new RectangleF(r.X + 4, r.Y + 4, r.Width - 8, r.Height - 8);
            if (selected || hov)
                using (var p = IconArt.Round(inner.X, inner.Y, inner.Width, inner.Height, 7))
                using (var b = new SolidBrush(selected ? th.SegSel : Blend(th.Seg, th.SegSel, 0.5f)))
                {
                    g.FillPath(b, p);
                    if (selected) using (var pen = new Pen(Color.FromArgb(160, accent), 1.5f)) g.DrawPath(pen, p);
                }
            using (var f = F(14, selected ? FontStyle.Bold : FontStyle.Regular))
                Txt(g, label, f, enabled ? (selected ? th.Text : th.Sub) : Color.FromArgb(120, th.Sub), r, StringAlignment.Center, StringAlignment.Center);
        }

        void Line(Graphics g, float y)
        {
            using (var pen = new Pen(th.CardLine)) g.DrawLine(pen, 36, y, 304, y);
        }

        void Row(Graphics g, float y, string label, string value, Color vc, Font fT, Font fS)
        {
            Txt(g, label, fT, th.Text, new RectangleF(36, y, 110, 36), StringAlignment.Near, StringAlignment.Center);
            Txt(g, value, fS, vc, new RectangleF(140, y, 166, 36), StringAlignment.Far, StringAlignment.Center);
        }

        static Color Blend(Color a, Color b, float t)
        {
            t = Math.Max(0, Math.Min(1, t));
            return Color.FromArgb(
                (int)(a.A + (b.A - a.A) * t), (int)(a.R + (b.R - a.R) * t),
                (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
        }

        // used by --shot for off-screen previews
        public Bitmap Snapshot()
        {
            var bmp = new Bitmap(ClientSize.Width, ClientSize.Height);
            using (var g = Graphics.FromImage(bmp)) OnPaint(new PaintEventArgs(g, ClientRectangle));
            return bmp;
        }

        public void SetTheme(bool dark) { th = Theme.Get(dark); }
        public void SetKnob(float k) { knob = k; }
        public void SetScale(float s) { scale = s; ClientSize = new Size((int)Math.Round(W * s), (int)Math.Round(H * s)); }
    }

    // ---------------------------------------------------------------- off-screen previews (testing)
    static class Shots
    {
        public static void Run(string dir, float scale)
        {
            Directory.CreateDirectory(dir);
            var states = new Dictionary<string, Dictionary<string, string>>();
            Func<string, Dictionary<string, string>> live = cmd => SvcClient.Call(cmd);
            states["live"] = live("STATUS");
            states["quad9-doh"] = Fake("quad9", "1", "1", "Disconnected", "Wi-Fi|Up|9.9.9.9, 149.112.112.112");
            states["quad9-plain"] = Fake("quad9", "0", "0", "Disconnected", "Wi-Fi|Up|9.9.9.9, 149.112.112.112");
            states["cloudflare"] = Fake("cloudflare", "1", "1", "Connected", "Wi-Fi|Up|127.0.2.2, 127.0.2.3");
            states["off"] = Fake("router", "1", "1", "Disconnected", "Wi-Fi|Up|192.168.1.1");
            states["noservice"] = new Dictionary<string, string> { { "svcError", "x" } };
            var portal = Fake("router", "1", "1", "Disconnected", "Wi-Fi|Up|10.0.0.1");
            portal["mode"] = "quad9"; portal["network"] = "Airport Free Wi-Fi"; portal["portal"] = "1"; portal["health"] = "portal";
            states["portal"] = portal;
            var blocked = Fake("quad9", "1", "1", "Disconnected", "Wi-Fi|Up|9.9.9.9, 149.112.112.112");
            blocked["network"] = "Office Guest"; blocked["health"] = "blocked";
            states["blocked"] = blocked;
            var rule = Fake("router", "1", "1", "Disconnected", "Wi-Fi|Up|192.168.1.1");
            rule["rule"] = "off";
            states["rule"] = rule;
            var win10 = Fake("quad9", "0", "0", "Disconnected", "Wi-Fi|Up|9.9.9.9, 149.112.112.112");
            win10["dohSupported"] = "0";
            states["win10"] = win10;
            var managed = Fake("cloudflare", "1", "1", "Connected", "Wi-Fi|Up|127.0.2.2, 127.0.2.3");
            managed["warpLocked"] = "1";
            managed["warpMode"] = "warp+doh";
            states["cloudflare-managed"] = managed;
            foreach (var kv in states)
                foreach (bool dark in new[] { true, false })
                {
                    var s = State.From(kv.Value);
                    using (var f = new PopupHost(s, dark, scale))
                    using (var bmp = f.Snapshot())
                        bmp.Save(Path.Combine(dir, kv.Key + (dark ? "-dark" : "-light") + ".png"), ImageFormat.Png);
                }
        }

        static Dictionary<string, string> Fake(string eff, string doh, string dohActive, string warp, string adapters)
        {
            return new Dictionary<string, string> {
                { "ok", "1" }, { "mode", eff == "router" ? "off" : eff }, { "provider", eff == "router" ? "quad9" : eff },
                { "doh", doh }, { "dohActive", dohActive }, { "effective", eff }, { "warp", warp }, { "warpNet", "healthy" },
                { "warpMode", "dot" }, { "busy", "0" }, { "adapters", adapters + ";Ethernet|Disconnected|" },
                { "network", "Home Wi-Fi" }, { "rule", "" }, { "health", "ok" }, { "portal", "0" }, { "portalEvents", "0" },
                { "rules", "wifi%3AHome%20Wi-Fi|off;wifi%3ACafe%20Corner|quad9" } };
        }


        // Stand-in owner for a popup that is only painted, never shown.
        class PreviewHost : IPopupHost
        {
            readonly State s;
            public PreviewHost(State s) { this.s = s; }
            public State S { get { return s; } }
            public bool GetStartup() { return false; }
            public void SetStartup(bool on) { }
            public void SetPollFast(bool fast) { }
            public void Refresh() { }
            public void Do(string cmd, string busyText) { }
            public void Verify() { }
            public void ExitApp() { }
            public Rectangle TrayIconRect() { return Rectangle.Empty; }
        }

        class PopupHost : IDisposable
        {
            readonly Popup p;
            public PopupHost(State s, bool dark, float scale)
            {
                p = new Popup(new PreviewHost(s));
                p.SetTheme(dark);
                if (scale > 0) p.SetScale(scale);
                p.SetKnob(s.On ? 1 : 0);
            }
            public Bitmap Snapshot() { return p.Snapshot(); }
            public void Dispose() { p.Dispose(); }
        }
    }
}
