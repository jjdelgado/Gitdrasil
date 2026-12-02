# Builds dist/Gitdrasil-<version>-win-x64-setup.exe (Inno Setup) and a portable zip.
# Run from anywhere:  ./build/package-windows.ps1 -Version 0.1.7-beta -FileVersion 0.1.7.0
# -NoInstaller builds only the zip, for machines without Inno Setup.
param(
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$FileVersion,
    [switch]$NoInstaller
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root 'publish/win-x64'
$dist = Join-Path $root 'dist'
Remove-Item $out -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force $dist | Out-Null

dotnet publish (Join-Path $root 'src/Gitdrasil.App') -c Release -r win-x64 --self-contained `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none `
    -p:Version=$Version -p:FileVersion=$FileVersion -o $out
if ($LASTEXITCODE) { throw "dotnet publish failed" }
Get-ChildItem $out -Filter *.pdb | Remove-Item   # debug symbols shipped by native packages
Copy-Item (Join-Path $root 'LICENSE') $out

$zip = Join-Path $dist "Gitdrasil-$Version-win-x64-portable.zip"
Remove-Item $zip -ErrorAction SilentlyContinue
Compress-Archive -Path "$out/*" -DestinationPath $zip

if ($NoInstaller) { return }
$iscc = (Get-Command iscc.exe -ErrorAction SilentlyContinue).Source
if (-not $iscc) {
    $iscc = @("${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
              "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
}
if (-not $iscc) { throw "Inno Setup 6 (ISCC.exe) not found. Install it, or pass -NoInstaller." }
& $iscc /Qp "/DAppVersion=$Version" "/DFileVersion=$FileVersion" "/DSourceDir=$out" "/DOutputDir=$dist" (Join-Path $PSScriptRoot 'gitdrasil.iss')
if ($LASTEXITCODE) { throw "Inno Setup failed" }
Get-ChildItem $dist | ForEach-Object { "{0,10:N0} KB  {1}" -f ($_.Length / 1KB), $_.Name }
