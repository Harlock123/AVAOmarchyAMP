using System.Text.Json;
using OmarchyAmp.Avalonia.ViewModels;
using OmarchyAmp.Core;

namespace OmarchyAmp.Tests;

public sealed class MediaServerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<MediaServerKind> Kinds => [MediaServerKind.Navidrome, MediaServerKind.Jellyfin, MediaServerKind.Plex];

    private static (FakeServer Fake, HttpClient Http, string Secret) Fake(MediaServerKind kind) => kind switch
    {
        MediaServerKind.Navidrome => Make(new FakeNavidrome(), FakeNavidrome.Password),
        MediaServerKind.Jellyfin => Make(new FakeJellyfin(), "sesame"),
        _ => Make(new FakePlex(), FakePlex.Token),
    };

    private static (FakeServer, HttpClient, string) Make(FakeServer fake, string secret) => (fake, new HttpClient(fake), secret);

    private static Task<MediaServer> SignIn(MediaServerKind kind, HttpClient http, string secret) =>
        MusicLibrary.SignInAsync(kind, "", "music.local:4533/", "lee", secret, http, Ct);

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task Browses_artists_albums_tracks_and_playlists(MediaServerKind kind)
    {
        var (_, http, secret) = Fake(kind);
        var server = await SignIn(kind, http, secret);
        Assert.Equal("http://music.local:4533", server.Url);
        var library = MusicLibrary.Open(server, http);

        var root = await library.BrowseAsync(null, Ct);
        Assert.Equal(["Artists", "Albums", "Playlists"], root.Folders.Select(f => f.Title));

        var artists = await library.BrowseAsync(root.Folders[0], Ct);
        Assert.Equal(["Glass Coast", "Harbour Lights"], artists.Folders.Select(f => f.Title).Order());

        var albums = await library.BrowseAsync(artists.Folders.First(f => f.Title == "Harbour Lights"), Ct);
        Assert.Equal(["Afterglow EP", "Neon Coast"], albums.Folders.Select(f => f.Title).Order());
        var neonCoast = albums.Folders.First(f => f.Title == "Neon Coast");
        Assert.Contains("2023", neonCoast.Details);
        Assert.Contains("6 tracks", neonCoast.Details);

        var tracks = (await library.BrowseAsync(neonCoast, Ct)).Tracks;
        Assert.Equal(6, tracks.Count);
        Assert.Equal("Harbour Lights - Night Drive", tracks[0].DisplayName);
        Assert.Equal("Neon Coast", tracks[0].Album);
        Assert.Equal(TimeSpan.FromSeconds(221), tracks[0].Duration);
        Assert.Equal("flac", tracks[0].Format);
        Assert.All(tracks, t => Assert.StartsWith("http://music.local:4533/", t.Url));

        var allAlbums = await library.BrowseAsync(root.Folders[1], Ct);
        Assert.Equal(3, allAlbums.Folders.Count);
        Assert.Contains("Glass Coast", allAlbums.Folders.First(f => f.Title == "Tidal").Details);

        var playlists = await library.BrowseAsync(root.Folders[2], Ct);
        var lateNight = Assert.Single(playlists.Folders);
        Assert.Equal("Late night", lateNight.Title);
        var listed = (await library.BrowseAsync(lateNight, Ct)).Tracks;
        Assert.Equal(["Midnight Arcade", "Undertow", "Afterglow"], listed.Select(t => t.Title));
        Assert.Equal("Glass Coast", listed[1].Artist);
    }

    [Fact]
    public async Task Navidrome_keeps_a_salted_token_not_the_password()
    {
        var (fake, http, _) = Fake(MediaServerKind.Navidrome);
        var server = await SignIn(MediaServerKind.Navidrome, http, FakeNavidrome.Password);
        Assert.Equal("lee", server.User);
        Assert.NotEmpty(server.Salt);
        Assert.Equal(SubsonicLibraryToken(FakeNavidrome.Password, server.Salt), server.Token);
        Assert.DoesNotContain(FakeNavidrome.Password, JsonSerializer.Serialize(server));
        Assert.Contains("/rest/ping.view", fake.Requests[0].RequestUri!.AbsolutePath);

        var track = (await MusicLibrary.Open(server, http).BrowseAsync(new LibraryFolder(LibraryFolderKind.Album, "al-1", "Neon Coast"), Ct)).Tracks[0];
        var uri = new Uri(track.Url);
        Assert.Equal("/rest/stream.view", uri.AbsolutePath);
        var q = System.Web.HttpUtility.ParseQueryString(uri.Query);
        Assert.Equal("s-1", q["id"]);
        Assert.Equal("raw", q["format"]); // the original file: a length, and seeking
        Assert.Equal(server.Token, q["t"]);
        Assert.Equal(server.Salt, q["s"]);
        Assert.Null(q["p"]);
    }

    private static string SubsonicLibraryToken(string password, string salt) => SubsonicLibrary.MakeToken(password, salt);

    // The worked example in the Subsonic API documentation.
    [Fact]
    public void Subsonic_token_matches_the_api_documentation() =>
        Assert.Equal("26719a1196d2a940705a59634eb18eab", SubsonicLibrary.MakeToken("sesame", "c19b2d"));

    [Fact]
    public async Task Jellyfin_signs_in_for_a_token_and_streams_the_original_file()
    {
        var (fake, http, _) = Fake(MediaServerKind.Jellyfin);
        var server = await SignIn(MediaServerKind.Jellyfin, http, "sesame");
        Assert.Equal(FakeJellyfin.Token, server.Token);
        Assert.Equal(FakeJellyfin.UserId, server.UserId);
        Assert.NotEmpty(server.DeviceId);
        Assert.Contains("\"Pw\":\"sesame\"", fake.Bodies[0]);
        Assert.DoesNotContain("sesame", JsonSerializer.Serialize(server));

        var track = (await MusicLibrary.Open(server, http).BrowseAsync(new LibraryFolder(LibraryFolderKind.Album, "al-3", "Tidal"), Ct)).Tracks.Single();
        Assert.Equal($"http://music.local:4533/Audio/s-8/stream?static=true&api_key={FakeJellyfin.Token}", track.Url);
        Assert.Equal("ogg", track.Format);
    }

    [Fact]
    public async Task Plex_streams_the_part_with_the_token()
    {
        var (_, http, _) = Fake(MediaServerKind.Plex);
        var server = await SignIn(MediaServerKind.Plex, http, " plex-token ");
        Assert.Equal("Plex", server.Name);
        Assert.Equal(FakePlex.Token, server.Token);
        var track = (await MusicLibrary.Open(server, http).BrowseAsync(new LibraryFolder(LibraryFolderKind.Album, "al-2", "Afterglow EP"), Ct)).Tracks.Single();
        Assert.Equal("http://music.local:4533/library/parts/s-7/1700000000/file.mp3?X-Plex-Token=plex-token", track.Url);
        Assert.Equal(TimeSpan.FromSeconds(178), track.Duration);
    }

    [Theory]
    [InlineData(MediaServerKind.Navidrome, "Navidrome refused the sign-in")]
    [InlineData(MediaServerKind.Jellyfin, "refused the sign-in")]
    [InlineData(MediaServerKind.Plex, "refused the sign-in")]
    public async Task A_wrong_password_says_so(MediaServerKind kind, string message)
    {
        var (_, http, _) = Fake(kind);
        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => SignIn(kind, http, "wrong"));
        Assert.Contains(message, ex.Message);
    }

    [Fact]
    public async Task The_wrong_kind_of_server_is_explained()
    {
        // A Plex server asked as if it were Navidrome: it refuses without the token (401).
        var http = new HttpClient(new FakePlex());
        await Assert.ThrowsAsync<HttpRequestException>(() => SignIn(MediaServerKind.Navidrome, http, "sesame"));
        await Assert.ThrowsAsync<HttpRequestException>(() => MusicLibrary.SignInAsync(MediaServerKind.Navidrome, "", "ftp://x", "lee", "p", http, Ct));
        await Assert.ThrowsAsync<HttpRequestException>(() => MusicLibrary.SignInAsync(MediaServerKind.Jellyfin, "", "http://x", "", "p", http, Ct));
    }

    [Theory]
    [InlineData("music.local:4533", "http://music.local:4533")]
    [InlineData("https://music.example.com/navidrome/", "https://music.example.com/navidrome")]
    [InlineData("http://10.0.0.5:32400?x=1", "http://10.0.0.5:32400")]
    [InlineData("", null)]
    [InlineData("ftp://x", null)]
    public void Addresses_are_tidied(string typed, string? expected) => Assert.Equal(expected, MediaServer.NormaliseUrl(typed));

    [Fact]
    public void Servers_are_saved_with_the_settings()
    {
        var path = Path.Combine(Path.GetTempPath(), $"avaomarchyamp-{Guid.NewGuid():N}.json");
        try
        {
            var server = new MediaServer(MediaServerKind.Jellyfin, "Den", "http://den:8096") { User = "lee", Token = "t", UserId = "u", DeviceId = "d" };
            new AppSettings { MediaServers = [server], LibraryServer = "Den", Tab = 2 }.Save(path);
            Assert.Contains("\"Jellyfin\"", File.ReadAllText(path));
            var loaded = AppSettings.Load(path);
            Assert.Equal(server, Assert.Single(loaded.MediaServers));
            Assert.Equal("Den", loaded.LibraryServer);
            Assert.Equal(2, loaded.Tab);
        }
        finally { File.Delete(path); }
    }

    // ---- The Library tab -----------------------------------------------------------------

    [Fact]
    public async Task The_library_tab_opens_folders_goes_back_and_plays_the_rest_of_the_list()
    {
        var fake = new FakeNavidrome();
        var http = new HttpClient(fake);
        var server = await SignIn(MediaServerKind.Navidrome, http, FakeNavidrome.Password);
        (string Source, IReadOnlyList<StationTrack> Tracks, int Index)? played = null;
        var added = new List<StationTrack>();
        var vm = new LibraryViewModel(http, [server], server.Name, (s, t, i) => played = (s, t, i), (_, t) => added.AddRange(t));

        await Until(() => vm.Items.Count == 3);
        Assert.Equal(["Artists", "Albums", "Playlists"], vm.Items.Select(i => i.Name));
        Assert.False(vm.CanGoBack);

        await vm.OpenSelectedCommand.ExecuteAsync(vm.Items[0]);
        Assert.Equal("Artists", vm.Location);
        vm.Filter = "harb";
        var harbour = Assert.Single(vm.Items);
        vm.Selected = harbour;
        await vm.OpenSelectedCommand.ExecuteAsync(null);
        Assert.Equal(["Neon Coast", "Afterglow EP"], vm.Items.Select(i => i.Name));
        Assert.Equal("", vm.Filter);

        // + Playlist on an album adds all of it.
        vm.Selected = vm.Items[0];
        await vm.AddSelectedToPlaylistCommand.ExecuteAsync(null);
        Assert.Equal(6, added.Count);

        await vm.OpenSelectedCommand.ExecuteAsync(vm.Items[0]);
        Assert.Equal(6, vm.Items.Count);
        Assert.Equal("3:41", vm.Items[0].Length);
        Assert.Equal("Neon Coast · FLAC", vm.Items[0].Details);
        vm.Selected = vm.Items[2];
        vm.PlaySelectedCommand.Execute(null);
        Assert.Equal("Neon Coast", played!.Value.Source);
        Assert.Equal(6, played.Value.Tracks.Count);
        Assert.Equal(2, played.Value.Index);

        vm.PlayingUrl = vm.Items[2].Track!.Url;
        Assert.True(vm.Items[2].IsCurrent);

        // Back returns to the artist list as it was left (filter and row), without asking the server again.
        var calls = fake.Requests.Count;
        vm.BackCommand.Execute(null);
        vm.BackCommand.Execute(null);
        Assert.Equal("harb", vm.Filter);
        Assert.Equal("Harbour Lights", vm.Selected?.Name);
        vm.HomeCommand.Execute(null);
        Assert.Equal(3, vm.Items.Count);
        Assert.Equal(calls, fake.Requests.Count);
    }

    [Fact]
    public async Task Adding_and_removing_servers()
    {
        var http = new HttpClient(new FakePlex());
        var changes = 0;
        var vm = new LibraryViewModel(http, [], null, (_, _, _) => { }, (_, _) => { });
        vm.ServersChanged += () => changes++;
        Assert.True(vm.NoServer);

        var server = await SignIn(MediaServerKind.Plex, http, FakePlex.Token);
        vm.AddSignedIn(server);
        Assert.Same(server, vm.Server);
        await Until(() => vm.Items.Count == 3);
        vm.AddSignedIn(server with { Token = FakePlex.Token });
        Assert.Single(vm.Servers);
        Assert.True(changes > 0);

        vm.RemoveServerCommand.Execute(null);
        Assert.Empty(vm.SavedServers);
        Assert.Null(vm.Server);
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++) await Task.Delay(10, Ct);
        Assert.True(done());
    }
}
