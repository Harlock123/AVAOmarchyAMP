using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmarchyAmp.Core.Plugins;

/// <summary>The player, as plugins see it. The app marshals these onto its own thread.</summary>
public interface IPluginPlayer
{
    /// <summary>
    /// "player.get", "track.get" and "queue.get" read the player; "control" runs one of the
    /// control CLI's commands (<c>{"command": "volume", "args": ["+5"]}</c>). Throws
    /// <see cref="PluginException"/> when the player says no.
    /// </summary>
    JsonNode? Call(string method, JsonObject args);

    /// <summary>A line in the player's status bar.</summary>
    void ShowMessage(string text, TimeSpan duration);

    /// <summary>A desktop notification, where the system has them (else the status bar).</summary>
    void Notify(string title, string body);
}

public enum PluginState { Off, Running, NeedsApproval, Failed }

/// <summary>One plugin found in the folder: what it is, and how it's doing.</summary>
public sealed record PluginInfo(string Id, PluginManifest? Manifest, PluginState State, string? Problem, IReadOnlyList<string> Commands, bool Enabled)
{
    public string Name => Manifest?.Name ?? Id;
}

/// <summary>A running plugin, whatever it's written in: Lua (<see cref="LuaPlugin"/>) or WebAssembly (<see cref="WasmPlugin"/>).</summary>
public abstract class PluginRuntime : IDisposable
{
    protected PluginRuntime(PluginManifest manifest) => Manifest = manifest;
    public PluginManifest Manifest { get; }
    public string Id => Manifest.Id;

    /// <summary>Runs the plugin's script; it registers its handlers. Throws <see cref="PluginException"/> if that fails.</summary>
    public abstract void Start();

    /// <summary>An event (<c>track.change</c>...) for its handlers; queued, never blocks the caller.</summary>
    public abstract void Deliver(string name, JsonObject payload);

    /// <summary>A timer it set went off.</summary>
    public abstract void Fire(string timerId);

    /// <summary>Runs one of its commands and returns the answer.</summary>
    public abstract Task<JsonNode?> RunCommandAsync(string name, IReadOnlyList<string> args);

    /// <summary>The commands it registered.</summary>
    public abstract IReadOnlyList<string> Commands { get; }

    /// <summary>Its settings (the manifest's fields), as they were when it started.</summary>
    public IReadOnlyDictionary<string, string> Config { get; internal set; } = new Dictionary<string, string>();

    /// <summary>Set when it was stopped (a handler ran too long, say); it then gets nothing more.</summary>
    public string? Stopped { get; protected set; }

    public abstract void Dispose();
}

/// <summary>
/// Finds plugins in the plugins folder, runs the ones the user turned on (and only as they were
/// when approved), and answers their host calls: reading and controlling the player, messages,
/// a log, timers, a store, HTTP, notifications and hashes. Host calls are named and take JSON,
/// as in cliamp's plugin ABI, so another runtime could sit behind the same calls.
/// </summary>
public sealed class PluginHost : IDisposable
{
    public const int MaxLogLines = 300;
    private const long MaxLogBytes = 1 << 20;

    private readonly string _folder;
    private readonly string _dataFolder;
    private readonly IPluginPlayer _player;
    private readonly HttpClient _http;
    private readonly Func<PluginManifest, PluginHost, PluginRuntime> _create;
    private readonly Dictionary<string, PluginSetting> _settings;
    private readonly Dictionary<string, PluginRuntime> _running = [];
    private readonly Dictionary<string, string> _problems = [];
    private readonly Dictionary<string, PluginManifest?> _found = [];
    private readonly Dictionary<(string Plugin, string Timer), Timer> _timers = [];
    private readonly LinkedList<string> _log = new();
    // _change serialises starting and stopping (which can take a while: a plugin's script runs);
    // _lock guards the lists, briefly, so the UI never waits on a plugin; _data guards the log, stores and timers.
    private readonly object _change = new();
    private readonly object _lock = new();
    private readonly object _data = new();
    private volatile PluginRuntime[] _live = [];

