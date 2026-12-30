# AVAOmarchyAMP

A retro, Winamp-style music player for the desktop, in C# on .NET 10 and Avalonia 12. It's inspired
by [cliamp](https://github.com/bjarneo/cliamp), Bjarne Øverli's terminal music player, and brings
the same idea to a native window on Windows, macOS and Linux, on both x64 and ARM64. On an
[Omarchy](https://omarchy.org) desktop it wears your current theme and follows it when you switch.

![AVAOmarchyAMP playing, in Omarchy's Tokyo Night theme](docs/manual/images/player.png)

📖 **User guide:** [PDF](docs/manual/AVAOmarchyAMP-User-Guide.pdf) · [Word](docs/manual/AVAOmarchyAMP-User-Guide.docx): every feature, step by step, with pictures.

## Get it

The [latest build](https://github.com/Harlock123/AVAOmarchyAMP/releases/tag/latest) has one download
per system, with everything inside (no .NET to install):

- **Windows:** unzip and run `AVAOmarchyAMP.exe`.
- **macOS:** untar and open `AVAOmarchyAMP.app` (drag it to Applications if you like). It isn't signed
  with an Apple developer ID, so the first time macOS won't open it ("Apple could not verify
  AVAOmarchyAMP is free of malware"): choose **Done**, then open **System Settings › Privacy & Security**,
  scroll down to the note about AVAOmarchyAMP and click **Open Anyway** (and **Open Anyway** again, with your
  password). After that it opens like any other app. If macOS says instead that it "is damaged and can't
  be opened", it isn't: clear the download mark once in Terminal, in the folder the app is in, then open it:

  ```bash
  xattr -dr com.apple.quarantine AVAOmarchyAMP.app
  ```
- **Linux:** untar and run `./AVAOmarchyAMP`. To put it in the app launcher (Omarchy's included) with
  its icon, run `./AVAOmarchyAMP install-desktop` once; again if you move it, and `uninstall-desktop`
  takes it out.

## What it does (so far)

- **Local playback**: MP3, Ogg Vorbis and WAV are decoded in managed code; FLAC, M4A/AAC/ALAC,
  Opus, WMA and AIFF by the FFmpeg built into the program, so nothing needs installing. A file in a
  rarer codec it leaves out still plays through an installed `ffmpeg`.
- **Visualizers**: a 32-band spectrum analyzer with LED segments and falling peak caps, an
  oscilloscope, nine more in the spirit of cliamp's (Mirror, Columns, Flame, Matrix, Retro
  (synthwave), Pulse, Heartbeat, Fireworks and Nightrider, K.I.T.T.'s scanner), and twelve that shine
  in a large window: Starfield, Spectrogram, Terrain, Tunnel, stereo VU Meters, Kaleidoscope, Plasma,
  Lava, Skyline, Particles, Rain and Invaders. They're kept in
  sync with what you hear, not with what was decoded. Click it (or press **V**) for the next one,
  or right-click to choose. Press **P** to pop it out into a window of its own, as many as eight at
  once, each showing a different one; they close with the player.
- **Equalizer**: 10 bands at Winamp's centres (60 Hz to 16 kHz, ±12 dB), a preamp, 15 presets
  (Rock, Pop, Jazz, Classical, Bass Boost and more) and a live response curve. Edits take effect
  within about a quarter of a second, and a soft clipper keeps big boosts from cracking. Press
  **E** (or the EQ button) to show it, **Shift+E** for the next preset, and double-click a slider
  to zero it.
- **Speed and mono**: play anything at 0.25× to 2× with its pitch kept (good for podcasts and
  audiobooks, or slowing a solo down to learn it), and fold stereo to mono for one earbud or a
  single speaker. The **−** / **+** buttons step through common speeds, the mouse wheel over the
  readout fine-tunes by 0.05, and clicking the readout goes back to 1×. Live radio always plays at
  1×, since a stream can't be played faster than it arrives.
- **Output device** (Linux and Windows): the **Output** button (bottom right, beside **Plugins**)
  lists the speakers, headphones, HDMI and USB outputs plugged in now, and moves the sound to the
  one you pick without stopping it. **Default** is the computer's own choice.
  On Linux it follows when you change that; on Windows it may stay on the old output until you pick the
  new one here or restart the player.
  If the output you picked isn't plugged in when the player starts, it plays through the default
  and goes back to yours next time it's there. On macOS the button is hidden: choose the output in
  System Settings → Sound.
- **Internet radio**: the Radio tab lists cliamp's stations (Lofi, Synthwave, Omarchy, Chiptunes,
  Amiga, the NCS channels and more, refreshed live from radio.cliamp.stream), the Omarchy anthem
  that Omarchy's cliamp config plays on first launch, and your own stations. Type to filter, or
  press **Search online** to find any of the tens of thousands of stations on
  [Radio Browser](https://www.radio-browser.info). Double-click to tune in. cliamp's stations also
  list their songs: press **Tracks ›** (or → on a station) to browse a station's tracks with
  artist, album and play counts, filter them, and double-click one to play it. The station's next
  tracks follow, as on an album, honouring Shuffle and Repeat. You can also add one track or the
  whole list to your playlist. The station's "now
  playing" title shows next to its name. A dropped stream reconnects by itself, up to three times,
  and so does one that goes quiet (no sound for 20 seconds). On a network that doesn't allow secure
  connections, **No SSL** searches over plain HTTP and lists only stations that need no SSL.
- **Errors that explain themselves**: when a search, a server or a track fails, a dialog says why in
  plain words, with the technical details to copy for whoever looks after the network.
- **Your music server**: the Library tab browses a **Navidrome** (or any Subsonic server: Gonic,
  Airsonic, Ampache), **Jellyfin** (10.9+) or **Plex** server by Artists, Albums and Playlists.
  Sign in once with **+ Server** (user and password, or Plex's X-Plex-Token); only a token is
  saved, never the password. Double-click a track and the rest of the album or playlist follows,
  or add a track, a whole album or everything listed to the playlist. Tracks stream as the
  original files, so lengths, seeking and speed all work.
- **YouTube, SoundCloud, Bandcamp and more**: the Web tab searches YouTube or SoundCloud, or
  lists any link [yt-dlp](https://github.com/yt-dlp/yt-dlp) can read (a video, a playlist, a
  channel, a SoundCloud set, a Bandcamp album). Open a playlist, double-click a track and the rest
  follow, or add them to your playlist, where they stay as links. yt-dlp finds each track's audio
  when it plays, and the built-in FFmpeg plays it, seeking included (fetched in 256 KB ranges, so
  YouTube doesn't throttle it); live streams play live. Needs `yt-dlp` installed.
- **Downloads for offline**: select playlist tracks from a server, a station's songs or the Web
  tab and press **Download** (or right-click). In a station's song list, right-click the songs
  themselves; **Download to…** saves them to a folder you pick there and then. Server files are saved as they are; web tracks as
  yt-dlp's best audio, unconverted and tagged by `ffmpeg` if it's installed; all named `Artist/Album/01 Artist -
  Title`, in `~/Music/AVAOmarchyAMP` or a folder you choose. A downloaded track then always plays
  from its file, and the Library tab's **Downloads** browses them with no network at all.
- **Files on the web**: a track or file on a server (like cliamp's station tracks or the Omarchy
  anthem) plays as a file, with its length, a working seek bar and speed control. It's fetched in
  pieces as it plays, so it starts at once and never downloads more than it needs.
- **HTTP streams**: paste any stream, `.m3u` or `.pls` URL into the Radio tab (**Ctrl+L**), pass
  it on the command line, or put it in a playlist file. MP3 streams (nearly every station) are
  decoded in managed code on every platform; AAC and HE-AAC (with their song titles), Ogg, Opus
  and HLS by the built-in FFmpeg.
- **Playlist**: add files, whole folders, M3U/PLS playlists or stream URLs (button, Ctrl+O, drag and
  drop, or the command line), shuffle, and repeat (off, all, one).
- **A control CLI**, as cliamp has: `AVAOmarchyAMP next`, `status`, `volume +5`, `seek 1:30`,
  `open song.flac` and more control the running player from a terminal, a script or a key
  binding. Files given while it runs go to that player instead of opening a second window.
- **Plugins in Lua and WebAssembly**, as cliamp has: scripts that react to tracks starting,
  scrobbles, stops and volume changes, with permissions you approve (control, http, notify), a
  sandbox, their own settings and commands. cliamp's own `.wasm` plugins (its ABI 1) run unchanged.
  Five examples come with it: a status message (in Lua and in WebAssembly), a sleep timer, a
  ListenBrainz scrobbler and a webhook.
- **Themes**: the **Theme** button (bottom right, beside **Plugins**) opens a picker showing every theme as a card in
  its own colours; click one to try it on the whole app, then OK to keep it or Cancel to go back.
  **T** steps to the next theme without the picker. **System**, the
  default, wears your Omarchy theme (`~/.local/state/omarchy/current/theme/colors.toml`) and follows
  it when you switch. Off Omarchy, System uses the built-in Dark or Light, matching the computer's
  light or dark setting (all that Windows and macOS expose). Otherwise pick one of the sixteen
  built-in themes AVAERD has: Dark, Nord, Dracula, Solarized, Monokai, Gruvbox, One Dark,
  Tokyo Night, Catppuccin, Sepia and the high-contrast ones. The choice is remembered.

## Keys

| Key | Action |
|---|---|
| Space | Play / pause |
| Z X C Shift+V B | Previous, play, pause, stop, next (Winamp's layout) |
| ← / → | Seek 5 s (Shift: 30 s) |
| + / − or Ctrl+↑ / Ctrl+↓ | Volume |
| S / R | Shuffle / cycle repeat |
| M | Mono on / off |
| [ / ] / \\ | Slower / faster / back to 1× |
| V | Next visualizer (right-click it to choose) |
| P / Shift+P | Pop the visualizer out into its own window / close all of those |
| V, F or double-click, Esc in a visualizer window | Next visualizer, full screen, leave full screen or close it |
| Ctrl+Q | Quit, closing every visualizer window too |
| T | Next theme |
| E / Shift+E | Show or hide the equalizer / next EQ preset |
| Enter, double-click | Play the selected track |
| Delete | Remove the selected track |
| Ctrl+O | Add files |
| Ctrl+L | Open a stream URL (Radio tab) |
| Z / B on the radio | Previous / next station |
| Enter or → / Backspace or ← in the library | Open an artist, album or playlist / up a level |
| F5 in the library | Ask the server again |
| Enter in the Web tab's box | Search, or list the pasted link |
| Enter or → / Backspace or ← in the Web tab | Open a playlist or play a track / back to the previous list |

Click the clock to switch between elapsed and remaining time.

Volume, mono, speed, the output device, the visualizer mode, the equalizer, the open tab, the theme, your stations, your music servers, the downloads folder, the Web tab's site and which plugins are on are remembered in
`~/.config/AVAOmarchyAMP/settings.json` (`%APPDATA%\AVAOmarchyAMP` on Windows).

## Control it from a terminal

The same program controls a running player:

```bash
AVAOmarchyAMP status                 # ▶ Playing  1:32 / 3:41  Harbour Lights - Night Drive …
AVAOmarchyAMP toggle                 # play or pause; also play [N], pause, stop, next, prev
AVAOmarchyAMP volume 70              # or +5 / -5
AVAOmarchyAMP seek 1:30              # or +10 / -10 seconds
AVAOmarchyAMP speed 1.25             # shuffle, repeat and mono take on/off/toggle (repeat: off/all/one/cycle)
AVAOmarchyAMP eq Rock                # eq list, eq off; theme Nord, theme list; vis scope
AVAOmarchyAMP vis popout retro       # a visualizer in its own window; vis close closes them all
AVAOmarchyAMP quit                  # close the player and every visualizer window
AVAOmarchyAMP open ~/Music/Album     # add and play now; queue adds; clear empties; playlist lists
AVAOmarchyAMP download 3 4           # save playlist tracks for offline; download all; download folder PATH
AVAOmarchyAMP status --json          # any command's answer as JSON
```

On macOS the program is inside the app: `AVAOmarchyAMP.app/Contents/MacOS/AVAOmarchyAMP status`.
`AVAOmarchyAMP help` lists everything. Exit codes: 0 done, 1 refused (with the reason on stderr),
2 a mistake in the command, 3 no player running. It talks to the player over a Unix socket next to
`settings.json` (`player.sock`, owner-only; Windows 10 and later have them too), one line of JSON
each way, so other programs can too:

```bash
echo '{"version":1,"command":"volume","args":["+5"]}' | socat - UNIX-CONNECT:$HOME/.config/AVAOmarchyAMP/player.sock
```

On Hyprland, for example: `bind = , XF86AudioPlay, exec, AVAOmarchyAMP toggle`. On Windows the
answer prints after the prompt returns, since the app isn't a console program.

| The equalizer, on the Rock preset | cliamp's stations | A station's songs |
|---|---|---|
| ![The equalizer, on the Rock preset](docs/manual/images/equalizer.png) | ![The Radio tab with cliamp's stations](docs/manual/images/radio.png) | ![The Meditative station's songs](docs/manual/images/tracks.png) |

| An album on a Navidrome server | Every album on the server | Signing in |
|---|---|---|
| ![An album on a Navidrome server](docs/manual/images/library.png) | ![The Albums list](docs/manual/images/library-albums.png) | ![Signing in to Navidrome](docs/manual/images/server-signin.png) |

| A YouTube search | A playlist from it |
|---|---|
| ![A YouTube search in the Web tab](docs/manual/images/web.png) | ![A playlist opened from the search](docs/manual/images/web-playlist.png) |

| Plugins |
|---|
| ![The Plugins dialog, with ListenBrainz selected](docs/manual/images/plugins.png) |

| The theme picker | Catppuccin Latte | Nord |
|---|---|---|
| ![The theme picker](docs/manual/images/theme-picker.png) | ![Catppuccin Latte](docs/manual/images/theme-catppuccin-latte.png) | ![Nord](docs/manual/images/theme-nord.png) |

The pictures are taken from the app itself by `docs/manual/build.sh`, which also builds the user
guide (it needs Node, ImageMagick and LibreOffice). The music in them is made up for the pictures.

## Plugins

Plugins are Lua scripts, or cliamp's WebAssembly plugins, that react to what's playing: scrobble
to ListenBrainz, post to a webhook, fade out on a sleep timer, or anything you write. Each is a
folder (or, for cliamp's, a `.wasm` file) in `~/.config/AVAOmarchyAMP/plugins`; the **Plugins** button (or `AVAOmarchyAMP plugins`) lists them,
turns them on and holds their settings.

```bash
AVAOmarchyAMP plugins                          # ● hello  running  Hello 1.0 …
AVAOmarchyAMP plugins enable listenbrainz      # approves it as it is, with what it asks for
AVAOmarchyAMP plugins set listenbrainz token 5f2c…
AVAOmarchyAMP plugins call sleep-timer start 30
AVAOmarchyAMP plugins logs
```

A plugin can only do what its `plugin.json` asks for and you approved: `control` (the player),
`http` (the web) and `notify` (desktop notifications). It runs sandboxed (no files, programs or
`require`), on its own thread, and is stopped if a handler runs for more than 5 seconds. If its
files change, it waits to be approved again. [plugins/README.md](plugins/README.md) describes
writing one, what of cliamp's plugin API works here, and has five examples to start from.

## Build and run

```bash
dotnet build AVAOmarchyAMP.slnx
dotnet test AVAOmarchyAMP.slnx
dotnet run --project src/OmarchyAmp.Avalonia -- ~/Music          # files or folders to queue
```

Publish a self-contained single file for any platform:

```bash
dotnet publish src/OmarchyAmp.Avalonia -c Release -r linux-arm64 --self-contained \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:IncludeAllContentForSelfExtract=true
```

That makes one file, which unpacks its native libraries (OpenAL Soft, Skia, HarfBuzz) to a temporary folder
the first time it starts. Keep `IncludeAllContentForSelfExtract`: it is what lets Silk.NET find OpenAL there,
and without it the player is silent on Windows.

(`win-x64`, `win-arm64`, `osx-x64`, `osx-arm64`, `linux-x64` and `linux-arm64` all work. CI builds
every one of them, and on macOS puts the program in `AVAOmarchyAMP.app` with its icon and
`packaging/macos/Info.plist`, and signs the bundle ad hoc. The Mac builds are made on a Mac runner for that.) The icon is drawn in `src/OmarchyAmp.Avalonia/Assets/AppIcon.svg`;
`make-icons.sh` beside it makes the Windows, macOS and Linux icon files from it.

## Roadmap

cliamp's feature list is covered, including its WebAssembly plugins. Not yet: cliamp's
visualizer and provider plugins, and the plugin permissions this player has no equivalent for
(key bindings, UI panels, files, programs).

## Licence

MIT: see [LICENSE](LICENSE). Third-party components are listed in
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
