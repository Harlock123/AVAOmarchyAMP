using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OmarchyAmp.Audio;
using OmarchyAmp.Avalonia.Controls;
using OmarchyAmp.Core;

namespace OmarchyAmp.Avalonia.ViewModels;

/// <summary>
/// The player window's state: the playlist, transport, time and the visualizer's frames. The
/// window calls <see cref="Tick"/> once per rendered frame.
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private const int ScopePoints = 512;

    private readonly IPlayer _player;
    private readonly Playlist _playlist = new();
    private readonly float[] _samples = new float[SpectrumAnalyzer.FftSize];
    private readonly float[] _left = new float[1024], _right = new float[1024]; // 23 ms
    private readonly float[] _wave = new float[ScopePoints];
    private SpectrumAnalyzer _analyzer = new();
    private readonly string? _settingsPath;
    private readonly DispatcherTimer _saveTimer;
    private bool _updatingPosition;
    private TimeSpan? _pendingSeek;

    // What's playing: a playlist track, or a station straight from the Radio tab.
    private RadioStation? _station;
    // ...or a song from a list (a station's tracks, an album or playlist on a server); the list's next songs follow it.
    private (string Source, IReadOnlyList<StationTrack> Tracks, int Index)? _stationTracks;
    private string? _formatHint;
    private string? _location;
    private string _nowPlayingName = "";
    private int _generation;   // bumped by every start/stop, so a slow connect can't override a newer choice
    private int _reconnects;
    private bool _connecting;
    private const int MaxReconnects = 3;

    /// <param name="settingsPath">Where settings are saved; null for the default location.</param>
    /// <param name="directory">Where stations and their tracks come from; null for the internet (cliamp and Radio Browser).</param>
    /// <param name="libraryHttp">How music servers are reached; null for the app's own client.</param>
    /// <param name="ytDlp">How the Web tab searches and lists pages; null for the yt-dlp on this computer.</param>
    public MainViewModel(IPlayer player, AppSettings? settings = null, string? settingsPath = null, RadioDirectory? directory = null, HttpClient? libraryHttp = null,
        YtDlp? ytDlp = null)
    {
        _player = player;
        _settingsPath = settingsPath;
        settings ??= new AppSettings();
        Volume = Math.Clamp(settings.Volume, 0, 1);
        VisualizerMode = Enum.TryParse<VisualizerMode>(settings.Visualizer, out var mode) ? mode : VisualizerMode.Bars;
        EqualizerVisible = settings.EqualizerVisible;
        SelectedTab = settings.Tab is >= 0 and <= 3 ? settings.Tab : 0;
        Mono = settings.Mono;
        ThemeChoice = BuiltInThemes.Normalise(settings.Theme);
        Speed = double.IsFinite(settings.Speed) ? Math.Clamp(settings.Speed, TimeStretcher.MinSpeed, TimeStretcher.MaxSpeed) : 1;
        Equalizer = new EqualizerViewModel(player.Equalizer, settings.Equalizer);
        _savedOutput = settings.OutputDevice;
        _shownOutput = player.OutputDevice;
        _player.Volume = (float)Volume;
        _player.Mono = Mono;
        _player.Speed = Speed;

        // Changes are saved a second after the last one, and again on exit.
        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); SaveSettings(); };
        Equalizer.Changed += ScheduleSave;
        Radio = new RadioViewModel(directory ?? new RadioDirectory(HttpSource.Client), settings.MyStations, PlayStation, AddStationToPlaylist,
            PlayStationTrack, AddStationTracksToPlaylist, settings.RadioWithoutSsl);
        Radio.WithoutSslChanged += ScheduleSave;
        Radio.ProblemRaised += p => ProblemRaised?.Invoke(p);
        Radio.MyStationsChanged += ScheduleSave;
        Radio.TracksListed += ShowDownloadMarks;
        Downloads = new Downloader(settings.DownloadFolder ?? Downloader.DefaultFolder, libraryHttp ?? HttpSource.Client, ytDlp ?? YtDlp.Default);
        Downloads.Changed += job => Dispatcher.UIThread.Post(() => OnDownloadChanged(job));
        Library = new LibraryViewModel(libraryHttp ?? HttpSource.Client, settings.MediaServers, settings.LibraryServer, PlayFromList, AddListTracksToPlaylist,
            Downloads.Folder);
        Library.ServersChanged += ScheduleSave;
        Library.ProblemRaised += p => ProblemRaised?.Invoke(p);
        Web = new WebViewModel(ytDlp ?? YtDlp.Default, settings.WebSite, PlayFromList, AddListTracksToPlaylist);
        Web.SiteChanged += ScheduleSave;
        Web.ProblemRaised += p => ProblemRaised?.Invoke(p);
        Radio.WebPageRequested += url => { SelectedTab = 3; _ = Web.OpenAddress(url); };
        _player.TrackEnded += () => Dispatcher.UIThread.Post(OnTrackEnded);
        _player.StreamTitleChanged += _ => Dispatcher.UIThread.Post(() => { ShowNowPlaying(); StreamTitleChanged?.Invoke(); });
        _pluginSettings = settings.Plugins ?? [];
        _playlist.Changed += RebuildItems;
        if (!player.IsAvailable) Status = player.Problem ?? "No audio output.";
    }

    public ObservableCollection<TrackItem> Tracks { get; } = [];
    public EqualizerViewModel Equalizer { get; }
    public RadioViewModel Radio { get; }
    public LibraryViewModel Library { get; }
    public WebViewModel Web { get; }

    /// <summary>Starts loading cliamp's live station list (the built-in copy shows until it arrives).</summary>
    public Task LoadStationsAsync() => Radio.RefreshCliampAsync();
    public SpectrumAnalyzer Analyzer => _analyzer;
    public float[] Wave => _wave;

    /// <summary>How loud the left and right speakers are now (RMS, 1 = full scale).</summary>
    public (double Left, double Right) Loudness { get; private set; }

    [ObservableProperty] public partial string TrackTitle { get; set; } = "AVAOmarchyAMP";
    [ObservableProperty] public partial string TrackInfo { get; set; } = "Drop music here, or press Ctrl+O";
    [ObservableProperty] public partial string TimeDisplay { get; set; } = "0:00";
    [ObservableProperty] public partial string Status { get; set; } = "";
    [ObservableProperty] public partial bool IsPlaying { get; set; }
    [ObservableProperty] public partial string StateText { get; set; } = "■ IDLE";
    [ObservableProperty] public partial bool IsSeekable { get; set; } = true;
    /// <summary>0: the playlist, 1: the radio, 2: the library.</summary>
    [ObservableProperty] public partial int SelectedTab { get; set; }
    [ObservableProperty] public partial bool ShowRemaining { get; set; }
    [ObservableProperty] public partial double DurationSeconds { get; set; } = 1;
    [ObservableProperty] public partial double PositionSeconds { get; set; }
    [ObservableProperty] public partial double Volume { get; set; } = 0.8;
    [ObservableProperty] public partial int SelectedIndex { get; set; } = -1;
    [ObservableProperty] public partial VisualizerMode VisualizerMode { get; set; } = VisualizerMode.Bars;
    [ObservableProperty] public partial bool EqualizerVisible { get; set; }

    partial void OnVisualizerModeChanged(VisualizerMode value) => ScheduleSave();

    /// <summary>"System" (the default) or a built-in theme's name; the app repaints when it changes.</summary>
    [ObservableProperty] public partial string ThemeChoice { get; set; } = BuiltInThemes.System;

    public event Action<string>? ThemeChosen;

    partial void OnThemeChoiceChanged(string value)
    {
        ThemeChosen?.Invoke(value);
        ScheduleSave();
    }
    partial void OnEqualizerVisibleChanged(bool value) => ScheduleSave();
    partial void OnSelectedTabChanged(int value) => ScheduleSave();

    // ---- Output device ----------------------------------------------------------------------

    /// <summary>
    /// The output picked last. Kept even when that output isn't plugged in this time (the sound
    /// then goes to the default), so it's used again once it is.
    /// </summary>
    private string? _savedOutput;
    private string? _shownOutput;

    /// <summary>False on macOS, where System Settings → Sound decides, and when there's no sound.</summary>
    public bool CanChooseOutput => _player.CanChooseOutput;

    public IReadOnlyList<string> OutputDevices => _player.OutputDevices;

    /// <summary>The output in use, or null for the system's default.</summary>
    public string? OutputDevice => _player.OutputDevice;

    public string OutputText => $"Output: {(OutputDevice is { } d ? ShortOutputName(d) : "Default")}";

    /// <summary>A device's name without OpenAL Soft's "OpenAL Soft on " in front.</summary>
    public static string ShortOutputName(string device) =>
        device.StartsWith("OpenAL Soft on ", StringComparison.Ordinal) ? device["OpenAL Soft on ".Length..] : device;

    /// <summary>Moves the sound to <paramref name="device"/> (null: the default) and remembers it.</summary>
    public void ChooseOutput(string? device)
    {
        if (!_player.SetOutputDevice(device))
        {
            Status = $"Couldn't switch to {(device is null ? "the default output" : ShortOutputName(device))}.";
            return;
        }
        _savedOutput = device;
        OnPropertyChanged(nameof(OutputDevice));
        OnPropertyChanged(nameof(OutputText));
        Status = device is null ? "Sound goes to the default output." : $"Sound goes to {ShortOutputName(device)}.";
        ScheduleSave();
    }

    // ---- Mono and speed -----------------------------------------------------------------

    /// <summary>The speeds the buttons and [ ] keys step through; the mouse wheel on the readout fine-tunes by 0.05.</summary>
    private static readonly double[] SpeedSteps = [0.25, 0.5, 0.75, 0.8, 0.9, 1.0, 1.1, 1.2, 1.25, 1.5, 1.75, 2.0];

    [ObservableProperty] public partial bool Mono { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SpeedText), nameof(SpeedChanged))]
    public partial double Speed { get; set; } = 1;

    public string SpeedText => $"{Speed:0.00}\u00d7";
    public bool SpeedChanged => Math.Abs(Speed - 1) > 0.001;

    partial void OnMonoChanged(bool value)
    {
        if (_player is null) return; // still constructing
        _player.Mono = value;
        ScheduleSave();
    }

    partial void OnSpeedChanged(double value)
    {
        if (_player is null) return;
        _player.Speed = value;
        if (_player.IsLive && SpeedChanged) Status = "Live streams always play at 1\u00d7.";
        ScheduleSave();
    }

    [RelayCommand]
    private void ToggleMono() => Mono = !Mono;

    [RelayCommand]
    private void Faster() => Speed = SpeedSteps.FirstOrDefault(s => s > Speed + 0.001, TimeStretcher.MaxSpeed);

    [RelayCommand]
    private void Slower() => Speed = SpeedSteps.LastOrDefault(s => s < Speed - 0.001, TimeStretcher.MinSpeed);

    [RelayCommand]
    private void ResetSpeed() => Speed = 1;

    /// <summary>Fine adjustment (the mouse wheel over the speed readout).</summary>
    public void NudgeSpeed(double delta) =>
        Speed = Math.Round(Math.Clamp(Speed + delta, TimeStretcher.MinSpeed, TimeStretcher.MaxSpeed) * 20) / 20;

    [RelayCommand]
    private void ToggleEqualizer() => EqualizerVisible = !EqualizerVisible;

    /// <summary>Saves the settings a second from now (plugins' choices change outside this class).</summary>
    public void RequestSave() => ScheduleSave();

    private void ScheduleSave()
    {
        if (_saveTimer is null) return; // still constructing
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    public void SaveSettings() => new AppSettings
    {
        Volume = Volume,
        Visualizer = VisualizerMode.ToString(),
        Theme = ThemeChoice,
        EqualizerVisible = EqualizerVisible,
        Tab = SelectedTab,
        Mono = Mono,
        Speed = Speed,
        OutputDevice = _savedOutput,
        Equalizer = Equalizer.Settings,
        MyStations = Radio.MyStations,
        RadioWithoutSsl = Radio.WithoutSsl,
        MediaServers = Library.SavedServers,
        LibraryServer = Library.Server?.Name,
        DownloadFolder = Downloads.Folder == Path.GetFullPath(Downloader.DefaultFolder) ? null : Downloads.Folder,
        WebSite = Web.Site,
        Plugins = PluginHost?.Settings ?? _pluginSettings,
    }.Save(_settingsPath);

    public bool Shuffle
    {
        get => _playlist.Shuffle;
        set { _playlist.Shuffle = value; OnPropertyChanged(); }
    }

    public string RepeatText => _playlist.Repeat switch
    {
        RepeatMode.All => "Repeat: all",
        RepeatMode.One => "Repeat: one",
        _ => "Repeat: off",
    };

    public bool RepeatOn => _playlist.Repeat != RepeatMode.Off;

    public RepeatMode Repeat
    {
        get => _playlist.Repeat;
        set
        {
            _playlist.Repeat = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(RepeatText));
            OnPropertyChanged(nameof(RepeatOn));
        }
    }

    // ---- What the control CLI reads ----------------------------------------------------------

    /// <summary>"playing", "paused", "connecting" or "stopped".</summary>
    public string PlaybackText => _connecting ? "connecting" : _player.State switch
    {
        PlaybackState.Playing => "playing",
        PlaybackState.Paused => "paused",
        _ => "stopped",
    };

    /// <summary>What's playing (or connecting), without the list's prefix; null when stopped.</summary>
    public string? NowPlaying => _player.State != PlaybackState.Stopped || _connecting ? _nowPlayingName : null;
    public string? StreamTitle => _player.StreamTitle is { Length: > 0 } t ? t : null;
    public TimeSpan Position => _player.Position;
    public TimeSpan? Duration => _player.Duration;
    public bool IsLive => _player.IsLive;
    public bool CanSeek => _player.State != PlaybackState.Stopped && !_player.IsLive;

    /// <summary>The playlist's track number (1-based) playing, if it's from the playlist.</summary>
    public int? CurrentTrackNumber => _station is null && _stationTracks is null && _playlist.CurrentIndex >= 0 ? _playlist.CurrentIndex + 1 : null;

    /// <summary>Where it's playing from: the station, the list (album, playlist, search), or null for the playlist.</summary>
    public string? SourceName => _station?.Name ?? _stationTracks?.Source;

    /// <summary>The file or address playing (or last played).</summary>
    public string? CurrentLocation => _location;

    // ---- What plugins hear about --------------------------------------------------------------

    /// <summary>A track (or station) began playing.</summary>
    public event Action? TrackStarted;
    /// <summary>Stop was pressed (not a track ending).</summary>
    public event Action? PlaybackStopped;
    /// <summary>The playlist (or list) ran out.</summary>
    public event Action? QueueEnded;
    /// <summary>A station's "now playing" title changed.</summary>
    public event Action? StreamTitleChanged;

    /// <summary>The plugins, once the app has started them (their choices are saved with the settings).</summary>
    public OmarchyAmp.Core.Plugins.PluginHost? PluginHost { get; set; }
    private readonly IReadOnlyList<OmarchyAmp.Core.Plugins.PluginSetting> _pluginSettings;

    /// <summary>A message in the status bar that clears itself after a while (unless something replaced it).</summary>
    public async void ShowMessage(string text, TimeSpan duration)
    {
        Status = text;
        await Task.Delay(duration);
        if (Status == text) Status = "";
    }

    public void SeekTo(TimeSpan position)
    {
        if (CanSeek) _player.Seek(position < TimeSpan.Zero ? TimeSpan.Zero : position);
    }

    partial void OnVolumeChanged(double value)
    {
        if (_player is null) return; // still constructing
        _player.Volume = (float)value;
        ScheduleSave();
    }

    partial void OnPositionSecondsChanged(double value)
    {
        // A change that didn't come from Tick came from the user dragging the seek bar.
        if (!_updatingPosition && _player.State != PlaybackState.Stopped && !_player.IsLive) _pendingSeek = TimeSpan.FromSeconds(value);
    }

    // ---- Playlist -------------------------------------------------------------------------

    /// <summary>
    /// Adds files, folders, playlists and addresses; with <paramref name="autoPlay"/> starts the first
    /// new track if nothing is playing, and with <paramref name="playNow"/> even if something is.
    /// Returns how many tracks were added.
    /// </summary>
    public int AddPaths(IEnumerable<string> paths, bool autoPlay = false, bool playNow = false)
    {
        var firstNew = _playlist.Tracks.Count;
        var added = _playlist.Add(paths);
        if (added == 0) return 0;
        Status = $"Added {added} track{(added == 1 ? "" : "s")}.";
        if (playNow || (autoPlay && _player.State == PlaybackState.Stopped)) PlayIndex(firstNew);
        return added;
    }

    public void PlayIndex(int index)
    {
        if (_playlist.Select(index) is { } track) Start(track);
    }

    public void RemoveSelected()
    {
        var index = SelectedIndex;
        if (index < 0) return;
        var wasCurrent = index == _playlist.CurrentIndex;
        _playlist.RemoveAt(index);
        if (wasCurrent) StopPlayback();
        SelectedIndex = Math.Min(index, Tracks.Count - 1);
    }

    [RelayCommand]
    private void ClearPlaylist()
    {
        StopPlayback();
        _playlist.Clear();
        TrackTitle = "AVAOmarchyAMP";
        TrackInfo = "Drop music here, or press Ctrl+O";
    }

    private void RebuildItems()
    {
        Tracks.Clear();
        for (var i = 0; i < _playlist.Tracks.Count; i++)
            Tracks.Add(new TrackItem(_playlist.Tracks[i], i + 1) { IsCurrent = i == _playlist.CurrentIndex });
        ShowDownloadMarks();
    }

    // ---- Downloads --------------------------------------------------------------------------

    /// <summary>Saves tracks into the downloads folder, so they play without the internet.</summary>
    public Downloader Downloads { get; }

    /// <summary>Where downloads go. Changing it doesn't move what's there.</summary>
    public string DownloadFolder
    {
        get => Downloads.Folder;
        set
        {
            if (string.IsNullOrWhiteSpace(value) || Path.GetFullPath(value) == Downloads.Folder) return;
            Downloads.Folder = value;
            Library.SetDownloadsFolder(Downloads.Folder);
            ShowDownloadMarks();
            OnPropertyChanged();
            ScheduleSave();
            Status = $"Downloads now go to {Downloads.Folder}.";
        }
    }

    /// <summary>
    /// Downloads the playlist's tracks at these positions (0-based), into <paramref name="folder"/> or
    /// else the downloads folder; says what it did.
    /// </summary>
    public string DownloadTracks(IEnumerable<int> indexes, string? folder = null)
    {
        var tracks = indexes.Where(i => i >= 0 && i < _playlist.Tracks.Count).Distinct().Order().Select(i => _playlist.Tracks[i]).ToList();
        return Download(tracks.Where(t => t.IsStream).Select(Request).ToList(), tracks.Count(t => !t.IsStream), folder);
    }

    /// <summary>Downloads songs straight from a list (a station's), without the playlist; says what it did.</summary>
    public string DownloadListTracks(IEnumerable<StationTrack> tracks, string? folder = null) =>
        Download(tracks.Select(t => Request(t, t.Duration)).ToList(), 0, folder);

    private string Download(IReadOnlyList<DownloadRequest> requests, int local, string? folder)
    {
        if (requests.Count + local == 0) return Status = "Select the tracks to download first.";
        int queued = 0, saved = 0;
        foreach (var request in requests)
        {
            if (Downloads.LocalCopy(request.Url, folder) is not null) { saved++; continue; }
            Downloads.Add(request, folder);
            queued++;
        }
        var parts = new List<string>();
        if (queued > 0) parts.Add(queued == 1 ? "Downloading 1 track" : $"Downloading {queued} tracks");
        if (saved > 0) parts.Add(saved == 1 ? "1 is already downloaded" : $"{saved} are already downloaded");
        if (local > 0) parts.Add(local == 1 ? "1 is a file on this computer already" : $"{local} are files on this computer already");
        ShowDownloadMarks();
        return Status = string.Join("; ", parts) + (queued > 0 ? $" to {folder ?? Downloads.Folder}." : ".");
    }

    /// <summary>What to download for a playlist track: its list entry's details when it has them, else its title.</summary>
    private static DownloadRequest Request(Track track) => track.Source is { } s
        ? Request(s, s.Duration ?? track.Duration)
        : new DownloadRequest(track.Path, track.Title) { Duration = track.Duration };

    private static DownloadRequest Request(StationTrack s, TimeSpan? duration) =>
        new(s.Url, s.Title) { Artist = s.Artist, Album = s.Album, Number = s.Number, Format = s.Format, Duration = duration };

    private void OnDownloadChanged(DownloadJob job)
    {
        ShowDownloadMarks();
        var jobs = Downloads.Jobs;
        var active = jobs.Count(j => j.State is DownloadState.Waiting or DownloadState.Downloading);
        var name = Downloader.Names(job.Request) is var (artist, title, _) ? $"{artist} - {title}" : job.Request.Title;
        switch (job.State)
        {
            case DownloadState.Done:
                Status = active > 0 ? $"Downloaded {name}; {active} to go."
                    : job.Folder is { } picked ? $"Downloaded {name} to {picked}."
                    : $"Downloaded {name}. It's in the Library tab under Downloads.";
                if (Library.Server?.IsDownloads == true) Library.RefreshCommand.Execute(null);
                break;
            case DownloadState.Failed:
                Status = $"Couldn't download {name}: {job.Error}";
                break;
        }
    }

    /// <summary>Marks each playlist row, and each of the station's songs: downloading (and how far), saved, or failed.</summary>
    public void ShowDownloadMarks()
    {
        var jobs = Downloads.Jobs.GroupBy(j => Downloader.Key(j.Request.Url)).ToDictionary(g => g.Key, g => g.Last());
        foreach (var item in Tracks)
        {
            (item.DownloadMark, item.DownloadTip) = item.Track.IsStream ? Mark(item.Track.Path) : ("", null);
        }
        foreach (var item in Radio.Tracks) (item.DownloadMark, item.DownloadTip) = Mark(item.Track.Url);

        (string Mark, string? Tip) Mark(string url)
        {
            if (Downloads.LocalCopy(url) is { } file) return ("✓", $"Downloaded: plays from {file}");
            if (!jobs.TryGetValue(Downloader.Key(url), out var job)) return ("", null);
            return job.State switch
            {
                DownloadState.Done when job.Folder is not null && File.Exists(job.File) => ("✓", $"Saved to {job.File}"),
                DownloadState.Waiting => ("↓", "Waiting to download"),
                DownloadState.Downloading => (job.Progress >= 0 ? $"↓{job.Progress * 100:0}%" : "↓", "Downloading"),
                DownloadState.Failed => ("✗", $"Couldn't download it: {job.Error}"),
                _ => ("", null),
            };
        }
    }

    private void MarkCurrent()
    {
        for (var i = 0; i < Tracks.Count; i++) Tracks[i].IsCurrent = i == _playlist.CurrentIndex;
    }

    // ---- Transport ------------------------------------------------------------------------

    [RelayCommand]
    private void PlayPause()
    {
        switch (_player.State)
        {
            case PlaybackState.Playing: _player.Pause(); break;
            case PlaybackState.Paused: _player.Resume(); break;
            default: StartFromStopped(); break;
        }
        IsPlaying = _player.State == PlaybackState.Playing;
    }

    [RelayCommand]
    private void Play()
    {
        if (_player.State == PlaybackState.Paused) { _player.Resume(); IsPlaying = true; return; }
        if (_stationTracks is { } list && (SelectedIndex < 0 || SelectedIndex == _playlist.CurrentIndex)) { PlayFromList(list.Source, list.Tracks, list.Index); return; }
        if (_station is not null && (SelectedIndex < 0 || SelectedIndex == _playlist.CurrentIndex)) { PlayStation(_station); return; }
        var track = SelectedIndex >= 0 && SelectedIndex != _playlist.CurrentIndex ? _playlist.Select(SelectedIndex) : _playlist.Current ?? _playlist.Next();
        if (track is not null) Start(track);
    }

    private void StartFromStopped()
    {
        if (_stationTracks is { } list) { PlayFromList(list.Source, list.Tracks, list.Index); return; }
        if (_station is not null) { PlayStation(_station); return; }
        var track = _playlist.Current ?? (SelectedIndex >= 0 ? _playlist.Select(SelectedIndex) : _playlist.Next());
        if (track is not null) Start(track);
    }

    [RelayCommand]
    private void Pause()
    {
        if (_player.State == PlaybackState.Playing) _player.Pause();
        else if (_player.State == PlaybackState.Paused) _player.Resume();
        IsPlaying = _player.State == PlaybackState.Playing;
    }

    [RelayCommand]
    private void Stop()
    {
        StopPlayback();
        PlaybackStopped?.Invoke();
    }

    /// <summary>Next track; on the radio, the next station in the list.</summary>
    [RelayCommand]
    private void Next()
    {
        if (_stationTracks is not null) { StepStationTrack(+1, automatic: false); return; }
        if (_station is not null) { if (Radio.Neighbour(_station.Url, +1) is { } next) PlayStation(next); return; }
        if (_playlist.Next() is { } track) Start(track);
    }

    [RelayCommand]
    private void Previous()
    {
        if (_stationTracks is not null && !(_player.State != PlaybackState.Stopped && _player.Position > TimeSpan.FromSeconds(3)))
        {
            StepStationTrack(-1, automatic: false);
            return;
        }
        if (_station is not null) { if (Radio.Neighbour(_station.Url, -1) is { } previous) PlayStation(previous); return; }
        // Like Winamp: a few seconds in, "previous" restarts the track.
        if (_player.State != PlaybackState.Stopped && !_player.IsLive && _player.Position > TimeSpan.FromSeconds(3))
        {
            _player.Seek(TimeSpan.Zero);
            return;
        }
        if (_playlist.Previous() is { } track) Start(track);
    }

    /// <summary>Tunes in to a station (it isn't added to the playlist).</summary>
    public void PlayStation(RadioStation station)
    {
        _stationTracks = null;
        _station = station;
        _reconnects = 0;
        Open(station.Url, station.Name);
    }

    /// <summary>Plays one song from a station's list; the songs after it follow, as on an album.</summary>
    public void PlayStationTrack(RadioStation station, IReadOnlyList<StationTrack> tracks, int index) => PlayFromList(station.Name, tracks, index);

    /// <summary>Plays one song from a list (a station's, or an album or playlist on a server); the songs after it follow.</summary>
    public void PlayFromList(string source, IReadOnlyList<StationTrack> tracks, int index)
    {
        if (index < 0 || index >= tracks.Count) return;
        _station = null;
        _stationTracks = (source, tracks, index);
        _reconnects = 0;
        Open(tracks[index].Url, tracks[index].DisplayName, tracks[index].Format);
    }

    /// <summary>Moves through the station's list, following Shuffle and Repeat like the playlist.</summary>
    private void StepStationTrack(int step, bool automatic)
    {
        if (_stationTracks is not { } list) return;
        var count = list.Tracks.Count;
        int next;
        if (automatic && _playlist.Repeat == RepeatMode.One) next = list.Index;
        else if (Shuffle && count > 1) { do next = Random.Shared.Next(count); while (next == list.Index); }
        else
        {
            next = list.Index + step;
            if (next >= count || next < 0)
            {
                if (automatic && _playlist.Repeat == RepeatMode.Off) { StopPlayback(); QueueEnded?.Invoke(); return; }
                next = (next + count) % count;
            }
        }
        PlayFromList(list.Source, list.Tracks, next);
    }

    public void AddStationTracksToPlaylist(RadioStation station, IEnumerable<StationTrack> tracks) => AddListTracksToPlaylist(station.Name, tracks);

    /// <summary>Adds tracks from a list to the playlist, with their titles and (when known) lengths.</summary>
    public void AddListTracksToPlaylist(string source, IEnumerable<StationTrack> tracks)
    {
        var list = tracks.ToList();
        var first = _playlist.Tracks.Count;
        var added = _playlist.AddEntries(list.Select(t => new PlaylistEntry(t.Url, t.DisplayName)));
        // Every entry is a URL, so each one became one track, in order.
        if (added == list.Count)
        {
            for (var i = 0; i < added; i++)
            {
                _playlist.Tracks[first + i].Duration = list[i].Duration;
                _playlist.Tracks[first + i].Source = list[i];
            }
            RebuildItems();
        }
        Status = added == 1 ? $"Added 1 track from {source} to the playlist." : $"Added {added} tracks from {source} to the playlist.";
    }

    public void AddStationToPlaylist(RadioStation station)
    {
        if (_playlist.AddStream(station.Url, station.Name) is not null) Status = $"Added {station.Name} to the playlist.";
    }

    [RelayCommand]
    private void ToggleShuffle() => Shuffle = !Shuffle;

    [RelayCommand]
    private void CycleRepeat() =>
        Repeat = _playlist.Repeat switch { RepeatMode.Off => RepeatMode.All, RepeatMode.All => RepeatMode.One, _ => RepeatMode.Off };

    [RelayCommand]
    private void CycleVisualizer() => ChooseVisualizer(VisualizerModes.Next(VisualizerMode));

    /// <summary>Switches the visualizer and says which it is now (there are two dozen to step through).</summary>
    public void ChooseVisualizer(VisualizerMode mode)
    {
        VisualizerMode = mode;
        Status = $"Visualizer: {mode} \u2014 {VisualizerModes.Describe(mode)}";
    }

    /// <summary>For the control CLI: the window opens and closes visualizer windows, and quits.</summary>
    public event Func<VisualizerMode, bool>? PopOutRequested;
    public event Action? CloseVisualizersRequested;
    public event Action? QuitRequested;

    /// <summary>False when there are already as many as there can be.</summary>
    public bool PopOutVisualizer(VisualizerMode mode) => PopOutRequested?.Invoke(mode) ?? false;
    public void CloseVisualizers() => CloseVisualizersRequested?.Invoke();
    public void Quit() => QuitRequested?.Invoke();

    [RelayCommand]
    private void ToggleTimeMode() => ShowRemaining = !ShowRemaining;

    public void SeekBy(double seconds)
    {
        if (_player.State == PlaybackState.Stopped) return;
        var target = _player.Position + TimeSpan.FromSeconds(seconds);
        _player.Seek(target < TimeSpan.Zero ? TimeSpan.Zero : target);
    }

    public void NudgeVolume(double delta) => Volume = Math.Clamp(Volume + delta, 0, 1);

    private void Start(Track track)
    {
        _station = null;
        _stationTracks = null;
        _reconnects = 0;
        SelectedIndex = _playlist.CurrentIndex;
        MarkCurrent();
        Open(track.Path, track.Title);
    }

    /// <summary>
    /// Opens a file or stream off the UI thread (a station can take seconds to answer), then plays
    /// it, unless something else was chosen meanwhile.
    /// </summary>
    private async void Open(string location, string name, string? format = null)
    {
        var generation = ++_generation;
        // A track downloaded earlier plays from its file: no network needed.
        var offline = PlaylistFiles.IsUrl(location) && Downloads.LocalCopy(location) is { } copy ? copy : null;
        if (offline is not null) location = offline;
        var isUrl = PlaylistFiles.IsUrl(location);
        _location = location;
        _formatHint = format;
        _nowPlayingName = name;
        _player.Stop(); // silence the old track while the new one connects
        _pendingSeek = null; // a drag on the old track isn't meant for this one
        SetPosition(0);
        _connecting = true;
        TrackTitle = Numbered(name);
        TrackInfo = isUrl ? "Connecting\u2026" : TrackInfo;
        Status = isUrl ? $"Connecting to {name}\u2026" : "";
        Radio.PlayingUrl = _station?.Url ?? (_stationTracks is { } st ? st.Tracks[st.Index].Url : null);
        Library.PlayingUrl = Web.PlayingUrl = _stationTracks is { } lt ? lt.Tracks[lt.Index].Url : _playlist.Current?.Path;

        IAudioDecoder decoder;
        try
        {
            decoder = await Task.Run(() => AudioDecoders.Open(location));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (generation != _generation) return;
            _connecting = false;
            Trace.WriteLine($"Could not open {location}: {ex}");
            // yt-dlp's refusals (a private or removed video) won't change by asking again.
            // Nor will a secure connection that was refused from the start.
            var refused = ex is YtDlpException || (_reconnects == 0 && Problem.From("", ex).Kind == ProblemKind.Secure);
            if (isUrl && !refused && await TryReconnect(generation, ex.Message)) return;
            Fail(name, ex);
            return;
        }

        if (generation != _generation)
        {
            _ = Task.Run(decoder.Dispose); // too late: something else was chosen
            return;
        }
        _connecting = false;
        try
        {
            _player.Play(decoder, location);
        }
        catch (InvalidOperationException ex)
        {
            Fail(name, ex);
            return;
        }
        Started();
    }

    /// <summary>"MP3", "FLAC"... from the list, else the extension; "WEB" for a server file whose address doesn't say.</summary>
    private static string FormatLabel(string location, string? hint = null)
    {
        if (hint is { Length: > 0 and <= 5 }) return hint.ToUpperInvariant();
        var path = PlaylistFiles.IsUrl(location) && Uri.TryCreate(location, UriKind.Absolute, out var uri) ? uri.AbsolutePath : location;
        var ext = Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
        if (ext == "VIEW") ext = ""; // a Subsonic call (stream.view), not a file name
        return ext.Length is > 0 and <= 4 ? ext : PlaylistFiles.IsUrl(location) ? "WEB" : "AUDIO";
    }

    /// <summary>Raised when something the user asked for failed, for the error dialog.</summary>
    public event Action<Problem>? ProblemRaised;

    private void Fail(string name, Exception ex)
    {
        Status = $"Can't play {name}: {ex.Message}";
        TrackInfo = "";
        IsPlaying = false;
        MarkCurrent();
        ProblemRaised?.Invoke(Problem.From($"Can't play {name}", ex));
    }

    /// <summary>After a stream drops: waits a little longer each time, then tries again (up to <see cref="MaxReconnects"/>).</summary>
    private async Task<bool> TryReconnect(int generation, string why)
    {
        if (_location is not { } location || _reconnects >= MaxReconnects) return false;
        _reconnects++;
        Status = $"{why} Reconnecting ({_reconnects}/{MaxReconnects})\u2026";
        StateText = "\u21bb RECONNECTING";
        await Task.Delay(TimeSpan.FromSeconds(2 * _reconnects));
        if (generation != _generation) return true; // the user moved on: nothing more to do
        var reconnects = _reconnects;
        Open(location, _nowPlayingName);
        _reconnects = reconnects;
        return true;
    }

    private void Started()
    {
        if (_player.SampleRate != _analyzer.SampleRate) _analyzer = new SpectrumAnalyzer(sampleRate: _player.SampleRate);
        var channels = _player.Channels == 1 ? "mono" : _player.Channels == 2 ? "stereo" : $"{_player.Channels} ch";
        var rate = $"{_player.SampleRate / 1000.0:0.#} kHz";
        IsSeekable = !_player.IsLive;

        if (_station is null && _stationTracks is null && _playlist.Current is { } track)
        {
            track.Duration = _player.Duration;
            if (Tracks.ElementAtOrDefault(_playlist.CurrentIndex) is { } item)
                item.DurationText = track.Duration is { } d ? TimeText.Format(d) : track.IsStream ? "stream" : "";
        }
        // The seek bar pulls its value down to a shorter track's length by itself. Left at the last track's end, that would
        // look like the user dragging it to the end of this one, which would then be skipped: so back to the start first.
        SetPosition(0);
        DurationSeconds = Math.Max(1, _player.Duration?.TotalSeconds ?? 1);

        TrackInfo = _player.IsLive
            ? string.Join(" \u00b7 ", new[] { "STREAM", _player.BitRateKbps is { } br ? $"{br} kbps" : null, rate, channels, SpeedChanged ? "1\u00d7 (live)" : null }.OfType<string>())
            : $"{FormatLabel(_location ?? "", _formatHint)} \u00b7 {rate} \u00b7 {channels}";
        Status = "";
        IsPlaying = true;
        ShowNowPlaying();
        TrackStarted?.Invoke();
    }

    /// <summary>The title line: the track, or the station with what it's playing now.</summary>
    private void ShowNowPlaying()
    {
        if (_player.State == PlaybackState.Stopped && !_connecting) return;
        // A URL added without a name is better called by the station's own name (its icy-name header).
        var name = _station is null && _stationTracks is null && _playlist.Current is { IsStream: true, HasOwnTitle: false } && _player.StationName is { Length: > 0 } station
            ? station
            : _nowPlayingName;
        TrackTitle = _player.StreamTitle is { Length: > 0 } now ? $"{Numbered(name)} \u2014 {now}" : Numbered(name);
    }

    private string Numbered(string name) =>
        _stationTracks is { } list ? $"{list.Source}: {name}"
        : _station is null && _playlist.CurrentIndex >= 0 ? $"{_playlist.CurrentIndex + 1}. {name}"
        : name;

    private void StopPlayback()
    {
        _generation++; // cancels a connect or reconnect in progress
        _connecting = false;
        _player.Stop();
        _pendingSeek = null;
        IsPlaying = false;
        SetPosition(0);
        TimeDisplay = "0:00";
        StateText = "\u25a0 IDLE";
        if (Status.StartsWith("Connecting", StringComparison.Ordinal)) Status = "";
    }

    private async void OnTrackEnded()
    {
        var generation = _generation;
        // A stream that dropped (rather than a file that finished) gets reconnected.
        if (_player.LastError is { } error && _location is not null && PlaylistFiles.IsUrl(_location))
        {
            if (await TryReconnect(generation, error)) return;
            StopPlayback();
            Status = $"{_nowPlayingName}: {error}";
            return;
        }
        if (_station is not null) { StopPlayback(); return; }
        if (_stationTracks is not null) { StepStationTrack(+1, automatic: true); return; }
        if (_playlist.Next(automatic: true) is { } track) Start(track);
        else
        {
            StopPlayback();
            QueueEnded?.Invoke();
        }
    }

    // ---- Per-frame ------------------------------------------------------------------------

    /// <summary>Advances the clock, the seek bar and the visualizer by one frame.</summary>
    public void Tick(double elapsedSeconds)
    {
        if (_pendingSeek is { } seek)
        {
            _pendingSeek = null;
            _player.Seek(seek);
        }

        var state = _player.State;
        IsPlaying = state == PlaybackState.Playing;
        StateText = _connecting ? "\u2026 CONNECTING"
            : state == PlaybackState.Paused ? "\u2016 PAUSED"
            : state == PlaybackState.Stopped ? (StateText.Contains("RECONNECTING") ? StateText : "\u25a0 IDLE")
            : _player.OutputLost ? "\u25cc NO OUTPUT"
            : _player.IsBuffering ? "\u25cc BUFFERING"
            : _player.IsLive ? "\u25cf LIVE" : "\u25b6 PLAYING";
        if (_player.OutputDevice != _shownOutput) // the picked output went, and the default took over
        {
            _shownOutput = _player.OutputDevice;
            OnPropertyChanged(nameof(OutputDevice));
            OnPropertyChanged(nameof(OutputText));
        }
        // Half a minute of good playback earns a fresh set of reconnect attempts.
        if (state == PlaybackState.Playing && _reconnects > 0 && _player.Position > TimeSpan.FromSeconds(30)) _reconnects = 0;
        if (state != PlaybackState.Stopped)
        {
            var position = _player.Position;
            SetPosition(_player.IsLive ? 0 : position.TotalSeconds); // a stream's clock runs, its seek bar doesn't
            var duration = _player.Duration;
            TimeDisplay = ShowRemaining && duration is { } d ? TimeText.Format(d - position, negative: true) : TimeText.Format(position);
        }

        var real = _player.ReadVisualizerSamples(_samples);
        _analyzer.Update(real > 0 ? _samples : ReadOnlySpan<float>.Empty, elapsedSeconds);
        // The scope shows the newest stretch of the same samples.
        var span = _samples.AsSpan(_samples.Length - ScopePoints * 2);
        for (var i = 0; i < ScopePoints; i++) _wave[i] = real > 0 ? span[i * 2] : _wave[i] * 0.8f;
        Loudness = _player.ReadVisualizerSamples(_left, _right) > 0 ? (Rms(_left), Rms(_right)) : (0, 0);
    }

    private static double Rms(float[] samples)
    {
        double sum = 0;
        foreach (var s in samples) sum += s * s;
        return Math.Sqrt(sum / samples.Length);
    }

    private void SetPosition(double seconds)
    {
        _updatingPosition = true;
        PositionSeconds = Math.Min(seconds, DurationSeconds);
        _updatingPosition = false;
    }

    public void Dispose()
    {
        _saveTimer.Stop();
        SaveSettings();
        Downloads.Dispose();
        _player.Dispose();
    }
}
