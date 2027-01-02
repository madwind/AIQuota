param([string]$Destination = "$PSScriptRoot/dist", [string]$Version = "0.3.13")

$ErrorActionPreference = "Stop"
$localSdk = Join-Path $PSScriptRoot ".sdk/dotnet.exe"
$dotnet = if (Test-Path $localSdk) { $localSdk } else { "dotnet" }
$output = Join-Path $PSScriptRoot "bin/Release/publish-win-x64"
& $dotnet publish "$PSScriptRoot/AIQuota.csproj" -c Release -r win-x64 -o $output "-p:Version=$Version"
if ($LASTEXITCODE) { throw "Native AOT publish failed" }
New-Item -ItemType Directory -Path $Destination -Force | Out-Null
foreach ($file in "AIQuota.exe","libHarfBuzzSharp.dll","libSkiaSharp.dll","e_sqlite3.dll") {
    Copy-Item -LiteralPath (Join-Path $output $file) -Destination $Destination -Force
}
