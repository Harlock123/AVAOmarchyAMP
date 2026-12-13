using System.Text.Json.Nodes;
using Avalonia.Threading;
using OmarchyAmp.Avalonia.Controls;
using OmarchyAmp.Avalonia.ViewModels;
using OmarchyAmp.Core;

namespace OmarchyAmp.Avalonia.Services;

/// <summary>
/// Carries out the control CLI's commands on the player, on the UI thread, and answers with
/// what happened and the state after it.
/// </summary>
public sealed class RemoteCommands(MainViewModel vm)
{
    /// <summary>For <see cref="RemoteServer"/>: runs the request on the UI thread.</summary>
    public Task<RemoteResponse> HandleAsync(RemoteRequest request) =>
        Dispatcher.UIThread.InvokeAsync(() => Execute(request)).GetTask();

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
                if (args.Count > 0)
                    vm.VisualizerMode = args[0].Equals("next", StringComparison.OrdinalIgnoreCase)
                        ? vm.VisualizerMode switch { VisualizerMode.Bars => VisualizerMode.Scope, VisualizerMode.Scope => VisualizerMode.Off, _ => VisualizerMode.Bars }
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
            case "playlist":
                items = new JsonArray(vm.Tracks.Select(t =>
                {
                    var o = new JsonObject { ["number"] = t.Number, ["title"] = t.Title, ["current"] = t.IsCurrent };
                    if (t.Track.Duration is { } d) o["duration"] = Math.Round(d.TotalSeconds, 1);
                    if (t.Track.IsStream) o["url"] = t.Track.Path; else o["path"] = t.Track.Path;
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
