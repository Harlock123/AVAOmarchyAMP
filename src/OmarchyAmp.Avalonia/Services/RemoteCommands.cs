using System.Text.Json.Nodes;
using Avalonia.Threading;
using OmarchyAmp.Avalonia.Controls;
using OmarchyAmp.Avalonia.ViewModels;
using OmarchyAmp.Core;
using OmarchyAmp.Core.Plugins;

namespace OmarchyAmp.Avalonia.Services;

/// <summary>
/// Carries out the control CLI's commands on the player, on the UI thread, and answers with
/// what happened and the state after it.
/// </summary>
public sealed class RemoteCommands(MainViewModel vm)
{
    /// <summary>The plugins, for the <c>plugins</c> commands (null until the app starts them).</summary>
    public PluginHost? Plugins { get; set; }

    /// <summary>
    /// For <see cref="RemoteServer"/>: runs the request on the UI thread, except the plugins
    /// commands, which run off it (a starting plugin may itself ask the player something).
    /// <c>quit</c> is here, not in <see cref="Execute"/>, so that plugins can't close the player.
    /// </summary>
    public Task<RemoteResponse> HandleAsync(RemoteRequest request) =>
        request.Command == "plugins"
            ? Task.Run(() => PluginCommand(request.Args))
            : Dispatcher.UIThread.InvokeAsync(() => request.Command == "quit" ? Quit() : Execute(request)).GetTask();

    private RemoteResponse Quit()
    {
        DispatcherTimer.RunOnce(vm.Quit, TimeSpan.FromMilliseconds(200)); // once the answer has gone
        return new RemoteResponse(true, "Goodbye.");
    }

    // ---- plugins ------------------------------------------------------------------------------

