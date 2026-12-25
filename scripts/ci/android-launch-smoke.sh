#!/usr/bin/env bash
# Installs the freshly built APK on the running emulator, starts it and checks
# that the app process survives startup without a fatal exception.
set -euo pipefail

package="net.inferno.messenger"
apk="$(ls artifacts/Inferno-Android-*.apk | head -1)"
mkdir -p artifacts/smoke

adb wait-for-device
adb install -r -g "$apk"
adb logcat -c
adb shell monkey -p "$package" -c android.intent.category.LAUNCHER 1 >/dev/null

# Avalonia + Mono startup on a CI emulator can take a while.
for _ in $(seq 1 30); do
  if adb shell pidof "$package" >/dev/null 2>&1; then
    break
  fi
  sleep 2
done
sleep 30

adb logcat -d > artifacts/smoke/logcat.txt || true
adb exec-out screencap -p > artifacts/smoke/android-launch.png || true

if ! adb shell pidof "$package" >/dev/null 2>&1; then
  echo "::error::Inferno is not running 30 s after launch." >&2
  grep -E "AndroidRuntime|FATAL|mono|Inferno|DOTNET" artifacts/smoke/logcat.txt | tail -150 >&2 || true
  exit 1
fi

if grep -q "FATAL EXCEPTION" artifacts/smoke/logcat.txt; then
  echo "::error::A fatal exception was logged during startup." >&2
  grep -A40 "FATAL EXCEPTION" artifacts/smoke/logcat.txt | head -120 >&2
  exit 1
fi

echo "Inferno is running: pid $(adb shell pidof "$package")"
# Artifact storage can be full; keep the useful part of the log in the job log.
echo "::group::Inferno startup log"
grep -E "Inferno|DOTNET|monodroid" artifacts/smoke/logcat.txt | tail -40 || true
echo "::endgroup::"
