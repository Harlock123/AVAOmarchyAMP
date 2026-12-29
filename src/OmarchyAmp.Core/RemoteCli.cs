using System.Text.Json.Nodes;

namespace OmarchyAmp.Core;

/// <summary>
/// The control CLI: <c>AVAOmarchyAMP play</c>, <c>status</c>, <c>volume +5</c>... sent to the
/// running player, its answer printed. Exit codes: 0 done, 1 the player said no, 2 a mistake
/// in the command, 3 no player running.
/// </summary>
public static class RemoteCli
{
    public const int Ok = 0, Refused = 1, Usage = 2, NotRunning = 3;

    /// <summary>The commands, as typed; anything else on the command line is a file or address to play.</summary>
    public static IReadOnlyList<string> Commands { get; } =
    [
        "play", "pause", "toggle", "stop", "next", "prev", "previous", "status", "volume", "seek", "speed",
        "shuffle", "repeat", "mono", "eq", "theme", "vis", "queue", "open", "clear", "playlist", "download", "plugins", "quit",
    ];

    private static readonly string[] HelpWords = ["help", "--help", "-h", "-?", "/?"];
    private static readonly string[] VersionWords = ["version", "--version", "-v"];

    /// <summary>True when the command line is a control command (or help or version) rather than files to open.</summary>
    public static bool IsCommand(IReadOnlyList<string> args) =>
        args.Count > 0 && (Commands.Contains(args[0].ToLowerInvariant()) || HelpWords.Contains(args[0].ToLowerInvariant()) || VersionWords.Contains(args[0].ToLowerInvariant()));

    public static string Help(string version) => $$"""
        AVAOmarchyAMP {{version}}: a Winamp-style music player.

        Usage:
          AVAOmarchyAMP [FILES, FOLDERS, PLAYLISTS OR ADDRESSES...]
              Start the player (or, if it's running, hand it these to play).
          AVAOmarchyAMP COMMAND [ARGS] [--json]
              Control the running player.

        Commands:
          play [N]              Play (or resume); with N, the playlist's track N
          pause                 Pause, or resume if paused
          toggle                Play or pause
          stop                  Stop
          next, prev            Next or previous track (or station)
          status                What's playing, where, and the switches
          volume [N|+N|-N]      Set the volume in percent, or change it by N
          seek T|+S|-S          Go to T (90, 1:30) or move S seconds
          speed X|reset         Speed 0.25 to 2 (pitch kept)
          shuffle [on|off|toggle]
          repeat [off|all|one|cycle]
          mono [on|off|toggle]
          eq [PRESET|on|off|list]
          theme [NAME|next|list]
          vis [NAME|next|list]  Visualizer: bars, scope, mirror, columns, flame,
                                matrix, retro, pulse, heartbeat, fireworks,
                                nightrider, starfield, spectrogram, terrain,
                                tunnel, meters, kaleidoscope, plasma, lava,
                                skyline, particles, rain, invaders or off
          vis popout [NAME]     Open a visualizer in its own window (up to 8)
          vis close             Close the visualizer windows
          queue PATH|URL...     Add to the playlist
          open PATH|URL...      Add to the playlist and play the first now
          clear                 Empty the playlist
          playlist              List the playlist (the playing track marked)
          download [N...|all]   Save playlist tracks to play offline (default:
                                the current one)
          download folder [PATH]  Where downloads go, or change it
          plugins [list]        The plugins, and whether each is on
          plugins enable|disable ID
          plugins call ID COMMAND [ARGS]
          plugins set ID KEY VALUE
          plugins reload|logs [ID]|folder
          quit                  Close the player and its visualizer windows
          help, version
          install-desktop       Linux: add the player to the app launcher, with its
                                icon (~/.local/share/applications); again after
                                moving it
          uninstall-desktop     Linux: take it out again

        --json prints the player's answer as JSON. Exit codes: 0 done, 1 refused,
        2 a mistake in the command, 3 the player isn't running.
        """;

