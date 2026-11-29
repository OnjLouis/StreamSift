#!/bin/bash
# Installs StreamSift for the current user, with a menu entry and icon.
# Usage: ./Install.sh            install or update from this folder
#        ./Install.sh --uninstall
set -euo pipefail
data="${XDG_DATA_HOME:-$HOME/.local/share}"
target="$data/StreamSift"
bin="$HOME/.local/bin"
desktop="$data/applications/me.onj.StreamSift.desktop"
icon="$data/icons/hicolor/256x256/apps/me.onj.StreamSift.png"

refresh() {
  command -v update-desktop-database >/dev/null && update-desktop-database -q "$data/applications" || true
  command -v gtk-update-icon-cache >/dev/null && gtk-update-icon-cache -q -t "$data/icons/hicolor" || true
}

if [[ "${1:-}" == "--uninstall" ]]; then
  rm -f "$desktop" "$icon"
  [[ -L "$bin/StreamSift" ]] && rm -f "$bin/StreamSift"
  rm -rf "$target"
  refresh
  echo "StreamSift was removed. Your favourites and preferences remain in ${XDG_CONFIG_HOME:-$HOME/.config}/StreamSift."
  exit 0
fi

source="$(cd "$(dirname "$0")" && pwd -P)"
[[ -x "$source/StreamSift" ]] || { echo "Run Install.sh from the unpacked StreamSift folder." >&2; exit 1; }
if [[ "$source" != "$target" ]]; then
  stage="$data/.StreamSift-install-$$"
  rm -rf "$stage"
  mkdir -p "$data"
  cp -a "$source" "$stage"
  rm -rf "$target"
  mv "$stage" "$target"
fi
mkdir -p "$bin" "$(dirname "$desktop")" "$(dirname "$icon")"
ln -sfn "$target/StreamSift" "$bin/StreamSift"
cp "$target/icons/hicolor/256x256/apps/me.onj.StreamSift.png" "$icon"
# Escape the quoted Exec argument first, then the desktop file's string value.
executable="$target/StreamSift"
executable=${executable//\\/\\\\}
executable=${executable//\"/\\\"}
executable=${executable//\`/\\\`}
executable=${executable//\$/\\\$}
executable=${executable//\\/\\\\}
executable=${executable//%/%%}
while IFS= read -r line || [[ -n "$line" ]]; do
  case "$line" in
    # Keep the path as a separate argument so launchers can resolve /bin/sh
    # even when the path contains a desktop field-code escape.
    Exec=*) printf '%s "%s"\n' 'Exec=/bin/sh -c "exec \\"\\$0\\""' "$executable";;
    *) printf '%s\n' "$line";;
  esac
done < "$target/me.onj.StreamSift.desktop" > "$desktop"
refresh
echo "StreamSift is installed. Open it from the applications menu or run StreamSift."
case ":$PATH:" in *":$bin:"*) ;; *) echo "Add $bin to PATH to run StreamSift from a terminal.";; esac
