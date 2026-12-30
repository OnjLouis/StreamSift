#!/bin/bash
set -euo pipefail
source_dir="$(cd "$(dirname "$0")/.." && pwd -P)"
scratch="${1:?Specify a fresh build directory outside the source tree}"
mkdir -p "$scratch"
scratch="$(cd "$scratch" && pwd -P)"
case "$scratch/" in "$source_dir/"*) echo "Build outside the source tree." >&2; exit 1;; esac
app="$scratch/StreamSift.app"
[[ ! -e "$app" ]]
mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources" "$scratch/cache"
# Each architecture carries its own copy. Compress before embedding to fit the 1.5 updater.
xcrun swift - "$source_dir/Core/Frequencies.tsv" "$scratch/schedule.lzfse" <<'SWIFT'
import Foundation
let schedule = try NSData(contentsOf: URL(fileURLWithPath: CommandLine.arguments[1]), options: [])
let compressed = try schedule.compressed(using: .lzfse)
let restored = try compressed.decompressed(using: .lzfse)
guard restored == schedule else { fatalError("Offline schedule round trip failed.") }
try compressed.write(to: URL(fileURLWithPath: CommandLine.arguments[2]), options: .atomic)
SWIFT
{
  printf 'import Foundation\nfunc bundledSchedule() -> String {\n'
  printf '  guard let compressed = NSData(base64Encoded: "'
  /usr/bin/base64 -i "$scratch/schedule.lzfse" | /usr/bin/tr -d '\r\n'
  printf '", options: []), let data = try? compressed.decompressed(using: .lzfse) else { return "" }\n'
  printf '  return String(decoding: data as Data, as: UTF8.self)\n}\n'
} > "$scratch/BundledSchedule.swift"
scanners=()
for arch in arm64 x64; do
  scanner="$scratch/scanner-$arch"
  if [[ -n "${SCANNER_BUILD_ROOT:-}" ]]; then
    scanner="$SCANNER_BUILD_ROOT/scanner-$arch"
  else
    DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_GENERATE_ASPNET_CERTIFICATE=false \
      "${DOTNET:-dotnet}" publish "$source_dir/Scanner/Scanner.csproj" -c Release -r "osx-$arch" \
      -p:PublishAot=true -p:StripSymbols=true --artifacts-path "$scratch/artifacts" \
      --disable-build-servers -warnaserror -o "$scanner"
  fi
  scanners+=("$scanner/Scanner")
  swift_arch="$arch"
  [[ "$swift_arch" != x64 ]] || swift_arch=x86_64
  xcrun swiftc -O -warnings-as-errors -swift-version 5 -target "$swift_arch-apple-macosx13.0" \
    -module-cache-path "$scratch/cache" "$source_dir"/Mac/Sources/*.swift "$scratch/BundledSchedule.swift" -o "$scratch/StreamSift-$arch"
done
xcrun lipo -create "$scratch/StreamSift-arm64" "$scratch/StreamSift-x64" -output "$app/Contents/MacOS/StreamSift"
xcrun lipo -create "${scanners[@]}" -output "$app/Contents/MacOS/Scanner"
cp "$source_dir/Mac/Info.plist" "$app/Contents/Info.plist"
/usr/bin/plutil -insert StreamSiftRadioGenres -json "$(cat "$source_dir/Core/RadioGenres.json")" "$app/Contents/Info.plist"
# Embed the third sound without adding an archive entry that older updaters reject.
cue="$(/usr/bin/base64 -i "$source_dir/Windows/Assets/error.wav" | /usr/bin/tr -d '\r\n')"
/usr/bin/plutil -insert StreamSiftFailureSound -data "$cue" "$app/Contents/Info.plist"
# Keep icon data within the signed bundle layout expected by older updaters.
artwork="$(/usr/bin/base64 -i "$source_dir/Mac/Artwork.png" | /usr/bin/tr -d '\r\n')"
/usr/bin/plutil -insert StreamSiftArtwork -data "$artwork" "$app/Contents/Info.plist"
cp "$source_dir/Mac/Manual.html" "$source_dir/AngleSharp-LICENSE.txt" "$source_dir"/Windows/Assets/{search,done}.wav "$app/Contents/Resources/"
dotnet_executable="$(command -v "${DOTNET:-dotnet}")"
dotnet_root="$(dirname "$(realpath "$dotnet_executable")")"
cp "$dotnet_root/LICENSE.txt" "$app/Contents/Resources/DotNet-LICENSE.txt"
cp "$dotnet_root/ThirdPartyNotices.txt" "$app/Contents/Resources/DotNet-ThirdPartyNotices.txt"
chmod -R u=rwX,go=rX "$app"
if [[ -n "${SIGN_IDENTITY:-}" ]]; then
  for code in "$app/Contents/MacOS/Scanner" "$app"; do
    codesign --force --options runtime --timestamp --sign "$SIGN_IDENTITY" "$code"
  done
else
  codesign --force --sign - "$app/Contents/MacOS/Scanner"
  codesign --force --sign - "$app"
fi
codesign --verify --deep --strict "$app"
"$app/Contents/MacOS/StreamSift" --self-test

# Existing updaters enforce both limits before they can run any new code.
archive="$scratch/update-check.zip"
max_download=$((32 * 1024 * 1024))
max_extracted=$((48 * 1024 * 1024))
/usr/bin/ditto -c -k --keepParent --norsrc --noextattr "$app" "$archive"
download="$(/usr/bin/stat -f%z "$archive")"
extracted="$(LC_ALL=C /usr/bin/zipinfo -t "$archive" | /usr/bin/awk '/ bytes uncompressed/ {print $3}')"
if ! (( download > 0 && download <= max_download && extracted > 0 && extracted <= max_extracted )); then
  echo "Mac updater size check failed ($download bytes compressed, $extracted extracted)." >&2
  exit 1
fi
