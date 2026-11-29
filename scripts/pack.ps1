<#
.SYNOPSIS
    Builds Syncer in Release mode and packs it into a .pext file that Playnite can install.

.DESCRIPTION
    1. Checks that google-client.json is in the repository root (the package needs it).
    2. Builds src\SaveSync in Release mode. Release builds are reproducible (see Directory.Build.props), so they
       contain no local paths.
    3. Copies the files the plugin needs into a staging folder. Playnite.SDK.dll is left out because Playnite
       provides it.
    4. Checks the staged files: the required ones are there, the DLL versions match extension.yaml, and no file
       contains a local user path or the Windows user name of whoever is building.
    5. Zips them into artifacts\Syncer-<version>.pext (a .pext is a zip with the plugin files at its root) and
       writes its SHA-256 next to it.

    Playnite doesn't need to be installed. Works in Windows PowerShell 5.1 and PowerShell 7 (the release workflow).
    To install the result, drag the .pext onto Playnite (or double-click it) and restart Playnite.

.PARAMETER OutputDir
    Where the .pext is written. Defaults to the repository's artifacts folder (git-ignored).

.EXAMPLE
    .\scripts\pack.ps1
#>
param(
    [string]$OutputDir
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if (-not $OutputDir) { $OutputDir = Join-Path $root 'artifacts' }
New-Item -ItemType Directory -Force $OutputDir | Out-Null

# 1. The OAuth client is what lets users sign in; a package without it can't sync.
$clientFile = Join-Path $root 'google-client.json'
if (-not (Test-Path $clientFile)) {
    throw "google-client.json is missing from $root. Download the Desktop app OAuth client JSON from the Google Cloud console (see PLAN.md, section 6) and save it there."
}

# 2. Build.
Write-Host "Building Syncer (Release)..."
dotnet build (Join-Path $root 'src\SaveSync\SaveSync.csproj') -c Release -nologo -v minimal
if ($LASTEXITCODE -ne 0) { throw "The build failed." }

# 3. Stage only what the plugin needs.
$build = Join-Path $root 'src\SaveSync\bin\Release\net462'
$staging = Join-Path $OutputDir 'staging\SaveSync'
if (Test-Path $staging) { Remove-Item -Recurse -Force $staging }
New-Item -ItemType Directory -Force $staging | Out-Null

$files = Get-ChildItem $build -File | Where-Object {
    $_.Name -ne 'Playnite.SDK.dll' -and ($_.Extension -in '.dll', '.pdb', '.yaml', '.png' -or $_.Name -eq 'google-client.json')
}
$files | Copy-Item -Destination $staging

# 4. Check the staged files.
foreach ($required in 'SaveSync.dll', 'SaveSync.Core.dll', 'SaveSync.GoogleDrive.dll', 'SaveSync.OneDrive.dll', 'SaveSync.Dropbox.dll', 'SaveSync.Mega.dll', 'MegaApiClient.dll', 'extension.yaml', 'icon.png', 'google-client.json') {
    if (-not (Test-Path (Join-Path $staging $required))) { throw "$required is missing from the build output." }
}

# Playnite has its own Newtonsoft.Json and can't load a second copy: the plugin must use Playnite's.
if (Test-Path (Join-Path $staging 'Newtonsoft.Json.dll')) {
    throw "Newtonsoft.Json.dll is in the build output. Every project must reference it with ExcludeAssets=""runtime""."
}

$version = ((Get-Content (Join-Path $staging 'extension.yaml') | Where-Object { $_ -match '^\s*Version:' }) -replace '^\s*Version:\s*', '').Trim()
foreach ($dll in Get-ChildItem $staging -Filter 'SaveSync*.dll') {
    $dllVersion = ([Version]$dll.VersionInfo.FileVersion).ToString(3)
    if ($dllVersion -ne ([Version]$version).ToString(3)) {
        throw "$($dll.Name) is version $dllVersion but extension.yaml says $version. Update Version in Directory.Build.props and src\SaveSync\extension.yaml together."
    }
}

# No local paths or user names in a public package. Paths can be stored as UTF-8 or UTF-16, and PDBs store them in
# pieces, so look for the user name on its own too (skipped for very short names, which would match by chance).
$needles = @(':\Users\')
$userName = if ($env:USERPROFILE) { Split-Path $env:USERPROFILE -Leaf } else { $null }
if ($userName -and $userName.Length -ge 4) { $needles += $userName }
$leaks = foreach ($file in Get-ChildItem $staging -File) {
    $bytes = [IO.File]::ReadAllBytes($file.FullName)
    $texts = [Text.Encoding]::UTF8.GetString($bytes), [Text.Encoding]::Unicode.GetString($bytes)
    foreach ($needle in $needles) {
        if ($texts | Where-Object { $_.IndexOf($needle, [StringComparison]::OrdinalIgnoreCase) -ge 0 }) {
            $what = if ($needle -eq $userName) { 'the Windows user name' } else { 'a local user path' }
            "$($file.Name) contains $what"
        }
    }
}
if ($leaks) {
    throw ("The package would reveal local details:`n  " + ($leaks -join "`n  ") + "`nBuild in Release (reproducible) and pack again.")
}

# 5. Pack: a .pext is a zip with the plugin files at its root.
$name = "Syncer-$version.pext"
$package = Join-Path $OutputDir $name
if (Test-Path $package) { Remove-Item -Force $package }
Write-Host "Packing Syncer $version ($($files.Count) files)..."
Add-Type -AssemblyName System.IO.Compression -ErrorAction SilentlyContinue
Add-Type -AssemblyName System.IO.Compression.FileSystem -ErrorAction SilentlyContinue
[IO.Compression.ZipFile]::CreateFromDirectory($staging, $package, [IO.Compression.CompressionLevel]::Optimal, $false)

$sha256 = (Get-FileHash $package -Algorithm SHA256).Hash.ToLowerInvariant()
[IO.File]::WriteAllText("$package.sha256", "$sha256  $name`n")

# For the release workflow.
if ($env:GITHUB_OUTPUT) {
    Add-Content -Path $env:GITHUB_OUTPUT -Value "version=$version", "package=$package", "sha256=$sha256" -Encoding utf8
}

Write-Host ""
Write-Host "Package: $package"
Write-Host "SHA-256: $sha256"
Write-Host "Install it by dragging it onto Playnite (or double-clicking it), then restart Playnite."
