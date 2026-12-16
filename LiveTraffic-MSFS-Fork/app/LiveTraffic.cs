// LiveTraffic MSFS - "LiveTraffic MSFS.exe" in the program folder. One exe for everything the taskbar shows,
// so the pinned exe, the console and the program window are one taskbar icon (Windows groups windows by exe).
//
//   "LiveTraffic MSFS.exe" [browser|app|none]          starts start.bat (same arguments) in a console window
//   "LiveTraffic MSFS.exe" --window URL [--parent PID] the program window (WebView2), started by node
//
// Unlike a .bat, the exe can be pinned to the taskbar and the Start menu. If Windows Terminal is the default
// terminal, the console is reopened in the classic console window: a Terminal tab would be its own taskbar icon.
// Window exit codes: 0 closed by the user, 2 WebView2 Runtime not installed, 3 other start error.
// With --parent the window closes itself when that process (node) ends.
// The WebView2 DLLs are in app\, window data (WebView2 cache, size/position) in app\data - or in
// %LOCALAPPDATA%\LiveTraffic MSFS when app\data cannot be written. Start errors go to window.log there.
// Build with app\build.bat (C# 5, the compiler that ships with .NET Framework 4).
// The version below is checked against package.json by tools/release.mjs.
using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

[assembly: AssemblyTitle("LiveTraffic MSFS")]
[assembly: AssemblyDescription("LiveTraffic MSFS - live ADS-B traffic for Microsoft Flight Simulator")]
[assembly: AssemblyProduct("LiveTraffic MSFS")]
[assembly: AssemblyCompany("LiveTraffic MSFS authors")]
[assembly: AssemblyCopyright("Copyright (c) 2026 LiveTraffic MSFS authors, MIT License")]
[assembly: AssemblyVersion("5.0.0.0")]
[assembly: AssemblyFileVersion("5.0.0.0")]
[assembly: AssemblyInformationalVersion("5.0.0")]
[assembly: ComVisible(false)]

static class Program
{
    [DllImport("kernel32.dll")]
    static extern bool FreeConsole();
    [DllImport("kernel32.dll")]
    static extern IntPtr GetConsoleWindow();
    [DllImport("kernel32.dll")]
    static extern uint GetConsoleProcessList(uint[] list, uint count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder name, int size);
    [DllImport("user32.dll")]
    static extern bool SetProcessDPIAware();

