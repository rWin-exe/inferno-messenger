#!/usr/bin/env bash
set -euo pipefail

# Creates the release archives from an existing bin/publish tree.
# Required inputs:
#   bin/publish/{linux-x64,win-x64,osx-x64,osx-arm64}/{client,server}
#   bin/publish/freebsd-x64/server
#   bin/publish/android/Inferno-Android-<version>.apk
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$root"

version="${1:-$(sed -n 's/.*<Version>\(.*\)<\/Version>.*/\1/p' "$root/Directory.Build.props" | head -1)}"
publish="$root/bin/publish"
out="$root/bin/release"

required=(
  "$publish/linux-x64/client" "$publish/linux-x64/server"
  "$publish/win-x64/client" "$publish/win-x64/server"
  "$publish/osx-x64/client" "$publish/osx-x64/server"
  "$publish/osx-arm64/client" "$publish/osx-arm64/server"
  "$publish/freebsd-x64/server"
  "$publish/android/Inferno-Android-$version.apk"
)
for path in "${required[@]}"; do
  if [ ! -e "$path" ]; then
    echo "Missing release input: $path" >&2
    exit 1
  fi
done

rm -rf "$out"
mkdir -p "$out"

package() {
  local rid="$1" archive_type="$2" label="$3"
  local stage="$out/Inferno-$version-$label"
  mkdir -p "$stage"
  cp README.md README.de.md LICENSE THIRD-PARTY-NOTICES.md "$stage/"
  # macOS gets the client as Inferno.app (name, microphone text and the
  # inferno: links of an app bundle); the server stays a plain folder.
  case "$rid" in
    osx-*) bash "$root/scripts/macos-app-bundle.sh" "$publish/$rid/client" "$stage" "$version" ;;
    *) cp -a "$publish/$rid/client" "$stage/client" ;;
  esac
  cp -a "$publish/$rid/server" "$stage/server"
  # The self-hosting guide installs the sample configuration and the systemd
  # unit from here.
  cp -a deploy "$stage/deploy"
  if [ "$archive_type" = "zip" ]; then
    (cd "$out" && zip -qr "Inferno-$version-$label.zip" "Inferno-$version-$label")
  else
    tar -czf "$out/Inferno-$version-$label.tar.gz" -C "$out" "Inferno-$version-$label"
  fi
}

package linux-x64 tar linux-x64
package win-x64 zip win-x64
package osx-x64 tar macos-x64
package osx-arm64 tar macos-arm64

# FreeBSD ships the server only; Avalonia's native SkiaSharp/HarfBuzz assets
# are not available in the official NuGet packages for FreeBSD.
bash "$root/scripts/package-freebsd.sh" "$root" "$version" "$out"

cp "$publish/android/Inferno-Android-$version.apk" "$out/"

(cd "$out" && sha256sum \
  "Inferno-$version-linux-x64.tar.gz" \
  "Inferno-$version-win-x64.zip" \
  "Inferno-Android-$version.apk" \
  "Inferno-$version-macos-x64.tar.gz" \
  "Inferno-$version-macos-arm64.tar.gz" \
  "Inferno-$version-freebsd-x64-server.tar.gz" > SHA256SUMS)

echo "Done: $out"
