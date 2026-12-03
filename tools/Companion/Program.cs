// Fortnite Treasure Hunters Companion
// Reads your Fortnite replays on this PC (chest counts with ChestCounter's analyzer, your route with the
// path reader), keeps a history, and serves the Companion page at http://localhost:47123 with everything loaded.
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FortniteReplayReader;
using FortniteReplayReader.Models;
using FortniteReplayReader.Models.NetFieldExports;
using FortniteReplayReader.Models.NetFieldExports.Weapons;
using FortniteReplayReader.Models.NetFieldExports.Vehicles;
using Unreal.Core.Contracts;
using Unreal.Core.Models;
using Unreal.Core.Models.Enums;

const int CacheVersion = 24; // 24: treasure grant details in debug; 23: 23: sprite gizmos you used; 22: 22: health from unnamed health set blocks; 21: rift vs launch pad; 20: health from FortHealthSet; 19: rifts; 18: health from your player state; 17: damage, heals, fights, llamas/supply drops, reboot cards; 16: reboots; 15: emotes, overdrive grenades; 14: ziplines and shockwaves
// 4: downs, keys, kill feed timing
const int FirstPort = 47123;

var demos = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FortniteGame", "Saved", "Demos");
var home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TreasureHuntersCompanion");
var cacheDir = Path.Combine(home, "cache");
Directory.CreateDirectory(cacheDir);
for (var i = 0; i < args.Length; i++)
    if (args[i] == "--demos" && i + 1 < args.Length) demos = args[++i];
var logPath = Path.Combine(home, "log.txt");
try { File.WriteAllText(logPath, $"Treasure Hunters Companion started {DateTime.Now}\r\n"); } catch { }
AppDomain.CurrentDomain.UnhandledException += (_, e) => { Log($"Crash: {e.ExceptionObject}"); Ui.Message($"Something went wrong and the Companion has to close.\n\n{(e.ExceptionObject as Exception)?.Message}"); };

// ---------- web page files (embedded in the exe) ----------
var asm = Assembly.GetExecutingAssembly();
var site = asm.GetManifestResourceNames().Where(n => n.StartsWith("site/") || n.StartsWith("site\\"))
    .ToDictionary(n => n.Substring(5).Replace('\\', '/'), n => n, StringComparer.OrdinalIgnoreCase);

// ---------- updates: tidy up after one, and give the old copy a moment to close ----------
Updater.CleanUp();
if (args.Contains("--after-update")) for (var w = 0; w < 40 && await IsCompanion(FirstPort); w++) await Task.Delay(250);

// ---------- start the local server (or hand over to an instance that's already running) ----------
HttpListener? listener = null;
var port = FirstPort;
for (; port < FirstPort + 10; port++)
{
    if (await IsCompanion(port)) { try { using var h = new HttpClient(); await h.GetStringAsync($"http://localhost:{port}/api/focus"); } catch { } return; }
    try { var l = new HttpListener(); l.Prefixes.Add($"http://localhost:{port}/"); l.Start(); listener = l; break; }
    catch { }
}
if (listener == null) { Ui.Message("Couldn't start the Companion: ports 47123-47132 are all busy."); return; }

// ---------- state ----------
var gate = new object();
var entries = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase); // replay file -> cached result
long stamp = 1;
bool busy = false; int todo = 0, done = 0; string? current = null;
string? folderProblem = null;

foreach (var f in Directory.GetFiles(cacheDir, "*.json"))
{
    try
    {
        if (JsonNode.Parse(File.ReadAllText(f)) is JsonObject o && o["file"]?.GetValue<string>() is string name)
        {
            // saved by an older version: still shown right away, and re-read in the background (newest first)
            // so the new features fill in; if Fortnite already deleted the replay, what we have is kept as is
            entries[name] = o;
        }
    }
    catch { }
}

// Names of the golden chest prizes (ChestCounter's treasures.json if you have it)
try
{
    var tj = Path.Combine(ChestCounter.Store.DefaultFolder(), "treasures.json");
    var names = File.Exists(tj) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(tj)) : null;
    foreach (var kv in names ?? ChestCounter.Store.DefaultPrizeNames) ChestCounter.TreasureNames.PrizeNames[kv.Key] = kv.Value;
}
catch { }
// the golden chest prize ids, as named in game (these win over older guesses in treasures.json)
foreach (var (n, name) in new (int, string)[] {
    (1, "Solid Gold Rugahand"), (2, "Solid Gold Gauntlets"), (3, "No Trespassing"), (4, "Plunder in Paradise"), (5, "Gold Mercedes-AMG G 63 Decal"),
    (14, "Solid Gold Lil Uzi Vert"), (15, "Diamond and Gold"), (16, "London"), (17, "So Kawaii"), (18, "Gold Cadillac CT5-V Decal"),
    (19, "Solid Gold Miku"), (20, "Miku's Takarabako"), (21, "PPPP"), (22, "May Fortune Find You"), (23, "Gold Corvette"),
    (24, "Solid Gold Kasane Teto"), (25, "Solid Gold High Tide and Wavecutter"), (26, "Wellerman"), (27, "Oscar's Wraps"), (28, "Gold Lamborghini Urus SE Decal"),
    (29, "Solid Gold Captain X"), (30, "Solid Gold Roasted Meat"), (31, "I Follow Rivers (The Magician Remix)"), (32, "Jones and the Straw Hats"), (33, "Gold Mercedes-AMG G 63 Decal II") })
    ChestCounter.TreasureNames.PrizeNames[$"DelilahPrize:dpid_item{n}"] = name;

// Older history from the ChestCounter app (replays Fortnite already deleted), so nothing is lost
var oldHistory = new List<JsonObject>();
try
{
    var dj = Path.Combine(ChestCounter.Store.DefaultFolder(), "data.json");
    if (File.Exists(dj) && JsonNode.Parse(File.ReadAllText(dj))?["Matches"] is JsonArray arr)
        foreach (var m in arr) if (m is JsonObject mo) oldHistory.Add((JsonObject)mo.DeepClone());
    if (oldHistory.Count > 0) Log($"Found {oldHistory.Count} older matches from ChestCounter, they're included in your totals.");
}
catch { }

Log($"Page: http://localhost:{port}");
Log($"Replays: {demos}");

PathRead.DebugDir = Path.Combine(home, "debug");
try { Directory.CreateDirectory(PathRead.DebugDir); foreach (var old in new DirectoryInfo(PathRead.DebugDir).GetFiles("*.txt").OrderByDescending(x => x.LastWriteTimeUtc).Skip(6)) old.Delete(); } catch { }
Cos.Init(home);
Cos.Changed = () => { lock (gate) stamp++; };
_ = Task.Run(ServeLoop);
Ui.Start(port, home);

// ---------- watch the replay folder ----------
while (true)
{
    try { Scan(); } catch (Exception e) { Log($"  Scan problem: {e.Message}"); }
    Thread.Sleep(10_000);
}

void Scan()
{
    if (!Directory.Exists(demos))
    {
        lock (gate)
        {
            if (folderProblem == null) Log("  No replay folder yet. In Fortnite turn on Settings > Game > Replays > Record replays, then play a match.");
            folderProblem = "no replays folder"; stamp++;
        }
        return;
    }
    folderProblem = null;
    var cutoff = DateTime.UtcNow.AddSeconds(-45); // a replay still being written (match in progress) waits
    var files = new DirectoryInfo(demos).GetFiles("*.replay")
        .Where(f => f.LastWriteTimeUtc < cutoff)
        .Where(f => { lock (gate) return !entries.TryGetValue(f.Name, out var e) || (int?)e["v"] != CacheVersion || (long?)e["size"] != f.Length || (long?)e["mtime"] != f.LastWriteTimeUtc.Ticks; })
        .OrderByDescending(f => f.LastWriteTimeUtc).ToList();
    if (files.Count == 0) return;

    lock (gate) { busy = true; todo = files.Count; done = 0; stamp++; }
    Log($"Reading {files.Count} replay(s)...");
    foreach (var f in files)
    {
        lock (gate) { current = f.Name; stamp++; }
        Ui.Status($"Reading replays {done + 1}/{files.Count}");
        var sw = Stopwatch.StartNew();
        var entry = ReadReplay(f);
        try { File.WriteAllText(Path.Combine(cacheDir, Safe(f.Name) + ".json"), entry.ToJsonString()); } catch { }
        lock (gate) { entries[f.Name] = entry; done++; stamp++; }
        var cc = entry["chests"];
        Log(entry["error"] is JsonNode err
            ? $"    {f.Name}: couldn't read ({err})"
            : $"    {f.Name}: {(int?)cc?["ChestsOpened"] ?? 0} chests, {((entry["path"]?["path"] as JsonArray)?.Count ?? 0)} path points, {PathRead.StormNote}, {PathRead.KeyNote}, {PathRead.MoveNote}, {PathRead.ExtraNote}, {PathRead.CosNote} ({sw.Elapsed.TotalSeconds:0}s)");
    }
    lock (gate) { busy = false; current = null; stamp++; }
    WriteExports();
    Log("Up to date.");
    Ui.Status("");
}

JsonObject ReadReplay(FileInfo f)
{
    var entry = new JsonObject { ["v"] = CacheVersion, ["file"] = f.Name, ["size"] = f.Length, ["mtime"] = f.LastWriteTimeUtc.Ticks };
    byte[] bytes;
    try
    {
        using var fs = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        bytes = new byte[fs.Length]; fs.ReadExactly(bytes);
    }
    catch (Exception e) { entry["error"] = e.Message; return entry; }

    // 1) chests, treasures, placement... (ChestCounter's analyzer)
    ChestCounter.MatchRecord? rec = null;
    try
    {
        using var ms = new MemoryStream(bytes, false);
        var an = new ChestCounter.ReplayAnalyzer();
        rec = an.Analyze(ms, f.Name, "");
        // what the replay says when a treasure is handed out (to tell a Pirate Shop Access token from a gizmo)
        if (PathRead.DebugDir != null && an.GrantDetails.Count > 0)
            try
            {
                var tl = new List<string> { "treasures found: " + string.Join("; ", (rec.TreasureFinds ?? new()).Select(t => $"{t.ObtainedAtSeconds:0.0}s {t.Item} ({t.RawItem})")) };
                tl.AddRange(an.GrantDetails);
                File.WriteAllLines(Path.Combine(PathRead.DebugDir, Path.GetFileNameWithoutExtension(f.Name) + ".grants.txt"), tl);
            }
            catch { }
        rec.IsBattleRoyale = ChestCounter.Profiles.IsBattleRoyalePlaylist(rec.Playlist) && ChestCounter.Profiles.IsSupportedVersion(rec);
        entry["chests"] = JsonSerializer.SerializeToNode(rec);
    }
    catch (Exception e) { entry["chestError"] = Short(e); }

    // 2) your route for the map
    try
    {
        using var ms = new MemoryStream(bytes, false);
        entry["path"] = PathRead.ReadOne(ms, f, rec);
    }
    catch (Exception e) { entry["pathError"] = Short(e); }

    if (entry["chests"] == null && entry["path"] == null) entry["error"] = entry["chestError"]?.ToString() ?? entry["pathError"]?.ToString();
    return entry;
}

(JsonArray chests, JsonObject paths, int total, int errors) Snapshot(int maxPaths)
{
    var chests = new JsonArray(); var matches = new List<JsonObject>(); int errors = 0;
    JsonNode? grid = null;
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    lock (gate)
    {
        foreach (var (name, e) in entries)
        {
            if (e["error"] != null) { errors++; continue; }
            if (e["chests"] is JsonObject c) { chests.Add(c.DeepClone()); seen.Add(name); }
            if (e["path"] is JsonObject p) matches.Add(p);
        }
        foreach (var o in oldHistory)
            if (o["ReplayFile"]?.ToString() is string rf && !seen.Contains(rf)) chests.Add(o.DeepClone());
        var pick = matches.OrderByDescending(p => p["start"]?.GetValue<DateTime>() ?? DateTime.MinValue).Take(maxPaths).ToList();
        var arr = new JsonArray();
        foreach (var p in pick) { grid ??= p["grid"]?.DeepClone(); var pc = (JsonObject)p.DeepClone(); Cos.Fill(pc); arr.Add(pc); }
        var paths = new JsonObject { ["version"] = 2, ["generatedUtc"] = DateTime.UtcNow, ["grid"] = grid, ["matches"] = arr };
        return (chests, paths, chests.Count, errors);
    }
}

void WriteExports()
{
    // copies for importing on your phone (the page's Import buttons read these)
    try
    {
        var (chests, paths, _, _) = Snapshot(60);
        File.WriteAllText(Path.Combine(home, "chests.json"), new JsonObject { ["Matches"] = chests }.ToJsonString());
        File.WriteAllText(Path.Combine(home, "paths.json"), paths.ToJsonString());
    }
    catch { }
}

async Task ServeLoop()
{
    while (true)
    {
        HttpListenerContext ctx;
        try { ctx = await listener!.GetContextAsync(); } catch { continue; }
        _ = Task.Run(() => Handle(ctx));
    }
}

