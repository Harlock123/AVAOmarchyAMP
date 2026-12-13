using System.Text.Json.Nodes;
using static OmarchyAmp.Core.MusicLibrary;

namespace OmarchyAmp.Core;

/// <summary>
/// Jellyfin (10.9 or later). Signs in with a user name and password for an access token, and
/// sends it in the MediaBrowser Authorization header; stream addresses carry it as api_key.
/// </summary>
internal sealed class JellyfinLibrary(MediaServer server, HttpClient http) : IMusicLibrary
{
    private const int MaxItems = 5000;
    private const string TrackFields = "IncludeItemTypes=Audio&Fields=MediaSources";

    public MediaServer Server { get; } = server;

    public static async Task<MediaServer> SignInAsync(MediaServer server, string password, HttpClient http, CancellationToken ct)
    {
        if (server.User.Length == 0) throw new HttpRequestException("Jellyfin needs a user name.");
        var signing = server with { DeviceId = Guid.NewGuid().ToString("N") };
        var request = new HttpRequestMessage(HttpMethod.Post, $"{server.Url}/Users/AuthenticateByName")
        {
            Content = new StringContent(new JsonObject { ["Username"] = server.User, ["Pw"] = password }.ToJsonString(), System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("Authorization", AuthHeader(signing));
        var json = await GetJsonAsync(http, request, ct);
        var token = Str(json, "AccessToken");
        var userId = Str(json["User"], "Id");
        if (token is null || userId is null) throw new HttpRequestException("That doesn't look like a Jellyfin server.");
        return signing with { Token = token, UserId = userId };
    }

    private static string AuthHeader(MediaServer s)
    {
        var header = $"MediaBrowser Client=\"{ClientName}\", Device=\"{Escape(Environment.MachineName)}\", DeviceId=\"{s.DeviceId}\", Version=\"{ClientVersion}\"";
        return s.Token.Length > 0 ? header + $", Token=\"{s.Token}\"" : header;

        static string Escape(string v) => v.Replace("\"", "", StringComparison.Ordinal);
    }

    public async Task<LibraryListing> BrowseAsync(LibraryFolder? folder, CancellationToken ct = default)
    {
        var user = Uri.EscapeDataString(Server.UserId);
        switch (folder?.Kind)
        {
            case null:
                return LibraryListing.Of(Roots);

            case LibraryFolderKind.Artists:
            {
                var r = await GetAsync($"/Artists/AlbumArtists?userId={user}&SortBy=SortName&Limit={MaxItems}", ct);
                return LibraryListing.Of(Items(r, "Items")
                    .Select(a => new LibraryFolder(LibraryFolderKind.Artist, Str(a, "Id") ?? "", Str(a, "Name") ?? "Unknown artist"))
                    .ToList());
            }

            case LibraryFolderKind.Albums:
            {
                var r = await GetAsync($"/Items?userId={user}&IncludeItemTypes=MusicAlbum&Recursive=true&SortBy=SortName&Fields=ChildCount&Limit={MaxItems}", ct);
                return LibraryListing.Of(Items(r, "Items").Select(a => Album(a, withArtist: true)).ToList());
            }

            case LibraryFolderKind.Playlists:
            {
                var r = await GetAsync($"/Items?userId={user}&IncludeItemTypes=Playlist&Recursive=true&SortBy=SortName&Fields=ChildCount", ct);
                return LibraryListing.Of(Items(r, "Items")
                    .Where(p => Str(p, "MediaType") is null or "Audio")
                    .Select(p => new LibraryFolder(LibraryFolderKind.Playlist, Str(p, "Id") ?? "", Str(p, "Name") ?? "Playlist",
                        Num(p, "ChildCount") is > 0 and var n ? Count(n, "track") : null))
                    .ToList());
            }

            case LibraryFolderKind.Artist:
            {
                var id = Uri.EscapeDataString(folder.Id);
                var r = await GetAsync($"/Items?userId={user}&IncludeItemTypes=MusicAlbum&Recursive=true&AlbumArtistIds={id}&SortBy=ProductionYear,SortName&Fields=ChildCount", ct);
                return LibraryListing.Of(Items(r, "Items").Select(a => Album(a, withArtist: false)).ToList());
            }

            case LibraryFolderKind.Album:
            {
                var id = Uri.EscapeDataString(folder.Id);
                var r = await GetAsync($"/Items?userId={user}&ParentId={id}&Recursive=true&{TrackFields}&SortBy=ParentIndexNumber,IndexNumber,SortName", ct);
                return LibraryListing.Of(Items(r, "Items").Select(Song).ToList());
            }

            default: // a playlist, in its own order
            {
                var id = Uri.EscapeDataString(folder.Id);
                var r = await GetAsync($"/Playlists/{id}/Items?userId={user}&Fields=MediaSources", ct);
                return LibraryListing.Of(Items(r, "Items").Where(i => Str(i, "Type") is null or "Audio").Select(Song).ToList());
            }
        }
    }

    private static LibraryFolder Album(JsonNode a, bool withArtist) =>
        new(LibraryFolderKind.Album, Str(a, "Id") ?? "", Str(a, "Name") ?? "Unknown album",
            Join(withArtist ? Str(a, "AlbumArtist") : null, Num(a, "ProductionYear") is > 0 and var y ? y.ToString() : null,
                Num(a, "ChildCount") is > 0 and var n ? Count(n, "track") : null));

    private StationTrack Song(JsonNode s)
    {
        var artists = Items(s, "Artists").Select(a => a.GetValue<string>()).ToList();
        return new StationTrack(Str(s, "Name") ?? "Untitled", artists.Count > 0 ? string.Join(", ", artists) : Str(s, "AlbumArtist"), Str(s, "Album"),
            StreamUrl(Str(s, "Id") ?? ""), 0)
        {
            // Ticks are 100 ns.
            Duration = Num(s, "RunTimeTicks") is > 0 and var t ? TimeSpan.FromTicks(t) : null,
            Format = Str(s, "Container") ?? Str(Items(s, "MediaSources").FirstOrDefault(), "Container"),
            Number = Num(s, "IndexNumber") is > 0 and var n ? (int)n : null,
        };
    }

    /// <summary>The original file (static=true: no transcoding, so it has a length and seeks).</summary>
    internal string StreamUrl(string id) => $"{Server.Url}/Audio/{Uri.EscapeDataString(id)}/stream?{Query(("static", "true"), ("api_key", Server.Token))}";

    private Task<JsonNode> GetAsync(string pathAndQuery, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, Server.Url + pathAndQuery);
        request.Headers.TryAddWithoutValidation("Authorization", AuthHeader(Server));
        return GetJsonAsync(http, request, ct);
    }
}
