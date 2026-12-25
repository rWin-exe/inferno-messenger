#!/usr/bin/env bash
set -euo pipefail

# Debug build of the iOS app for devices (ios-arm64). A simulator build is not
# possible: SoundFlow ships no iossimulator slice (see docs/IOS.md), and a
# plain `dotnet build` targets the simulator.
#
# Without CODESIGN_KEY the app is built unsigned, which checks the code but
# cannot be installed. With a signing identity:
#   CODESIGN_KEY="Apple Development: …" CODESIGN_PROVISION="…" ./scripts/build-ios.sh
# Further arguments are passed to dotnet build.

if [ "$(uname -s)" != "Darwin" ]; then
  echo "iOS builds require macOS with Xcode and the .NET iOS workload." >&2
  exit 1
fi

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$root"

dotnet workload list | grep -q '^ios' || dotnet workload install ios

args=(-f net10.0-ios -c Debug -r ios-arm64)
if [ -n "${CODESIGN_KEY:-}" ]; then
  args+=("-p:CodesignKey=$CODESIGN_KEY")
  if [ -n "${CODESIGN_PROVISION:-}" ]; then
    args+=("-p:CodesignProvision=$CODESIGN_PROVISION")
  fi
else
  args+=(-p:EnableCodeSigning=false)
fi

dotnet build src/Inferno.Client.iOS/Inferno.Client.iOS.csproj "${args[@]}" "$@"
