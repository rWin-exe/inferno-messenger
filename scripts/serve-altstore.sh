#!/usr/bin/env bash
set -euo pipefail

# Serve a local AltStore Classic source, to try an IPA in the LAN: the one in
# artifacts/ if it is there, else the one of the GitHub release.
# The iPhone must be on the same network as this computer.

repo="${ALTSTORE_REPO:-rWin-exe/inferno-messenger}"
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
version="$(sed -n 's/.*<Version>\([^<]*\)<\/Version>.*/\1/p' "$root/Directory.Build.props" | head -1)"
if [ -z "$version" ]; then
  echo "Could not read <Version> from Directory.Build.props." >&2
  exit 1
fi
tag="v${version}"
ipa_name="Inferno-${version}-ios.ipa"
ipa="$root/artifacts/$ipa_name"

if [ ! -f "$ipa" ]; then
  command -v gh >/dev/null || {
    echo "gh CLI is required to download $ipa_name from the GitHub release." >&2
    exit 1
  }
  mkdir -p "$root/artifacts"
  echo "Downloading $ipa_name from GitHub release $tag ..."
  gh release download "$tag" --repo "$repo" -p "$ipa_name" -D "$root/artifacts" --clobber
fi

host="${ALTSTORE_HOST:-}"
if [ -z "$host" ] && command -v ip >/dev/null 2>&1; then
  host="$(ip route get 1.1.1.1 2>/dev/null | sed -n 's/.* src \([0-9.]*\).*/\1/p' | head -1 || true)"
fi
if [ -z "$host" ] && command -v ipconfig >/dev/null 2>&1; then
  host="$(ipconfig getifaddr en0 2>/dev/null || ipconfig getifaddr en1 2>/dev/null || true)"
fi
if [ -z "$host" ]; then
  host="$(hostname -I 2>/dev/null | awk '{print $1}' || true)"
fi
if [ -z "$host" ]; then
  host="127.0.0.1"
fi
port="${ALTSTORE_PORT:-8787}"
base="http://${host}:${port}"
serve_dir="$(mktemp -d)"
trap 'rm -rf "$serve_dir"' EXIT

cp "$ipa" "$serve_dir/$ipa_name"
cp "$root/website/assets/img/icon-512.png" "$serve_dir/icon-512.png"
# The same screenshots as the published source: the phone app.
for shot in mobile-chats mobile-chat mobile-screen-share mobile-welcome; do
  cp "$root/docs/screenshots/$shot.png" "$serve_dir/$shot.png"
done
cp "$root/docs/screenshots/voice.png" "$serve_dir/voice.png"

python3 - "$root/altstore/source.json" "$serve_dir/source.json" "$base" "$ipa_name" "$ipa" <<'PY'
import json
import os
import sys

source_path, target_path, base, ipa_name, ipa_path = sys.argv[1:]
with open(source_path, encoding="utf-8") as handle:
    source = json.load(handle)

source["iconURL"] = f"{base}/icon-512.png"
source["headerURL"] = f"{base}/voice.png"
app = source["apps"][0]
app["iconURL"] = f"{base}/icon-512.png"
app["screenshots"] = [
    f"{base}/{shot}.png"
    for shot in ("mobile-chats", "mobile-chat", "mobile-screen-share", "mobile-welcome")
]
app["versions"][0]["downloadURL"] = f"{base}/{ipa_name}"
app["versions"][0]["size"] = os.path.getsize(ipa_path)
with open(target_path, "w", encoding="utf-8") as handle:
    json.dump(source, handle, ensure_ascii=False, indent=2)
    handle.write("\n")
PY

echo
echo "AltStore source URL:"
echo "  $base/source.json"
echo
echo "Open AltStore Classic -> Sources -> Add Source and enter this URL."
echo "The iPhone must be able to reach $host on port $port."
echo "Press Ctrl+C to stop."
echo
# Not exec: the EXIT trap above has to run to remove the temporary copy.
python3 -m http.server "$port" --bind 0.0.0.0 --directory "$serve_dir"
