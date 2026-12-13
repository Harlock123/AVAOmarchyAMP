using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmarchyAmp.Core.Plugins;

/// <summary>A setting a plugin asks for (a URL, a token); the user fills it in.</summary>
public sealed record PluginField(string Key, string Label, bool Secret);

/// <summary>
/// What a plugin is, in the shape of cliamp's manifest: id, name, version, description,
/// permissions, fields, and what runs. A Lua plugin is a folder with <c>plugin.json</c> and
/// <c>main.lua</c>. A WebAssembly plugin is either a single <c>&lt;id&gt;.wasm</c> carrying its
/// manifest in a custom section named <c>cliamp</c> (as cliamp builds and installs them), or a
/// folder whose <c>plugin.json</c> says <c>"runtime": "wasm"</c> beside a <c>.wasm</c> (or
/// <c>.wat</c>) file.
/// </summary>
public sealed record PluginManifest(string Id, string Name, string Version, string Description, IReadOnlyList<string> Permissions,
    IReadOnlyList<PluginField> Fields, string Runtime, string MainPath, string Folder)
{
    public const string Lua = "lua";
    public const string Wasm = "wasm";

    /// <summary>The events it's sent; null means all of them (Lua plugins pick theirs in code).</summary>
    public IReadOnlyList<string>? Events { get; init; }

    /// <summary>The commands its manifest lists (WebAssembly; a Lua plugin registers its own).</summary>
    public IReadOnlyList<string> DeclaredCommands { get; init; } = [];

    /// <summary>A lone .wasm file rather than a folder: its fingerprint is the file's.</summary>
    public bool SingleFile { get; init; }

    /// <summary>The permissions it asks for that this player has.</summary>
    public IReadOnlyList<string> Offered => Permissions.Where(KnownPermissions.ContainsKey).ToList();

    /// <summary>cliamp permissions it asks for that this player doesn't have: those parts of it won't work.</summary>
    public IReadOnlyList<string> NotOffered => Permissions.Where(p => !KnownPermissions.ContainsKey(p)).ToList();

    /// <summary>"Lua" or "WebAssembly".</summary>
    public string RuntimeName => Runtime == Wasm ? "WebAssembly" : "Lua";

    /// <summary>What a plugin may be allowed to do beyond reading the player and talking to the user.</summary>
    public static IReadOnlyDictionary<string, string> KnownPermissions { get; } = new Dictionary<string, string>
    {
        ["control"] = "control playback, the playlist and settings",
        ["http"] = "use the internet",
        ["notify"] = "show desktop notifications",
    };

    /// <summary>cliamp's permissions (ABI 1). A WebAssembly plugin may ask for these; only <see cref="KnownPermissions"/> are granted.</summary>
    public static IReadOnlySet<string> CliampPermissions { get; } = new HashSet<string>(
        "control keymap ui layout image http websocket fs exec notify credentials library provider browser catalog telegram".Split(' '));

    /// <summary>The events a WebAssembly plugin can subscribe to: cliamp's, and the station title this player adds.</summary>
    public static IReadOnlySet<string> WasmEvents { get; } = new HashSet<string>(
        "app.start app.quit playback.state playback.stop track.change track.scrobble queue.change queue.end player.seek player.volume player.mode player.eq stream.title".Split(' '));

    /// <summary>cliamp's limit on a hook plugin's file.</summary>
    public const int MaxWasmBytes = 8 << 20;
    private const int MaxManifestBytes = 64 << 10;

    private static readonly Regex IdPattern = new("^[a-z0-9][a-z0-9_-]{0,62}$", RegexOptions.CultureInvariant);

    /// <summary>Whether <paramref name="id"/> can name a plugin (and a file, and a settings key).</summary>
    public static bool IsId(string id) => IdPattern.IsMatch(id);

    /// <summary>Reads a plugin folder's <c>plugin.json</c>; the folder's name is the plugin's id.</summary>
    /// <exception cref="PluginException">It's missing, malformed, or asks for something unknown.</exception>
    public static PluginManifest Load(string folder)
    {
        var id = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
        if (!IsId(id)) throw new PluginException($"“{id}” isn't a plugin id: use lowercase letters, digits, - and _.");
        var path = Path.Combine(folder, "plugin.json");
        if (!File.Exists(path)) throw new PluginException("It has no plugin.json.");

        JsonObject json;
        try { json = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new PluginException("plugin.json must be a JSON object."); }
        catch (JsonException ex) { throw new PluginException($"plugin.json isn't valid JSON: {ex.Message}"); }
        if (Str(json, "id") is { } declared && declared != id) throw new PluginException($"plugin.json says its id is “{declared}”, but its folder is “{id}”.");

        var runtime = Str(json, "runtime") ?? (json["abi"] is not null ? Wasm : Lua);
        if (runtime is not (Lua or Wasm)) throw new PluginException($"“{runtime}” plugins aren't supported: use \"lua\" or \"wasm\".");
        var main = Path.GetFullPath(Path.Combine(folder, Str(json, "main") ?? (runtime == Lua ? "main.lua" : id + ".wasm")));
        if (!main.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)) + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw new PluginException("Its main file must be inside its folder.");
        if (!File.Exists(main)) throw new PluginException($"Its {(runtime == Lua ? "script" : "module")} {Path.GetFileName(main)} is missing.");
        if (runtime == Wasm && !main.EndsWith(".wasm", StringComparison.OrdinalIgnoreCase) && !main.EndsWith(".wat", StringComparison.OrdinalIgnoreCase))
            throw new PluginException("A WebAssembly plugin's main file must be a .wasm or a .wat.");
        return FromJson(json, id, runtime, main, folder, singleFile: false);
    }

    /// <summary>
    /// Reads a cliamp plugin: <c>&lt;id&gt;.wasm</c> with its manifest in the custom section
    /// <c>cliamp</c> (what <c>cliamp plugins build</c> writes).
    /// </summary>
    public static PluginManifest LoadWasmFile(string path)
    {
        var id = Path.GetFileNameWithoutExtension(path);
        if (!IsId(id)) throw new PluginException($"“{id}” isn't a plugin id: use lowercase letters, digits, - and _.");
        var length = new FileInfo(path).Length;
        if (length > MaxWasmBytes) throw new PluginException($"It's {length / (1 << 20)} MB; a plugin may be at most 8 MB.");
        var section = CustomSection(File.ReadAllBytes(path), "cliamp")
                      ?? throw new PluginException("It has no manifest: build it with “cliamp plugins build”, or put a plugin.json beside it in a folder of its own.");
        JsonObject json;
        try { json = JsonNode.Parse(section) as JsonObject ?? throw new PluginException("Its manifest must be a JSON object."); }
        catch (JsonException ex) { throw new PluginException($"Its manifest isn't valid JSON: {ex.Message}"); }
        if (Str(json, "id") is { } declared && declared != id) throw new PluginException($"Its manifest says its id is “{declared}”, but the file is {id}.wasm.");
        return FromJson(json, id, Wasm, Path.GetFullPath(path), Path.GetDirectoryName(Path.GetFullPath(path))!, singleFile: true);
    }

    private static string? Str(JsonObject json, string key) => json[key]?.GetValueKind() == JsonValueKind.String ? json[key]!.GetValue<string>() : null;

    private static IReadOnlyList<string> Strings(JsonObject json, string key) =>
        (json[key] as JsonArray ?? []).Select(p => p?.GetValueKind() == JsonValueKind.String ? p.GetValue<string>() : p?.ToJsonString() ?? "").ToList();

    private static PluginManifest FromJson(JsonObject json, string id, string runtime, string main, string folder, bool singleFile)
    {
        var permissions = Strings(json, "permissions");
        if (permissions.Distinct().Count() != permissions.Count) throw new PluginException("It lists a permission twice.");
        // Lua plugins are this player's own: only its permissions. WebAssembly ones may ask for any of cliamp's.
        var allowed = runtime == Wasm ? CliampPermissions : KnownPermissions.Keys.ToHashSet();
        if (permissions.FirstOrDefault(p => !allowed.Contains(p)) is { } unknown)
            throw new PluginException($"It asks for the “{unknown}” permission, which this player doesn't have ({string.Join(", ", KnownPermissions.Keys)}).");

        var fields = (json["fields"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(f => new PluginField(f["key"]?.ToString() ?? "", f["label"]?.ToString() ?? f["key"]?.ToString() ?? "", f["secret"]?.GetValueKind() == JsonValueKind.True))
            .Where(f => f.Key.Length > 0)
            .ToList();

        IReadOnlyList<string>? events = null;
        IReadOnlyList<string> commands = [];
        if (runtime == Wasm)
        {
            if (json["abi"] is not JsonValue abi || abi.ToJsonString() != "1")
                throw new PluginException($"It's built for plugin ABI {json["abi"]?.ToJsonString() ?? "(none)"}; this player runs ABI 1.");
            if (json["visualizer"]?.GetValueKind() == JsonValueKind.True) throw new PluginException("It's a visualizer plugin; this player runs hook plugins only.");
            if (json["provider"] is JsonObject) throw new PluginException("It's a music provider plugin; this player runs hook plugins only.");
            events = Strings(json, "events");
            if (events.FirstOrDefault(e => !WasmEvents.Contains(e)) is { } badEvent) throw new PluginException($"It asks for the event “{badEvent}”, which doesn't exist.");
            if (events.Distinct().Count() != events.Count) throw new PluginException("It lists an event twice.");
            commands = Strings(json, "commands");
            if (commands.FirstOrDefault(c => !IsId(c)) is { } badCommand) throw new PluginException($"“{badCommand}” isn't a command name: use lowercase letters, digits, - and _.");
            if (commands.Distinct().Count() != commands.Count) throw new PluginException("It lists a command twice.");
        }

        return new PluginManifest(id, Str(json, "name") ?? id, Str(json, "version") ?? "", Str(json, "description") ?? "", permissions, fields, runtime, main, folder)
        {
            Events = events,
            DeclaredCommands = commands,
            SingleFile = singleFile,
        };
    }

    /// <summary>The bytes of the first custom section called <paramref name="name"/> in a WebAssembly module, or null.</summary>
    /// <exception cref="PluginException">It isn't a WebAssembly module.</exception>
    public static byte[]? CustomSection(byte[] module, string name)
    {
        if (module.Length < 8 || module[0] != 0 || module[1] != (byte)'a' || module[2] != (byte)'s' || module[3] != (byte)'m')
            throw new PluginException("It isn't a WebAssembly module.");
        if (module[4] != 1 || module[5] != 0 || module[6] != 0 || module[7] != 0) throw new PluginException("It's a WebAssembly component, not a module.");
        var at = 8;
        while (at < module.Length)
        {
            var id = module[at++];
            var size = (int)Leb(module, ref at);
            if (size < 0 || at + size > module.Length) throw new PluginException("It's a damaged WebAssembly module.");
            var end = at + size;
            if (id == 0)
            {
                var nameAt = at;
                var nameLength = (int)Leb(module, ref nameAt);
                if (nameLength >= 0 && nameAt + nameLength <= end && Encoding.UTF8.GetString(module, nameAt, nameLength) == name)
                {
                    var body = module.AsSpan(nameAt + nameLength, end - nameAt - nameLength);
                    if (body.Length > MaxManifestBytes) throw new PluginException("Its manifest is over 64 KB.");
                    return body.ToArray();
                }
            }
            at = end;
        }
        return null;
    }

    private static long Leb(byte[] bytes, ref int at)
    {
        long result = 0;
        for (var shift = 0; shift < 35; shift += 7)
        {
            if (at >= bytes.Length) return -1;
            var b = bytes[at++];
            result |= (long)(b & 0x7f) << shift;
            if (b < 0x80) return result;
        }
        return -1;
    }

    /// <summary>
    /// A hash of what runs: for a folder, plugin.json and every .lua, .wasm and .wat file in it;
    /// for a single .wasm, the file. Approving a plugin approves exactly this, and any change asks again.
    /// </summary>
    public string Fingerprint()
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        IEnumerable<string> files = SingleFile ? [MainPath]
            : Directory.EnumerateFiles(Folder, "*", SearchOption.AllDirectories)
                .Where(f => Path.GetFileName(f) == "plugin.json" || Path.GetExtension(f).ToLowerInvariant() is ".lua" or ".wasm" or ".wat")
                .OrderBy(f => f, StringComparer.Ordinal);
        foreach (var file in files)
        {
            sha.AppendData(Encoding.UTF8.GetBytes((SingleFile ? Path.GetFileName(file) : Path.GetRelativePath(Folder, file).Replace('\\', '/')) + "\n"));
            sha.AppendData(File.ReadAllBytes(file));
        }
        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }
}

/// <summary>A plugin did something wrong, or asked for something it may not. The message is for the user (and the plugin).</summary>
public sealed class PluginException(string message) : Exception(message);

/// <summary>What the user decided about one plugin: on or off, what was approved, and its settings.</summary>
public sealed record PluginSetting
{
    public string Id { get; init; } = "";
    public bool Enabled { get; init; }
    /// <summary>The <see cref="PluginManifest.Fingerprint"/> approved when it was turned on.</summary>
    public string? Approved { get; init; }
    public IReadOnlyDictionary<string, string> Config { get; init; } = new Dictionary<string, string>();
}
