# The built-in FFmpeg

AVAOmarchyAMP decodes everything but MP3, Ogg Vorbis and WAV (AAC and HE-AAC, Opus, FLAC, HLS's MPEG-TS
and fragmented MP4, M4A, WMA...) with FFmpeg, loaded into the program itself. Nothing is installed or
started beside it, which matters on machines that forbid both.

- `avashim.c`: the dozen `ava_*` functions the app calls (open from read/seek callbacks, read 44.1 kHz
  float stereo, seek, duration, codec, close), with plain C types only, so the C# side (`LibAv.cs`) never
  depends on the layout of FFmpeg's structs. Change `AVA_ABI` (and `LibAv.Abi`) with any signature.
- `build.sh`: downloads the FFmpeg release (checked by sha256), configures a minimal build (no network,
  filters, video or external libraries; LGPL only; the decoders, demuxers and parsers listed at the top),
  and links it statically with the shim into one shared library per platform, exporting only `ava_*`:

  | rid | file |
  |---|---|
  | `linux-*`, `linux-musl-*` | `libavaffmpeg.so` |
  | `win-*` | `avaffmpeg.dll` |
  | `osx-*` | `libavaffmpeg.dylib` |

  It cross-compiles all ten from Linux with [Zig](https://ziglang.org) (glibc 2.17 for Linux, musl,
  MinGW-w64, macOS 11). The output goes to `src/OmarchyAmp.Audio/native/<rid>/`, which is git-ignored:
  CI's `native` job builds it (cached on this folder's contents) and the test and publish jobs download it.

Locally:

```bash
native/ffmpeg/build.sh system            # Linux development: the shim alone, against the system's FFmpeg
native/ffmpeg/build.sh linux-x64 win-x64 # real builds (needs zig on the PATH, or ZIG=/path/to/zig)
```

Without the library (a fresh checkout that hasn't run either), the app falls back to an installed `ffmpeg`
and `LibAvTests` skip, except in CI, where they fail.

To move to a new FFmpeg: change `FFMPEG_VERSION` and `FFMPEG_SHA256` in `build.sh`, the version in
`THIRD-PARTY-NOTICES.md` and the README, and run the tests (`LibAvTests` decode every fixture).
Check the new tarball's signature (`ffmpeg-X.Y.tar.xz.asc`) against FFmpeg's release key,
`FCF9 86EA 15E6 E293 A564  4F10 B432 2F04 D676 58D8` (https://ffmpeg.org/ffmpeg-devel.asc), before pinning its sha256.

Zig's linkers differ from GNU ld and Apple's ld, and `build.sh` works around three places where FFmpeg's
configure assumes them: the `cc` wrapper drops the executable-only flags configure adds for MinGW
(`--pic-executable`) and macOS (`-dynamic`), `HAVE_SYSCTL` is turned off for Linux (glibc 2.17 has the
symbol, Zig's newer headers don't have `<sys/sysctl.h>`), and FFmpeg is compiled with `-fvisibility=hidden`
in place of `--exclude-libs`. The Windows DLLs need only kernel32, bcrypt and the Universal CRT (part of
Windows 10 and later); the arm64 dylib comes out ad hoc signed, which Apple Silicon requires.
