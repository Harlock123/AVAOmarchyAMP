using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OmarchyAmp.Core;

namespace OmarchyAmp.Avalonia.ViewModels;

/// <summary>A row in the station list.</summary>
public sealed partial class StationItem(RadioStation station) : ObservableObject
{
    public RadioStation Station { get; } = station;
    public string Name => Station.Name;
    public string Details => string.Join(" · ", new[] { Station.Genre, Station.Description }.Where(s => !string.IsNullOrWhiteSpace(s)));
    public string SourceLabel => Station.SourceLabel;
    public bool IsMine => Station.Source == StationSource.Custom;
    public bool HasTracks => Station.HasTracks;

    [ObservableProperty] public partial bool IsCurrent { get; set; }
}

/// <summary>A row in a station's track list.</summary>
public sealed partial class StationTrackItem(StationTrack track, int number) : ObservableObject
{
    public StationTrack Track { get; } = track;
    public int Number { get; } = number;
    public string Name => Track.DisplayName;
    public string Details => string.Join(" \u00b7 ", new[] { Track.Album, Track.Plays > 0 ? $"{Track.Plays:N0} plays" : null }.OfType<string>());

    [ObservableProperty] public partial bool IsCurrent { get; set; }

    /// <summary>"✓" downloaded, "↓42%" on its way, "✗" failed, or nothing.</summary>
    [ObservableProperty] public partial string DownloadMark { get; set; } = "";
    [ObservableProperty] public partial string? DownloadTip { get; set; }
}

/// <summary>
/// The Radio tab: your stations, the Omarchy anthem, cliamp's stations (refreshed from
/// radio.cliamp.stream at start-up), and Radio Browser search results, filtered as you type.
/// Playing goes through the owner (<see cref="MainViewModel"/>).
/// </summary>
public sealed partial class RadioViewModel : ObservableObject
{
    private readonly RadioDirectory _directory;
    private readonly Action<RadioStation> _play;
    private readonly Action<RadioStation> _addToPlaylist;
    private List<RadioStation> _mine;
    private IReadOnlyList<RadioStation> _cliamp = RadioStation.CliampStations;
    private IReadOnlyList<RadioStation> _online = [];
    private CancellationTokenSource? _search;

    private readonly Action<RadioStation, IReadOnlyList<StationTrack>, int> _playTrack;
    private readonly Action<RadioStation, IEnumerable<StationTrack>> _addTracks;
    private IReadOnlyList<StationTrack> _tracks = [];
    private string _stationFilter = "";
    private CancellationTokenSource? _tracksLoad;

    public RadioViewModel(RadioDirectory directory, IEnumerable<RadioStation> myStations, Action<RadioStation> play, Action<RadioStation> addToPlaylist,
        Action<RadioStation, IReadOnlyList<StationTrack>, int> playTrack, Action<RadioStation, IEnumerable<StationTrack>> addTracks, bool withoutSsl = false)
    {
        _directory = directory;
        _play = play;
        _addToPlaylist = addToPlaylist;
        _playTrack = playTrack;
        _addTracks = addTracks;
        _mine = myStations.Select(s => s with { Source = StationSource.Custom }).ToList();
        WithoutSsl = withoutSsl;
        Rebuild();
    }

    /// <summary>
    /// No secure connections, for networks that don't allow them: searches go over plain HTTP, and only
    /// stations with plain HTTP streams are listed (which leaves out cliamp's, so its list isn't fetched).
    /// </summary>
    [ObservableProperty] public partial bool WithoutSsl { get; set; }

    partial void OnWithoutSslChanged(bool value)
    {
        if (_mine is null) return; // still constructing
        Rebuild();
        Message = value ? "Only stations that need no SSL are listed. Type a name and press Search online to find more." : "";
        if (!value && !_cliampFetched) _ = RefreshCliampAsync();
        WithoutSslChanged?.Invoke();
    }

    private bool _cliampFetched;

    /// <summary>Raised when <see cref="WithoutSsl"/> changes, for saving.</summary>
    public event Action? WithoutSslChanged;

    /// <summary>Raised when something the user asked for failed, for the error dialog.</summary>
    public event Action<Problem>? ProblemRaised;

    /// <summary>Turns SSL off and searches again (the error dialog's button).</summary>
    public void SearchWithoutSsl()
    {
        WithoutSsl = true;
        SearchOnlineCommand.Execute(null);
    }

    public ObservableCollection<StationItem> Stations { get; } = [];
    public ObservableCollection<StationTrackItem> Tracks { get; } = [];

    /// <summary>The station whose songs are listed, while the track list is open.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowingTracks), nameof(ShowingStations), nameof(TracksHeader))]
    public partial RadioStation? TracksStation { get; set; }

    public bool ShowingTracks => TracksStation is not null;
    public bool ShowingStations => TracksStation is null;
    public string TracksHeader => TracksStation is { } s ? $"{s.Name} \u00b7 {_tracks.Count} tracks" : "";

