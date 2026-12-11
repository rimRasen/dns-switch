// DNS Switch Setup: installs and uninstalls DNS Switch. Both programs are embedded as resources.
//   DnsSwitchSetup.exe                     install, with a small dialog
//   DnsSwitchSetup.exe /S [/NoLaunch]      silent install (/NoLaunch: don't start the tray app)
//   DnsSwitchSetup.exe --uninstall [/S]    uninstall (Settings > Apps runs this)
// Logs: %ProgramData%\DnsSwitch\install.log and %ProgramData%\DnsSwitch-uninstall.log.
// C# 5 / .NET Framework 4.8. Build with tools\build.ps1.
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("DNS Switch Setup")]
[assembly: AssemblyDescription("Installs and uninstalls DNS Switch")]

namespace DnsSwitch.Setup
{
    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            bool silent = Has(args, "/S") || Has(args, "/silent") || Has(args, "--silent");
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            try
            {
                if (Has(args, "--uninstall")) return Uninstaller.Run(args, silent);
                if (silent) return Installer.Run(!Has(args, "/NoLaunch"), null);
                return InstallDialog.Run(!Has(args, "/NoLaunch"));
            }
            catch (Exception ex)
            {
                Log.Write("ERROR: " + ex.Message);
                if (!silent) MessageBox.Show(ex.Message, "DNS Switch Setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }

        public static bool Has(string[] a, string s) { return a.Any(x => string.Equals(x, s, StringComparison.OrdinalIgnoreCase)); }

        public static string After(string[] a, string s)
        {
            int i = Array.FindIndex(a, x => string.Equals(x, s, StringComparison.OrdinalIgnoreCase));
            return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
        }
    }

    // A problem the user should see as-is (not a crash).
    class SetupException : Exception { public SetupException(string m) : base(m) { } }

    static class Paths
    {
        public static readonly string InstallDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "DNS Switch");
        public static readonly string DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DnsSwitch");
        public static readonly string InstallLog = Path.Combine(DataDir, "install.log");
        public static readonly string UninstallLog = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DnsSwitch-uninstall.log");
        public static readonly string Shortcut = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "DNS Switch.lnk");
        public const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\DnsSwitch";
        public const string Service = "DnsSwitch";
        public static string App { get { return Path.Combine(InstallDir, "DnsSwitch.exe"); } }
        public static string ServiceExe { get { return Path.Combine(InstallDir, "DnsSwitchService.exe"); } }
        public static string SetupExe { get { return Path.Combine(InstallDir, "DnsSwitchSetup.exe"); } }
        public static string Version { get { return Application.ProductVersion; } }
    }

    static class Log
    {
        static string file;
        public static void Start(string path)
        {
            file = path;
            try { Directory.CreateDirectory(Path.GetDirectoryName(path)); File.WriteAllText(path, ""); } catch { }
        }
        public static void Write(string m)
        {
            if (file == null) return;
            try { File.AppendAllText(file, m + Environment.NewLine); } catch { }
        }
    }

    // Shared pieces for install and uninstall.
    static class Sys
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool DeleteFile(string path);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool MoveFileEx(string from, string to, int flags);

        // Files downloaded from the internet carry a "Zone.Identifier" stream that makes Windows warn on launch.
        public static void RemoveDownloadMark(string path) { DeleteFile(path + ":Zone.Identifier"); }

        public static void DeleteAtReboot(string path) { MoveFileEx(path, null, 4 /* MOVEFILE_DELAY_UNTIL_REBOOT */); }

        public static bool ServiceExists()
        {
            return ServiceController.GetServices().Any(s => string.Equals(s.ServiceName, Paths.Service, StringComparison.OrdinalIgnoreCase));
        }

        public static void StopService()
        {
            if (!ServiceExists()) return;
            using (var sc = new ServiceController(Paths.Service))
            {
                if (sc.Status == ServiceControllerStatus.Stopped) return;
                if (sc.Status != ServiceControllerStatus.StopPending) sc.Stop();
                sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
                Log.Write("stopped the service");
            }
        }

        // Closes running copies of the tray app that live in the install folder (any user).
        public static void CloseTrayApps()
        {
            foreach (var p in Process.GetProcessesByName("DnsSwitch"))
            {
                try
                {
                    if (!string.Equals(p.MainModule.FileName, Paths.App, StringComparison.OrdinalIgnoreCase)) continue;
                    p.Kill();
                    p.WaitForExit(5000);
                    Log.Write("closed the running tray app");
                }
                catch { }
                finally { p.Dispose(); }
            }
        }

        public static string Run(string exe, string args, int timeoutMs, out int exitCode)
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
                if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } exitCode = -1; return "timed out"; }
                exitCode = p.ExitCode;
                return (o.Result + e.Result).Trim();
            }
        }

        public static string Sc(string args)
        {
            int rc;
            string o = Run(Path.Combine(Environment.SystemDirectory, "sc.exe"), args, 30000, out rc);
            if (rc != 0) throw new Exception("sc " + args.Split(' ')[0] + " failed (" + rc + "): " + o);
            return o;
        }

        // Retries for a few seconds: a just-closed program can keep its file locked briefly.
        public static void Retry(Action a)
        {
            for (int i = 0; ; i++)
            {
                try { a(); return; }
                catch (IOException) { if (i >= 20) throw; Thread.Sleep(250); }
                catch (UnauthorizedAccessException) { if (i >= 20) throw; Thread.Sleep(250); }
            }
        }
    }

    // ------------------------------------------------------------------ install
    static class Installer
    {
        public static int Run(bool launch, Action<string> progress)
        {
            Log.Start(Paths.InstallLog);
            Step(progress, "Checking requirements");
            int build = 0;
            using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                if (k != null) int.TryParse(k.GetValue("CurrentBuildNumber") as string, out build);
            if (build < 10240) throw new SetupException("DNS Switch needs Windows 10 or Windows 11.");
            if (!Environment.Is64BitOperatingSystem) throw new SetupException("DNS Switch needs 64-bit Windows.");
            int net = 0;
            using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full"))
                if (k != null && k.GetValue("Release") is int) net = (int)k.GetValue("Release");
            if (net < 528040) throw new SetupException("DNS Switch needs .NET Framework 4.8, which comes with Windows 10 May 2019 Update and later.");
            Log.Write("Windows build " + build + (build >= 22000 ? " - Windows 11" : " - Windows 10 (encrypted DNS needs Windows 11, so that option will be greyed out)"));

            Step(progress, "Stopping the running version");
            Sys.StopService();
            Sys.CloseTrayApps();

            Step(progress, "Copying files");
            Directory.CreateDirectory(Paths.InstallDir);
            Extract("DnsSwitch.exe", Paths.App);
            Extract("DnsSwitchService.exe", Paths.ServiceExe);
            string self = Application.ExecutablePath;
            if (!string.Equals(self, Paths.SetupExe, StringComparison.OrdinalIgnoreCase))
                Sys.Retry(() => File.Copy(self, Paths.SetupExe, true));   // kept for Settings > Apps > Uninstall
            foreach (var old in new[] { "uninstall.ps1", "uninstall.cmd" })   // from 1.0.0
            {
                string p = Path.Combine(Paths.InstallDir, old);
                if (File.Exists(p)) File.Delete(p);
            }
            foreach (var f in Directory.GetFiles(Paths.InstallDir)) Sys.RemoveDownloadMark(f);
            Log.Write("copied to " + Paths.InstallDir);

            Step(progress, "Registering the service");
            string bin = "\"\\\"" + Paths.ServiceExe + "\\\"\"";
            if (Sys.ServiceExists())
                Sys.Sc("config " + Paths.Service + " binPath= " + bin + " start= auto DisplayName= \"DNS Switch\"");
            else
            {
                Sys.Sc("create " + Paths.Service + " binPath= " + bin + " start= auto DisplayName= \"DNS Switch\"");
                Log.Write("created the service");
            }
            Sys.Sc("description " + Paths.Service + " \"Switches Windows DNS between Quad9 (optionally DNS over HTTPS) and the Cloudflare One client.\"");
            Sys.Sc("failure " + Paths.Service + " reset= 86400 actions= restart/5000/restart/5000/restart/30000");

            Step(progress, "Starting the service");
            using (var sc = new ServiceController(Paths.Service))
            {
                sc.Start();
                sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
            }
            Log.Write("service: running");

            Step(progress, "Adding DNS Switch to Start and Settings > Apps");
            MakeShortcut();
            RegisterUninstall();

            if (launch)
            {
                // Through Explorer, so the tray app runs as the signed-in user rather than elevated.
                Process.Start("explorer.exe", "\"" + Paths.App + "\"");
                Log.Write("started DNS Switch (look for the shield in the system tray)");
            }
            Log.Write("Installed DNS Switch " + Paths.Version + ".");
            Log.Write("OK");
            return 0;
        }

        static void Step(Action<string> progress, string s)
        {
            if (progress != null) progress(s + "…");
        }

        static void Extract(string resource, string target)
        {
            using (var src = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource))
            {
                if (src == null) throw new Exception("This setup is missing " + resource);
                var buf = new MemoryStream();
                src.CopyTo(buf);
                Sys.Retry(() => File.WriteAllBytes(target, buf.ToArray()));
            }
        }

        static void MakeShortcut()
        {
            Type t = Type.GetTypeFromProgID("WScript.Shell");
            dynamic shell = Activator.CreateInstance(t);
            dynamic lnk = shell.CreateShortcut(Paths.Shortcut);
            lnk.TargetPath = Paths.App;
            lnk.WorkingDirectory = Paths.InstallDir;
            lnk.Description = "Switch DNS between Quad9 and the Cloudflare One client";
            lnk.Save();
            Marshal.FinalReleaseComObject(lnk);
            Marshal.FinalReleaseComObject(shell);
            Log.Write("Start menu shortcut: " + Paths.Shortcut);
        }

        static void RegisterUninstall()
        {
            long size = Directory.GetFiles(Paths.InstallDir).Sum(f => new FileInfo(f).Length) / 1024;
            using (var k = Registry.LocalMachine.CreateSubKey(Paths.UninstallKey))
            {
                k.SetValue("DisplayName", "DNS Switch");
                k.SetValue("DisplayVersion", Paths.Version);
                k.SetValue("Publisher", "rimRasen");
                k.SetValue("DisplayIcon", Paths.App);
                k.SetValue("InstallLocation", Paths.InstallDir);
                k.SetValue("UninstallString", "\"" + Paths.SetupExe + "\" --uninstall");
                k.SetValue("QuietUninstallString", "\"" + Paths.SetupExe + "\" --uninstall /S");
                k.SetValue("URLInfoAbout", "https://github.com/rimRasen/dns-switch");
                k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                k.SetValue("EstimatedSize", (int)size, RegistryValueKind.DWord);
            }
            Log.Write("registered in Settings > Apps");
        }
    }

    // ------------------------------------------------------------------ uninstall
    static class Uninstaller
    {
        public static int Run(string[] args, bool silent)
        {
            string self = Application.ExecutablePath;
            if (!Program.Has(args, "--confirmed") && !silent)
            {
                var r = MessageBox.Show(
                    "Remove DNS Switch?\n\nEach network adapter's DNS settings will be put back the way they were before DNS Switch changed them.",
                    "Uninstall DNS Switch", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r != DialogResult.Yes) return 1;
            }

            // A running program can't delete its own folder: carry on from a copy in the temp folder.
            if (string.Equals(Path.GetDirectoryName(self), Paths.InstallDir, StringComparison.OrdinalIgnoreCase))
            {
                string tmp = Path.Combine(Path.GetTempPath(), "DnsSwitchUninstall-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".exe");
                File.Copy(self, tmp, true);
                Process.Start(tmp, "--uninstall --confirmed --wait " + Process.GetCurrentProcess().Id + (silent ? " /S" : ""));
                return 0;
            }

            int parent;
            if (int.TryParse(Program.After(args, "--wait"), out parent))
                try { using (var p = Process.GetProcessById(parent)) p.WaitForExit(30000); } catch { }

            int rc;
            try { rc = Remove(); }
            catch (Exception ex) { Log.Write("ERROR: " + ex.Message); rc = 1; }

            if (self.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase)) Sys.DeleteAtReboot(self);
            if (!silent)
                MessageBox.Show(rc == 0 ? "DNS Switch has been removed, and your DNS settings are back to how they were."
                                        : "DNS Switch was removed, but something went wrong on the way. Details: " + Paths.UninstallLog,
                    "Uninstall DNS Switch", MessageBoxButtons.OK, rc == 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            return rc;
        }

        static int Remove()
        {
            Log.Start(Paths.UninstallLog);
            int rc = 0;

            // 1. The service puts every adapter back (and steps a connected Cloudflare client aside meanwhile).
            string reply = Ask("RESTORE");
            Log.Write(reply == null ? "Service not reachable; restoring from the saved settings directly." : "Service: " + reply);

            // 2. Stop everything.
            Sys.CloseTrayApps();
            try { Sys.StopService(); } catch (Exception ex) { Log.Write("stopping the service: " + ex.Message); }

            // 3. Fallback restore and the encrypted-DNS settings, done by the service program while it's stopped.
            if (File.Exists(Paths.ServiceExe))
            {
                int code;
                string o = Sys.Run(Paths.ServiceExe, "--cleanup", 120000, out code);
                Log.Write(o);
                if (code != 0) rc = 1;
            }

            // 4. Service, settings, entries, files.
            if (Sys.ServiceExists())
            {
                try { Sys.Sc("delete " + Paths.Service); Log.Write("Removed the service."); }
                catch (Exception ex) { Log.Write(ex.Message); rc = 1; }
            }
            Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\DnsSwitch", false);
            Registry.LocalMachine.DeleteSubKeyTree(Paths.UninstallKey, false);
            using (var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                if (run != null) run.DeleteValue("DNS Switch", false);
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\DNS Switch", false);
            TryDelete(Paths.Shortcut);
            TryDeleteDir(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DNS Switch"));
            TryDeleteDir(Paths.InstallDir);
            TryDeleteDir(Paths.DataDir);
            Log.Write("DNS Switch removed.");
            return rc;
        }

        // One command to the service; null if it isn't running.
        static string Ask(string cmd)
        {
            try
            {
                using (var p = new NamedPipeClientStream(".", "DnsSwitch", PipeDirection.InOut))
                {
                    p.Connect(3000);
                    var b = Encoding.UTF8.GetBytes(cmd + "\n");
                    p.Write(b, 0, b.Length);
                    p.Flush();
                    var t = new StreamReader(p, Encoding.UTF8).ReadToEndAsync();
                    if (!t.Wait(90000)) return null;
                    var msg = t.Result.Split('\n').FirstOrDefault(l => l.StartsWith("msg="));
                    return msg == null ? t.Result.Trim() : msg.Substring(4).Trim();
                }
            }
            catch { return null; }
        }

        static void TryDelete(string f) { try { if (File.Exists(f)) File.Delete(f); } catch { } }

        static void TryDeleteDir(string d)
        {
            try { if (Directory.Exists(d)) Sys.Retry(() => Directory.Delete(d, true)); }
            catch (Exception ex) { Log.Write("couldn't remove " + d + ": " + ex.Message); }
        }
    }

    // ------------------------------------------------------------------ install dialog
    class InstallDialog : Form
    {
        readonly Label status = new Label();
        readonly Button install = new Button(), close = new Button();
        readonly bool launch;
        int result = 1;

        public static int Run(bool launch)
        {
            using (var d = new InstallDialog(launch))
            {
                Application.Run(d);
                return d.result;
            }
        }

        InstallDialog(bool launch)
        {
            this.launch = launch;
            SuspendLayout();
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            Font = SystemFonts.MessageBoxFont;
            Text = "DNS Switch " + Paths.Version + " Setup";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(480, 250);
            BackColor = SystemColors.Window;

            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            var logo = IcoImage(48);
            if (logo != null)
                Controls.Add(new PictureBox { Image = logo, SizeMode = PictureBoxSizeMode.Zoom, Bounds = new Rectangle(24, 24, 48, 48) });

            Controls.Add(new Label
            {
                Text = "Install DNS Switch " + Paths.Version,
                Font = new Font(SystemFonts.MessageBoxFont.FontFamily, 13f, FontStyle.Bold),
                AutoSize = false, Bounds = new Rectangle(88, 22, 370, 30)
            });
            Controls.Add(new Label
            {
                Text = "Switch Windows DNS between Quad9 and the Cloudflare One client from the system tray.\n\n" +
                       "This installs a small background service (administrator rights are needed once) and adds " +
                       "DNS Switch to Start and to Settings > Apps. Your current DNS settings are saved and put back " +
                       "whenever you turn DNS Switch off or uninstall it.",
                AutoSize = false, Bounds = new Rectangle(88, 56, 370, 112)
            });
            status.AutoSize = false;
            status.Bounds = new Rectangle(88, 168, 370, 36);   // two lines
            status.ForeColor = SystemColors.GrayText;
            Controls.Add(status);

            install.Text = "Install";
            install.Bounds = new Rectangle(276, 208, 90, 28);
            install.Click += (s, e) => DoInstall();
            close.Text = "Cancel";
            close.Bounds = new Rectangle(374, 208, 90, 28);
            close.Click += (s, e) => Close();
            Controls.Add(install);
            Controls.Add(close);
            AcceptButton = install;
            CancelButton = close;
            ResumeLayout(false);
            PerformLayout();
        }

        // One size from the embedded app.ico. Its images are stored as PNG, which System.Drawing.Icon
        // can't read ("Requested range extends past the end of the array"), so read the entry directly.
        static Image IcoImage(int size)
        {
            try
            {
                using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico"))
                {
                    if (s == null) return null;
                    var ms = new MemoryStream();
                    s.CopyTo(ms);
                    byte[] b = ms.ToArray();
                    int count = BitConverter.ToUInt16(b, 4);
                    for (int i = 0; i < count; i++)
                    {
                        int e = 6 + 16 * i;
                        int w = b[e] == 0 ? 256 : b[e];
                        if (w != size) continue;
                        int len = BitConverter.ToInt32(b, e + 8), off = BitConverter.ToInt32(b, e + 12);
                        return Image.FromStream(new MemoryStream(b, off, len));   // the stream must stay open
                    }
                }
            }
            catch { }
            return null;
        }

        async void DoInstall()
        {
            install.Enabled = false;
            close.Enabled = false;
            status.ForeColor = SystemColors.GrayText;
            Action<string> progress = s => BeginInvoke((Action)(() => status.Text = s));
            Exception error = null;
            await Task.Run(() =>
            {
                try { result = Installer.Run(launch, progress); }
                catch (Exception ex) { error = ex; result = 1; Log.Write("ERROR: " + ex.Message); }
            });
            close.Enabled = true;
            close.Text = "Close";
            AcceptButton = close;
            close.Focus();
            if (error == null)
            {
                install.Visible = false;
                status.ForeColor = Color.FromArgb(0x10, 0x7C, 0x41);
                status.Text = launch ? "Installed. Click the shield in the system tray (it may be under the ^ arrow)."
                                     : "Installed. Open DNS Switch from the Start menu.";
            }
            else
            {
                install.Enabled = true;
                install.Text = "Try again";
                status.ForeColor = Color.FromArgb(0xC4, 0x2B, 0x1C);
                status.Text = error is SetupException ? error.Message : "Install failed: " + error.Message;
            }
        }
    }
}
