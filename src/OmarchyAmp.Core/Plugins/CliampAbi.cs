using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmarchyAmp.Core.Plugins;

/// <summary>
/// cliamp's plugin ABI 1, as a WebAssembly plugin speaks it, translated to and from this player's
/// host calls and events: cliamp's method names (<c>player.next</c>, <c>player.set_volume</c>…), its
/// shapes (volume in dB, repeat as <c>Off</c>/<c>All</c>/<c>One</c>, whole-second durations, a
/// track's <c>path</c> and <c>stream</c>), and its results (<c>true</c> for a change that worked).
/// Calls needing a permission this player doesn't have (keymap, ui, fs, exec…) fail with a clear
/// error, as cliamp's own do when a service isn't there.
/// </summary>
public static class CliampAbi
{
    /// <summary>The volume cliamp reports for silence (its scale is dB; 0 dB is full).</summary>
    public const double SilentDb = -60;

    /// <summary>Calls whose null answer means "nothing" rather than "done".</summary>
    private static readonly HashSet<string> Reads = ["store.get", "track.get", "audio.get", "config"];

    /// <summary>cliamp services and the permission each needs, for those this player doesn't offer.</summary>
    private static readonly (string Prefix, string Permission)[] NotOffered =
    [
        ("keymap.", "keymap"), ("ui.select", "ui"), ("ui.screen", "ui"), ("ui.form", "ui"), ("ui.confirm", "ui"), ("vis.set", "ui"),
        ("layout.", "layout"), ("image.", "image"), ("browser.", "browser"), ("library.", "library"), ("fs.", "fs"), ("exec.", "exec"),
        ("websocket.", "websocket"), ("credentials.", "credentials"), ("telegram.", "telegram"), ("catalog.", "catalog"), ("provider.", "provider"),
    ];

    /// <summary>One host call from a WebAssembly plugin.</summary>
    public static JsonNode? Call(PluginHost host, PluginRuntime plugin, string method, JsonObject args)
    {
        if (NotOffered.FirstOrDefault(n => method.StartsWith(n.Prefix, StringComparison.Ordinal)) is { Prefix: not null } missing)
            throw new PluginException($"{method} isn't available in this player: it has no “{missing.Permission}” permission.");

        JsonNode? Control(string command, params string[] words)
        {
            host.Call(plugin, "control", new JsonObject { ["command"] = command, ["args"] = new JsonArray(words.Select(w => (JsonNode?)JsonValue.Create(w)).ToArray()) });
            return true;
        }
        double Number(string key) => args[key] is JsonValue v && v.GetValueKind() == JsonValueKind.Number ? PluginHost.AsDouble(v)
            : throw new PluginException($"{method} needs a number “{key}”.");
        static string Invariant(double d) => d.ToString("0.###", CultureInfo.InvariantCulture);

        switch (method)
        {
            case "player.get":
                return Player(host.Call(plugin, "player.get", []) as JsonObject ?? []);
            case "track.get":
                return host.Call(plugin, "track.get", []) is JsonObject track ? Track(track) : null;
            case "queue.get":
            {
                var items = Queue(host, plugin);
                var index = items.FindIndex(i => i["current"]?.GetValueKind() == JsonValueKind.True);
                return new JsonObject { ["count"] = items.Count, ["index"] = index, ["has_next"] = index >= 0 && index < items.Count - 1 };
            }
            case "queue.list":
                return new JsonArray(Queue(host, plugin).Select((item, i) =>
                {
                    var entry = Track(item);
                    entry["index"] = i;
                    entry["queued"] = false;
                    return (JsonNode?)entry;
                }).ToArray());
            case "audio.get":
                return null; // what cliamp answers before its first analysis: there's no snapshot for plugins here
            case "player.next": return Control("next");
            case "player.prev": return Control("prev");
            case "player.play_pause": return Control("toggle");
            case "player.stop": return Control("stop");
            case "player.toggle_mono": return Control("mono", "toggle");
            case "player.set_volume":
                return Control("volume", Invariant(Percent(Math.Min(6, Number("db")))));
            case "player.seek":
                // cliamp's seek moves by an offset.
                var by = Number("seconds");
                return Control("seek", (by < 0 ? "-" : "+") + Invariant(Math.Abs(by)));
            case "player.set_speed":
                return Control("speed", Invariant(Math.Clamp(Number("ratio"), 0.25, 2)));
            case "player.set_eq_preset":
                if (args["bands"] is not null) throw new PluginException("player.set_eq_preset with your own bands isn't available in this player; give just the preset's name.");
                return Control("eq", args["name"]?.ToString() ?? throw new PluginException("player.set_eq_preset needs “name”."));
            case "queue.add":
                var path = args["path"]?.ToString() is { Length: > 0 } p ? p
                    : (args["track"] as JsonObject)?["path"]?.ToString() is { Length: > 0 } tp ? tp
                    : throw new PluginException("queue.add needs “path” or a “track” with a path.");
                return Control("queue", path);
            case "queue.jump":
                var at = (int)Number("index");
                if (at < 0) throw new PluginException("queue.jump needs an index from 0.");
                return Control("play", (at + 1).ToString(CultureInfo.InvariantCulture));
            case "player.set_eq_band" or "player.set_stream_title" or "queue.remove" or "queue.move" or "publish" or "theme.get" or "vis.list":
                throw new PluginException($"{method} isn't available in this player.");
            case var ipc when ipc.StartsWith("ipc.", StringComparison.Ordinal):
                throw new PluginException($"{method} isn't available in this player.");
            default:
                var answer = host.Call(plugin, method, args);
                return answer ?? (Reads.Contains(method) ? null : true);
        }
    }

