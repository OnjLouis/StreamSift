#!/bin/bash
# Builds a self-contained StreamSift for Linux and runs its self-test.
# Usage: bash Linux/Build.sh <fresh build directory outside the source tree>
set -euo pipefail
source_dir="$(cd "$(dirname "$0")/.." && pwd -P)"
scratch="${1:?Specify a fresh build directory outside the source tree}"
mkdir -p "$scratch"
scratch="$(cd "$scratch" && pwd -P)"
case "$scratch/" in "$source_dir/"*) echo "Build outside the source tree." >&2; exit 1;; esac
case "$(uname -m)" in
  x86_64) arch=x64;;
  aarch64|arm64) arch=arm64;;
  *) echo "Unsupported architecture: $(uname -m)" >&2; exit 1;;
esac
arch="${STREAMSIFT_ARCH:-$arch}"
app="$scratch/StreamSift"
[[ ! -e "$app" ]] || { echo "$app already exists. Use a fresh build directory." >&2; exit 1; }

DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_GENERATE_ASPNET_CERTIFICATE=false \
  "${DOTNET:-dotnet}" publish "$source_dir/Linux/StreamSift.Linux.csproj" -c Release -r "linux-$arch" \
  --self-contained -p:DebugType=none --artifacts-path "$scratch/artifacts" \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  --disable-build-servers -warnaserror -o "$app"

mkdir -p "$app/icons/hicolor/256x256/apps"
mv "$app/StreamSift.png" "$app/icons/hicolor/256x256/apps/me.onj.StreamSift.png"
cp "$source_dir/Linux/Install.sh" "$app/Install.sh"
cp "$source_dir/LICENSE" "$app/LICENSE.txt"
printf '\n\nTmds.DBus (MIT)\n\n' >> "$app/LICENSE.txt"
cat "$source_dir/Linux/Tmds.DBus-LICENSE.txt" >> "$app/LICENSE.txt"
dotnet_executable="$(command -v "${DOTNET:-dotnet}")"
dotnet_root="$(dirname "$(realpath "$dotnet_executable")")"
cp "$dotnet_root/LICENSE.txt" "$app/DotNet-LICENSE.txt"
cp "$dotnet_root/ThirdPartyNotices.txt" "$app/DotNet-ThirdPartyNotices.txt"
chmod -R u=rwX,go=rX "$app"
chmod +x "$app/StreamSift" "$app/Install.sh"

# Window checks run when a display is available; logic checks always run.
"$app/StreamSift" --self-test

version="$("$app/StreamSift" --version | awk '{print $2}')"
package="$scratch/StreamSift-Linux-$arch-$version.zip"
python3 - "$app" "$package" <<'PY'
from pathlib import Path
from sys import argv
from zipfile import ZIP_DEFLATED, ZipFile

app = Path(argv[1])
with ZipFile(argv[2], "x", ZIP_DEFLATED) as package:
    for file in sorted(app.rglob("*")):
        if file.is_file():
            package.write(file, file.relative_to(app))
PY
echo "Built $package"
