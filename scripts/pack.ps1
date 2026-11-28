<#
.SYNOPSIS
    Builds Syncer in Release mode and packs it into a .pext file that Playnite can install.

.DESCRIPTION
    1. Checks that google-client.json is in the repository root (the package needs it).
    2. Builds src\SaveSync in Release mode.
    3. Copies the files the plugin needs into a staging folder. Playnite.SDK.dll is left out because Playnite
       provides it.
    4. Runs Playnite's Toolbox.exe to pack the staging folder into artifacts\*.pext.

    To install the result, drag the .pext onto Playnite (or double-click it) and restart Playnite.

.PARAMETER PlayniteDir
    Playnite's install folder (where Toolbox.exe is). Found automatically when Playnite is installed normally.

.PARAMETER OutputDir
    Where the .pext is written. Defaults to the repository's artifacts folder (git-ignored).

.EXAMPLE
    .\scripts\pack.ps1
#>
param(
    [string]$PlayniteDir,
    [string]$OutputDir
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if (-not $OutputDir) { $OutputDir = Join-Path $root 'artifacts' }

# 1. The OAuth client is what lets users sign in; a package without it can't sync.
$clientFile = Join-Path $root 'google-client.json'
if (-not (Test-Path $clientFile)) {
    throw "google-client.json is missing from $root. Download the Desktop app OAuth client JSON from the Google Cloud console (see PLAN.md, section 6) and save it there."
}

# 2. Find Playnite's Toolbox.
if (-not $PlayniteDir) {
    $uninstallKeys = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*', 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall\*'
    $PlayniteDir = Get-ItemProperty $uninstallKeys -ErrorAction SilentlyContinue |
        Where-Object { $_.DisplayName -eq 'Playnite' -and $_.InstallLocation } |
        Select-Object -First 1 -ExpandProperty InstallLocation
}
if (-not $PlayniteDir) {
    $PlayniteDir = @("$env:LOCALAPPDATA\Playnite", "$env:ProgramFiles\Playnite") | Where-Object { Test-Path (Join-Path $_ 'Toolbox.exe') } | Select-Object -First 1
}
$toolbox = if ($PlayniteDir) { Join-Path $PlayniteDir 'Toolbox.exe' } else { $null }
if (-not $toolbox -or -not (Test-Path $toolbox)) {
    throw "Couldn't find Playnite's Toolbox.exe. Pass -PlayniteDir with Playnite's install folder."
}

# 3. Build.
Write-Host "Building Syncer (Release)..."
dotnet build (Join-Path $root 'src\SaveSync\SaveSync.csproj') -c Release -nologo -v minimal
if ($LASTEXITCODE -ne 0) { throw "The build failed." }

# 4. Stage only what the plugin needs.
$build = Join-Path $root 'src\SaveSync\bin\Release\net462'
$staging = Join-Path $OutputDir 'staging\SaveSync'
if (Test-Path $staging) { Remove-Item -Recurse -Force $staging }
New-Item -ItemType Directory -Force $staging | Out-Null

$files = Get-ChildItem $build -File | Where-Object {
    $_.Name -ne 'Playnite.SDK.dll' -and ($_.Extension -in '.dll', '.pdb', '.yaml', '.png' -or $_.Name -eq 'google-client.json')
}
$files | Copy-Item -Destination $staging
foreach ($required in 'SaveSync.dll', 'SaveSync.Core.dll', 'SaveSync.GoogleDrive.dll', 'extension.yaml', 'google-client.json') {
    if (-not (Test-Path (Join-Path $staging $required))) { throw "$required is missing from the build output." }
}

$version = ((Get-Content (Join-Path $staging 'extension.yaml') | Where-Object { $_ -match '^\s*Version:' }) -replace '^\s*Version:\s*', '').Trim()
foreach ($dll in Get-ChildItem $staging -Filter 'SaveSync*.dll') {
    $dllVersion = ([Version]$dll.VersionInfo.FileVersion).ToString(3)
    if ($dllVersion -ne ([Version]$version).ToString(3)) {
        throw "$($dll.Name) is version $dllVersion but extension.yaml says $version. Update Version in Directory.Build.props and src\SaveSync\extension.yaml together."
    }
}

Write-Host "Packing Syncer $version ($($files.Count) files)..."

# 5. Pack.
& $toolbox pack $staging $OutputDir
if ($LASTEXITCODE -ne 0) { throw "Toolbox couldn't pack the plugin." }

$package = Get-ChildItem $OutputDir -Filter '*.pext' | Sort-Object LastWriteTime -Descending | Select-Object -First 1
Write-Host ""
Write-Host "Package: $($package.FullName)"
Write-Host "Install it by dragging it onto Playnite (or double-clicking it), then restart Playnite."
