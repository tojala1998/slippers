// Slippers: its own window around the local page. Starts the page's server (which starts ComfyUI)
// and shuts both down when the window closes. Build with build.cmd.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Map = System.Collections.Generic.Dictionary<string, object>;

[assembly: AssemblyTitle("Slippers")]
[assembly: AssemblyProduct("Slippers")]
[assembly: AssemblyVersion("1.0.0.0")]

static class Program
{
    [STAThread]
    static void Main()
    {
        bool first;
        using (var only = new Mutex(true, @"Local\SlippersApp", out first))
        using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\SlippersShow"))
        {
            if (!first) { show.Set(); return; }  // already open: bring that window forward
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            var window = new MainWindow();
            var watcher = new Thread(() =>
            {
                while (show.WaitOne())
                    try { window.BeginInvoke((Action)window.ComeForward); } catch (InvalidOperationException) { }
            });
            watcher.IsBackground = true;
            watcher.Start();
            MainWindow.CleanUp(false);  // in case the last run was cut off
            Application.Run(window);
            window.WaitForBrowser();
            MainWindow.CleanUp(!window.Trouble);
            GC.KeepAlive(only);
        }
    }
}

class MainWindow : Form
{
    const string Home = "http://127.0.0.1:8190/";
    static readonly string AppDir = Config.AppDir, MakerDir = Config.MakerDir;
    static readonly Uri Splash = new Uri(Path.Combine(AppDir, "splash.html")), SetupPage = new Uri(Path.Combine(AppDir, "setup.html"));