void Handle(HttpListenerContext ctx)
{
    var req = ctx.Request; var res = ctx.Response;
    try
    {
        var path = Uri.UnescapeDataString(req.Url!.AbsolutePath).TrimStart('/');
        if (path == "") path = "index.html";
        res.AddHeader("Cache-Control", "no-store");

        if (path == "api/ping") { Send(res, "thc", "text/plain"); return; }
        if (path.StartsWith("api/cos/"))
        {
            var icon = Cos.IconPath(path[8..]);
            if (File.Exists(icon)) { res.AddHeader("Cache-Control", "max-age=604800"); SendBytes(req, res, File.ReadAllBytes(icon), "image/png"); }
            else { res.StatusCode = 404; res.Close(); }
            return;
        }
        // HD map squares from fortnite.gg, downloaded once and kept in the data folder
        if (path.StartsWith("api/tile/"))
        {
            var parts = path[9..].Replace(".webp", "").Split('/');
            if (parts.Length == 4 && parts.All(x => int.TryParse(x, out _)))
            {
                var bytes = Tiles.Get(home, parts[0], int.Parse(parts[1]), int.Parse(parts[2]), int.Parse(parts[3]));
                if (bytes != null) { res.AddHeader("Cache-Control", "max-age=2592000"); SendBytes(req, res, bytes, "image/webp"); return; }
            }
            res.StatusCode = 404; res.Close(); return;
        }
        if (path.StartsWith("api/tilemax/"))
        {
            Send(res, Tiles.MaxZoom(home, path[12..]).ToString(), "text/plain"); return;
        }
        if (path == "api/focus") { Ui.Focus(); Send(res, "ok", "text/plain"); return; }
        if (path == "api/version") { Send(res, Updater.Check(req.QueryString["force"] == "1").ToJsonString(), "application/json"); return; }
        if (path == "api/update" && req.HttpMethod == "POST")
        {
            var (ok, msg) = Updater.Install(Log);
            Send(res, new JsonObject { ["ok"] = ok, ["message"] = msg }.ToJsonString(), "application/json");
            if (ok) Task.Run(async () => { await Task.Delay(600); Environment.Exit(0); });
            return;
        }
        if (path == "api/data")
        {
            long since = long.TryParse(req.QueryString["since"], out var s) ? s : -1;
            long st; bool b; int td, dn; string? cur, prob;
            lock (gate) { st = stamp; b = busy; td = todo; dn = done; cur = current; prob = folderProblem; }
            var o = new JsonObject { ["stamp"] = st, ["busy"] = b, ["todo"] = td, ["done"] = dn, ["current"] = cur, ["problem"] = prob, ["exports"] = home };
            int want = int.TryParse(req.QueryString["paths"], out var pw) ? Math.Clamp(pw, 10, 100000) : 60; // the page's "Show more" asks for more
            var (chests, paths, total, errors) = Snapshot(want);
            int routes; lock (gate) routes = entries.Values.Count(e => e["error"] == null && e["path"] is JsonObject);
            paths["available"] = routes;
            o["total"] = total; o["errors"] = errors;
            if (since != st) { o["chests"] = chests; o["paths"] = paths; }
            Send(res, o.ToJsonString(), "application/json"); return;
        }
        if (path == "api/font")
        {
            // put your own Burbank .otf/.ttf in the data folder (or next to the exe) and the page uses it automatically
            var font = Directory.GetFiles(home).Concat(Directory.GetFiles(AppContext.BaseDirectory)).FirstOrDefault(x => x.EndsWith(".otf", StringComparison.OrdinalIgnoreCase) || x.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase));
            if (font == null) { res.StatusCode = 404; res.Close(); return; }
            SendBytes(req, res, File.ReadAllBytes(font), font.EndsWith(".otf", StringComparison.OrdinalIgnoreCase) ? "font/otf" : "font/ttf"); return;
        }
        if (site.TryGetValue(path, out var resName))
        {
            using var rs = asm.GetManifestResourceStream(resName)!;
            using var mem = new MemoryStream(); rs.CopyTo(mem);
            SendBytes(req, res, mem.ToArray(), Mime(path)); return;
        }
        res.StatusCode = 404; res.Close();
    }
    catch { try { res.Abort(); } catch { } }
}

static void Send(HttpListenerResponse res, string text, string type)
{
    var b = Encoding.UTF8.GetBytes(text);
    res.ContentType = type + "; charset=utf-8"; res.ContentLength64 = b.Length;
    res.OutputStream.Write(b); res.Close();
}

static void SendBytes(HttpListenerRequest req, HttpListenerResponse res, byte[] data, string type)
{
    res.ContentType = type; res.AddHeader("Accept-Ranges", "bytes");
    long from = 0, to = data.Length - 1;
    var range = req.Headers["Range"];
    if (range != null && range.StartsWith("bytes="))
    {
        var parts = range[6..].Split('-');
        if (long.TryParse(parts[0], out var a)) { from = a; if (parts.Length > 1 && long.TryParse(parts[1], out var z)) to = Math.Min(z, data.Length - 1); }
        else if (parts.Length > 1 && long.TryParse(parts[1], out var tail)) from = Math.Max(0, data.Length - tail);
        if (from > to || from >= data.Length) { res.StatusCode = 416; res.AddHeader("Content-Range", $"bytes */{data.Length}"); res.Close(); return; }
        res.StatusCode = 206; res.AddHeader("Content-Range", $"bytes {from}-{to}/{data.Length}");
    }
    res.ContentLength64 = to - from + 1;
    res.OutputStream.Write(data, (int)from, (int)(to - from + 1));
    res.Close();
}

static string Mime(string p) => Path.GetExtension(p).ToLowerInvariant() switch
{
    ".html" => "text/html; charset=utf-8",
    ".js" => "text/javascript; charset=utf-8",
    ".css" => "text/css; charset=utf-8",
    ".json" => "application/json",
    ".jpg" or ".jpeg" => "image/jpeg",
    ".png" => "image/png",
    ".svg" => "image/svg+xml",
    ".mp4" or ".m4a" => "audio/mp4",
    ".mp3" => "audio/mpeg",
    _ => "application/octet-stream",
};

void Log(string line)
{
    var l = $"{DateTime.Now:HH:mm:ss}  {line.Trim()}";
    lock (logPath) { try { File.AppendAllText(logPath, l + "\r\n"); } catch { } }
}

static string Safe(string name) => string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
static string Short(Exception e) => $"{e.GetType().Name}: {e.Message.Split('\n')[0]}";

static async Task<bool> IsCompanion(int port)
{
    try
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };
        return await http.GetStringAsync($"http://localhost:{port}/api/ping") == "thc";
    }
    catch { return false; }
}

// ======================================================================================
// HD map squares (fortnite.gg tiles: maps/<version>/<zoom>/<x>/<y>.webp, zoom 3 = the normal map)
// ======================================================================================
static class Tiles
{
    static readonly HttpClient Http = MakeClient();
    static readonly Dictionary<string, int> Max = new();
    static readonly HashSet<string> Missing = new();
    static HttpClient MakeClient()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36");
        h.DefaultRequestHeaders.Referrer = new Uri("https://fortnite.gg/map");
        h.DefaultRequestHeaders.Accept.ParseAdd("image/webp,image/*,*/*;q=0.8");
        return h;
    }

    public static byte[]? Get(string home, string ver, int z, int x, int y)
    {
        var file = Path.Combine(home, "tiles", ver, z.ToString(), x.ToString(), y + ".webp");
        if (File.Exists(file)) { try { return File.ReadAllBytes(file); } catch { } }
        var key = $"{ver}/{z}/{x}/{y}";
        lock (Missing) if (Missing.Contains(key)) return null;
        try
        {
            using var r = Http.GetAsync($"https://fortnite.gg/maps/{key}.webp").Result;
            if (!r.IsSuccessStatusCode) { if (r.StatusCode == HttpStatusCode.NotFound) lock (Missing) Missing.Add(key); return null; }
            var bytes = r.Content.ReadAsByteArrayAsync().Result;
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, bytes);
            return bytes;
        }
        catch { return null; }
    }

    // the most detailed zoom fortnite.gg has (checked on a square in the middle of the island)
    public static int MaxZoom(string home, string ver)
    {
        lock (Max) if (Max.TryGetValue(ver, out var m)) return m;
        var best = 3;
        for (var z = 4; z <= 8; z++)
        {
            var c = 4 << (z - 3); // the middle of the island at this zoom
            if (Get(home, ver, z, c, c) == null) break;
            best = z;
        }
        lock (Max) Max[ver] = best;
        return best;
    }
}

// ======================================================================================
// Cosmetic names and pictures (looked up once on fortnite-api.com, then kept in the data folder)
// ======================================================================================
static class Cos
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    static readonly object Gate = new();
    static readonly Dictionary<string, JsonObject> Known = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, DateTime> Tried = new(StringComparer.OrdinalIgnoreCase);
    static string _dir = "", _file = "";
    public static Action? Changed;

    public static void Init(string home)
    {
        _dir = Path.Combine(home, "cosmetics"); Directory.CreateDirectory(_dir); _file = Path.Combine(_dir, "names.json");
        try
        {
            if (File.Exists(_file) && JsonNode.Parse(File.ReadAllText(_file)) is JsonObject o)
                foreach (var kv in o) if (kv.Value is JsonObject v) Known[kv.Key] = (JsonObject)v.DeepClone();
        }
        catch { }
    }

    public static string IconPath(string id) => Path.Combine(_dir, string.Concat(id.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)) + ".png");

    // the friendly name if we know it; otherwise starts a lookup and returns null for now
    public static string? Name(string id)
    {
        lock (Gate)
        {
            if (Known.TryGetValue(id, out var v)) return v["name"]?.ToString();
            if (Tried.TryGetValue(id, out var at) && DateTime.UtcNow - at < TimeSpan.FromMinutes(5)) return null;
            Tried[id] = DateTime.UtcNow;
        }
        _ = Task.Run(() => Fetch(id));
        return null;
    }

    public static void Fill(JsonObject match)
    {
        if (match["loadout"] is JsonObject lo)
            foreach (var kv in lo) if (kv.Value is JsonObject slot && slot["id"]?.ToString() is string id) slot["name"] = Name(id);
        if (match["squad"] is JsonArray sq)
            foreach (var m in sq) if (m?["outfit"] is JsonObject o && o["id"]?.ToString() is string id2) o["name"] = Name(id2);
        // emotes: [t, x, y, id] -> [t, x, y, id, name]
        void Em(JsonNode? list) { if (list is JsonArray l) foreach (var e in l) if (e is JsonArray ea && ea.Count >= 4 && ea[3]?.ToString() is string eid && eid.Length > 0) { while (ea.Count < 5) ea.Add(null); ea[4] = Name(eid); } }
        Em(match["emotes"]);
        if (match["squad"] is JsonArray sq2) foreach (var m in sq2) Em(m?["emotes"]);
    }

    static async Task Fetch(string id)
    {
        var entry = new JsonObject();
        try
        {
            var json = await Http.GetStringAsync($"https://fortnite-api.com/v2/cosmetics/br/{Uri.EscapeDataString(id)}");
            var d = JsonNode.Parse(json)?["data"];
            entry["name"] = d?["name"]?.ToString();
            entry["type"] = d?["type"]?["displayValue"]?.ToString();
            var img = d?["images"]?["smallIcon"]?.ToString() ?? d?["images"]?["icon"]?.ToString();
            if (img != null) await File.WriteAllBytesAsync(IconPath(id), await Http.GetByteArrayAsync(img));
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound) { entry["missing"] = true; } // unknown id: don't ask again
        catch { return; } // offline or the site is down: try again in a few minutes
        lock (Gate)
        {
            Known[id] = entry;
            try { var o = new JsonObject(); foreach (var kv in Known) o[kv.Key] = kv.Value.DeepClone(); File.WriteAllText(_file, o.ToJsonString()); } catch { }
        }
        Changed?.Invoke();
    }
}

// ======================================================================================
// The app window: the Companion page in its own window (Edge WebView2, built into Windows)
// ======================================================================================
// ---------- updates from GitHub releases ----------
static class Updater
{
    const string Repo = "ourfriendlyocto/TreasureHuntersCompanion";
    static JsonObject? _last; static DateTime _at;
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };
    static Updater() { Http.DefaultRequestHeaders.UserAgent.ParseAdd("TreasureHuntersCompanion"); }
    static string Exe => Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "TreasureHuntersCompanion.exe");
    public static Version Current => Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0);
    static Version? Parse(string? tag) => Version.TryParse((tag ?? "").Trim().TrimStart('v', 'V'), out var v) ? v : null;
    static int Cmp(Version a, Version b) => new Version(a.Major, a.Minor, Math.Max(0, a.Build), Math.Max(0, a.Revision)).CompareTo(new Version(b.Major, b.Minor, Math.Max(0, b.Build), Math.Max(0, b.Revision)));

    public static void CleanUp() { try { var old = Exe + ".old"; if (File.Exists(old)) File.Delete(old); } catch { } }

    public static JsonObject Check(bool force)
    {
        lock (Http)
        {
            if (!force && _last != null && DateTime.UtcNow - _at < TimeSpan.FromMinutes(30)) return _last;
            var cur = Current; var dev = cur.Major == 0 && cur.Minor == 0;
            var o = new JsonObject { ["current"] = dev ? "test build" : $"v{cur.Major}.{cur.Minor}.{Math.Max(0, cur.Build)}" + (cur.Revision > 0 ? $".{cur.Revision}" : "") };
            try
            {
                var j = JsonNode.Parse(Http.GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest").GetAwaiter().GetResult())!;
                var tag = j["tag_name"]?.ToString(); var latest = Parse(tag);
                var asset = (j["assets"] as JsonArray)?.FirstOrDefault(a => a?["name"]?.ToString().EndsWith(".exe", StringComparison.OrdinalIgnoreCase) == true);
                o["latest"] = tag; o["url"] = j["html_url"]?.ToString(); o["notes"] = j["body"]?.ToString(); o["published"] = j["published_at"]?.ToString();
                o["download"] = asset?["browser_download_url"]?.ToString(); o["size"] = asset?["size"]?.DeepClone();
                o["update"] = latest != null && asset != null && (dev || Cmp(latest, cur) > 0);
            }
            catch (Exception e) { o["error"] = "Couldn't reach GitHub: " + e.Message; o["update"] = false; }
            _last = o; _at = DateTime.UtcNow; return o;
        }
    }

    // download the new exe, swap it in (a running exe can be renamed but not overwritten), start it, then this copy closes
    public static (bool, string) Install(Action<string> log)
    {
        var info = Check(true);
        if (info["update"]?.GetValue<bool>() != true || info["download"]?.ToString() is not string url) return (false, info["error"]?.ToString() ?? "You already have the newest version.");
        var exe = Exe; var tmp = exe + ".new"; var old = exe + ".old";
        try
        {
            log($"Downloading {info["latest"]}...");
            using (var src = Http.GetStreamAsync(url).GetAwaiter().GetResult())
            using (var dst = File.Create(tmp)) src.CopyTo(dst);
            if (new FileInfo(tmp).Length < 1_000_000) throw new Exception("the download looks incomplete");
            if (File.Exists(old)) File.Delete(old);
            File.Move(exe, old);
            try { File.Move(tmp, exe); } catch { File.Move(old, exe); throw; }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, "--after-update") { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(exe)! });
            log($"Updated to {info["latest"]}, restarting.");
            return (true, $"Updated to {info["latest"]}. Restarting...");
        }
        catch (Exception e) { try { File.Delete(tmp); } catch { } log($"Update failed: {e.Message}"); return (false, "Update failed: " + e.Message); }
    }
}

