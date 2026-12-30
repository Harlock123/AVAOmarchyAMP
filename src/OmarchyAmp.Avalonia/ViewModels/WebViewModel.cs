using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OmarchyAmp.Core;

namespace OmarchyAmp.Avalonia.ViewModels;

/// <summary>
/// The Web tab: YouTube and SoundCloud searches, and any page yt-dlp can read (a video, a
/// playlist, a channel, a Bandcamp album). Rows are <see cref="LibraryItem"/>s: playlists open
/// like folders, and playing a track lets the rest of the list follow it.
/// </summary>
public sealed partial class WebViewModel : ObservableObject
{
    private readonly YtDlp _ytDlp;
    private readonly Action<string, IReadOnlyList<StationTrack>, int> _playTracks;
    private readonly Action<string, IEnumerable<StationTrack>> _addTracks;
    private CancellationTokenSource? _load;

    /// <summary>Each list opened so far (the search first), with the filter and row it was left at.</summary>
    private readonly List<Level> _path = [];
    private LibraryListing _listing = new([], []);

    private sealed record Level(string Title, string Address, bool Nested, LibraryListing Listing)
    {
        public string Filter { get; set; } = "";
        public string? Selected { get; set; }
    }

    public WebViewModel(YtDlp ytDlp, WebSite site, Action<string, IReadOnlyList<StationTrack>, int> playTracks, Action<string, IEnumerable<StationTrack>> addTracks)
    {
        _ytDlp = ytDlp;
        _playTracks = playTracks;
        _addTracks = addTracks;
        Site = site;
        Message = ytDlp.IsAvailable ? Hint : "";
    }

    public static IReadOnlyList<WebSite> Sites { get; } = Enum.GetValues<WebSite>();
    public ObservableCollection<LibraryItem> Items { get; } = [];

