#!/usr/bin/env bash
# Builds the decoding library packed into AVAOmarchyAMP: a minimal, audio-only, LGPL FFmpeg linked
# statically with avashim.c into one shared library per platform, which exports only ava_*.
#
#   native/ffmpeg/build.sh linux-x64 win-x64 ...   one or more .NET runtime ids (default: all ten)
#   native/ffmpeg/build.sh system                  for development on Linux: the shim alone, against
#                                                  the FFmpeg the system has (needs its headers)
#
# Writes src/OmarchyAmp.Audio/native/<rid>/{libavaffmpeg.so,avaffmpeg.dll,libavaffmpeg.dylib}
# (not committed: CI builds them, and caches them on this folder's contents).
#
# Cross-compiles everything from Linux with Zig (ZIG, or zig on the PATH), which brings its own libc
# for each target: glibc 2.17 for Linux, so the library loads on any distribution of the last ten years,
# musl, MinGW-w64 and macOS 11. FFmpeg's source is downloaded once into native/ffmpeg/.cache and checked
# against the hash below.
set -euo pipefail

FFMPEG_VERSION=9.1
FFMPEG_SHA256="1a4d394ae63d190a526cd052eb4415c156b5c5e2df37efab41a7de0b8fde2433"   # sha256 of ffmpeg-$FFMPEG_VERSION.tar.xz from https://ffmpeg.org/releases/

here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../.." && pwd)
out_root="$root/src/OmarchyAmp.Audio/native"
cache="$here/.cache"
jobs=$(nproc 2>/dev/null || sysctl -n hw.ncpu 2>/dev/null || echo 4)

lib_name() {
  case "$1" in
    win-*) echo avaffmpeg.dll ;;
    osx-*) echo libavaffmpeg.dylib ;;
    *)     echo libavaffmpeg.so ;;
  esac
}

# What the app plays (README): stations in AAC/HE-AAC/xHE-AAC, Ogg (Vorbis, Opus, FLAC), HLS (MPEG-TS,
# raw AAC, fragmented MP4), and files in M4A/ALAC, FLAC, WMA, AIFF, WAV, WavPack, APE, TTA, AC-3 and MP3/MP2
# inside other containers. No network, no filters, no video, nothing that needs a library of its own.
DECODERS=aac,aac_latm,ac3,eac3,alac,ape,flac,mp1float,mp2float,mp3float,opus,tta,vorbis,wavpack,wmav1,wmav2,wmapro,wmalossless,pcm_alaw,pcm_mulaw,pcm_f32be,pcm_f32le,pcm_f64be,pcm_f64le,pcm_s8,pcm_s16be,pcm_s16le,pcm_s24be,pcm_s24le,pcm_s32be,pcm_s32le,pcm_u8,adpcm_ima_wav,adpcm_ms
DEMUXERS=aac,ac3,eac3,aiff,ape,asf,caf,flac,flv,loas,matroska,mov,mp3,mpegts,ogg,tta,w64,wav,wv
PARSERS=aac,aac_latm,ac3,flac,mpegaudio,opus,vorbis

configure_flags=(
  # Hidden: FFmpeg's own symbols stay inside the library, so only the shim's ava_* are exported
  # (Zig's ELF linker has no --exclude-libs, and macOS's never had).
  --extra-cflags=-fvisibility=hidden
  --disable-everything --disable-autodetect --disable-programs --disable-doc --disable-debug
  --disable-network --disable-avdevice --disable-avfilter --disable-swscale
  --disable-asm --disable-pthreads --disable-w32threads --disable-os2threads
  --disable-iconv --disable-zlib --disable-bzlib --disable-lzma
  --enable-static --disable-shared --enable-pic --enable-small
  --enable-avformat --enable-avcodec --enable-swresample
  --enable-decoder="$DECODERS" --enable-demuxer="$DEMUXERS" --enable-parser="$PARSERS"
  --pkg-config=false
)

fetch_source() {
  local tarball="$cache/ffmpeg-$FFMPEG_VERSION.tar.xz" src="$cache/ffmpeg-$FFMPEG_VERSION"
  mkdir -p "$cache"
  if [[ ! -f "$tarball" ]]; then
    curl -fsSL --retry 3 -o "$tarball.part" "https://ffmpeg.org/releases/ffmpeg-$FFMPEG_VERSION.tar.xz"
    mv "$tarball.part" "$tarball"
  fi
  local got
  got=$(sha256sum "$tarball" | cut -d' ' -f1)
  if [[ -z "$FFMPEG_SHA256" || "$got" != "$FFMPEG_SHA256" ]]; then
    echo "ffmpeg-$FFMPEG_VERSION.tar.xz has sha256 $got, expected '${FFMPEG_SHA256}'" >&2
    exit 1
  fi
  if [[ ! -d "$src" ]]; then
    rm -rf "$src.part" && mkdir -p "$src.part"
    tar -xJf "$tarball" -C "$src.part" --strip-components=1
    mv "$src.part" "$src"
  fi
  echo "$src"
}

