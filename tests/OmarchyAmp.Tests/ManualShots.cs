using System.Text.Json.Nodes;
using System.Net;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OmarchyAmp.Audio;
using OmarchyAmp.Avalonia;
using OmarchyAmp.Avalonia.Controls;
using OmarchyAmp.Avalonia.Services;
using OmarchyAmp.Avalonia.ViewModels;
using OmarchyAmp.Avalonia.Views;
using OmarchyAmp.Core;

namespace OmarchyAmp.Tests;

/// <summary>
/// The user guide's and README's pictures: the real window, drawn with Skia on Avalonia's headless
/// platform. Only with MANUAL_SHOTS=folder (docs/manual/build.sh sets it); otherwise it does nothing.
/// The music is made up here (chords and drums, so the visualizer has something to show), the
/// radio data is a saved copy of cliamp's (Fixtures/), and System is Omarchy's stock Tokyo Night.
/// </summary>
public sealed class ManualShots
{
    private static readonly string Fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures");

    /// <summary>The made-up album: file name and the length it claims.</summary>
    private static readonly (string Name, TimeSpan Length)[] Album =
    [
        ("Harbour Lights - Night Drive", new(0, 3, 41)),
        ("Harbour Lights - Neon Rain", new(0, 4, 12)),
        ("Harbour Lights - Midnight Arcade", new(0, 3, 27)),
        ("Harbour Lights - Coastline 1986", new(0, 5, 3)),
        ("Harbour Lights - Afterglow", new(0, 2, 58)),
        ("Harbour Lights - Static Hearts", new(0, 3, 50)),
        ("Harbour Lights - Last Train Home", new(0, 4, 36)),
    ];

