#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
DOTNET_BIN="${DOTNET_BIN:-dotnet}"
ANDROID_HOME="${ANDROID_HOME:-$HOME/Android/Sdk}"
VERSION="$(sed -n 's/.*<Version>\(.*\)<\/Version>.*/\1/p' "$ROOT/Directory.Build.props" | head -1)"

if ! "$DOTNET_BIN" workload list 2>/dev/null | grep -q '^android'; then
    if [ -x "$HOME/.dotnet10/dotnet" ]; then
        export DOTNET_ROOT="$HOME/.dotnet10"
        DOTNET_BIN="$HOME/.dotnet10/dotnet"
    else
        echo "The .NET Android workload is not installed." >&2
        echo "Install it with: dotnet workload install android" >&2
        echo "or set DOTNET_BIN to an SDK that has the workload." >&2
        exit 1
    fi
fi

export ANDROID_HOME ANDROID_SDK_ROOT="$ANDROID_HOME"
export PATH="$ANDROID_HOME/platform-tools:$PATH"

"$DOTNET_BIN" build "$ROOT/src/Inferno.Client.Android/Inferno.Client.Android.csproj" \
    -c Release

APK="$ROOT/src/Inferno.Client.Android/bin/Release/net10.0-android/net.inferno.messenger-Signed.apk"
if [ ! -f "$APK" ]; then
    echo "Expected APK was not produced: $APK" >&2
    exit 1
fi

OUT="$ROOT/bin/publish/android"
mkdir -p "$OUT"
cp "$APK" "$OUT/Inferno-Android-$VERSION.apk"
echo "Built $OUT/Inferno-Android-$VERSION.apk"
ls -lh "$OUT/Inferno-Android-$VERSION.apk"