    public static readonly string Root = AppDomain.CurrentDomain.BaseDirectory;
    public static readonly string AppDir = Path.Combine(Root, "app");

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--window")
        {
            FreeConsole(); // the window needs no console (started by node, it shares node's)
            // the WebView2 DLLs are in app\, not next to the exe. UnsafeLoadFrom: unpacked from a downloaded
            // ZIP they are marked as coming from the internet, and LoadFrom refuses such files
            // ("load an assembly from a network location") - the window then never opened.
            AppDomain.CurrentDomain.AssemblyResolve += delegate(object s, ResolveEventArgs e)
            {
                var f = Path.Combine(AppDir, new AssemblyName(e.Name).Name + ".dll");
                return File.Exists(f) ? Assembly.UnsafeLoadFrom(f) : null;
            };
            try
            {
                return Window(args);
            }
            catch (Exception ex)
            {
                // anything unexpected (DLL missing or blocked...): code 3, node opens the browser instead
                Log("window: " + ex);
                return 3;
            }
        }
        return Launch(args);
    }

    /// <summary>Runs start.bat in this exe's console (args: [--conhost] [browser|app|none]).</summary>
    static int Launch(string[] args)
    {
        string bat = Path.Combine(Root, "start.bat");
        if (!File.Exists(bat))
        {
            Console.WriteLine("start.bat not found next to this exe: " + Root);
            Console.WriteLine("Keep \"LiveTraffic MSFS.exe\" in the program folder (pin it from there).");
            Console.ReadKey(true);
            return 1;
        }
        bool reopened = args.Length > 0 && args[0] == "--conhost";
        string mode = args.Length > (reopened ? 1 : 0) ? args[reopened ? 1 : 0].ToLowerInvariant() : "";
        if (mode != "browser" && mode != "app" && mode != "none") mode = "";

        // A console of its own hosted by Windows Terminal (its window is then a hidden "PseudoConsoleWindow",
        // the classic one is "ConsoleWindowClass"): reopen in the classic console window, which the taskbar
        // shows under this exe. Not when started from a shell that is already open (the console is shared then).
        if (!reopened && GetConsoleProcessList(new uint[4], 4) == 1 && ConsoleClass() != "ConsoleWindowClass")
        {
            string conhost = Path.Combine(Environment.SystemDirectory, "conhost.exe");
            try
            {
                Process.Start(new ProcessStartInfo(conhost, "\"" + Application.ExecutablePath + "\" --conhost" + (mode == "" ? "" : " " + mode))
                {
                    UseShellExecute = false,
                    WorkingDirectory = Root,
                });
                return 0;
            }
            catch (Exception) { } // no conhost: stay in Terminal
        }

        Console.Title = "LiveTraffic MSFS";
        // Ctrl+C goes to node through the shared console; the launcher just waits for it to finish.
        Console.CancelKeyPress += delegate(object s, ConsoleCancelEventArgs e) { e.Cancel = true; };
        var psi = new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
            "/c \"\"" + bat + "\"" + (mode == "" ? "" : " " + mode) + "\"")
        {
            UseShellExecute = false,
            WorkingDirectory = Root,
        };
        using (var p = Process.Start(psi))
        {
            p.WaitForExit();
            return p.ExitCode;
        }
    }

    static string ConsoleClass()
    {
        var name = new System.Text.StringBuilder(64);
        IntPtr hwnd = GetConsoleWindow();
        return hwnd != IntPtr.Zero && GetClassName(hwnd, name, name.Capacity) > 0 ? name.ToString() : "";
    }

    /// <summary>The program window: --window URL [--parent PID]. Separate method: WebView2 types load only here.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int Window(string[] args)
    {
        if (args.Length < 2)
        {
            MessageBox.Show("Usage: \"LiveTraffic MSFS.exe\" --window URL [--parent PID]", "LiveTraffic MSFS");
            return 3;
        }
        try
        {
            CoreWebView2Environment.SetLoaderDllFolderPath(AppDir);
            CoreWebView2Environment.GetAvailableBrowserVersionString();
        }
        catch (WebView2RuntimeNotFoundException)
        {
            Log("WebView2 Runtime not installed");
            return 2;
        }
        int parent = 0;
        for (int i = 2; i < args.Length - 1; i++)
            if (args[i] == "--parent") int.TryParse(args[i + 1], out parent);

        SetProcessDPIAware();
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        var form = new MainForm(args[1], parent);
        Application.Run(form);
        return form.ExitCode;
    }

    static string dataDir;
    /// <summary>
    /// Folder for the window's data: app\data, or %LOCALAPPDATA%\LiveTraffic MSFS when that cannot be
    /// written (program in Program Files, a read-only or synced folder...).
    /// </summary>
    public static string DataDir
    {
        get
        {
            if (dataDir != null) return dataDir;
            dataDir = Path.Combine(AppDir, "data");
            if (!Writable(dataDir)) dataDir = FallbackDataDir;
            return dataDir;
        }
    }

    public static readonly string FallbackDataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LiveTraffic MSFS");

    public static bool Writable(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            string f = Path.Combine(dir, "write-test.tmp");
            File.WriteAllText(f, "x");
            File.Delete(f);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Appends a line to window.log in the data folder (start errors, for support).</summary>
    public static void Log(string line)
    {
        foreach (var dir in new[] { DataDir, FallbackDataDir })
        {
            try
            {
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "window.log"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + line + Environment.NewLine);
                return;
            }
            catch (Exception) { }
        }
    }
}

class MainForm : Form
{
    readonly string url;
    readonly string dataDir;
    readonly string boundsFile;
    WebView2 web;
    Process parent;
    public int ExitCode;

    public MainForm(string url, int parentPid)
    {
        this.url = url;
        dataDir = Program.DataDir;
        boundsFile = Path.Combine(dataDir, "window.txt");
        Text = "LiveTraffic MSFS";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); // icon.ico, embedded by build.bat
        BackColor = Color.FromArgb(0x1b, 0x1b, 0x1b);
        StartPosition = FormStartPosition.Manual;
        Size = new Size(1400, 900);
        Location = new Point(80, 60);
        LoadBounds();

        web = NewWebView();
        Controls.Add(web);