    [Fact]
    public void Pictures()
    {
        if (Environment.GetEnvironmentVariable("MANUAL_SHOTS") is not { Length: > 0 } dir) return;
        Directory.CreateDirectory(dir);
        var music = Directory.CreateTempSubdirectory("avaomarchyamp-shots-").FullName;

        AppBuilder.Configure<App>()
            .UseSkia()
            .WithInterFont()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .SetupWithoutStarting();

        var theme = new ThemeService(Application.Current!)
        {
            ReadOmarchyTheme = () => File.ReadAllText(Path.Combine(Fixtures, "omarchy-tokyo-night.toml")),
            SystemPrefersDark = () => true,
        };
        theme.Start(BuiltInThemes.System);
        var player = new ShotPlayer(Album.ToDictionary(a => a.Name, a => a.Length));
        var navidrome = new HttpClient(new FakeNavidrome());
        var server = new MediaServer(MediaServerKind.Navidrome, "Home Navidrome", "http://music.local:4533")
        {
            User = FakeNavidrome.User, Salt = "c19b2d", Token = SubsonicLibrary.MakeToken(FakeNavidrome.Password, "c19b2d"),
        };
        var downloads = Path.Combine(music, "Downloads");
        WriteDownloads(downloads);
        var vm = new MainViewModel(player, new AppSettings { Volume = 0.72, MediaServers = [server], DownloadFolder = downloads }, Path.Combine(music, "settings.json"),
            new RadioDirectory(new HttpClient(new Cliamp())), navidrome, new FakeYtDlp().Create());
        vm.ThemeChosen += theme.Use;
        var w = new MainWindow { DataContext = vm, ThemeSource = theme, Width = 560, Height = 740, LibraryHttp = navidrome };
        w.Show();
        try
        {
            Shot(w, dir, "start");

            // An album in the playlist, the third song playing a minute and a half in.
            var paths = Album.Select(a => WriteSong(music, a.Name, Array.IndexOf(Album, a))).ToArray();
            vm.AddPaths(paths, autoPlay: false);
            Settle();
            foreach (var (item, i) in vm.Tracks.Select((t, i) => (t, i)))
            {
                item.Track.Duration = Album[i].Length;
                item.DurationText = TimeText.Format(Album[i].Length);
            }
            player.StartAt = TimeSpan.FromSeconds(84);
            vm.SelectedIndex = 2;
            vm.PlayCommand.Execute(null);
            Until(() => player.State == PlaybackState.Playing);
            Run(w, 1.5);
            Shot(w, dir, "player");

            vm.VisualizerMode = VisualizerMode.Scope;
            Run(w, 0.5);
            Shot(w, dir, "scope");
            // Every other visualizer, for the guide's gallery (build.sh cuts out the strip).
            foreach (var mode in Enum.GetValues<VisualizerMode>().Except([VisualizerMode.Bars, VisualizerMode.Scope, VisualizerMode.Off]))
            {
                vm.VisualizerMode = mode;
                vm.PopOutVisualizer(mode); // and as large as a window, for the second gallery
                Run(w, mode is VisualizerMode.Spectrogram or VisualizerMode.Terrain ? 4 : 1.5);
                var strip = "vis-" + mode.ToString().ToLowerInvariant();
                Shot(w, dir, strip);
                // The sky is empty between bursts: keep the fullest (largest) of a few pictures.
                for (var i = 0; mode == VisualizerMode.Fireworks && i < 10; i++)
                {
                    Run(w, 0.3);
                    Shot(w, dir, "try");
                    var (kept, tried) = (Path.Combine(dir, strip + ".png"), Path.Combine(dir, "try.png"));
                    if (new FileInfo(tried).Length > new FileInfo(kept).Length) File.Copy(tried, kept, overwrite: true);
                    File.Delete(tried);
                }
                Shot(w.Visualizers[0], dir, "pop-" + mode.ToString().ToLowerInvariant());
                vm.CloseVisualizers();
            }
            vm.VisualizerMode = VisualizerMode.Bars;

            // Two popped out; closing one leaves the other.
            vm.PopOutVisualizer(VisualizerMode.Flame);
            vm.PopOutVisualizer(VisualizerMode.Retro);
            Assert.Equal(2, w.Visualizers.Count);
            w.Visualizers[0].Close();
            var popped = Assert.Single(w.Visualizers);
            Run(w, 1.5);
            Shot(popped, dir, "popout");
            vm.CloseVisualizers();
            Assert.Empty(w.Visualizers);

            // The equalizer, on the Rock preset.
            vm.EqualizerVisible = true;
            vm.Equalizer.SelectedPreset = "Rock";
            Run(w, 1);
            Shot(w, dir, "equalizer");
            vm.EqualizerVisible = false;

            // Mono, and a quarter faster.
            vm.Mono = true;
            vm.Speed = 1.25;
            Run(w, 1);
            Shot(w, dir, "speed-mono");
            vm.Mono = false;
            vm.Speed = 1;

            // The radio: cliamp's stations, then one station's songs.
            vm.SelectedTab = 1;
            var load = vm.LoadStationsAsync();
            Until(() => load.IsCompleted);
            vm.Radio.Selected = vm.Radio.Stations.First(s => s.Name == "Synthwave");
            Run(w, 0.5);
            Shot(w, dir, "radio");

            var open = vm.Radio.OpenTracksCommand.ExecuteAsync(vm.Radio.Stations.First(s => s.Name == "Meditative"));
            Until(() => open.IsCompleted);
            vm.Radio.SelectedTrack = vm.Radio.Tracks[2];
            vm.Radio.PlayingUrl = vm.Radio.Tracks[2].Track.Url;
            Run(w, 0.5);
            Shot(w, dir, "tracks");
            vm.Radio.BackToStationsCommand.Execute(null);
            vm.Radio.PlayingUrl = null;

            // The error dialog, for a search on a network that doesn't allow SSL.
            var refused = new HttpRequestException(HttpRequestError.SecureConnectionError, "The SSL connection could not be established, see inner exception.",
                new System.Security.Authentication.AuthenticationException("The remote certificate is invalid because of errors in the certificate chain: UntrustedRoot"));
            var trouble = new ProblemDialog(Problem.From("The station search didn't work", refused) with { CanSearchWithoutSsl = true });
            trouble.Show();
            Run(w, 0.5);
            Shot(trouble, dir, "problem");
            trouble.Close();

            // The library: an album on a Navidrome server, its third song playing.
            vm.SelectedTab = 2;
            var lib = vm.Library;
            Until(() => lib.Items.Count == 3);
            Open(lib, "Artists");
            Open(lib, "Harbour Lights");
            Open(lib, "Neon Coast");
            lib.Selected = lib.Items[2];
            lib.PlayingUrl = lib.Items[2].Track!.Url;
            Run(w, 0.5);
            Shot(w, dir, "library");
            lib.HomeCommand.Execute(null);
            Open(lib, "Albums");
            Run(w, 0.3);
            Shot(w, dir, "library-albums");
            lib.HomeCommand.Execute(null);
            lib.PlayingUrl = null;

            // Downloads: the same album saved to this computer, and a web track.
            var navidromeEntry = lib.Server;
            lib.Server = lib.Servers.First(s => s.IsDownloads);
            Until(() => lib.Items.Count == 3 && !lib.IsLoading);
            Open(lib, "Artists");
            Run(w, 0.3);
            Shot(w, dir, "downloads");
            lib.HomeCommand.Execute(null);

            // The playlist while downloading: two saved, one on its way, one waiting.
            vm.SelectedTab = 0;
            string[] marks = ["\u2713", "\u2713", "\u219363%", "\u2193"];
            for (var i = 0; i < marks.Length; i++) vm.Tracks[i].DownloadMark = marks[i];
            Run(w, 0.3);
            Shot(w, dir, "downloads-playlist");
            foreach (var t in vm.Tracks) t.DownloadMark = "";
            vm.SelectedTab = 2;
            lib.Server = navidromeEntry;
            Until(() => lib.Items.Count == 3 && !lib.IsLoading);

            // The Web tab: a YouTube search, then a playlist from it, its second track playing.
            vm.SelectedTab = 3;
            var web = vm.Web;
            web.Query = "night drive";
            var search = web.SearchCommand.ExecuteAsync(null);
            Until(() => search.IsCompleted && !web.IsLoading);
            web.Selected = web.Items[1];
            Run(w, 0.5);
            Shot(w, dir, "web");
            var playlist = web.OpenSelectedCommand.ExecuteAsync(web.Items[0]);
            Until(() => playlist.IsCompleted && !web.IsLoading);
            web.Selected = web.Items[1];
            web.PlayingUrl = web.Items[1].Track!.Url;
            Run(w, 0.5);
            Shot(w, dir, "web-playlist");
            web.PlayingUrl = null;

            // Signing in to a server.
            lib.AddServerCommand.Execute(null);
            Settle();
            var signIn = (ServerDialog)w.OwnedWindows.Last();
            var form = (ServerSignIn)signIn.DataContext!;
            form.Address = "http://music.local:4533";
            form.User = "lee";
            form.Secret = string.Concat("ses", "ame");
            form.Name = "Home Navidrome";
            Shot(signIn, dir, "server-signin");
            form.Kind = MediaServerKind.Plex;
            form.Address = "http://192.168.1.20:32400";
            form.Name = "Living room Plex";
            Shot(signIn, dir, "server-signin-plex");
            signIn.Close();
            Settle();
            vm.SelectedTab = 0;

            // The theme picker, and a few of the themes.
            typeof(MainWindow).GetMethod("OnChooseTheme", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(w, [null, new RoutedEventArgs()]);
            Settle();
            var picker = (ThemeDialog)w.OwnedWindows.Last();
            Shot(picker, dir, "theme-picker");
            picker.Close();
            Settle();

            // The Plugins dialog, with the examples from plugins/ and two of them on.
            var pluginRoot = Path.Combine(music, "plugins");
            var examples = AppContext.BaseDirectory;
            while (!Directory.Exists(Path.Combine(examples, "plugins", "hello"))) examples = Path.GetDirectoryName(examples)!;
            foreach (var example in Directory.GetDirectories(Path.Combine(examples, "plugins")))
            {
                var target = Directory.CreateDirectory(Path.Combine(pluginRoot, Path.GetFileName(example))).FullName;
                foreach (var file in Directory.GetFiles(example)) File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
            }
            using (var plugins = new OmarchyAmp.Core.Plugins.PluginHost(pluginRoot, music,
                       [new OmarchyAmp.Core.Plugins.PluginSetting { Id = "listenbrainz", Config = new Dictionary<string, string> { ["token"] = "5f2c9d1e-8a7b-4c3d-9e1f-0a2b3c4d5e6f" } }],
                       new FakePluginPlayer(), new HttpClient(new FakeHttp())))
            {
                plugins.LoadAll();
                plugins.Enable("hello");
                plugins.Enable("listenbrainz");
                plugins.Raise("track.change", new System.Text.Json.Nodes.JsonObject { ["name"] = "Harbour Lights - Night Drive", ["artist"] = "Harbour Lights", ["title"] = "Night Drive", ["duration"] = 221.0, ["live"] = false });
                var scrobble = new System.Text.Json.Nodes.JsonObject { ["name"] = "Harbour Lights - Night Drive", ["artist"] = "Harbour Lights", ["title"] = "Night Drive", ["duration"] = 221.0, ["live"] = false, ["played_secs"] = 111 };
                plugins.Raise("track.scrobble", scrobble);
                for (var i = 0; i < 100 && !plugins.RecentLog("listenbrainz").Any(l => l.Contains("scrobbled")); i++) Thread.Sleep(20);
                var pluginsVm = new PluginsViewModel(plugins);
                pluginsVm.Selected = pluginsVm.Plugins.First(p => p.Id == "listenbrainz");
                var dialog = new PluginsDialog(pluginsVm);
                dialog.Show(w);
                Settle(10);
                Shot(dialog, dir, "plugins");
                dialog.Close();
                Settle();
            }

            foreach (var name in new[] { "Catppuccin Latte", "Nord", "Dracula", "Gruvbox Light", "High Contrast Dark", "Solarized Light" })
            {
                vm.ThemeChoice = name;
                Run(w, 0.8);
                Shot(w, dir, "theme-" + name.ToLowerInvariant().Replace(' ', '-'));
            }
            vm.ThemeChoice = BuiltInThemes.System;
        }
        finally
        {
            w.Close();
            Directory.Delete(music, recursive: true);
        }
    }

    /// <summary>A downloads folder as the app leaves it: an album from the server and two web tracks, with its index.</summary>
    private static void WriteDownloads(string folder)
    {
        var tracks = new JsonArray();
        void Add(string file, string title, string artist, string? album, int? number, double seconds)
        {
            var path = Path.Combine(folder, file.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, [0]);
            var o = new JsonObject { ["key"] = "https://example/" + file, ["file"] = file, ["title"] = title, ["artist"] = artist, ["seconds"] = seconds };
            if (album is not null) o["album"] = album;
            if (number is not null) o["number"] = number;
            tracks.Add(o);
        }
        string[] songs = ["Night Drive", "Neon Rain", "Coastline", "Afterglow"];
        for (var i = 0; i < songs.Length; i++)
            Add($"Harbour Lights/Neon Coast/{i + 1:00} Harbour Lights - {songs[i]}.flac", songs[i], "Harbour Lights", "Neon Coast", i + 1, 200 + 17 * i);
        Add("Glass Coast/Glass Coast - Tidal.opus", "Tidal", "Glass Coast", null, null, 245);
        Add("Lo-Fi Lantern/Lo-Fi Lantern - Rainy Window.m4a", "Rainy Window", "Lo-Fi Lantern", null, null, 3600);
        File.WriteAllText(Path.Combine(folder, Downloader.IndexName), new JsonObject { ["tracks"] = tracks }.ToJsonString());
    }

    // ---- Driving the window ------------------------------------------------------------------

    private static void Open(LibraryViewModel lib, string name)
    {
        var open = lib.OpenSelectedCommand.ExecuteAsync(lib.Items.First(i => i.Name == name));
        Until(() => open.IsCompleted && !lib.IsLoading);
    }

    private static void Settle(int times = 30)
    {
        for (var i = 0; i < times; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
    }

    private static void Until(Func<bool> done, double seconds = 20)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!done() && DateTime.UtcNow < until) Settle(1);
        Assert.True(done());
    }

