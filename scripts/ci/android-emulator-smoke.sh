#!/usr/bin/env bash
# Boots an API 34 emulator on the GitHub runner and runs the launch smoke
# test against it. Replaces reactivecircus/android-emulator-runner, whose
# unconditional "sdkmanager --install emulator" hung for more than 9 minutes
# without output. Uses the emulator preinstalled on the runner image when
# there is one, bounds every slow step with a timeout and keeps the logs.
set -euo pipefail

sdk="${ANDROID_SDK_ROOT:-${ANDROID_HOME:?ANDROID_SDK_ROOT or ANDROID_HOME must be set}}"
tools="$sdk/cmdline-tools/latest/bin"
image="system-images;android-34;google_apis;x86_64"
export PATH="$sdk/platform-tools:$sdk/emulator:$PATH"
# Pin the AVD location: newer avdmanager versions otherwise pick a different
# home than the one this script edits.
export ANDROID_AVD_HOME="${ANDROID_AVD_HOME:-$HOME/.android/avd}"
mkdir -p "$ANDROID_AVD_HOME"
logs="artifacts/smoke"
mkdir -p "$logs"

fail() {
  echo "::error::$1" >&2
  for log in "$logs"/sdkmanager.log "$logs"/emulator.log; do
    if [ -f "$log" ]; then
      echo "--- tail of $log" >&2
      tail -40 "$log" >&2
    fi
  done
  exit 1
}

echo "::group::Free disk space"
# The emulator needs several GB for its userdata image, and the .NET/Android
# build leaves the runner disk nearly full. The APK is already collected;
# drop build outputs and large preinstalled toolchains this job never uses.
df -h / | tail -1
find src tests -type d \( -name bin -o -name obj \) -prune -exec rm -rf {} + 2> /dev/null || true
sudo rm -rf /usr/local/lib/android/sdk/ndk /opt/ghc /usr/local/.ghcup /usr/share/swift \
  /usr/local/share/boost /opt/hostedtoolcache/CodeQL /usr/local/julia* /usr/share/miniconda \
  /usr/local/share/chromium /usr/local/lib/node_modules 2> /dev/null || true
df -h / | tail -1
echo "::endgroup::"

echo "::group::Emulator host libraries"
# The emulator binary links PulseAudio and a few X/GL libraries even when it
# runs headless; the runner image does not ship all of them.
sudo apt-get update -qq > /dev/null
sudo apt-get install -y -qq --no-install-recommends \
  libpulse0 libnss3 libxcomposite1 libxcursor1 libxdamage1 libxi6 libxtst6 \
  libgbm1 libdrm2 libxkbfile1 > /dev/null
echo "::endgroup::"

echo "::group::Android SDK packages"
packages=("$image")
if [ ! -x "$sdk/emulator/emulator" ]; then
  packages+=("emulator")
fi
if [ ! -x "$sdk/platform-tools/adb" ]; then
  packages+=("platform-tools")
fi
echo "Installing: ${packages[*]}"
(yes 2> /dev/null || true) | "$tools/sdkmanager" --licenses > /dev/null 2>&1 || true
# `yes` answers any license prompt instead of waiting on stdin forever.
# Downloads occasionally arrive truncated ("Error reading Zip content"), so
# retry a few times before giving up.
installed=false
for attempt in 1 2 3; do
  if (yes 2> /dev/null || true) | timeout 600 "$tools/sdkmanager" --install "${packages[@]}" > "$logs/sdkmanager.log" 2>&1 &&
     ! grep -q "error occurred while preparing" "$logs/sdkmanager.log" &&
     [ -x "$sdk/emulator/emulator" ] &&
     [ -d "$sdk/system-images/android-34/google_apis/x86_64" ]; then
    installed=true
    break
  fi
  echo "::warning::Installing the Android SDK packages failed (attempt $attempt): $(grep -i 'error\|warning' "$logs/sdkmanager.log" | tail -1)"
  sleep $((attempt * 10))
done
if [ "$installed" != true ]; then
  fail "Installing the Android system image or emulator failed three times."
fi
emulator -version | head -1 || true
# The emulator launcher puts its bundled libraries on the search path; only
# report system libraries that are still missing (boot failures show the
# emulator log anyway).
emulator_libs="$(find "$sdk/emulator/lib64" -name '*.so*' -printf '%h\n' 2> /dev/null | sort -u | paste -sd: -)"
missing="$(LD_LIBRARY_PATH="$emulator_libs" ldd "$sdk/emulator/qemu/linux-x86_64/qemu-system-x86_64" | grep 'not found' || true)"
if [ -n "$missing" ]; then
  echo "::warning::Libraries the emulator could not resolve: $(echo "$missing" | awk '{print $1}' | paste -sd' ' -)"
fi
echo "::endgroup::"

echo "::group::Create and boot emulator"
echo no | "$tools/avdmanager" create avd --force -n inferno-smoke -k "$image" \
  -p "$ANDROID_AVD_HOME/inferno-smoke.avd" > "$logs/avdmanager.log" 2>&1 \
  || fail "Creating the AVD failed: $(tail -5 "$logs/avdmanager.log")"
cat >> "$ANDROID_AVD_HOME/inferno-smoke.avd/config.ini" <<'INI'
hw.lcd.width=1080
hw.lcd.height=2340
hw.lcd.density=420
hw.ramSize=3072
hw.keyboard=yes
disk.dataPartition.size=2G
INI
nohup emulator -avd inferno-smoke -no-window -no-audio -no-boot-anim -no-snapshot -no-metrics \
  -gpu swiftshader_indirect -camera-back none -camera-front none \
  > "$logs/emulator.log" 2>&1 &
emulator_pid=$!
trap 'adb emu kill > /dev/null 2>&1 || kill "$emulator_pid" 2> /dev/null || true' EXIT

# Fail as soon as the emulator process exits (e.g. not enough disk space)
# instead of waiting for the full timeout.
waited=0
until adb get-state > /dev/null 2>&1; do
  if ! kill -0 "$emulator_pid" 2> /dev/null; then
    fail "The emulator exited during startup."
  fi
  if [ "$waited" -ge 300 ]; then
    fail "The emulator did not show up in adb within 5 minutes."
  fi
  sleep 2
  waited=$((waited + 2))
done
if ! timeout 600 bash -c \
  'until [ "$(adb shell getprop sys.boot_completed 2> /dev/null | tr -d "\r")" = "1" ]; do sleep 5; done'; then
  fail "The emulator did not finish booting within 10 minutes."
fi
adb shell settings put global window_animation_scale 0 || true
adb shell settings put global transition_animation_scale 0 || true
adb shell settings put global animator_duration_scale 0 || true
adb shell input keyevent 82 || true
echo "Emulator booted."
echo "::endgroup::"

timeout 300 bash scripts/ci/android-launch-smoke.sh