        if (parentPid > 0)
        {
            try
            {
                parent = Process.GetProcessById(parentPid);
                var t = new Timer();
                t.Interval = 2000;
                t.Tick += delegate { if (parent.HasExited) Close(); };
                t.Start();
            }
            catch (ArgumentException)
            {
                // node is already gone
                Load += delegate { Close(); };
            }
        }
        Shown += OnShown;
        // saved right away: when node ends, the window is terminated without FormClosing
        ResizeEnd += delegate { SaveBounds(); };
        var lastState = WindowState;
        Resize += delegate
        {
            if (WindowState != lastState && WindowState != FormWindowState.Minimized) SaveBounds();
            lastState = WindowState;
        };
        FormClosing += delegate { SaveBounds(); };
    }

    async void OnShown(object sender, EventArgs e)
    {
        // started from a console (or by the simulator), Windows may keep the new window behind the others
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        TopMost = true;
        TopMost = false;
        Activate();
        try
        {
            Exception first = null;
            try
            {
                Directory.CreateDirectory(dataDir);
                var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(dataDir, "WebView2"));
                await web.EnsureCoreWebView2Async(env);
            }
            catch (Exception ex)
            {
                first = ex;
            }
            if (first != null)
            {
                // the WebView2 profile folder is locked by a WebView2 process still running, damaged, or was
                // made by another user (program started as administrator): once more, with a new control and
                // a profile folder of its own
                Program.Log("WebView2 in " + dataDir + ": " + first.Message + " - trying a new profile folder");
                Controls.Remove(web);
                web.Dispose();
                web = NewWebView();
                Controls.Add(web);
                string fresh = Path.Combine(Program.FallbackDataDir, "WebView2-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
                var env = await CoreWebView2Environment.CreateAsync(null, fresh);
                await web.EnsureCoreWebView2Async(env);
            }
            var core = web.CoreWebView2;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = true;
            // links to other sites (FR24, etc.) open in the normal browser
            core.NewWindowRequested += delegate(object s, CoreWebView2NewWindowRequestedEventArgs a)
            {
                a.Handled = true;
                OpenExternal(a.Uri);
            };
            core.NavigationStarting += delegate(object s, CoreWebView2NavigationStartingEventArgs a)
            {
                if (!a.Uri.StartsWith(url, StringComparison.OrdinalIgnoreCase) && a.IsUserInitiated)
                {
                    a.Cancel = true;
                    OpenExternal(a.Uri);
                }
            };
            core.DocumentTitleChanged += delegate { Text = string.IsNullOrEmpty(core.DocumentTitle) ? "LiveTraffic MSFS" : core.DocumentTitle; };
            core.Navigate(url);
        }
        catch (Exception ex)
        {
            ExitCode = 3;
            Program.Log("WebView2 could not start: " + ex);
            // no message box: node opens the page in the browser instead at once (exit code 3)
            Close();
        }
    }

    WebView2 NewWebView()
    {
        var w = new WebView2();
        w.Dock = DockStyle.Fill;
        w.DefaultBackgroundColor = BackColor;
        return w;
    }

    static void OpenExternal(string uri)
    {
        if (!uri.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !uri.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;
        try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); }
        catch (Exception) { }
    }

    void LoadBounds()
    {
        try
        {
            var p = File.ReadAllText(boundsFile).Trim().Split(' ');
            var r = new Rectangle(int.Parse(p[0]), int.Parse(p[1]), int.Parse(p[2]), int.Parse(p[3]));
            // only if it is still visible on one of the monitors (monitor may have been unplugged)
            foreach (var s in Screen.AllScreens)
            {
                if (s.WorkingArea.IntersectsWith(new Rectangle(r.X + 40, r.Y, Math.Max(r.Width - 80, 1), 40)))
                {
                    Bounds = r;
                    break;
                }
            }
            if (p.Length > 4 && p[4] == "max") WindowState = FormWindowState.Maximized;
        }
        catch (Exception) { }
    }

    void SaveBounds()
    {
        try
        {
            Directory.CreateDirectory(dataDir);
            var r = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            File.WriteAllText(boundsFile, r.X + " " + r.Y + " " + r.Width + " " + r.Height + (WindowState == FormWindowState.Maximized ? " max" : ""));
        }
        catch (Exception) { }
    }
}