    /// <summary>Lets the window run its frame clock (the visualizer and the time) for a while.</summary>
    private static void Run(MainWindow w, double seconds)
    {
        var frame = typeof(MainWindow).GetMethod("OnFrame", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            frame.Invoke(w, null);
            Settle(1);
            Thread.Sleep(10);
        }
    }

    private static void Shot(TopLevel w, string dir, string name)
    {
        Settle();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Settle(5);
        var frame = w.CaptureRenderedFrame();
        Assert.NotNull(frame);
        frame.Save(Path.Combine(dir, name + ".png"), new global::Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }

    // ---- The made-up music -------------------------------------------------------------------

    /// <summary>Sixteen seconds of stereo synth pop as a WAV: pad chords, bass, kick, snare and hats; each song in its own key.</summary>
    private static string WriteSong(string dir, string name, int seed)
    {
        const int Rate = 44100;
        const double Bpm = 112;
        var samples = new short[Rate * 16 * 2]; // stereo
        var random = new Random(seed);
        var root = 45 + seed % 5; // MIDI note
        int[][] chords = [[0, 4, 7, 11], [-3, 0, 4, 7], [5, 9, 12, 16], [7, 11, 14, 17]];
        static double Hz(double note) => 440 * Math.Pow(2, (note - 69) / 12);
        var beat = 60 / Bpm;
        for (var i = 0; i < samples.Length / 2; i++)
        {
            var t = (double)i / Rate;
            var chord = chords[(int)(t / (beat * 4)) % chords.Length];
            double s = 0;
            foreach (var n in chord)
                for (var h = 1; h <= 6; h++) s += Math.Sin(2 * Math.PI * Hz(root + 12 + n) * h * t) / h * 0.045;
            s += Math.Sin(2 * Math.PI * Hz(root - 12 + chord[0]) * t) * 0.22 * (1 - (t % (beat / 2)) / (beat / 2) * 0.6);
            var inBeat = t % beat;
            s += Math.Sin(2 * Math.PI * (50 + 120 * Math.Exp(-inBeat * 30)) * inBeat) * Math.Exp(-inBeat * 9) * 0.6;
            var inBar = t % (beat * 2);
            if (inBar > beat) s += (random.NextDouble() * 2 - 1) * Math.Exp(-(inBar - beat) * 18) * 0.3;
            var inEighth = t % (beat / 2);
            var hat = (random.NextDouble() * 2 - 1) * Math.Exp(-inEighth * 60) * 0.12; // hats a little to the right
            samples[2 * i] = (short)(Math.Clamp(s + hat * 0.6, -1, 1) * 30000);
            samples[2 * i + 1] = (short)(Math.Clamp(s + hat * 1.4, -1, 1) * 30000);
        }

        var path = Path.Combine(dir, name + ".wav");
        using var f = new BinaryWriter(File.Create(path));
        f.Write("RIFF"u8); f.Write(36 + samples.Length * 2); f.Write("WAVE"u8);
        f.Write("fmt "u8); f.Write(16); f.Write((short)1); f.Write((short)2); f.Write(Rate); f.Write(Rate * 4); f.Write((short)4); f.Write((short)16);
        f.Write("data"u8); f.Write(samples.Length * 2);
        foreach (var x in samples) f.Write(x);
        return path;
    }

    /// <summary>
    /// Plays nothing aloud: decodes the file it's given for the visualizer, and keeps a clock that
    /// starts at <see cref="StartAt"/> and claims each song's album length.
    /// </summary>
    private sealed class ShotPlayer(IReadOnlyDictionary<string, TimeSpan> lengths) : IPlayer
    {
        private readonly System.Diagnostics.Stopwatch _clock = new();
        private IAudioDecoder? _decoder;

        public TimeSpan StartAt { get; set; }
        public bool IsAvailable => true;
        public bool CanChooseOutput => true; // so the pictures show the Output button, on Default
        public string? Problem => null;
        public PlaybackState State { get; private set; } = PlaybackState.Stopped;
        public string? CurrentPath { get; private set; }
        public TimeSpan Position => StartAt + _clock.Elapsed * Speed;
        public TimeSpan? Duration => CurrentPath is { } p && lengths.TryGetValue(Path.GetFileNameWithoutExtension(p), out var d) ? d : null;
        public int SampleRate => _decoder?.SampleRate ?? 0;
        public int Channels => _decoder?.Channels ?? 0;
        public float Volume { get; set; } = 1;
        public bool Mono { get; set; }
        public double Speed { get; set; } = 1;
        public Equalizer Equalizer { get; } = new();
        public bool IsLive => false;
        public bool IsBuffering => false;
        public string? StreamTitle => null;
        public string? StationName => null;
        public int? BitRateKbps => null;
        public string? LastError => null;

        public void Play(string path) => Play(AudioDecoders.Open(path), path);

        public void Play(IAudioDecoder decoder, string path)
        {
            _decoder?.Dispose();
            _decoder = decoder;
            CurrentPath = path;
            State = PlaybackState.Playing;
            _clock.Restart();
        }

        public void Pause() { State = PlaybackState.Paused; _clock.Stop(); }
        public void Resume() { State = PlaybackState.Playing; _clock.Start(); }
        public void Stop() { State = PlaybackState.Stopped; _clock.Reset(); }
        public void Seek(TimeSpan position) { StartAt = position; _clock.Restart(); }

        /// <summary>The song's audio around the clock (looping its sixteen seconds), mono, as the real player's tap gives.</summary>
        public int ReadVisualizerSamples(Span<float> destination)
        {
            if (_decoder is not { TotalFrames: { } total } d || State != PlaybackState.Playing) { destination.Clear(); return 0; }
            var start = (long)(Position.TotalSeconds * d.SampleRate) % (total - destination.Length);
            d.Seek(start);
            var frames = new float[destination.Length * d.Channels];
            var got = d.Read(frames) / d.Channels;
            for (var i = 0; i < got; i++)
            {
                float sum = 0;
                for (var c = 0; c < d.Channels; c++) sum += frames[i * d.Channels + c];
                destination[i] = sum / d.Channels;
            }
            return got;
        }

        public int ReadVisualizerSamples(Span<float> left, Span<float> right)
        {
            if (_decoder is not { TotalFrames: { } total } d || State != PlaybackState.Playing) { left.Clear(); right.Clear(); return 0; }
            d.Seek((long)(Position.TotalSeconds * d.SampleRate) % (total - left.Length));
            var frames = new float[left.Length * d.Channels];
            var got = d.Read(frames) / d.Channels;
            for (var i = 0; i < got; i++) (left[i], right[i]) = (frames[i * d.Channels], frames[i * d.Channels + d.Channels - 1]);
            return got;
        }

#pragma warning disable CS0067 // nothing ends or changes title in a picture
        public event Action? TrackEnded;
        public event Action<string>? StreamTitleChanged;
#pragma warning restore CS0067
        public void Dispose() => _decoder?.Dispose();
    }

    /// <summary>cliamp's station list and the Meditative station's songs, from saved copies.</summary>
    private sealed class Cliamp : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var file = request.RequestUri!.AbsolutePath switch
            {
                "/stations" => "stations.json",
                "/meditative/tracks" => "meditative-tracks.json",
                _ => null,
            };
            return Task.FromResult(file is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(File.ReadAllText(Path.Combine(Fixtures, file))) });
        }
    }
}
