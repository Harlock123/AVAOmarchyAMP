using OmarchyAmp.Avalonia.ViewModels;
using OmarchyAmp.Core;

namespace OmarchyAmp.Tests;

public sealed class YtDlpTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=abc", true)]
    [InlineData("https://youtu.be/abc", true)]
    [InlineData("https://music.youtube.com/playlist?list=x", true)]
    [InlineData("https://soundcloud.com/someone/a-song", true)]
    [InlineData("https://someband.bandcamp.com/album/first", true)]
    [InlineData("https://notyoutube.com/watch", false)]
    [InlineData("http://ice1.somafm.com/groovesalad-128-mp3", false)]
    [InlineData("/home/me/music/song.mp3", false)]
    public void Knows_which_addresses_are_for_yt_dlp(string url, bool handled) => Assert.Equal(handled, YtDlp.Handles(url));

    [Fact]
    public async Task Searches_youtube_into_tracks_and_playlists()
    {
        var fake = new FakeYtDlp();
        var result = await fake.Create().ListAsync("night drive", WebSite.YouTube, Ct);

        Assert.Equal(["-J", "--flat-playlist", "--playlist-end", "500", "--no-warnings", "ytsearch30:night drive"], fake.Calls.Single());
        Assert.Equal("“night drive” on YouTube", result.Title);
        var album = Assert.Single(result.Listing.Folders);
        Assert.Equal((FakeYtDlp.PlaylistUrl, "Harbour Lights - Neon Coast (Full Album)"), (album.Id, album.Title));
        Assert.Equal("Harbour Lights · 6 items", album.Details);

        var tracks = result.Listing.Tracks;
        Assert.Equal(3, tracks.Count);
        // A YouTube channel is shown under the title, not glued to it as an artist.
        Assert.Equal("Harbour Lights - Night Drive (Official Audio)", tracks[0].DisplayName);
        Assert.Equal("Harbour Lights", tracks[0].Album);
        Assert.Equal(TimeSpan.FromSeconds(221), tracks[0].Duration);
        Assert.Equal(FakeYtDlp.VideoUrl, tracks[0].Url);
        Assert.Equal("live", tracks[1].Format);
        Assert.Null(tracks[1].Duration);
    }

    [Fact]
    public async Task Searches_soundcloud_with_uploaders_as_artists()
    {
        var fake = new FakeYtDlp();
        var result = await fake.Create().ListAsync("lofi", WebSite.SoundCloud, Ct);
        Assert.Equal("scsearch30:lofi", fake.Calls.Single()[^1]);
        var track = Assert.Single(result.Listing.Tracks);
        Assert.Equal("Marrow - Rain on Glass", track.DisplayName);
        Assert.Equal("https://soundcloud.com/marrow/rain-on-glass", track.Url);
        Assert.Equal("Quiet Hours", Assert.Single(result.Listing.Folders).Title);
    }

    [Fact]
    public async Task Lists_a_playlist_skipping_unavailable_videos()
    {
        var result = await new FakeYtDlp().Create().ListAsync(FakeYtDlp.PlaylistUrl, WebSite.SoundCloud, Ct);
        Assert.Equal("Harbour Lights - Neon Coast (Full Album)", result.Title);
        Assert.Equal(["Night Drive", "Sodium Glow", "Low Tide"], result.Listing.Tracks.Select(t => t.Title));
    }

    [Fact]
    public async Task Resolves_a_video_to_its_audio_and_headers()
    {
        var fake = new FakeYtDlp();
        var media = await fake.Create().ResolveAsync(FakeYtDlp.VideoUrl, Ct);
        Assert.Equal(["-J", "-f", "bestaudio/best", "--no-playlist", "--no-warnings", FakeYtDlp.VideoUrl], fake.Calls.Single());
        Assert.Equal("https://rr1.googlevideo.example/videoplayback?id=nightdrive1&itag=251", media.StreamUrl);
        Assert.Equal("Harbour Lights - Night Drive (Official Audio)", media.Title);
        Assert.Null(media.Artist);
        Assert.Equal("OPUS", media.Codec);
        Assert.Equal(TimeSpan.FromSeconds(221), media.Duration);
        Assert.False(media.IsLive);
        Assert.Equal("Mozilla/5.0 (test)", media.Headers["user-agent"]);
    }

    [Fact]
    public void Reads_merged_formats_and_live_streams()
    {
        var media = YtDlp.ParseMedia("""
            {"title": "Live set 2026-12-13 00:17", "uploader": "Marrow", "extractor_key": "Soundcloud", "is_live": true, "duration": 99,
             "url": "https://video.example/merged", "requested_formats": [
               {"url": "https://video.example/v", "acodec": "none", "vcodec": "avc1"},
               {"url": "https://video.example/a.m3u8", "acodec": "mp4a.40.2", "http_headers": {"Referer": "https://example"}}]}
            """);
        Assert.Equal("https://video.example/a.m3u8", media.StreamUrl);
        Assert.Equal("Live set", media.Title);
        Assert.Equal("AAC", media.Codec);
        Assert.True(media.IsLive);
        Assert.Null(media.Duration);
        Assert.Equal("Marrow", media.Artist);
        Assert.Equal("https://example", media.Headers["Referer"]);
    }

    [Theory]
    [InlineData("ERROR: [youtube] abc123: Video unavailable. This video is private\n", "Video unavailable. This video is private")]
    [InlineData("WARNING: x\nERROR: Unsupported URL: https://example.com/\n", "Unsupported URL: https://example.com/")]
    [InlineData("", "yt-dlp couldn't read that.")]
    public void Explains_yt_dlp_errors(string stderr, string message) => Assert.Equal(message, YtDlp.ErrorMessage(stderr));

    [Fact]
    public async Task Missing_yt_dlp_is_explained()
    {
        // A YtDlp with no runner looks on the PATH; Default is shared, so a fresh instance is used.
        var ytDlp = new YtDlp();
        if (ytDlp.IsAvailable) return; // installed here: nothing to check
        var ex = await Assert.ThrowsAsync<YtDlpException>(() => ytDlp.ListAsync("anything", WebSite.YouTube, Ct));
        Assert.Equal(YtDlp.NotInstalled, ex.Message);
    }

    private static (WebViewModel Web, List<(string Source, List<StationTrack> Tracks, int Index)> Played, List<(string, List<StationTrack>)> Added) Web()
    {
        var played = new List<(string, List<StationTrack>, int)>();
        var added = new List<(string, List<StationTrack>)>();
        var web = new WebViewModel(new FakeYtDlp().Create(), WebSite.YouTube,
            (source, tracks, index) => played.Add((source, tracks.ToList(), index)),
            (source, tracks) => added.Add((source, tracks.ToList())));
        return (web, played, added);
    }

    [Fact]
    public async Task Web_tab_searches_opens_playlists_and_goes_back()
    {
        var (web, played, added) = Web();
        Assert.True(web.ShowWelcome);
        web.Query = "night drive";
        await web.SearchCommand.ExecuteAsync(null);
        Assert.False(web.ShowWelcome);
        Assert.Equal("“night drive” on YouTube", web.Location);
        Assert.Equal(4, web.Items.Count);
        Assert.True(web.Items[0].IsFolder); // playlists first
        Assert.False(web.CanGoBack);

        web.Selected = web.Items[2]; // the live radio
        await web.OpenSelectedCommand.ExecuteAsync(null);
        var play = Assert.Single(played);
        Assert.Equal(("YouTube", 1, 3), (play.Source, play.Index, play.Tracks.Count));

        web.Selected = web.Items[0];
        await web.OpenSelectedCommand.ExecuteAsync(null);
        Assert.Equal("“night drive” on YouTube › Harbour Lights - Neon Coast (Full Album)", web.Location);
        Assert.True(web.CanGoBack);
        web.AddAllToPlaylistCommand.Execute(null);
        Assert.Equal(("Harbour Lights - Neon Coast (Full Album)", 3), (added[0].Item1, added[0].Item2.Count));

        web.BackCommand.Execute(null);
        Assert.Equal(4, web.Items.Count);
        Assert.Equal("Harbour Lights - Neon Coast (Full Album)", web.Selected?.Name); // back where we were

        await web.AddSelectedToPlaylistCommand.ExecuteAsync(null); // a whole playlist from the search
        Assert.Equal(3, added[1].Item2.Count);
    }

    [Fact]
    public async Task Web_tab_lists_pasted_links_and_shows_errors()
    {
        var (web, _, _) = Web();
        web.Query = "www.youtube.com/playlist?list=PLharbour"; // typed without https://
        await web.SearchCommand.ExecuteAsync(null);
        Assert.Equal(3, web.Items.Count);
        Assert.Equal("Harbour Lights - Neon Coast (Full Album)", web.Location);

        web.Query = "https://example.com/not-music";
        await web.SearchCommand.ExecuteAsync(null);
        Assert.Equal("Unsupported URL: https://example.com/not-music", web.Message);
    }

    [Fact]
    public void Settings_remember_the_site()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory().FullName, "settings.json");
        new AppSettings { WebSite = WebSite.SoundCloud, Tab = 3 }.Save(path);
        Assert.Contains("\"SoundCloud\"", File.ReadAllText(path));
        var loaded = AppSettings.Load(path);
        Assert.Equal((WebSite.SoundCloud, 3), (loaded.WebSite, loaded.Tab));
    }
}
