using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Web;

namespace OmarchyAmp.Tests;

/// <summary>The music every fake server holds: two artists, three albums, one playlist.</summary>
internal static class FakeMusic
{
    public sealed record Song(string Id, string Title, string Artist, string Album, string AlbumId, int Seconds, string Format);

    public static readonly (string Id, string Name)[] Artists = [("ar-1", "Harbour Lights"), ("ar-2", "Glass Coast")];

    public static readonly (string Id, string Title, string ArtistId, string Artist, int Year)[] Albums =
    [
        ("al-1", "Neon Coast", "ar-1", "Harbour Lights", 2023),
        ("al-2", "Afterglow EP", "ar-1", "Harbour Lights", 2021),
        ("al-3", "Tidal", "ar-2", "Glass Coast", 2024),
    ];

    public static readonly Song[] Songs =
    [
        new("s-1", "Night Drive", "Harbour Lights", "Neon Coast", "al-1", 221, "flac"),
        new("s-2", "Neon Rain", "Harbour Lights", "Neon Coast", "al-1", 252, "flac"),
        new("s-3", "Midnight Arcade", "Harbour Lights", "Neon Coast", "al-1", 207, "flac"),
        new("s-4", "Coastline 1986", "Harbour Lights", "Neon Coast", "al-1", 303, "flac"),
        new("s-5", "Static Hearts", "Harbour Lights", "Neon Coast", "al-1", 230, "flac"),
        new("s-6", "Last Train Home", "Harbour Lights", "Neon Coast", "al-1", 276, "flac"),
        new("s-7", "Afterglow", "Harbour Lights", "Afterglow EP", "al-2", 178, "mp3"),
        new("s-8", "Undertow", "Glass Coast", "Tidal", "al-3", 241, "ogg"),
    ];

    /// <summary>The playlist "Late night": three songs out of album order.</summary>
    public static readonly string[] Playlist = ["s-3", "s-8", "s-7"];

    public static Song ById(string id) => Songs.First(s => s.Id == id);

    public static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
}

/// <summary>A base for the fakes: counts calls, and answers on any thread.</summary>
internal abstract class FakeServer : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = [];
    public List<string> Bodies { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        lock (Requests) Requests.Add(request);
        if (request.Content is { } content) { var body = await content.ReadAsStringAsync(ct); lock (Bodies) Bodies.Add(body); }
        return Answer(request, HttpUtility.ParseQueryString(request.RequestUri!.Query));
    }

    protected abstract HttpResponseMessage Answer(HttpRequestMessage request, System.Collections.Specialized.NameValueCollection q);
}

/// <summary>Navidrome's Subsonic API: user "lee", password "sesame".</summary>
internal sealed class FakeNavidrome : FakeServer
{
    public const string User = "lee";
    public static readonly string Password = string.Concat("ses", "ame");

    protected override HttpResponseMessage Answer(HttpRequestMessage request, System.Collections.Specialized.NameValueCollection q)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (!path.StartsWith("/rest/", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.NotFound);
        var expected = Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(Password + q["s"])));
        if (q["u"] != User || q["t"] != expected || q["f"] != "json" || string.IsNullOrEmpty(q["c"]))
            return Ok(new { status = "failed", version = "1.16.1", error = new { code = 40, message = "Wrong username or password" } });

        object Song(FakeMusic.Song s) => new { id = s.Id, title = s.Title, artist = s.Artist, album = s.Album, duration = s.Seconds, suffix = s.Format };
        object Album(string id)
        {
            var a = FakeMusic.Albums.First(x => x.Id == id);
            return new { id = a.Id, name = a.Title, artist = a.Artist, year = a.Year, songCount = FakeMusic.Songs.Count(s => s.AlbumId == id) };
        }

        return path switch
        {
            "/rest/ping.view" => Ok(new { }),
            "/rest/getArtists.view" => Ok(new
            {
                artists = new
                {
                    index = FakeMusic.Artists.GroupBy(a => a.Name[..1]).Select(g => new
                    {
                        name = g.Key,
                        artist = g.Select(a => new { id = a.Id, name = a.Name, albumCount = FakeMusic.Albums.Count(x => x.ArtistId == a.Id) }),
                    }),
                },
            }),
            "/rest/getArtist.view" => Ok(new { artist = new { id = q["id"], album = FakeMusic.Albums.Where(a => a.ArtistId == q["id"]).Select(a => Album(a.Id)) } }),
            "/rest/getAlbumList2.view" => Ok(new { albumList2 = new { album = FakeMusic.Albums.Skip(int.Parse(q["offset"] ?? "0")).Select(a => Album(a.Id)) } }),
            "/rest/getAlbum.view" => Ok(new { album = new { id = q["id"], song = FakeMusic.Songs.Where(s => s.AlbumId == q["id"]).Select(Song) } }),
            "/rest/getPlaylists.view" => Ok(new { playlists = new { playlist = new[] { new { id = "pl-1", name = "Late night", songCount = 3, owner = User } } } }),
            "/rest/getPlaylist.view" => Ok(new { playlist = new { id = "pl-1", entry = FakeMusic.Playlist.Select(id => Song(FakeMusic.ById(id))) } }),
            _ => Ok(new { status = "failed", error = new { code = 70, message = "Not found" } }),
        };
    }

    private static HttpResponseMessage Ok(object body)
    {
        var node = JsonSerializer.SerializeToNode(body)!.AsObject();
        node.TryAdd("status", "ok");
        node.TryAdd("version", "1.16.1");
        return FakeMusic.Json(new JsonObject { ["subsonic-response"] = node });
    }
}

