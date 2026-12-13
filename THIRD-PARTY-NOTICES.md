# Third-party notices

AVAOmarchyAMP is MIT-licensed (see LICENSE). It uses or ships with the following:

| Component | Use | Licence |
|---|---|---|
| [Avalonia](https://avaloniaui.net) | UI framework | MIT |
| [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) | MVVM helpers | MIT |
| [Silk.NET](https://github.com/dotnet/Silk.NET) (OpenAL bindings and native packages) | Audio output | MIT |
| [OpenAL Soft](https://github.com/kcat/openal-soft) | Audio output (native library, dynamically loaded) | LGPL-2.0-or-later, see `src/OmarchyAmp.Audio/native/COPYING-openal-soft.txt` |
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

`ffmpeg`, when installed, is run as a separate program to decode other formats. It isn't distributed
with AVAOmarchyAMP.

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