    /// <summary>Runs one command line against the player at <paramref name="socketPath"/> (the default if null).</summary>
    public static async Task<int> RunAsync(IReadOnlyList<string> argv, TextWriter output, TextWriter errors, string version, string? socketPath = null)
    {
        var json = argv.Any(a => a == "--json");
        var args = argv.Where(a => a != "--json").ToList();
        var command = args.Count > 0 ? args[0].ToLowerInvariant() : "help";

        if (HelpWords.Contains(command)) { await output.WriteLineAsync(Help(version)); return Ok; }
        if (VersionWords.Contains(command)) { await output.WriteLineAsync($"AVAOmarchyAMP {version}"); return Ok; }
        if (command == "previous") command = "prev";

        var rest = args.Skip(1).ToList();
        if (command is "queue" or "open")
        {
            if (rest.Count == 0) return await Fail(errors, $"{command} needs files, folders or addresses.", Usage);
            var resolved = new List<string>();
            foreach (var item in rest)
            {
                if (PlaylistFiles.IsUrl(item)) { resolved.Add(item); continue; }
                var full = Path.GetFullPath(item);
                if (!File.Exists(full) && !Directory.Exists(full)) return await Fail(errors, $"There's no file or folder called {item}.", Usage);
                resolved.Add(full);
            }
            rest = resolved;
        }

        RemoteResponse response;
        try
        {
            response = await RemoteControl.SendAsync(new RemoteRequest(command, rest), socketPath);
        }
        catch (RemoteException ex)
        {
            return await Fail(errors, ex.Message, ex.Message == RemoteControl.NotRunning ? NotRunning : Refused);
        }

        if (json)
        {
            await output.WriteLineAsync(response.ToJson());
            return response.Ok ? Ok : Refused;
        }
        if (!response.Ok) return await Fail(errors, response.Message ?? "The player said no.", Refused);

        if (command == "status" && response.State is { } state) await output.WriteLineAsync(RemoteStatus.Format(state));
        else if (response.Items is { } items) foreach (var line in Lines(command, items)) await output.WriteLineAsync(line);
        else if (response.Message is { Length: > 0 } message) await output.WriteLineAsync(message);
        return Ok;
    }

    private static IEnumerable<string> Lines(string command, JsonArray items)
    {
        if (command == "plugins" && items.FirstOrDefault() is JsonObject)
        {
            var idWidth = items.OfType<JsonObject>().Max(p => p["id"]?.ToString().Length ?? 0);
            foreach (var p in items.OfType<JsonObject>())
            {
                var state = p["state"]?.ToString() ?? "";
                var mark = state == "running" ? "\u25cf" : "\u25cb";
                var version = (p["version"] is { } v ? $" {v}" : "") + (p["runtime"]?.ToString() == "wasm" ? " (WebAssembly)" : "");
                yield return $"{mark} {(p["id"]?.ToString() ?? "").PadRight(idWidth)}  {state,-8}  {p["name"]}{version}";
                if (p["description"] is { } d) yield return $"  {"".PadRight(idWidth)}  {"",-8}  {d}";
                if (p["commands"] is JsonArray c && c.Count > 0) yield return $"  {"".PadRight(idWidth)}  {"",-8}  commands: {string.Join(", ", c)}";
                if (p["problem"] is { } problem) yield return $"  {"".PadRight(idWidth)}  {"",-8}  ! {problem}";
            }
            yield break;
        }
        if (command != "playlist")
        {
            foreach (var item in items) yield return item?.ToString() ?? "";
            yield break;
        }
        if (items.Count == 0) { yield return "The playlist is empty."; yield break; }
        var width = items.Count.ToString(System.Globalization.CultureInfo.InvariantCulture).Length;
        foreach (var node in items.OfType<JsonObject>())
        {
            var number = node["number"]?.GetValue<int>() ?? 0;
            var current = node["current"]?.GetValue<bool>() == true ? "▶" : " ";
            var length = node["duration"] is JsonValue d ? "  " + RemoteStatus.Clock(d.GetValue<double>()) : "";
            var saved = node["downloaded"] is not null ? "  \u2713 downloaded" : "";
            yield return $"{current} {number.ToString().PadLeft(width)}. {node["title"]}{length}{saved}";
        }
    }

    private static async Task<int> Fail(TextWriter errors, string message, int code)
    {
        await errors.WriteLineAsync($"AVAOmarchyAMP: {message}");
        return code;
    }
}
