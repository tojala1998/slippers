// Setup: finds ComfyUI, the models and the command lines already on this PC, and fetches what's missing.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Map = System.Collections.Generic.Dictionary<string, object>;

static class Config
{
    public static readonly string AppDir = AppDomain.CurrentDomain.BaseDirectory;
    public static readonly string MakerDir = Path.GetFullPath(Path.Combine(AppDir, ".."));
    static readonly string Store = Path.Combine(MakerDir, "config.json");

    public static Map Read(string path)
    {
        try { return new JavaScriptSerializer().Deserialize<Map>(File.ReadAllText(path, Encoding.UTF8)) ?? new Map(); }
        catch (IOException) { return new Map(); }
        catch (ArgumentException) { return new Map(); }
        catch (InvalidOperationException) { return new Map(); }
    }

    public static Map Load() { return Read(Store); }

    public static string Text(Map d, string key)
    {
        object v;
        return d.TryGetValue(key, out v) && v != null ? v.ToString() : "";
    }

    public static void Save(Map d)
    {
        File.WriteAllText(Store + ".new", new JavaScriptSerializer().Serialize(d), new UTF8Encoding(false));
        if (File.Exists(Store)) File.Replace(Store + ".new", Store, null); else File.Move(Store + ".new", Store);
    }

    public static string ComfyRoot
    {
        get
        {
            var set = Text(Load(), "comfyui_folder");
            return set != "" ? set : Path.GetFullPath(Path.Combine(MakerDir, @"..\ComfyUI_windows_portable"));
        }
    }
}

class Item
{
    public string Id, Label, File, Folder, Url, Sha, Licence;
    public long Size, Unpacked;
    public bool Optional;

    public Item(Map d)
    {
        Id = Config.Text(d, "id"); Label = Config.Text(d, "label"); File = Config.Text(d, "file"); Folder = Config.Text(d, "folder");
        Url = Config.Text(d, "url"); Sha = Config.Text(d, "sha256"); Licence = Config.Text(d, "licence");
        Size = Convert.ToInt64(d["size"]); Unpacked = d.ContainsKey("unpacked") ? Convert.ToInt64(d["unpacked"]) : 0;
        Optional = d.ContainsKey("optional") && Equals(d["optional"], true);
    }
}

class SetupProblem : Exception { public SetupProblem(string words) : base(words) { } }

class Setup
{
    readonly Action<Map> tell;
    readonly Action<Process> adopt;  // puts a helper program in the group that ends with the app
    readonly HttpClient net;
    readonly Item comfyItem;
    readonly List<Item> models = new List<Item>();
    readonly List<string> found = new List<string>();
    string newIn;
    CancellationTokenSource stop;
    public Task Work { get; private set; }

    public static readonly Dictionary<string, string> Links = new Dictionary<string, string>
    {
        { "claude", "https://claude.com/claude-code" },
        { "codex", "https://github.com/openai/codex" },
        { "comfyui", "https://github.com/Comfy-Org/ComfyUI/releases" },
        { "models", "https://huggingface.co/Comfy-Org/Flux-2-Klein-4B/tree/main/split_files" },
        { "driver", "https://www.nvidia.com/drivers" },
    };