    [ObservableProperty] public partial WebSite Site { get; set; }
    [ObservableProperty] public partial string Query { get; set; } = "";
    [ObservableProperty] public partial LibraryItem? Selected { get; set; }
    [ObservableProperty] public partial string Filter { get; set; } = "";
    [ObservableProperty] public partial string Message { get; set; } = "";
    [ObservableProperty] public partial bool IsLoading { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanGoBack), nameof(HasList))]
    public partial string Location { get; set; } = "";

    public bool CanGoBack => _path.Count > 1;
    public bool HasList => _path.Count > 0;

    /// <summary>False when yt-dlp isn't installed: the tab then says how to get it.</summary>
    public bool IsAvailable => _ytDlp.IsAvailable;
    public bool NotAvailable => !IsAvailable;
    public bool ShowWelcome => IsAvailable && _path.Count == 0 && !IsLoading;

    public const string Hint = "Search YouTube or SoundCloud, or paste a link: a video, a playlist, a channel, a Bandcamp album…";

    /// <summary>How to install yt-dlp here.</summary>
    public static string InstallHint =>
        OperatingSystem.IsWindows() ? "winget install yt-dlp.yt-dlp"
        : OperatingSystem.IsMacOS() ? "brew install yt-dlp"
        : "sudo pacman -S yt-dlp   (or your package manager, or pipx install yt-dlp)";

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

    /// <summary>Raised when the site changes, for saving.</summary>
    public event Action? SiteChanged;

    partial void OnSiteChanged(WebSite value) => SiteChanged?.Invoke();
    partial void OnFilterChanged(string value) => Rebuild();
    partial void OnIsLoadingChanged(bool value) => OnPropertyChanged(nameof(ShowWelcome));

    /// <summary>Searches for the words in the box, or lists the address pasted there.</summary>
    [RelayCommand]
    private async Task Search()
    {
        var query = Query.Trim();
        if (query.Length == 0) { Message = Hint; return; }
        if (!query.Contains("://", StringComparison.Ordinal) && LooksLikeAddress(query)) query = "https://" + query;
        _path.Clear();
        await LoadAsync(query, null);
    }

    /// <summary>Lists an address (from the Radio tab's URL box, say) as if it had been pasted here.</summary>
    public Task OpenAddress(string url)
    {
        Query = url;
        return Search();
    }

    /// <summary>"youtube.com/watch?v=..." typed without https://.</summary>
    private static bool LooksLikeAddress(string text) =>
        !text.Contains(' ', StringComparison.Ordinal) && text.Contains('.', StringComparison.Ordinal) && text.Contains('/', StringComparison.Ordinal);

    /// <summary>Asks again for the list on show (F5).</summary>
    [RelayCommand]
    private async Task Refresh()
    {
        if (_path.Count == 0) return;
        var level = _path[^1];
        _path.RemoveAt(_path.Count - 1);
        await LoadAsync(level.Address, level.Nested ? level.Title : null);
    }

    /// <summary>Opens the selected row: a playlist shows its tracks, a track plays (the rest follow).</summary>
    [RelayCommand]
    private async Task OpenSelected(LibraryItem? item)
    {
        item ??= Selected;
        if (item?.Folder is { } folder)
        {
            if (_path.Count > 0) { _path[^1].Filter = Filter; _path[^1].Selected = Selected?.Name; }
            await LoadAsync(folder.Id, folder.Title);
        }
        else if (item?.Track is not null) PlaySelected();
    }

    [RelayCommand]
    private void Back()
    {
        if (_path.Count < 2) return;
        _path.RemoveAt(_path.Count - 1);
        _load?.Cancel();
        IsLoading = false;
        var level = _path[^1];
        _listing = level.Listing;
        ShowLocation();
        Filter = level.Filter;
        Rebuild(level.Selected);
        Message = Summary(_listing);
    }

    [RelayCommand]
    private void PlaySelected()
    {
        if (Selected?.Track is not { } track) return;
        var tracks = VisibleTracks();
        var index = tracks.ToList().IndexOf(track);
        if (index >= 0) _playTracks(SourceName(), tracks, index);
    }

    /// <summary>Adds the selected track, or every track in the selected playlist.</summary>
    [RelayCommand]
    private async Task AddSelectedToPlaylist()
    {
        if (Selected is not { } item) return;
        if (item.Track is { } track) { _addTracks(SourceName(), [track]); return; }
        if (item.Folder is not { } folder) return;
        try
        {
            IsLoading = true;
            Message = $"Reading {folder.Title}…";
            var listing = await _ytDlp.ListAsync(folder.Id, Site);
            _addTracks(folder.Title, listing.Listing.Tracks);
            Message = Summary(_listing);
        }
        catch (YtDlpException ex) { Report($"Couldn't read {folder.Title}", ex); }
        finally { IsLoading = false; }
    }

    [RelayCommand]
    private void AddAllToPlaylist()
    {
        var tracks = VisibleTracks();
        if (tracks.Count > 0) _addTracks(SourceName(), tracks);
        else Message = "Nothing to add: search, or open a playlist, first.";
    }

    private IReadOnlyList<StationTrack> VisibleTracks() => Items.Select(i => i.Track).OfType<StationTrack>().ToList();

    /// <summary>The name shown before a track's title: the playlist, else the site.</summary>
    private string SourceName() => _path.Count > 1 ? _path[^1].Title : YtDlp.SiteName(Site);

    private async Task LoadAsync(string address, string? title)
    {
        // Looked for again each time, so installing yt-dlp while the app runs works.
        OnPropertyChanged(nameof(IsAvailable));
        OnPropertyChanged(nameof(NotAvailable));
        OnPropertyChanged(nameof(ShowWelcome));
        if (!_ytDlp.IsAvailable)
        {
            Message = YtDlp.NotInstalled;
            return;
        }
        _load?.Cancel();
        var load = _load = new CancellationTokenSource();
        IsLoading = true;
        Message = title is not null ? $"Reading {title}…"
            : PlaylistFiles.IsUrl(address) ? "Asking yt-dlp what's there…"
            : $"Searching {YtDlp.SiteName(Site)}…";
        try
        {
            var result = await Task.Run(() => _ytDlp.ListAsync(address, Site, load.Token), load.Token);
            if (load != _load) return;
            _path.Add(new Level(title ?? result.Title, address, title is not null, result.Listing));
            _listing = result.Listing;
            ShowLocation();
            Filter = "";
            Rebuild();
            Message = Summary(_listing);
        }
        catch (YtDlpException ex) { if (load == _load) Report("Couldn't read that from the web", ex); }
        catch (OperationCanceledException) { }
        finally
        {
            if (load == _load) IsLoading = false;
            OnPropertyChanged(nameof(ShowWelcome));
        }
    }

    private static string Summary(LibraryListing listing) =>
        listing.Tracks.Count > 0 ? $"{MusicLibrary.Count(listing.Tracks.Count, "track")}. Double-click one to play it; the rest follow."
        : listing.Folders.Count > 0 ? MusicLibrary.Count(listing.Folders.Count, "playlist")
        : "Nothing found.";

    private void ShowLocation() => Location = string.Join(" › ", _path.Select(p => p.Title));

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
        OnPropertyChanged(nameof(HasList));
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
