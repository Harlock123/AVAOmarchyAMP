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
fi

[[ -d "$here/node_modules/docx" ]] || (cd "$here" && npm install --silent)
(cd "$here" && node build.js "$version" "$out.docx")
zip -d "$out.docx" '*/' >/dev/null 2>&1 || true
soffice --headless --convert-to pdf --outdir "$here" "$out.docx" >/dev/null
echo "Wrote $out.docx and $out.pdf (version $version)."