/// <summary>Jellyfin: user "lee", password "sesame"; hands out the token "jf-token".</summary>
internal sealed class FakeJellyfin : FakeServer
{
    public static readonly string Token = string.Concat("jf-", "token");
    public const string UserId = "u-42";

    protected override HttpResponseMessage Answer(HttpRequestMessage request, System.Collections.Specialized.NameValueCollection q)
    {
        var path = request.RequestUri!.AbsolutePath;
        var auth = request.Headers.TryGetValues("Authorization", out var v) ? v.First() : "";
        if (!auth.StartsWith("MediaBrowser ", StringComparison.Ordinal) || !auth.Contains("Client=") || !auth.Contains("DeviceId="))
            return new HttpResponseMessage(HttpStatusCode.BadRequest);

        if (path == "/Users/AuthenticateByName" && request.Method == HttpMethod.Post)
        {
            var body = JsonNode.Parse(Bodies.Last())!;
            return (string?)body["Username"] == "lee" && (string?)body["Pw"] == "sesame"
                ? FakeMusic.Json(new { AccessToken = Token, User = new { Id = UserId, Name = "lee" } })
                : new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }
        if (!auth.Contains($"Token=\"{Token}\"")) return new HttpResponseMessage(HttpStatusCode.Unauthorized);

        object Song(FakeMusic.Song s) => new
        {
            Id = s.Id, Name = s.Title, Type = "Audio", Artists = new[] { s.Artist }, AlbumArtist = s.Artist, Album = s.Album,
            RunTimeTicks = s.Seconds * 10_000_000L, Container = s.Format,
        };
        object Album((string Id, string Title, string ArtistId, string Artist, int Year) a) => new
        {
            Id = a.Id, Name = a.Title, AlbumArtist = a.Artist, ProductionYear = a.Year, ChildCount = FakeMusic.Songs.Count(s => s.AlbumId == a.Id),
        };

        if (path == "/Artists/AlbumArtists") return FakeMusic.Json(new { Items = FakeMusic.Artists.Select(a => new { Id = a.Id, Name = a.Name }) });
        if (path == "/Playlists/pl-1/Items") return FakeMusic.Json(new { Items = FakeMusic.Playlist.Select(id => Song(FakeMusic.ById(id))) });
        if (path == "/Items" && q["userId"] == UserId)
        {
            return q["IncludeItemTypes"] switch
            {
                "MusicAlbum" => FakeMusic.Json(new { Items = FakeMusic.Albums.Where(a => q["AlbumArtistIds"] is not { } ar || a.ArtistId == ar).Select(Album) }),
                "Audio" => FakeMusic.Json(new { Items = FakeMusic.Songs.Where(s => s.AlbumId == q["ParentId"]).Select(Song) }),
                "Playlist" => FakeMusic.Json(new { Items = new[] { new { Id = "pl-1", Name = "Late night", MediaType = "Audio", ChildCount = 3 } } }),
                _ => new HttpResponseMessage(HttpStatusCode.BadRequest),
            };
        }
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }
}

/// <summary>Plex: token "plex-token"; a music section and a films section.</summary>
internal sealed class FakePlex : FakeServer
{
    public static readonly string Token = string.Concat("plex-", "token");

    protected override HttpResponseMessage Answer(HttpRequestMessage request, System.Collections.Specialized.NameValueCollection q)
    {
        var token = request.Headers.TryGetValues("X-Plex-Token", out var t) ? t.First() : null;
        if (token != Token) return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        if (!request.Headers.Accept.Any(a => a.MediaType == "application/json")) return new HttpResponseMessage(HttpStatusCode.NotAcceptable);

        object Song(FakeMusic.Song s) => new
        {
            ratingKey = s.Id, title = s.Title, grandparentTitle = s.Artist, parentTitle = s.Album, duration = s.Seconds * 1000,
            Media = new[] { new { container = s.Format, Part = new[] { new { key = $"/library/parts/{s.Id}/1700000000/file.{s.Format}" } } } },
        };
        object Album((string Id, string Title, string ArtistId, string Artist, int Year) a) => new
        {
            ratingKey = a.Id, title = a.Title, parentTitle = a.Artist, year = a.Year, leafCount = FakeMusic.Songs.Count(s => s.AlbumId == a.Id),
        };
        HttpResponseMessage Container(object body) => FakeMusic.Json(new { MediaContainer = body });

        var path = request.RequestUri!.AbsolutePath;
        if (path == "/library/sections")
            return Container(new { Directory = new[] { new { key = "1", title = "Films", type = "movie" }, new { key = "3", title = "Music", type = "artist" } } });
        if (path == "/library/sections/3/all")
            return q["type"] == "8"
                ? Container(new { Metadata = FakeMusic.Artists.Select(a => new { ratingKey = a.Id, title = a.Name }) })
                : Container(new { Metadata = FakeMusic.Albums.Select(Album) });
        if (path == "/playlists") return Container(new { Metadata = new[] { new { ratingKey = "pl-1", title = "Late night", leafCount = 3 } } });
        if (path == "/playlists/pl-1/items") return Container(new { Metadata = FakeMusic.Playlist.Select(id => Song(FakeMusic.ById(id))) });
        if (path.StartsWith("/library/metadata/", StringComparison.Ordinal) && path.EndsWith("/children", StringComparison.Ordinal))
        {
            var id = path.Split('/')[3];
            return id.StartsWith("ar-", StringComparison.Ordinal)
                ? Container(new { Metadata = FakeMusic.Albums.Where(a => a.ArtistId == id).Select(Album) })
                : Container(new { Metadata = FakeMusic.Songs.Where(s => s.AlbumId == id).Select(Song) });
        }
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }
}
