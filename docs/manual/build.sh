#!/usr/bin/env bash
# Builds the user guide: the pictures (from the app, through the tests), then the Word document and its PDF.
#   docs/manual/build.sh            pictures, .docx and .pdf
#   docs/manual/build.sh --no-shots reuse the pictures in images/
# Needs the .NET 10 SDK, Node with docx (npm install here), ImageMagick and LibreOffice.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
images="$here/images"
version="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$repo/src/OmarchyAmp.Avalonia/OmarchyAmp.Avalonia.csproj")"
out="$here/AVAOmarchyAMP-User-Guide"

if [[ "${1:-}" != "--no-shots" ]]; then
  mkdir -p "$images"
  MANUAL_SHOTS="$images" dotnet test "$repo/tests/OmarchyAmp.Tests" --filter "FullyQualifiedName~ManualShots" -v q
  # Pieces cut from whole-window pictures (560 x 740: the player panel is the top 290,
  # the equalizer panel below it from y 292).
  magick "$images/speed-mono.png" -crop 560x290+0+0 +repage "$images/player-panel.png"
  magick "$images/equalizer.png" -crop 560x206+0+292 +repage "$images/equalizer-panel.png"
  # theme-picker.png is the dialog itself.
  # The visualizer gallery: each one's strip, its name in the corner, two to a row. Five rows of
  # two come out 16:9 (824 x 460), the portfolio card's frame, so the card shows all of it.
  font="$(fc-match -f '%{file}' sans)"
  tiles=()
  for m in mirror columns flame matrix retro pulse heartbeat fireworks nightrider; do
    magick "$images/vis-$m.png" -crop 404x84+140+9 +repage -gravity northwest \
      -fill '#a9b1d6' -undercolor '#1a1b26d0' -font "$font" -pointsize 11 -annotate +7+5 " ${m^} " "$images/tile-$m.png"
    tiles+=("$images/tile-$m.png")
  done
  magick montage "${tiles[@]}" -tile 2x -geometry +4+4 -background '#16161e' "$images/visualizers.png"
  rm -f "${tiles[@]}" "$images"/vis-*.png
  # Downloads for the portfolio card: the playlist downloading beside the Downloads library, each
  # from the track title down (560 x 632), side by side: 16:9.
  magick "$images/downloads-playlist.png" "$images/downloads.png" -crop 560x632+0+102 +repage \
    -bordercolor '#16161e' -border 4 +append "$images/downloads-card.png"
fi

[[ -d "$here/node_modules/docx" ]] || (cd "$here" && npm install --silent)
(cd "$here" && node build.js "$version" "$out.docx")
zip -d "$out.docx" '*/' >/dev/null 2>&1 || true
soffice --headless --convert-to pdf --outdir "$here" "$out.docx" >/dev/null
echo "Wrote $out.docx and $out.pdf (version $version)."
