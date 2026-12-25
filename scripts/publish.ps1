param(
    [string]$Version = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
if (-not $Version) {
    $Version = ([xml](Get-Content (Join-Path $root "Directory.Build.props"))).Project.PropertyGroup.Version |
        Where-Object { $_ } | Select-Object -First 1
}
$out = Join-Path $root "bin\publish"

New-Item -ItemType Directory -Path $out -Force | Out-Null

foreach ($rid in @("win-x64", "linux-x64", "osx-x64", "osx-arm64")) {
    $target = Join-Path $out $rid
    # Only the outputs built here; bin\publish also holds the Android APK and
    # the FreeBSD server from other scripts.
    if (Test-Path $target) { Remove-Item $target -Recurse -Force }
    Write-Host "Publishing self-contained server and client for $rid..."
    # $ErrorActionPreference does not stop on a failed native command.
    dotnet publish src/Inferno.Server/Inferno.Server.csproj -c Release -r $rid --self-contained true -o (Join-Path $target "server") -p:Version=$Version
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    dotnet publish src/Inferno.Client/Inferno.Client.csproj -c Release -r $rid --self-contained true -o (Join-Path $target "client") -p:Version=$Version
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

Write-Host "Done: $out"