    /// <summary><c>plugins [list|enable ID|disable ID|reload|call ID CMD ARGS|set ID KEY VALUE|logs [ID]|folder]</c>.</summary>
    public async Task<RemoteResponse> PluginCommand(IReadOnlyList<string> args)
    {
        if (Plugins is not { } host) return RemoteResponse.Error("Plugins haven't started yet.");
        var verb = args.Count > 0 ? args[0].ToLowerInvariant() : "list";
        string Arg(int i, string what) => args.Count > i ? args[i] : throw new RemoteException($"plugins {verb} needs {what}.");
        try
        {
            switch (verb)
            {
                case "list":
                    return new RemoteResponse(true, host.Plugins.Count == 0 ? $"No plugins in {host.Folder}." : null,
                        Items: host.Plugins.Count == 0 ? null : new JsonArray(host.Plugins.Select(p => (JsonNode)Describe(p)).ToArray()));
                case "enable":
                {
                    var info = host.Enable(Arg(1, "a plugin's id"));
                    var allowed = PermissionsText(info.Manifest!);
                    return info.State == PluginState.Running
                        ? new RemoteResponse(true, $"Turned on {info.Name}. {allowed}")
                        : RemoteResponse.Error($"{info.Name} didn't start: {info.Problem}");
                }
                case "disable":
                    return new RemoteResponse(true, $"Turned off {host.Disable(Arg(1, "a plugin's id")).Name}.");
                case "reload":
                    host.LoadAll();
                    var running = host.Plugins.Count(p => p.State == PluginState.Running);
                    var failed = host.Plugins.Where(p => p.State is PluginState.Failed or PluginState.NeedsApproval).Select(p => $"{p.Id} ({p.Problem})").ToList();
                    return new RemoteResponse(true, $"{MusicLibrary.Count(running, "plugin")} running." + (failed.Count > 0 ? $" Not started: {string.Join("; ", failed)}" : ""));
                case "call":
                {
                    var result = await host.RunCommandAsync(Arg(1, "a plugin's id"), Arg(2, "a command"), args.Skip(3).ToList());
                    var text = result switch
                    {
                        null => "Done.",
                        JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.String => v.GetValue<string>(),
                        _ => result.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }),
                    };
                    return new RemoteResponse(true, text);
                }
                case "set":
                {
                    var id = Arg(1, "a plugin's id");
                    var key = Arg(2, "a setting's name");
                    var info = host.Plugins.FirstOrDefault(p => p.Id == id) ?? throw new RemoteException($"There's no plugin called \u201c{id}\u201d.");
                    var fields = info.Manifest?.Fields ?? [];
                    var field = fields.FirstOrDefault(f => f.Key == key)
                                ?? throw new RemoteException(fields.Count == 0 ? $"{info.Name} has no settings." : $"{info.Name}'s settings are: {string.Join(", ", fields.Select(f => f.Key))}.");
                    host.SetConfig(id, key, string.Join(' ', args.Skip(3)));
                    return new RemoteResponse(true, $"Set {info.Name}'s {field.Label}.");
                }
                case "logs":
                    var lines = host.RecentLog(args.Count > 1 ? args[1] : null);
                    return new RemoteResponse(true, lines.Count == 0 ? "Nothing logged yet." : null,
                        Items: lines.Count == 0 ? null : new JsonArray(lines.TakeLast(50).Select(l => (JsonNode?)JsonValue.Create(l)).ToArray()));
                case "folder":
                    return new RemoteResponse(true, host.Folder);
                default:
                    return RemoteResponse.Error($"plugins takes list, enable, disable, reload, call, set, logs or folder, not \u201c{args[0]}\u201d.");
            }
        }
        catch (Exception ex) when (ex is PluginException or RemoteException)
        {
            return RemoteResponse.Error(ex.Message);
        }
    }

    /// <summary>"It may use the internet." and any cliamp permissions this player doesn't have.</summary>
    public static string PermissionsText(PluginManifest m)
    {
        var can = m.Offered.Select(p => PluginManifest.KnownPermissions[p]).ToList();
        var text = can.Count == 0 ? "It needs no permissions." : $"It may {string.Join(", ", can)}.";
        if (m.NotOffered.Count > 0)
            text += $" It also asks for {string.Join(", ", m.NotOffered)}, which this player doesn't have, so those parts of it won't work.";
        return text;
    }

    /// <summary>A plugin as <c>plugins list --json</c> shows it.</summary>
    public static JsonObject Describe(PluginInfo p)
    {
        var o = new JsonObject
        {
            ["id"] = p.Id, ["name"] = p.Name, ["state"] = p.State.ToString().ToLowerInvariant() switch { "needsapproval" => "changed", var x => x },
            ["enabled"] = p.Enabled,
        };
        if (p.Manifest is { } m)
        {
            if (m.Version.Length > 0) o["version"] = m.Version;
            if (m.Description.Length > 0) o["description"] = m.Description;
            o["runtime"] = m.Runtime;
            o["permissions"] = new JsonArray(m.Offered.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
            if (m.NotOffered.Count > 0) o["unavailable"] = new JsonArray(m.NotOffered.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
        }
        if (p.Commands.Count > 0) o["commands"] = new JsonArray(p.Commands.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
        if (p.Problem is { } problem) o["problem"] = problem;
        return o;
    }

    /// <summary>Runs one command (on the UI thread); a refusal comes back as an error answer.</summary>
    public RemoteResponse Execute(RemoteRequest request)
    {
        try { return Run(request); }
        catch (RemoteException ex) { return RemoteResponse.Error(ex.Message); }
    }

    private RemoteResponse Run(RemoteRequest request)
    {
        var args = request.Args;
        string? message = null;
        JsonArray? items = null;
        switch (request.Command)
        {
            case "status":
                break;
            case "plugins":
                return PluginCommand(args).GetAwaiter().GetResult();
            case "play":
                if (args.Count > 0)
                {
                    if (!int.TryParse(args[0], out var n) || n < 1 || n > vm.Tracks.Count)
                        throw new RemoteException(vm.Tracks.Count == 0 ? "The playlist is empty." : $"play takes a track number from 1 to {vm.Tracks.Count}, not “{args[0]}”.");
                    vm.PlayIndex(n - 1);
                }
                else vm.PlayCommand.Execute(null);
                break;
            case "pause": vm.PauseCommand.Execute(null); break;
            case "toggle": vm.PlayPauseCommand.Execute(null); break;
            case "stop": vm.StopCommand.Execute(null); break;
            case "next": vm.NextCommand.Execute(null); break;
            case "prev" or "previous": vm.PreviousCommand.Execute(null); break;
            case "volume":
                if (args.Count > 0) vm.Volume = RemoteArgs.Volume(args[0], vm.Volume);
                message = $"Volume {vm.Volume * 100:0}%";
                break;
            case "seek":
                if (args.Count == 0) throw new RemoteException("seek takes a time (90, 1:30) or seconds to move (+10, -10).");
                if (!vm.CanSeek) throw new RemoteException(vm.IsLive ? "A live stream can't seek." : "Nothing is playing.");
                var target = RemoteArgs.Seek(args[0], vm.Position.TotalSeconds);
                if (vm.Duration is { } length && target > length.TotalSeconds) throw new RemoteException($"The track is only {TimeText.Format(length)} long.");
                vm.SeekTo(TimeSpan.FromSeconds(target));
                message = $"At {RemoteStatus.Clock(target)}";
                break;
            case "speed":
                if (args.Count > 0) vm.Speed = RemoteArgs.Speed(args[0]);
                message = $"Speed {vm.Speed:0.00}×" + (vm.IsLive && vm.SpeedChanged ? " (this live stream plays at 1×)" : "");
                break;
            case "shuffle":
                vm.Shuffle = RemoteArgs.Switch(args, vm.Shuffle, "shuffle");
                message = $"Shuffle {(vm.Shuffle ? "on" : "off")}";
                break;
            case "repeat":
                vm.Repeat = RemoteArgs.Repeat(args, vm.Repeat);
                message = $"Repeat {vm.Repeat.ToString().ToLowerInvariant()}";
                break;
            case "mono":
                vm.Mono = RemoteArgs.Switch(args, vm.Mono, "mono");
                message = $"Mono {(vm.Mono ? "on" : "off")}";
                break;
            case "eq":
                message = Equalizer(args, ref items);
                break;
            case "theme":
                if (args.Count == 0) message = $"Theme: {vm.ThemeChoice}";
                else if (args[0].Equals("list", StringComparison.OrdinalIgnoreCase)) items = List(BuiltInThemes.Choices);
                else
                {
                    var choices = BuiltInThemes.Choices.ToList();
                    vm.ThemeChoice = args[0].Equals("next", StringComparison.OrdinalIgnoreCase)
                        ? choices[(choices.IndexOf(vm.ThemeChoice) + 1) % choices.Count]
                        : RemoteArgs.Choose(string.Join(' ', args), choices, "theme");
                    message = $"Theme: {vm.ThemeChoice}";
                }
                break;
            case "vis":
                if (args.Count > 0 && args[0].Equals("list", StringComparison.OrdinalIgnoreCase))
                {
                    items = List(Enum.GetNames<VisualizerMode>().Select(n => n.ToLowerInvariant()));
                    break;
                }
                if (args.Count > 0 && args[0].Equals("popout", StringComparison.OrdinalIgnoreCase))
                {
                    var popped = args.Count > 1
                        ? Enum.Parse<VisualizerMode>(RemoteArgs.Choose(args[1], Enum.GetNames<VisualizerMode>().Where(n => n != nameof(VisualizerMode.Off)).ToList(), "visualizer"))
                        : vm.VisualizerMode;
                    if (!vm.PopOutVisualizer(popped)) throw new RemoteException("No more visualizer windows can be opened.");
                    message = $"Popped out: {(popped == VisualizerMode.Off ? VisualizerMode.Bars : popped).ToString().ToLowerInvariant()}";
                    break;
                }
                if (args.Count > 0 && args[0].Equals("close", StringComparison.OrdinalIgnoreCase))
                {
                    vm.CloseVisualizers();
                    message = "Closed the visualizer windows.";
                    break;
                }
                if (args.Count > 0)
                    vm.VisualizerMode = args[0].Equals("next", StringComparison.OrdinalIgnoreCase)
                        ? VisualizerModes.Next(vm.VisualizerMode)
                        : Enum.Parse<VisualizerMode>(RemoteArgs.Choose(args[0], Enum.GetNames<VisualizerMode>(), "visualizer"));
                message = $"Visualizer: {vm.VisualizerMode.ToString().ToLowerInvariant()}";
                break;
            case "queue" or "open":
                if (args.Count == 0) throw new RemoteException($"{request.Command} needs files, folders or addresses.");
                var added = vm.AddPaths(args, playNow: request.Command == "open");
                if (added == 0) throw new RemoteException("Nothing in that can be played.");
                message = added == 1 ? "Added 1 track." : $"Added {added} tracks.";
                break;
            case "clear":
                vm.ClearPlaylistCommand.Execute(null);
                message = "The playlist is empty.";
                break;
            case "download":
                if (args.Count > 0 && args[0].Equals("folder", StringComparison.OrdinalIgnoreCase))
                {
                    if (args.Count > 1)
                    {
                        var folder = string.Join(' ', args.Skip(1));
                        if (!Path.IsPathRooted(folder)) throw new RemoteException("Give the folder's full path.");
                        vm.DownloadFolder = folder;
                    }
                    message = $"Downloads go to {vm.DownloadFolder}";
                    break;
                }
                IEnumerable<int> which;
                if (args.Count == 0)
                {
                    var current = vm.Tracks.ToList().FindIndex(t => t.IsCurrent);
                    which = current >= 0 ? [current] : vm.SelectedIndex >= 0 ? [vm.SelectedIndex] : throw new RemoteException("Nothing is playing: give the tracks' numbers (see playlist), or all.");
                }
                else if (args[0].Equals("all", StringComparison.OrdinalIgnoreCase)) which = Enumerable.Range(0, vm.Tracks.Count);
                else which = args.Select(a => int.TryParse(a, out var n) && n >= 1 && n <= vm.Tracks.Count ? n - 1
                    : throw new RemoteException($"“{a}” isn't a track number in the playlist (1 to {vm.Tracks.Count}).")).ToList();
                if (vm.Tracks.Count == 0) throw new RemoteException("The playlist is empty.");
                message = vm.DownloadTracks(which);
                break;
            case "playlist":
                items = new JsonArray(vm.Tracks.Select(t =>
                {
                    var o = new JsonObject { ["number"] = t.Number, ["title"] = t.Title, ["current"] = t.IsCurrent };
                    if (t.Track.Duration is { } d) o["duration"] = Math.Round(d.TotalSeconds, 1);
                    if (t.Track.IsStream) o["url"] = t.Track.Path; else o["path"] = t.Track.Path;
                    if (t.Track.IsStream && vm.Downloads.LocalCopy(t.Track.Path) is { } copy) o["downloaded"] = copy;
                    return (JsonNode)o;
                }).ToArray());
                break;
            default:
                throw new RemoteException($"There's no command “{request.Command}”. Try: {string.Join(", ", RemoteCli.Commands.Where(c => c != "previous"))}.");
        }
        if (message is null && request.Command is "play" or "pause" or "toggle" or "stop" or "next" or "prev" or "previous") message = NowLine();
        return new RemoteResponse(true, message, State(), items);
    }

    private string Equalizer(IReadOnlyList<string> args, ref JsonArray? items)
    {
        var eq = vm.Equalizer;
        if (args.Count > 0)
        {
            var word = string.Join(' ', args);
            if (word.Equals("list", StringComparison.OrdinalIgnoreCase)) { items = List(EqualizerPreset.All.Select(p => p.Name)); return ""; }
            if (word.Equals("on", StringComparison.OrdinalIgnoreCase)) eq.Enabled = true;
            else if (word.Equals("off", StringComparison.OrdinalIgnoreCase)) eq.Enabled = false;
            else
            {
                eq.SelectedPreset = RemoteArgs.Choose(word, EqualizerPreset.All.Select(p => p.Name), "equalizer preset");
                eq.Enabled = true;
            }
        }
        return eq.Enabled ? $"Equalizer: {eq.SelectedPreset}" : "Equalizer: off";
    }

    /// <summary>"Playing: Night Drive", "Paused: ...", "Starting: ..." (still opening), "Stopped".</summary>
    private string NowLine()
    {
        var state = vm.PlaybackText;
        var word = state == "connecting" ? "Starting" : char.ToUpperInvariant(state[0]) + state[1..];
        return vm.NowPlaying is { } title ? $"{word}: {title}" : word;
    }

    private static JsonArray List(IEnumerable<string> names) => new(names.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray());

    /// <summary>The player's state, as <c>status --json</c> shows it.</summary>
    public JsonObject State()
    {
        var state = new JsonObject
        {
            ["state"] = vm.PlaybackText,
            ["position"] = Math.Round(vm.Position.TotalSeconds, 1),
            ["live"] = vm.IsLive && vm.NowPlaying is not null,
            ["volume"] = Math.Round(vm.Volume * 100),
            ["speed"] = Math.Round(vm.Speed, 2),
            ["shuffle"] = vm.Shuffle,
            ["repeat"] = vm.Repeat.ToString().ToLowerInvariant(),
            ["mono"] = vm.Mono,
            ["eq"] = vm.Equalizer.Enabled ? vm.Equalizer.SelectedPreset : "off",
            ["eq_bands"] = new JsonArray(vm.Equalizer.Bands.Select(b => (JsonNode?)(vm.Equalizer.Enabled ? Math.Round(b.GainDb, 1) : 0)).ToArray()),
            ["theme"] = vm.ThemeChoice,
            ["visualizer"] = vm.VisualizerMode.ToString().ToLowerInvariant(),
            ["tracks"] = vm.Tracks.Count,
        };
        if (vm.NowPlaying is { } title)
        {
            state["title"] = title;
            if (vm.StreamTitle is { } now) state["stream_title"] = now;
            if (vm.Duration is { } d && !vm.IsLive) state["duration"] = Math.Round(d.TotalSeconds, 1);
            if (vm.TrackInfo is { Length: > 0 } info && !info.EndsWith('…')) state["info"] = info;
        }
        if (vm.NowPlaying is not null && vm.CurrentTrackNumber is { } n) state["track"] = n;
        if (vm.NowPlaying is not null && vm.SourceName is { } source) state["source"] = source;
        return state;
    }
}