    /// <param name="folder">Where plugins live: a folder each, or a single .wasm file each.</param>
    /// <param name="dataFolder">Where their stores and the log are kept.</param>
    /// <param name="create">Makes a runtime for a manifest (tests swap it); null for Lua or WebAssembly, as the manifest says.</param>
    public PluginHost(string folder, string dataFolder, IEnumerable<PluginSetting> settings, IPluginPlayer player,
        HttpClient? http = null, Func<PluginManifest, PluginHost, PluginRuntime>? create = null)
    {
        _folder = folder;
        _dataFolder = dataFolder;
        _player = player;
        _http = http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        _create = create ?? ((m, h) => m.Runtime == PluginManifest.Wasm ? new WasmPlugin(m, h) : new LuaPlugin(m, h));
        _settings = settings.Where(s => s.Id.Length > 0).GroupBy(s => s.Id).ToDictionary(g => g.Key, g => g.Last());
    }

    /// <summary>~/.config/AVAOmarchyAMP/plugins (beside settings.json).</summary>
    public static string DefaultFolder => Path.Combine(Path.GetDirectoryName(AppSettings.DefaultPath)!, "plugins");

    public string Folder => _folder;
    public string LogPath => Path.Combine(_dataFolder, "plugins.log");

    /// <summary>Raised (on any thread) when plugins start, stop, fail, or their settings change.</summary>
    public event Action? Changed;

    /// <summary>The choices to save.</summary>
    public IReadOnlyList<PluginSetting> Settings
    {
        get { lock (_lock) return _settings.Values.OrderBy(s => s.Id, StringComparer.Ordinal).ToList(); }
    }