# zig target, FFmpeg's --target-os and --arch, extra compiler flags
target_of() {
  case "$1" in
    linux-x64)        echo "x86_64-linux-gnu.2.17 linux x86_64" ;;
    linux-arm64)      echo "aarch64-linux-gnu.2.17 linux aarch64" ;;
    linux-arm)        echo "arm-linux-gnueabihf.2.17 linux arm -mcpu=generic+v7a+vfp3d16" ;;
    linux-musl-x64)   echo "x86_64-linux-musl linux x86_64" ;;
    linux-musl-arm64) echo "aarch64-linux-musl linux aarch64" ;;
    win-x64)          echo "x86_64-windows-gnu mingw32 x86_64" ;;
    win-x86)          echo "x86-windows-gnu mingw32 x86" ;;
    win-arm64)        echo "aarch64-windows-gnu mingw32 aarch64" ;;
    osx-x64)          echo "x86_64-macos.11.0 darwin x86_64" ;;
    osx-arm64)        echo "aarch64-macos.11.0 darwin aarch64" ;;
    *) echo "unknown runtime id: $1" >&2; exit 2 ;;
  esac
}

build_system() {
  local dir="$out_root/linux-x64"
  mkdir -p "$dir"
  # shellcheck disable=SC2046
  cc -O2 -fPIC -shared -fvisibility=hidden -o "$dir/libavaffmpeg.so" "$here/avashim.c" \
    $(pkg-config --cflags --libs libavformat libavcodec libswresample libavutil)
  echo "built $dir/libavaffmpeg.so (development: links the system's FFmpeg)"
}

build_rid() {
  local rid=$1 zig=${ZIG:-zig}
  local src; src=$(fetch_source)
  read -r target os arch extra <<<"$(target_of "$rid")"
  local work="$cache/build-$rid" prefix="$cache/build-$rid/prefix"
  rm -rf "$work" && mkdir -p "$work/bin"

  # FFmpeg's configure takes one word per tool, so each gets a little wrapper. The cc one also drops
  # the executable-only linker flags configure adds for MinGW (--pic-executable) and macOS (-dynamic),
  # which Zig's linkers refuse: without that, every link test fails and configure gives up.
  cat >"$work/bin/cc" <<EOF
#!/bin/sh
for a in "\$@"; do
  shift
  case "\$a" in -Wl,--pic-executable,*|-Wl,-dynamic,*) continue ;; esac
  set -- "\$@" "\$a"
done
exec "$zig" cc -target $target ${extra:-} "\$@"
EOF
  printf '#!/bin/sh\nexec "%s" ar "$@"\n' "$zig" >"$work/bin/ar"
  printf '#!/bin/sh\nexec "%s" ranlib "$@"\n' "$zig" >"$work/bin/ranlib"
  chmod +x "$work/bin/"*
  local nm; nm=$(command -v llvm-nm || ls /usr/bin/llvm-nm-* 2>/dev/null | sort -V | tail -1 || command -v nm)

  (
    cd "$work"
    "$src/configure" --prefix="$prefix" --enable-cross-compile --target-os="$os" --arch="$arch" \
      --cc="$work/bin/cc" --ar="$work/bin/ar" --ranlib="$work/bin/ranlib" --nm="$nm -g" \
      --host-cc=cc "${configure_flags[@]}" >configure.log 2>&1 || { tail -40 configure.log; tail -80 ffbuild/config.log; exit 1; }
    # glibc 2.17 still has the sysctl symbol, so configure finds it, but Zig's (current) glibc headers
    # no longer have <sys/sysctl.h>. FFmpeg only uses it to count CPUs, which this build never needs.
    if [[ $os == linux ]]; then sed -i 's/^#define HAVE_SYSCTL 1$/#define HAVE_SYSCTL 0/' config.h; fi
    make -j"$jobs" >make.log 2>&1 || { tail -60 make.log; exit 1; }
    make install >/dev/null
  )

  local name; name=$(lib_name "$rid")
  local dir="$out_root/$rid"
  mkdir -p "$dir"
  local libs=("$prefix/lib/libavformat.a" "$prefix/lib/libavcodec.a" "$prefix/lib/libswresample.a" "$prefix/lib/libavutil.a")
  # What FFmpeg's own libraries say they need beyond themselves (-lm, -lbcrypt...). A static-only build
  # lists them under Libs, a shared one under Libs.private. FFmpeg's own are linked as files above, and
  # Zig's compiler-rt stands in for libatomic.
  local private
  private=$(sed -n 's/^Libs\(\.private\)\{0,1\}: //p' "$prefix"/lib/pkgconfig/lib{avformat,avcodec,swresample,avutil}.pc | tr ' ' '\n' | { grep '^-l' | grep -Ev '^-l(avformat|avcodec|swresample|avutil|atomic)$' || true; } | sort -u | tr '\n' ' ')
  local link=()
  case "$rid" in
    win-*) link=() ;;
    osx-*) link=(-Wl,-install_name,@rpath/"$name" -Wl,-dead_strip) ;;
    *)     link=(-Wl,--gc-sections -Wl,-z,noexecstack) ;;
  esac
  # shellcheck disable=SC2086
  "$work/bin/cc" -O2 -shared -fPIC -fvisibility=hidden -ffunction-sections -fdata-sections -s \
    -I"$prefix/include" -o "$dir/$name" "$here/avashim.c" "${libs[@]}" $private "${link[@]}"
  rm -f "$dir/avaffmpeg.lib" "$dir/avashim.lib" "$dir/avaffmpeg.pdb" "$dir/avashim.pdb" "$dir"/*.a
  echo "built $dir/$name ($(du -k "$dir/$name" | cut -f1) KB)"
}

rids=("$@")
[[ ${#rids[@]} -eq 0 ]] && rids=(linux-x64 linux-arm64 linux-arm linux-musl-x64 linux-musl-arm64 win-x64 win-x86 win-arm64 osx-x64 osx-arm64)
for rid in "${rids[@]}"; do
  if [[ $rid == system ]]; then build_system; else build_rid "$rid"; fi
done
