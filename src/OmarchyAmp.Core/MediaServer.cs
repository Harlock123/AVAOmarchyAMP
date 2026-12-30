using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace OmarchyAmp.Core;

/// <summary>The kinds of personal music server the Library tab can browse (the ones cliamp supports).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<MediaServerKind>))]
public enum MediaServerKind
{
    /// <summary>Navidrome, or any other Subsonic-compatible server (Gonic, Airsonic, Ampache...).</summary>
    Navidrome,
    Jellyfin,
    Plex,
    /// <summary>Not a server: the downloads folder on this computer, shown first in the Library tab and never saved.</summary>
    Downloads,
}

/// <summary>
/// A signed-in music server, as saved in the settings. No password is kept: Navidrome gets a
/// Subsonic token (an MD5 of the password and <see cref="Salt"/>), Jellyfin an access token from
/// signing in, and Plex the X-Plex-Token the user pastes in.
/// </summary>
public sealed record MediaServer(MediaServerKind Kind, string Name, string Url)
{
    public string User { get; init; } = "";
    public string Token { get; init; } = "";
    /// <summary>Subsonic: the salt the token was made with.</summary>
    public string Salt { get; init; } = "";
    /// <summary>Jellyfin: the signed-in user's id.</summary>
    public string UserId { get; init; } = "";
    /// <summary>Jellyfin: the device the token was issued to.</summary>
    public string DeviceId { get; init; } = "";

    /// <summary>"Navidrome", "Jellyfin" or "Plex", for labels.</summary>
    [JsonIgnore] public string KindLabel => Kind == MediaServerKind.Downloads ? "on this computer" : Kind.ToString();

    [JsonIgnore] public bool IsDownloads => Kind == MediaServerKind.Downloads;

    public override string ToString() => Name;

    /// <summary>The address as typed, tidied: a scheme added if missing, no trailing slash. Null if it isn't an http(s) address.</summary>
    public static string? NormaliseUrl(string? url)
    {
        url = (url ?? "").Trim();
        if (url.Length == 0) return null;
        if (!url.Contains("://", StringComparison.Ordinal)) url = "http://" + url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0) return null;
        return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }
}

/// <summary>Something to open in a library: the Artists list, an artist, an album, a playlist.</summary>
public sealed record LibraryFolder(LibraryFolderKind Kind, string Id, string Title, string? Details = null);

public enum LibraryFolderKind { Artists, Albums, Playlists, Artist, Album, Playlist }

/// <summary>What a folder holds: more folders (albums under an artist), tracks, or both.</summary>
public sealed record LibraryListing(IReadOnlyList<LibraryFolder> Folders, IReadOnlyList<StationTrack> Tracks)
{
    public static LibraryListing Of(IReadOnlyList<LibraryFolder> folders) => new(folders, []);
    public static LibraryListing Of(IReadOnlyList<StationTrack> tracks) => new([], tracks);
}

/// <summary>
/// One server's music, browsed as Artists → albums → tracks, Albums → tracks and Playlists → tracks.
/// Every track's <see cref="StationTrack.Url"/> carries its own credentials, so the player opens it
/// like any file on a web server (seekable, with its length). Throws
/// <see cref="HttpRequestException"/> with a readable message when the server can't be reached or refuses.
/// </summary>
public interface IMusicLibrary
{
    MediaServer Server { get; }

    /// <summary>The folder's contents; null for the top level (Artists, Albums, Playlists).</summary>
    Task<LibraryListing> BrowseAsync(LibraryFolder? folder, CancellationToken ct = default);
}

/// <summary>Signing in to a server, and opening its library.</summary>
public static class MusicLibrary
{
    public const string ClientName = "AVAOmarchyAMP";
    public const string ClientVersion = "1.4.0";

    /// <summary>The top level every library shares.</summary>
    public static readonly IReadOnlyList<LibraryFolder> Roots =
    [
        new(LibraryFolderKind.Artists, "", "Artists"),
        new(LibraryFolderKind.Albums, "", "Albums"),
        new(LibraryFolderKind.Playlists, "", "Playlists"),
    ];

