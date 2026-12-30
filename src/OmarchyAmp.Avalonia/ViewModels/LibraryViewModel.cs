using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OmarchyAmp.Core;

namespace OmarchyAmp.Avalonia.ViewModels;

/// <summary>A row in the Library tab: a folder (artist, album, playlist) or a track.</summary>
public sealed partial class LibraryItem : ObservableObject
{
    public LibraryItem(LibraryFolder folder)
    {
        Folder = folder;
        Name = folder.Title;
        Details = folder.Details ?? "";
    }

    public LibraryItem(StationTrack track, int number)
    {
        Track = track;
        Number = number;
        Name = track.DisplayName;
        Details = string.Join(" · ", new[] { track.Album, track.Format?.ToUpperInvariant() }.OfType<string>());
        Length = track.Duration is { } d ? TimeText.Format(d) : "";
    }

    public LibraryFolder? Folder { get; }
    public StationTrack? Track { get; }
    public bool IsFolder => Folder is not null;
    public int Number { get; }
    public string NumberText => IsFolder ? "›" : $"{Number}.";
    public string Name { get; }
    public string Details { get; }
    public string Length { get; } = "";

    [ObservableProperty] public partial bool IsCurrent { get; set; }
}

/// <summary>
/// The Library tab: music on your own Navidrome, Jellyfin or Plex server, browsed as Artists,
/// Albums and Playlists. Opening a track plays it and the rest of the list follows it, as with a
/// station's tracks. Playing goes through the owner (<see cref="MainViewModel"/>).
/// </summary>
public sealed partial class LibraryViewModel : ObservableObject
{
    private readonly HttpClient _http;
    private readonly Action<string, IReadOnlyList<StationTrack>, int> _playTracks;
    private readonly Action<string, IEnumerable<StationTrack>> _addTracks;
    private readonly List<MediaServer> _servers;
    private IMusicLibrary? _library;
    private CancellationTokenSource? _load;

    /// <summary>Where we are: each level's folder (null at the top), what it holds, and the filter and row it was left at.</summary>
    private readonly List<Level> _path = [];
    private LibraryListing _listing = new([], []);

    private sealed record Level(LibraryFolder? Folder, LibraryListing Listing)
    {
        public string Filter { get; set; } = "";
        public string? Selected { get; set; }
    }

    public LibraryViewModel(HttpClient http, IEnumerable<MediaServer> servers, string? lastServer,
        Action<string, IReadOnlyList<StationTrack>, int> playTracks, Action<string, IEnumerable<StationTrack>> addTracks, string? downloadsFolder = null)
    {
        _http = http;
        _playTracks = playTracks;
        _addTracks = addTracks;
        _servers = servers.Where(s => !s.IsDownloads).ToList();
        // The downloads folder comes first: it's always there, and plays without the internet.
        if (downloadsFolder is not null) Servers.Add(DownloadsEntry(downloadsFolder));
        foreach (var s in _servers) Servers.Add(s);
        Server = Servers.FirstOrDefault(s => s.Name == lastServer) ?? _servers.FirstOrDefault() ?? Servers.FirstOrDefault();
    }

    private static MediaServer DownloadsEntry(string folder) => new(MediaServerKind.Downloads, "Downloads", folder);

    /// <summary>Points the Downloads entry at another folder (and shows it, if it's showing).</summary>
    public void SetDownloadsFolder(string folder)
    {
        var at = Servers.ToList().FindIndex(s => s.IsDownloads);
        var showing = Server?.IsDownloads == true;
        var entry = DownloadsEntry(folder);
        if (at >= 0) Servers[at] = entry;
        else Servers.Insert(0, entry);
        if (showing) Server = entry;
    }

    /// <summary>The window offers a folder picker when this is raised.</summary>
    public event Action? ChooseDownloadsFolderRequested;

    [RelayCommand]
    private void ChooseDownloadsFolder() => ChooseDownloadsFolderRequested?.Invoke();

    public bool IsDownloads => Server?.IsDownloads == true;
    public bool CanRemove => Server is { IsDownloads: false };

