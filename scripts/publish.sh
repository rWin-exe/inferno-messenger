#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$root"

version="${1:-$(sed -n 's/.*<Version>\(.*\)<\/Version>.*/\1/p' "$root/Directory.Build.props" | head -1)}"
out="$root/bin/publish"

mkdir -p "$out"

for rid in linux-x64 win-x64 osx-x64 osx-arm64; do
  # Only the outputs built here: bin/publish also holds the Android APK and
  # the FreeBSD server, which package-release.sh needs and other scripts build.
  rm -rf "${out:?}/$rid"
  echo "Publishing self-contained server and client for $rid..."
  dotnet publish src/Inferno.Server/Inferno.Server.csproj \
    -c Release -r "$rid" --self-contained true -o "$out/$rid/server" \
    -p:Version="$version"
  dotnet publish src/Inferno.Client/Inferno.Client.csproj \
    -c Release -r "$rid" --self-contained true -o "$out/$rid/client" \
    -p:Version="$version"
done

echo "Done: $out"