    private static List<JsonObject> Queue(PluginHost host, PluginRuntime plugin) =>
        (host.Call(plugin, "queue.get", []) as JsonArray ?? []).OfType<JsonObject>().ToList();

    /// <summary>An event's payload in cliamp's shape (this player's own fields stay alongside).</summary>
    public static JsonObject Event(string name, JsonObject payload)
    {
        switch (name)
        {
            case "track.change" or "track.scrobble" or "queue.end":
                return Track(payload);
            case "playback.state":
                payload["status"] = Status(payload["status"]?.ToString());
                if (payload["track"] is JsonObject track) payload["track"] = Track(track);
                payload["stream_title"] ??= "";
                return payload;
            case "player.volume":
                if (payload["volume"] is JsonValue v && v.GetValueKind() == JsonValueKind.Number) payload["db"] = Db(PluginHost.AsDouble(v));
                return payload;
            case "player.mode":
                payload["repeat"] = Repeat(payload["repeat"]?.ToString());
                return payload;
            default:
                return payload;
        }
    }

    /// <summary>This player's track (or playlist entry) as cliamp's: path, stream, whole seconds.</summary>
    internal static JsonObject Track(JsonObject ours)
    {
        var t = (JsonObject)ours.DeepClone();
        var name = t["name"]?.ToString() ?? t["title"]?.ToString() ?? "";
        if (t["artist"] is null)
        {
            var dash = name.IndexOf(" - ", StringComparison.Ordinal);
            if (dash > 0)
            {
                t["artist"] = name[..dash];
                t["title"] = name[(dash + 3)..];
            }
        }
        t["title"] ??= name;
        t["artist"] ??= "";
        t["album"] ??= "";
        t["genre"] ??= "";
        t["year"] ??= 0;
        var url = t["url"]?.ToString();
        t["path"] ??= url ?? "";
        t["stream"] = url is not null;
        t["live"] ??= false;
        // cliamp's durations are whole seconds (its SDK's structs use int); a fraction wouldn't decode.
        t["duration"] = t["duration"] is JsonValue d && d.GetValueKind() == JsonValueKind.Number ? (int)Math.Round(PluginHost.AsDouble(d)) : 0;
        if (t["played_secs"] is JsonValue s && s.GetValueKind() == JsonValueKind.Number) t["played_secs"] = (int)Math.Round(PluginHost.AsDouble(s));
        if (t["number"] is JsonValue n && t["track_number"] is null) t["track_number"] = n.DeepClone();
        t["album_art_url"] ??= "";
        return t;
    }

    /// <summary>The control CLI's state as cliamp's player.get.</summary>
    internal static JsonObject Player(JsonObject state) => new()
    {
        ["status"] = Status(state["state"]?.ToString()),
        ["position"] = state["position"]?.DeepClone() ?? 0,
        ["duration"] = state["duration"]?.DeepClone() ?? 0,
        ["volume"] = state["volume"] is JsonValue v && v.GetValueKind() == JsonValueKind.Number ? Db(PluginHost.AsDouble(v)) : 0,
        ["speed"] = state["speed"]?.DeepClone() ?? 1,
        ["mono"] = state["mono"]?.DeepClone() ?? false,
        ["shuffle"] = state["shuffle"]?.DeepClone() ?? false,
        ["repeat"] = Repeat(state["repeat"]?.ToString()),
        ["eq_bands"] = state["eq_bands"]?.DeepClone() ?? new JsonArray(Enumerable.Repeat(0, 10).Select(z => (JsonNode?)z).ToArray()),
        ["stream_title"] = state["stream_title"]?.DeepClone() ?? "",
    };

    /// <summary>playing, paused or stopped (this player's "starting" counts as playing).</summary>
    private static string Status(string? ours) => ours switch { "playing" or "starting" => "playing", "paused" => "paused", _ => "stopped" };

    private static string Repeat(string? ours) => ours switch { "all" => "All", "one" => "One", _ => "Off" };

    /// <summary>A volume in percent as cliamp's dB (0 dB is full; silence is <see cref="SilentDb"/>).</summary>
    public static double Db(double percent) => percent <= 0 ? SilentDb : Math.Max(SilentDb, Math.Round(20 * Math.Log10(Math.Min(percent, 100) / 100), 1));

    /// <summary>cliamp's dB as a volume in percent.</summary>
    public static double Percent(double db) => db <= SilentDb ? 0 : Math.Clamp(Math.Round(100 * Math.Pow(10, db / 20)), 0, 100);
}
