# AGENTS.md

Notes for anyone, human or AI agent, changing this code. `README.md` covers features and keys.

## What this is

A Winamp-style desktop music player inspired by cliamp (Go, terminal), in C# on .NET 10 and
Avalonia 12, for Windows, macOS and Linux on x64 and ARM64. It ships as one self-contained
executable per platform.

## Commands

```bash
dotnet build AVAOmarchyAMP.slnx -warnaserror
dotnet test AVAOmarchyAMP.slnx                       # headless; no audio device needed
native/ffmpeg/build.sh system                        # the built-in FFmpeg against the system's (or a rid, with Zig)
dotnet run --project src/OmarchyAmp.Avalonia -- <files or folders>
ALSOFT_DRIVERS=null dotnet run --project src/OmarchyAmp.Avalonia -- ...   # run silently (OpenAL's null backend)
```

## Layout

- `src/OmarchyAmp.Core`: no UI, no audio device. `Playlist` (shuffle and repeat), `Fft`,
  `SpectrumAnalyzer` (log bands, bar and peak motion), `Visuals` (the visualizers other
  than bars and scope, drawing on an `ICanvas` in theme `Ink`s so they're testable: Mirror, Columns,
  Flame, Matrix, Retro, Pulse, Heartbeat, Fireworks, and Nightrider on `Nightrider`'s grid, after
  HANCORE's cliamp plugin, MIT, credited in the notices; `BeatDetector` for the beat-driven ones; `MoreVisuals.cs` has 1.2's twelve on `SceneVisual`, which skips tiny sizes and has `Path` for lines that leave the frame, and `VisualFrame.Left`/`Right` are each speaker's RMS, for `MetersVisual`), `Equalizer` (10 peaking biquads,
  preamp, soft clip, and the response maths for the curve), `EqualizerPreset`, `TimeStretcher` (WSOLA speed change with pitch kept), `AppSettings` (JSON),
  `RadioStation` (cliamp's stations and the Omarchy anthem), `RadioDirectory` (cliamp's live list,
  each station's `/tracks` song list as `StationTrack`s, and Radio Browser search), the music servers
  behind `IMusicLibrary` (`MediaServer` is the saved sign-in; `MusicLibrary` signs in and opens
  `SubsonicLibrary` for Navidrome, `JellyfinLibrary` and `PlexLibrary`, all browsing
  Artists/Albums/Playlists into `LibraryFolder`s and `StationTrack`s), `YtDlp` (runs yt-dlp: flat
  searches and page listings into the same `LibraryListing`, and `ResolveAsync` for a page's audio
  address and headers, and `DownloadAsync`), `Downloader` (`Downloads.cs`: saves playlist tracks
  into the downloads folder, two at a time, server files as they are and pages through yt-dlp then
  ffmpeg tagging; its index `.avaomarchyamp-downloads.json` maps `Downloader.Key(url)` to the file,
  and `LocalCopy` is how `MainViewModel.Open` plays the saved file instead) and `DownloadsLibrary`
  (the folder as an `IMusicLibrary`, the Library tab's always-first "Downloads" entry, kind
  `MediaServerKind.Downloads`, never saved), `Programs` (finds ffmpeg, ffprobe and yt-dlp), the control CLI's `Remote` (`RemoteRequest` and
  `RemoteResponse` as one line of JSON each, `RemoteControl` client and socket path, `RemoteServer`,
  `RemoteArgs` for on/off, volumes, times and speeds, `RemoteStatus` text) and `RemoteCli` (argv to
  a request, printing, exit codes), `Plugins/` (`PluginManifest` reads and checks `plugin.json` and
  fingerprints the files, `PluginHost` finds, approves, starts and stops plugins and answers their
  named host calls with JSON, `PluginRuntime` is what a runtime implements, `LuaPlugin` runs one
  in MoonSharp with the `amp` prelude, `WasmPlugin` runs a cliamp ABI 1 module in WACS with its own
  deny-by-default WASI preview 1, and `CliampAbi` translates cliamp's host calls and events to and
  from the host's), `PlaylistFiles` (M3U/PLS), `ThemePalette` (reads Omarchy's
  `colors.toml`), `TimeText`.
