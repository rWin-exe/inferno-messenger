#!/usr/bin/env bash
# Prints the CHANGELOG section of a version ("## 0.1.0 – ...") up to the
# next "## " heading, followed by the download overview.
set -euo pipefail

version="${1:?version required}"
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"

section="$(awk -v v="$version" '
  /^## / { if (found) exit; if (index($0, "## " v " ") == 1 || $0 == "## " v) { found = 1; next } }
  found { print }
' "$root/CHANGELOG.md")"
if [ -z "$section" ]; then
  echo "CHANGELOG.md has no section for $version" >&2
  exit 1
fi

cat <<NOTES
$section

### Downloads

| Datei | Inhalt |
| --- | --- |
| \`Inferno-$version-linux-x64.tar.gz\` | Server und Desktop-Client für Linux x64 |
| \`Inferno-$version-win-x64.zip\` | Server und Desktop-Client für Windows x64 |
| \`Inferno-$version-macos-arm64.tar.gz\` / \`-macos-x64.tar.gz\` | Server und Desktop-Client für macOS (nicht signiert) |
| \`Inferno-$version-freebsd-x64-server.tar.gz\` | Server für FreeBSD x64 (experimentell, Community-.NET-Runtime) |
| \`Inferno-Android-$version.apk\` | Android-Client (API 24+) |
| \`Inferno-$version-ios.ipa\` | iOS-Client, unsigniert für AltStore (wird separat auf macOS gebaut und nachgereicht) |

Prüfsummen stehen jeweils in der \`.sha256\`-Datei daneben. Alle Dateien wurden
von GitHub Actions aus dem Tag \`v$version\` gebaut.
NOTES