    readonly WebView2 web = new WebView2();
    readonly HttpClient http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(6) };
    readonly KillOnClose job = new KillOnClose();
    Process server;
    Setup setup;
    bool closing, finished, starting;
    int browser;
    public bool Trouble;  // something failed, so the logs are worth keeping

    public MainWindow()
    {
        bool dark = IsDark();
        Text = "Slippers";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        AutoScaleMode = AutoScaleMode.None;
        BackColor = dark ? Color.FromArgb(0x12, 0x17, 0x14) : Color.FromArgb(0xf4, 0xf6, 0xf4);
        StartPosition = FormStartPosition.Manual;
        web.Dock = DockStyle.Fill;
        web.DefaultBackgroundColor = BackColor;
        Controls.Add(web);
        if (dark) { int on = 1; DwmSetWindowAttribute(Handle, 20, ref on, 4); }
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        Shown += async (s, e) => await Open();
        Load += (s, e) =>
        {
            Location = area.Location;  // on that screen first, so its scaling is the one used
            float scale = GetDpiForWindow(Handle) / 96f;
            Size = new Size(Math.Min((int)(1160 * scale), area.Width * 94 / 100), Math.Min((int)(860 * scale), area.Height * 94 / 100));
            Location = new Point(area.X + (area.Width - Width) / 2, area.Y + (area.Height - Height) / 2);
            MinimumSize = new Size((int)(460 * scale), (int)(480 * scale));
        };
    }

    public void ComeForward()
    {
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    async Task Open()
    {
        try
        {
            var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(AppDir, "data"));
            await web.EnsureCoreWebView2Async(env);
        }
        catch (Exception ex)
        {
            finished = true;
            if (ex is WebView2RuntimeNotFoundException)
            {
                if (MessageBox.Show(this, "Slippers needs Microsoft's WebView2 Runtime, which isn't on this PC. Open the page to get it?", "Slippers", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                    Process.Start("https://developer.microsoft.com/microsoft-edge/webview2/");
            }
            else MessageBox.Show(this, "Slippers couldn't open its window.\n\n" + ex.Message, "Slippers", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Close();
            return;
        }
        var core = web.CoreWebView2;
        browser = (int)core.BrowserProcessId;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreDevToolsEnabled = false;
        core.NavigationStarting += (s, e) => { if (!Allowed(e.Uri)) e.Cancel = true; };
        core.NewWindowRequested += (s, e) => { e.Handled = true; OpenPicture(e.Uri); };
        core.ProcessFailed += (s, e) =>
        {
            if (!closing && e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited) core.Reload();
        };
        core.WebMessageReceived += async (s, e) =>
        {
            if (!Allowed(e.Source)) return;
            var word = e.TryGetWebMessageAsString();
            if (IsPage(e.Source, SetupPage)) { await FromSetup(word); return; }
            if (word == "quit") Close();
            if (word == "retry") await Start();
            if (word == "setup") await OpenSetup();
        };
        setup = new Setup(ToSetup, job.Add);
        if (setup.Needed()) await Go(SetupPage.AbsoluteUri); else await Start();
    }

    // Called from other threads as well, so it hands over to the window's own.
    void ToSetup(Map news)
    {
        try
        {
            BeginInvoke((Action)(async () =>
            {
                if (closing || !IsPage(web.CoreWebView2.Source, SetupPage)) return;
                await web.CoreWebView2.ExecuteScriptAsync("on(" + new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(news) + ")");
                if (Equals(news["kind"], "finished")) { await Task.Delay(700); await Start(); }
            }));
        }
        catch (InvalidOperationException) { }  // the window has gone
    }

    async Task OpenSetup()
    {
        if (starting || closing) return;
        var state = await State() ?? "";
        if (Busy(state) && MessageBox.Show(this, "A picture is still being made. Stop it and open setup?", "Slippers", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        await Go(Splash.AbsoluteUri + "?" + DateTime.Now.Ticks);
        await Tell("say", "Opening setup…");
        await StopServer();
        if (!closing) await Go(SetupPage.AbsoluteUri);
    }

    async Task FromSetup(string words)
    {
        Map d;
        try { d = new JavaScriptSerializer().Deserialize<Map>(words); } catch (ArgumentException) { return; }
        string what = Config.Text(d, "do"), path = Config.Text(d, "path"), wrong = null;
        try
        {
            if (what == "scan") await setup.Scan();
            if (what == "stop") setup.Stop();
            if (what == "discard") await setup.Discard(path);
            if (what == "link" && Setup.Links.ContainsKey(Config.Text(d, "to"))) Process.Start(Setup.Links[Config.Text(d, "to")]);
            if (what == "skip") await Start();
            if (what == "begin") setup.Begin(path, (Map)d["picks"], ((IEnumerable)d["updates"]).Cast<object>().Select(x => x.ToString()).ToList(), Config.Text(d, "improve"), Config.Text(d, "tier"), Equals(d["check"], true));
            if (what == "file")
                using (var box = new OpenFileDialog { Title = "Pick a model file", Filter = "Model files (*.safetensors)|*.safetensors" })
                    if (box.ShowDialog(this) == DialogResult.OK) await setup.Take(Config.Text(d, "role"), box.FileName);
            if (what == "browse" || what == "browseNew")
                using (var box = new FolderBrowserDialog { Description = what == "browse" ? "Pick your ComfyUI_windows_portable folder" : "Pick where to put ComfyUI", ShowNewFolderButton = what != "browse" })
                    if (box.ShowDialog(this) == DialogResult.OK) await setup.Browse(box.SelectedPath, what == "browseNew");
        }
        catch (SetupProblem ex) { wrong = ex.Message; }
        catch (IOException ex) { wrong = ex.Message; }
        catch (UnauthorizedAccessException ex) { wrong = ex.Message; }
        if (wrong != null) ToSetup(new Map { { "kind", "problem" }, { "words", wrong } });
    }

    static bool IsPage(string uri, Uri page)
    {
        // Compared as text, because .NET counts anything after "?" as part of a file's name.
        return string.Equals(uri.Split('?', '#')[0], page.AbsoluteUri, StringComparison.OrdinalIgnoreCase);
    }

    static bool Busy(string state) { return state.Contains("\"state\": \"drawing\"") || state.Contains("\"state\": \"waiting\""); }

    static bool Allowed(string uri)
    {
        return uri.StartsWith(Home, StringComparison.Ordinal) || IsPage(uri, Splash) || IsPage(uri, SetupPage);
    }

    // The page shows full-size pictures itself. This covers a middle-click or "open in new window".
    static void OpenPicture(string uri)
    {
        Uri u;
        if (!uri.StartsWith(Home + "image/", StringComparison.Ordinal) || !Uri.TryCreate(uri, UriKind.Absolute, out u)) return;
        var name = Uri.UnescapeDataString(u.AbsolutePath.Substring("/image/".Length)).Replace('/', '\\');
        string path, output = Path.Combine(Config.ComfyRoot, @"ComfyUI\output");
        try { path = Path.GetFullPath(Path.Combine(output, name)); } catch (ArgumentException) { return; }
        if (path.StartsWith(output + "\\", StringComparison.OrdinalIgnoreCase) && path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
        {
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception) { Process.Start("explorer.exe", "/select,\"" + path + "\""); }  // no picture viewer set
        }
    }

    async Task Go(string uri)
    {
        var there = new TaskCompletionSource<bool>();
        EventHandler<CoreWebView2NavigationCompletedEventArgs> landed = (s, e) => there.TrySetResult(e.IsSuccess);
        web.CoreWebView2.NavigationCompleted += landed;
        // A new address each time, so that changing only the part after # still loads the page again.
        web.CoreWebView2.Navigate(uri);
        await Task.WhenAny(there.Task, Task.Delay(5000));
        web.CoreWebView2.NavigationCompleted -= landed;
    }

    Task Tell(string call, string words = null)
    {
        if (call == "failed") Trouble = true;
        if (words != null) call += "(\"" + words.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", " ").Replace("\n", " ") + "\")";
        return web.CoreWebView2.ExecuteScriptAsync(call);
    }

    async Task<string> State()
    {
        try { return await http.GetStringAsync(Home + "state"); }
        catch (HttpRequestException) { return null; }
        catch (TaskCanceledException) { return null; }
    }

    async Task Start()
    {
        if (starting || closing) return;
        starting = true;
        try
        {
            await Go(Splash.AbsoluteUri + "?" + DateTime.Now.Ticks);
            var clock = Stopwatch.StartNew();
            var with = Config.Text(Config.Load(), "improve_with");
            await Tell("about", with == "claude" ? "Claude helps with the wording. The drawing happens on this PC." : with == "codex" ? "Codex helps with the wording. The drawing happens on this PC." : "Everything happens on this PC.");
            await Tell("say", "Getting ready…");
            if (await State() == null)
            {
                string wrong = null;
                try
                {
                    server = Process.Start(new ProcessStartInfo(Path.Combine(Config.ComfyRoot, @"python_embeded\pythonw.exe"),
                        "-s -B \"" + Path.Combine(MakerDir, "server.py") + "\" --no-browser") { UseShellExecute = false, WorkingDirectory = MakerDir });
                    job.Add(server);
                }
                catch (System.ComponentModel.Win32Exception ex) { wrong = ex.Message; }
                if (wrong != null) { await Tell("failed", "Python couldn't be started: " + wrong); return; }
            }
            while (!closing)
            {
                var state = await State();
                if (closing) return;
                if (state == null)
                {
                    if (server != null && server.HasExited) { await Tell("failed", "The part that runs the page stopped. Details are in slippers.log."); return; }
                }
                else if (state.Contains("\"ready\": true")) break;
                else if (state.Contains("\"problem\": \""))
                {
                    await StopServer();
                    await Tell("failed", "ComfyUI stopped while starting. Details are in comfyui.log.");
                    return;
                }
                else await Tell("say", clock.Elapsed.TotalSeconds < 30 ? "Waking up ComfyUI. This usually takes 10 to 20 seconds." : "Still waking up ComfyUI. It's slower the first time after a restart.");
                if (clock.Elapsed.TotalSeconds > 180)
                {
                    await StopServer();
                    await Tell("failed", "ComfyUI took too long to start. Details are in comfyui.log.");
                    return;
                }
                await Task.Delay(400);
            }
            if (closing) return;
            Trouble = false;
            await Tell("done()");
            await Task.Delay(1100);
            if (!closing) await Go(Home);
        }
        finally { starting = false; }
        if (!closing) await TellUpdates();
    }

    // Shows an Updates button on the page if something newer is out. Being offline is fine.
    async Task TellUpdates()
    {
        int n = 0;
        try { n = await setup.CountUpdates(); }
        catch (Exception) { return; }  // never worth interrupting for
        if (n > 0 && !closing && web.CoreWebView2.Source.StartsWith(Home, StringComparison.Ordinal)) await web.CoreWebView2.ExecuteScriptAsync("updates(" + n + ")");
    }

    async Task StopServer()
    {
        try { await http.PostAsync(Home + "quit", new StringContent("{}", Encoding.UTF8, "application/json")); }
        catch (HttpRequestException) { }
        catch (TaskCanceledException) { }
        for (int i = 0; i < 60 && server != null && !server.HasExited; i++) await Task.Delay(100);
        job.KillAll();  // anything that didn't stop when asked
        server = null;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (finished || e.CloseReason == CloseReason.WindowsShutDown || web.CoreWebView2 == null) return;
        e.Cancel = true;
        if (!closing) BeginInvoke((Action)(async () => await CloseDown()));
    }

    async Task CloseDown()
    {
        if (closing) return;
        closing = true;
        var state = starting ? "" : await State() ?? "";  // nothing can be drawing before it has started
        bool fetching = setup != null && setup.Work != null && !setup.Work.IsCompleted;
        if (fetching && MessageBox.Show(this, "Setup is still working. Close anyway? What's downloaded so far is kept, so you can carry on later.", "Slippers", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
        {
            closing = false;
            return;
        }
        if (fetching) { setup.Stop(); await Task.WhenAny(setup.Work, Task.Delay(setup.Changing ? 600000 : 5000)); }
        if (Busy(state))
        {
            if (MessageBox.Show(this, "A picture is still being made. Close anyway?", "Slippers", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            {
                closing = false;
                return;
            }
        }
        try
        {
            await Go(Splash.AbsoluteUri + "?" + DateTime.Now.Ticks + "#closing");
            await Task.WhenAll(StopServer(), Task.Delay(1900));
        }
        catch (InvalidOperationException) { }  // the web view itself is gone
        catch (COMException) { }
        finished = true;
        Close();
    }

    // The web view's helpers hold its files open for a moment after the window goes.
    public void WaitForBrowser()
    {
        try { if (browser != 0) using (var p = Process.GetProcessById(browser)) p.WaitForExit(5000); }
        catch (ArgumentException) { }  // already gone
        catch (InvalidOperationException) { }
    }

    // Leaves nothing behind but pictures: removes the web view's files and the logs of a run that went well.
    public static void CleanUp(bool logs)
    {
        Remove(Path.Combine(AppDir, "data"));
        if (!logs) return;
        foreach (var name in new[] { "slippers.log", "comfyui.log" })
            try { File.Delete(Path.Combine(MakerDir, name)); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    static void Remove(string folder)
    {
        for (int i = 0; i < 20 && Directory.Exists(folder); i++)
        {
            try { Directory.Delete(folder, true); }
            catch (IOException) { Thread.Sleep(150); }
            catch (UnauthorizedAccessException) { Thread.Sleep(150); }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { job.Dispose(); http.Dispose(); }
        base.Dispose(disposing);
    }

    static bool IsDark()
    {
        return Equals(Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 1), 0);
    }

    [DllImport("user32.dll")]
    static extern uint GetDpiForWindow(IntPtr window);

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr window, int what, ref int value, int size);
}

// Windows ends everything in this group when the app goes away, even if the app crashes.
class KillOnClose : IDisposable
{
    IntPtr handle;

    public KillOnClose()
    {
        handle = CreateJobObject(IntPtr.Zero, null);
        var info = new Limits();
        info.Basic.LimitFlags = 0x2000;  // kill on close
        int size = Marshal.SizeOf(typeof(Limits));
        var p = Marshal.AllocHGlobal(size);
        try { Marshal.StructureToPtr(info, p, false); SetInformationJobObject(handle, 9, p, (uint)size); }
        finally { Marshal.FreeHGlobal(p); }
    }

    public void Add(Process p) { AssignProcessToJobObject(handle, p.Handle); }
    public void KillAll() { if (handle != IntPtr.Zero) TerminateJobObject(handle, 0); }
    public void Dispose() { if (handle != IntPtr.Zero) { CloseHandle(handle); handle = IntPtr.Zero; } }

    [StructLayout(LayoutKind.Sequential)]
    struct BasicLimits
    {
        public long PerProcess, PerJob; public uint LimitFlags; public UIntPtr MinSet, MaxSet;
        public uint ActiveProcesses; public UIntPtr Affinity; public uint Priority, Scheduling;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct Io { public ulong A, B, C, D, E, F; }
    [StructLayout(LayoutKind.Sequential)]
    struct Limits { public BasicLimits Basic; public Io Io; public UIntPtr A, B, C, D; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr a, string name);
    [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr job, int kind, IntPtr info, uint size);
    [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll")] static extern bool TerminateJobObject(IntPtr job, uint code);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
}
