namespace OmarchyAmp.Core;

/// <summary>
/// One playlist entry: a local file, or an HTTP stream (a radio station or a file on a server).
/// Duration is filled in once it has been opened; streams usually have none.
/// </summary>
public sealed class Track
{
    public Track(string location, string? title = null)
    {
        IsStream = PlaylistFiles.IsUrl(location);
        HasOwnTitle = !string.IsNullOrWhiteSpace(title);
        Path = IsStream ? location : System.IO.Path.GetFullPath(location);
        Title = !string.IsNullOrWhiteSpace(title) ? title.Trim() : IsStream ? TitleFromUrl(location) : System.IO.Path.GetFileNameWithoutExtension(location);
    }

    /// <summary>A full file path, or the stream's URL.</summary>
    public string Path { get; }

    /// <summary>The playlist's title, the file name ("Artist - Title" by convention), the URL's host and name, or a web page's address.</summary>
    public string Title { get; }

    public bool IsStream { get; }

    /// <summary>True when the title was given (by a playlist or station list) rather than made from the file name or URL.</summary>
    public bool HasOwnTitle { get; }

    public TimeSpan? Duration { get; set; }

    /// <summary>The list entry it came from (a server's, a station's, the Web tab's), with its artist, album and number, for downloading.</summary>
    public StationTrack? Source { get; set; }

    public override string ToString() => Title;

    private static string TitleFromUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return url;
        // A page's path says little ("watch"), so show its address until yt-dlp gives the real title.
        if (YtDlp.Handles(url))
        {
            var host = uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host;
            return host + uri.AbsolutePath.TrimEnd('/') + uri.Query;
        }
        var name = System.IO.Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(uri.AbsolutePath.TrimEnd('/')));
        return string.IsNullOrEmpty(name) || name is "stream" or "listen" or "live" ? uri.Host + uri.AbsolutePath.TrimEnd('/') : name;
    }
}
