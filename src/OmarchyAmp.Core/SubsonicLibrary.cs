using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using static OmarchyAmp.Core.MusicLibrary;

namespace OmarchyAmp.Core;

/// <summary>
/// Navidrome, through the Subsonic API (so Gonic, Airsonic and other Subsonic servers work too).
/// Signs every call with token authentication: t = md5(password + salt), s = salt.
/// </summary>
internal sealed class SubsonicLibrary(MediaServer server, HttpClient http) : IMusicLibrary
{
    private const string ApiVersion = "1.16.1";
    private const int PageSize = 500;
    private const int MaxAlbums = 5000;

    public MediaServer Server { get; } = server;

    public static async Task<MediaServer> SignInAsync(MediaServer server, string password, HttpClient http, CancellationToken ct)
    {
        if (server.User.Length == 0) throw new HttpRequestException("Navidrome needs a user name.");
        var salt = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        var signed = server with { Token = MakeToken(password, salt), Salt = salt };
        await new SubsonicLibrary(signed, http).CallAsync("ping", ct);
        return signed;
    }

    /// <summary>Subsonic's token: the lower-case hex MD5 of the password followed by the salt.</summary>
    internal static string MakeToken(string password, string salt) =>
        Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(password + salt)));

    public async Task<LibraryListing> BrowseAsync(LibraryFolder? folder, CancellationToken ct = default)
    {
        switch (folder?.Kind)
        {
            case null:
                return LibraryListing.Of(Roots);

            case LibraryFolderKind.Artists:
            {
                var r = await CallAsync("getArtists", ct);
                return LibraryListing.Of(Items(r["artists"], "index")
                    .SelectMany(i => Items(i, "artist"))
                    .Select(a => new LibraryFolder(LibraryFolderKind.Artist, Str(a, "id") ?? "", Str(a, "name") ?? "Unknown artist",
                        Num(a, "albumCount") is > 0 and var n ? Count(n, "album") : null))
                    .Where(f => f.Id.Length > 0)
                    .ToList());
            }

            case LibraryFolderKind.Albums:
            {
                var albums = new List<LibraryFolder>();
                for (var offset = 0; offset < MaxAlbums; offset += PageSize)
                {
                    var r = await CallAsync("getAlbumList2", ct, ("type", "alphabeticalByName"), ("size", PageSize.ToString()), ("offset", offset.ToString()));
                    var page = Items(r["albumList2"], "album").Select(a => Album(a, withArtist: true)).ToList();
                    albums.AddRange(page);
                    if (page.Count < PageSize) break;
                }
                return LibraryListing.Of(albums);
            }

            case LibraryFolderKind.Playlists:
            {
                var r = await CallAsync("getPlaylists", ct);
                return LibraryListing.Of(Items(r["playlists"], "playlist")
                    .Select(p => new LibraryFolder(LibraryFolderKind.Playlist, Str(p, "id") ?? "", Str(p, "name") ?? "Playlist",
                        Join(Count(Num(p, "songCount"), "track"), Str(p, "owner"))))
                    .ToList());
            }

            case LibraryFolderKind.Artist:
            {
                var r = await CallAsync("getArtist", ct, ("id", folder.Id));
                return LibraryListing.Of(Items(r["artist"], "album").Select(a => Album(a, withArtist: false)).ToList());
            }

            case LibraryFolderKind.Album:
            {
                var r = await CallAsync("getAlbum", ct, ("id", folder.Id));
                return LibraryListing.Of(Items(r["album"], "song").Select(Song).ToList());
            }

            default: // a playlist
            {
                var r = await CallAsync("getPlaylist", ct, ("id", folder.Id));
                return LibraryListing.Of(Items(r["playlist"], "entry").Select(Song).ToList());
            }
        }
    }

    private static LibraryFolder Album(JsonNode a, bool withArtist) =>
        new(LibraryFolderKind.Album, Str(a, "id") ?? "", Str(a, "name") ?? Str(a, "title") ?? "Unknown album",
            Join(withArtist ? Str(a, "artist") : null, Num(a, "year") is > 0 and var y ? y.ToString() : null,
                Num(a, "songCount") is > 0 and var n ? Count(n, "track") : null));

    private StationTrack Song(JsonNode s) =>
        new(Str(s, "title") ?? "Untitled", Str(s, "artist"), Str(s, "album"), StreamUrl(Str(s, "id") ?? ""), 0)
        {
            Duration = Num(s, "duration") is > 0 and var d ? TimeSpan.FromSeconds(d) : null,
            Format = Str(s, "suffix"),
            Number = Num(s, "track") is > 0 and var n ? (int)n : null,
        };

    /// <summary>The original file (format=raw, so it has a length and seeks), signed like every other call.</summary>
    internal string StreamUrl(string id) => $"{Server.Url}/rest/stream.view?{Query([("id", id), ("format", "raw"), .. Auth()])}";

    private (string, string?)[] Auth() =>
        [("u", Server.User), ("t", Server.Token), ("s", Server.Salt), ("v", ApiVersion), ("c", ClientName), ("f", "json")];

    /// <summary>Calls a Subsonic method; the "subsonic-response" object, or an exception with the server's own error message.</summary>
    private async Task<JsonNode> CallAsync(string method, CancellationToken ct, params (string, string?)[] args)
    {
        var url = $"{Server.Url}/rest/{method}.view?{Query([.. args, .. Auth()])}";
        var json = await GetJsonAsync(http, new HttpRequestMessage(HttpMethod.Get, url), ct);
        var response = json["subsonic-response"] ?? throw new HttpRequestException("That doesn't look like a Navidrome (Subsonic) server.");
        if (Str(response, "status") == "ok") return response;
        var error = response["error"];
        var code = Num(error, "code");
        throw new HttpRequestException(code is 40 or 41 or 44
            ? "Navidrome refused the sign-in (wrong user name or password?)."
            : $"Navidrome said: {Str(error, "message") ?? "an unknown error"}.");
    }
}