    [ObservableProperty] public partial StationTrackItem? SelectedTrack { get; set; }
    /// <summary>Every selected song (Ctrl-click and Shift-click pick several), in the order they were picked.</summary>
    public ObservableCollection<StationTrackItem> SelectedTracks { get; } = [];
    /// <summary>The selected songs, in the list's order.</summary>
    public IReadOnlyList<StationTrack> PickedTracks =>
        (SelectedTracks.Count > 0 ? SelectedTracks.OrderBy(t => t.Number) : SelectedTrack is { } one ? [one] : Enumerable.Empty<StationTrackItem>()).Select(t => t.Track).ToList();

    /// <summary>Raised when the song list is filled again, for its download marks.</summary>
    public event Action? TracksListed;
    [ObservableProperty] public partial bool IsLoadingTracks { get; set; }
    public IReadOnlyList<RadioStation> MyStations => _mine;

    [ObservableProperty] public partial string Filter { get; set; } = "";
    [ObservableProperty] public partial StationItem? Selected { get; set; }
    [ObservableProperty] public partial string NewName { get; set; } = "";
    [ObservableProperty] public partial string NewUrl { get; set; } = "";
    [ObservableProperty] public partial string Message { get; set; } = "";
    [ObservableProperty] public partial bool IsSearching { get; set; }

    /// <summary>The URL of what's playing, to highlight its row.</summary>
    public string? PlayingUrl
    {
        get;
        set
        {
            field = value;
            foreach (var item in Stations) item.IsCurrent = item.Station.Url == value;
            foreach (var item in Tracks) item.IsCurrent = item.Track.Url == value;
        }
    }

    /// <summary>Raised when your stations change, for saving.</summary>
    public event Action? MyStationsChanged;

    partial void OnFilterChanged(string value)
    {
        if (ShowingTracks) RebuildTracks(); else Rebuild();
    }

    // ---- A station's track list ----------------------------------------------------------

    /// <summary>Opens a station's song list (from the selected row, or the row's own Tracks button).</summary>
    [RelayCommand]
    private async Task OpenTracks(StationItem? item)
    {
        item ??= Selected;
        if (item is not { HasTracks: true }) { Message = "Only cliamp's stations list their songs."; return; }
        _tracksLoad?.Cancel();
        var load = _tracksLoad = new CancellationTokenSource();
        _stationFilter = Filter;
        _tracks = [];
        TracksStation = item.Station;
        Filter = "";
        Tracks.Clear();
        IsLoadingTracks = true;
        Message = $"Loading {item.Name}'s tracks\u2026";
        try
        {
            _tracks = await _directory.GetTracksAsync(item.Station, load.Token);
            if (load != _tracksLoad) return;
            Message = _tracks.Count == 0 ? $"{item.Name} lists no tracks." : "Double-click a track to play it, or right-click to download it.";
            OnPropertyChanged(nameof(TracksHeader));
            RebuildTracks();
        }
        catch (HttpRequestException ex) { if (load == _tracksLoad) Report($"Couldn't load {item.Name}'s tracks", ex); }
        catch (OperationCanceledException) { }
        finally { if (load == _tracksLoad) IsLoadingTracks = false; }
    }

    [RelayCommand]
    private void BackToStations()
    {
        _tracksLoad?.Cancel();
        TracksStation = null;
        Tracks.Clear();
        Filter = _stationFilter;
        Message = "";
    }

    [RelayCommand]
    private void PlaySelectedTrack()
    {
        if (TracksStation is not { } station || SelectedTrack is not { } item) return;
        var index = _tracks.ToList().IndexOf(item.Track);
        if (index >= 0) _playTrack(station, _tracks, index);
    }

    [RelayCommand]
    private void AddSelectedTrackToPlaylist()
    {
        if (TracksStation is { } station && PickedTracks is { Count: > 0 } picked) _addTracks(station, picked);
    }

    [RelayCommand]
    private void AddAllTracksToPlaylist()
    {
        if (TracksStation is { } station && Tracks.Count > 0) _addTracks(station, Tracks.Select(t => t.Track));
    }

