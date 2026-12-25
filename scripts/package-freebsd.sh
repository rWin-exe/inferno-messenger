#!/usr/bin/env bash
set -euo pipefail

# Packs <source>/bin/publish/freebsd-x64/server (from build-freebsd.sh) into
# <out>/Inferno-<version>-freebsd-x64-server.tar.gz.
#
# Usage: package-freebsd.sh <source-root> <version> <out-dir>
root="$(cd "${1:?source root required}" && pwd)"
version="${2:?version required}"
mkdir -p "${3:?output directory required}"
out="$(cd "$3" && pwd)"
server="$root/bin/publish/freebsd-x64/server"
if [ ! -x "$server/Inferno.Server" ]; then
  echo "Missing FreeBSD server build: $server (run scripts/build-freebsd.sh)" >&2
  exit 1
fi

name="Inferno-$version-freebsd-x64"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
stage="$work/$name"
mkdir -p "$stage"
cp "$root/README.md" "$root/README.de.md" "$root/LICENSE" "$root/THIRD-PARTY-NOTICES.md" "$stage/"
cp -a "$server" "$stage/server"
cp -a "$root/deploy" "$stage/deploy"
cat > "$stage/README-FreeBSD.md" <<'DOC'
# Inferno FreeBSD x64

This archive contains the self-contained Inferno server for FreeBSD x64
(amd64, FreeBSD 14 or later). Microsoft does not support FreeBSD; the .NET
runtime inside comes from the community builds at
https://github.com/Thefrank/dotnet-freebsd-crossbuild. Treat it as
experimental: it is built and packed automatically, but the project does not
test it on FreeBSD.

The server needs these packages; OpenSSL comes from the base system:

    pkg install icu libinotify libunwind sqlite3

`server/libe_sqlite3.so` links to `/usr/local/lib/libsqlite3.so` from the
sqlite3 package, because the SQLite library bundled for other platforms has
no FreeBSD build.

Start:

    ./server/Inferno.Server

Configuration, TLS, key backups and data backups work as on Linux; see
`deploy/` and docs/SELF-HOSTING.md and docs/DEPLOYMENT.md in the repository.
There is no FreeBSD desktop client (Avalonia has no native SkiaSharp/HarfBuzz
libraries for FreeBSD); use the Linux, Windows, macOS, Android or iOS client.
DOC

tar -czf "$out/$name-server.tar.gz" -C "$work" "$name"
echo "Done: $out/$name-server.tar.gz"
