#!/usr/bin/env bash
set -euo pipefail

# Publishes the self-contained FreeBSD x64 server to
# <source>/bin/publish/freebsd-x64/server.
#
# Microsoft publishes no FreeBSD runtime packs. The community builds them
# (https://github.com/Thefrank/dotnet-freebsd-crossbuild) and serves them from
# a public NuGet feed; with that feed the server builds on Linux as well as on
# FreeBSD, which is how the release pipeline builds it.
#
# The desktop client is not built by default: Avalonia has no native
# SkiaSharp/HarfBuzz libraries for FreeBSD. FREEBSD_BUILD_CLIENT=1 tries it
# anyway (on a FreeBSD host that provides those libraries).
#
# Usage: build-freebsd.sh [version] [source-root]
scripts="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
root="$(cd "${2:-$scripts/..}" && pwd)"
version="${1:-}"
if [ -z "$version" ]; then
  version="$(sed -n 's/.*<Version>\(.*\)<\/Version>.*/\1/p' "$root/Directory.Build.props" | head -1)"
fi
out="$root/bin/publish/freebsd-x64"
# The repository's global.json selects the SDK only from inside the tree;
# elsewhere a newer SDK on the machine (e.g. .NET 11) would be used.
cd "$root"
feed="${FREEBSD_DOTNET_FEED:-https://pkgs.dev.azure.com/IFailAt/freebsd-dotnet-runtime-nightly/_packaging/freebsd-dotnet/nuget/v3/index.json}"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

cat > "$work/nuget.config" <<XML
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
    <add key="freebsd-dotnet" value="$feed" />
  </packageSources>
</configuration>
XML

# The SDK asks for the runtime packs of the newest runtime it knows for the
# project's target framework. Right after a .NET servicing release the feed
# can lag behind; then the newest runtime the feed has is used instead. The
# JSON is parsed from its first brace: the CLI may print notices around it.
bundled="$(dotnet msbuild src/Inferno.Server/Inferno.Server.csproj \
    -getItem:KnownFrameworkReference -getProperty:TargetFramework \
  | python3 -c '
import json, sys
text = sys.stdin.read()
data, _ = json.JSONDecoder().raw_decode(text[text.index("{"):])
framework = data["Properties"]["TargetFramework"]
print(next(item["LatestRuntimeFrameworkVersion"] for item in data["Items"]["KnownFrameworkReference"]
           if item["Identity"] == "Microsoft.AspNetCore.App" and item.get("TargetFramework") == framework))
' || true)"
if [ -z "$bundled" ]; then
  echo "Could not read the runtime version the .NET SDK uses for this project." >&2
  exit 1
fi

# Prints the ASP.NET Core runtime pack versions the feed has.
feed_versions() {
  local index base
  index="$(curl -fsSL --show-error --retry 3 --retry-delay 2 "$feed")" || return 1
  base="$(python3 -c 'import json,sys; print(next(r["@id"] for r in json.load(sys.stdin)["resources"] if r["@type"].startswith("PackageBaseAddress")))' <<< "$index")" || return 1
  curl -fsSL --show-error --retry 3 --retry-delay 2 "${base%/}/microsoft.aspnetcore.app.runtime.freebsd-x64/index.json" \
    | python3 -c 'import json,sys; print("\n".join(json.load(sys.stdin)["versions"]))'
}

runtime="${FREEBSD_RUNTIME_VERSION:-}"
if [ -z "$runtime" ]; then
  if ! available="$(feed_versions)"; then
    echo "Could not list the runtime packs of the FreeBSD feed; trying $bundled." >&2
    runtime="$bundled"
  elif grep -qxF "$bundled" <<< "$available"; then
    runtime="$bundled"
  else
    major_minor="${bundled%.*}"
    runtime="$(grep -E "^${major_minor//./\\.}\.[0-9]+$" <<< "$available" | sort -V | tail -1 || true)"
    if [ -z "$runtime" ]; then
      echo "The FreeBSD feed has no $major_minor runtime packs." >&2
      exit 1
    fi
    echo "The FreeBSD feed has no $bundled runtime packs yet; using $runtime." >&2
  fi
fi
echo ".NET SDK $(dotnet --version), runtime $bundled; FreeBSD runtime packs $runtime"

pin=()
if [ "$runtime" != "$bundled" ]; then
  # Points the SDK's runtime, ASP.NET Core and apphost packs at that version.
  cat > "$work/pin-runtime.targets" <<XML
<Project>
  <Target Name="PinFreeBsdRuntimePacks" BeforeTargets="ProcessFrameworkReferences;ResolveFrameworkReferences">
    <ItemGroup>
      <KnownFrameworkReference Condition="'%(TargetFramework)' == '\$(TargetFramework)'">
        <LatestRuntimeFrameworkVersion>$runtime</LatestRuntimeFrameworkVersion>
      </KnownFrameworkReference>
      <KnownAppHostPack Condition="'%(TargetFramework)' == '\$(TargetFramework)'">
        <AppHostPackVersion>$runtime</AppHostPackVersion>
      </KnownAppHostPack>
    </ItemGroup>
  </Target>
</Project>
XML
  pin=(-p:CustomAfterMicrosoftCommonTargets="$work/pin-runtime.targets")
fi

rm -rf "$out/server"
dotnet publish src/Inferno.Server/Inferno.Server.csproj \
  -c Release -r freebsd-x64 --self-contained true \
  -o "$out/server" -p:Version="$version" --configfile "$work/nuget.config" "${pin[@]}"

# SQLitePCLRaw ships no FreeBSD build of its SQLite library. Its functions are
# the plain SQLite API, so the system library stands in (pkg install sqlite3).
ln -sfn /usr/local/lib/libsqlite3.so "$out/server/libe_sqlite3.so"

if [ "${FREEBSD_BUILD_CLIENT:-0}" = "1" ]; then
  dotnet publish src/Inferno.Client/Inferno.Client.csproj \
    -c Release -r freebsd-x64 --self-contained true \
    -o "$out/client" -p:Version="$version" --configfile "$work/nuget.config" "${pin[@]}"
fi

echo "Done: $out (runtime $runtime)"
