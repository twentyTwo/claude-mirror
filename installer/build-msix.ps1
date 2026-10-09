<#
.SYNOPSIS
    Builds the Claude Mirror MSIX bundle (x64 + ARM64), signs it, and stages
    release artifacts in <repo>\artifacts.

.PARAMETER Version
    Optional version to stamp into the manifest (e.g. "0.2.1" or "v0.2.1").
    Normalized to four parts ("0.2.1.0"). Defaults to the version already in
    Package.appxmanifest. The file is restored to its original state after
    the build.

.PARAMETER PfxPath
    Optional PFX used for signing (CI). Imported into CurrentUser\My.

.PARAMETER PfxPassword
    Password for PfxPath.

.PARAMETER Configuration
    Build configuration. Default Release.

.NOTES
    If no PfxPath is given, the script reuses (or creates once, then reuses)
    a self-signed "CN=ClaudeMirror" certificate in CurrentUser\My so local
    rebuilds keep a stable identity and updates install over the top.
    The appxmanifest Publisher must equal the certificate subject.
#>
[CmdletBinding()]
param(
    [string]$Version,
    [string]$PfxPath,
    [string]$PfxPassword,
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'

$repoRoot   = Split-Path -Parent $PSScriptRoot
$project    = Join-Path $repoRoot 'windows\src\ClaudeMirror.App\ClaudeMirror.App.csproj'
$projectDir = Split-Path -Parent $project
$manifest   = Join-Path $projectDir 'Package.appxmanifest'
$artifacts  = Join-Path $repoRoot 'artifacts'

if (-not (Test-Path $project)) { throw "Project not found: $project" }

# --- Version stamping (manifest restored afterwards) -----------------------
$manifestOriginal = $null
if ($Version) {
    $parts = ($Version.TrimStart('v') -split '\.')
    $fourPart = (@($parts) + @('0') * 4)[0..3] -join '.'
    $manifestOriginal = [System.IO.File]::ReadAllText($manifest)
    # Only Identity@Version matches a bare "Version=" (MinVersion etc. are preceded by a word char).
    $stamped = [regex]::Replace($manifestOriginal, '(?<!\w)Version="[^"]+"', "Version=`"$fourPart`"", 1)
    [System.IO.File]::WriteAllText($manifest, $stamped)
    Write-Host "Stamped manifest version: $fourPart"
}

# --- Signing certificate ----------------------------------------------------
$signingCert = $null
if ($PfxPath) {
    if (-not $PfxPassword) { throw 'PfxPassword is required when PfxPath is given.' }
    $secure = ConvertTo-SecureString $PfxPassword -AsPlainText -Force
    $signingCert = Import-PfxCertificate -FilePath $PfxPath -CertStoreLocation 'Cert:\CurrentUser\My' -Password $secure
    Write-Host "Imported signing cert: $($signingCert.Subject) [$($signingCert.Thumbprint)]"
} else {
    $signingCert = Get-ChildItem 'Cert:\CurrentUser\My' |
        Where-Object { $_.Subject -eq 'CN=ClaudeMirror' -and $_.FriendlyName -eq 'Claude Mirror MSIX Signing' } |
        Sort-Object NotAfter -Descending | Select-Object -First 1
    if (-not $signingCert) {
        $signingCert = New-SelfSignedCertificate -Type Custom -Subject 'CN=ClaudeMirror' `
            -KeyUsage DigitalSignature -FriendlyName 'Claude Mirror MSIX Signing' `
            -CertStoreLocation 'Cert:\CurrentUser\My' `
            -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}')
        Write-Host "Created self-signed signing certificate CN=ClaudeMirror (kept in CurrentUser\My for future builds)."
    } else {
        Write-Host "Reusing signing cert: $($signingCert.Subject) [$($signingCert.Thumbprint)]"
    }
}