    public static IMusicLibrary Open(MediaServer server, HttpClient http) => server.Kind switch
    {
        MediaServerKind.Navidrome => new SubsonicLibrary(server, http),
        MediaServerKind.Jellyfin => new JellyfinLibrary(server, http),
        MediaServerKind.Downloads => new DownloadsLibrary(server.Url),
        _ => new PlexLibrary(server, http),
    };

    /// <summary>
    /// Checks the address and credentials and returns the server to save. Navidrome and Jellyfin take
    /// a user name and password; Plex takes its X-Plex-Token as <paramref name="password"/>.
    /// </summary>
    public static Task<MediaServer> SignInAsync(MediaServerKind kind, string name, string url, string user, string password, HttpClient http, CancellationToken ct = default)
    {
        var address = MediaServer.NormaliseUrl(url) ?? throw new HttpRequestException("That isn't an http(s) address.");
        if (string.IsNullOrWhiteSpace(name)) name = kind == MediaServerKind.Plex ? "Plex" : new Uri(address).Host;
        var server = new MediaServer(kind, name.Trim(), address) { User = user.Trim() };
        return kind switch
        {
            MediaServerKind.Navidrome => SubsonicLibrary.SignInAsync(server, password, http, ct),
            MediaServerKind.Jellyfin => JellyfinLibrary.SignInAsync(server, password, http, ct),
            _ => PlexLibrary.SignInAsync(server, password, http, ct),
        };
    }

    // ---- Shared by the three clients ------------------------------------------------------

    /// <summary>Sends a request and parses the JSON answer, turning failures into readable <see cref="HttpRequestException"/>s.</summary>
    internal static async Task<JsonNode> GetJsonAsync(HttpClient http, HttpRequestMessage request, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, timeout.Token);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new HttpRequestException("The server didn't answer.");
        }
        catch (HttpRequestException ex)
        {
            throw new HttpRequestException($"Can't connect: {Problem.ReasonFor(ex)}", ex);
        }
        using (response)
        {
            if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
                throw new HttpRequestException("The server refused the sign-in (wrong name, password or token?).", null, response.StatusCode);
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"The server said {(int)response.StatusCode} {response.ReasonPhrase}.", null, response.StatusCode);
            var text = await response.Content.ReadAsStringAsync(timeout.Token);
            try
            {
                return JsonNode.Parse(text) ?? throw new HttpRequestException("The server sent an empty answer.");
            }
            catch (System.Text.Json.JsonException)
            {
                throw new HttpRequestException("The server's answer isn't JSON: is that the right address and kind of server?");
            }
        }
    }

    internal static string? Str(JsonNode? node, string name) =>
        node?[name] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim()
        : node?[name] is JsonValue n && n.TryGetValue<long>(out var l) ? l.ToString(System.Globalization.CultureInfo.InvariantCulture)
        : null;

    internal static long Num(JsonNode? node, string name) =>
        node?[name] is JsonValue v && (v.TryGetValue<long>(out var l) || (v.TryGetValue<double>(out var d) && (l = (long)d) == l)) ? l
        : node?[name] is JsonValue s && s.TryGetValue<string>(out var text) && long.TryParse(text, out l) ? l
        : 0;

    /// <summary>The array at <paramref name="name"/>, or nothing (some servers leave out empty lists, or send one item bare).</summary>
    internal static IEnumerable<JsonNode> Items(JsonNode? node, string name) => node?[name] switch
    {
        JsonArray a => a.OfType<JsonNode>(),
        JsonObject o => [o],
        _ => [],
    };

    internal static string? Join(params string?[] parts)
    {
        var text = string.Join(" · ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
        return text.Length == 0 ? null : text;
    }

    public static string Count(long n, string one) => n == 1 ? $"1 {one}" : $"{n:N0} {one}s";

    internal static string Query(params (string Key, string? Value)[] pairs) =>
        string.Join("&", pairs.Where(p => p.Value is not null).Select(p => $"{Uri.EscapeDataString(p.Key)}={Uri.EscapeDataString(p.Value!)}"));
}
