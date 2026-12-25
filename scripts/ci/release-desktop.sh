#!/usr/bin/env bash
# Publishes the self-contained server and desktop client for Linux, Windows
# and macOS and packs them like scripts/package-release.sh does:
# dist/Inferno-<version>-<platform>.{tar.gz,zip} plus a .sha256 next to each.
set -euo pipefail

version="${1:?version required}"
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
cd "$root"
publish="$root/bin/publish"
dist="$root/dist"
rm -rf "$publish" "$dist"
mkdir -p "$publish" "$dist"

for target in "linux-x64:linux-x64:tar" "win-x64:win-x64:zip" "osx-x64:macos-x64:tar" "osx-arm64:macos-arm64:tar"; do
  IFS=: read -r rid label archive <<< "$target"
  echo "::group::$rid"
  stage="$publish/Inferno-$version-$label"
  dotnet publish src/Inferno.Server/Inferno.Server.csproj -c Release -r "$rid" \
    --self-contained true -p:Version="$version" -o "$stage/server"
  dotnet publish src/Inferno.Client/Inferno.Client.csproj -c Release -r "$rid" \
    --self-contained true -p:Version="$version" -o "$stage/client"
  # macOS gets the client as Inferno.app, as in scripts/package-release.sh.
  case "$rid" in
    osx-*)
      bash scripts/macos-app-bundle.sh "$stage/client" "$stage" "$version"
      rm -rf "$stage/client"
      ;;
  esac
  cp README.md README.de.md LICENSE THIRD-PARTY-NOTICES.md "$stage/"
  # The self-hosting guide installs the sample configuration and the systemd
  # unit from the extracted archive.
  cp -a deploy "$stage/deploy"
  if [ "$archive" = zip ]; then
    (cd "$publish" && zip -qr "$dist/Inferno-$version-$label.zip" "Inferno-$version-$label")
  else
    tar -czf "$dist/Inferno-$version-$label.tar.gz" -C "$publish" "Inferno-$version-$label"
  fi
  rm -rf "$stage"
  echo "::endgroup::"
done

(cd "$dist" && for file in *; do sha256sum "$file" > "$file.sha256"; done)
ls -lh "$dist"
