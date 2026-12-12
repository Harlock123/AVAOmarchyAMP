namespace OmarchyAmp.Core;

/// <summary>One entry of an M3U or PLS playlist: a file path or URL, and its title if the list gave one.</summary>
public sealed record PlaylistEntry(string Location, string? Title);

/// <summary>Reads M3U/M3U8 and PLS playlists, local or downloaded.</summary>
public static class PlaylistFiles
{
    public static readonly IReadOnlySet<string> Extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".m3u", ".m3u8", ".pls" };

    public static bool IsUrl(string s) =>
        s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || s.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    public static bool IsPlaylistPath(string path) => Extensions.Contains(Path.GetExtension(StripQuery(path)));

    /// <summary>An HLS playlist (segments, not stations): those go to ffmpeg whole.</summary>
    public static bool IsHls(string text) => text.Contains("#EXT-X-", StringComparison.Ordinal);

    /// <summary>
    /// Parses either format (by content, not extension). Relative locations are resolved against
    /// <paramref name="baseLocation"/>: a folder for local files, the playlist's URL for downloads.
    /// </summary>
    public static IReadOnlyList<PlaylistEntry> Parse(string text, string? baseLocation = null) =>
        text.TrimStart('﻿').TrimStart().StartsWith("[playlist]", StringComparison.OrdinalIgnoreCase)
            ? ParsePls(text, baseLocation)
            : ParseM3u(text, baseLocation);

    public static IReadOnlyList<PlaylistEntry> ParseM3u(string text, string? baseLocation = null)
    {
        var entries = new List<PlaylistEntry>();
        string? title = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim().TrimStart('﻿');
            if (line.Length == 0) continue;
            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                var comma = line.IndexOf(',');
                title = comma >= 0 && comma + 1 < line.Length ? line[(comma + 1)..].Trim() : null;
                continue;
            }
            if (line.StartsWith('#')) continue;
            entries.Add(new PlaylistEntry(Resolve(line, baseLocation), string.IsNullOrEmpty(title) ? null : title));
            title = null;
        }
        return entries;
    }

    public static IReadOnlyList<PlaylistEntry> ParsePls(string text, string? baseLocation = null)
    {
        var files = new SortedDictionary<int, string>();
        var titles = new Dictionary<int, string>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();
            if (TryIndex(key, "File", out var n)) files[n] = value;
            else if (TryIndex(key, "Title", out n)) titles[n] = value;
        }
        return files.Select(f => new PlaylistEntry(Resolve(f.Value, baseLocation), titles.GetValueOrDefault(f.Key))).ToList();
    }

    private static bool TryIndex(string key, string prefix, out int index)
    {
        index = 0;
        return key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && int.TryParse(key.AsSpan(prefix.Length), out index);
    }

    private static string Resolve(string location, string? baseLocation)
    {
        if (IsUrl(location) || baseLocation is null) return location;
        if (location.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) return new Uri(location).LocalPath;
        if (IsUrl(baseLocation)) return new Uri(new Uri(baseLocation), location).ToString();
        return Path.IsPathRooted(location) ? location : Path.GetFullPath(Path.Combine(baseLocation, location.Replace('\\', Path.DirectorySeparatorChar)));
    }

    private static string StripQuery(string s)
    {
        var q = s.IndexOfAny(['?', '#']);
        return q >= 0 && IsUrl(s) ? s[..q] : s;
    }
}