# --- Build x64 then ARM64 into a shared package dir; bundle on the last pass -
try {
    # Packaging byproducts land next to the project; clear stale ones first.
    Get-ChildItem $projectDir -Filter 'ClaudeMirror.App_*.msix' -ErrorAction SilentlyContinue |
        Remove-Item -Force
    Remove-Item (Join-Path $artifacts 'bundle-stage') -Recurse -Force -ErrorAction SilentlyContinue

    $commonProps = @(
        '-p:WindowsPackageType=MSIX',
        '-p:WindowsAppSDKSelfContained=true',
        '-p:PublishTrimmed=false',
        '-p:AppxPackageSigningEnabled=false',
        '-p:GenerateAppxPackageOnBuild=true'
    )
    # AppxPackageDir is deliberately NOT set: the packaging targets strip or
    # re-derive it in several sub-builds (bundle passes re-enter MSBuild with
    # it removed), so its effect varies by mode. The package file name is
    # unique and predictable, and we glob for it after the build instead.

    # csproj defaults RuntimeIdentifier to the build machine's architecture,
    # so every platform pass needs its RID spelled out explicitly.
    # Note: MSBuild's own bundling pass (AppxBundle=Always) re-enters under a
    # synthetic "x64-ARM64" platform that WindowsAppSDKSelfContained rejects,
    # so both packages are built unpackaged-bundled and MakeAppx bundles them.
    foreach ($plat in @('x64', 'ARM64')) {
        Write-Host "`n=== Building $plat (win-$($plat.ToLower())) ===" -ForegroundColor Cyan
        dotnet build $project -c $Configuration `
            "-p:Platform=$plat" `
            "-p:RuntimeIdentifier=win-$($plat.ToLower())" `
            '-p:AppxBundle=None' `
            @commonProps
        if ($LASTEXITCODE -ne 0) { throw "dotnet build failed for $plat." }
    }
} finally {
    if ($null -ne $manifestOriginal) {
        [System.IO.File]::WriteAllText($manifest, $manifestOriginal)
        Write-Host 'Restored original manifest.'
    }
}

# --- Locate outputs and bundle with MakeAppx ----------------------------------
# Packages land next to the project (and sometimes under artifacts); the
# unique file name makes a glob the reliable way to find them.
$packages = @()
$packages += Get-ChildItem $projectDir -Filter 'ClaudeMirror.App_*.msix' -ErrorAction SilentlyContinue
$packages += Get-ChildItem $artifacts -Recurse -Filter 'ClaudeMirror.App_*.msix' -ErrorAction SilentlyContinue
$packages = $packages | Sort-Object Name -Unique
if ($packages.Count -ne 2) { throw "Expected x64 and ARM64 packages, found: $($packages.Name -join ', ')" }
$packages | ForEach-Object { Write-Host "  package: $($_.Name)" }

$sdkBin = Get-ChildItem 'C:\Program Files (x86)\Windows Kits\10\bin\*\x64' -ErrorAction SilentlyContinue |
    Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
$makeappx = Join-Path $sdkBin 'makeappx.exe'
$signtool = Join-Path $sdkBin 'signtool.exe'
if (-not (Test-Path $makeappx) -or -not (Test-Path $signtool)) {
    throw 'Windows SDK tools (makeappx.exe / signtool.exe) not found under Windows Kits\10\bin.'
}

$stage = Join-Path $artifacts 'bundle-stage'
New-Item $stage -ItemType Directory -Force | Out-Null
$packages | ForEach-Object { Copy-Item $_.FullName $stage -Force }
$bundlePath = Join-Path $artifacts 'ClaudeMirror.msixbundle'
& $makeappx bundle /d $stage /p $bundlePath /v | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'makeappx bundle failed.' }
Write-Host "`nBundle: $bundlePath"

# --- Sign ----------------------------------------------------------------------
& $signtool sign /fd SHA256 /sha1 $signingCert.Thumbprint $bundlePath
if ($LASTEXITCODE -ne 0) { throw 'signtool failed.' }
Write-Host "Signed: ClaudeMirror.msixbundle"

# --- Stage artifacts ------------------------------------------------------------
# The bundle is created directly in $artifacts; only the cert and installers
# are staged here.
$cerOut = Join-Path $artifacts 'ClaudeMirror.cer'
Export-Certificate -Cert $signingCert -FilePath $cerOut | Out-Null
Export-Certificate -Cert $signingCert -FilePath $cerOut | Out-Null
Copy-Item (Join-Path $PSScriptRoot 'Install.ps1') $artifacts -Force
Copy-Item (Join-Path $PSScriptRoot 'Install.cmd') $artifacts -Force

Write-Host "`nRelease artifacts in $artifacts" -ForegroundColor Green
Get-ChildItem $artifacts -File | ForEach-Object { Write-Host ("  {0}  ({1:N1} MB)" -f $_.Name, ($_.Length / 1MB)) }
