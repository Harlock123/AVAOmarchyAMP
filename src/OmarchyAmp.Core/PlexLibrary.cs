using System.Text.Json.Nodes;
using static OmarchyAmp.Core.MusicLibrary;

namespace OmarchyAmp.Core;

/// <summary>
/// Plex Media Server, with an X-Plex-Token (Plex's own apps show it under "Get Info", "View XML").
/// Every music library on the server is browsed together; tracks stream as their original files.
/// </summary>
internal sealed class PlexLibrary(MediaServer server, HttpClient http) : IMusicLibrary
{
    // Plex's item types: 8 artist, 9 album.
    private const int ArtistType = 8;
    private const int AlbumType = 9;

    public MediaServer Server { get; } = server;

    public static async Task<MediaServer> SignInAsync(MediaServer server, string token, HttpClient http, CancellationToken ct)
    {
        token = token.Trim();
        if (token.Length == 0) throw new HttpRequestException("Plex needs your X-Plex-Token.");
        var signed = server with { Token = token, DeviceId = Guid.NewGuid().ToString("N") };
        var sections = await new PlexLibrary(signed, http).MusicSectionsAsync(ct);
        if (sections.Count == 0) throw new HttpRequestException("That Plex server has no music library.");
        return signed;
    }

    public async Task<LibraryListing> BrowseAsync(LibraryFolder? folder, CancellationToken ct = default)
    {
        switch (folder?.Kind)
        {
            case null:
                return LibraryListing.Of(Roots);

            case LibraryFolderKind.Artists or LibraryFolderKind.Albums:
            {
                var artists = folder.Kind == LibraryFolderKind.Artists;
                var all = new List<LibraryFolder>();
                foreach (var section in await MusicSectionsAsync(ct))
                {
                    var r = await GetAsync($"/library/sections/{Uri.EscapeDataString(section)}/all?type={(artists ? ArtistType : AlbumType)}", ct);
                    all.AddRange(Items(r, "Metadata").Select(m => artists
                        ? new LibraryFolder(LibraryFolderKind.Artist, Str(m, "ratingKey") ?? "", Str(m, "title") ?? "Unknown artist")
                        : Album(m, withArtist: true)));
                }
                return LibraryListing.Of(all.OrderBy(f => f.Title, StringComparer.CurrentCultureIgnoreCase).ToList());
            }

            case LibraryFolderKind.Playlists:
            {
                var r = await GetAsync("/playlists?playlistType=audio", ct);
                return LibraryListing.Of(Items(r, "Metadata")
                    .Select(p => new LibraryFolder(LibraryFolderKind.Playlist, Str(p, "ratingKey") ?? "", Str(p, "title") ?? "Playlist",
                        Num(p, "leafCount") is > 0 and var n ? Count(n, "track") : null))
                    .ToList());
            }

            case LibraryFolderKind.Artist:
            {
                var r = await GetAsync($"/library/metadata/{Uri.EscapeDataString(folder.Id)}/children", ct);
                return LibraryListing.Of(Items(r, "Metadata").Select(m => Album(m, withArtist: false)).ToList());
            }

            case LibraryFolderKind.Album:
            {
                var r = await GetAsync($"/library/metadata/{Uri.EscapeDataString(folder.Id)}/children", ct);
                return LibraryListing.Of(Items(r, "Metadata").Select(Song).OfType<StationTrack>().ToList());
            }

            default:
            {
                var r = await GetAsync($"/playlists/{Uri.EscapeDataString(folder.Id)}/items", ct);
                return LibraryListing.Of(Items(r, "Metadata").Select(Song).OfType<StationTrack>().ToList());
            }
        }
    }

    private async Task<IReadOnlyList<string>> MusicSectionsAsync(CancellationToken ct)
    {
        var r = await GetAsync("/library/sections", ct);
        return Items(r, "Directory").Where(d => Str(d, "type") == "artist").Select(d => Str(d, "key")).OfType<string>().ToList();
    }

    private static LibraryFolder Album(JsonNode m, bool withArtist) =>
        new(LibraryFolderKind.Album, Str(m, "ratingKey") ?? "", Str(m, "title") ?? "Unknown album",
            Join(withArtist ? Str(m, "parentTitle") : null, Num(m, "year") is > 0 and var y ? y.ToString() : null,
                Num(m, "leafCount") is > 0 and var n ? Count(n, "track") : null));

    /// <summary>A track, or null if it has no file to play.</summary>
    private StationTrack? Song(JsonNode m)
    {
        var media = Items(m, "Media").FirstOrDefault();
        if (Str(Items(media, "Part").FirstOrDefault(), "key") is not { } part) return null;
        return new StationTrack(Str(m, "title") ?? "Untitled",
            // A track's own artist (on a compilation) is originalTitle; otherwise the album's artist.
            Str(m, "originalTitle") ?? Str(m, "grandparentTitle"), Str(m, "parentTitle"), StreamUrl(part), 0)
        {
            Duration = Num(m, "duration") is > 0 and var ms ? TimeSpan.FromMilliseconds(ms) : null,
            Format = Str(media, "container"),
            Number = Num(m, "index") is > 0 and var n ? (int)n : null,
        };
    }

    internal string StreamUrl(string partKey) =>
        $"{Server.Url}{(partKey.StartsWith('/') ? "" : "/")}{partKey}{(partKey.Contains('?') ? '&' : '?')}{Query(("X-Plex-Token", Server.Token))}";

    /// <summary>A Plex call: the "MediaContainer" object.</summary>
    private async Task<JsonNode> GetAsync(string pathAndQuery, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, Server.Url + pathAndQuery);
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation("X-Plex-Token", Server.Token);
        request.Headers.TryAddWithoutValidation("X-Plex-Product", ClientName);
        request.Headers.TryAddWithoutValidation("X-Plex-Version", ClientVersion);
        request.Headers.TryAddWithoutValidation("X-Plex-Client-Identifier", Server.DeviceId.Length > 0 ? Server.DeviceId : ClientName);
        var json = await GetJsonAsync(http, request, ct);
        return json["MediaContainer"] ?? throw new HttpRequestException("That doesn't look like a Plex server.");
    }
}