- `native/ffmpeg`: the built-in FFmpeg's shim and build script (see the rule below).
- `src/OmarchyAmp.Audio`: `IPlayer` and `OpenAlPlayer` (OpenAL Soft streaming), `NullPlayer` (no
  device), and the decoders behind `IAudioDecoder`: WAV, MP3 (NLayer), Vorbis (NVorbis), and
  everything else through the built-in FFmpeg (`LibAvDecoder`), else `FfmpegDecoder`. Streams go through
  `HttpSource`, which resolves M3U/PLS, then `IcyStream` (strips ICY metadata) and `Mp3StreamDecoder`
  (its own MP3 frame parser feeding NLayer's `MpegFrameDecoder`, since `MpegFile` needs to seek), or the
  built-in FFmpeg for other codecs (`HlsStream` for `.m3u8`). A file on
  a server (Content-Length, `Accept-Ranges: bytes`, no ICY) instead goes through `HttpRangeStream`
  (256 KB range requests, up to 16 MB cached) into the normal seekable file decoders. A page on a
  site yt-dlp is for (`YtDlp.Handles`), or any address that turns out to be HTML, goes through
  `WebSource`: yt-dlp resolves it, then the built-in FFmpeg plays the address, fetched with its headers
  (`HttpRangeStream` for a file, so it seeks). Everything
  from the network is wrapped in `BufferedDecoder`, whose `IsLive` says station (no seek, 1×) or
  file (seeks via its worker thread). `SampleTap` keeps recent audio with frame numbers for
  the visualizer.
- `src/OmarchyAmp.Avalonia`: the app (assembly `AVAOmarchyAMP`). `MainViewModel`
  (CommunityToolkit.Mvvm), `MainWindow` (keys, drag and drop, pickers, the 60 fps frame timer),
  `SpectrumView` (draws bars and scope itself, and the rest through an `ICanvas` adapter, clipped
  to the strip; `VisualizerMode`'s order is the V cycle, so add a new one before `Off`, give it a
  `Describe` line, a `Visualizer.Create` case, and its name in the gallery lists in `build.sh`),
  `VisualizerWindow` (a visualizer popped out; `MainWindow` keeps the list, feeds them its frames and closes them,
  and `ShutdownMode` is `OnMainWindowClose`; no owner window, or Hyprland floats them; `SpectrumView.ScaleFor` magnifies the drawings in large windows),
  `EqualizerViewModel` and `EqCurveView` (the EQ panel), `RadioViewModel` (the Radio tab), `LibraryViewModel` and `ServerDialog` (the Library tab and its sign-in), `WebViewModel` (the Web tab, reusing `LibraryItem` rows), `Services/RemoteCommands` (carries out the CLI's commands on the view model, on the UI
  thread; `plugins` off it), `Services/PluginBridge` (the player side of plugins' host calls, and the
  view model's changes as plugin events), `PluginsViewModel` and `PluginsDialog` (the Plugins button), `Program` (a command line that is a command goes to `RemoteCli`; files while a player
  runs are handed to it), `ThemeDialog` (the Theme button's picker: cards per theme, live preview, Cancel restores),
  `ThemeService` (the chosen theme to `Amp*` brushes: System = Omarchy's colors.toml, or
  `BuiltInThemes` Dark/Light from the OS setting; else a `BuiltInThemes` palette, shared with AVAERD).
- `tests/OmarchyAmp.Tests`: xunit v3. `ManualShots` draws the window headless (Skia) for the
  guide's and README's pictures, only when `MANUAL_SHOTS` is set; it uses a stand-in `IPlayer`,
  made-up WAVs, and saved cliamp data and Omarchy's stock Tokyo Night theme from `Fixtures/`.
  `FakeMusicServers` are in-memory Navidrome, Jellyfin and Plex APIs, used by `MediaServerTests`
  and the Library pictures. `FakeYtDlp` answers yt-dlp's `-J` calls with made-up JSON in its real
  shape, for `YtDlpTests` and the Web pictures.
- `plugins/`: example plugins (hello, sleep-timer, listenbrainz, webhook, and wasm-hello in
  hand-written WebAssembly text) and `plugins/README.md`, the plugin author's reference.
  `PluginTests` and `WasmPluginTests` run each example, so keep them and the reference in step
  with the `amp` prelude and `CliampAbi`. `WasmPluginTests` builds its guest from WAT (WACS writes
  the binary) and appends the `cliamp` custom section.
- `docs/manual`: the user guide. `build.sh` takes the pictures, then `build.js` (docx) writes the
  Word file and LibreOffice the PDF. When a feature changes, update `build.js` and rebuild.

## Rules that keep it working

- **The output can go at any moment** (unplugged, Bluetooth off, sleep, a driver restart; common on Windows).
  OpenAL then stops the source and calls every queued buffer played at once, for good, and refilling it races silently
  through the track. So `PumpOnce` asks `LostOutput` (`ALC_CONNECTED`) before recycling buffers: it leaves the
  queue alone, reopens the picked output or else the default, trying once a second, and plays on from the buffer that
  was cut off. To see it on Linux, play to a private PipeWire (its own `XDG_RUNTIME_DIR`, a null sink,
  `ALSOFT_DRIVERS=pulse`) and kill that server.
- **Audio threading.** `OpenAlPlayer` serialises every AL call under one lock. A background pump
  thread refills buffers every 10 ms. `TrackEnded` fires on that thread, so the view model
  marshals it to the UI thread.
- **Visualizer sync.** The visualizer reads `SampleTap` at the *playing* frame (frames played plus
  the source's `SampleOffset`), not at the newest decoded frame, which runs about 230 ms ahead.
  Keep that relationship if you change buffer sizes.
- **Streams never block the audio lock.** `BufferedDecoder` decodes on its own thread into up to
  8 s of audio. Its `Read` returns 0 while (re)buffering, and only `EndOfStream` means it's over, so
  `OpenAlPlayer.Fill` leaves a buffer free and retries instead of ending the track. The source
  (re)starts only with a full queue (`StartIfReady`). A live stream (no Content-Length) that ends
  sets `Error`, so the view model reconnects it (3 tries, backing off). Silence counts as an end:
  `BufferedDecoder` ends a live stream that has buffered nothing for 20 s (its `Read`, since the worker
  may be stuck in a read), `HttpSource` gives a station 15 s for its first audio (MP3 or built-in FFmpeg), and ffmpeg gets
  `-rw_timeout`. When ffmpeg gives up, its last error line (`FfmpegDecoder.LastMessage`) goes in the
  error. The same engine is in AVAAudioAtlas: change both.
- **Opening is async.** `MainViewModel.Open` opens the decoder on a worker thread (a station can
  take seconds) and hands it to `IPlayer.Play(decoder, path)` on the UI thread. `_generation`
  discards a connect that finished after the user picked something else. Keep that check.
- **Signal chain** in `OpenAlPlayer.Fill`: decode, then fold to at most stereo, then
  `TimeStretcher` (bypassed at 1×), then `Equalizer.Process`, then mono fold, then `SampleTap` (so
  the visualizer shows what's heard), then 16-bit into OpenAL. Volume is the source's gain, after
  all of that. At a speed other than 1×, Fill reads speed × a chunk so buffers (and latency) stay
  about the same length.
- **Two clocks.** With speed ≠ 1, source frames (the track's time) and output frames (what's
  heard) differ. Each queued buffer's `BufferSpan` records both. `PlayingFrame` (position) maps the
  source's `SampleOffset` back to source time, and `PlayingOutFrame` (visualizer) uses output time.
  `SampleTap` counts output frames. Live streams are forced to 1×.
- **Equalizer threading.** The UI calls `Equalizer.Set` with an immutable `EqualizerSettings`. The
  audio thread notices the new reference at its next block and rebuilds its coefficients. Never
  mutate a settings object after passing it in. `Configure` runs per track and `Reset` runs on seek.
- **Music servers stream original files.** A server track's `Url` carries its own credentials
  (Subsonic `u/t/s` with `format=raw`, Jellyfin `static=true&api_key`, Plex `X-Plex-Token`), so
  `HttpSource` opens it as a ranged, seekable file with no headers. Never save a password:
  Subsonic keeps md5(password + salt), Jellyfin its access token. Parse server JSON with
  `JsonNode` (no reflection serializers), and let lists be missing or a bare object (`Items`).
  Lists played from the Radio, Library or Web tab share `MainViewModel.PlayFromList`.
- **yt-dlp addresses expire.** Lists and playlists keep the page URL (`webpage_url`); the audio
  address is resolved only when a track is opened (`-f bestaudio/best --no-playlist`), and a
  reconnect resolves it again. Listings use `--flat-playlist` so a search is one quick call. Pass
  yt-dlp's `http_headers` on with every request (`HttpRangeStream` for the built-in FFmpeg; ffmpeg's
  `-headers` and `-request_size`, 1 MB when it has it, for the fallback): YouTube slows a single
  open-ended request to playing speed, which ranged requests avoid. A YouTube uploader is a channel, so
  it goes in `StationTrack.Album` (the details line), not `Artist`.
- **Errors go through `Problem`** (Core): `Problem.From(title, ex)` finds the cause in the inner exceptions (.NET's SSL message only says
  "see inner exception"), `ReasonFor` is the one-liner for status lines. View models raise `ProblemRaised`, and `MainWindow.ShowProblem`
  shows one `ProblemDialog` at a time (its picture is `ProblemArt`; `AmpAlarm` is the theme's red).
- **No SSL is the user's choice.** `RadioViewModel.WithoutSsl` must never make an https request or turn itself on; never skip certificate checks instead.
- **Downloads can go to a folder of their own.** `Downloader.Add(request, folder)` ("Download to…") sets `DownloadJob.Folder`,
  which is null for the downloads folder; that folder gets its own index, and `LocalCopy(url)` (what plays) never looks in it.
- **Downloads never store secrets.** `Downloader.Key` drops sign-in and format parameters
  (`u t s p v c f`, `api_key`, `X-Plex-Token`...) from server addresses, so a new token still finds
  the saved file and no token reaches the folder; a yt-dlp page keeps its whole address (YouTube's
  `v` is the video). Index paths must stay inside the folder. Live streams (ICY headers, playlist
  types, over 2 GB) are refused. Files are named only through `Downloader.RelativePath`/`Safe`.
- **The control CLI is the same executable.** `RemoteCli.IsCommand` decides from the first word,
  so a new command must be added to `RemoteCli.Commands`, `RemoteCommands` and the help text. The
  player checks arguments (one place for the rules); the client only makes paths absolute, since
  the player's working folder differs. Every answer carries the state. Keep the JSON readable
  (`RemoteJson.Options`): people use the socket by hand. On Windows, `Program` attaches to the
  parent console because the app is a GUI program.
- **Plugins never block the UI thread, and the UI thread never waits on a plugin.** Each plugin
  runs on its own thread with a bounded queue; events are dropped when it falls 256 behind. A
  plugin's player calls go through `PluginBridge`, which marshals to the UI thread and waits at
  most 10 s, so `PluginHost.LoadAll`, `Enable`, `Disable` and `SetConfig` (which run plugin code as
  it starts) must be called off the UI thread (`Task.Run`), as `App`, `PluginsViewModel` and the
  `plugins` CLI command do. Time a handler spends in host calls doesn't count towards its limit
  (5 s per handler or timer, 30 s per command); going over stops the plugin until a reload.
- **Plugin security.** The Lua sandbox is `Preset_SoftSandbox` without `LoadMethods`: no `io`,
  `os.execute`, `load`, `require` or `dofile`. Everything else goes through named host calls in
  `PluginHost.Call`; check the permission (`Need`) in any new call that acts on the player, the
  network or the desktop. Approval stores the SHA-256 fingerprint of `plugin.json` and every `.lua`,
  `.wasm` and `.wat` file (or of the lone `.wasm`); any change sets `NeedsApproval`. A host call must turn every failure into a Lua error (a
  command must always complete its task), or a CLI caller waits forever. Parse JSON numbers from
  the text (`PluginHost.AsDouble`): a node backed by a `long` throws on `GetValue<double>`.
- **Runtimes** implement `PluginRuntime` and are chosen by the manifest's `runtime` (a folder) or
  by being a `.wasm` file; the host calls and events stay the same underneath.
- **Wasm plugins speak cliamp's ABI 1 exactly**, so cliamp's plugins run unchanged: keep message
  shapes (volume in dB, relative seek, `Off/All/One`, int durations) in `CliampAbi`, not in the host.
  WACS can't be interrupted, so the time limit is gas (`WasmPlugin.HandlerGas`, `CommandGas`,
  `StartGas`; per call, and gas exhaustion arrives wrapped in `TargetInvocationException`). A trap
  drops the instance and the next call makes a fresh one. Refuse imports other than `cliamp.*` and
  WASI preview 1 functions, start sections, and memory over 1024 pages (the max is clamped). WASI
  stays deny by default: no preopens, no args or environment, no sockets. cliamp permissions this
  player lacks are allowed in the manifest but listed as `NotOffered`, and their calls fail.
- **Short windows scroll.** Hyprland tiles windows small. `MainWindow.FitLayout` keeps the layout
  grid at least tall enough for the player, the EQ, the playlist (160 px) or radio, library and web tabs (300 px) and
  the bottom bar, and lets
  the `ScrollViewer` handle the rest.
- **Settings** (including `AppSettings.Plugins`, which the host keeps and the view model saves) are saved one second after a change and again on `desktop.Exit` (not
  `ShutdownRequested`, which closing the window doesn't raise).
- **Single-key shortcuts are ignored while a text box has focus**, so typing a station name
  doesn't toggle shuffle. Ctrl shortcuts still work.
- **Decoders yield float samples in whole frames.** The player folds more than two channels into
  stereo. The built-in FFmpeg and `ffmpeg` always yield 44.1 kHz stereo float. Seeking restarts `ffmpeg`.
- **The built-in FFmpeg** (`LibAv`, `LibAvDecoder`, `HlsStream`) decodes everything but MP3, Ogg Vorbis and
  WAV, in-process, so nothing needs installing. `native/ffmpeg/build.sh` cross-compiles (Zig) a minimal,
  audio-only, LGPL FFmpeg plus `avashim.c` into one library per platform, exporting only `ava_*` with plain C
  types (C# never touches FFmpeg's structs); CI's `native` job builds it, cached on `native/ffmpeg/**`, and the
  rest download it into `src/OmarchyAmp.Audio/native/<rid>/` (git-ignored). `Directory.Build.targets` adds it to
  the programs (app and tests), not the Audio library, which the SDK builds without the RuntimeIdentifier;
  `check_single_file.py` checks that each packed library's machine matches the program's, and `--version` says
  `Built-in FFmpeg 9.x`. Locally: `native/ffmpeg/build.sh system` (or a rid, with Zig). The app does all
  networking: FFmpeg gets bytes through a read callback (and seek, for files), so there's no TLS in it, ICY
  titles work for AAC, and HLS is `HlsStream` in C#. Callbacks catch everything; `LibAvDecoder.Dispose` closes
  the stream first and frees FFmpeg only once a read has come back. Keep the GPL and non-free parts out of
  `build.sh` (no `--enable-gpl`/`--enable-nonfree`), add a codec there with a fixture in
  `tests/OmarchyAmp.Tests/Fixtures/audio`, and change the shim's `AVA_ABI` with any signature. An installed
  `ffmpeg` (`FfmpegDecoder`) is the fallback when the library is missing, or when it turns a file down
  (`AudioDecoders.OpenWithFfmpeg`); downloads still use it for tagging. The same engine is in AVAAudioAtlas,
  where the shim and build script came from: change both.
- **NVorbis can't seek some files** ("GranulePos mismatch"). `VorbisDecoder.Seek` falls back to
  reopening and decoding forward. Seek failures must never stop playback.
- **Colours** come only from the `Amp*` dynamic resources (and `SystemAccentColor`), which
  `ThemeService` rewrites when the theme changes. `ThemeChoiceTests` checks every built-in theme's contrast. Don't hard-code colours in XAML.
- **Windows x64/x86 OpenAL.** `Directory.Build.targets` swaps in the MinGW OpenAL Soft builds from
  `src/OmarchyAmp.Audio/native` so the Visual C++ runtime isn't needed. See its README.
- **One self-extracting file.** Publish with both `IncludeNativeLibrariesForSelfExtract` and
  `IncludeAllContentForSelfExtract`: the second makes `AppContext.BaseDirectory` the folder it unpacks to,
  which is where Silk.NET looks for OpenAL; without it the player is silent on Windows. CI checks with
  `tools/check_single_file.py`.
- **Release notes.** A tagged release's notes start with `packaging/release-install.md` (how to install on each
  system, the macOS Open Anyway step included), then GitHub's generated changelog. Keep it in step with the README's
  download section; the rolling `latest` pre-release carries a one-paragraph version in `build.yml`.
- Package versions are central (`Directory.Packages.props`).
- **The icon** is drawn in `src/OmarchyAmp.Avalonia/Assets/AppIcon.svg` (and `AppIcon-small.svg`, on a
  pixel grid for 16 to 24 px). `Assets/make-icons.sh` renders them into `AppIcon.ico` (the .exe's
  `ApplicationIcon`, and every window's `Icon`), `AppIcon.png` and `AppIcon.icns`; commit what it writes.
  A new window needs `Icon="/Assets/AppIcon.ico"`. On macOS the build (`build.yml`, on a `macos-15` runner; the rest
  on Linux) puts the program in `AVAOmarchyAMP.app` with `AppIcon.icns` and `packaging/macos/Info.plist`, then
  `codesign --force --sign -` seals the whole bundle ad hoc and `codesign --verify --deep --strict` checks it; the
  arm64 build must start there (`--version`). There's no developer ID or notarization, so a downloaded copy is
  quarantined: macOS won't open it the first time and users click **Open Anyway** in System Settings › Privacy &
  Security. That button needs the sealed signature: an unsealed bundle is called "damaged" instead, and the
  fallback is `xattr -dr com.apple.quarantine AVAOmarchyAMP.app` (README, the guide's chapter 3, the release notes). Keep those instructions until it is notarized. On Linux, `install-desktop` (`DesktopEntry`, run by `Program` itself, not
  sent to a player) writes `~/.local/share/applications/avaomarchyamp.desktop` and the PNG; its
  `StartupWMClass` is the window's X11 class, the assembly name `AVAOmarchyAMP`.
