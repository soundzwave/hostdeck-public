# Builds dist\Hostdeck-<version>-x64.msi: self-contained publish, then the WiX project.
# Run from anywhere: powershell -ExecutionPolicy Bypass -File installer\build.ps1 [-Version 0.1.0-beta]
# Without -Version the versions in Hostdeck.csproj and the .wixproj are used; CI passes the tag's.
param([string]$Version)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) { $dotnet = 'dotnet' }

$appVersion = @()
$msiVersion = @()
if ($Version) {
    if ($Version -notmatch '^(\d+\.\d+\.\d+)(-[0-9A-Za-z.]+)?$') { throw "The version must look like 0.1.0 or 0.1.0-beta, not '$Version'" }
    # Windows Installer compares only the numeric part; the label stays in the file name and the app.
    $appVersion = @("-p:Version=$Version")
    $msiVersion = @("-p:ProductVersion=$($Matches[1])", "-p:VersionLabel=$Version")
}

$publish = Join-Path $PSScriptRoot 'publish'
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }

& $dotnet publish (Join-Path $root 'Hostdeck.csproj') -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false @appVersion -o $publish -nologo -v q
if ($LASTEXITCODE) { throw 'publish failed' }

& $dotnet build (Join-Path $PSScriptRoot 'Hostdeck.Installer.wixproj') -c Release @msiVersion -nologo -v q
if ($LASTEXITCODE) { throw 'MSI build failed' }

$msi = Get-ChildItem (Join-Path $PSScriptRoot 'bin') -Recurse -Filter *.msi | Sort-Object LastWriteTime -Descending | Select-Object -First 1
$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Force $dist | Out-Null
Copy-Item $msi.FullName $dist -Force
Get-Item (Join-Path $dist $msi.Name)
