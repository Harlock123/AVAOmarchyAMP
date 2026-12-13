using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmarchyAmp.Core.Plugins;

/// <summary>A setting a plugin asks for (a URL, a token); the user fills it in.</summary>
public sealed record PluginField(string Key, string Label, bool Secret);

/// <summary>
/// A plugin folder's <c>plugin.json</c>, in the shape of cliamp's manifest: id, name, version,
/// description, permissions, fields, and (for Lua) the script to run.
/// </summary>
public sealed record PluginManifest(string Id, string Name, string Version, string Description, IReadOnlyList<string> Permissions,
    IReadOnlyList<PluginField> Fields, string Runtime, string MainPath, string Folder)
{
    /// <summary>What a plugin may be allowed to do beyond reading the player and talking to the user.</summary>
    public static IReadOnlyDictionary<string, string> KnownPermissions { get; } = new Dictionary<string, string>
    {
        ["control"] = "control playback, the playlist and settings",
        ["http"] = "use the internet",
        ["notify"] = "show desktop notifications",
    };

    private static readonly Regex IdPattern = new("^[a-z0-9][a-z0-9_-]{0,62}$", RegexOptions.CultureInvariant);

    /// <summary>Reads <c>plugin.json</c> in <paramref name="folder"/>; the folder's name is the plugin's id.</summary>
    /// <exception cref="PluginException">It's missing, malformed, or asks for something unknown.</exception>
    public static PluginManifest Load(string folder)
    {
        var id = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
        if (!IdPattern.IsMatch(id)) throw new PluginException($"“{id}” isn't a plugin id: use lowercase letters, digits, - and _.");
        var path = Path.Combine(folder, "plugin.json");
        if (!File.Exists(path)) throw new PluginException("It has no plugin.json.");

        JsonObject json;
        try { json = JsonNode.Parse(File.ReadAllText(path)) as JsonObject ?? throw new PluginException("plugin.json must be a JSON object."); }
        catch (JsonException ex) { throw new PluginException($"plugin.json isn't valid JSON: {ex.Message}"); }

        string? Str(string key) => json[key]?.GetValueKind() == JsonValueKind.String ? json[key]!.GetValue<string>() : null;
        if (Str("id") is { } declared && declared != id) throw new PluginException($"plugin.json says its id is “{declared}”, but its folder is “{id}”.");

        var runtime = Str("runtime") ?? "lua";
        if (runtime != "lua") throw new PluginException($"“{runtime}” plugins aren't supported; only Lua is, so far.");
        var main = Path.GetFullPath(Path.Combine(folder, Str("main") ?? "main.lua"));
        if (!main.StartsWith(Path.GetFullPath(folder), StringComparison.Ordinal)) throw new PluginException("Its main script must be inside its folder.");
        if (!File.Exists(main)) throw new PluginException($"Its script {Path.GetFileName(main)} is missing.");

        var permissions = (json["permissions"] as JsonArray ?? []).Select(p => p?.ToString() ?? "").Distinct().ToList();
        if (permissions.FirstOrDefault(p => !KnownPermissions.ContainsKey(p)) is { } unknown)
            throw new PluginException($"It asks for the “{unknown}” permission, which this player doesn't have ({string.Join(", ", KnownPermissions.Keys)}).");

        var fields = (json["fields"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(f => new PluginField(f["key"]?.ToString() ?? "", f["label"]?.ToString() ?? f["key"]?.ToString() ?? "", f["secret"]?.GetValueKind() == JsonValueKind.True))
            .Where(f => f.Key.Length > 0)
            .ToList();

        return new PluginManifest(id, Str("name") ?? id, Str("version") ?? "", Str("description") ?? "", permissions, fields, runtime, main, folder);
    }

    /// <summary>
    /// A hash of plugin.json and every Lua file in the folder: approving a plugin approves exactly
    /// this, and any change asks again.
    /// </summary>
    public string Fingerprint()
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in Directory.EnumerateFiles(Folder, "*", SearchOption.AllDirectories)
                     .Where(f => Path.GetFileName(f) == "plugin.json" || f.EndsWith(".lua", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(f => f, StringComparer.Ordinal))
        {
            sha.AppendData(System.Text.Encoding.UTF8.GetBytes(Path.GetRelativePath(Folder, file).Replace('\\', '/') + "\n"));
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
