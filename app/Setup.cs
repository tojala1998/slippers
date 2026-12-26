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
    public string Id, Label, File, Folder, Role, Repo, RepoPath, Url, Sha, Licence, Version;
    public long Size, Unpacked;
    public bool LookedUp;  // the newest version is known, rather than only the tested one
    public readonly string TestedSha;  // the version listed in downloads.json
    public readonly long TestedSize;

    public Item(Map d, string folder)
    {
        Id = Config.Text(d, "id"); Label = Config.Text(d, "label"); File = Config.Text(d, "file"); Folder = folder; Role = Config.Text(d, "role");
        Repo = Config.Text(d, "repo"); RepoPath = Config.Text(d, "path"); Version = Config.Text(d, "version");
        Url = Config.Text(d, "url"); Sha = TestedSha = Config.Text(d, "sha256"); Licence = Config.Text(d, "licence");
        Size = TestedSize = Convert.ToInt64(d["size"]); Unpacked = d.ContainsKey("unpacked") ? Convert.ToInt64(d["unpacked"]) : 0;
    }
}

class Role
{
    public string Id, Label, Folder, About;
    public bool Optional;
    public Role(Map d) { Id = Config.Text(d, "id"); Label = Config.Text(d, "label"); Folder = Config.Text(d, "folder"); About = Config.Text(d, "about"); Optional = d.ContainsKey("optional") && Equals(d["optional"], true); }
}

class SetupProblem : Exception { public SetupProblem(string words) : base(words) { } }

