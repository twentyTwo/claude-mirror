<#
.SYNOPSIS
    Installs Claude Mirror from a GitHub release.

.DESCRIPTION
    Run this from the folder that also contains ClaudeMirror.msixbundle and
    ClaudeMirror.cer (download all release files into one folder).
    It self-elevates, trusts the release certificate (LocalMachine\TrustedPeople),
    installs the package, and launches the app.

    Command line: powershell -ExecutionPolicy Bypass -File .\Install.ps1
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$bundle = Get-ChildItem -Path $PSScriptRoot -Filter '*.msixbundle' -ErrorAction SilentlyContinue | Select-Object -First 1
$cer    = Get-ChildItem -Path $PSScriptRoot -Filter '*.cer' -ErrorAction SilentlyContinue      | Select-Object -First 1
if (-not $bundle -or -not $cer) {
    throw 'Place ClaudeMirror.msixbundle and ClaudeMirror.cer in the same folder as this script and run it again.'
}

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$isAdmin  = [Security.Principal.WindowsPrincipal]$identity | ForEach-Object { $_.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator) }
if (-not $isAdmin) {
    Write-Host 'Requesting administrator rights to trust the signing certificate...'
    Start-Process -FilePath 'powershell.exe' -Verb RunAs -Wait `
        -ArgumentList '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`""
    exit
}

try {
    Write-Host "Trusting certificate: $($cer.Name)"
    Import-Certificate -FilePath $cer.FullName -CertStoreLocation 'Cert:\LocalMachine\TrustedPeople' | Out-Null

    Write-Host "Installing package: $($bundle.Name)"
    Add-AppxPackage -Path $bundle.FullName

    $pkg = Get-AppxPackage -Name ClaudeMirror
    if (-not $pkg) { throw 'Package reported success but ClaudeMirror is not installed.' }

    Write-Host "`nClaude Mirror $($pkg.Version) installed." -ForegroundColor Green
    Write-Host 'Auto-start is on; disable it anytime in Task Manager > Startup apps.'

    $aumid = "$($pkg.PackageFamilyName)!App"
    Start-Process explorer.exe "shell:AppsFolder\$aumid"
    Write-Host 'Launched Claude Mirror.'
}
catch {
    Write-Host "`nInstall failed: $($_.Exception.Message)" -ForegroundColor Red
    throw
}
finally {
    if ($Host.Name -eq 'ConsoleHost') {
        Read-Host 'Press Enter to close'
    }
}