    public Setup(Action<Map> tell, Action<Process> adopt)
    {
        this.tell = tell; this.adopt = adopt;
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)12288;
        net = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        net.DefaultRequestHeaders.UserAgent.ParseAdd("Slippers");
        var list = Config.Read(Path.Combine(Config.AppDir, "downloads.json"));
        comfyItem = new Item((Map)list["comfyui"]);
        foreach (Map m in (IEnumerable)list["models"]) models.Add(new Item(m));
        newIn = Path.GetFullPath(Path.Combine(Config.MakerDir, ".."));
    }

    public static bool IsComfy(string root)
    {
        return File.Exists(Path.Combine(root, @"python_embeded\pythonw.exe")) && File.Exists(Path.Combine(root, @"ComfyUI\main.py"));
    }

    // Setup shows the first time, and again if something it needs has gone.
    public bool Needed()
    {
        object done;
        if (!Config.Load().TryGetValue("setup_done", out done) || !Equals(done, true)) return true;
        var root = Config.ComfyRoot;
        if (!IsComfy(root)) return true;
        bool text = models.Any(m => m.Id.StartsWith("text") && File.Exists(Place(root, m)));
        return !text || models.Any(m => !m.Optional && !m.Id.StartsWith("text") && !File.Exists(Place(root, m)));
    }

    static string Place(string root, Item m) { return Path.Combine(root, @"ComfyUI\models", m.Folder, m.File); }

    // ---- looking around

    static IEnumerable<string> Folders(string parent)
    {
        try { return Directory.GetDirectories(parent); }
        catch (IOException) { return new string[0]; }
        catch (UnauthorizedAccessException) { return new string[0]; }
    }

    static string Known(Environment.SpecialFolder f) { return Environment.GetFolderPath(f); }

    static List<string> Look(string parent, bool below)
    {
        var hits = new List<string>();
        var places = new List<string> { parent };
        if (below) places.AddRange(Folders(parent).Where(f => !Regex.IsMatch(Path.GetFileName(f), @"^(\$|Windows|Program|System Volume|Recovery)", RegexOptions.IgnoreCase)));
        foreach (var p in places)
            foreach (var c in new[] { p, Path.Combine(p, "ComfyUI_windows_portable"), Path.Combine(p, @"ComfyUI_windows_portable_nvidia\ComfyUI_windows_portable") })
                if (IsComfy(c)) hits.Add(c);
        return hits;
    }

    void Find()
    {
        string home = Known(Environment.SpecialFolder.UserProfile);
        var jobs = new List<Task<List<string>>>();
        foreach (var p in new[] { Path.GetFullPath(Path.Combine(Config.MakerDir, "..")), home, Path.Combine(home, "Downloads"), Known(Environment.SpecialFolder.DesktopDirectory), Known(Environment.SpecialFolder.MyDocuments) })
        {
            var place = p;
            jobs.Add(Task.Run(() => Look(place, true)));
        }
        foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed))
        {
            var root = d.Name;
            jobs.Add(Task.Run(() => Look(root, true)));
        }
        Task.WaitAll(jobs.ToArray(), 4000);  // a sleeping or online drive isn't worth waiting for
        var all = new List<string>();
        if (IsComfy(Config.ComfyRoot)) all.Add(Config.ComfyRoot);
        foreach (var j in jobs) if (j.Status == TaskStatus.RanToCompletion) all.AddRange(j.Result);
        foreach (var c in all.Select(Path.GetFullPath)) if (!found.Contains(c, StringComparer.OrdinalIgnoreCase)) found.Add(c);
    }

    // The same model is published with slightly different headers, so a few bytes either way are fine.
    static bool Alike(string path, Item m) { return Math.Abs(new FileInfo(path).Length - m.Size) < 100000; }

    string Elsewhere(Item m, string root)
    {
        string home = Known(Environment.SpecialFolder.UserProfile);
        var places = found.Where(f => !f.Equals(root, StringComparison.OrdinalIgnoreCase)).Select(f => Place(f, m)).ToList();
        places.Add(Path.Combine(Known(Environment.SpecialFolder.MyDocuments), @"ComfyUI\models", m.Folder, m.File));  // the ComfyUI desktop app
        places.Add(Path.Combine(home, @"ComfyUI\models", m.Folder, m.File));
        places.Add(Path.Combine(home, "Downloads", m.File));
        return places.FirstOrDefault(p => { try { return Alike(p, m); } catch (IOException) { return false; } });
    }

    static string OnPath(params string[] names)
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').Where(x => x.Trim() != ""))
            foreach (var n in names)
                try { var p = Path.Combine(dir.Trim().Trim('"'), n); if (File.Exists(p)) return p; } catch (ArgumentException) { }
        return null;
    }

    static string Newest(string pattern)
    {
        // A path that may have * for whole folder names.
        IEnumerable<string> at = new[] { Path.GetPathRoot(pattern) };
        var parts = pattern.Substring(Path.GetPathRoot(pattern).Length).Split('\\');
        foreach (var part in parts)
        {
            var p = part;
            at = p == "*" ? at.SelectMany(Folders).ToList() : at.Select(a => Path.Combine(a, p)).ToList();
        }
        return at.Where(File.Exists).OrderByDescending(File.GetLastWriteTime).FirstOrDefault();
    }

    static string FindClaude(Map config)
    {
        string home = Known(Environment.SpecialFolder.UserProfile), roaming = Known(Environment.SpecialFolder.ApplicationData), set = Config.Text(config, "claude_path");
        return (set != "" ? Newest(set) : null) ?? OnPath("claude.exe") ?? Newest(Path.Combine(home, @".local\bin\claude.exe")) ?? Newest(Path.Combine(roaming, @"Claude\claude-code\*\claude.exe"));
    }

    static string FindCodex(Map config)
    {
        string roaming = Known(Environment.SpecialFolder.ApplicationData), set = Config.Text(config, "codex_path");
        return (set != "" && File.Exists(set) ? set : null) ?? OnPath("codex.cmd", "codex.exe") ?? Newest(Path.Combine(roaming, @"npm\codex.cmd"));
    }

    static Map Computer()
    {
        long kb; GetPhysicallyInstalledSystemMemory(out kb);
        var pc = new Map { { "gpu", null }, { "vram", 0.0 }, { "ram", Math.Round(kb / 1048576.0, 1) } };
        try
        {
            using (var p = Process.Start(new ProcessStartInfo("nvidia-smi", "--query-gpu=name,memory.total --format=csv,noheader,nounits") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true }))
            {
                var read = p.StandardOutput.ReadToEndAsync();
                if (!p.WaitForExit(8000)) { p.Kill(); return pc; }
                foreach (var line in read.Result.Split('\n'))
                {
                    var bits = line.Split(',');
                    double mb;
                    if (bits.Length < 2 || !double.TryParse(bits[1].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out mb)) continue;
                    if (mb / 1024 > (double)pc["vram"]) { pc["gpu"] = bits[0].Trim(); pc["vram"] = Math.Round(mb / 1024, 1); }
                }
            }
        }
        catch (System.ComponentModel.Win32Exception) { }  // no NVIDIA driver
        return pc;
    }

    static double Free(string folder)
    {
        try { return new DriveInfo(Path.GetPathRoot(folder)).AvailableFreeSpace; }
        catch (ArgumentException) { return 0; }
        catch (IOException) { return 0; }
    }

    static string Version(string root)
    {
        try { var m = Regex.Match(File.ReadAllText(Path.Combine(root, @"ComfyUI\comfyui_version.py")), "__version__ = \"([\\d.]+)\""); return m.Success ? m.Groups[1].Value : ""; }
        catch (IOException) { return ""; }
    }

    Map Report()
    {
        var config = Config.Load();
        var places = new List<Map>();
        // For each ComfyUI, and for a new one, what is there and what would have to be fetched.
        foreach (var root in found.Concat(new[] { Path.Combine(newIn, "ComfyUI_windows_portable") }))
        {
            if (places.Any(p => ((string)p["path"]).Equals(root, StringComparison.OrdinalIgnoreCase))) continue;
            bool isNew = !found.Contains(root);
            places.Add(new Map
            {
                { "path", root }, { "isNew", isNew }, { "version", isNew ? "" : Version(root) }, { "free", Free(root) },
                { "part", isNew ? Part(Path.Combine(newIn, comfyItem.File)) : 0 },
                { "models", models.Select(m => { var at = Place(root, m); var there = File.Exists(at); return new Map {
                    { "id", m.Id }, { "here", there }, { "odd", there && !Alike(at, m) }, { "from", there ? null : Elsewhere(m, root) }, { "part", there ? 0 : Part(at) } }; }).ToList() },
            });
        }
        return new Map
        {
            { "kind", "report" }, { "pc", Computer() }, { "tuning", Config.Read(Path.Combine(Config.MakerDir, "tuning.json")) }, { "places", places },
            { "chosen", Config.Text(config, "comfyui_folder") }, { "newIn", newIn }, { "comfyui", Describe(comfyItem) }, { "items", models.Select(Describe).ToList() },
            { "claude", FindClaude(config) }, { "codex", FindCodex(config) }, { "improve", Config.Text(config, "improve_with") }, { "tier", Config.Text(config, "tuned_for") },
            { "again", config.ContainsKey("setup_done") },
        };
    }

    static Map Describe(Item m)
    {
        return new Map { { "id", m.Id }, { "label", m.Label }, { "file", m.File }, { "folder", m.Folder }, { "size", m.Size }, { "unpacked", m.Unpacked }, { "licence", m.Licence }, { "optional", m.Optional }, { "site", new Uri(m.Url).Host } };
    }

    static long Part(string final) { var f = new FileInfo(final + ".part"); return f.Exists ? f.Length : 0; }

    // ---- what the page asks for

    public Task Scan() { return Task.Run(() => { Find(); tell(Report()); }); }

    public Task Browse(string folder, bool forNew)
    {
        return Task.Run(() =>
        {
            if (forNew) newIn = folder;
            else
            {
                var hit = new[] { folder, Path.Combine(folder, "ComfyUI_windows_portable"), Path.GetFullPath(Path.Combine(folder, "..")) }.FirstOrDefault(IsComfy);
                if (hit == null) { Say("problem", "That folder doesn't have the portable version of ComfyUI in it. Look for the one that contains python_embeded and ComfyUI."); return; }
                if (!found.Contains(hit, StringComparer.OrdinalIgnoreCase)) found.Add(hit);
                var r = Report(); r["pick"] = hit; tell(r); return;
            }
            var again = Report(); again["pick"] = Path.Combine(newIn, "ComfyUI_windows_portable"); tell(again);
        });
    }

    void Say(string kind, string words) { tell(new Map { { "kind", kind }, { "words", words } }); }

    public void Stop() { var s = stop; if (s != null) s.Cancel(); }

    // Removes unfinished downloads for the ComfyUI folder given.
    public Task Discard(string root)
    {
        return Task.Run(() =>
        {
            root = Checked(root);
            foreach (var f in models.Select(m => Place(root, m)).Concat(new[] { Path.Combine(newIn, comfyItem.File) }))
                try { File.Delete(f + ".part"); } catch (DirectoryNotFoundException) { }
            tell(Report());
        });
    }

    string Checked(string root)
    {
        var fresh = Path.Combine(newIn, "ComfyUI_windows_portable");
        var hit = found.Concat(new[] { fresh }).FirstOrDefault(f => f.Equals(root, StringComparison.OrdinalIgnoreCase));
        if (hit == null) throw new SetupProblem("That folder isn't on the list any more. Press Look again.");
        return hit;
    }

    public void Begin(string root, List<string> ids, string improve, string tier)
    {
        if (Work != null && !Work.IsCompleted) return;
        stop = new CancellationTokenSource();
        var token = stop.Token;
        Work = Task.Run(async () =>
        {
            string wrong = null; bool halted = false;
            try
            {
                root = Checked(root);
                var wanted = models.Where(m => ids.Contains(m.Id) && !File.Exists(Place(root, m))).ToList();
                bool fresh = !IsComfy(root);
                double need = wanted.Where(m => Elsewhere(m, root) == null).Sum(m => (double)(m.Size - Part(Place(root, m))));
                if (fresh) need += comfyItem.Size - Part(Path.Combine(newIn, comfyItem.File)) + comfyItem.Unpacked;
                if (need + 1e9 > Free(root)) throw new SetupProblem("There isn't enough room on " + Path.GetPathRoot(root) + ". It needs about " + Math.Ceiling(need / 1e9 + 1) + " GB free.");
                if (fresh) await NewComfy(root, token);
                foreach (var m in wanted) await Bring(m, root, token);
                Finish(root, improve, tier);
                Say("finished", "Everything is ready.");
            }
            catch (OperationCanceledException) { halted = true; }
            catch (SetupProblem ex) { wrong = ex.Message; }
            catch (IOException ex) { wrong = "A file couldn't be written: " + ex.Message; }
            catch (UnauthorizedAccessException ex) { wrong = "Windows didn't allow that: " + ex.Message; }
            if (halted) Say("halted", "Stopped. What was downloaded so far is kept, so you can carry on later.");
            if (wrong != null) Say("problem", wrong);
            if (halted || wrong != null) tell(Report());
        });
    }

    void Finish(string root, string improve, string tier)
    {
        var config = Config.Load();
        config["comfyui_folder"] = root;
        config["improve_with"] = improve == "claude" || improve == "codex" ? improve : "local";
        config["tuned_for"] = Regex.IsMatch(tier ?? "", @"^\w{1,8}$") ? tier : "auto";
        if (Config.Text(config, "claude_path") == "" && FindClaude(config) != null) config["claude_path"] = FindClaude(config);
        if (Config.Text(config, "codex_path") == "" && FindCodex(config) != null) config["codex_path"] = FindCodex(config);
        config["setup_done"] = true;
        Config.Save(config);
    }

    async Task NewComfy(string root, CancellationToken token)
    {
        if (Directory.Exists(root)) throw new SetupProblem("There's already a folder at " + root + ", but it isn't a complete ComfyUI. Move or rename it, or pick another place.");
        var archive = Path.Combine(newIn, comfyItem.File);
        if (!File.Exists(archive)) await Fetch(comfyItem, archive, token);
        Say("doing", "Unpacking ComfyUI. This can take a few minutes.");
        var box = Path.Combine(newIn, "_slippers_unpacking");
        if (Directory.Exists(box)) Directory.Delete(box, true);
        Directory.CreateDirectory(box);
        bool ok = false;
        try
        {
            // The tar that comes with Windows 11 opens .7z files.
            using (var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "tar.exe"), "-xf \"" + archive + "\" -C \"" + box + "\"") { UseShellExecute = false, CreateNoWindow = true }))
            {
                adopt(p);
                while (!p.WaitForExit(300)) if (token.IsCancellationRequested) { p.Kill(); p.WaitForExit(5000); token.ThrowIfCancellationRequested(); }
                ok = p.ExitCode == 0 && IsComfy(Path.Combine(box, "ComfyUI_windows_portable"));
            }
            if (ok) Directory.Move(Path.Combine(box, "ComfyUI_windows_portable"), root);
        }
        finally { try { Directory.Delete(box, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        if (!ok) throw new SetupProblem("Windows couldn't unpack ComfyUI. Unpack " + archive + " yourself with 7-Zip, then press Look again.");
        File.Delete(archive);
        found.Add(root);
    }

    async Task Bring(Item m, string root, CancellationToken token)
    {
        var to = Place(root, m);
        Directory.CreateDirectory(Path.GetDirectoryName(to));
        var from = Elsewhere(m, root);
        if (from == null) { await Fetch(m, to, token); return; }
        Say("doing", "Adding " + m.Label + " from " + from);
        if (CreateHardLink(to, from, IntPtr.Zero)) return;  // same drive: both places share one copy
        try
        {
            using (var a = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
            using (var b = new FileStream(to + ".part", FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20)) await a.CopyToAsync(b, 1 << 20, token);
            File.Move(to + ".part", to);
        }
        catch (OperationCanceledException) { File.Delete(to + ".part"); throw; }
    }

    async Task Fetch(Item m, string final, CancellationToken token)
    {
        var part = final + ".part";
        Directory.CreateDirectory(Path.GetDirectoryName(final));
        long have = Part(final);
        if (have > m.Size) { File.Delete(part); have = 0; }
        int misses = 0;
        var clock = Stopwatch.StartNew(); long shownAt = -1000, base0 = have;
        while (have < m.Size)
        {
            string wrong = null; long before = have;
            try
            {
                using (var ask = new HttpRequestMessage(HttpMethod.Get, m.Url))
                {
                    if (have > 0) ask.Headers.Range = new RangeHeaderValue(have, null);
                    using (var reply = await net.SendAsync(ask, HttpCompletionOption.ResponseHeadersRead, token))
                    {
                        if (have > 0 && reply.StatusCode != HttpStatusCode.PartialContent) { File.Delete(part); base0 = have = before = 0; }
                        reply.EnsureSuccessStatusCode();
                        using (token.Register(reply.Dispose))
                        using (var from = await reply.Content.ReadAsStreamAsync())
                        using (var to = new FileStream(part, FileMode.Append, FileAccess.Write, FileShare.Read, 1 << 20))
                        {
                            var chunk = new byte[1 << 20];
                            while (have < m.Size)
                            {
                                var read = from.ReadAsync(chunk, 0, (int)Math.Min(chunk.Length, m.Size - have));
                                if (await Task.WhenAny(read, Task.Delay(30000)) != read) { var late = read.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted); throw new IOException("the download stopped answering"); }
                                int n = await read;
                                if (n == 0) break;
                                to.Write(chunk, 0, n);
                                have += n;
                                if (clock.ElapsedMilliseconds - shownAt > 300) { shownAt = clock.ElapsedMilliseconds; Progress(m, have, (have - base0) / Math.Max(0.5, clock.Elapsed.TotalSeconds)); }
                            }
                        }
                    }
                }
            }
            catch (HttpRequestException ex) { wrong = ex.InnerException != null ? ex.InnerException.Message : ex.Message; }
            catch (IOException ex) { if ((ex.HResult & 0xFFFF) == 112) throw new SetupProblem("The drive is full."); wrong = ex.Message; }
            catch (ObjectDisposedException) { wrong = "the connection closed"; }
            catch (WebException ex) { wrong = ex.Message; }
            token.ThrowIfCancellationRequested();
            if (have >= m.Size) break;
            misses = have > before ? 1 : misses + 1;  // it's only stuck if nothing arrives several times in a row
            if (misses > 4) throw new SetupProblem("Couldn't download " + m.File + " from " + new Uri(m.Url).Host + " (" + (wrong ?? "it ended early") + "). Check your connection and try again. What arrived so far is kept.");
            Say("doing", "The connection dropped. Trying again…");
            await Task.Delay(1500 * misses, token);
        }
        Say("doing", "Checking " + m.Label);
        string sum;
        using (var sha = new SHA256Cng())
        using (var f = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
        {
            var chunk = new byte[1 << 22]; int n;
            while ((n = f.Read(chunk, 0, chunk.Length)) > 0) { token.ThrowIfCancellationRequested(); sha.TransformBlock(chunk, 0, n, null, 0); }
            sha.TransformFinalBlock(chunk, 0, 0);
            sum = BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
        }
        if (sum != m.Sha) { File.Delete(part); throw new SetupProblem(m.File + " didn't match its published checksum, so it was deleted. Try again."); }
        File.Move(part, final);
    }

    void Progress(Item m, long have, double speed)
    {
        tell(new Map { { "kind", "progress" }, { "id", m.Id }, { "label", m.Label }, { "have", have }, { "size", m.Size }, { "speed", speed } });
    }

    [DllImport("kernel32.dll")] static extern bool GetPhysicallyInstalledSystemMemory(out long kb);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool CreateHardLink(string to, string from, IntPtr nothing);
}