    /// <summary>Every plugin in the folder, and how each is doing.</summary>
    public IReadOnlyList<PluginInfo> Plugins
    {
        get
        {
            lock (_lock)
                return _found.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f =>
                {
                    var enabled = _settings.TryGetValue(f.Key, out var s) && s.Enabled;
                    var running = _running.GetValueOrDefault(f.Key);
                    var problem = running?.Stopped ?? _problems.GetValueOrDefault(f.Key);
                    var state = running is { Stopped: null } ? PluginState.Running
                        : enabled && f.Value is not null && s!.Approved != SafeFingerprint(f.Value) ? PluginState.NeedsApproval
                        : problem is not null ? PluginState.Failed
                        : PluginState.Off;
                    return new PluginInfo(f.Key, f.Value, state, problem, running?.Commands ?? [], enabled);
                }).ToList();
        }
    }

    /// <summary>Looks in the folder again, and (re)starts every plugin that's on. Slow: call it off the UI thread.</summary>
    public void LoadAll()
    {
        lock (_change)
        {
            foreach (var id in RunningIds()) Stop(id);
            var found = new Dictionary<string, PluginManifest?>();
            var problems = new Dictionary<string, string>();
            if (Directory.Exists(_folder))
            {
                // A folder each (Lua, or WebAssembly with a plugin.json), or a lone <id>.wasm as cliamp installs them.
                var candidates = Directory.EnumerateDirectories(_folder).Where(d => !Path.GetFileName(d).StartsWith('.'))
                    .Select(d => (Id: Path.GetFileName(d), Load: (Func<PluginManifest>)(() => PluginManifest.Load(d))))
                    .Concat(Directory.EnumerateFiles(_folder, "*.wasm").Where(f => !Path.GetFileName(f).StartsWith('.'))
                        .Select(f => (Id: Path.GetFileNameWithoutExtension(f), Load: (Func<PluginManifest>)(() => PluginManifest.LoadWasmFile(f)))));
                foreach (var (id, load) in candidates)
                {
                    if (found.ContainsKey(id))
                    {
                        found[id] = null;
                        problems[id] = $"There are two plugins called {id}: a folder and {id}.wasm. Remove one.";
                        continue;
                    }
                    try { found[id] = load(); }
                    catch (Exception ex) when (ex is PluginException or IOException or UnauthorizedAccessException)
                    {
                        found[id] = null;
                        problems[id] = ex.Message;
                    }
                }
            }
            lock (_lock)
            {
                _found.Clear();
                foreach (var f in found) _found[f.Key] = f.Value;
                _problems.Clear();
                foreach (var p in problems) _problems[p.Key] = p.Value;
            }
            foreach (var (id, manifest) in found)
                if (manifest is not null && Setting(id) is { Enabled: true } setting) StartPlugin(manifest, setting);
        }
        Changed?.Invoke();
        Raise("app.start", []);
    }

    private IReadOnlyList<string> RunningIds()
    {
        lock (_lock) return _running.Keys.ToList();
    }

    private PluginSetting? Setting(string id)
    {
        lock (_lock) return _settings.GetValueOrDefault(id);
    }

    /// <summary>Starts one plugin (under <see cref="_change"/>, not <see cref="_lock"/>: its script calls back in).</summary>
    private void StartPlugin(PluginManifest manifest, PluginSetting setting)
    {
        if (setting.Approved != SafeFingerprint(manifest))
        {
            lock (_lock) _problems[manifest.Id] = "It changed since you turned it on. Turn it on again to approve the new version.";
            return;
        }
        var runtime = _create(manifest, this);
        runtime.Config = setting.Config;
        try
        {
            runtime.Start();
            lock (_lock)
            {
                _running[manifest.Id] = runtime;
                _problems.Remove(manifest.Id);
                _live = [.. _running.Values];
            }
            Log(manifest.Id, "info", "started");
        }
        catch (PluginException ex)
        {
            runtime.Dispose();
            lock (_lock) _problems[manifest.Id] = ex.Message;
            Log(manifest.Id, "error", ex.Message);
        }
    }

    private static string? SafeFingerprint(PluginManifest manifest)
    {
        try { return manifest.Fingerprint(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private PluginManifest Found(string id)
    {
        lock (_lock)
        {
            if (!_found.TryGetValue(id, out var manifest)) throw new PluginException($"There's no plugin called \u201c{id}\u201d in {_folder}.");
            return manifest ?? throw new PluginException($"{id} can't be loaded: {_problems.GetValueOrDefault(id)}");
        }
    }

    /// <summary>Turns a plugin on, approving it as it is now (its code and permissions), and starts it. Slow: call it off the UI thread.</summary>
    public PluginInfo Enable(string id)
    {
        lock (_change)
        {
            var manifest = Found(id);
            PluginSetting setting;
            lock (_lock) setting = _settings[id] = (_settings.GetValueOrDefault(id) ?? new PluginSetting { Id = id }) with { Enabled = true, Approved = manifest.Fingerprint() };
            Stop(id);
            StartPlugin(manifest, setting);
            Running(id)?.Deliver("app.start", []);
        }
        Changed?.Invoke();
        return Plugins.First(p => p.Id == id);
    }

    public PluginInfo Disable(string id)
    {
        lock (_change)
        {
            lock (_lock)
            {
                if (!_found.ContainsKey(id)) throw new PluginException($"There's no plugin called \u201c{id}\u201d in {_folder}.");
                _settings[id] = (_settings.GetValueOrDefault(id) ?? new PluginSetting { Id = id }) with { Enabled = false };
                _problems.Remove(id);
            }
            Stop(id);
        }
        Changed?.Invoke();
        return Plugins.First(p => p.Id == id);
    }

    /// <summary>Sets one of a plugin's fields and restarts it (if it's on) so it reads the new value. Slow: off the UI thread.</summary>
    public void SetConfig(string id, string key, string value)
    {
        lock (_change)
        {
            PluginSetting setting;
            lock (_lock)
            {
                var old = _settings.GetValueOrDefault(id) ?? new PluginSetting { Id = id };
                setting = _settings[id] = old with { Config = new Dictionary<string, string>(old.Config) { [key] = value } };
            }
            PluginManifest? manifest;
            lock (_lock) manifest = _found.GetValueOrDefault(id);
            if (Running(id) is not null && manifest is not null)
            {
                Stop(id);
                StartPlugin(manifest, setting);
                Running(id)?.Deliver("app.start", []);
            }
        }
        Changed?.Invoke();
    }

    public IReadOnlyDictionary<string, string> ConfigOf(string id) => Setting(id)?.Config ?? new Dictionary<string, string>();

    private PluginRuntime? Running(string id)
    {
        lock (_lock) return _running.GetValueOrDefault(id);
    }

    /// <summary>Sends an event to every running plugin.</summary>
    public void Raise(string name, JsonObject payload)
    {
        foreach (var plugin in _live)
            if (plugin.Stopped is null) plugin.Deliver(name, (JsonObject)payload.DeepClone());
    }

    /// <summary>Runs a plugin's command (<c>AVAOmarchyAMP plugins call ID COMMAND ARGS</c>).</summary>
    public async Task<JsonNode?> RunCommandAsync(string id, string command, IReadOnlyList<string> args)
    {
        var plugin = Running(id);
        bool known;
        lock (_lock) known = _found.ContainsKey(id);
        if (plugin is null || plugin.Stopped is not null)
            throw new PluginException(known ? $"{id} isn't running." : $"There's no plugin called “{id}”.");
        if (!plugin.Commands.Contains(command))
            throw new PluginException(plugin.Commands.Count == 0 ? $"{id} has no commands." : $"{id} has no command “{command}”. Its commands: {string.Join(", ", plugin.Commands)}.");
        return await plugin.RunCommandAsync(command, args);
    }

    /// <summary>The newest log lines, all plugins' or one's.</summary>
    public IReadOnlyList<string> RecentLog(string? id = null)
    {
        lock (_data) return _log.Where(l => id is null || l.Contains($" [{id}] ", StringComparison.Ordinal)).ToList();
    }

    /// <summary>Called by a runtime when it stops a plugin by itself (it ran too long, say).</summary>
    internal void ReportStopped(PluginRuntime plugin, string why)
    {
        Log(plugin.Id, "error", why);
        CancelTimers(plugin.Id);
        Changed?.Invoke();
    }

    private void Stop(string id)
    {
        CancelTimers(id);
        PluginRuntime? runtime;
        lock (_lock)
        {
            _running.Remove(id, out runtime);
            _live = [.. _running.Values];
        }
        if (runtime is null) return;
        runtime.Deliver("app.quit", []);
        runtime.Dispose();
    }

    // ---- Host calls ---------------------------------------------------------------------------

    private static readonly HashSet<string> PlayerReads = ["player.get", "track.get", "queue.get"];

    /// <summary>
    /// One host call from a plugin. Plugins with no permissions may read the player, show
    /// messages, log, keep a store, set timers, sleep and hash; "control", "http" and "notify"
    /// need theirs. (WebAssembly plugins' cliamp names are translated first, by <see cref="CliampAbi"/>.)
    /// </summary>
    public JsonNode? Call(PluginRuntime plugin, string method, JsonObject args)
    {
        var manifest = plugin.Manifest;
        void Need(string permission)
        {
            if (!manifest.Permissions.Contains(permission))
                throw new PluginException($"{method} needs the “{permission}” permission; add it to plugin.json.");
        }
        string Text(string key, bool required = true) =>
            args[key] is JsonValue v ? v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : v.ToJsonString()
            : required ? throw new PluginException($"{method} needs “{key}”.") : "";
        double? Number(string key) => args[key] is JsonValue v && v.GetValueKind() == JsonValueKind.Number ? AsDouble(v) : null;

        switch (method)
        {
            case var m when PlayerReads.Contains(m):
                return _player.Call(method, args);
            case "control":
                Need("control");
                return _player.Call("control", args);
            case "ui.message":
                _player.ShowMessage($"{manifest.Name}: {Text("text")}", TimeSpan.FromSeconds(Math.Clamp(Number("seconds") ?? 4, 1, 60)));
                return null;
            case "notify":
                Need("notify");
                _player.Notify(Text("title", required: false) is { Length: > 0 } t ? t : manifest.Name, Text("body", required: false));
                return null;
            case "log":
                Log(manifest.Id, Text("level", required: false) is { Length: > 0 } level ? level : "info", Text("message"));
                return null;
            case "config":
                var config = new JsonObject();
                var values = plugin.Config;
                foreach (var field in manifest.Fields) config[field.Key] = values.GetValueOrDefault(field.Key, "");
                return config;
            case "time":
                return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            case "timer.after" or "timer.every":
                SetTimer(plugin, Text("id"), Number("seconds") ?? throw new PluginException($"{method} needs “seconds”."), method == "timer.every");
                return null;
            case "timer.cancel":
                CancelTimer(manifest.Id, Text("id"));
                return null;
            case "sleep":
                // On the plugin's own thread; like any host call, the time isn't counted against it.
                Thread.Sleep(TimeSpan.FromSeconds(Math.Clamp(Number("seconds") ?? 0, 0, 10)));
                return null;
            case "store.get":
                lock (_data) return Store(manifest.Id)[Text("key")]?.DeepClone();
            case "store.keys":
                lock (_data) return new JsonArray(Store(manifest.Id).Select(p => (JsonNode?)JsonValue.Create(p.Key)).Order(Comparer<JsonNode?>.Create((a, b) => string.CompareOrdinal(a!.ToString(), b!.ToString()))).ToArray());
            case "store.clear":
                lock (_data)
                {
                    var store = Store(manifest.Id);
                    store.Clear();
                    SaveStore(manifest.Id, store);
                }
                return null;
            case "store.set" or "store.delete":
                lock (_data)
                {
                    var store = Store(manifest.Id);
                    if (method == "store.set") store[Text("key")] = args["value"]?.DeepClone();
                    else store.Remove(Text("key"));
                    SaveStore(manifest.Id, store);
                }
                return null;
            case "http.request":
                Need("http");
                return Http(args);
            case "http.get" or "http.post":
                Need("http");
                args["method"] = method == "http.get" ? "GET" : "POST";
                return Http(args);
            case "crypto.md5":
                return Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(Text("data"))));
            case "crypto.sha256":
                return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Text("data"))));
            case "crypto.hmac_sha256":
                return Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Text("key")), Encoding.UTF8.GetBytes(Text("data"))));
            default:
                throw new PluginException($"There's no host call “{method}”.");
        }
    }

    // ---- Timers -------------------------------------------------------------------------------

    private const int MaxTimers = 64;

    private void SetTimer(PluginRuntime plugin, string id, double seconds, bool repeat)
    {
        if (id.Length is 0 or > 128) throw new PluginException("A timer's id must be 1 to 128 characters.");
        if (!double.IsFinite(seconds) || seconds < 0.05) throw new PluginException("A timer needs at least 0.05 seconds.");
        var due = TimeSpan.FromSeconds(Math.Min(seconds, TimeSpan.FromDays(30).TotalSeconds));
        lock (_data)
        {
            if (_timers.Remove((plugin.Id, id), out var old)) old.Dispose();
            if (_timers.Keys.Count(k => k.Plugin == plugin.Id) >= MaxTimers) throw new PluginException($"A plugin can have at most {MaxTimers} timers.");
            _timers[(plugin.Id, id)] = new Timer(_ =>
            {
                if (!repeat) lock (_data) if (_timers.Remove((plugin.Id, id), out var done)) done.Dispose();
                if (plugin.Stopped is null) plugin.Fire(id);
            }, null, due, repeat ? due : Timeout.InfiniteTimeSpan);
        }
    }

    private void CancelTimer(string plugin, string id)
    {
        lock (_data) if (_timers.Remove((plugin, id), out var timer)) timer.Dispose();
    }

    private void CancelTimers(string plugin)
    {
        lock (_data)
            foreach (var key in _timers.Keys.Where(k => k.Plugin == plugin).ToList())
                if (_timers.Remove(key, out var timer)) timer.Dispose();
    }

    // ---- Store --------------------------------------------------------------------------------

    private readonly Dictionary<string, JsonObject> _stores = [];
    private const int MaxStoreBytes = 1 << 20;

    private string StorePath(string id) => Path.Combine(_dataFolder, "plugin-data", id + ".json");

    private JsonObject Store(string id)
    {
        if (_stores.TryGetValue(id, out var store)) return store;
        try { store = File.Exists(StorePath(id)) ? JsonNode.Parse(File.ReadAllText(StorePath(id))) as JsonObject ?? [] : []; }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { store = []; }
        return _stores[id] = store;
    }

    private void SaveStore(string id, JsonObject store)
    {
        var text = store.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        if (text.Length > MaxStoreBytes) throw new PluginException("A plugin's store is limited to 1 MB.");
        Directory.CreateDirectory(Path.GetDirectoryName(StorePath(id))!);
        File.WriteAllText(StorePath(id) + ".tmp", text);
        File.Move(StorePath(id) + ".tmp", StorePath(id), overwrite: true);
    }

    // ---- HTTP ---------------------------------------------------------------------------------

    private const int MaxResponseBytes = 4 << 20;

    private JsonObject Http(JsonObject args)
    {
        var url = args["url"]?.ToString() ?? throw new PluginException("http.request needs “url”.");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new PluginException($"Only http and https addresses can be fetched, not “{url}”.");
        var method = (args["method"]?.ToString() ?? "GET").ToUpperInvariant();
        if (method is not ("GET" or "HEAD" or "POST" or "PUT" or "PATCH" or "DELETE")) throw new PluginException($"“{method}” isn't an HTTP method this player sends.");
        var request = new HttpRequestMessage(new HttpMethod(method), uri);
        if (args["json"] is { } json)
        {
            // cliamp's form: a JSON value, sent as JSON.
            request.Content = new StringContent(json.ToJsonString(), Encoding.UTF8);
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        }
        else if (args["body"] is { } body)
        {
            var text = body is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : body.ToJsonString();
            request.Content = new StringContent(text, Encoding.UTF8);
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(body is JsonValue { } s && s.GetValueKind() == JsonValueKind.String ? "text/plain" : "application/json");
        }
        foreach (var (key, value) in args["headers"] as JsonObject ?? [])
        {
            var headerValue = value?.ToString() ?? "";
            if (key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) && request.Content is not null)
                request.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(headerValue);
            else if (!request.Headers.TryAddWithoutValidation(key, headerValue)) request.Content?.Headers.TryAddWithoutValidation(key, headerValue);
        }
        if (!request.Headers.UserAgent.Any()) request.Headers.UserAgent.ParseAdd($"{MusicLibrary.ClientName}/{MusicLibrary.ClientVersion}");

        var seconds = Math.Clamp(args["timeout"] is JsonValue t && t.GetValueKind() == JsonValueKind.Number ? AsDouble(t) : 15, 1, 60);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        try
        {
            using var response = _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token).GetAwaiter().GetResult();
            using var stream = response.Content.ReadAsStream(cts.Token);
            var buffer = new MemoryStream();
            var chunk = new byte[16384];
            int n;
            while ((n = stream.Read(chunk)) > 0)
            {
                buffer.Write(chunk, 0, n);
                if (buffer.Length > MaxResponseBytes) throw new PluginException("The answer was over 4 MB.");
            }
            var headers = new JsonObject();
            foreach (var h in response.Headers.Concat(response.Content.Headers)) headers[h.Key.ToLowerInvariant()] = string.Join(", ", h.Value);
            var bytes = buffer.ToArray();
            var binary = args["binary"]?.GetValueKind() == JsonValueKind.True;
            return new JsonObject { ["status"] = (int)response.StatusCode, ["body"] = binary ? Convert.ToBase64String(bytes) : Encoding.UTF8.GetString(bytes), ["headers"] = headers };
        }
        catch (OperationCanceledException) { throw new PluginException($"{uri.Host} didn't answer within {seconds:0} seconds."); }
        catch (HttpRequestException ex) { throw new PluginException($"Couldn't reach {uri.Host}: {ex.Message}"); }
    }

    // ---- The log ------------------------------------------------------------------------------

    public void Log(string id, string level, string message)
    {
        var line = $"{DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)} [{id}] {level}: {message.ReplaceLineEndings(" ")}";
        lock (_data)
        {
            _log.AddLast(line);
            while (_log.Count > MaxLogLines) _log.RemoveFirst();
            try
            {
                Directory.CreateDirectory(_dataFolder);
                if (File.Exists(LogPath) && new FileInfo(LogPath).Length > MaxLogBytes)
                    File.WriteAllLines(LogPath, File.ReadLines(LogPath).TakeLast(1000)); // keep it small
                File.AppendAllText(LogPath, line + Environment.NewLine);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Trace.WriteLine(line); }
        }
    }

    public void Dispose()
    {
        Raise("app.quit", []);
        lock (_data)
        {
            foreach (var timer in _timers.Values) timer.Dispose();
            _timers.Clear();
        }
        PluginRuntime[] running;
        lock (_lock)
        {
            running = [.. _running.Values];
            _running.Clear();
            _live = [];
        }
        // Together, so quitting waits at most one plugin's grace period, not the sum of them.
        Parallel.ForEach(running, runtime => runtime.Dispose());
    }

    /// <summary>A JSON number as a double, whatever type backs the node (GetValue&lt;double&gt; fails on a long).</summary>
    internal static double AsDouble(JsonValue value) =>
        double.Parse(value.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture);
}