    public ObservableCollection<MediaServer> Servers { get; } = [];
    public ObservableCollection<LibraryItem> Items { get; } = [];
    public IReadOnlyList<MediaServer> SavedServers => _servers;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasServer), nameof(NoServer), nameof(IsDownloads), nameof(CanRemove))]
    public partial MediaServer? Server { get; set; }

    public bool HasServer => Server is not null;
    public bool NoServer => Server is null;

    [ObservableProperty] public partial LibraryItem? Selected { get; set; }
    [ObservableProperty] public partial string Filter { get; set; } = "";
    [ObservableProperty] public partial string Message { get; set; } = "";
    [ObservableProperty] public partial bool IsLoading { get; set; }

    /// <summary>"Artists › Radiohead › OK Computer" ("Library" at the top).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoBack))]
    public partial string Location { get; set; } = "";

    public bool CanGoBack => _path.Count > 1;

    /// <summary>The URL of what's playing, to highlight its row.</summary>
    public string? PlayingUrl
    {
        get;
        set
        {
            field = value;
            foreach (var item in Items) item.IsCurrent = item.Track?.Url == value && value is not null;
        }
    }

    /// <summary>Raised when servers are added or removed, or another is chosen, for saving.</summary>
    public event Action? ServersChanged;

    /// <summary>The window shows the sign-in dialog when this is raised.</summary>
    public event Action? AddServerRequested;

    partial void OnServerChanged(MediaServer? value)
    {
        _library = value is null ? null : MusicLibrary.Open(value, _http);
        _path.Clear();
        Items.Clear();
        _listing = new([], []);
        Location = "";
        Message = value is null ? "Add a Navidrome, Jellyfin or Plex server to browse its music." : "";
        if (value is not null) _ = OpenAsync(null);
        ServersChanged?.Invoke();
    }

    partial void OnFilterChanged(string value) => Rebuild();

    [RelayCommand]
    private void AddServer() => AddServerRequested?.Invoke();

    /// <summary>Adds (or, with the same name, replaces) a signed-in server and shows it.</summary>
    public void AddSignedIn(MediaServer server)
    {
        var existing = _servers.FindIndex(s => s.Name == server.Name);
        if (existing >= 0)
        {
            Servers[Servers.IndexOf(_servers[existing])] = server;
            _servers[existing] = server;
        }
        else
        {
            _servers.Add(server);
            Servers.Add(server);
        }
        Server = null; // re-open even when the name didn't change
        Server = server;
    }

    [RelayCommand]
    private void RemoveServer()
    {
        if (Server is not { IsDownloads: false } server) return;
        _servers.Remove(server);
        Servers.Remove(server);
        Server = _servers.FirstOrDefault() ?? Servers.FirstOrDefault();
        Message = $"Removed {server.Name}.";
    }

    [RelayCommand]
    private Task Refresh() => _path.Count == 0 ? OpenAsync(null) : Reload();

    private async Task Reload()
    {
        var folder = _path[^1].Folder;
        _path.RemoveAt(_path.Count - 1);
        await OpenAsync(folder, keepFilter: true);
    }

    /// <summary>Opens the selected row: a folder shows its contents, a track plays (the rest follow).</summary>
    [RelayCommand]
    private async Task OpenSelected(LibraryItem? item)
    {
        item ??= Selected;
        if (item?.Folder is { } folder)
        {
            if (_path.Count > 0) { _path[^1].Filter = Filter; _path[^1].Selected = Selected?.Name; }
            await OpenAsync(folder);
        }
        else if (item?.Track is not null) PlaySelected();
    }

    /// <summary>Up a level, back to the row you opened (no need to ask the server again).</summary>
    [RelayCommand]
    private void Back()
    {
        if (_path.Count < 2) return;
        _path.RemoveAt(_path.Count - 1);
        ShowLevel();
    }

    [RelayCommand]
    private void Home()
    {
        if (_path.Count < 2) return;
        _path.RemoveRange(1, _path.Count - 1);
        ShowLevel();
    }

    private void ShowLevel()
    {
        _load?.Cancel();
        IsLoading = false;
        var level = _path[^1];
        _listing = level.Listing;
        ShowLocation();
        Filter = level.Filter;
        Rebuild(level.Selected);
        Message = "";
    }

    private void ShowLocation() =>
        Location = _path.Count < 2 ? "Library" : string.Join(" › ", _path.Select(p => p.Folder?.Title).OfType<string>());

    [RelayCommand]
    private void PlaySelected()
    {
        if (Selected?.Track is not { } track) return;
        var tracks = VisibleTracks();
        var index = tracks.ToList().IndexOf(track);
        if (index >= 0) _playTracks(SourceName(), tracks, index);
    }

    /// <summary>Adds the selected track, or every track in the selected album or playlist.</summary>
    [RelayCommand]
    private async Task AddSelectedToPlaylist()
    {
        if (Selected is not { } item) return;
        if (item.Track is { } track) { _addTracks(SourceName(), [track]); return; }
        if (item.Folder is not { Kind: LibraryFolderKind.Album or LibraryFolderKind.Playlist } folder || _library is null)
        {
            Message = "Open an artist to add their albums; albums and playlists can be added whole.";
            return;
        }
        try
        {
            IsLoading = true;
            var listing = await _library.BrowseAsync(folder);
            _addTracks($"{folder.Title}", listing.Tracks);
        }
        catch (HttpRequestException ex) { Report($"Couldn't read {folder.Title}", ex); }
        finally { IsLoading = false; }
    }

    [RelayCommand]
    private void AddAllToPlaylist()
    {
        var tracks = VisibleTracks();
        if (tracks.Count > 0) _addTracks(SourceName(), tracks);
        else Message = "Open an album or playlist first.";
    }

    private IReadOnlyList<StationTrack> VisibleTracks() => Items.Select(i => i.Track).OfType<StationTrack>().ToList();

    /// <summary>The name shown before a track's title: the album or playlist, else the server.</summary>
    private string SourceName() => _path.Count > 0 && _path[^1].Folder is { Kind: LibraryFolderKind.Album or LibraryFolderKind.Playlist } f ? f.Title : Server?.Name ?? "Library";

    private async Task OpenAsync(LibraryFolder? folder, bool keepFilter = false)
    {
        if (_library is not { } library) return;
        _load?.Cancel();
        var load = _load = new CancellationTokenSource();
        IsLoading = true;
        Message = folder is null ? (library.Server.IsDownloads ? "Reading your downloads…" : $"Connecting to {library.Server.Name}…") : $"Loading {folder.Title}…";
        try
        {
            var listing = await library.BrowseAsync(folder, load.Token);
            if (load != _load) return;
            _path.Add(new Level(folder, listing));
            _listing = listing;
            ShowLocation();
            if (!keepFilter) Filter = "";
            Rebuild();
            Message = folder is null ? (library.Server.IsDownloads ? $"Your downloads, in {library.Server.Url}: they play without the internet." : $"{library.Server.KindLabel} at {library.Server.Url}")
                : listing.Tracks.Count > 0 ? $"{MusicLibrary.Count(listing.Tracks.Count, "track")}. Double-click one to play it; the rest follow."
                : listing.Folders.Count > 0 ? MusicLibrary.Count(listing.Folders.Count, Noun(folder.Kind))
                : "Nothing here.";
        }
        catch (HttpRequestException ex) { if (load == _load) Report(folder is null ? $"Couldn't open {library.Server.Name}" : $"Couldn't open {folder.Title}", ex); }
        catch (OperationCanceledException) { }
        finally { if (load == _load) IsLoading = false; }
    }

    private static string Noun(LibraryFolderKind kind) => kind switch
    {
        LibraryFolderKind.Artists => "artist",
        LibraryFolderKind.Playlists => "playlist",
        _ => "album",
    };

    private void Rebuild(string? select = null)
    {
        select ??= Selected?.Name;
        var filter = Filter.Trim();
        bool Matches(string? s) => s?.Contains(filter, StringComparison.OrdinalIgnoreCase) ?? false;
        Items.Clear();
        foreach (var f in _listing.Folders)
            if (filter.Length == 0 || Matches(f.Title) || Matches(f.Details)) Items.Add(new LibraryItem(f));
        for (var i = 0; i < _listing.Tracks.Count; i++)
        {
            var t = _listing.Tracks[i];
            if (filter.Length == 0 || Matches(t.DisplayName) || Matches(t.Album))
                Items.Add(new LibraryItem(t, i + 1) { IsCurrent = t.Url == PlayingUrl && PlayingUrl is not null });
        }
        Selected = Items.FirstOrDefault(i => i.Name == select) ?? Items.FirstOrDefault();
        OnPropertyChanged(nameof(CanGoBack));
    }

    /// <summary>Raised when something the user asked for failed, for the error dialog.</summary>
    public event Action<Problem>? ProblemRaised;

    private void Report(string title, Exception ex)
    {
        var problem = Problem.From(title, ex);
        Message = problem.Reason;
        ProblemRaised?.Invoke(problem);
    }
}
