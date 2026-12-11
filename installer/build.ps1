# Builds dist\Hostdeck-<version>-x64.msi: self-contained publish, then the WiX project.
# Run from anywhere: powershell -ExecutionPolicy Bypass -File installer\build.ps1 [-Version 0.2.0-beta]
# Without -Version the versions in Hostdeck.csproj and the .wixproj are used; CI passes the tag's.
# Signing: when Update\signers.txt lists certificates, Hostdeck.exe, Hostdeck.dll and the MSI are signed with one of them
# from Cert:\CurrentUser\My (the build user's) or from -Pfx. Without such a certificate the build
# fails: every Hostdeck that checks signatures would refuse the release. -TimestampServer '' signs without a time stamp.
param(
    [string]$Version,
    [string]$Pfx,
    [string]$PfxPassword,
    [string]$TimestampServer = 'http://timestamp.digicert.com'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$dotnet = Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) { $dotnet = 'dotnet' }

$appVersion = @()
$msiVersion = @()
if ($Version) {
    if ($Version -notmatch '^(\d+\.\d+\.\d+)(-[0-9A-Za-z.]+)?$') { throw "The version must look like 0.2.0 or 0.2.0-beta, not '$Version'" }
    # Windows Installer compares only the numeric part; the label stays in the file name and the app.
    $appVersion = @("-p:Version=$Version")
    $msiVersion = @("-p:ProductVersion=$($Matches[1])", "-p:VersionLabel=$Version")
}

# Release signature (Update\signers.txt, checked by Update\Signature.cs before an update is installed).
function Get-CertHash($Certificate) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { [BitConverter]::ToString($sha.ComputeHash($Certificate.RawData)).Replace('-', '') } finally { $sha.Dispose() }
}
$signers = New-Object System.Collections.Generic.List[string]
foreach ($line in Get-Content (Join-Path $root 'Update\signers.txt') -Encoding UTF8) {
    $hash = (($line -split '#')[0] -replace '[\s:]', '').ToUpperInvariant()
    if (-not $hash) { continue }
    if ($hash -notmatch '^[0-9A-F]{64}$') { throw "Update\signers.txt: '$line' is not a certificate's SHA-256" }
    $signers.Add($hash)
}
$cert = $null
if ($Pfx) {
    $cert = New-Object Security.Cryptography.X509Certificates.X509Certificate2((Resolve-Path $Pfx).Path, $PfxPassword, 'EphemeralKeySet')
    if (-not $signers.Contains((Get-CertHash $cert))) { throw "The certificate in $Pfx is not in Update\signers.txt: Hostdeck would not accept an update signed with it" }
} elseif ($signers.Count) {
    $cert = Get-ChildItem Cert:\CurrentUser\My |
        Where-Object { $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date) -and $signers.Contains((Get-CertHash $_)) } |
        Sort-Object NotAfter -Descending | Select-Object -First 1
    if (-not $cert) { throw 'Update\signers.txt requires a signature, but Cert:\CurrentUser\My has no valid certificate from the list with its private key' }
}
if ($cert) {
    "Signing: $($cert.Subject), valid until $($cert.NotAfter.ToString('yyyy-MM-dd'))"
    if ($cert.NotAfter -lt (Get-Date).AddDays(60)) {
        Write-Warning "The signing certificate expires $($cert.NotAfter.ToString('yyyy-MM-dd')): add its successor to Update\signers.txt and release once more with this certificate"
    }
}

function Set-Signature([string]$Path) {
    if (-not $cert) { return }
    $sign = @{ FilePath = $Path; Certificate = $cert; HashAlgorithm = 'SHA256' }
    if ($TimestampServer) { $sign.TimestampServer = $TimestampServer }
    Set-AuthenticodeSignature @sign | Out-Null
    $s = Get-AuthenticodeSignature $Path
    # A test certificate (-Pfx) is self-signed: Windows does not trust its root (UnknownError), Hostdeck does not need it to.
    $ok = $s.Status -eq 'Valid' -or ($Pfx -and $s.Status -eq 'UnknownError')
    if (-not $ok -or $s.SignerCertificate.Thumbprint -ne $cert.Thumbprint) { throw "$(Split-Path $Path -Leaf) is not signed: $($s.StatusMessage)" }
    if ($TimestampServer -and -not $s.TimeStamperCertificate) { throw "$(Split-Path $Path -Leaf): no time stamp from $TimestampServer" }
}

$publish = Join-Path $PSScriptRoot 'publish'
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }

& $dotnet publish (Join-Path $root 'Hostdeck.csproj') -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false @appVersion -o $publish -nologo -v q
if ($LASTEXITCODE) { throw 'publish failed' }
# Our own binaries; the runtime's and the packages' files come signed by their publishers or not at all.
foreach ($name in 'Hostdeck.exe', 'Hostdeck.dll') { Set-Signature (Join-Path $publish $name) }

& $dotnet build (Join-Path $PSScriptRoot 'Hostdeck.Installer.wixproj') -c Release @msiVersion -nologo -v q
if ($LASTEXITCODE) { throw 'MSI build failed' }

$msi = Get-ChildItem (Join-Path $PSScriptRoot 'bin') -Recurse -Filter *.msi | Sort-Object LastWriteTime -Descending | Select-Object -First 1
Set-Signature $msi.FullName
$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Force $dist | Out-Null
Copy-Item $msi.FullName $dist -Force
Get-Item (Join-Path $dist $msi.Name)
