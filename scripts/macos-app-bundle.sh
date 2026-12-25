#!/usr/bin/env bash
set -euo pipefail

# Wraps a published macOS client (dotnet publish -r osx-x64/osx-arm64) into
# Inferno.app. Only an app bundle has its own name in the menu bar and Dock,
# may ask for the microphone with its own text, and gets the inferno: links
# (invitations) that macOS hands to the app named in CFBundleURLTypes. Runs
# on Linux too (release CI): it only copies files and writes the Info.plist.
#
# Usage: macos-app-bundle.sh <client-publish-dir> <destination-dir> <version>
# Creates <destination-dir>/Inferno.app, replacing one that is there.
client="${1:?client publish directory required}"
destination="${2:?destination directory required}"
version="${3:?version required}"
executable="Inferno.Client"

if [ ! -f "$client/$executable" ]; then
  echo "Missing macOS client executable: $client/$executable" >&2
  exit 1
fi

# CFBundleShortVersionString and CFBundleVersion take numbers only:
# 0.1.0-alpha.1 becomes 0.1.0.
case "$version" in
  [0-9]*) bundle_version="${version%%[!0-9.]*}" ;;
  *) echo "Version must start with a number: $version" >&2; exit 1 ;;
esac
bundle_version="${bundle_version%.}"

app="$destination/Inferno.app"
rm -rf "$app"
mkdir -p "$app/Contents/MacOS"
cp -a "$client/." "$app/Contents/MacOS/"
chmod +x "$app/Contents/MacOS/$executable"

# The identifier follows the iOS app (net.inferno.messenger.ios).
# LSMinimumSystemVersion: the .NET 10 app host and libAvaloniaNative are built
# for macOS 12.0 and later.
cat > "$app/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleExecutable</key>
  <string>$executable</string>
  <key>CFBundleIdentifier</key>
  <string>net.inferno.messenger.macos</string>
  <key>CFBundleInfoDictionaryVersion</key>
  <string>6.0</string>
  <key>CFBundleName</key>
  <string>Inferno</string>
  <key>CFBundlePackageType</key>
  <string>APPL</string>
  <key>CFBundleShortVersionString</key>
  <string>$bundle_version</string>
  <key>CFBundleVersion</key>
  <string>$bundle_version</string>
  <key>CFBundleURLTypes</key>
  <array>
    <dict>
      <key>CFBundleURLName</key>
      <string>net.inferno.messenger.invite</string>
      <key>CFBundleURLSchemes</key>
      <array>
        <string>inferno</string>
      </array>
    </dict>
  </array>
  <key>LSMinimumSystemVersion</key>
  <string>12.0</string>
  <key>NSHighResolutionCapable</key>
  <true/>
  <key>NSMicrophoneUsageDescription</key>
  <string>Inferno benötigt das Mikrofon für Voice-Chat und Push-to-Talk.</string>
</dict>
</plist>
PLIST

echo "Done: $app"
