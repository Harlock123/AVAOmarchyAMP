using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using OmarchyAmp.Audio;
using OmarchyAmp.Avalonia.Services;
using OmarchyAmp.Avalonia.ViewModels;
using OmarchyAmp.Core;

namespace OmarchyAmp.Tests;

public sealed class DownloadTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("amp-downloads-").FullName;
    private string Folder => Path.Combine(_root, "Music");
    private readonly List<IDisposable> _owned = [];

    public void Dispose()
    {
        foreach (var o in _owned) o.Dispose();
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
    }

    private static readonly byte[] Flac = Encoding.ASCII.GetBytes("fLaC" + new string('x', 300_000));

    /// <summary>A music server: /rest/stream.view?id=N is a FLAC file; /live is a radio stream; /page is a web page; /gone is 404.</summary>
    private static FakeHttp Server() => new((request, _) =>
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path.EndsWith("stream.view", StringComparison.Ordinal))
        {
            var content = new ByteArrayContent(Flac);
            content.Headers.ContentType = new MediaTypeHeaderValue("audio/flac");
            content.Headers.ContentLength = Flac.Length;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        }
        if (path == "/live")
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[1000]) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/mpeg");
            response.Headers.TryAddWithoutValidation("icy-name", "Groove Salad");
            return response;
        }
        if (path == "/page")
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html></html>", Encoding.UTF8, "text/html") };
        return new HttpResponseMessage(HttpStatusCode.NotFound) { ReasonPhrase = "Not Found" };
    });

    private const string Track7 = "https://music.local/rest/stream.view?id=7&format=raw&u=lee&t=secret-token&s=salt1&v=1.16.1&c=AVAOmarchyAMP&f=json";

    /// <summary>yt-dlp that "downloads" a page as id.webm, saying its codec is Opus; ffmpeg that copies, keeping the arguments.</summary>
    private static (YtDlp YtDlp, Downloader.ToolRunner Ffmpeg, List<IReadOnlyList<string>> FfmpegCalls) FakeTools()
    {
        var calls = new List<IReadOnlyList<string>>();
        var ytDlp = new YtDlp((args, _) =>
        {
            var template = args[args.ToList().IndexOf("-o") + 1];
            var file = template.Replace("%(id)s", "dQw4w9WgXcQ").Replace("%(ext)s", "webm");
            File.WriteAllBytes(file, new byte[5000]);
            return Task.FromResult($"[progress]  12.5%\n[progress] 100.0%\n[file] {file}\n[codec] opus\n");
        });
        Downloader.ToolRunner ffmpeg = (_, args, _) =>
        {
            lock (calls) calls.Add(args);
            File.Copy(args[args.ToList().IndexOf("-i") + 1], args[^1]);
            return Task.FromResult(0);
        };
        return (ytDlp, ffmpeg, calls);
    }

    private Downloader Downloader(FakeHttp? http = null, YtDlp? ytDlp = null, Downloader.ToolRunner? ffmpeg = null)
    {
        var tools = FakeTools();
        var d = new Downloader(Folder, new HttpClient(http ?? Server()), ytDlp ?? tools.YtDlp, ffmpeg ?? tools.Ffmpeg);
        _owned.Add(d);
        return d;
    }

    private static DownloadJob Finished(DownloadJob job)
    {
        var clock = Stopwatch.StartNew();
        while (job.State is DownloadState.Waiting or DownloadState.Downloading)
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException($"{job.Request.Url} still {job.State}");
            Thread.Sleep(10);
        }
        return job;
    }

    // ---- Names --------------------------------------------------------------------------------

    [Theory]
    [InlineData("Night Drive", "Harbour Lights", "Neon Coast", 3, "flac", "Harbour Lights/Neon Coast/03 Harbour Lights - Night Drive.flac")]
    [InlineData("Harbour Lights - Night Drive", "Harbour Lights", null, null, "mp3", "Harbour Lights/Harbour Lights - Night Drive.mp3")]
    [InlineData("Glass Coast - Tidal (Official Video)", null, "GlassCoastVEVO", null, "opus", "Glass Coast/GlassCoastVEVO/Glass Coast - Tidal (Official Video).opus")]
    [InlineData("lofi beats to study to", null, "Chill Channel", null, "m4a", "Chill Channel/Chill Channel - lofi beats to study to.m4a")]
    [InlineData("What?: A/B \"mix\"", "AC/DC", "Live: 1979*", 12, "flac", "AC_DC/Live_ 1979_/12 AC_DC - What__ A_B _mix_.flac")]
    [InlineData("   ", null, null, null, "mp3", "Unknown artist/Unknown artist - Untitled.mp3")]
    public void Files_are_named_artist_album_number_title(string title, string? artist, string? album, int? number, string ext, string expected) =>
        Assert.Equal(expected, global::OmarchyAmp.Core.Downloader.RelativePath(new DownloadRequest("https://x/y", title) { Artist = artist, Album = album, Number = number }, ext));

    [Fact]
    public void Names_are_safe_everywhere()
    {
        Assert.Equal("CON_", global::OmarchyAmp.Core.Downloader.Safe("CON"));
        Assert.Equal("Untitled", global::OmarchyAmp.Core.Downloader.Safe("///"));
        Assert.Equal("dots", global::OmarchyAmp.Core.Downloader.Safe("dots..."));
        Assert.True(global::OmarchyAmp.Core.Downloader.Safe(new string('a', 300)).Length <= 80);
    }

    [Fact]
    public void Sources_are_keyed_without_their_tokens()
    {
        var key = global::OmarchyAmp.Core.Downloader.Key(Track7);
        Assert.Equal("https://music.local/rest/stream.view?id=7", key);
        Assert.Equal(key, global::OmarchyAmp.Core.Downloader.Key("https://MUSIC.local/rest/stream.view?t=new-token&s=salt2&id=7&u=lee"));
        Assert.Equal("http://jf.local:8096/Audio/abc/stream", global::OmarchyAmp.Core.Downloader.Key("http://jf.local:8096/Audio/abc/stream?static=true&api_key=K"));
        Assert.Equal("https://plex.local/library/parts/9/1/file.flac", global::OmarchyAmp.Core.Downloader.Key("https://plex.local/library/parts/9/1/file.flac?X-Plex-Token=T"));
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", global::OmarchyAmp.Core.Downloader.Key("https://www.youtube.com/watch?v=dQw4w9WgXcQ"));
        Assert.NotEqual(global::OmarchyAmp.Core.Downloader.Key("https://www.youtube.com/watch?v=aaa"), global::OmarchyAmp.Core.Downloader.Key("https://www.youtube.com/watch?v=bbb"));
    }

    [Theory]
    [InlineData("flac", "https://s/rest/stream.view?id=1", null, "audio/mpeg", "flac")]
    [InlineData(null, "https://s/rest/stream.view?id=1", "song.ogg", null, "ogg")]
    [InlineData(null, "https://s/music/a.mp3", null, "audio/flac", "mp3")]
    [InlineData(null, "https://s/rest/stream.view?id=1", null, "audio/x-m4a", "m4a")]
    [InlineData(null, "https://s/stream", null, "application/octet-stream", "mp3")]
    public void The_extension_comes_from_the_list_address_name_or_type(string? format, string url, string? name, string? type, string expected) =>
        Assert.Equal(expected, global::OmarchyAmp.Core.Downloader.Extension(format, url, name, type));

    // ---- Downloading --------------------------------------------------------------------------

    [Fact]
    public void A_server_track_is_saved_as_it_is_and_found_again_with_a_new_token()
    {
        var downloads = Downloader();
        var job = Finished(downloads.Add(new DownloadRequest(Track7, "Night Drive") { Artist = "Harbour Lights", Album = "Neon Coast", Number = 1, Format = "flac", Duration = TimeSpan.FromSeconds(221) }));
        Assert.True(job.State == DownloadState.Done, job.Error);
        Assert.Equal(Path.Combine(Folder, "Harbour Lights", "Neon Coast", "01 Harbour Lights - Night Drive.flac"), job.File);
        Assert.Equal(Flac, File.ReadAllBytes(job.File!));

        // Signing in again changes the token; it's the same track.
        Assert.Equal(job.File, downloads.LocalCopy(Track7.Replace("secret-token", "fresh-token")));
        Assert.Null(downloads.LocalCopy("https://music.local/rest/stream.view?id=8&t=secret-token"));
        var index = File.ReadAllText(Path.Combine(Folder, global::OmarchyAmp.Core.Downloader.IndexName));
        Assert.DoesNotContain("secret-token", index);
        Assert.DoesNotContain("salt1", index);
        Assert.True(SpinWait.SpinUntil(() => !Directory.Exists(Path.Combine(Folder, ".downloading")), 5000)); // nothing half-finished left behind

        // Asking again doesn't fetch it again; a new downloader (a restart) still knows it.
        Assert.Equal(DownloadState.Done, downloads.Add(new DownloadRequest(Track7, "Night Drive")).State);
        Assert.Equal(job.File, Downloader().LocalCopy(Track7));
    }

    [Fact]
    public void Two_tracks_with_the_same_name_both_keep_their_files()
    {
        var downloads = Downloader();
        var a = Finished(downloads.Add(new DownloadRequest("https://music.local/rest/stream.view?id=1", "Intro") { Artist = "X" }));
        var b = Finished(downloads.Add(new DownloadRequest("https://music.local/rest/stream.view?id=2", "Intro") { Artist = "X" }));
        Assert.EndsWith("X - Intro.flac", a.File);
        Assert.EndsWith("X - Intro (2).flac", b.File);
    }

    [Fact]
    public void Live_streams_missing_files_and_local_files_fail_with_a_reason()
    {
        var downloads = Downloader();
        Assert.Contains("live stream", Finished(downloads.Add(new DownloadRequest("https://music.local/live", "Groove Salad"))).Error);
        Assert.Contains("404", Finished(downloads.Add(new DownloadRequest("https://music.local/gone.mp3", "Gone"))).Error);
        Assert.Contains("already on this computer", Finished(downloads.Add(new DownloadRequest("/home/me/a.mp3", "A"))).Error);
        Assert.Empty(Directory.EnumerateFiles(Folder, "*.mp3", SearchOption.AllDirectories));
    }

    [Fact]
    public void A_web_page_goes_through_yt_dlp_into_its_codecs_own_file_with_tags()
    {
        var tools = FakeTools();
        var downloads = Downloader(ytDlp: tools.YtDlp, ffmpeg: tools.Ffmpeg);
        var progress = new List<double>();
        downloads.Changed += j => { lock (progress) progress.Add(j.Progress); };
        var job = Finished(downloads.Add(new DownloadRequest("https://www.youtube.com/watch?v=dQw4w9WgXcQ", "Glass Coast - Tidal") { Album = "GlassCoastVEVO" }));
        Assert.True(job.State == DownloadState.Done, job.Error);
        Assert.Equal(Path.Combine(Folder, "Glass Coast", "GlassCoastVEVO", "Glass Coast - Tidal.opus"), job.File);
        var args = Assert.Single(tools.FfmpegCalls);
        Assert.Contains("title=Tidal", args);
        Assert.Contains("artist=Glass Coast", args);
        Assert.Contains("album=GlassCoastVEVO", args);
        Assert.Equal(["-c", "copy"], args.SkipWhile(a => a != "-c").Take(2)); // copied, never converted
        lock (progress) Assert.Contains(0.125, progress);

        // A plain address that turns out to be a web page goes the same way.
        var page = Finished(downloads.Add(new DownloadRequest("https://music.local/page", "Some page")));
        Assert.True(page.State == DownloadState.Done, page.Error);
    }

    [Fact]
    public void Without_ffmpeg_the_web_download_keeps_yt_dlps_file()
    {
        var tools = FakeTools();
        var downloads = Downloader(ytDlp: tools.YtDlp, ffmpeg: (_, _, _) => Task.FromResult(1));
        var job = Finished(downloads.Add(new DownloadRequest("https://soundcloud.com/a/b", "Artist - Song")));
        Assert.True(job.State == DownloadState.Done, job.Error);
        Assert.EndsWith(Path.Combine("Artist", "Artist - Song.webm"), job.File);
    }

    // ---- The Downloads library ----------------------------------------------------------------

    [Fact]
    public async Task Downloads_browse_by_artist_and_album_offline()
    {
        var downloads = Downloader();
        foreach (var (id, title, number) in new[] { (3, "Coastline", 3), (1, "Night Drive", 1), (2, "Neon Rain", 2) })
            Finished(downloads.Add(new DownloadRequest($"https://music.local/rest/stream.view?id={id}", title) { Artist = "Harbour Lights", Album = "Neon Coast", Number = number, Format = "flac" }));
        // And music put there by hand.
        Directory.CreateDirectory(Path.Combine(Folder, "Glass Coast", "Tides"));
        File.WriteAllBytes(Path.Combine(Folder, "Glass Coast", "Tides", "02 Glass Coast - Undertow.mp3"), [1]);
        File.WriteAllBytes(Path.Combine(Folder, "loose.mp3"), [1]);
        File.WriteAllText(Path.Combine(Folder, "notes.txt"), "not music");

        IMusicLibrary library = new DownloadsLibrary(Folder);
        var roots = (await library.BrowseAsync(null, TestContext.Current.CancellationToken)).Folders;
        Assert.Equal(["Artists", "Albums", "All tracks"], roots.Select(f => f.Title));
        Assert.Equal("5 tracks", roots[2].Details);

        var artists = (await library.BrowseAsync(roots[0], TestContext.Current.CancellationToken)).Folders;
        Assert.Equal(["Glass Coast", "Harbour Lights", "Unknown artist"], artists.Select(a => a.Title));
        var harbour = await library.BrowseAsync(artists[1], TestContext.Current.CancellationToken);
        var album = Assert.Single(harbour.Folders);
        var tracks = (await library.BrowseAsync(album, TestContext.Current.CancellationToken)).Tracks;
        Assert.Equal(["Night Drive", "Neon Rain", "Coastline"], tracks.Select(t => t.Title));
        Assert.True(File.Exists(tracks[0].Url));
        Assert.Equal("flac", tracks[0].Format);

        var albums = (await library.BrowseAsync(roots[1], TestContext.Current.CancellationToken)).Folders;
        Assert.Equal(["Neon Coast", "Tides"], albums.Select(a => a.Title));
        var undertow = Assert.Single((await library.BrowseAsync(albums[1], TestContext.Current.CancellationToken)).Tracks);
        Assert.Equal(("Undertow", "Glass Coast", 2), (undertow.Title, undertow.Artist, undertow.Number));
        Assert.Equal(5, (await library.BrowseAsync(roots[2], TestContext.Current.CancellationToken)).Tracks.Count);
    }

    // ---- In the player ------------------------------------------------------------------------

    [Fact]
    public void The_playlist_downloads_marks_and_lists_them_in_the_Library()
    {
        using var vm = new MainViewModel(new NullPlayer("no sound in tests"), new AppSettings { DownloadFolder = Folder },
            Path.Combine(_root, "s.json"), libraryHttp: new HttpClient(Server()), ytDlp: FakeTools().YtDlp);
        vm.AddListTracksToPlaylist("Neon Coast",
        [
            new StationTrack("Night Drive", "Harbour Lights", "Neon Coast", Track7, 0) { Format = "flac", Number = 1, Duration = TimeSpan.FromSeconds(221) },
            new StationTrack("Groove Salad", null, null, "https://music.local/live", 0),
        ]);
        File.WriteAllBytes(Path.Combine(_root, "local.mp3"), [1]);
        vm.AddPaths([Path.Combine(_root, "local.mp3")], autoPlay: false);

        var said = vm.DownloadTracks([0, 1, 2, 2, 99]);
        Assert.Contains("Downloading 2 tracks", said);
        Assert.Contains("1 is a file on this computer already", said);
        foreach (var job in vm.Downloads.Jobs) Finished(job);
        vm.ShowDownloadMarks();
        Assert.Equal(["✓", "✗", ""], vm.Tracks.Select(t => t.DownloadMark));
        Assert.Contains("live stream", vm.Tracks[1].DownloadTip);
        Assert.Contains("already downloaded", vm.DownloadTracks([0]));

        // The Library tab lists Downloads first, and never saves it as a server.
        Assert.True(vm.Library.Servers[0].IsDownloads);
        Assert.Equal(Folder, vm.Library.Servers[0].Url);
        Assert.DoesNotContain(vm.Library.SavedServers, s => s.IsDownloads);

        // From the CLI too.
        var commands = new RemoteCommands(vm);
        Assert.Contains("already downloaded", commands.Execute(new RemoteRequest("download", ["1"])).Message);
        var refused = commands.Execute(new RemoteRequest("download", ["9"]));
        Assert.False(refused.Ok);
        Assert.Contains("isn't a track number", refused.Message);
        var listed = commands.Execute(new RemoteRequest("playlist", [])).Items!;
        Assert.EndsWith(".flac", listed[0]!["downloaded"]!.ToString());
        Assert.Null(listed[1]!["downloaded"]);

        // A new folder: the setting is saved, the Library's entry moves, the old track isn't there.
        var elsewhere = Path.Combine(_root, "Elsewhere");
        Assert.Equal($"Downloads go to {elsewhere}", commands.Execute(new RemoteRequest("download", ["folder", elsewhere])).Message);
        Assert.Equal(elsewhere, vm.Library.Servers[0].Url);
        vm.ShowDownloadMarks();
        Assert.Equal("", vm.Tracks[0].DownloadMark);
        vm.SaveSettings();
        Assert.Equal(elsewhere, AppSettings.Load(Path.Combine(_root, "s.json")).DownloadFolder);
    }

    [Fact]
    public void A_folder_picked_for_one_download_leaves_the_downloads_folder_alone()
    {
        var d = Downloader();
        var usb = Path.Combine(_root, "USB");
        var request = new DownloadRequest(Track7, "Night Drive") { Artist = "Harbour Lights", Format = "flac" };

        var there = Finished(d.Add(request, usb));
        Assert.Equal((DownloadState.Done, usb), (there.State, there.Folder));
        Assert.Equal(Path.Combine(usb, "Harbour Lights", "Harbour Lights - Night Drive.flac"), there.File);
        Assert.Equal(Flac, File.ReadAllBytes(there.File!));
        Assert.Null(d.LocalCopy(Track7));
        Assert.Equal(there.File, d.LocalCopy(Track7, usb));
        Assert.False(Directory.Exists(Folder));

        // Saved there already: not fetched twice. The downloads folder still gets its own copy.
        Assert.Equal(there.File, d.Add(request, usb + Path.DirectorySeparatorChar).File);
        var here = Finished(d.Add(request, Folder));
        Assert.Null(here.Folder);
        Assert.Equal(here.File, d.LocalCopy(Track7));

        // Nothing half-finished is left beside the music (just after the job says it's done).
        Assert.True(SpinWait.SpinUntil(() => !Directory.Exists(Path.Combine(usb, ".downloading")), 5000));
        Assert.Single(Directory.GetDirectories(usb));
    }

    [Fact]
    public async Task A_stations_songs_download_from_its_own_list_and_are_marked()
    {
        const string list = """
            {"tracks":[
              {"title":"Night Drive","artist":"Harbour Lights","album":"-","url":"https://radio.local/stream.view?id=1"},
              {"title":"Neon Rain","artist":"Harbour Lights","album":"Neon Coast","url":"https://radio.local/stream.view?id=2"},
              {"title":"Afterglow","artist":"Glass Coast","url":"https://radio.local/stream.view?id=3"}]}
            """;
        var directory = new RadioDirectory(new HttpClient(new FakeHttp((_, _) =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(list, Encoding.UTF8, "application/json") })));
        using var vm = new MainViewModel(new NullPlayer("no sound in tests"), new AppSettings { DownloadFolder = Folder },
            Path.Combine(_root, "s.json"), directory, new HttpClient(Server()), FakeTools().YtDlp);
        var radio = vm.Radio;
        await radio.OpenTracksCommand.ExecuteAsync(new StationItem(new RadioStation("Test FM", "https://radio.local/stream", "", "", StationSource.Cliamp, "https://radio.local/tracks")));
        Assert.Equal(3, radio.Tracks.Count);
        Assert.Contains("Select the tracks", vm.DownloadListTracks(radio.PickedTracks));

        // Picked in any order, they go in the list's; "-" is no album.
        radio.SelectedTracks.Add(radio.Tracks[1]);
        radio.SelectedTracks.Add(radio.Tracks[0]);
        Assert.Contains("Downloading 2 tracks", vm.DownloadListTracks(radio.PickedTracks));
        foreach (var job in vm.Downloads.Jobs) Finished(job);
        Assert.True(File.Exists(Path.Combine(Folder, "Harbour Lights", "Harbour Lights - Night Drive.flac")));
        Assert.True(File.Exists(Path.Combine(Folder, "Harbour Lights", "Neon Coast", "Harbour Lights - Neon Rain.flac")));
        vm.ShowDownloadMarks();
        Assert.Equal(["✓", "✓", ""], radio.Tracks.Select(t => t.DownloadMark));

        // To a folder of its own: marked, and the downloads folder doesn't have it.
        var usb = Path.Combine(_root, "USB");
        Assert.Contains(usb, vm.DownloadListTracks([radio.Tracks[2].Track], usb));
        Finished(vm.Downloads.Jobs[^1]);
        vm.ShowDownloadMarks();
        Assert.Equal("✓", radio.Tracks[2].DownloadMark);
        Assert.Contains(usb, radio.Tracks[2].DownloadTip);
        Assert.Null(vm.Downloads.LocalCopy(radio.Tracks[2].Track.Url));

        // The marks are still there when the list is filtered.
        radio.Filter = "neon";
        Assert.Equal("✓", Assert.Single(radio.Tracks).DownloadMark);
        Assert.Empty(vm.Tracks); // and none of it touched the playlist
    }
}