static class Ui
{
    static System.Windows.Forms.Form? _form;
    const string Title = "Treasure Hunters Companion";

    public static void Start(int port, string home)
    {
        var t = new Thread(() =>
        {
            System.Windows.Forms.Application.EnableVisualStyles();
            System.Windows.Forms.Application.SetHighDpiMode(System.Windows.Forms.HighDpiMode.PerMonitorV2);
            var bg = System.Drawing.Color.FromArgb(11, 22, 64);
            var area = System.Windows.Forms.Screen.PrimaryScreen?.WorkingArea ?? new System.Drawing.Rectangle(0, 0, 1280, 960);
            var form = new System.Windows.Forms.Form
            {
                Text = Title, BackColor = bg,
                Width = Math.Min(1180, area.Width), Height = Math.Min(940, area.Height),
                StartPosition = System.Windows.Forms.FormStartPosition.CenterScreen,
                MinimumSize = new System.Drawing.Size(420, 500),
            };
            try { form.Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!); } catch { }
            var web = new Microsoft.Web.WebView2.WinForms.WebView2 { Dock = System.Windows.Forms.DockStyle.Fill, DefaultBackgroundColor = bg };
            form.Controls.Add(web);
            form.Load += async (_, _) =>
            {
                try
                {
                    var env = await Microsoft.Web.WebView2.Core.CoreWebView2Environment.CreateAsync(null, Path.Combine(home, "webview"));
                    await web.EnsureCoreWebView2Async(env);
                    web.CoreWebView2.Settings.AreDevToolsEnabled = false;
                    web.CoreWebView2.Settings.IsStatusBarEnabled = false;
                    // links to other sites open in the normal browser
                    web.CoreWebView2.NewWindowRequested += (_, e) => { e.Handled = true; OpenUrl(e.Uri); };
                    // the map's ⛶ Full screen button: make the window itself fill the screen, Esc goes back
                    System.Windows.Forms.FormWindowState prevState = System.Windows.Forms.FormWindowState.Normal; System.Windows.Forms.FormBorderStyle prevBorder = System.Windows.Forms.FormBorderStyle.Sizable;
                    web.CoreWebView2.ContainsFullScreenElementChanged += (_, _) =>
                    {
                        if (web.CoreWebView2.ContainsFullScreenElement)
                        {
                            prevState = form.WindowState; prevBorder = form.FormBorderStyle;
                            form.FormBorderStyle = System.Windows.Forms.FormBorderStyle.None;
                            if (form.WindowState == System.Windows.Forms.FormWindowState.Maximized) form.WindowState = System.Windows.Forms.FormWindowState.Normal; // re-maximize so the taskbar gets covered too
                            form.WindowState = System.Windows.Forms.FormWindowState.Maximized;
                        }
                        else { form.FormBorderStyle = prevBorder; form.WindowState = System.Windows.Forms.FormWindowState.Normal; form.WindowState = prevState; }
                    };
                    web.CoreWebView2.NavigationStarting += (_, e) =>
                    {
                        if (!e.Uri.StartsWith($"http://localhost:{port}/", StringComparison.OrdinalIgnoreCase) && !e.Uri.StartsWith("blob:") && !e.Uri.StartsWith("data:"))
                        { e.Cancel = true; OpenUrl(e.Uri); }
                    };
                    web.Source = new Uri($"http://localhost:{port}/");
                }
                catch (Exception ex)
                {
                    Message("The Companion needs Microsoft Edge WebView2, which comes with Windows 10 and 11 but seems to be missing here.\n\n" +
                            "Click OK to open the download page (get the \"Evergreen Bootstrapper\"), install it, then start the Companion again.\n\n" + ex.Message);
                    OpenUrl("https://developer.microsoft.com/microsoft-edge/webview2/");
                    Environment.Exit(1);
                }
            };
            form.FormClosed += (_, _) => Environment.Exit(0);
            _form = form;
            System.Windows.Forms.Application.Run(form);
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
    }

    static void OnUi(Action a) { try { var f = _form; if (f != null && f.IsHandleCreated) f.BeginInvoke(a); } catch { } }

    // progress in the title bar while replays are being read
    public static void Status(string s) => OnUi(() => { if (_form != null) _form.Text = s.Length == 0 ? Title : $"{Title}  ·  {s}"; });

    // a second launch brings this window to the front
    public static void Focus() => OnUi(() =>
    {
        if (_form == null) return;
        if (_form.WindowState == System.Windows.Forms.FormWindowState.Minimized) _form.WindowState = System.Windows.Forms.FormWindowState.Normal;
        _form.Activate(); _form.TopMost = true; _form.TopMost = false;
    });

    public static void Message(string text) =>
        System.Windows.Forms.MessageBox.Show(text, Title, System.Windows.Forms.MessageBoxButtons.OK, System.Windows.Forms.MessageBoxIcon.Warning);

    static void OpenUrl(string url) { try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { } }
}

// ======================================================================================
// Route reader: where you went during the match (from ReplayPaths)
// ======================================================================================
static class PathRead
{
    public static string StormNote = "", KeyNote = "", CosNote = "", MoveNote = "", ExtraNote = "";
    public static string? DebugDir; public static int DebugWritten;   // debug dumps for the newest few replays

    // "/Game/.../Character_Foo.Character_Foo" -> "Character_Foo"
    public static string? CosId(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw == "None") return null;
        var id = raw[(raw.LastIndexOf('/') + 1)..];
        var dot = id.LastIndexOf('.'); if (dot >= 0) id = id[(dot + 1)..];
        id = id.Trim('\'', '"');
        return id.Length > 0 ? id : null;
    }

