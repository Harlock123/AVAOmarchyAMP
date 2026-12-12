namespace OmarchyAmp.Core;

public enum RepeatMode { Off, All, One }

/// <summary>
/// An ordered list of tracks with a current position, shuffle and repeat. Shuffle plays every
/// track once in a random order before any repeats, as cliamp and Winamp do.
/// </summary>
public sealed class Playlist
{
    /// <summary>File extensions the player can open (lower case, with the dot).</summary>
    public static readonly IReadOnlySet<string> SupportedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".ogg", ".oga", ".wav", ".flac", ".m4a", ".aac", ".opus", ".wma", ".aiff", ".aif",
    };

    private readonly List<Track> _tracks = [];
    private readonly Random _random;
    private List<int> _shuffleOrder = [];
    private int _shufflePosition = -1;

    public Playlist(Random? random = null) => _random = random ?? Random.Shared;

    public IReadOnlyList<Track> Tracks => _tracks;
    public int CurrentIndex { get; private set; } = -1;
    public Track? Current => CurrentIndex >= 0 && CurrentIndex < _tracks.Count ? _tracks[CurrentIndex] : null;
    public RepeatMode Repeat { get; set; } = RepeatMode.Off;

    public bool Shuffle
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            if (value) Reshuffle(keepCurrentFirst: true);
        }
    }

    public event Action? Changed;

    public static bool IsSupported(string path) => SupportedExtensions.Contains(System.IO.Path.GetExtension(path));

    /// <summary>
    /// Adds files; the supported files inside folders (recursively, sorted by path); the entries
    /// of local M3U/PLS playlists; and http(s) URLs, as streams.
    /// </summary>
    public int Add(IEnumerable<string> paths) => AddEntries(paths.Select(p => new PlaylistEntry(p, null)));

    /// <summary>Adds one stream (or remote file) with a title, such as a radio station.</summary>
    public Track? AddStream(string url, string? title) => AddEntries([new PlaylistEntry(url, title)]) > 0 ? _tracks[^1] : null;

    public int AddEntries(IEnumerable<PlaylistEntry> entries, int depth = 0)
    {
        var added = 0;
        foreach (var (path, title) in entries)
        {
            if (PlaylistFiles.IsUrl(path))
            {
                _tracks.Add(new Track(path, title));
                added++;
            }
            else if (Directory.Exists(path))
            {
                var files = Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
                    .Where(IsSupported)
                    .Order(StringComparer.OrdinalIgnoreCase);
                foreach (var file in files) { _tracks.Add(new Track(file)); added++; }
            }
            else if (File.Exists(path) && PlaylistFiles.IsPlaylistPath(path) && depth < 3)
            {
                // A playlist's entries, relative to its folder. Nested lists are followed a few levels deep.
                IReadOnlyList<PlaylistEntry> inner;
                try { inner = PlaylistFiles.Parse(File.ReadAllText(path), Path.GetDirectoryName(Path.GetFullPath(path))); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                var before = _tracks.Count;
                AddEntriesQuietly(inner, depth + 1);
                added += _tracks.Count - before;
            }
            else if (File.Exists(path) && IsSupported(path))
            {
                _tracks.Add(new Track(path, title));
                added++;
            }
        }
        if (added > 0)
        {
            if (Shuffle) Reshuffle(keepCurrentFirst: true);
            Changed?.Invoke();
        }
        return added;
    }

    private void AddEntriesQuietly(IReadOnlyList<PlaylistEntry> entries, int depth)
    {
        var handler = Changed;
        Changed = null;
        try { AddEntries(entries, depth); }
        finally { Changed = handler; }
    }

    public void RemoveAt(int index)
    {
        if (index < 0 || index >= _tracks.Count) return;
        _tracks.RemoveAt(index);
        if (index < CurrentIndex) CurrentIndex--;
        else if (index == CurrentIndex) CurrentIndex = -1;
        if (Shuffle) Reshuffle(keepCurrentFirst: true);
        Changed?.Invoke();
    }

    public void Clear()
    {
        _tracks.Clear();
        CurrentIndex = -1;
        _shuffleOrder = [];
        _shufflePosition = -1;
        Changed?.Invoke();
    }

    /// <summary>Makes a track current (as when it is double-clicked).</summary>
    public Track? Select(int index)
    {
        if (index < 0 || index >= _tracks.Count) return null;
        CurrentIndex = index;
        if (Shuffle) _shufflePosition = Math.Max(0, _shuffleOrder.IndexOf(index));
        return Current;
    }

    /// <summary>
    /// The track after the current one, or null at the end of the list when not repeating.
    /// <paramref name="automatic"/> is true when a track has just played out, which is when
    /// "repeat one" replays it; pressing Next always moves on.
    /// </summary>
    public Track? Next(bool automatic = false)
    {
        if (_tracks.Count == 0) return null;
        if (automatic && Repeat == RepeatMode.One && Current is not null) return Current;
        if (Shuffle)
        {
            if (_shufflePosition + 1 >= _shuffleOrder.Count)
            {
                if (Repeat == RepeatMode.Off && automatic) return null;
                Reshuffle(keepCurrentFirst: false);
                _shufflePosition = -1;
            }
            CurrentIndex = _shuffleOrder[++_shufflePosition];
            return Current;
        }
        if (CurrentIndex + 1 >= _tracks.Count)
        {
            if (Repeat == RepeatMode.Off && automatic) return null;
            CurrentIndex = 0;
            return Current;
        }
        CurrentIndex++;
        return Current;
    }

    public Track? Previous()
    {
        if (_tracks.Count == 0) return null;
        if (Shuffle)
        {
            if (_shufflePosition > 0) CurrentIndex = _shuffleOrder[--_shufflePosition];
            return Current;
        }
        CurrentIndex = CurrentIndex <= 0 ? _tracks.Count - 1 : CurrentIndex - 1;
        return Current;
    }

    private void Reshuffle(bool keepCurrentFirst)
    {
        var order = Enumerable.Range(0, _tracks.Count).ToList();
        for (var i = order.Count - 1; i > 0; i--)
        {
            var j = _random.Next(i + 1);
            (order[i], order[j]) = (order[j], order[i]);
        }
        if (keepCurrentFirst && CurrentIndex >= 0)
        {
            order.Remove(CurrentIndex);
            order.Insert(0, CurrentIndex);
            _shufflePosition = 0;
        }
        else
        {
            _shufflePosition = -1;
        }
        _shuffleOrder = order;
    }
}
