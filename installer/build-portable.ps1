<#
.SYNOPSIS
    Publishes Claude Mirror as portable, self-contained ZIP archives (x64 +
    ARM64) into <repo>\artifacts. Users extract and run ClaudeMirror.App.exe;
    no installer, certificate, or runtime prerequisites.

.PARAMETER Version
    Optional version label used in the ZIP file names (e.g. "0.1.0").
    Defaults to "portable".

.NOTES
    WindowsPackageType=None makes this a plain unpackaged desktop app and
    WindowsAppSDKSelfContained=true bundles the Windows App SDK runtime
    next to the app, so targets need nothing preinstalled. Trimming stays
    off: WinUI XAML + WinRT reflection + LiveCharts break when trimmed.
#>
[CmdletBinding()]
param(
    [string]$Version = 'portable'
)

$ErrorActionPreference = 'Stop'

$repoRoot  = Split-Path -Parent $PSScriptRoot
$project   = Join-Path $repoRoot 'windows\src\ClaudeMirror.App\ClaudeMirror.App.csproj'
$artifacts = Join-Path $repoRoot 'artifacts\portable'

if (-not (Test-Path $project)) { throw "Project not found: $project" }

# A "portable" label isn't a version; the app then keeps its csproj version.
$versionProps = if ($Version -match '^\d+(\.\d+){1,3}$') { @("-p:Version=$Version") } else { @() }

$commonProps = @(
    '-p:WindowsPackageType=None',
    '-p:WindowsAppSDKSelfContained=true',
    '-p:PublishTrimmed=false',
    '-p:PublishSingleFile=false'
)

foreach ($plat in @('x64', 'ARM64')) {
    $rid = "win-$($plat.ToLower())"
    Write-Host "`n=== Publishing $plat ($rid) ===" -ForegroundColor Cyan
    dotnet publish $project -c Release `
        "-p:Platform=$plat" `
        "-p:RuntimeIdentifier=$rid" `
        @commonProps @versionProps
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $plat." }
}

# dotnet publish writes to bin\...\publish\ per the project's pubxml; collect
# each RID's output and zip it.
New-Item $artifacts -ItemType Directory -Force | Out-Null
$projectBin = Join-Path (Split-Path -Parent $project) 'bin'

foreach ($rid in @('win-x64', 'win-arm64')) {
    $publishDir = Get-ChildItem $projectBin -Recurse -Directory -Filter 'publish' |
        Where-Object { $_.FullName -match [regex]::Escape($rid) } |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if (-not $publishDir) { throw "Publish output for $rid not found under $projectBin." }

    $exe = Join-Path $publishDir.FullName 'ClaudeMirror.App.exe'
    if (-not (Test-Path $exe)) { throw "ClaudeMirror.App.exe missing in $($publishDir.FullName)." }

    $zip = Join-Path $artifacts "ClaudeMirror-$Version-$rid.zip"
    if (Test-Path $zip) { Remove-Item $zip -Force }
    Compress-Archive -Path (Join-Path $publishDir.FullName '*') -DestinationPath $zip -CompressionLevel Optimal
    Write-Host ("  {0}  ({1:N1} MB)  <- {2}" -f (Split-Path -Leaf $zip), ((Get-Item $zip).Length / 1MB), $publishDir.FullName)
}

Write-Host "`nPortable archives in $artifacts" -ForegroundColor Green