    private void RebuildTracks()
    {
        var keep = SelectedTrack?.Track.Url;
        var filter = Filter.Trim();
        Tracks.Clear();
        for (var i = 0; i < _tracks.Count; i++)
        {
            var t = _tracks[i];
            if (filter.Length > 0 && !(t.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase) || (t.Album?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false)))
                continue;
            Tracks.Add(new StationTrackItem(t, i + 1) { IsCurrent = t.Url == PlayingUrl });
        }
        SelectedTrack = Tracks.FirstOrDefault(t => t.Track.Url == keep);
        TracksListed?.Invoke();
    }

    /// <summary>Fetches cliamp's current list (the built-in copy stands in until then, or if offline).</summary>
    public async Task RefreshCliampAsync()
    {
        if (WithoutSsl) return;
        _cliampFetched = true;
        _cliamp = await _directory.GetCliampStationsAsync();
        Rebuild();
    }

    [RelayCommand]
    private async Task SearchOnline()
    {
        var query = Filter.Trim();
        if (query.Length < 2) { Message = "Type at least two letters to search Radio Browser."; return; }
        _search?.Cancel();
        var search = _search = new CancellationTokenSource();
        IsSearching = true;
        Message = $"Searching Radio Browser for “{query}”…";
        try
        {
            _online = await _directory.SearchAsync(query, withoutSsl: WithoutSsl, ct: search.Token);
            Message = _online.Count == 0 ? $"No stations found for “{query}”{(WithoutSsl ? " that need no SSL" : "")}."
                : $"{_online.Count} stations found online (from radio-browser.info{(WithoutSsl ? ", without SSL" : "")}).";
            Rebuild();
        }
        catch (HttpRequestException ex) { if (_search == search) Report("The station search didn't work", ex, search: true); }
        catch (OperationCanceledException) { }
        finally { if (_search == search) IsSearching = false; }
    }

    private void Report(string title, Exception ex, bool search = false)
    {
        var problem = Problem.From(title, ex);
        Message = $"{title}: {problem.Reason}";
        ProblemRaised?.Invoke(problem with { CanSearchWithoutSsl = search && !WithoutSsl && problem.Kind == ProblemKind.Secure });
    }

    [RelayCommand]
    private void PlaySelected()
    {
        if (ShowingTracks) { PlaySelectedTrack(); return; }
        if (Selected is { } item) _play(item.Station);
    }

    [RelayCommand]
    private void AddSelectedToPlaylist()
    {
        if (Selected is { } item) _addToPlaylist(item.Station);
    }

    /// <summary>Plays whatever is in the URL box (a stream, a playlist URL, or a file on a server).</summary>
    [RelayCommand]
    private void PlayUrl()
    {
        if (UrlStation() is not { } station) return;
        // A YouTube or SoundCloud page is listed on the Web tab, where its title (or playlist) shows.
        if (YtDlp.Handles(station.Url) && WebPageRequested is { } openPage) { NewUrl = ""; openPage(station.Url); }
        else _play(station);
    }

    /// <summary>Raised for a YouTube, SoundCloud... address typed in the URL box.</summary>
    public event Action<string>? WebPageRequested;

    /// <summary>Keeps the URL box's stream, or the selected search result, in "my stations".</summary>
    [RelayCommand]
    private void Save()
    {
        var station = UrlStation(quiet: true) ?? (Selected is { IsMine: false } item ? item.Station : null);
        if (station is null) { Message = "Enter a stream URL (or pick a station) to save."; return; }
        if (_mine.Any(s => s.Url == station.Url)) { Message = $"{station.Name} is already in your stations."; return; }
        _mine.Insert(0, station with { Source = StationSource.Custom });
        NewName = NewUrl = "";
        Message = $"Saved {station.Name}.";
        Rebuild();
        MyStationsChanged?.Invoke();
    }

    [RelayCommand]
    private void RemoveSelected()
    {
        if (Selected is not { IsMine: true } item) { Message = "Only your own stations can be removed."; return; }
        _mine.RemoveAll(s => s.Url == item.Station.Url);
        Message = $"Removed {item.Name}.";
        Rebuild();
        MyStationsChanged?.Invoke();
    }

    /// <summary>Steps through the visible stations (for Next / Previous while the radio plays).</summary>
    public RadioStation? Neighbour(string? url, int step)
    {
        if (Stations.Count == 0) return null;
        var index = Stations.ToList().FindIndex(s => s.Station.Url == url);
        if (index < 0) return null;
        return Stations[((index + step) % Stations.Count + Stations.Count) % Stations.Count].Station;
    }

    private RadioStation? UrlStation(bool quiet = false)
    {
        var url = NewUrl.Trim();
        if (url.Length == 0) return null;
        if (!url.Contains("://", StringComparison.Ordinal)) url = "http://" + url;
        if (!PlaylistFiles.IsUrl(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            if (!quiet) Message = "That isn't an http(s) address.";
            return null;
        }
        var name = string.IsNullOrWhiteSpace(NewName) ? new Track(url).Title : NewName.Trim();
        return new RadioStation(name, uri.ToString(), "", uri.Host, StationSource.Custom);
    }

    private void Rebuild()
    {
        var keep = Selected?.Station.Url;
        var filter = Filter.Trim();
        bool Matches(RadioStation s) => filter.Length == 0
            || s.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || s.Genre.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || s.Description.Contains(filter, StringComparison.OrdinalIgnoreCase);

        var seen = new HashSet<string>();
        Stations.Clear();
        foreach (var s in _mine.Concat([RadioStation.OmarchyAnthem]).Concat(_cliamp).Where(Matches).Concat(_online))
            if (!(WithoutSsl && s.NeedsSsl) && seen.Add(s.Url)) Stations.Add(new StationItem(s) { IsCurrent = s.Url == PlayingUrl });
        Selected = Stations.FirstOrDefault(s => s.Station.Url == keep);
    }
}
