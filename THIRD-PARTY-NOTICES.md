# Third-party notices

AVAOmarchyAMP is MIT-licensed (see LICENSE). It uses or ships with the following:

| Component | Use | Licence |
|---|---|---|
| [Avalonia](https://avaloniaui.net) | UI framework | MIT |
| [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) | MVVM helpers | MIT |
| [Silk.NET](https://github.com/dotnet/Silk.NET) (OpenAL bindings and native packages) | Audio output | MIT |
| [OpenAL Soft](https://github.com/kcat/openal-soft) | Audio output (native library, dynamically loaded) | LGPL-2.0-or-later, see `src/OmarchyAmp.Audio/native/COPYING-openal-soft.txt` |
| [FFmpeg](https://ffmpeg.org) 9.1 (libavformat, libavcodec, libswresample, libavutil) | Decoding AAC, Ogg Opus, FLAC, M4A, WMA, HLS and the rest (native library `avaffmpeg`, dynamically loaded) | LGPL-2.1-or-later, see `licenses/FFmpeg-LGPL-2.1.txt` and below |
| [NLayer](https://github.com/naudio/NLayer) | MP3 decoding | MIT |
| [NVorbis](https://github.com/NVorbis/NVorbis) | Ogg Vorbis decoding | MIT |
| [Inter](https://rsms.me/inter/) (via Avalonia.Fonts.Inter) | UI font | SIL OFL 1.1 |
| [MoonSharp](https://www.moonsharp.org) 2.0 | Lua interpreter for plugins | BSD 3-Clause, © 2014-2016 Marco Mastropaolo (parts based on KopiLua, © 2012 LoDC); full text in `licenses/MoonSharp-LICENSE.txt` (`docs/licenses` in the source) |
| [WACS](https://github.com/kelnishi/WACS) 0.18 | WebAssembly interpreter for plugins | Apache-2.0, © 2024 Kelvin N. Nishikawa; full text in `licenses/WACS-LICENSE.txt` (`docs/licenses` in the source) |

The Nightrider visualizer (`Nightrider.cs`) is adapted from
[cliamp-plugin-nightrider](https://github.com/HANCORE-linux/cliamp-plugin-nightrider), a Lua
visualizer for cliamp, MIT License, Copyright (c) 2026 HANCORE: its layout, colours, idle sweep and
tuning values, redrawn in pixels instead of terminal text.

The plugin examples in `plugins/` are part of AVAOmarchyAMP (MIT). `listenbrainz` talks to
ListenBrainz (listenbrainz.org) only when you turn it on and give it your token.

**FFmpeg.** The program carries a library, `avaffmpeg` (`libavaffmpeg.so`, `avaffmpeg.dll` or
`libavaffmpeg.dylib`), built from the unmodified FFmpeg 9.1 release
(https://ffmpeg.org/releases/ffmpeg-9.1.tar.xz) with only LGPL parts: no GPL or non-free code, no
external libraries. It is FFmpeg's libavformat, libavcodec, libswresample and libavutil, linked with a
small shim, `native/ffmpeg/avashim.c` (MIT, part of this project), and it's loaded at run time, never
linked into the .NET code. `native/ffmpeg/build.sh` holds the exact configuration and rebuilds it; to use
a modified FFmpeg, rebuild the library with it and publish the program again (its source is public), or
replace the library in the folder the program unpacks itself to. FFmpeg is a trademark of Fabrice Bellard,
originator of the FFmpeg project.

`ffmpeg` and `yt-dlp`, when installed, are run as separate programs: ffmpeg to tag downloads and to
play a file in a codec the built-in library leaves out, yt-dlp for pages on sites like YouTube. They
aren't distributed with AVAOmarchyAMP.

Online services, used at run time (nothing from them is bundled except the station names and
addresses listed below):

- **cliamp radio** (radio.cliamp.stream): AVAOmarchyAMP plays these stations and fetches their
  current list, as cliamp does. A copy of the list (names, genres, descriptions, URLs) is built in
  for use offline. The music belongs to its creators; the stations describe their own licensing
  (Creative Commons, NoCopyrightSounds, StreamBeats).
- **Omarchy Radio** (radio.omarchy.org): the Omarchy anthem URL from Omarchy's cliamp defaults.
- **Radio Browser** (radio-browser.info): a community station directory, searched on request.
  Its data is public domain.

The design is inspired by [cliamp](https://github.com/bjarneo/cliamp), © Bjarne Øverli, MIT
License. No cliamp code is included; its WebAssembly plugin interface (ABI 1) is implemented from
its documentation so its plugins run here.
