using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using OmarchyAmp.Avalonia.ViewModels;
using OmarchyAmp.Core;
using OmarchyAmp.Core.Plugins;

namespace OmarchyAmp.Avalonia.Services;

/// <summary>
/// Plugins and the player: answers plugins' player calls on the UI thread (control goes through
/// the control CLI's <see cref="RemoteCommands"/>, so its rules apply), and turns what the
/// player does into plugin events: <c>track.change</c>, <c>playback.state</c> (on change and every
/// second while playing), <c>playback.stop</c>, <c>queue.end</c>, <c>track.scrobble</c>,
/// <c>stream.title</c>, <c>player.volume</c> and <c>player.mode</c>.
/// </summary>
public sealed class PluginBridge : IPluginPlayer, IDisposable
{
    private readonly MainViewModel _vm;
    private readonly RemoteCommands _commands;
    private readonly DispatcherTimer _tick;
    private PluginHost? _host;
    private string _lastState = "stopped";
    private double _played;      // seconds heard of the current track
    private bool _scrobbled;
    private double? _lastVolume;

    public PluginBridge(MainViewModel vm, RemoteCommands commands)
    {
        _vm = vm;
        _commands = commands;
        _tick = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => Tick());
    }

    /// <summary>Starts sending events to <paramref name="host"/>'s plugins.</summary>
    public void Attach(PluginHost host)
    {
        _host = host;
        _vm.TrackStarted += OnTrackStarted;
        _vm.PlaybackStopped += OnStopped;
        _vm.QueueEnded += OnQueueEnded;
        _vm.StreamTitleChanged += OnStreamTitle;
        _vm.PropertyChanged += OnPropertyChanged;
        _lastVolume = Math.Round(_vm.Volume * 100);
        _tick.Start();
    }

    // ---- Calls from plugins (on their own threads) ----------------------------------------------

    public JsonNode? Call(string method, JsonObject args)
    {
        var call = Dispatcher.UIThread.InvokeAsync(() => method switch
        {
            "player.get" => (JsonNode?)_commands.State(),
            "track.get" => Track(),
            "queue.get" => _commands.Execute(new RemoteRequest("playlist", [])).Items,
            "control" => Control(args),
            _ => throw new PluginException($"There's no player call “{method}”."),
        }).GetTask();
        try
        {
            if (!call.Wait(TimeSpan.FromSeconds(10))) throw new PluginException("The player didn't answer in time.");
            return call.Result;
        }
        catch (AggregateException ex) when (ex.InnerException is PluginException inner) { throw inner; }
    }

    private JsonNode? Control(JsonObject args)
    {
        var command = args["command"]?.ToString() ?? throw new PluginException("control needs “command”.");
        if (command is "plugins") throw new PluginException("Plugins can't control plugins.");
        var words = (args["args"] as JsonArray ?? []).Select(a => a?.ToString() ?? "").ToList();
        var answer = _commands.Execute(new RemoteRequest(command.ToLowerInvariant(), words));
        if (!answer.Ok) throw new PluginException(answer.Message ?? "The player said no.");
        return answer.Message is { } message ? JsonValue.Create(message) : null;
    }

    public void ShowMessage(string text, TimeSpan duration) => Dispatcher.UIThread.Post(() => _vm.ShowMessage(text, duration));

    /// <summary>notify-send on Linux, Notification Center on macOS; Windows gets the status bar.</summary>
    public void Notify(string title, string body)
    {
        try
        {
            ProcessStartInfo? info = null;
            if (OperatingSystem.IsLinux() && Programs.Find("notify-send") is { } send)
            {
                info = new ProcessStartInfo(send) { UseShellExecute = false, CreateNoWindow = true };
                foreach (var a in new[] { "--app-name=AVAOmarchyAMP", title, body }) info.ArgumentList.Add(a);
            }
            else if (OperatingSystem.IsMacOS())
            {
                static string Quote(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
                info = new ProcessStartInfo("/usr/bin/osascript") { UseShellExecute = false, CreateNoWindow = true };
                info.ArgumentList.Add("-e");
                info.ArgumentList.Add($"display notification {Quote(body)} with title {Quote(title)}");
            }
            if (info is not null)
            {
                using var process = Process.Start(info);
                return;
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        ShowMessage(body.Length > 0 ? $"{title}: {body}" : title, TimeSpan.FromSeconds(6));
    }

    // ---- Events -------------------------------------------------------------------------------

    /// <summary>What's playing, as plugins get it; null when nothing is.</summary>
    public JsonObject? Track()
    {
        if (_vm.NowPlaying is not { } name) return null;
        var track = new JsonObject { ["name"] = name };
        // "Artist - Title" is the convention for file names and lists; split it when it's there.
        var dash = name.IndexOf(" - ", StringComparison.Ordinal);
        track["title"] = dash > 0 ? name[(dash + 3)..] : name;
        if (dash > 0) track["artist"] = name[..dash];
        if (_vm.CurrentLocation is { } location) track[PlaylistFiles.IsUrl(location) ? "url" : "path"] = location;
        if (_vm.Duration is { } d && !_vm.IsLive) track["duration"] = Math.Round(d.TotalSeconds, 1);
        track["live"] = _vm.IsLive;
        if (_vm.StreamTitle is { } now) track["stream_title"] = now;
        if (_vm.SourceName is { } source) track["source"] = source;
        if (_vm.CurrentTrackNumber is { } n) track["track_number"] = n;
        return track;
    }

    private void Raise(string name, JsonObject payload) => _host?.Raise(name, payload);

    private void OnTrackStarted()
    {
        _played = 0;
        _scrobbled = false;
        _lastTrack = Track();
        if (_lastTrack is { } track) Raise("track.change", (JsonObject)track.DeepClone());
        SendState();
    }

    private void OnStopped()
    {
        Raise("playback.stop", []);
        SendState();
    }

    /// <summary>The playlist ran out: the payload is the track that finished (cliamp's shape), or empty.</summary>
    private void OnQueueEnded() => Raise("queue.end", _lastTrack?.DeepClone() as JsonObject ?? []);

    private JsonObject? _lastTrack;

    private void OnStreamTitle()
    {
        if (_vm.StreamTitle is { } title) Raise("stream.title", new JsonObject { ["title"] = title, ["station"] = _vm.NowPlaying });
    }

    private void OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.Volume):
                var volume = Math.Round(_vm.Volume * 100);
                if (volume != _lastVolume) Raise("player.volume", new JsonObject { ["volume"] = volume });
                _lastVolume = volume;
                break;
            case nameof(MainViewModel.Shuffle) or nameof(MainViewModel.Repeat) or nameof(MainViewModel.Mono):
                Raise("player.mode", new JsonObject
                {
                    ["shuffle"] = _vm.Shuffle, ["repeat"] = _vm.Repeat.ToString().ToLowerInvariant(), ["mono"] = _vm.Mono,
                });
                break;
            case nameof(MainViewModel.IsPlaying):
                SendState();
                break;
        }
    }

    private void Tick()
    {
        var state = _vm.PlaybackText;
        if (state == "playing")
        {
            _played += 1;
            SendState();
            // Last.fm's rule: a track over 30 seconds counts once half of it, or 4 minutes, has been heard.
            if (!_scrobbled && !_vm.IsLive && _vm.Duration is { } d && d.TotalSeconds > 30 && _played >= Math.Min(d.TotalSeconds / 2, 240) && Track() is { } track)
            {
                _scrobbled = true;
                track["played_secs"] = _played;
                Raise("track.scrobble", track);
            }
        }
        else if (state != _lastState) SendState();
    }

    private void SendState()
    {
        var state = _vm.PlaybackText;
        _lastState = state;
        var payload = new JsonObject { ["status"] = state, ["position"] = Math.Round(_vm.Position.TotalSeconds, 1) };
        if (_vm.Duration is { } d && !_vm.IsLive) payload["duration"] = Math.Round(d.TotalSeconds, 1);
        if (Track() is { } track) payload["track"] = track;
        if (_vm.StreamTitle is { } now) payload["stream_title"] = now;
        Raise("playback.state", payload);
    }

    public void Dispose()
    {
        _tick.Stop();
        _vm.TrackStarted -= OnTrackStarted;
        _vm.PlaybackStopped -= OnStopped;
        _vm.QueueEnded -= OnQueueEnded;
        _vm.StreamTitleChanged -= OnStreamTitle;
        _vm.PropertyChanged -= OnPropertyChanged;
    }
}