class Setup
{
    readonly Action<Map> tell;
    readonly Action<Process> adopt;  // puts a helper program in the group that ends with the app
    readonly HttpClient net;
    readonly Item comfyItem;
    readonly List<Item> models = new List<Item>();
    readonly List<Role> roles = new List<Role>();
    readonly Dictionary<string, string> own = new Dictionary<string, string>();  // a file picked from somewhere else, by role
    bool latest;  // the repos answered, so sizes and checksums are for the newest version
    readonly List<string> found = new List<string>();
    string newIn;
    CancellationTokenSource stop;
    public Task Work { get; private set; }
    public bool Changing { get; private set; }  // ComfyUI is being updated, which has to be left to finish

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
        comfyItem = new Item((Map)list["comfyui"], "");
        foreach (Map r in (IEnumerable)list["roles"]) roles.Add(new Role(r));
        foreach (Map m in (IEnumerable)list["models"]) models.Add(new Item(m, roles.First(r => r.Id == Config.Text(m, "role")).Folder));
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
        return roles.Any(r => !r.Optional && !File.Exists(Path.Combine(root, @"ComfyUI\models", r.Folder, Picked(r))));
    }

    // The file in use for a job: the one picked in setup, or the usual one that's there.
    string Picked(Role r)
    {
        var picks = Sub(Config.Load(), "models");
        if (picks.ContainsKey(r.Id)) return Config.Text(picks, r.Id);
        var usual = models.Where(m => m.Role == r.Id).ToList();
        return (usual.FirstOrDefault(m => File.Exists(Place(Config.ComfyRoot, m))) ?? usual[0]).File;
    }

    static Map Sub(Map d, string key) { object v; return d.TryGetValue(key, out v) && v is Map ? (Map)v : new Map(); }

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
    static bool Alike(string path, Item m) { long n = new FileInfo(path).Length; return Math.Abs(n - m.Size) < 100000 || Math.Abs(n - m.TestedSize) < 100000; }

    string Elsewhere(Item m, string root)
    {
        string home = Known(Environment.SpecialFolder.UserProfile);
        var places = found.Where(f => !f.Equals(root, StringComparison.OrdinalIgnoreCase)).Select(f => Place(f, m)).ToList();
        places.Add(Path.Combine(Known(Environment.SpecialFolder.MyDocuments), @"ComfyUI\models", m.Folder, m.File));  // the ComfyUI desktop app
        places.Add(Path.Combine(home, @"ComfyUI\models", m.Folder, m.File));
        places.Add(Path.Combine(home, "Downloads", m.File));
        return places.FirstOrDefault(p => { try { return Alike(p, m); } catch (IOException) { return false; } });
    }

    // ---- which files can do which job

    // A model file starts with a list of what's in it. FLUX.2 klein 4B, Qwen3 4B and the FLUX.2 VAE each have a part of a telling size.
    static readonly Dictionary<string, string> Telling = new Dictionary<string, string>
    {
        { "draw", "\"(?:model\\.)?(?:diffusion_model\\.)?(?:txt_in|context_embedder)\\.weight\"\\s*:\\s*\\{[^}]*\"shape\"\\s*:\\s*\\[\\s*3072\\s*,\\s*7680\\s*\\]" },
        { "text", "\"model\\.embed_tokens\\.weight\"\\s*:\\s*\\{[^}]*\"shape\"\\s*:\\s*\\[\\s*\\d+\\s*,\\s*2560\\s*\\]" },
        { "vae", "\"bn\\.running_mean\"\\s*:\\s*\\{[^}]*\"shape\"\\s*:\\s*\\[\\s*128\\s*\\]" },
    };

    static string Contents(string path)
    {
        try
        {
            using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var r = new BinaryReader(f))
            {
                if (f.Length < 10) return "";
                long n = r.ReadInt64();
                return n < 2 || n > 50000000 || n > f.Length - 8 ? "" : Encoding.UTF8.GetString(r.ReadBytes((int)n));
            }
        }
        catch (IOException) { return ""; }
        catch (UnauthorizedAccessException) { return ""; }
    }

    static bool Fits(string role, string path)
    {
        var inside = Contents(path);
        return role == "sharpen" ? inside.StartsWith("{") : Regex.IsMatch(inside, Telling[role]);
    }

    static List<string> FilesFor(Role r, string root)
    {
        var top = Path.Combine(root, @"ComfyUI\models", r.Folder);
        try { return Directory.GetFiles(top, "*.safetensors", SearchOption.AllDirectories).Where(f => Fits(r.Id, f)).Select(f => f.Substring(top.Length + 1)).OrderBy(f => f).ToList(); }
        catch (IOException) { return new List<string>(); }
        catch (UnauthorizedAccessException) { return new List<string>(); }
    }

    // ---- the newest versions

    async Task<string> Ask(string url, CancellationToken token)
    {
        using (var reply = await net.GetAsync(url, token)) { reply.EnsureSuccessStatusCode(); return await reply.Content.ReadAsStringAsync(); }
    }

    static object Json(string words) { return new JavaScriptSerializer { MaxJsonLength = 20000000 }.DeserializeObject(words); }

    // Looks up the latest version of everything. Anything that can't be looked up stays at the tested version.
    async Task LookUp()
    {
        using (var limit = new CancellationTokenSource(8000))
        {
            var jobs = models.GroupBy(m => m.Repo).Select(g => Models(g.Key, g.ToList(), limit.Token)).ToList();
            jobs.Add(Comfy(limit.Token));
            latest = (await Task.WhenAll(jobs)).All(ok => ok);
        }
    }

    static bool IsSha(string s) { return Regex.IsMatch(s, "^[0-9a-f]{64}$"); }

    async Task<bool> Models(string repo, List<Item> items, CancellationToken token)
    {
        try
        {
            var commit = Config.Text((Map)Json(await Ask("https://huggingface.co/api/models/" + repo + "/revision/main", token)), "sha");
            if (!Regex.IsMatch(commit, "^[0-9a-f]{40}$")) return false;
            var files = ((object[])Json(await Ask("https://huggingface.co/api/models/" + repo + "/tree/" + commit + "?recursive=true", token))).OfType<Map>().ToList();
            bool all = true;
            foreach (var m in items)
            {
                var f = files.FirstOrDefault(x => Config.Text(x, "path") == m.RepoPath);
                var sum = f == null ? "" : Config.Text(Sub(f, "lfs"), "oid");
                if (!IsSha(sum)) { all = false; continue; }  // it was moved or renamed
                m.Size = Convert.ToInt64(f["size"]); m.Sha = sum; m.LookedUp = true;
                m.Url = "https://huggingface.co/" + repo + "/resolve/" + commit + "/" + m.RepoPath;
            }
            return all;
        }
        catch (Exception ex) { if (NoAnswer(ex)) return false; throw; }
    }

    async Task<bool> Comfy(CancellationToken token)
    {
        try
        {
            var d = (Map)Json(await Ask("https://api.github.com/repos/" + comfyItem.Repo + "/releases/latest", token));
            var tag = Config.Text(d, "tag_name");
            var f = ((object[])d["assets"]).OfType<Map>().FirstOrDefault(x => Config.Text(x, "name") == comfyItem.File);
            var sum = f == null ? "" : Config.Text(f, "digest").Replace("sha256:", "");
            if (!Regex.IsMatch(tag, @"^v\d+(\.\d+){1,3}$") || !IsSha(sum)) return false;
            comfyItem.Version = tag.Substring(1); comfyItem.Label = "ComfyUI " + comfyItem.Version + " for NVIDIA";
            comfyItem.Size = Convert.ToInt64(f["size"]); comfyItem.Sha = sum; comfyItem.LookedUp = true;
            comfyItem.Url = "https://github.com/" + comfyItem.Repo + "/releases/download/" + tag + "/" + comfyItem.File;
            return true;
        }
        catch (Exception ex) { if (NoAnswer(ex)) return false; throw; }
    }

    static bool NoAnswer(Exception ex)
    {
        return ex is HttpRequestException || ex is OperationCanceledException || ex is IOException || ex is ArgumentException || ex is InvalidOperationException
            || ex is InvalidCastException || ex is KeyNotFoundException || ex is NullReferenceException || ex is FormatException;
    }

    static bool Newer(string a, string b)
    {
        Version x, y;
        return System.Version.TryParse(a, out x) && System.Version.TryParse(b, out y) && x > y;
    }

    // Checksums of the model files here, so each has to be worked out only once.
    static readonly string Record = Path.Combine(Config.MakerDir, "model-record.json");

    static string Stamp(string path) { var f = new FileInfo(path); return f.Length + " " + f.LastWriteTimeUtc.Ticks; }

    static void Remember(string path, string sum)
    {
        var all = Config.Read(Record);
        foreach (var gone in all.Keys.Where(k => !File.Exists(k)).ToList()) all.Remove(gone);
        all[path] = new Map { { "stamp", Stamp(path) }, { "sha256", sum } };
        File.WriteAllText(Record, new JavaScriptSerializer().Serialize(all), new UTF8Encoding(false));
    }

    static string SumOf(string path)
    {
        var known = Sub(Config.Read(Record), path);
        if (Config.Text(known, "stamp") == Stamp(path)) return Config.Text(known, "sha256");
        var sum = Hash(path, CancellationToken.None);
        Remember(path, sum);
        return sum;
    }

    static string Hash(string path, CancellationToken token)
    {
        using (var sha = new SHA256Cng())
        using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
        {
            var chunk = new byte[1 << 22]; int n;
            while ((n = f.Read(chunk, 0, chunk.Length)) > 0) { token.ThrowIfCancellationRequested(); sha.TransformBlock(chunk, 0, n, null, 0); }
            sha.TransformFinalBlock(chunk, 0, 0);
            return BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
        }
    }

    // "same" as the published file, an "old" version of it, or some "other" copy, which may be just as good.
    static string Age(Item m, string path)
    {
        try
        {
            if (!m.LookedUp) return "same";  // offline, so nothing can be said to be out of date
            long size = new FileInfo(path).Length;
            bool recorded = Config.Text(Sub(Config.Read(Record), path), "stamp") == Stamp(path);
            if (!recorded && size == m.Size && m.Sha == m.TestedSha) return "same";  // nothing newer has come out, so there's no need to read it all
            if (!recorded && size != m.Size && size != m.TestedSize) return "other";
            var sum = SumOf(path);
            return sum == m.Sha ? "same" : recorded || sum == m.TestedSha ? "old" : "other";
        }
        catch (IOException) { return "same"; }
        catch (UnauthorizedAccessException) { return "same"; }
    }

    bool CanUpdate(string root) { return comfyItem.LookedUp && HasHistory(root) && Newer(comfyItem.Version, Version(root)); }

    static bool HasHistory(string root) { return Directory.Exists(Path.Combine(root, @"ComfyUI\.git")); }

    // What could be updated in a ComfyUI folder: id and newest version. Only files in use count, unless all are asked for.
    Dictionary<string, string> Updates(string root, bool all)
    {
        var news = new Dictionary<string, string>();
        if (CanUpdate(root)) news["comfyui"] = comfyItem.Version;
        var used = roles.Select(r => r.Folder + "/" + Picked(r)).ToList();
        foreach (var m in models)
            if ((all || used.Contains(m.Folder + "/" + m.File, StringComparer.OrdinalIgnoreCase)) && File.Exists(Place(root, m)) && Age(m, Place(root, m)) == "old") news[m.Id] = m.Sha;
        return news;
    }

    // Asked once after opening. Leaves out anything already turned down.
    public Task<int> CountUpdates()
    {
        return Task.Run(async () =>
        {
            var config = Config.Load();
            if (config.ContainsKey("check_updates") && Equals(config["check_updates"], false)) return 0;
            await LookUp();
            var no = Sub(config, "skipped");
            return Updates(Config.ComfyRoot, false).Count(u => Config.Text(no, u.Key) != u.Value);
        });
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
                { "newer", !isNew && CanUpdate(root) },
                { "roles", roles.ToDictionary(r => r.Id, r => (object)Options(r, root)) },
            });
        }
        return new Map
        {
            { "kind", "report" }, { "pc", Computer() }, { "tuning", Config.Read(Path.Combine(Config.MakerDir, "tuning.json")) }, { "places", places },
            { "chosen", Config.Text(config, "comfyui_folder") }, { "newIn", newIn }, { "latest", latest }, { "check", !(config.ContainsKey("check_updates") && Equals(config["check_updates"], false)) },
            { "comfyui", new Map { { "size", comfyItem.Size }, { "unpacked", comfyItem.Unpacked }, { "version", comfyItem.Version }, { "tested", Tested() } } },
            { "roles", roles.Select(r => new Map { { "id", r.Id }, { "label", r.Label }, { "about", r.About }, { "folder", r.Folder }, { "optional", r.Optional } }).ToList() },
            { "picks", Sub(config, "models") }, { "skipped", Sub(config, "skipped") },
            { "claude", FindClaude(config) }, { "codex", FindCodex(config) }, { "improve", Config.Text(config, "improve_with") }, { "tier", Config.Text(config, "tuned_for") },
            { "again", config.ContainsKey("setup_done") },
        };
    }

    string Tested() { return Config.Text((Map)Config.Read(Path.Combine(Config.AppDir, "downloads.json"))["comfyui"], "version"); }

    // Every file that could do a job: the usual ones, others already in the folder, and one picked from elsewhere.
    List<Map> Options(Role r, string root)
    {
        var list = new List<Map>();
        foreach (var m in models.Where(m => m.Role == r.Id))
        {
            var at = Place(root, m); bool there = File.Exists(at);
            list.Add(new Map { { "file", m.File }, { "id", m.Id }, { "label", m.Label }, { "here", there }, { "age", there ? Age(m, at) : "" }, { "newest", m.Sha }, { "from", there ? null : Elsewhere(m, root) },
                { "size", m.Size }, { "part", Part(at) }, { "site", new Uri(m.Url).Host }, { "licence", m.Licence } });
        }
        foreach (var f in FilesFor(r, root).Where(f => list.All(o => !f.Equals((string)o["file"], StringComparison.OrdinalIgnoreCase))))
            list.Add(new Map { { "file", f }, { "label", f }, { "here", true } });
        string mine;
        if (own.TryGetValue(r.Id, out mine) && list.All(o => !Path.GetFileName(mine).Equals((string)o["file"], StringComparison.OrdinalIgnoreCase)))
            list.Add(new Map { { "file", Path.GetFileName(mine) }, { "label", Path.GetFileName(mine) }, { "here", false }, { "from", mine }, { "size", new FileInfo(mine).Length } });
        return list;
    }

    // A model file picked by hand. It's added to ComfyUI's folder when setup finishes.
    public Task Take(string role, string file)
    {
        return Task.Run(() =>
        {
            var r = roles.First(x => x.Id == role);
            if (!Fits(role, file)) throw new SetupProblem(Path.GetFileName(file) + " can't be used as the " + r.Label.ToLowerInvariant() + ". " + (role == "sharpen" ? "It isn't a .safetensors model." : r.About.Substring(r.About.IndexOf(". ") + 2)));
            own[role] = file;
            var news = Report(); news["took"] = new Map { { "role", role }, { "file", Path.GetFileName(file) } }; tell(news);
        });
    }

    static long Part(string final) { var f = new FileInfo(final + ".part"); return f.Exists ? f.Length : 0; }

    // ---- what the page asks for

    public Task Scan() { return Task.Run(async () => { var ask = LookUp(); Find(); await ask; tell(Report()); }); }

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

    public void Begin(string root, Map picks, List<string> updates, string improve, string tier, bool check)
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
                bool fresh = !IsComfy(root);
                var get = new List<Item>(); var link = new List<KeyValuePair<string, string>>(); var use = new Map();
                foreach (var r in roles)
                {
                    var file = Config.Text(picks, r.Id);
                    if (file == "" && r.Optional) { use[r.Id] = ""; continue; }
                    var o = Options(r, root).FirstOrDefault(x => file.Equals((string)x["file"], StringComparison.OrdinalIgnoreCase));
                    if (o == null) throw new SetupProblem("The " + r.Label.ToLowerInvariant() + " you picked isn't there any more. Press Look again.");
                    use[r.Id] = o["file"];
                    var item = o.ContainsKey("id") ? models.First(m => m.Id == (string)o["id"]) : null;
                    if (Equals(o["here"], true)) { if (item != null && updates.Contains(item.Id)) get.Add(item); }
                    else if (o["from"] != null) link.Add(new KeyValuePair<string, string>((string)o["from"], Path.Combine(root, @"ComfyUI\models", r.Folder, (string)o["file"])));
                    else get.Add(item);
                }
                double need = get.Sum(m => (double)(m.Size - Part(Place(root, m))));
                need += link.Where(l => Path.GetPathRoot(l.Key).ToUpperInvariant() != Path.GetPathRoot(root).ToUpperInvariant()).Sum(l => (double)new FileInfo(l.Key).Length);
                if (fresh) need += comfyItem.Size - Part(Path.Combine(newIn, comfyItem.File)) + comfyItem.Unpacked;
                if (need + 1e9 > Free(root)) throw new SetupProblem("There isn't enough room on " + Path.GetPathRoot(root) + ". It needs about " + Math.Ceiling(need / 1e9 + 1) + " GB free.");
                if (fresh) await NewComfy(root, token);
                else if (updates.Contains("comfyui")) UpdateComfy(root, token);
                foreach (var l in link) await Bring(l.Key, l.Value, token);
                foreach (var m in get) await Fetch(m, Place(root, m), token);
                Finish(root, use, improve, tier, check);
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

    void Finish(string root, Map use, string improve, string tier, bool check)
    {
        var config = Config.Load();
        config["comfyui_folder"] = root;
        config["models"] = use;
        config["improve_with"] = improve == "claude" || improve == "codex" ? improve : "local";
        config["tuned_for"] = Regex.IsMatch(tier ?? "", @"^\w{1,8}$") ? tier : "auto";
        if (Config.Text(config, "claude_path") == "" && FindClaude(config) != null) config["claude_path"] = FindClaude(config);
        if (Config.Text(config, "codex_path") == "" && FindCodex(config) != null) config["codex_path"] = FindCodex(config);
        if (check) config.Remove("check_updates"); else config["check_updates"] = false;
        config["skipped"] = Updates(root, true).ToDictionary(u => u.Key, u => (object)u.Value);  // whatever is still out of date was turned down
        config["setup_done"] = true;
        Config.Save(config);
    }

    void UpdateComfy(string root, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string wrong = null;
        using (var p = new Process { StartInfo = new ProcessStartInfo(Path.Combine(root, @"python_embeded\python.exe"), "-s -B \"" + Path.Combine(Config.AppDir, "update_comfy.py") + "\" \"" + root + "\" v" + comfyItem.Version)
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8 } })
        {
            p.StartInfo.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
            p.Start();
            adopt(p);
            string line; int steps = 0;
            // Only the download can be stopped partway. After that, Stop takes effect once ComfyUI is in one piece again.
            using (token.Register(() => { if (!Changing) try { p.Kill(); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { } }))
            while ((line = p.StandardOutput.ReadLine()) != null)
            {
                if (line.StartsWith("say:")) { Changing = ++steps > 1; Say("doing", line.Substring(4)); }
                if (line.StartsWith("wrong:")) wrong = line.Substring(6);
            }
            p.WaitForExit();
            Changing = false;
            token.ThrowIfCancellationRequested();
            if (p.ExitCode != 0) throw new SetupProblem((wrong ?? "ComfyUI couldn't be updated.") + " Untick its update to carry on without it.");
        }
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

    async Task Bring(string from, string to, CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to));
        Say("doing", "Adding " + Path.GetFileName(to) + " from " + Path.GetDirectoryName(from));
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
        var sum = Hash(part, token);
        if (sum != m.Sha) { File.Delete(part); throw new SetupProblem(m.File + " didn't match its published checksum, so it was deleted. Try again."); }
        if (File.Exists(final)) File.Delete(final);  // the old version goes only once the new one has passed its check
        File.Move(part, final);
        if (m != comfyItem) Remember(final, sum);
    }

    void Progress(Item m, long have, double speed)
    {
        tell(new Map { { "kind", "progress" }, { "id", m.Id }, { "label", m.Label }, { "have", have }, { "size", m.Size }, { "speed", speed } });
    }

    [DllImport("kernel32.dll")] static extern bool GetPhysicallyInstalledSystemMemory(out long kb);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool CreateHardLink(string to, string from, IntPtr nothing);
}