    // vault / locked-door key items (not the treasure hunt's Smuggler Extraction Key)
    static readonly System.Text.RegularExpressions.Regex KeyItem = new(@"Keycard|KeyCard|VaultKey|Key(_|$|\.)");
    public static bool IsKeyName(string name) => KeyItem.IsMatch(name) && !name.Contains("SmugglerExtractionKey") && !name.Contains("Keyboard");
    // shockwave grenades, overdrive grenades (and other launch items with "Shockwave" in the name); not their projectiles
    static readonly System.Text.RegularExpressions.Regex ShockItem = new(@"Shock_?Grenade|Shock_?[Ww]ave|Overdrive", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    public static bool IsShockName(string name) => ShockItem.IsMatch(name);
    static string LastPart(string path) => path[(path.LastIndexOf('/') + 1)..];
    // things you heal with (held in your hands like a weapon)
    static readonly System.Text.RegularExpressions.Regex HealItem = new(@"Bandage|Medkit|MedKit|Med_?Mist|Shield|Slurp|PurpleStuff|ChugJug|Chug_?Jug|ChugSplash|Splash|Flopper|SmallFry|Fish|FlowBerry|Potion|Keg|Heal|Medallion", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    public static bool IsHealName(string name) => HealItem.IsMatch(name) && !name.Contains("Prj") && !ShockItem.IsMatch(name) && !name.Contains("Riot");
    public static string HealLabel(string raw)
    {
        var n = raw.ToLowerInvariant();
        if (n.Contains("teacake")) return "Slapperoni Pizza";
        if (n.Contains("bandage")) return "Bandages";
        if (n.Contains("medmist") || n.Contains("med_mist")) return "Med Mist";
        if (n.Contains("medkit")) return "Med Kit";
        if (n.Contains("chugsplash") || n.Contains("splash")) return "Chug Splash";
        if (n.Contains("chug")) return "Chug Jug";
        if (n.Contains("slurp") || n.Contains("purplestuff")) return "Slurp Juice";
        if (n.Contains("keg")) return "Shield Keg";
        if (n.Contains("smallfry")) return "Small Fry";
        if (n.Contains("flopper") || n.Contains("fish")) return "Flopper";
        if (n.Contains("flowberry")) return "Flowberry";
        if (n.Contains("shieldsmall") || n.Contains("minishield") || n.Contains("small")) return "Small Shield Potion";
        if (n.Contains("shield")) return "Shield Potion";
        var t = raw; foreach (var pre in new[] { "CID_", "WID_", "B_", "Athena_", "Consumable_", "ConsumableSmall_" }) if (t.StartsWith(pre)) t = t[pre.Length..];
        t = System.Text.RegularExpressions.Regex.Replace(t.Replace("_C", "").Replace('_', ' '), "([a-z])([A-Z])", "$1 $2");
        return t.Trim();
    }
    static readonly System.Text.RegularExpressions.Regex LootActor = new(@"SupplyDrop|Llama");
    // Sprite gizmos (they sit in the pickaxe slot): Sprite Locator, Lucky Locator, Portable Extractor, Extraction Accelerator, Golden Fireworks
    static readonly System.Text.RegularExpressions.Regex GizmoItem = new(@"RelicFinder|LuckyLocator|RelicExtractor|PortableExtract|ExtractionAccel|RelicAccel|FlameCeleb|SpriteLocator|Gizmo", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    public static bool IsGizmoName(string name) => GizmoItem.IsMatch(name) && !name.Contains("Prj");
    public static string GizmoLabel(string raw)
    {
        var n = raw.ToLowerInvariant();
        if (n.Contains("luckylocator")) return "Lucky Locator";
        if (n.Contains("relicfinder") || n.Contains("spritelocator")) return "Sprite Locator";
        if (n.Contains("relicextractor") || n.Contains("portableextract")) return "Portable Extractor";
        if (n.Contains("accel")) return "Extraction Accelerator";
        if (n.Contains("flameceleb")) return "Golden Fireworks";
        return "Sprite gizmo";
    }
    public static string? LootKind(string name) => !LootActor.IsMatch(name) || name.Contains("Balloon") || name.Contains("Spawner") || name.Contains("Prj") || name.Contains("Pickup") || name.Contains("Default__") ? null
        : name.Contains("Llama") ? "llama" : "drop";
    // drivable things: cars ("Valet_..."), boats, bikes... but not their spawners or static props
    static bool IsVehicle(string name) => (name.Contains("Vehicle") || name.StartsWith("Valet_")) && name.EndsWith("_C")
        && !name.Contains("Spawner") && !name.Contains("_Static") && !name.Contains("Component") && !name.Contains("Default__");
    const string LlamaPath = "/Game/Athena/SupplyDrops/Llama/AthenaSupplyDrop_Llama.AthenaSupplyDrop_Llama_C";
    const string DropPath = "/Game/Athena/SupplyDrops/AthenaSupplyDrop.AthenaSupplyDrop_C";
    public static JsonObject? ReadOne(Stream stream, FileInfo f, ChestCounter.MatchRecord? rec)
    {
        MoveNote = "moves: not read"; ExtraNote = "";
        PathReader reader;
        FortniteReplay replay;
        var start = stream.Position;
        // while reading routes, also let key items in your hands be read (as a generic weapon)
        var prevAlias = Unreal.Core.NetFieldParser.AliasResolver;
        Unreal.Core.NetFieldParser.AliasResolver = p =>
            prevAlias?.Invoke(p) ?? (LastPart(p) is var lp && (lp.StartsWith("B_") || lp.StartsWith("WID_")) && !lp.Contains("Prj") && (IsKeyName(lp) || IsShockName(lp)) ? GenericWeapon.GroupPath
                : (lp.StartsWith("B_") || lp.StartsWith("WID_")) && (IsHealName(lp) || IsGizmoName(lp)) ? GenericWeapon.GroupPath
                : LootKind(lp) is string lk && lp.EndsWith("_C") ? (lk == "llama" ? LlamaPath : DropPath) is var lpth && lpth != p ? lpth : null
                : IsVehicle(lp) ? GenericVehicle.GroupPath : null);
        var prevFilter = Unreal.Core.RawProbe.Filter; var prevSink = Unreal.Core.RawProbe.Sink;
        PathReader? cur = null;
        Unreal.Core.RawProbe.Filter = p => p.Contains("HealthSet") || p.Contains("KeysAndLocks") || p.Contains("Lock_MapMarked") || p.Contains("Delilah_Vault");
        Unreal.Core.RawProbe.Sink = (ch, group, field, data, bits) => { try { cur?.OnRaw(ch, group, field, data, bits); } catch { } };
        var prevField = Unreal.Core.RawProbe.FieldFilter;
        // the outfit, and any emote-ish property the pawn has (not the plain on/off flags, those are read normally)
        Unreal.Core.RawProbe.FieldFilter = name => name == "CachedLoadoutCharacterUngated" || (name.Contains("Emote") && !name.StartsWith("b"));
        try
        {
            try { reader = cur = new PathReader(ParseMode.Full); replay = reader.ReadReplay(stream); }
            catch { stream.Position = start; reader = cur = new PathReader(ParseMode.Normal); replay = reader.ReadReplay(stream); }
        }
        finally { Unreal.Core.NetFieldParser.AliasResolver = prevAlias; Unreal.Core.RawProbe.Filter = prevFilter; Unreal.Core.RawProbe.Sink = prevSink; Unreal.Core.RawProbe.FieldFilter = prevField; }

        var md = replay.MapData;
        JsonObject? grid = null;
        if (md?.WorldGridStart != null && md.WorldGridEnd != null)
            grid = new JsonObject { ["sx"] = md.WorldGridStart.X, ["sy"] = md.WorldGridStart.Y, ["ex"] = md.WorldGridEnd.X, ["ey"] = md.WorldGridEnd.Y };

        // the recording player: their PlayerState is the recorder id; their pawns point at it
        var recorder = replay.GameData?.RecorderId;
        var owner = replay.PlayerData?.FirstOrDefault(p => p.IsReplayOwner);
        var pawns = recorder is uint r ? reader.PawnState.Where(kv => kv.Value == r).Select(kv => kv.Key).ToHashSet() : new HashSet<uint>();
        if (pawns.Count == 0)
        {
            var best = reader.Samples.OrderByDescending(kv => kv.Value.Count).FirstOrDefault();
            if (best.Value == null) return null;
            pawns.Add(best.Key);
        }
        // some replays don't flag the owner: find them through their player state instead
        if (owner == null)
        {
            var myPs = recorder is uint rec0 ? rec0 : pawns.Select(pw => reader.PawnState.TryGetValue(pw, out var ps0) ? ps0 : 0u).FirstOrDefault(x => x != 0);
            if (reader.PsToPlayer.TryGetValue(myPs, out var myId)) owner = replay.PlayerData?.FirstOrDefault(pd => pd.Id == myId);
        }
        var pts = pawns.SelectMany(p => reader.Samples.TryGetValue(p, out var l) ? l : new List<Sample>()).OrderBy(p => p.T).ToList();
        pts = reader.WithVehicles(pawns, pts);
        if (pts.Count < 5) return null;
        List<(double T, double X, double Y, string Kind)> myMoves;
        (pts, myMoves) = reader.MarkMoves(pawns, pts);
        var myEmotes = reader.Emotes(pawns, pts);
        MoveNote = $"moves: {myMoves.Count(m => m.Kind == "zipline")} zipline, {myMoves.Count(m => m.Kind == "shockwave")} shockwave, {myMoves.Count(m => m.Kind == "launchpad")} launch pad (shockwave items held {reader.ShockHolds.Count}x, blasts {reader.ShockBlasts.Count})";
        if (reader.Debug != null && DebugDir != null && DebugWritten < 3)
        {
            DebugWritten++;
            try
            {
                var firstAir = pts.FirstOrDefault(p => p.Phase is 1 or 2 || p.Z > 20000);
                var head = new List<string>
                {
                    $"replay {f.Name}",
                    $"path starts {pts[0].T:0.0}s; first skydive/glide {firstAir?.T:0.0}s (the map timeline's 0:00 is about here)",
                    $"owner {owner?.PlayerName} id {owner?.Id}; pawns {string.Join(",", pawns)}",
                    $"owner cosmetics: char={owner?.Cosmetics?.Character} back={owner?.Cosmetics?.Backpack} pick={owner?.Cosmetics?.Pickaxe} glider={owner?.Cosmetics?.Glider}",
                    "your position every 5 s:",
                };
                double lastT = -10;
                foreach (var p in pts) if (p.T - lastT >= 5) { head.Add($"{p.T,8:0.0} me {p.X:0},{p.Y:0},{p.Z:0} phase {p.Phase}"); lastT = p.T; }
                head.Add(MoveNote);
                head.Add($"reboots: {reader.Reboots.Count} reboot counter changes, {reader.Vans.Count} reboot vans seen");
                foreach (var rb in reader.Reboots) head.Add($"{rb.T,8:0.0} reboot counter up for actor {rb.Ps}{(reader.PsToPlayer.TryGetValue(rb.Ps, out var rbId) ? " player " + (replay.PlayerData?.FirstOrDefault(pd => pd.Id == rbId)?.PlayerName ?? rbId.ToString()) : "")}");
                foreach (var vn in reader.Vans) head.Add($"reboot van {vn.Key} at {vn.Value.X:0},{vn.Value.Y:0}");
                head.Add($"emotes: {myEmotes.Count} by you, {reader.EmoteStarts.Count} by anyone, {reader.EmoteItems.Count} emote items seen");
                foreach (var mv in myMoves) head.Add($"{mv.T,8:0.0} move {mv.Kind} at {mv.X:0},{mv.Y:0}");
                foreach (var h in reader.ShockHolds) head.Add($"{h.T,8:0.0} shockwave item held by {h.Pawn}{(pawns.Contains(h.Pawn) ? " (you)" : "")}");
                foreach (var bl in reader.ShockBlasts) head.Add($"{bl.T,8:0.0} shockwave blast at {bl.X:0},{bl.Y:0},{bl.Z:0}");
                head.Add("---- everything seen ----");
                File.WriteAllLines(Path.Combine(DebugDir, Path.GetFileNameWithoutExtension(f.Name) + ".txt"), head.Concat(reader.Debug));
            }
            catch { }
        }

        // thin the path: keep a point when you moved 2 m+, the phase changed, or 3 s passed
        var path = new JsonArray();
        Sample? last = null;
        foreach (var p in pts)
        {
            if (last != null && p.Phase == last.Phase && Dist(p, last) < 200 && p.T - last.T < 3) continue;
            path.Add(new JsonArray(Math.Round(p.T, 1), Math.Round(p.X), Math.Round(p.Y), Math.Round(p.Z), p.Phase));
            last = p;
        }

        double TimeOf(FVector loc)
        {
            var hits = reader.Deaths.Where(d => Math.Abs(d.X - loc.X) < 100 && Math.Abs(d.Y - loc.Y) < 100).Select(d => d.T).ToList();
            return hits.Count > 0 ? hits.Min() : pts[^1].T;
        }

        // replay time = server time + off (kill feed and storm use server time)
        var off = 0.0; var hasClock = reader.WorldTimes.Count > 0;
        if (hasClock)
        {
            var offs = reader.WorldTimes.Select(w => w.T - w.W).OrderBy(x => x).ToList();
            off = offs[offs.Count / 2];
        }
        Sample Near(double t) => pts.OrderBy(p => Math.Abs(p.T - t)).First();

        var elims = new JsonArray(); var downs = new JsonArray();
        JsonArray? death = null;
        if (owner?.Id != null)
        {
            foreach (var k in replay.KillFeed)
            {
                if (k.IsRevived) continue;
                var wt = k.ReplicatedWorldTimeSecondsDouble ?? k.ReplicatedWorldTimeSeconds;
                double t = hasClock && wt is double w && w > 0 ? w + off : k.DeathLocation != null ? TimeOf(k.DeathLocation) : -1;
                if (t < 0) continue;
                t = Math.Round(t, 1);
                // where it happened: the victim's spot if the feed has it, otherwise where you were
                var at = k.DeathLocation is { } dl && (dl.X != 0 || dl.Y != 0) ? (dl.X, dl.Y) : (Near(t).X, Near(t).Y);
                var mark = new JsonArray(t, Math.Round(at.Item1), Math.Round(at.Item2));
                if (k.FinisherOrDowner == owner.Id && k.PlayerId != owner.Id)
                    (k.IsDowned ? downs : elims).Add(mark);
                if (k.PlayerId == owner.Id && !k.IsDowned)
                    death = new JsonArray(t, Math.Round(at.Item1), Math.Round(at.Item2));
            }
        }

        // keys: when you used a vault / bunker key.
        // 1) a vault door or lock changes state (after the start of the match) while you had a key -> used it there
        // 2) otherwise: the moment the key left your hands (used up, or put away)
        var keys = new JsonArray();
        var myHolds = reader.KeyHolds.Where(h => pawns.Contains(h.Pawn)).OrderBy(h => h.T).ToList();
        var lockTimes = reader.LockEvents.Where(e => e.T > 40).Select(e => e.T).OrderBy(x => x).ToList();
        var usedLocks = new HashSet<double>();
        // a door/lock change that names you (your character or player) = you opened it, even if the key never showed in your hands
        var meIds = new HashSet<uint>(pawns); if (recorder is uint rid) meIds.Add(rid);
        var mineLocks = reader.LockEvents.Where(e => e.T > 40 && PathReader.RefsIn(e.Data, e.Bits).Overlaps(meIds)).Select(e => e.T).ToList();
        for (var i = 0; i < myHolds.Count; i++)
        {
            var h = myHolds[i];
            var gone = reader.KeyGone.TryGetValue(h.Ch, out var g) ? g : (double?)null;
            var nextHold = i + 1 < myHolds.Count ? myHolds[i + 1].T : double.MaxValue;
            // a door change between picking this key up and the next key (or 10 min), closest to when it left your hands
            var cand = lockTimes.Where(t => t >= h.T - 3 && t < nextHold && t <= h.T + 600 && !usedLocks.Contains(t))
                .OrderBy(t => gone is double gg ? Math.Abs(t - gg) : t - h.T).Select(t => (double?)t).FirstOrDefault();
            double useT; string label;
            if (cand is double ct) { useT = ct; label = "Used a key (door opened)"; usedLocks.Add(ct); }
            else if (gone is double gt) { useT = gt; label = "Key used or put away"; }
            else { useT = h.T; label = "Picked up a key"; }
            var at = Near(useT);
            keys.Add(new JsonArray(Math.Round(useT, 1), Math.Round(at.X), Math.Round(at.Y), label));
        }
        // doors you opened with a key that never showed up in your hands
        foreach (var t0 in mineLocks.OrderBy(x => x))
        {
            if (keys.Any(k => Math.Abs((double)k![0]! - t0) < 15)) continue;
            var at = Near(t0);
            keys.Add(new JsonArray(Math.Round(t0, 1), Math.Round(at.X), Math.Round(at.Y), "Used a key (door opened)"));
        }
        var doorLog = string.Join(", ", reader.LockEvents.Where(e => e.T > 40).Take(25).Select(e =>
            $"{e.Field}@{e.T:0}s{(mineLocks.Contains(e.T) ? "(you)" : "")}[{Near(e.T).X:0},{Near(e.T).Y:0}]"));
        KeyNote = (reader.KeyNames.Count == 0 ? "keys: none seen" :
            $"keys: {keys.Count} held by you; key-ish items in replay: {string.Join(", ", reader.KeyNames.OrderBy(x => x.Value).Take(12).Select(x => $"{x.Key}@{x.Value:0}s"))}")
            + $"; your keys {string.Join(", ", myHolds.Select(h => $"{h.T:0}-{(reader.KeyGone.TryGetValue(h.Ch, out var gg2) ? gg2.ToString("0") : "?")}s"))}; door/lock changes: {(doorLog.Length > 0 ? doorLog : "none")}";

        // chests from the analyzer (same replay clock), placed where you were standing
        // kind: 0 chest, 1 ammo box, 2 other container (food box, cannon, poster...)
        var chests = new JsonArray();
        foreach (var c in rec?.Chests ?? new List<ChestCounter.ChestRecord>())
        {
            var at = pts.OrderBy(p => Math.Abs(p.T - c.TimeSeconds)).First();
            var kind = ChestCounter.ChestKinds.IsChest(c.Kind) ? 0 : c.Kind == ChestCounter.ChestKinds.AmmoBox ? 1 : 2;
            chests.Add(new JsonArray(Math.Round(c.TimeSeconds, 1), Math.Round(at.X), Math.Round(at.Y), c.Destroyed ? 1 : 0, kind));
        }

        // treasures you got (golden chest prizes, pirate tokens...), placed where you were
        var treasures = new JsonArray();
        foreach (var tf in rec?.TreasureFinds ?? new List<ChestCounter.TreasureFind>())
        {
            if (tf.ObtainedAtSeconds is not float ot) continue;
            var at = pts.OrderBy(p => Math.Abs(p.T - ot)).First();
            treasures.Add(new JsonArray(Math.Round(ot, 1), Math.Round(at.X), Math.Round(at.Y), tf.DisplayName, tf.IsPirateToken ? 1 : 0));
        }

        var storm = new JsonArray();
        foreach (var z in (md?.SafeZones ?? new List<SafeZone>()).Where(z => z.NextCenter != null && z.NextRadius > 0)
                     .Select(z => (x: Math.Round(z.NextCenter.X), y: Math.Round(z.NextCenter.Y), r: Math.Round((double)z.NextRadius))).Distinct())
            storm.Add(new JsonArray(z.x, z.y, z.r));

        // storm phases on the replay clock: [start, end, fromX, fromY, fromR, toX, toY, toR]
        // each phase shrinks from where the previous one ended to its "next" circle
        var zones = new JsonArray(); var zl = new List<double[]>();
        (double x, double y, double r)? prevTo = null;
        foreach (var q in reader.Zones.Values.OrderBy(q => q.Finish))
        {
            if (q.NextC is null || q.Finish <= 0) continue;
            (double x, double y, double r)? from = prevTo;
            if (from == null && q.LastC is not null && q.LastR > 0) from = (q.LastC.X, q.LastC.Y, q.LastR);
            if (from == null && q.PrevC is not null && q.PrevR > 0) from = (q.PrevC.X, q.PrevC.Y, q.PrevR);
            (double x, double y, double r) to = (q.NextC.X, q.NextC.Y, Math.Max(0, q.NextR));
            prevTo = to;
            if (from == null) continue;
            var fr = from.Value;
            double zStart = q.Start > 0 && q.Start <= q.Finish ? q.Start : q.Finish;
            zl.Add(new[] { zStart + off, q.Finish + off, fr.x, fr.y, fr.r, to.x, to.y, to.r });
            zones.Add(new JsonArray(Math.Round(zStart + off, 1), Math.Round(q.Finish + off, 1),
                Math.Round(fr.x), Math.Round(fr.y), Math.Round(fr.r), Math.Round(to.x), Math.Round(to.y), Math.Round(to.r)));
        }
        StormNote = $"storm: {zones.Count} phase(s), {reader.Zones.Count} zone update(s), {reader.WorldTimes.Count} clock sample(s)";

        var bus = md?.BattleBusFlightPaths?.FirstOrDefault(b => b.FlightStartLocation != null && b.FlightStartRotation != null);
        var busOut = bus == null ? null : new JsonArray(Math.Round(bus.FlightStartLocation.X), Math.Round(bus.FlightStartLocation.Y), Math.Round((double)bus.FlightStartRotation.Yaw, 2));

        // what you and your squad wore (cosmetic ids; names are looked up later)
        var lookActors = pawns.Concat(recorder is uint rr ? new[] { rr } : Array.Empty<uint>()).ToList(); // your pawns and your player state
        static string? NonEmpty(string? x) => string.IsNullOrEmpty(x) ? null : x;
        JsonObject? Slot(string? id) => CosId(id) is string c ? new JsonObject { ["id"] = c } : null;
        JsonObject? loadout = null; var squad = new JsonArray();
        // everyone in the squad with their samples, for working out who rebooted whom
        uint myPsR = recorder is uint recR ? recR : pawns.Select(pw => reader.PawnState.TryGetValue(pw, out var psR) ? psR : 0u).FirstOrDefault(x => x != 0);
        var crew = new List<(string Name, uint Ps, List<Sample> Pts, bool Me)> { (owner?.PlayerName ?? "You", myPsR, pts, true) };
        var squadActors = new HashSet<uint>(pawns); if (myPsR != 0) squadActors.Add(myPsR);
        // newer replays: each player state carries the outfit it wears (other slots aren't in the replay)
        {
            var cos = owner?.Cosmetics;
            loadout = new JsonObject
            {
                ["outfit"] = Slot(NonEmpty(cos?.Character) ?? reader.OutfitOf(recorder) ?? pawns.Select(pw => reader.PawnState.TryGetValue(pw, out var pss) ? reader.OutfitOf(pss) : null).FirstOrDefault(x => x != null)), ["backbling"] = Slot(NonEmpty(cos?.Backpack)),
                ["pickaxe"] = Slot(NonEmpty(cos?.Pickaxe)), ["glider"] = Slot(NonEmpty(cos?.Glider)), ["contrail"] = Slot(NonEmpty(cos?.SkyDiveContrail)),
            };
        }
        if (owner?.TeamIndex != null)
            foreach (var mate in replay.PlayerData?.Where(pd => pd.TeamIndex == owner.TeamIndex && pd.Id != owner.Id) ?? Enumerable.Empty<PlayerData>())
            {
                var mateActors = new List<uint>();
                var psa = reader.PsToPlayer.Where(kv => kv.Value == mate.Id).Select(kv => (uint?)kv.Key).FirstOrDefault();
                if (psa is uint ps) { mateActors.Add(ps); mateActors.AddRange(reader.PawnState.Where(kv => kv.Value == ps).Select(kv => kv.Key)); }
                var mpts = mateActors.SelectMany(a => reader.Samples.TryGetValue(a, out var l) ? l : new List<Sample>()).OrderBy(q => q.T).ToList();
                mpts = reader.WithVehicles(mateActors, mpts);
                List<(double T, double X, double Y, string Kind)> mMoves;
                (mpts, mMoves) = reader.MarkMoves(mateActors, mpts);
                var mEmotes = reader.Emotes(mateActors, mpts);
                if (psa is uint psC) crew.Add((mate.PlayerName ?? "Teammate", psC, mpts, false));
                foreach (var ma in mateActors) squadActors.Add(ma);
                var mpath = new JsonArray(); Sample? ml = null;
                foreach (var q in mpts)
                {
                    if (ml != null && q.Phase == ml.Phase && Dist(q, ml) < 500 && q.T - ml.T < 4) continue;
                    mpath.Add(new JsonArray(Math.Round(q.T, 1), Math.Round(q.X), Math.Round(q.Y), q.Phase)); ml = q;
                }
                JsonArray? mdeath = null;
                foreach (var k in replay.KillFeed.Where(k => k.PlayerId == mate.Id && !k.IsDowned && !k.IsRevived))
                {
                    var wt = k.ReplicatedWorldTimeSecondsDouble ?? k.ReplicatedWorldTimeSeconds;
                    double t = hasClock && wt is double w && w > 0 ? w + off : mpts.Count > 0 ? mpts[^1].T : -1;
                    if (t < 0) continue;
                    var dl = k.DeathLocation is { } d && (d.X != 0 || d.Y != 0) ? (d.X, d.Y) : (mpts.Count > 0 ? (mpts[^1].X, mpts[^1].Y) : (0.0, 0.0));
                    mdeath = new JsonArray(Math.Round(t, 1), Math.Round(dl.Item1), Math.Round(dl.Item2));
                }
                var mo = Slot(NonEmpty(mate.Cosmetics?.Character) ?? reader.OutfitOf(psa));
                // their chests: ChestCounter sees a teammate's searches only while they're near you
                var mateName = mate.PlayerName?.Trim();
                var tr = rec?.Teammates?.FirstOrDefault(x => (mate.EpicId != null && x.EpicId == mate.EpicId) || (mateName != null && x.Name == mateName));
                var mchests = new JsonArray();
                foreach (var c in tr?.Chests ?? new List<ChestCounter.ChestRecord>())
                {
                    if (mpts.Count == 0) break;
                    var at = mpts.OrderBy(q => Math.Abs(q.T - c.TimeSeconds)).First();
                    var kind = ChestCounter.ChestKinds.IsChest(c.Kind) ? 0 : c.Kind == ChestCounter.ChestKinds.AmmoBox ? 1 : 2;
                    mchests.Add(new JsonArray(Math.Round(c.TimeSeconds, 1), Math.Round(at.X), Math.Round(at.Y), c.Destroyed ? 1 : 0, kind));
                }
                var mtre = new JsonArray();
                foreach (var tf in (rec?.NearbyTreasureFinds ?? new List<ChestCounter.TreasureFind>()).Where(f => mateName != null && f.Finder == mateName && f.ObtainedAtSeconds != null))
                {
                    var ot = tf.ObtainedAtSeconds!.Value;
                    var at = mpts.Count > 0 ? mpts.OrderBy(q => Math.Abs(q.T - ot)).First() : Near(ot);
                    mtre.Add(new JsonArray(Math.Round(ot, 1), Math.Round(at.X), Math.Round(at.Y), tf.DisplayName, tf.IsPirateToken ? 1 : 0));
                }
                squad.Add(new JsonObject
                {
                    ["player"] = mate.PlayerName ?? (mate.IsBot == true ? "Bot" : "Teammate"),
                    ["outfit"] = mo, ["path"] = mpath, ["death"] = mdeath,
                    ["chests"] = mchests, ["chestCount"] = tr?.ChestsSeen, ["treasures"] = mtre,
                    ["moves"] = Moves(mMoves), ["emotes"] = mEmotes,
                });
            }
        CosNote = $"outfit: {loadout?["outfit"]?["id"]?.ToString() ?? "not found"} (player states with outfits: {reader.OutfitGuid.Count})";

        // ---- damage taken, heals, fights, llamas / supply drops, reboot cards ----
        static Sample? At(List<Sample> l, double t)
        {
            if (l.Count == 0) return null;
            int lo = 0, hi = l.Count - 1;
            while (lo < hi) { var mid = (lo + hi) / 2; if (l[mid].T < t) lo = mid + 1; else hi = mid; }
            return lo > 0 && Math.Abs(l[lo - 1].T - t) < Math.Abs(l[lo].T - t) ? l[lo - 1] : l[lo];
        }
        bool InStorm(double t, double x, double y)
        {
            double[]? c = null;
            for (var i = 0; i < zl.Count; i++)
            {
                var z = zl[i];
                if (t < z[0]) { if (i == 0 && t >= z[0] - 90) c = new[] { z[2], z[3], z[4] }; break; }
                if (t <= z[1]) { var k = z[1] > z[0] ? (t - z[0]) / (z[1] - z[0]) : 1; c = new[] { z[2] + (z[5] - z[2]) * k, z[3] + (z[6] - z[3]) * k, z[4] + (z[7] - z[4]) * k }; break; }
                c = new[] { z[5], z[6], z[7] };
            }
            return c != null && Math.Sqrt((x - c[0]) * (x - c[0]) + (y - c[1]) * (y - c[1])) > c[2];
        }
        var landT = pts.SkipWhile(p => p.Phase is not (1 or 2)).FirstOrDefault(p => p.Phase is 0 or 3)?.T ?? pts[0].T;
        bool KnockedNear(double t) => pts.Any(p => p.Phase == 4 && Math.Abs(p.T - t) < 2.5);
        var myElimTimes = elims.Concat(downs).Select(e => (double)e![0]!).ToList();
        var dmgList = new List<double[]>(); var healList = new List<(double T, double X, double Y, double H, double S, string? Item)>();
        int stormTicks = 0, hpUpdates = 0;
        {
            // health lives on your player state now (older replays: on your character)
            var hpActors = new HashSet<uint>(pawns); if (myPsR != 0) hpActors.Add(myPsR);
            reader.DecodeHealth(hpActors);
            var ups = hpActors.SelectMany(p => reader.Hp.TryGetValue(p, out var l) ? l : new List<(double T, float? H, float? S)>()).OrderBy(u => u.T).ToList();
            hpUpdates = ups.Count;
            double? h = null, sh = null;
            foreach (var u in ups)
            {
                double? nh = u.H ?? h, ns = u.S ?? sh;
                if (nh != null && ns == null && sh == null) ns = 0;   // shield not in the replay (yet): treat it as empty
                if (h == null || sh == null || u.T < landT || KnockedNear(u.T)) { h = nh; sh = ns; continue; }
                double dH = (nh ?? h.Value) - h.Value, dS = (ns ?? sh.Value) - sh.Value;
                var wasDead = h <= 0;
                h = nh; sh = ns;
                var at = At(pts, u.T)!;
                double lossH = Math.Max(0, -dH), lossS = Math.Max(0, -dS), gainH = Math.Max(0, dH), gainS = Math.Max(0, dS);
                if (lossH + lossS > 0)
                {
                    if ((lossH + lossS <= 12 && InStorm(u.T, at.X, at.Y)) || lossH + lossS <= 2) { stormTicks++; }   // storm (and other tick damage)
                    else if (dmgList.Count > 0 && u.T - dmgList[^1][0] < 1.5) { dmgList[^1][3] += lossH; dmgList[^1][4] += lossS; }
                    else dmgList.Add(new[] { u.T, at.X, at.Y, lossH, lossS });
                }
                if (gainH + gainS > 0 && !wasDead)
                {
                    var hold = reader.HealHolds.Where(x => pawns.Contains(x.Pawn) && x.T <= u.T + 0.5 && x.T >= u.T - 12).OrderBy(x => x.T).LastOrDefault();
                    string? item = hold.Name != null ? PathRead.HealLabel(hold.Name) : myElimTimes.Any(e => u.T - e >= -0.5 && u.T - e < 4) ? "Siphon" : null;
                    if (healList.Count > 0 && u.T - healList[^1].T < 2.5 && healList[^1].Item == item)
                    { var lh = healList[^1]; healList[^1] = (u.T, lh.X, lh.Y, lh.H + gainH, lh.S + gainS, item); }
                    else healList.Add((u.T, at.X, at.Y, gainH, gainS, item));
                }
            }
        }
        var damage = new JsonArray(); foreach (var d in dmgList) damage.Add(new JsonArray(Math.Round(d[0], 1), Math.Round(d[1]), Math.Round(d[2]), Math.Round(d[3]), Math.Round(d[4])));
        var heals = new JsonArray(); foreach (var hh in healList) heals.Add(new JsonArray(Math.Round(hh.T, 1), Math.Round(hh.X), Math.Round(hh.Y), Math.Round(hh.H), Math.Round(hh.S), hh.Item));

        // fights: around each hit you took, knock or elim, the enemies who came within 70 m
        var fights = new JsonArray();
        {
            var marks = dmgList.Select(d => d[0]).Concat(myElimTimes).Where(t => t >= landT).OrderBy(t => t).ToList();
            var wins = new List<(double A, double B)>();
            foreach (var t in marks) { if (wins.Count > 0 && t - 8 <= wins[^1].B) wins[^1] = (wins[^1].A, t + 8); else wins.Add((t - 8, t + 8)); }
            string NameOfPawn(uint pw) => reader.PawnState.TryGetValue(pw, out var ps) && reader.PsToPlayer.TryGetValue(ps, out var pid)
                ? replay.PlayerData?.FirstOrDefault(x => x.Id == pid) is { } pdx ? pdx.PlayerName ?? (pdx.IsBot == true ? "Bot" : "Enemy") : "Enemy" : "Enemy";
            foreach (var (a, b) in wins.Take(40))
            {
                var near = new List<(double D, uint Pw, List<Sample> L)>();
                foreach (var (pw, l) in reader.Samples)
                {
                    if (squadActors.Contains(pw) || (reader.PawnState.TryGetValue(pw, out var pps) && squadActors.Contains(pps))) continue;
                    var seg = l.Where(q => q.T >= a && q.T <= b).ToList(); if (seg.Count < 2) continue;
                    var dmin = seg.Min(q => { var m = At(pts, q.T)!; return Math.Sqrt((q.X - m.X) * (q.X - m.X) + (q.Y - m.Y) * (q.Y - m.Y)); });
                    if (dmin < 7000) near.Add((dmin, pw, seg));
                }
                if (near.Count == 0) continue;
                var who = new JsonArray();
                foreach (var e in near.OrderBy(n => n.D).Take(4))
                {
                    var line = new JsonArray(); Sample? lq = null;
                    foreach (var q in e.L) { if (lq != null && q.T - lq.T < 0.5) continue; line.Add(new JsonArray(Math.Round(q.T, 1), Math.Round(q.X), Math.Round(q.Y))); lq = q; }
                    who.Add(new JsonArray(NameOfPawn(e.Pw), line));
                }
                fights.Add(new JsonArray(Math.Round(a, 1), Math.Round(b, 1), who));
            }
        }

        // llamas and supply drops someone in your squad opened (the replay's "opened" flag, else when it went away with you right there)
        var loot = new JsonArray();
        {
            var flaggedKinds = reader.LootActors.Where(kv => reader.LootFlagged.ContainsKey(kv.Key)).Select(kv => kv.Value.Kind).ToHashSet();
            foreach (var (ch, la) in reader.LootActors)
            {
                double? t = reader.LootFlagged.TryGetValue(ch, out var ft) ? ft : !flaggedKinds.Contains(la.Kind) && reader.LootClosed.TryGetValue(ch, out var ct) ? ct : null;
                if (t is not double tt) continue;
                var limit = reader.LootFlagged.ContainsKey(ch) ? 900 : 500;
                (string Name, bool Me, Sample P)? best = null; double bd = limit;
                foreach (var c in crew)
                {
                    var p = At(c.Pts, tt); if (p == null || Math.Abs(p.T - tt) > 3) continue;
                    var d = la.X == 0 && la.Y == 0 ? (c.Me ? 0 : 1e9) : Math.Sqrt((p.X - la.X) * (p.X - la.X) + (p.Y - la.Y) * (p.Y - la.Y));
                    if (d < bd) { bd = d; best = (c.Name, c.Me, p); }
                }
                if (best is not { } bw) continue;
                loot.Add(new JsonArray(Math.Round(tt, 1), Math.Round(bw.P.X), Math.Round(bw.P.Y), la.Kind, bw.Me ? null : bw.Name, bw.Me));
            }
        }

        // reboot cards: a squadmate's card that went away before it ran out = someone picked it up
        // sprite gizmos you used (they come out of the pickaxe slot when you use one)
        var gizmos = new JsonArray();
        foreach (var g in reader.GizmoHolds.Where(x => pawns.Contains(x.Pawn) && x.T >= landT - 5).OrderBy(x => x.T))
        { var at = At(pts, g.T); if (at != null) gizmos.Add(new JsonArray(Math.Round(g.T, 1), Math.Round(at.X), Math.Round(at.Y), PathRead.GizmoLabel(g.Name))); }
        var cards = new JsonArray();
        foreach (var (t, ps, up) in reader.CardTaken)
        {
            var owner2 = crew.FirstOrDefault(c => c.Ps == ps && c.Ps != 0); if (owner2.Pts == null) continue;
            var dead = owner2.Pts.LastOrDefault(q => q.T <= up + 1) ?? owner2.Pts.LastOrDefault(); if (dead == null) continue;
            (string Name, bool Me, Sample P)? by = null; double bd = 2500;
            foreach (var c in crew)
            {
                if (c.Ps == ps) continue;
                var p = At(c.Pts, t); if (p == null || Math.Abs(p.T - t) > 4) continue;
                var d = Math.Sqrt((p.X - dead.X) * (p.X - dead.X) + (p.Y - dead.Y) * (p.Y - dead.Y)); if (d < bd) { bd = d; by = (c.Name, c.Me, p); }
            }
            if (by == null) continue;   // nobody from your squad was there: the card ran out or the match ended
            var spot = by.Value.P;
            cards.Add(new JsonArray(Math.Round(t, 1), Math.Round(spot.X), Math.Round(spot.Y), owner2.Me ? "you" : owner2.Name, by?.Name, by?.Me ?? false));
        }
        ExtraNote = $"health: {hpUpdates} updates for you ({reader.Hp.Count} actors with health, {reader.Hp.Values.Sum(v => v.Count)} updates in all, {reader.RawHealth} undecoded [{string.Join(" ", reader.RawHealthGroups.Take(4))}]), {damage.Count} hits taken, {stormTicks} storm ticks skipped, {heals.Count} heals ({reader.HealHolds.Count(x => pawns.Contains(x.Pawn))} heal items held); fights {fights.Count}; llamas/drops seen {reader.LootActors.Count} ({reader.LootFlagged.Count} flagged opened), {loot.Count} by your squad; reboot cards picked up {cards.Count}";
        if (reader.Debug != null && DebugDir != null)
            try
            {
                var lines = new List<string> { ExtraNote, reader.HsNote };
                lines.AddRange(reader.CardLog);
                foreach (var (ch, la) in reader.LootActors) lines.Add($"loot #{ch} {la.Kind} seen {la.T0:0.0}s at {la.X:0},{la.Y:0}; opened flag {(reader.LootFlagged.TryGetValue(ch, out var lf) ? lf.ToString("0.0") : "-")}; gone {(reader.LootClosed.TryGetValue(ch, out var lc) ? lc.ToString("0.0") : "-")}");
                foreach (var hh in reader.HealHolds.Where(x => pawns.Contains(x.Pawn))) lines.Add($"{hh.T,8:0.0} heal item in your hands: {hh.Name}");
                foreach (var gh in reader.GizmoHolds.Where(x => pawns.Contains(x.Pawn))) lines.Add($"{gh.T,8:0.0} gizmo in your hands: {gh.Name}");
                foreach (var u in pawns.Append(myPsR).SelectMany(p => reader.Hp.TryGetValue(p, out var l) ? l : new List<(double T, float? H, float? S)>()).OrderBy(u => u.T)) lines.Add($"{u.T,8:0.0} health {u.H?.ToString("0") ?? "-"} shield {u.S?.ToString("0") ?? "-"}");
                File.WriteAllLines(Path.Combine(DebugDir, Path.GetFileNameWithoutExtension(f.Name) + ".extra.txt"), lines);
            }
            catch { }

        return new JsonObject
        {
            ["loadout"] = loadout, ["squad"] = squad, ["treasures"] = treasures,
            ["bus"] = busOut,
            ["grid"] = grid,
            ["file"] = f.Name,
            ["start"] = DateTime.SpecifyKind(replay.GameData?.UtcTimeStartedMatch ?? f.LastWriteTimeUtc, DateTimeKind.Utc),
            ["lengthS"] = replay.Info != null ? replay.Info.LengthInMs / 1000 : 0,
            ["playlist"] = replay.GameData?.CurrentPlaylist,
            ["player"] = owner?.PlayerName,
            ["placement"] = owner?.Placement,
            ["kills"] = owner?.Kills,
            ["path"] = path, ["chests"] = chests, ["elims"] = elims, ["downs"] = downs, ["keys"] = keys, ["death"] = death, ["storm"] = storm, ["zones"] = zones,
            ["moves"] = Moves(myMoves),
            ["emotes"] = myEmotes,
            ["reboots"] = reader.RebootsFor(crew),
            ["damage"] = damage, ["heals"] = heals, ["fights"] = fights, ["loot"] = loot, ["cards"] = cards, ["gizmos"] = gizmos,
        };
    }
    // [t, x, y, "zipline" | "shockwave" | "launchpad"]
    static JsonArray Moves(List<(double T, double X, double Y, string Kind)> list)
    {
        var a = new JsonArray();
        foreach (var m in list) a.Add(new JsonArray(Math.Round(m.T, 1), Math.Round(m.X), Math.Round(m.Y), m.Kind));
        return a;
    }

    static double Dist(Sample a, Sample b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y) + (a.Z - b.Z) * (a.Z - b.Z));
}

sealed class ZonePhase
{
    public float Start, Finish, LastR, NextR, PrevR;
    public FVector? LastC, NextC, PrevC;
    public ZonePhase Copy() => (ZonePhase)MemberwiseClone();
}

// phases: 0 on foot, 1 skydiving, 2 parachute/glider, 3 vehicle, 4 knocked, 5 zipline, 6 shockwave flight
sealed record Sample(double T, double X, double Y, double Z, int Phase);

sealed class PathReader : FortniteReplayReader.ReplayReader
{
    public readonly Dictionary<uint, List<Sample>> Samples = new();
    public readonly Dictionary<uint, uint> PawnState = new();
    public readonly List<(double T, double X, double Y)> Deaths = new();
    private readonly Dictionary<uint, (bool sky, bool chute, bool car, bool dbno, bool zip)> _flags = new();
    public readonly List<(double T, uint Pawn)> ShockHolds = new();                       // shockwave items in someone's hands
    public readonly List<(double T, double X, double Y, double Z)> ShockBlasts = new();   // shockwave projectiles / blasts that showed up
    public readonly List<(double T, double X, double Y, string Name)> RiftActors = new();   // rift portals (map rifts, Rift-to-Go)
    public readonly Dictionary<uint, List<double>> PadLaunch = new();                      // when a pawn got launched by a launch pad
    private readonly HashSet<uint> _shockChannels = new();
    public readonly List<(double T, double W)> WorldTimes = new();
    public readonly List<(double T, uint Pawn, string Name, uint Ch)> KeyHolds = new();   // key items seen in someone's hands
    public readonly Dictionary<uint, double> KeyGone = new();                           // key channel -> when it left the hands (put away or used up)
    public readonly List<(double T, uint Ch, string Name, string Field, int Bits, byte[] Data)> LockEvents = new(); // vault door / lock state changes

    // every object reference (packed net id) that could be hidden in raw property bits
    public static HashSet<uint> RefsIn(byte[] data, int bits)
    {
        var found = new HashSet<uint>();
        for (var start = 0; start + 8 <= bits; start++)
        {
            uint val = 0; int shift = 0, pos = start; bool ok = false;
            for (var n = 0; n < 5 && pos + 8 <= bits; n++)
            {
                uint b = 0; for (var i = 0; i < 8; i++, pos++) if ((data[pos >> 3] & (1 << (pos & 7))) != 0) b |= 1u << i;
                val |= (b >> 1) << shift; shift += 7;
                if ((b & 1) == 0) { ok = true; break; }
            }
            if (ok && val > 0) found.Add(val);
        }
        return found;
    }
    public readonly Dictionary<uint, List<(double T, float? H, float? S)>> Hp = new();    // pawn -> health / shield updates
    public readonly List<(double T, uint Pawn, string Name)> GizmoHolds = new();         // sprite gizmos in someone's hands (= used)
    public readonly List<(double T, uint Pawn, string Name)> HealHolds = new();          // heal items in someone's hands
    public readonly Dictionary<uint, (string Kind, double T0, double X, double Y)> LootActors = new(); // llama / supply drop channels
    public readonly Dictionary<uint, double> LootFlagged = new();                         // channel -> when the replay said it was opened
    public readonly Dictionary<uint, double> LootClosed = new();                          // channel -> when it went away
    public readonly Dictionary<uint, double> CardUp = new();                              // player state -> when their reboot card appeared
    private readonly Dictionary<uint, double> _cardLen = new();
    public readonly List<(double T, uint Ps, double Up)> CardTaken = new();               // a reboot card was picked up (it went away early)
    public readonly List<string> CardLog = new();
    public int RawHealth; public readonly HashSet<string> RawHealthGroups = new();
    public readonly Dictionary<int, string> HsNames = new();                              // FortHealthSet handle -> field name
    public readonly List<(double T, uint Actor, int H, float V)> RawHs = new();
    public string HsNote = ""; public int RawHsUnnamed;

    // FortHealthSet comes in undecoded: its fields are blocks of BaseValue, CurrentValue, ... one block per attribute.
    // Work out which block is health (starts at 100) and which is shield (starts at 0, goes up), then feed Hp like the old decoder did.
    public void DecodeHealth(ICollection<uint> mine)
    {
        var rows = RawHs.Where(r => mine.Contains(r.Actor)).ToList();
        HsNote = $"health set: {RawHs.Count} raw values ({RawHsUnnamed} from unnamed blocks) on {RawHs.Select(r => r.Actor).Distinct().Count()} actors, {rows.Count} yours (you: {string.Join(",", mine)}; busiest: {string.Join(",", RawHs.GroupBy(r => r.Actor).OrderByDescending(g => g.Count()).Take(4).Select(g => $"{g.Key}x{g.Count()}"))})";
        if (rows.Count == 0) return;
        // handles we never saw by name (only in unnamed blocks): assume 9 fields per attribute, BaseValue first, CurrentValue second
        foreach (var h in rows.Select(r => r.H).Distinct()) if (!HsNames.ContainsKey(h)) HsNames[h] = (h % 9) switch { 0 => "BaseValue", 1 => "CurrentValue", _ => $"#{h}" };
        var handles = HsNames.Keys.OrderBy(h => h).ToList();
        var block = new Dictionary<int, int>(); int b = -1;
        foreach (var h in handles) { if (HsNames[h] == "BaseValue" || b < 0) b++; block[h] = b; }
        var cur = handles.Where(h => HsNames[h] == "CurrentValue").ToList();
        var series = cur.Select(h => (H: h, B: block[h], V: rows.Where(r => r.H == h).OrderBy(r => r.T).ToList())).Where(x => x.V.Count > 0).ToList();
        bool Varies((int H, int B, List<(double T, uint Actor, int H, float V)> V) x) => x.V.Select(r => r.V).Distinct().Count() > 2 && x.V.Max(r => r.V) <= 200;
        var vary = series.Where(Varies).ToList();
        var health = vary.FirstOrDefault(x => Math.Abs(x.V[0].V - 100) < 0.5 && x.V.Min(r => r.V) < 100);
        var shield = vary.FirstOrDefault(x => x.H != health.H && x.V[0].V < 0.5 && x.V.Max(r => r.V) > 0);
        if (health.V == null && vary.Count > 0) health = vary[0];
        if (shield.V == null) shield = vary.FirstOrDefault(x => x.H != health.H);
        HsNote += $"; {handles.Count} fields, current values at [{string.Join(",", series.Select(x => $"#{x.H}({x.V.Count}:{x.V[0].V:0}..{x.V.Max(r => r.V):0})"))}] -> health #{(health.V != null ? health.H : -1)}, shield #{(shield.V != null ? shield.H : -1)}";
        foreach (var a in mine)
        {
            var list = new List<(double T, float? H, float? S)>();
            if (health.V != null) list.AddRange(health.V.Where(r => r.Actor == a).Select(r => (r.T, (float?)r.V, (float?)null)));
            if (shield.V != null) list.AddRange(shield.V.Where(r => r.Actor == a).Select(r => (r.T, (float?)null, (float?)r.V)));
            if (list.Count == 0) continue;
            if (!Hp.TryGetValue(a, out var hl)) Hp[a] = hl = new();
            hl.AddRange(list); hl.Sort((x, y) => x.T.CompareTo(y.T));
        }
    }
    public readonly List<(double T, uint Ps)> Reboots = new();                          // a player's reboot counter went up
    public readonly Dictionary<int, (double X, double Y)> Vans = new();                   // reboot van locations
    private readonly Dictionary<uint, uint> _rebootCount = new();
    public readonly List<(double T, uint Pawn)> EmoteStarts = new();                       // a pawn started emoting
    public readonly List<(double T, uint Actor, string Path)> EmoteItems = new();         // which emote (raw property, when the replay has it)
    private readonly HashSet<uint> _emoting = new();
    public readonly Dictionary<uint, string> OutfitGuid = new();                         // player state actor -> outfit item (resolved while reading: the cache is cleared at the end)
    public string? OutfitOf(uint? actor) => actor is uint a && OutfitGuid.TryGetValue(a, out var p) ? p : null;
    public readonly Dictionary<uint, int> PsToPlayer = new();                            // player state actor -> player id
    public readonly Dictionary<uint, List<Sample>> VehSamples = new();                   // vehicle actor -> where it drove
    public readonly Dictionary<uint, List<(double T, uint Veh)>> PawnVeh = new();       // pawn -> vehicle it sat in (0 = none), over time

    // your route while driving: your character stops sending its position, the vehicle sends it instead
    // Ziplines come straight from the replay (phase 5). Shockwaves aren't flagged, so: a sudden launch upward
    // while on foot, with a shockwave in your hands just before or a shockwave blast right there -> phase 6 until you land.
    public (List<Sample>, List<(double T, double X, double Y, string Kind)>) MarkMoves(ICollection<uint> actors, List<Sample> pts)
    {
        var ev = new List<(double T, double X, double Y, string Kind)>();
        var outp = new List<Sample>(pts);
        for (int i = 0; i < outp.Count; i++)
            if (outp[i].Phase == 5 && (i == 0 || outp[i - 1].Phase != 5)) ev.Add((outp[i].T, outp[i].X, outp[i].Y, "zipline"));
        var holds = ShockHolds.Where(h => actors.Contains(h.Pawn)).Select(h => h.T).ToList();
        var pads = actors.SelectMany(a => PadLaunch.TryGetValue(a, out var l) ? l : new List<double>()).ToList();
        // rifts: after you've landed, you're suddenly way up in the sky (skydiving again, or 60 m+ up in a couple of seconds)
        var rifts = new List<double>(); bool landed = false, sky = false;
        for (int i = 1; i < outp.Count; i++)
        {
            var a = outp[i - 1]; var b = outp[i];
            if (a.Phase is 1 or 2) sky = true; else if (a.Phase == 0 && sky) landed = true;
            if (!landed || a.Phase is 1 or 2 || b.T - a.T > 3) continue;
            var up = outp.Skip(i).TakeWhile(q => q.T - a.T <= 3).Select(q => q.Z).DefaultIfEmpty(b.Z).Max() - a.Z;
            if (!(b.Phase == 1 || up > 6000)) continue;
            if (rifts.Count > 0 && a.T - rifts[^1] < 15) continue;
            // a rift only counts with a rift portal right there; otherwise it was a launch pad (or another launcher)
            var portal = RiftActors.Any(r => r.T <= a.T + 3 && Math.Sqrt((r.X - a.X) * (r.X - a.X) + (r.Y - a.Y) * (r.Y - a.Y)) < 3000);
            rifts.Add(a.T); ev.Add((a.T, a.X, a.Y, portal ? "rift" : "launchpad"));
        }
        for (int i = 0; i < outp.Count; i++)
        {
            var a = outp[i];
            if (a.Phase != 0) continue;
            if (rifts.Any(r => Math.Abs(r - a.T) < 4)) continue;
            int j = i + 1, pk = i; double peak = a.Z;
            while (j < outp.Count && outp[j].T - a.T <= 1.2) { if (outp[j].Z > peak) { peak = outp[j].Z; pk = j; } j++; }
            if (peak - a.Z < 600) continue;              // rose 6 m+ in about a second
            var t = a.T;
            if (pads.Any(p => p >= t - 1 && p <= t + 3)) { if (!ev.Any(e => Math.Abs(e.T - t) < 4)) ev.Add((t, a.X, a.Y, "launchpad")); i = pk; continue; }
            bool shock = holds.Any(h => h >= t - 10 && h <= t + 0.5)
                || ShockBlasts.Any(b => b.T >= t - 2 && b.T <= t + 1 && Math.Abs(b.X - a.X) < 1500 && Math.Abs(b.Y - a.Y) < 1500);
            if (!shock) { i = pk; continue; }
            ev.Add((t, a.X, a.Y, "shockwave"));
            outp[i] = a with { Phase = 6 };
            int k = i + 1;
            for (; k < outp.Count && outp[k].T - t < 15; k++)
            {
                var q = outp[k];
                if (q.Phase is 2 or 3 or 4 or 5) break;   // glider, vehicle, knocked, zipline take over
                if (k > pk)
                {
                    var prev = outp[k - 1];
                    if (q.T > prev.T && Math.Abs(q.Z - prev.Z) / (q.T - prev.T) < 60 && q.T - outp[pk].T > 0.8) break; // landed
                }
                outp[k] = q with { Phase = 6 };
            }
            i = k - 1;
        }
        return (outp, ev.OrderBy(e => e.T).ToList());
    }

    // [t, x, y, emote id or null]
    public JsonArray Emotes(ICollection<uint> actors, List<Sample> pts)
    {
        var a = new JsonArray(); double last = -99;
        foreach (var e in EmoteStarts.Where(e => actors.Contains(e.Pawn)).OrderBy(e => e.T))
        {
            if (e.T - last < 3) continue; last = e.T;
            var near = pts.Count == 0 ? null : pts.MinBy(q => Math.Abs(q.T - e.T));
            if (near == null || Math.Abs(near.T - e.T) > 15) continue;
            var item = EmoteItems.Where(i => actors.Contains(i.Actor) && Math.Abs(i.T - e.T) < 3).OrderBy(i => Math.Abs(i.T - e.T)).Select(i => i.Path).FirstOrDefault();
            string? id = null;
            if (item != null) { var lp = item[(item.LastIndexOf('/') + 1)..]; var d = lp.LastIndexOf('.'); id = d >= 0 ? lp[(d + 1)..] : lp; }
            a.Add(new JsonArray(Math.Round(e.T, 1), Math.Round(near.X), Math.Round(near.Y), id));
        }
        return a;
    }

    public List<Sample> WithVehicles(IEnumerable<uint> pawnIds, List<Sample> pts)
    {
        var extra = new List<Sample>();
        foreach (var pid in pawnIds)
        {
            if (!PawnVeh.TryGetValue(pid, out var seq)) continue;
            for (var i = 0; i < seq.Count; i++)
            {
                if (seq[i].Veh == 0 || !VehSamples.TryGetValue(seq[i].Veh, out var vs)) continue;
                var from = seq[i].T; var to = i + 1 < seq.Count ? seq[i + 1].T : double.MaxValue;
                extra.AddRange(vs.Where(v => v.T >= from && v.T < to).Select(v => v with { Phase = 3 }));
            }
        }
        if (extra.Count == 0) return pts;
        return pts.Concat(extra).OrderBy(p => p.T).ToList();
    }

    // raw (undecoded) properties: vault doors/locks and cosmetic loadouts
    public void OnRaw(uint ch, string group, string field, byte[] data, int bits)
    {
        if (group.Contains("HealthSet"))
        {
            RawHealth++;
            if (RawHealthGroups.Add(group)) Debug?.Add($"{Now,8:0.0} health group read raw: {group} .{field} {bits}b");
            // the health set's class isn't always known yet: then the whole property block comes in raw, so read its handles ourselves
            if (group.StartsWith("?") && field == "raw+replayout" && Channels[ch]?.ActorId is uint ra)
            {
                try
                {
                    var br = new Unreal.Core.BitReader(new ReadOnlyMemory<byte>(data), bits);
                    br.ReadBit(); // checksum flag
                    while (!br.AtEnd() && !br.IsError)
                    {
                        var hdl = br.ReadIntPacked(); if (hdl == 0 || br.IsError) break; hdl--;
                        var nb = br.ReadIntPacked(); if (br.IsError || nb > br.GetBitsLeft()) break; if (nb == 0) continue;
                        var bytes = br.ReadBits((int)nb).ToArray();
                        if (nb == 32 && bytes.Length >= 4) { var fv = BitConverter.ToSingle(bytes, 0); if (float.IsFinite(fv) && fv >= 0 && fv < 100000) { RawHs.Add((Now, ra, (int)hdl, fv)); RawHsUnnamed++; } }
                    }
                }
                catch { }
                return;
            }
            var hashAt = field.LastIndexOf('#');
            if (bits == 32 && data.Length >= 4 && hashAt > 0 && int.TryParse(field[(hashAt + 1)..], out var hnd) && Channels[ch]?.ActorId is uint ha)
            {
                var v = BitConverter.ToSingle(data, 0);
                if (float.IsFinite(v) && v >= 0 && v < 100000)
                {
                    HsNames[hnd] = field[..hashAt];
                    RawHs.Add((Now, ha, hnd, v));
                }
            }
            return;
        }
        if (group.Contains("KeysAndLocks") || group.Contains("Lock_MapMarked") || group.Contains("Delilah_Vault"))
        {
            var nm = _chanName.GetValueOrDefault(ch, "");
            LockEvents.Add((Now, ch, nm, field, bits, data));
            Debug?.Add($"{Now,8:0.0} lockprop #{ch} {nm} | {group[(group.LastIndexOf('/') + 1)..]} .{field} {bits}b {Convert.ToHexString(data, 0, Math.Min(data.Length, 48))}");
            return;
        }
        if (group.StartsWith("prop:") && field.Contains("Emote") && bits >= 8)
        {
            uint? ea = null; try { ea = Channels[ch]?.ActorId; } catch { }
            uint ev = 0; int es = 0, epos = 0;
            for (var n = 0; n < 5 && epos + 8 <= bits; n++)
            {
                uint b = 0; for (var i = 0; i < 8; i++, epos++) if ((data[epos >> 3] & (1 << (epos & 7))) != 0) b |= 1u << i;
                ev |= (b >> 1) << es; es += 7;
                if ((b & 1) == 0) break;
            }
            var ep = ev > 0 && _netGuidCache.TryGetPathName(ev, out var epn) ? epn : null;
            if (ea is uint eaa && ep != null) EmoteItems.Add((Now, eaa, ep));
            Debug?.Add($"{Now,8:0.0} emoteprop actor {ea} .{field} {bits}b guid {ev} = {ep ?? "?"}");
            return;
        }
        if (group.StartsWith("prop:") && field == "CachedLoadoutCharacterUngated" && bits >= 8)
        {
            // the outfit a player state has on: one object reference
            uint? actor = null; try { actor = Channels[ch]?.ActorId; } catch { }
            if (actor is not uint a) return;
            uint val = 0; int shift = 0, pos = 0;
            for (var n = 0; n < 5 && pos + 8 <= bits; n++)
            {
                uint b = 0; for (var i = 0; i < 8; i++, pos++) if ((data[pos >> 3] & (1 << (pos & 7))) != 0) b |= 1u << i;
                val |= (b >> 1) << shift; shift += 7;
                if ((b & 1) == 0) break;
            }
            if (val > 0 && _netGuidCache.TryGetPathName(val, out var outfitPath)) OutfitGuid[a] = outfitPath;
            Debug?.Add($"{Now,8:0.0} outfit actor {a} guid {val} = {(_netGuidCache.TryGetPathName(val, out var op) ? op : "?")} ({Convert.ToHexString(data)})");
        }
    }
    public readonly Dictionary<string, double> KeyNames = new();                 // every key-ish thing in the replay (for the log)
    private readonly HashSet<uint> _keyChannels = new();
    private readonly Dictionary<uint, string> _chanName = new();

    protected override void OnNetGuidExported(uint netGuid, string pathName)
    {
        base.OnNetGuidExported(netGuid, pathName);
        Debug?.Add($"{Now,8:0.0} export {pathName}");
        var last = pathName[(pathName.LastIndexOf('/') + 1)..];
        var dot = last.LastIndexOf('.'); if (dot >= 0) last = last[(dot + 1)..];
        if ((PathRead.IsKeyName(last) || last.Contains("Vault")) && !KeyNames.ContainsKey(last)) KeyNames[last] = Now;
    }

    protected override void OnChannelOpened(uint channelIndex, Unreal.Core.Models.NetworkGUID? actor)
    {
        base.OnChannelOpened(channelIndex, actor);
        _keyChannels.Remove(channelIndex); _shockChannels.Remove(channelIndex);
        var ch = Channels[channelIndex];
        var id = ch?.ArchetypeId ?? ch?.ActorId;
        _chanName[channelIndex] = id is uint g && _netGuidCache.TryGetPathName(g, out var path) ? path[(path.LastIndexOf('/') + 1)..] : "";
        var nm = _chanName[channelIndex];
        if (Debug != null) Debug.Add($"{Now,8:0.0} open  #{channelIndex} {nm}{(ch?.Actor?.Location is { } al ? $" at {al.X:0},{al.Y:0},{al.Z:0}" : "")}");
        if (DoorLike.IsMatch(nm)) DoorEvents.Add((Now, "open", nm));
        if (nm.Contains("RiftPortal") || (nm.Contains("Rift") && !nm.Contains("Drift") && !nm.Contains("Thrift") && !nm.Contains("Anomal") && nm.StartsWith("B")))
        { var rl = ch?.Actor?.Location; if (rl != null && (rl.X != 0 || rl.Y != 0)) RiftActors.Add((Now, rl.X, rl.Y, nm)); }
        if (PathRead.LootKind(nm) is string lk) { var al2 = ch?.Actor?.Location; LootActors[channelIndex] = (lk, Now, al2?.X ?? 0, al2?.Y ?? 0); }
        if (nm.Contains("Prj") && PathRead.IsShockName(nm) && ch?.Actor?.Location is { } sl) ShockBlasts.Add((Now, sl.X, sl.Y, sl.Z));
    }

    protected override void OnChannelClosed(uint channelIndex, Unreal.Core.Models.NetworkGUID? actor)
    {
        Debug?.Add($"{Now,8:0.0} close #{channelIndex} {_chanName.GetValueOrDefault(channelIndex, "")}");
        if (_keyChannels.Contains(channelIndex)) KeyGone[channelIndex] = Now;
        if (LootActors.ContainsKey(channelIndex) && !LootClosed.ContainsKey(channelIndex)) LootClosed[channelIndex] = Now;
        if (_chanName.TryGetValue(channelIndex, out var nm) && DoorLike.IsMatch(nm)) DoorEvents.Add((Now, "close", nm));
        base.OnChannelClosed(channelIndex, actor);
    }

    // vaults, locked doors and the like (names guessed; the log lists what each replay really has)
    static readonly System.Text.RegularExpressions.Regex DoorLike = new(@"Vault|Locked|Lock_|_Lock|KeyDoor|Keycard|Bunker|Safe_|SecretDoor");
    public readonly List<(double T, string What, string Name)> DoorEvents = new();   // replay time vs server time, to place storm phases
    public readonly Dictionary<float, ZonePhase> Zones = new();       // storm phases by finish time
    private readonly ZonePhase _zone = new();

    public PathReader(ParseMode mode) : base(null, mode) { }
    public readonly List<string>? Debug = PathRead.DebugDir != null ? new() : null; // every actor/object seen, with times (debug dump)

    private static float Now => Unreal.Core.ReplayReader<FortniteReplay>.CurrentTime;

    void LootSeen(uint ch, string kind, bool opened, FVector? at)
    {
        var cur = LootActors.TryGetValue(ch, out var la) ? la : (kind, Now, 0.0, 0.0);
        if (at is { } a && (a.X != 0 || a.Y != 0) && Math.Abs(a.X) < 400000) cur = (cur.Kind, cur.T0, a.X, a.Y);
        LootActors[ch] = cur;
        if (opened && !LootFlagged.ContainsKey(ch)) LootFlagged[ch] = Now;
    }

    protected override void OnNetDeltaRead(uint channelIndex, NetDeltaUpdate update)
    {
        base.OnNetDeltaRead(channelIndex, update);
        if (update.Export is SpawnMachineRepData sm && sm.Location is { } vl && (vl.X != 0 || vl.Y != 0)) Vans[sm.SpawnMachineRepDataHandle] = (vl.X, vl.Y);
    }

    // [t, x, y, who was rebooted, who rebooted them (or null), true when that was you]
    public JsonArray RebootsFor(List<(string Name, uint Ps, List<Sample> Pts, bool Me)> crew)
    {
        var a = new JsonArray();
        foreach (var (t, ps) in Reboots.OrderBy(x => x.T))
        {
            var who = crew.FirstOrDefault(c => c.Ps == ps && c.Ps != 0); if (who.Pts == null) continue;   // not your squad
            // where they came back: first spot after the reboot, moved onto the nearest van
            var back = who.Pts.FirstOrDefault(q => q.T >= t - 1 && q.T <= t + 30);
            if (back == null) continue;
            double x = back.X, y = back.Y;
            var van = Vans.Values.Select(v => (v, d: Math.Sqrt((v.X - x) * (v.X - x) + (v.Y - y) * (v.Y - y)))).OrderBy(v => v.d).FirstOrDefault();
            if (van.d > 0 && van.d < 8000) { x = van.v.X; y = van.v.Y; }
            // the rebooter: whoever else in the squad was standing closest to that spot
            string? by = null; bool byMe = false; double best = 3500;
            foreach (var c in crew)
            {
                if (c.Ps == ps) continue;
                var p = c.Pts.Where(q => Math.Abs(q.T - t) < 6).OrderBy(q => Math.Abs(q.T - t)).FirstOrDefault(); if (p == null) continue;
                var d = Math.Sqrt((p.X - x) * (p.X - x) + (p.Y - y) * (p.Y - y)); if (d < best) { best = d; by = c.Name; byMe = c.Me; }
            }
            a.Add(new JsonArray(Math.Round(t, 1), Math.Round(x), Math.Round(y), who.Name, by, byMe));
        }
        return a;
    }

    protected override void OnExportRead(uint channelIndex, INetFieldExportGroup? exportGroup)
    {
        base.OnExportRead(channelIndex, exportGroup);
        if (exportGroup is FortPlayerState fps && fps.DeathLocation is { } dl) Deaths.Add((Now, dl.X, dl.Y));
        if (exportGroup is FortPlayerState fpsr && fpsr.RebootCounter is uint rc && Channels[channelIndex]?.ActorId is uint rbActor)
        {
            if (rc > _rebootCount.GetValueOrDefault(rbActor)) Reboots.Add((Now, rbActor));
            _rebootCount[rbActor] = rc;
        }
        if (exportGroup is HealthSet hs && (hs.HealthCurrentValue != null || hs.ShieldCurrentValue != null) && Channels[channelIndex]?.ActorId is uint hpa)
        {
            if (!Hp.TryGetValue(hpa, out var hl)) Hp[hpa] = hl = new();
            hl.Add((Now, hs.HealthCurrentValue, hs.ShieldCurrentValue));
        }
        if (exportGroup is SupplyDropLlama sl0) LootSeen(channelIndex, "llama", sl0.Looted, sl0.ReplicatedMovement?.Location ?? sl0.FinalDestination);
        if (exportGroup is FortniteReplayReader.Models.NetFieldExports.SupplyDrop sd0) LootSeen(channelIndex, "drop", sd0.Opened, sd0.ReplicatedMovement.Location ?? sd0.LandingLocation);
        if (exportGroup is FortPlayerState fc && Channels[channelIndex]?.ActorId is uint cps)
        {
            if (fc.ResurrectionExpirationLength is float rl && rl > 0) _cardLen[cps] = rl;
            if (fc.bResurrectionChipAvailable == true) { if (!CardUp.ContainsKey(cps)) { CardUp[cps] = Now; CardLog.Add($"{Now,8:0.0} reboot card dropped for actor {cps}"); } }
            else if (fc.bResurrectionChipAvailable == false && CardUp.TryGetValue(cps, out var up))
            {
                CardUp.Remove(cps);
                var len = _cardLen.GetValueOrDefault(cps, 90);
                var taken = Now - up < len - 1.5;
                if (taken) CardTaken.Add((Now, cps, up));
                CardLog.Add($"{Now,8:0.0} reboot card for actor {cps} gone after {Now - up:0.0}s of {len:0}s ({(taken ? "picked up" : "expired")})");
            }
        }
        if (exportGroup is FortPlayerState fpsx && Channels[channelIndex]?.ActorId is uint psActor)
        {
            var pid = fpsx.PlayerId is null ? fpsx.PlayerID : (int?)fpsx.PlayerId;
            if (pid != null) PsToPlayer[psActor] = pid.Value;
        }
        if (exportGroup is GameState gs && (gs.ReplicatedWorldTimeSecondsDouble ?? gs.ReplicatedWorldTimeSeconds) is double wt && wt > 0)
            WorldTimes.Add((Now, wt));
        if (exportGroup is GenericWeapon wpn && (wpn.Instigator ?? wpn.Owner?.Value) is uint holder && holder != 0 && !_keyChannels.Contains(channelIndex))
        {
            var name = wpn.WeaponData?.Name;
            if (string.IsNullOrEmpty(name)) name = _chanName.GetValueOrDefault(channelIndex, "");
            if (PathRead.IsKeyName(name ?? "")) { _keyChannels.Add(channelIndex); KeyHolds.Add((Now, holder, name!, channelIndex)); }
            else if (PathRead.IsShockName(name ?? "") && !_shockChannels.Contains(channelIndex)) { _shockChannels.Add(channelIndex); ShockHolds.Add((Now, holder)); }
            else if (PathRead.IsGizmoName(name ?? "")) { var lastG = GizmoHolds.LastOrDefault(h => h.Pawn == holder); if (lastG.Name != name || Now - lastG.T > 20) GizmoHolds.Add((Now, holder, name!)); }
            else if (PathRead.IsHealName(name ?? "")) { var lastH = HealHolds.LastOrDefault(h => h.Pawn == holder); if (lastH.Name != name || Now - lastH.T > 2) HealHolds.Add((Now, holder, name!)); }
        }
        if (exportGroup is GenericVehicle gv && gv.ReplicatedMovement is { } vm && vm.Location != null && Channels[channelIndex]?.ActorId is uint vid
            && Math.Abs(vm.Location.X) < 400000 && Math.Abs(vm.Location.Y) < 400000)
        {
            if (!VehSamples.TryGetValue(vid, out var vl)) VehSamples[vid] = vl = new();
            vl.Add(new Sample(Now, vm.Location.X, vm.Location.Y, vm.Location.Z, 3));
        }
        if (exportGroup is SafeZoneIndicator sz)
        {
            // updates only carry the values that changed, so keep a running copy
            var z = _zone;
            if (sz.SafeZoneStartShrinkTime > 0) z.Start = sz.SafeZoneStartShrinkTime;
            if (sz.SafeZoneFinishShrinkTime > 0) z.Finish = sz.SafeZoneFinishShrinkTime;
            if (sz.LastCenter is { } lc) z.LastC = lc;
            if (sz.LastRadius > 0) z.LastR = sz.LastRadius;
            if (sz.NextCenter is { } nc) z.NextC = nc;
            if (sz.NextCenter is not null || sz.NextRadius > 0) z.NextR = sz.NextRadius;
            if (sz.PreviousCenter is { } pc) z.PrevC = pc;
            if (sz.PreviousRadius > 0) z.PrevR = sz.PreviousRadius;
            if (z.Finish > 0) Zones[z.Finish] = z.Copy();
        }
        if (exportGroup is not PlayerPawn pawn || Channels[channelIndex]?.ActorId is not uint id) return;

        if (pawn.PlayerState is uint ps && ps != 0) PawnState[id] = ps;

        var f = _flags.GetValueOrDefault(id);
        if (pawn.bIsSkydiving != null || pawn.bIsSkydivingFromBus != null || pawn.bIsSkydivingFromLaunchPad != null)
            f.sky = pawn.bIsSkydiving == true || pawn.bIsSkydivingFromBus == true || pawn.bIsSkydivingFromLaunchPad == true;
        if (pawn.bIsParachuteOpen != null || pawn.bIsParachuteForcedOpen != null)
            f.chute = pawn.bIsParachuteOpen == true || pawn.bIsParachuteForcedOpen == true;
        if (pawn.Vehicle != null)
        {
            f.car = pawn.Vehicle != 0;
            if (!PawnVeh.TryGetValue(id, out var vseq)) PawnVeh[id] = vseq = new();
            if (vseq.Count == 0 || vseq[^1].Veh != pawn.Vehicle.Value) vseq.Add((Now, pawn.Vehicle.Value));
        }
        if (pawn.bIsDBNO != null) f.dbno = pawn.bIsDBNO == true;
        if (pawn.bIsZiplining != null) f.zip = pawn.bIsZiplining == true;
        if (pawn.bIsPlayingEmote != null)
        {
            var was = _emoting.Contains(id);
            if (pawn.bIsPlayingEmote == true && !was) { _emoting.Add(id); EmoteStarts.Add((Now, id)); }
            else if (pawn.bIsPlayingEmote != true) _emoting.Remove(id);
        }
        if (pawn.bIsSkydivingFromLaunchPad == true) { if (!PadLaunch.TryGetValue(id, out var pl)) PadLaunch[id] = pl = new(); pl.Add(Now); }
        _flags[id] = f;

        if (pawn.ReplicatedMovement is { } mv && mv.Location != null)
        {
            var phase = f.dbno ? 4 : f.car ? 3 : f.zip ? 5 : f.chute ? 2 : f.sky ? 1 : 0;
            if (!Samples.TryGetValue(id, out var list)) Samples[id] = list = new();
            list.Add(new Sample(Now, mv.Location.X, mv.Location.Y, mv.Location.Z, phase));
        }
    }
}
